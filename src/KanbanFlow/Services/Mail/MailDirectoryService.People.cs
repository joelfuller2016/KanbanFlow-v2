using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed partial class MailDirectoryService
{
    public async Task<PersonPage> ListPeopleAsync(PersonQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var people = db.People.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = MailDirectoryRules.NameKey(query.Search);
            people = people.Where(p => p.NameKey.Contains(term)
                || (p.AliasKeys != null && p.AliasKeys.Contains(term))
                || (p.Title != null && p.Title.ToLower().Contains(term))
                || p.Addresses.Any(a => a.Address.Contains(term))
                || (p.Company != null && p.Company.NameKey.Contains(term)));
        }
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var status = ParseStatus(query.Status);
            people = people.Where(p => p.Status == status);
        }
        if (query.CompanyId is int companyId) people = people.Where(p => p.CompanyId == companyId);
        IQueryable<int>? scope = null;
        if (query.ProjectId is int projectId)
        {
            scope = await ProjectMessageIdsAsync(db, projectId, ct);
            var projectScope = scope;
            people = people.Where(p => db.MessageParticipants.Any(mp => mp.PersonId == p.Id && projectScope.Contains(mp.MailMessageId))
                || db.ProjectTies.Any(t => t.ProjectId == projectId && t.PersonId == p.Id));
        }

        var total = await people.CountAsync(ct);
        var limit = ClampLimit(query.Limit);
        if (DecodeNameCursor(query.Cursor) is var (key, id))
            people = people.Where(p => string.Compare(p.NameKey, key) > 0 || (p.NameKey == key && p.Id > id));
        var rows = await people.OrderBy(p => p.NameKey).ThenBy(p => p.Id).Take(limit + 1)
            .Include(p => p.Company).Include(p => p.Addresses).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var stats = await PersonStatsAsync(db, page.Select(p => p.Id).ToList(), scope, ct);
        var items = page.Select(p => ToSummary(p, stats.GetValueOrDefault(p.Id))).ToList();
        var next = rows.Count > limit ? EncodeNameCursor(page[^1].NameKey, page[^1].Id) : null;
        return new PersonPage(items, total, next);
    }

    public async Task<PersonDetail> GetPersonAsync(int personId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await PersonDetailAsync(db, personId, ct);
    }

    public async Task<PersonDetail> CreatePersonAsync(PersonInput input, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = MailDirectoryRules.NormalizeName(input.Name, "A person's name");
        var title = MailDirectoryRules.NormalizeTitle(input.Title);
        var aliases = MailDirectoryRules.NormalizeAliases(input.Aliases, name);
        var addresses = NormalizeAddresses(input.Addresses);
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EnsureAddressesFreeAsync(db, addresses, null, ct);
        int? companyId = null;
        if (input.CompanyId is int chosen)
        {
            if (!await db.Companies.AnyAsync(c => c.Id == chosen, ct)) throw new CompanyNotFoundException(chosen);
            companyId = chosen;
        }
        else
        {
            foreach (var address in addresses)
            {
                (companyId, _) = await MailDirectoryStore.CompanyForDomainAsync(db, MailDirectoryRules.DomainOf(address), create: true, now, ct,
                    audited: true, actor);
                if (companyId is not null) break;
            }
        }
        var person = new Person
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            Title = title,
            Aliases = MailDirectoryRules.JoinLines(aliases.ToList()),
            AliasKeys = MailDirectoryRules.AliasKeysOf(aliases),
            CompanyId = companyId,
            Status = DirectoryStatus.Confirmed,
            NameSetByUser = true,
            TitleSetByUser = title is not null,
            CompanySetByUser = input.CompanyId is not null,
            CreatedAt = now,
            UpdatedAt = now
        };
        foreach (var address in addresses)
            person.Addresses.Add(new PersonAddress { Address = address, Domain = MailDirectoryRules.DomainOf(address), Source = PersonAddressSource.User, CreatedAt = now });
        db.People.Add(person);
        await db.SaveChangesWithAuditAsync(actor, ct);
        // Notices sent for this person, waiting as suggested new, now have the one person they fit.
        await MailDirectoryStore.ResolveNoticesAsync(db, NameKeysOf(person), now, ct);
        await transaction.CommitAsync(ct);
        return await PersonDetailAsync(db, person.Id, ct);
    }

    public async Task<PersonDetail> UpdatePersonAsync(int personId, PersonUpdate update, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, ct) ?? throw new PersonNotFoundException(personId);
        // The names the person went by before: a rename or a removed alias can leave one of them to one other person.
        var namesBefore = NameKeysOf(person);
        var changed = false;
        if (update.Name is not null)
        {
            var name = MailDirectoryRules.NormalizeName(update.Name, "A person's name");
            person.Name = name;
            person.NameKey = MailDirectoryRules.NameKey(name);
            person.NameSetByUser = true;
            person.NameMadeFromAddress = false;
            changed = true;
        }
        if (update.Title is not null)
        {
            person.Title = MailDirectoryRules.NormalizeTitle(update.Title);
            person.TitleSetByUser = true;
            changed = true;
        }
        if (update.ClearCompany)
        {
            person.CompanyId = null;
            person.CompanySetByUser = true;
            changed = true;
        }
        else if (update.CompanyId is int companyId)
        {
            if (!await db.Companies.AnyAsync(c => c.Id == companyId, ct)) throw new CompanyNotFoundException(companyId);
            person.CompanyId = companyId;
            person.CompanySetByUser = true;
            changed = true;
        }
        if (update.Aliases is not null)
        {
            var aliases = MailDirectoryRules.NormalizeAliases(update.Aliases, person.Name);
            person.Aliases = MailDirectoryRules.JoinLines(aliases.ToList());
            person.AliasKeys = MailDirectoryRules.AliasKeysOf(aliases);
            changed = true;
        }
        else if (update.Name is not null && person.AliasKeys is not null)
        {
            // The new name may be one of the aliases; keep the aliases distinct from the name. The limit is for
            // typed aliases: a merge may have kept more, and a rename keeps them all.
            var aliases = MailDirectoryRules.NormalizeAliases(MailDirectoryRules.SplitLines(person.Aliases), person.Name, enforceLimit: false);
            person.Aliases = MailDirectoryRules.JoinLines(aliases.ToList());
            person.AliasKeys = MailDirectoryRules.AliasKeysOf(aliases);
        }
        if (update.Status is not null) person.Status = ParseStatus(update.Status);
        else if (changed) person.Status = DirectoryStatus.Confirmed;
        person.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync(actor, ct);
        if (update.Name is not null || update.Aliases is not null)
        {
            // A notice waits on its name until one person fits it: the names given now and those given up are both tried.
            namesBefore.UnionWith(NameKeysOf(person));
            await MailDirectoryStore.ResolveNoticesAsync(db, namesBefore, now, ct);
        }
        await transaction.CommitAsync(ct);
        return await PersonDetailAsync(db, personId, ct);
    }

    public async Task<PersonDetail> MergePeopleAsync(int personId, IReadOnlyList<int>? mergePersonIds, string? actor, CancellationToken ct = default)
    {
        var sourceIds = (mergePersonIds ?? []).Distinct().ToList();
        if (sourceIds.Count == 0) throw new ValidationException("Choose at least one person to merge into this one.");
        if (sourceIds.Contains(personId)) throw new ValidationException("A person cannot be merged into themselves.");
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var target = await db.People.Include(p => p.Addresses).FirstOrDefaultAsync(p => p.Id == personId, ct)
            ?? throw new PersonNotFoundException(personId);
        var sources = await db.People.Include(p => p.Addresses).Where(p => sourceIds.Contains(p.Id)).ToListAsync(ct);
        var missing = sourceIds.Where(id => sources.All(s => s.Id != id)).ToList();
        if (missing.Count > 0) throw new PersonNotFoundException(missing[0]);

        var aliases = MailDirectoryRules.SplitLines(target.Aliases).ToList();
        foreach (var source in sources.OrderBy(s => s.Id))
        {
            foreach (var address in source.Addresses.ToList())
            {
                address.PersonId = target.Id;
                address.Source = PersonAddressSource.User;
            }
            aliases.Add(source.Name);
            aliases.AddRange(MailDirectoryRules.SplitLines(source.Aliases));
            if (target.Title is null && !target.TitleSetByUser && source.Title is not null)
            {
                target.Title = source.Title;
                target.TitleSetByUser = source.TitleSetByUser;
            }
            if (target.CompanyId is null && !target.CompanySetByUser && source.CompanyId is not null)
            {
                target.CompanyId = source.CompanyId;
                target.CompanySetByUser = source.CompanySetByUser;
            }
        }
        var merged = MailDirectoryRules.NormalizeAliases(aliases, target.Name, enforceLimit: false);
        target.Aliases = MailDirectoryRules.JoinLines(merged.ToList());
        target.AliasKeys = MailDirectoryRules.AliasKeysOf(merged);
        target.Status = DirectoryStatus.Confirmed;
        target.UpdatedAt = now;

        await db.MessageParticipants.Where(p => p.PersonId != null && sourceIds.Contains(p.PersonId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PersonId, personId).SetProperty(p => p.UpdatedAt, now), ct);
        var tiedProjects = await db.ProjectTies.Where(t => t.PersonId == personId).Select(t => t.ProjectId).ToListAsync(ct);
        foreach (var tie in await db.ProjectTies.Where(t => t.PersonId != null && sourceIds.Contains(t.PersonId.Value)).ToListAsync(ct))
        {
            if (tiedProjects.Contains(tie.ProjectId)) db.ProjectTies.Remove(tie);
            else
            {
                tie.PersonId = personId;
                tiedProjects.Add(tie.ProjectId);
            }
        }
        // Move the addresses before the old records go, so removing them cascades to nothing that moved.
        db.ChangeTracker.DetectChanges();
        db.People.RemoveRange(sources);
        await db.SaveChangesWithAuditAsync(actor, ct);
        // Notices that waited as suggested new because several people shared this name (or an alias) now have the one
        // person they fit, as after a create or a rename.
        await MailDirectoryStore.ResolveNoticesAsync(db, NameKeysOf(target), now, ct);
        await transaction.CommitAsync(ct);
        return await PersonDetailAsync(db, personId, ct);
    }

    public async Task<PersonSplitResult> SplitPersonAsync(int personId, PersonSplit split, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(split);
        var addresses = NormalizeAddresses(split.Addresses);
        if (addresses.Count == 0) throw new ValidationException("Choose the addresses to split off into a new person.");
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var person = await db.People.Include(p => p.Addresses).FirstOrDefaultAsync(p => p.Id == personId, ct)
            ?? throw new PersonNotFoundException(personId);
        var moving = new List<PersonAddress>();
        foreach (var address in addresses)
            moving.Add(person.Addresses.FirstOrDefault(a => a.Address == address)
                ?? throw new ValidationException($"{address} is not an address of {person.Name}."));

        string name;
        var nameGiven = !string.IsNullOrWhiteSpace(split.Name);
        string? nameInMail = null;
        if (nameGiven) name = MailDirectoryRules.NormalizeName(split.Name, "The new person's name");
        else
        {
            // The name these addresses used most recently in the mail, or one made from the first address.
            var used = await db.MessageParticipants.AsNoTracking()
                .Where(p => p.PersonId == personId && p.Via == null && p.Name != null && addresses.Contains(p.Address))
                .OrderByDescending(p => p.MailMessage.SentAt).Select(p => p.Name).FirstOrDefaultAsync(ct);
            nameInMail = MailDirectoryRules.CleanDisplayName(used);
            name = nameInMail ?? MailDirectoryRules.NameFromAddress(addresses[0]);
        }
        var title = MailDirectoryRules.NormalizeTitle(split.Title);
        int? companyId = null;
        foreach (var address in addresses)
        {
            (companyId, _) = await MailDirectoryStore.CompanyForDomainAsync(db, MailDirectoryRules.DomainOf(address), create: true, now, ct,
                audited: true, actor);
            if (companyId is not null) break;
        }
        var created = new Person
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            Title = title,
            CompanyId = companyId,
            Status = DirectoryStatus.Confirmed,
            NameSetByUser = nameGiven,
            NameMadeFromAddress = !nameGiven && nameInMail is null,
            TitleSetByUser = title is not null,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.People.Add(created);
        await db.SaveChangesWithAuditAsync(actor, ct);

        foreach (var address in moving)
        {
            address.PersonId = created.Id;
            address.Source = PersonAddressSource.User;
        }
        // The split-off person's name is theirs now, not an alias of the person they left (as a merge may have made it).
        var kept = MailDirectoryRules.SplitLines(person.Aliases).Where(a => MailDirectoryRules.NameKey(a) != created.NameKey).ToList();
        person.Aliases = MailDirectoryRules.JoinLines(kept);
        person.AliasKeys = MailDirectoryRules.AliasKeysOf(kept);
        person.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync(actor, ct);
        // The emails of the moved addresses go with them, including notices sent for those addresses and
        // calendar notices whose organizer is one of them (matched by the organizer's address).
        var organized = (await db.MessageParticipants.AsNoTracking()
                .Where(p => p.PersonId == personId && p.Via != null && p.MailMessage.Kind == MailKind.Meeting && p.MailMessage.KindDetailsJson != null)
                .Select(p => new { p.Id, p.MailMessage.KindDetailsJson }).ToListAsync(ct))
            .Where(p => OrganizerAddress(p.KindDetailsJson) is { } organizer && addresses.Contains(organizer)).Select(p => p.Id).ToList();
        await db.MessageParticipants
            .Where(p => p.PersonId == personId && (addresses.Contains(p.Address)
                || (p.Via != null && p.MailMessage.ActorAddress != null && addresses.Contains(p.MailMessage.ActorAddress))
                || organized.Contains(p.Id)))
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PersonId, created.Id).SetProperty(p => p.UpdatedAt, now), ct);
        await transaction.CommitAsync(ct);
        return new PersonSplitResult(await PersonDetailAsync(db, personId, ct), await PersonDetailAsync(db, created.Id, ct));
    }

    /// <summary>The organizer address a calendar notice's details name, lower case, or null.</summary>
    private static string? OrganizerAddress(string? kindDetailsJson)
    {
        if (string.IsNullOrWhiteSpace(kindDetailsJson)) return null;
        try
        {
            using var details = System.Text.Json.JsonDocument.Parse(kindDetailsJson);
            return details.RootElement.TryGetProperty("organizerAddress", out var organizer) && organizer.GetString() is { Length: > 0 } address
                ? address.Trim().ToLowerInvariant() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public async Task<DirectoryTimelinePage> GetPersonTimelineAsync(int personId, TimelineQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.People.AnyAsync(p => p.Id == personId, ct)) throw new PersonNotFoundException(personId);
        return await TimelineAsync(db, p => p.PersonId == personId, query, ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private async Task<PersonDetail> PersonDetailAsync(AppDbContext db, int personId, CancellationToken ct)
    {
        var person = await db.People.AsNoTracking().Include(p => p.Company).Include(p => p.Addresses)
            .FirstOrDefaultAsync(p => p.Id == personId, ct) ?? throw new PersonNotFoundException(personId);
        var stats = (await PersonStatsAsync(db, [personId], null, ct)).GetValueOrDefault(personId);
        var ties = await db.ProjectTies.AsNoTracking().Where(t => t.PersonId == personId)
            .ToDictionaryAsync(t => t.ProjectId, t => t.Id, ct);
        var projects = await ProjectsOfAsync(db, MailDirectoryQueries.MessageIdsForPerson(db, personId), ties, [], ct);
        var nameKey = person.NameKey;
        var aliasKey = "|" + nameKey + "|";
        var keys = NameKeysOf(person).ToList();
        var duplicates = await db.People.AsNoTracking().Include(p => p.Company)
            .Where(p => p.Id != personId && (keys.Contains(p.NameKey) || (p.AliasKeys != null && p.AliasKeys.Contains(aliasKey))))
            .OrderBy(p => p.NameKey).ThenBy(p => p.Id).Take(10).ToListAsync(ct);
        return new PersonDetail(
            person.Id,
            person.Name,
            person.Title,
            person.Status.ToString(),
            CompanyRefOf(person.Company),
            MailDirectoryRules.SplitLines(person.Aliases),
            person.Addresses.OrderBy(a => a.Address, StringComparer.Ordinal)
                .Select(a => new PersonAddressView(a.Address, a.Source.ToString(), !MailDirectoryRules.IsWorkDomain(a.Domain), a.CreatedAt)).ToList(),
            person.NameSetByUser,
            person.TitleSetByUser,
            person.CompanySetByUser,
            stats?.Count ?? 0,
            stats?.First,
            stats?.Last,
            projects,
            duplicates.Select(PersonRefOf).ToList(),
            person.CreatedAt,
            person.UpdatedAt);
    }

    private static PersonSummary ToSummary(Person person, EntryStats? stats) =>
        new(person.Id, person.Name, person.Title, person.Status.ToString(), CompanyRefOf(person.Company),
            person.Addresses.Select(a => a.Address).Order(StringComparer.Ordinal).ToList(), stats?.Count ?? 0, stats?.Last);

    /// <summary>The person's name key and alias keys.</summary>
    private static HashSet<string> NameKeysOf(Person person)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { person.NameKey };
        foreach (var alias in MailDirectoryRules.SplitLines(person.Aliases)) keys.Add(MailDirectoryRules.NameKey(alias));
        keys.Remove("");
        return keys;
    }

    private static List<string> NormalizeAddresses(IReadOnlyList<string>? addresses)
    {
        var result = new List<string>();
        foreach (var raw in addresses ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var address = MailAddressing.NormalizeAddress(raw);
            if (MailClassifier.IsAutomatedAddress(address))
                throw new ValidationException($"{address} is a no-reply or notification address, not a person's.");
            if (!result.Contains(address)) result.Add(address);
        }
        if (result.Count > MailDirectoryRules.MaxListEntries) throw new ValidationException($"At most {MailDirectoryRules.MaxListEntries} addresses at a time.");
        return result;
    }

    private static async Task EnsureAddressesFreeAsync(AppDbContext db, IReadOnlyList<string> addresses, int? exceptPersonId, CancellationToken ct)
    {
        if (addresses.Count == 0) return;
        var owners = await db.PersonAddresses.AsNoTracking().Where(a => addresses.Contains(a.Address) && a.PersonId != exceptPersonId)
            .Select(a => new { a.Address, a.Person.Name }).ToListAsync(ct);
        if (owners.Count > 0)
            throw new ValidationException($"{owners[0].Address} already belongs to {owners[0].Name}. Merge the two people instead.");
    }
}
