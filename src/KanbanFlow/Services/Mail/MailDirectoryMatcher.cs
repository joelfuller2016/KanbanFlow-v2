using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>What a match of stored mail did. A second run over the same mail reports zero changes.</summary>
public sealed record MailDirectoryMatchResult(int MessagesScanned, int ParticipantsAdded, int PeopleCreated, int CompaniesCreated,
    int PeopleUpdated, int NoticesResolved);

public interface IMailDirectoryMatcher
{
    /// <summary>
    /// Matches the senders and recipients of one email the import just stored. A failure is logged and
    /// never fails the import; <see cref="MatchStoredMailAsync"/> retries the email.
    /// </summary>
    Task MatchImportedMessageAsync(int messageId, CancellationToken ct = default);

    /// <summary>
    /// The AI's findings for one email (KF-40), applied after the rules: an address the model found in
    /// the email itself becomes a person by the same rules as a header address, and a person's blank
    /// title, or blank company when exactly one company has the name the model gave, is filled. A value
    /// a person saved is never changed. Returns how many people were added or filled.
    /// </summary>
    Task<int> ApplyAiFindingsAsync(int messageId, IReadOnlyList<MailAiPerson> people, CancellationToken ct = default);

    /// <summary>
    /// The backfill: matches every stored email, or one. It is idempotent: a run over mail already matched
    /// adds nothing, and it never changes a value a person saved. Throws <see cref="MailDirectoryBusyException"/>
    /// while another run is going.
    /// </summary>
    Task<MailDirectoryMatchResult> MatchStoredMailAsync(int? messageId = null, CancellationToken ct = default);

    /// <summary>
    /// Matches the people of stored emails whose match did not finish when they arrived (an email with addresses and no
    /// participants yet), at most <paramref name="max"/> of them, as the background sync does after each pass. Skips the
    /// run while a stored-mail match runs. Returns how many emails it matched.
    /// </summary>
    Task<int> MatchUnmatchedMailAsync(int max, CancellationToken ct = default);

    bool IsRunning { get; }
}

