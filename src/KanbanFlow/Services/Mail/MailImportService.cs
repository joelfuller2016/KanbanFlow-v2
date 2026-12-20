using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace KanbanFlow.Services.Mail;

/// <summary>One email to store for an account. <see cref="ProviderMessageId"/> defaults to <c>import:</c> plus the content hash.</summary>
public sealed record MailImportRequest(
    int AccountId,
    byte[] Raw,
    string? ProviderMessageId = null,
    string? ProviderThreadId = null,
    IReadOnlyCollection<string>? Labels = null,
    string? WebLink = null,
    DateTime? FallbackSentAtUtc = null);

public sealed record MailImportResult(int MessageId, bool CreatedMessage, bool AddedSource, int? ConversationId);

/// <summary>Another copy of an email the account already holds: the provider's id for it, its thread, labels and web link.</summary>
public sealed record MailSourceCopy(string ProviderMessageId, string? ProviderThreadId, IReadOnlyCollection<string> Labels, string? WebLink);

/// <summary>An uploaded file: one .eml email, or an .mbox file holding many.</summary>
public sealed record MailUploadFile(string FileName, Stream Content);

public sealed record MailFileImportResult(int AccountId, int BindingId, int Imported, int AlreadyStored, int Failed, IReadOnlyList<string> Errors);

public interface IMailImportService
{
    /// <summary>Stores one email for an account: once per email, with a source row per account, in a conversation.</summary>
    Task<MailImportResult> ImportAsync(MailImportRequest request, CancellationToken ct = default);

    /// <summary>
    /// Replaces the stored labels of an account's emails, by provider message id, when the provider
    /// reports a label change. Returns how many stored emails changed.
    /// </summary>
    Task<int> UpdateSourceLabelsAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyList<string>> labelsByProviderId,
        CancellationToken ct = default);

    /// <summary>
    /// Adds labels to an account's stored emails, by Message-ID, when the provider shows the same email in
    /// another folder (a note to self in Inbox and Sent). Returns how many stored emails changed.
    /// </summary>
    Task<int> AddSourceLabelsAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyCollection<string>> labelsByMessageId,
        CancellationToken ct = default);

    /// <summary>
    /// Records another copy of an email the account already holds, found by Message-ID, as a source of that email with
    /// the copy's own labels: the provider lists the same email under a second id, as Outlook does for a note to self in
    /// Inbox and Sent Items. Later changes to that copy (its Outlook categories) then replace that copy's labels like any
    /// stored email's. Nothing is downloaded. Returns false when the account holds no email with that Message-ID.
    /// </summary>
    Task<bool> AddSourceCopyAsync(int accountId, string messageIdHeader, MailSourceCopy copy, CancellationToken ct = default);

    /// <summary>
    /// Updates the labels of emails the account already holds, by provider message id, when the provider lists
    /// them again (moved to another folder, or their Outlook categories changed). The folder labels in
    /// <paramref name="folderLabels"/> stay; every other label is replaced by the labels given for the email:
    /// those of the folder it is in now, which join its folder labels, and its current categories. Returns how
    /// many stored emails changed.
    /// </summary>
    Task<int> ReplaceSourceCategoriesAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyCollection<string>> labelsByProviderId,
        IReadOnlyCollection<string> folderLabels,
        CancellationToken ct = default);

    /// <summary>
    /// Imports uploaded .eml and .mbox files into a project's mailbox. The account is found by
    /// address, or created as import-only, and bound to the project when it is not yet.
    /// </summary>
    Task<MailFileImportResult> ImportFilesAsync(int projectId, string accountAddress, IReadOnlyList<MailUploadFile> files,
        string? actor, CancellationToken ct = default);
}