/// <summary>One stored-mail match at a time (KF-39). Registered as a singleton.</summary>
public sealed class MailDirectoryRunLock
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>
/// Matches each email to people and companies (KF-39). The rules come first, in this order:
/// <list type="bullet">
/// <item>An exact address is a person: a known address is its person, and a new one becomes a suggested new person.</item>
/// <item>A work domain is a company: the company holding the domain or its parent, or a suggested new company. Free mail never is.</item>
/// <item>A notice sent for someone ("Name (via Google Sheets)", a calendar notice) is the person behind it: by their address when
/// known, else the one person with that name; when nobody or several people fit, it stays suggested new.</item>
/// <item>Sync fills only blanks: a placeholder name, a missing company. It never changes a value a person saved, and never moves
/// an address a person merged or split.</item>
/// </list>
/// AI suggestions (KF-40) come second and follow the same never-overwrite flags.
/// </summary>
public sealed partial class MailDirectoryMatcher(
    IDbContextFactory<AppDbContext> dbFactory,
    MailDirectoryRunLock runLock,
    TimeProvider time,
    ILogger<MailDirectoryMatcher> logger) : IMailDirectoryMatcher
{
    private const int BatchSize = 100;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsRunning => runLock.Gate.CurrentCount == 0;

    public async Task MatchImportedMessageAsync(int messageId, CancellationToken ct = default)
    {
        try
        {
            await MatchBatchAsync([messageId], new Counts(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The email itself is stored, with no participants yet: the background sync matches it after its next pass
            // (MatchUnmatchedMailAsync), and so does a run of the stored-mail match.
            logger.LogWarning(ex, "[mail] Matching the people in email {MessageId} did not finish; the next background sync pass retries it.", messageId);
            return;
        }
        try
        {
            await SuggestForTiedProjectsAsync(messageId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[mail] Suggesting email {MessageId} to the projects its people are tied to did not finish.", messageId);
        }
    }

    public async Task<int> ApplyAiFindingsAsync(int messageId, IReadOnlyList<MailAiPerson> people, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(people);
        if (people.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var mail = await db.MailMessages.AsNoTracking().Where(m => m.Id == messageId)
            .Select(m => new { m.Subject, m.BodyText, m.FromName, m.FromAddress, m.ToJson, m.CcJson }).FirstOrDefaultAsync(ct);
        if (mail is null) return 0;
        // Only an address that is in the email itself: the model must not invent people.
        var text = string.Join('\n', mail.Subject, mail.BodyText, mail.FromName, mail.FromAddress, mail.ToJson, mail.CcJson).ToLowerInvariant();
        // Whole addresses only: "ann@example.edu" is not in "joann@example.edu".
        var addressesInText = AddressToken().Matches(text).Select(m => m.Value.TrimEnd('.')).ToHashSet(StringComparer.Ordinal);
        var counts = new Counts();
        var filled = 0;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var found in people)
        {
            string address;
            try
            {
                address = MailAddressing.NormalizeAddress(found.Email);
            }
            catch (ValidationException)
            {
                continue;
            }
            if (!addressesInText.Contains(address) || MailClassifier.IsAutomatedAddress(address)) continue;
            // A name, too, only when the email states it: a made-up one never names a person or replaces a placeholder name.
            var statedName = Clean(found.Name) is { } name && States(text, name) ? name : null;
            var personId = await PersonForAddressAsync(db, address, statedName, counts, ct);
            var person = await db.People.FirstAsync(p => p.Id == personId, ct);
            var changed = false;
            // A role or company is taken only when the email states it, as the model is told: an invented one never fills a blank.
            if (person.Title is null && !person.TitleSetByUser && Clean(found.Role) is { } role && States(text, role))
            {
                person.Title = role;
                changed = true;
            }
            if (person.CompanyId is null && !person.CompanySetByUser && Clean(found.Company) is { } companyName
                && States(text, companyName))
            {
                var candidates = await MailDirectoryStore.CompaniesNamed(db, companyName).Select(c => c.Id).Take(2).ToListAsync(ct);
                if (candidates.Count == 1)
                {
                    person.CompanyId = candidates[0];
                    changed = true;
                }
            }
            if (changed)
            {
                person.UpdatedAt = Now;
                await db.SaveChangesAsync(ct);
                filled++;
            }
        }
        // Notices waiting for a person of a name the AI has now added are resolved, as the rules' matching does.
        await MailDirectoryStore.ResolveNoticesAsync(db, counts.NewNameKeys, Now, ct);
        await transaction.CommitAsync(ct);
        return filled + counts.PeopleCreated;

        static string? Clean(string? value)
        {
            var collapsed = string.Join(' ', (value ?? "").Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Length is 0 or > 200 ? null : collapsed;
        }
    }

    /// <summary>The audit actor of the suggested links that ties make.</summary>
    public const string TieActor = "KanbanFlow";

    /// <summary>
    /// New mail with a person, or a person's company, tied to a project becomes a suggested link in
    /// that project (source <see cref="MailLinkSource.Tie"/>). Only for a project whose accounts hold
    /// the email, and never when a binding rule already puts the email in the project or a link of any
    /// state is already on the email or its conversation there: a person's choice stays.
    /// </summary>
    internal async Task<int> SuggestForTiedProjectsAsync(int messageId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stored = await db.MailMessages.AsNoTracking().Where(m => m.Id == messageId).Select(m => new { m.ConversationId, m.ImportedAt })
            .FirstOrDefaultAsync(ct);
        if (stored is null) return 0;
        var conversationId = stored.ConversationId;
        var people = await db.MessageParticipants.AsNoTracking().Where(p => p.MailMessageId == messageId && p.PersonId != null)
            .Select(p => new { PersonId = p.PersonId!.Value, PersonName = p.Person!.Name, p.Person.CompanyId,
                CompanyName = p.Person.Company != null ? p.Person.Company.Name : null })
            .Distinct().ToListAsync(ct);
        if (people.Count == 0) return 0;
        var personIds = people.Select(p => p.PersonId).Distinct().ToList();
        var companyIds = people.Select(p => p.CompanyId).OfType<int>().Distinct().ToList();
        // Only ties made before the email was first stored: mail stored before a tie stays as it was, even when
        // another account's copy of it arrives later.
        var ties = await db.ProjectTies.AsNoTracking()
            .Where(t => ((t.PersonId != null && personIds.Contains(t.PersonId.Value)) || (t.CompanyId != null && companyIds.Contains(t.CompanyId.Value)))
                && t.CreatedAt <= stored.ImportedAt)
            .OrderBy(t => t.Id).ToListAsync(ct);
        if (ties.Count == 0) return 0;
        var now = Now;
        var added = 0;
        // The checks and the write share one transaction, so a link or rejection a person makes meanwhile always stands.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var projectTies in ties.GroupBy(t => t.ProjectId))
        {
            var projectId = projectTies.Key;
            var scope = await MailProjectScope.LoadAsync(db, projectId, ct);
            if (scope.IsEmpty) continue;
            var message = db.MailMessages.Where(m => m.Id == messageId);
            if (!await message.Where(scope.AccountScope).AnyAsync(ct)) continue;
            if (await message.Where(scope.Rule).AnyAsync(ct)) continue;
            if (await db.MailLinks.AnyAsync(l => l.ProjectId == projectId
                    && (l.MailMessageId == messageId || (conversationId != null && l.MailConversationId == conversationId)), ct))
                continue;
            var tie = projectTies.First();
            var evidence = tie.PersonId is int tiedPerson
                ? $"{people.First(p => p.PersonId == tiedPerson).PersonName} is tied to this project."
                : $"{people.First(p => p.CompanyId == tie.CompanyId).CompanyName} is tied to this project.";
            db.MailLinks.Add(new MailLink
            {
                ProjectId = projectId,
                MailMessageId = messageId,
                State = MailLinkState.Suggested,
                Source = MailLinkSource.Tie,
                Evidence = evidence,
                CreatedAt = now,
                UpdatedAt = now
            });
            added++;
        }
        if (added > 0) await db.SaveChangesWithAuditAsync(TieActor, ct);
        await transaction.CommitAsync(ct);
        return added;
    }

    public async Task<MailDirectoryMatchResult> MatchStoredMailAsync(int? messageId = null, CancellationToken ct = default)
    {
        if (!await runLock.Gate.WaitAsync(0, ct)) throw new MailDirectoryBusyException();
        try
        {
            List<int> ids;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                if (messageId is int one)
                {
                    if (!await db.MailMessages.AnyAsync(m => m.Id == one, ct)) throw new MailMessageNotFoundException(one);
                    ids = [one];
                }
                else
                {
                    ids = await db.MailMessages.AsNoTracking().OrderBy(m => m.SentAt).ThenBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);
                }
            }
            var total = new Counts();
            foreach (var batch in ids.Chunk(BatchSize))
                await MatchBatchAsync(batch, total, ct);
            await FollowFirstMatchesAsync(total.FirstMatched, ct);
            return total.ToResult();
        }
        finally
        {
            runLock.Gate.Release();
        }
    }

    public async Task<int> MatchUnmatchedMailAsync(int max, CancellationToken ct = default)
    {
        if (!await runLock.Gate.WaitAsync(0, ct)) return 0;
        try
        {
            List<int> ids;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                ids = await db.MailMessages.AsNoTracking()
                    .Where(m => (m.FromAddress != null || m.ParticipantsKey != "|") && !db.MessageParticipants.Any(p => p.MailMessageId == m.Id))
                    .OrderBy(m => m.Id).Select(m => m.Id).Take(Math.Clamp(max, 1, BatchSize)).ToListAsync(ct);
            }
            if (ids.Count == 0) return 0;
            var counts = new Counts();
            await MatchBatchAsync(ids, counts, ct);
            await FollowFirstMatchesAsync(counts.FirstMatched, ct);
            return counts.FirstMatched.Count;
        }
        finally
        {
            runLock.Gate.Release();
        }
    }

    /// <summary>
    /// For emails whose people a stored-mail match matched for the first time: suggests each to the projects its people
    /// are tied to, as an import does, and takes the people a stored AI reading found (one made before the match). One
    /// email's failure is logged and the others go on.
    /// </summary>
    private async Task FollowFirstMatchesAsync(IReadOnlyList<int> messageIds, CancellationToken ct)
    {
        foreach (var messageId in messageIds)
        {
            try
            {
                await SuggestForTiedProjectsAsync(messageId, ct);
                await ApplyStoredAiFindingsAsync(messageId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "[mail] Following up the first match of email {MessageId} did not finish.", messageId);
            }
        }
    }

    private async Task ApplyStoredAiFindingsAsync(int messageId, CancellationToken ct)
    {
        string? json;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            json = await db.MailInsights.AsNoTracking().Where(i => i.MailMessageId == messageId && i.Summary != null && i.ResultJson != null)
                .Select(i => i.ResultJson).FirstOrDefaultAsync(ct);
        }
        if (json is null) return;
        StoredPeople? reading;
        try
        {
            reading = JsonSerializer.Deserialize<StoredPeople>(json, Json);
        }
        catch (JsonException)
        {
            return;
        }
        if (reading?.People is { Count: > 0 } people) await ApplyAiFindingsAsync(messageId, people, ct);
    }

    /// <summary>The people part of a stored AI reading (KF-40).</summary>
    private sealed record StoredPeople(IReadOnlyList<MailAiPerson>? People);

    /// <summary>Matches a batch of emails in one write transaction, oldest first; retried once after a write conflict.</summary>
    private async Task MatchBatchAsync(IReadOnlyCollection<int> ids, Counts total, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var counts = new Counts();
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var rows = await db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.Id))
                    .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
                    .Select(m => new MessageRow(m.Id, m.FromAddress, m.FromName, m.ToJson, m.CcJson, m.ParticipantsKey, m.Kind, m.KindDetailsJson,
                        m.ActorName, m.ActorAddress, m.ActorVia))
                    .ToListAsync(ct);
                foreach (var row in rows)
                {
                    if (await MatchMessageAsync(db, row, counts, ct)) counts.FirstMatched.Add(row.Id);
                    counts.MessagesScanned++;
                }
                counts.NoticesResolved += await MailDirectoryStore.ResolveNoticesAsync(db, counts.NewNameKeys, Now, ct);
                await transaction.CommitAsync(ct);
                total.Add(counts);
                return;
            }
            catch (Exception ex) when (IsWriteConflict(ex))
            {
                // Another writer added the same person or participant first. Read again and add only what is missing. A second
                // conflict in a row says the directory is busy, to try again: the button, REST and MCP all show that.
                await transaction.RollbackAsync(CancellationToken.None);
                if (attempt > 0)
                    throw new MailDirectoryBusyException("Another change to the people and companies was saved at the same time. Try the match again.");
            }
        }
    }

    /// <summary>Matches one email's people; true when the email had none matched before and has some now.</summary>
    private async Task<bool> MatchMessageAsync(AppDbContext db, MessageRow row, Counts counts, CancellationToken ct)
    {
        var existing = await db.MessageParticipants.Where(p => p.MailMessageId == row.Id).ToListAsync(ct);
        var firstTime = existing.Count == 0;
        var behind = PersonBehind(row);
        var now = Now;
        foreach (var (role, address, name) in Wanted(row))
        {
            var current = existing.FirstOrDefault(p => p.Role == role && p.Address == address);
            if (current is not null)
            {
                // A notice whose person was not known when it arrived: try again now.
                if (current.PersonId is null && current.Via is not null)
                {
                    var personId = behind is null ? (await MailDirectoryStore.PersonBehindAsync(db, current.Name, null, ct)).PersonId
                        : await PersonBehindAsync(db, behind, counts, ct);
                    if (personId is not null)
                    {
                        current.PersonId = personId;
                        current.UpdatedAt = now;
                        counts.NoticesResolved++;
                    }
                }
                continue;
            }

            var participant = new MessageParticipant
            {
                MailMessageId = row.Id,
                Role = role,
                Address = address,
                Name = MailDirectoryRules.CleanDisplayName(name),
                IsAutomated = MailClassifier.IsAutomatedAddress(address),
                CreatedAt = now,
                UpdatedAt = now
            };
            if (role == MailParticipantRole.From && behind is not null)
            {
                participant.Name = behind.Name;
                participant.Via = behind.Via;
                participant.PersonId = await PersonBehindAsync(db, behind, counts, ct);
                if (participant.PersonId is not null) counts.NoticesResolved++;
            }
            else if (!participant.IsAutomated)
            {
                participant.PersonId = await PersonForAddressAsync(db, address, name, counts, ct);
            }
            db.MessageParticipants.Add(participant);
            existing.Add(participant);
            counts.ParticipantsAdded++;
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return firstTime && existing.Count > 0;
    }

    /// <summary>
    /// The person behind a notice. A calendar organizer's address names them outright. An actor address found by
    /// display name decides only when no other person has that name; without one, the one person with the name.
    /// Null when nobody or several people fit: the notice then shows as suggested new.
    /// </summary>
    private async Task<int?> PersonBehindAsync(AppDbContext db, Behind behind, Counts counts, CancellationToken ct)
    {
        var address = behind.Address is { } candidate && !MailClassifier.IsAutomatedAddress(candidate) ? candidate : null;
        if (address is not null && behind.AddressIsAuthoritative)
            return await PersonForAddressAsync(db, address, behind.Name, counts, ct);
        var (personId, trustAddress) = await MailDirectoryStore.PersonBehindAsync(db, behind.Name, address, ct);
        if (address is not null && trustAddress) return await PersonForAddressAsync(db, address, behind.Name, counts, ct);
        return personId;
    }

    /// <summary>The person an address belongs to; a new address becomes a suggested new person with the company of its work domain.</summary>
    private async Task<int> PersonForAddressAsync(AppDbContext db, string address, string? displayName, Counts counts, CancellationToken ct)
    {
        var now = Now;
        var domain = MailDirectoryRules.DomainOf(address);
        var cleanName = MailDirectoryRules.CleanDisplayName(displayName);
        var known = await db.PersonAddresses.AsNoTracking().Where(a => a.Address == address)
            .Select(a => new { a.PersonId, a.Person.NameMadeFromAddress, a.Person.NameSetByUser, a.Person.CompanyId, a.Person.CompanySetByUser })
            .FirstOrDefaultAsync(ct);
        if (known is not null)
        {
            // Fill blanks only: a placeholder name and a missing company. Values a person saved stay.
            var newName = known.NameMadeFromAddress && !known.NameSetByUser ? cleanName : null;
            int? newCompany = null;
            if (known.CompanyId is null && !known.CompanySetByUser)
            {
                var (companyId, created) = await MailDirectoryStore.CompanyForDomainAsync(db, domain, create: true, now, ct);
                if (created) counts.CompaniesCreated++;
                newCompany = companyId;
            }
            if (newName is not null || newCompany is not null)
            {
                var person = await db.People.FirstAsync(p => p.Id == known.PersonId, ct);
                if (newName is not null)
                {
                    person.Name = newName;
                    person.NameKey = MailDirectoryRules.NameKey(newName);
                    person.NameMadeFromAddress = false;
                    counts.NewNameKeys.Add(person.NameKey);
                }
                if (newCompany is not null) person.CompanyId = newCompany;
                person.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                counts.PeopleUpdated++;
            }
            return known.PersonId;
        }

        var (company, companyCreated) = await MailDirectoryStore.CompanyForDomainAsync(db, domain, create: true, now, ct);
        if (companyCreated) counts.CompaniesCreated++;
        var name = cleanName ?? MailDirectoryRules.NameFromAddress(address);
        var newPerson = new Person
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            NameMadeFromAddress = cleanName is null,
            CompanyId = company,
            Status = DirectoryStatus.Suggested,
            CreatedAt = now,
            UpdatedAt = now
        };
        newPerson.Addresses.Add(new PersonAddress { Address = address, Domain = domain, Source = PersonAddressSource.Mail, CreatedAt = now });
        db.People.Add(newPerson);
        await db.SaveChangesAsync(ct);
        counts.PeopleCreated++;
        counts.NewNameKeys.Add(newPerson.NameKey);
        return newPerson.Id;
    }

    /// <summary>Every sender and recipient: From, then To, then Cc, then Bcc, each address once per role.</summary>
    private static List<(MailParticipantRole Role, string Address, string? Name)> Wanted(MessageRow row)
    {
        var wanted = new List<(MailParticipantRole, string, string?)>();
        var seen = new HashSet<(MailParticipantRole, string)>();
        void Add(MailParticipantRole role, string? address, string? name)
        {
            var normalized = (address ?? "").Trim().Trim('<', '>').Trim().ToLowerInvariant();
            if (normalized.Length is 0 or > 320) return;
            if (seen.Add((role, normalized))) wanted.Add((role, normalized, name));
        }
        Add(MailParticipantRole.From, row.FromAddress, row.FromName);
        foreach (var to in MailQueryService.ReadParticipants(row.ToJson)) Add(MailParticipantRole.To, to.Address, to.Name);
        foreach (var cc in MailQueryService.ReadParticipants(row.CcJson)) Add(MailParticipantRole.Cc, cc.Address, cc.Name);
        // The participants key holds every address of the email, Bcc included (sent mail keeps its Bcc header):
        // an address that is not the sender or a To or Cc recipient is a Bcc recipient.
        var named = wanted.Select(w => w.Item2).ToHashSet(StringComparer.Ordinal);
        foreach (var address in row.ParticipantsKey.Split('|', StringSplitOptions.RemoveEmptyEntries))
            if (!named.Contains(address)) Add(MailParticipantRole.Bcc, address, null);
        return wanted;
    }

    /// <summary>
    /// The person behind a notice sent for someone: the "Name (via App)" actor, or for a calendar notice
    /// from a notification address, the meeting's organizer. Null for ordinary mail.
    /// </summary>
    private static Behind? PersonBehind(MessageRow row)
    {
        var automatedFrom = MailClassifier.IsAutomatedAddress(row.FromAddress);
        var actor = MailDirectoryRules.CleanDisplayName(row.ActorName);
        if (actor is not null && (row.ActorVia is not null || automatedFrom))
            return new Behind(actor, NormalizeOptionalAddress(row.ActorAddress), false, row.ActorVia ?? SharedApp(row) ?? DefaultVia(row.Kind));
        if (row.Kind == MailKind.Meeting && automatedFrom && Organizer(row.KindDetailsJson) is { } organizer)
            return new Behind(organizer.Name, organizer.Address, true, "Calendar");
        return null;
    }

    private static string? SharedApp(MessageRow row)
    {
        if (row.Kind != MailKind.FileShare || string.IsNullOrWhiteSpace(row.KindDetailsJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<SharedFileDetails>(row.KindDetailsJson, Json)?.App;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="text"/>, in lower case, states <paramref name="phrase"/> as whole words: with no letter or
    /// digit right before or after it, so "Ann" is not stated by "annual" nor "Dean" by "Deanna".
    /// </summary>
    internal static bool States(string text, string phrase)
    {
        var needle = phrase.ToLowerInvariant();
        if (needle.Length == 0) return false;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
        {
            var end = at + needle.Length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
        }
        return false;
    }

    /// <summary>The organizer's address a calendar notice's details give, by its own field or as the organizer text, or null.</summary>
    internal static string? OrganizerAddressOf(string? detailsJson) => Organizer(detailsJson)?.Address;

    private static (string Name, string? Address)? Organizer(string? detailsJson)
    {
        if (string.IsNullOrWhiteSpace(detailsJson)) return null;
        MeetingDetails? meeting;
        try
        {
            meeting = JsonSerializer.Deserialize<MeetingDetails>(detailsJson, Json);
        }
        catch (JsonException)
        {
            return null;
        }
        var address = NormalizeOptionalAddress(meeting?.OrganizerAddress)
            ?? (meeting?.Organizer is { } text && text.Contains('@') ? NormalizeOptionalAddress(text) : null);
        var name = MailDirectoryRules.CleanDisplayName(meeting?.Organizer) ?? (address is null ? null : MailDirectoryRules.NameFromAddress(address));
        return name is null ? null : (name, address);
    }

    private static string DefaultVia(MailKind kind) => kind switch
    {
        MailKind.FileShare => "Shared file",
        MailKind.Meeting => "Calendar",
        _ => "Notification"
    };

    private static string? NormalizeOptionalAddress(string? address)
    {
        var trimmed = (address ?? "").Trim().Trim('<', '>').Trim().ToLowerInvariant();
        return trimmed.Length is > 0 and <= 320 && trimmed.Contains('@') ? trimmed : null;
    }

    private static bool IsWriteConflict(Exception ex) =>
        (ex as SqliteException ?? ex.InnerException as SqliteException) is { SqliteErrorCode: 19 or 5 or 6 };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private sealed record MessageRow(int Id, string? FromAddress, string? FromName, string ToJson, string CcJson, string ParticipantsKey, MailKind Kind,
        string? KindDetailsJson, string? ActorName, string? ActorAddress, string? ActorVia);

    /// <summary>The person behind a notice. <c>AddressIsAuthoritative</c>: the address comes from the notice itself (a calendar organizer), not from a name.</summary>
    private sealed record Behind(string Name, string? Address, bool AddressIsAuthoritative, string Via);

    private sealed class Counts
    {
        public int MessagesScanned;
        public int ParticipantsAdded;
        public int PeopleCreated;
        public int CompaniesCreated;
        public int PeopleUpdated;
        public int NoticesResolved;
        public HashSet<string> NewNameKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>The emails whose people this run matched for the first time.</summary>
        public List<int> FirstMatched { get; } = [];

        public void Add(Counts other)
        {
            FirstMatched.AddRange(other.FirstMatched);
            MessagesScanned += other.MessagesScanned;
            ParticipantsAdded += other.ParticipantsAdded;
            PeopleCreated += other.PeopleCreated;
            CompaniesCreated += other.CompaniesCreated;
            PeopleUpdated += other.PeopleUpdated;
            NoticesResolved += other.NoticesResolved;
        }

        public MailDirectoryMatchResult ToResult() =>
            new(MessagesScanned, ParticipantsAdded, PeopleCreated, CompaniesCreated, PeopleUpdated, NoticesResolved);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![a-z0-9._%+-])[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)+")]
    private static partial System.Text.RegularExpressions.Regex AddressToken();
}