/// <summary>
/// The one write path for email content (KF-37). Every provider and the file import call it, so
/// dedupe, direction, kinds and conversation grouping behave the same however mail arrives.
/// </summary>
public sealed class MailImportService(
    IDbContextFactory<AppDbContext> dbFactory,
    MailStorage storage,
    MailHtmlSanitizer sanitizer,
    IMailAccountService accounts,
    IMailDirectoryMatcher directory,
    TimeProvider time) : IMailImportService
{
    /// <summary>The audit actor of changes the import makes on its own, such as moving links when conversations merge.</summary>
    public const string SystemActor = "KanbanFlow";

    /// <summary>Messages with the same subject within this window may join a conversation without reply headers.</summary>
    private static readonly TimeSpan SubjectWindow = TimeSpan.FromDays(45);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<int> UpdateSourceLabelsAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyList<string>> labelsByProviderId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(labelsByProviderId);
        if (labelsByProviderId.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = labelsByProviderId.Keys.ToList();
        var changed = 0;
        foreach (var source in await db.MailMessageSources.Where(s => s.MailAccountId == accountId && ids.Contains(s.ProviderMessageId)).ToListAsync(ct))
        {
            var key = MailAddressing.LabelsKey(labelsByProviderId[source.ProviderMessageId]);
            if (source.Labels == key) continue;
            source.Labels = key;
            changed++;
        }
        await db.SaveChangesAsync(ct);
        return changed;
    }

    public async Task<int> AddSourceLabelsAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyCollection<string>> labelsByMessageId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(labelsByMessageId);
        if (labelsByMessageId.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = labelsByMessageId.Keys.ToList();
        var sources = await db.MailMessageSources.Include(s => s.MailMessage)
            .Where(s => s.MailAccountId == accountId && s.MailMessage.MessageIdHeader != null && ids.Contains(s.MailMessage.MessageIdHeader))
            .ToListAsync(ct);
        var changed = 0;
        foreach (var source in sources)
        {
            var merged = MailAddressing.LabelsFromKey(source.Labels).Union(labelsByMessageId[source.MailMessage.MessageIdHeader!], StringComparer.OrdinalIgnoreCase)
                .ToList();
            var key = MailAddressing.LabelsKey(merged);
            if (source.Labels == key) continue;
            source.Labels = key;
            changed++;
        }
        await db.SaveChangesAsync(ct);
        return changed;
    }

    public async Task<bool> AddSourceCopyAsync(int accountId, string messageIdHeader, MailSourceCopy copy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageIdHeader);
        ArgumentNullException.ThrowIfNull(copy);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var held = await db.MailMessageSources.AsNoTracking()
            .Where(s => s.MailAccountId == accountId && s.MailMessage.MessageIdHeader == messageIdHeader)
            .OrderBy(s => s.Id).Select(s => new { s.MailMessageId, s.Direction }).FirstOrDefaultAsync(ct);
        if (held is null) return false;
        if (await db.MailMessageSources.AnyAsync(s => s.MailAccountId == accountId && s.ProviderMessageId == copy.ProviderMessageId, ct)) return true;
        db.MailMessageSources.Add(new MailMessageSource
        {
            MailMessageId = held.MailMessageId,
            MailAccountId = accountId,
            ProviderMessageId = copy.ProviderMessageId,
            ProviderThreadId = string.IsNullOrWhiteSpace(copy.ProviderThreadId) ? null : copy.ProviderThreadId.Trim(),
            Labels = MailAddressing.LabelsKey(copy.Labels),
            WebLink = copy.WebLink,
            Direction = held.Direction, // the same email in the same account: the same sender
            ImportedAt = time.GetUtcNow().UtcDateTime
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // Another writer recorded the same copy first.
        }
        return true;
    }

    public async Task<int> ReplaceSourceCategoriesAsync(int accountId, IReadOnlyDictionary<string, IReadOnlyCollection<string>> labelsByProviderId,
        IReadOnlyCollection<string> folderLabels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(labelsByProviderId);
        ArgumentNullException.ThrowIfNull(folderLabels);
        if (labelsByProviderId.Count == 0) return 0;
        var folders = folderLabels.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = labelsByProviderId.Keys.ToList();
        var changed = 0;
        foreach (var source in await db.MailMessageSources.Where(s => s.MailAccountId == accountId && ids.Contains(s.ProviderMessageId)).ToListAsync(ct))
        {
            var labels = MailAddressing.LabelsFromKey(source.Labels).Where(folders.Contains)
                .Union(labelsByProviderId[source.ProviderMessageId], StringComparer.OrdinalIgnoreCase).ToList();
            var key = MailAddressing.LabelsKey(labels);
            if (source.Labels == key) continue;
            source.Labels = key;
            changed++;
        }
        await db.SaveChangesAsync(ct);
        return changed;
    }

    /// <summary>The provider id of a source made by importing a file, followed by the email's content hash.</summary>
    private const string FileImportPrefix = "import:";

    public async Task<MailImportResult> ImportAsync(MailImportRequest request, CancellationToken ct = default)
    {
        var result = await StoreAsync(request, ct);
        // KF-39: match the senders and recipients to people and companies once the email is stored.
        if (result.AddedSource) await directory.MatchImportedMessageAsync(result.MessageId, ct);
        return result;
    }

    private async Task<MailImportResult> StoreAsync(MailImportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Raw is null || request.Raw.Length == 0)
            throw new ValidationException("The email is empty.");
        var hash = MailStorage.HashOf(request.Raw);
        var providerId = string.IsNullOrWhiteSpace(request.ProviderMessageId) ? FileImportPrefix + hash : request.ProviderMessageId.Trim();
        var parsed = MailMessageParser.Parse(request.Raw);

        for (var attempt = 0; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId, ct)
                ?? throw new MailAccountNotFoundException(request.AccountId);
            var known = await db.MailMessageSources.AsNoTracking()
                .Where(s => s.MailAccountId == account.Id && s.ProviderMessageId == providerId)
                .Select(s => new { s.MailMessageId, s.MailMessage.ConversationId })
                .FirstOrDefaultAsync(ct);
            if (known is not null)
                return new(known.MailMessageId, false, false, known.ConversationId);

            var own = MailAddressing.OwnAddresses(account);
            var direction = parsed.From is { } from && own.Contains(from.Address) ? MailDirection.Outbound : MailDirection.Inbound;
            var source = new MailMessageSource
            {
                MailAccountId = account.Id,
                ProviderMessageId = providerId,
                ProviderThreadId = string.IsNullOrWhiteSpace(request.ProviderThreadId) ? null : request.ProviderThreadId.Trim(),
                Labels = MailAddressing.LabelsKey(request.Labels),
                WebLink = request.WebLink,
                Direction = direction,
                ImportedAt = time.GetUtcNow().UtcDateTime
            };

            var existing = parsed.MessageId is { } messageId
                ? await db.MailMessages.FirstOrDefaultAsync(m => m.MessageIdHeader == messageId, ct)
                : await db.MailMessages.FirstOrDefaultAsync(m => m.MessageIdHeader == null && m.ContentHash == hash, ct);

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                if (existing is not null)
                {
                    // A file imported into an account that then syncs the same email (or the reverse) is that email again: the
                    // provider's copy takes over the file's source, with its id, thread, labels and link, and a file of an email
                    // the account holds adds nothing, so the email is never counted twice. Two provider copies of one email,
                    // such as the same email in two folders of a mailbox, stay two sources: each provider tracks its own copy.
                    var held = await db.MailMessageSources.Where(s => s.MailMessageId == existing.Id && s.MailAccountId == account.Id).ToListAsync(ct);
                    var fileImport = providerId.StartsWith(FileImportPrefix, StringComparison.Ordinal);
                    var heldFile = held.FirstOrDefault(s => s.ProviderMessageId.StartsWith(FileImportPrefix, StringComparison.Ordinal));
                    if (held.Count > 0 && (fileImport || heldFile is not null))
                    {
                        if (!fileImport && heldFile is not null)
                        {
                            heldFile.ProviderMessageId = providerId;
                            heldFile.ProviderThreadId = source.ProviderThreadId;
                            heldFile.Labels = source.Labels;
                            heldFile.WebLink = source.WebLink;
                            await db.SaveChangesAsync(ct);
                            await AssignConversationAsync(db, existing, parsed, account.Id, heldFile.ProviderThreadId, own, ct);
                        }
                        await transaction.CommitAsync(ct);
                        return new(existing.Id, false, false, existing.ConversationId);
                    }
                    source.MailMessageId = existing.Id;
                    db.MailMessageSources.Add(source);
                    await db.SaveChangesAsync(ct);
                    // A source from another account can carry a thread id that ties conversations together.
                    await AssignConversationAsync(db, existing, parsed, account.Id, source.ProviderThreadId, own, ct);
                    await transaction.CommitAsync(ct);
                    return new(existing.Id, false, true, existing.ConversationId);
                }

                var message = await BuildMessageAsync(db, parsed, request, hash, ct);
                message.Sources.Add(source);
                db.MailMessages.Add(message);
                await db.SaveChangesAsync(ct);
                await AssignConversationAsync(db, message, parsed, account.Id, source.ProviderThreadId, own, ct);
                await transaction.CommitAsync(ct);
                return new(message.Id, true, true, message.ConversationId);
            }
            catch (DbUpdateException ex) when (attempt == 0 && ex.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                // Another writer stored this email or this source first. Read it again; the next
                // pass finds it and only adds what is still missing.
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }
    }

    public async Task<MailFileImportResult> ImportFilesAsync(int projectId, string accountAddress, IReadOnlyList<MailUploadFile> files,
        string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) throw new ValidationException("Choose at least one .eml or .mbox file.");
        var address = MailAddressing.NormalizeAddress(accountAddress);
        var binding = await accounts.EnsureBindingForImportAsync(projectId, address, actor, ct);
        int imported = 0, already = 0, failed = 0;
        var errors = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.FileName ?? "upload");
            try
            {
                foreach (var raw in await ReadMessagesAsync(file, ct))
                {
                    try
                    {
                        var result = await ImportAsync(new MailImportRequest(binding.Account.Id, raw), ct);
                        if (result.AddedSource) imported++; else already++;
                    }
                    catch (ValidationException ex)
                    {
                        failed++;
                        errors.Add($"{name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException or ValidationException or InvalidDataException)
            {
                failed++;
                errors.Add($"{name}: {ex.Message}");
            }
        }
        return new(binding.Account.Id, binding.Id, imported, already, failed, errors);
    }

    private static async Task<List<byte[]>> ReadMessagesAsync(MailUploadFile file, CancellationToken ct)
    {
        var extension = Path.GetExtension(file.FileName ?? "").ToLowerInvariant();
        using var buffer = new MemoryStream();
        await file.Content.CopyToAsync(buffer, ct);
        if (extension is ".mbox" or ".mbx")
        {
            buffer.Position = 0;
            var parser = new MimeParser(buffer, MimeFormat.Mbox);
            var messages = new List<byte[]>();
            while (!parser.IsEndOfStream)
            {
                ct.ThrowIfCancellationRequested();
                var message = await parser.ParseMessageAsync(ct);
                using var one = new MemoryStream();
                await message.WriteToAsync(one, ct);
                messages.Add(one.ToArray());
            }
            if (messages.Count == 0) throw new ValidationException("The .mbox file holds no emails.");
            return messages;
        }
        if (extension is ".eml" or "")
            return [buffer.ToArray()];
        throw new ValidationException($"'{extension}' files are not email. Upload .eml or .mbox files.");
    }

    private async Task<MailMessage> BuildMessageAsync(AppDbContext db, ParsedMail parsed, MailImportRequest request, string hash, CancellationToken ct)
    {
        var classification = MailClassifier.Classify(parsed);
        var rawPath = await storage.SaveRawAsync(hash, request.Raw, ct);
        var message = new MailMessage
        {
            MessageIdHeader = parsed.MessageId,
            ContentHash = hash,
            InReplyTo = parsed.InReplyTo,
            References = parsed.References.Count == 0 ? null : string.Join(' ', parsed.References),
            Subject = parsed.Subject,
            FromAddress = parsed.From?.Address,
            FromName = parsed.From?.Name,
            SenderAddress = parsed.SenderAddress,
            ToJson = JsonSerializer.Serialize(parsed.To.Select(a => new { name = a.Name, address = a.Address }), Json),
            CcJson = JsonSerializer.Serialize(parsed.Cc.Select(a => new { name = a.Name, address = a.Address }), Json),
            ReplyToJson = parsed.ReplyTo.Count == 0 ? null
                : JsonSerializer.Serialize(parsed.ReplyTo.Select(a => new { name = a.Name, address = a.Address }), Json),
            ParticipantsKey = MailAddressing.ParticipantsKey(parsed.ParticipantAddresses),
            SentAt = parsed.SentAtUtc ?? request.FallbackSentAtUtc ?? time.GetUtcNow().UtcDateTime,
            Snippet = MailMessageParser.Snippet(parsed.TextBody),
            BodyText = parsed.TextBody,
            BodyHtml = sanitizer.Sanitize(parsed.HtmlBody),
            Kind = classification.Kind,
            KindDetailsJson = classification.DetailsJson,
            ActorName = classification.ActorName,
            ActorVia = classification.ActorVia,
            ActorAddress = await ResolveActorAddressAsync(db, classification.ActorName, ct),
            AttachmentCount = parsed.Attachments.Count(a => !a.IsInline),
            RawPath = rawPath,
            RawSize = request.Raw.LongLength,
            ImportedAt = time.GetUtcNow().UtcDateTime
        };
        for (var i = 0; i < parsed.Attachments.Count; i++)
        {
            var attachment = parsed.Attachments[i];
            message.Attachments.Add(new MailAttachment
            {
                FileName = MailStorage.AttachmentName(attachment.FileName),
                ContentType = attachment.ContentType,
                Size = attachment.Content.LongLength,
                ContentId = attachment.ContentId,
                IsInline = attachment.IsInline,
                StoredPath = await storage.SaveAttachmentAsync(hash, i, attachment.FileName, attachment.Content, ct),
                Sha256 = MailStorage.HashOf(attachment.Content)
            });
        }
        return message;
    }

    /// <summary>The address of the person behind a "Name (via App)" notice, from earlier mail they sent.</summary>
    private static async Task<string?> ResolveActorAddressAsync(AppDbContext db, string? actorName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actorName)) return null;
        var name = actorName.Trim().ToLower();
        return await db.MailMessages.AsNoTracking()
            .Where(m => m.FromName != null && m.FromName.ToLower() == name && m.ActorVia == null && m.FromAddress != null)
            .OrderByDescending(m => m.SentAt)
            .Select(m => m.FromAddress)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Puts the email in a conversation: the provider thread id first, then reply headers in either
    /// direction, then the same subject with a shared participant other than the mailbox owner.
    /// Conversations that turn out to be one are merged into the oldest.
    /// </summary>
    private static async Task AssignConversationAsync(AppDbContext db, MailMessage message, ParsedMail parsed, int accountId,
        string? threadId, HashSet<string> ownAddresses, CancellationToken ct)
    {
        var candidates = new HashSet<int>();
        if (message.ConversationId is int current) candidates.Add(current);
        if (threadId is not null)
        {
            candidates.UnionWith(await db.MailMessageSources.AsNoTracking()
                .Where(s => s.MailAccountId == accountId && s.ProviderThreadId == threadId && s.MailMessageId != message.Id
                    && s.MailMessage.ConversationId != null)
                .Select(s => s.MailMessage.ConversationId!.Value)
                .ToListAsync(ct));
        }

        var referenced = parsed.References.Append(parsed.InReplyTo).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (referenced.Count > 0)
        {
            candidates.UnionWith(await db.MailMessages.AsNoTracking()
                .Where(m => m.Id != message.Id && m.MessageIdHeader != null && referenced.Contains(m.MessageIdHeader) && m.ConversationId != null)
                .Select(m => m.ConversationId!.Value)
                .ToListAsync(ct));
        }

        if (message.MessageIdHeader is { } ownId)
        {
            var padded = " " + ownId + " ";
            candidates.UnionWith(await db.MailMessages.AsNoTracking()
                .Where(m => m.Id != message.Id && m.ConversationId != null
                    && (m.InReplyTo == ownId || (m.References != null && (" " + m.References + " ").Contains(padded))))
                .Select(m => m.ConversationId!.Value)
                .ToListAsync(ct));
        }

        var subjectKey = MailMessageParser.SubjectKey(parsed.Subject);
        if (candidates.Count == 0 && subjectKey.Length >= 4)
        {
            var others = parsed.ParticipantAddresses.Where(a => !ownAddresses.Contains(a)).ToList();
            if (others.Count > 0)
            {
                var earliest = message.SentAt - SubjectWindow;
                var latest = message.SentAt + SubjectWindow;
                var sameSubject = await db.MailConversations.AsNoTracking()
                    .Where(c => c.SubjectKey == subjectKey && c.LastMessageAt >= earliest && c.FirstMessageAt <= latest)
                    .OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(ct);
                foreach (var conversationId in sameSubject)
                {
                    var keys = await db.MailMessages.AsNoTracking().Where(m => m.ConversationId == conversationId)
                        .Select(m => m.ParticipantsKey).ToListAsync(ct);
                    if (keys.Any(k => others.Any(a => k.Contains("|" + a + "|", StringComparison.Ordinal))))
                    {
                        candidates.Add(conversationId);
                        break;
                    }
                }
            }
        }

        int target;
        if (candidates.Count == 0)
        {
            var conversation = new MailConversation
            {
                Subject = parsed.Subject,
                SubjectKey = subjectKey,
                FirstMessageAt = message.SentAt,
                LastMessageAt = message.SentAt,
                MessageCount = 1
            };
            db.MailConversations.Add(conversation);
            await db.SaveChangesAsync(ct);
            target = conversation.Id;
        }
        else
        {
            target = candidates.Min();
            var merged = candidates.Where(id => id != target).ToList();
            if (merged.Count > 0)
            {
                await db.MailMessages.Where(m => m.ConversationId != null && merged.Contains(m.ConversationId.Value))
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.ConversationId, target), ct);
                // Links on a merged conversation now cover the conversation it joined (KF-38). They are
                // project settings, so the move is recorded in the project's and task's history.
                var moved = await db.MailLinks.Where(l => l.MailConversationId != null && merged.Contains(l.MailConversationId.Value)).ToListAsync(ct);
                if (moved.Count > 0)
                {
                    // The joined conversation may have links of its own. One stays per project, task and feature,
                    // and where a "not this project" mark meets a link the latest decision wins, judged on the
                    // links' own times. A move keeps each link's time, the time of its decision, so the order in which
                    // conversations join never changes which decision is the latest.
                    var existing = await db.MailLinks.Where(l => l.MailConversationId == target && l.MailMessageId == null).ToListAsync(ct);
                    var redundant = MailLinkMerge.Redundant(existing.Concat(moved)).ToHashSet();
                    db.MailLinks.RemoveRange(redundant);
                    foreach (var link in moved.Where(l => !redundant.Contains(l)))
                        link.MailConversationId = target;
                    await db.SaveChangesWithAuditAsync(SystemActor, ct);
                }
                await db.MailConversations.Where(c => merged.Contains(c.Id)).ExecuteDeleteAsync(ct);
            }
        }

        if (message.ConversationId != target)
        {
            message.ConversationId = target;
            await db.SaveChangesAsync(ct);
        }
        await RefreshConversationAsync(db, target, ct);
    }

    internal static async Task RefreshConversationAsync(AppDbContext db, int conversationId, CancellationToken ct)
    {
        var messages = await db.MailMessages.AsNoTracking().Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .Select(m => new { m.Subject, m.SentAt })
            .ToListAsync(ct);
        if (messages.Count == 0) return;
        var first = messages[0];
        var subject = first.Subject;
        var subjectKey = MailMessageParser.SubjectKey(subject);
        var firstAt = first.SentAt;
        var lastAt = messages[^1].SentAt;
        var count = messages.Count;
        var now = DateTime.UtcNow;
        await db.MailConversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.Subject, subject)
            .SetProperty(c => c.SubjectKey, subjectKey)
            .SetProperty(c => c.FirstMessageAt, firstAt)
            .SetProperty(c => c.LastMessageAt, lastAt)
            .SetProperty(c => c.MessageCount, count)
            .SetProperty(c => c.UpdatedAt, now), ct);
    }
}
