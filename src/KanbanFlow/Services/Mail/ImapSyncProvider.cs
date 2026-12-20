using System.Globalization;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MimeKit.Utils;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// The IMAP sync loop (KF-43), after job-email-tracker's <c>ImapScanner</c>: it reads INBOX and the
/// Sent folder newest first, skips what the account already holds, and changes nothing in the mailbox.
/// Each folder's UIDVALIDITY and last UID are the cursor: a later run lists only higher UIDs, and a new
/// UIDVALIDITY lists the folder again. The cursor is saved only after every download succeeded.
/// </summary>
public sealed class ImapSyncProvider(
    IImapMailClientFactory clients,
    MailCredentialProtector protector,
    IMailImportService importer,
    IDbContextFactory<AppDbContext> dbFactory,
    ILogger<ImapSyncProvider> logger) : IMailSyncProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public MailProvider Provider => MailProvider.Imap;

    public async Task<MailSyncOutcome> SyncAsync(MailAccount account, DateTime? earliestStartDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        var settings = ImapConnectionSettings.Read(account.ProviderSettings)
            ?? throw new MailSyncException("This IMAP account has no server settings. Enter them under IMAP settings in Project Settings.");
        var password = protector.UnprotectImapPassword(account.ProtectedCredential)
            ?? throw new MailSyncException("This IMAP account has no saved password. Enter it under IMAP settings in Project Settings.");

        var scope = ScopeKey(settings, earliestStartDate);
        var state = ReadState(account.SyncState);
        var savedFolders = state.Scope == scope ? state.Folders ?? [] : [];
        var (known, held) = await MailSyncKit.HeldAsync(dbFactory, account.Id, ct);
        var alsoLabeled = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        int listed = 0, downloaded = 0, alreadyStored = 0, gone = 0, skipped = 0, unreadable = 0;
        var incremental = true;
        var newFolders = new Dictionary<string, ImapFolderState>(StringComparer.Ordinal);
        await using var client = clients.Create();
        await client.ConnectAsync(settings, password.Password, ct);
        foreach (var folder in await client.ListSyncFoldersAsync(ct))
        {
            var open = await client.OpenReadOnlyAsync(folder.FullName, ct);
            var saved = savedFolders.GetValueOrDefault(folder.Role);
            var resume = saved is not null && saved.UidValidity == open.UidValidity
                && string.Equals(saved.FullName, open.FullName, StringComparison.Ordinal);
            if (saved is not null && !resume)
                logger.LogInformation("[mail] IMAP folder {Folder} of {Address} changed (UIDVALIDITY); listing it again.", open.FullName, account.Address);
            incremental &= resume;
            var afterUid = resume ? saved!.LastUid : 0;
            var messages = (await client.ListMessagesAsync(afterUid, resume ? null : earliestStartDate, ct))
                .OrderByDescending(m => m.Uid).ToList();
            listed += messages.Count;
            var lastUid = afterUid;
            var labels = new[] { folder.Role, open.FullName };
            foreach (var message in messages)
            {
                ct.ThrowIfCancellationRequested();
                lastUid = Math.Max(lastUid, message.Uid);
                var providerId = ProviderMessageId(settings, open.FullName, open.UidValidity, message.Uid);
                var messageId = MailSyncKit.NormalizeMessageId(message.MessageId);
                if (known.Contains(providerId) || (messageId is not null && held.Contains(messageId)))
                {
                    // The same email in INBOX and Sent keeps one record, which takes both folders' labels.
                    if (!known.Contains(providerId) && messageId is not null)
                    {
                        if (!alsoLabeled.TryGetValue(messageId, out var set))
                            alsoLabeled[messageId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.UnionWith(labels);
                    }
                    alreadyStored++;
                    continue;
                }
                if (earliestStartDate is DateTime start && message.InternalDateUtc is DateTime at && at < start)
                {
                    skipped++;
                    continue;
                }
                byte[]? raw;
                try
                {
                    raw = await client.DownloadAsync(message.Uid, ct);
                }
                catch (ImapMessageUnreadableException ex)
                {
                    // One message the server refuses must not hold up the rest: it is counted and logged, and the
                    // checkpoint still moves past it. A refused sign-in or a lost connection still stops the run.
                    unreadable++;
                    logger.LogWarning(ex, "[mail] IMAP message {Uid} of {Address} could not be downloaded.", message.Uid, account.Address);
                    continue;
                }
                if (raw is null)
                {
                    gone++;
                    continue;
                }
                try
                {
                    var threadId = await ResolveThreadIdAsync(account.Id, raw, ct);
                    await importer.ImportAsync(new MailImportRequest(account.Id, raw, providerId, threadId, labels, null, message.InternalDateUtc), ct);
                }
                catch (Exception ex) when (ex is ValidationException or FormatException or ArgumentException)
                {
                    // MimeKit reads nearly anything; an email it cannot read would fail every later sync too.
                    unreadable++;
                    logger.LogWarning("[mail] An IMAP email of {Address} could not be read and was skipped: {Reason}", account.Address, ex.Message);
                    continue;
                }
                known.Add(providerId);
                if (messageId is not null) held.Add(messageId);
                downloaded++;
            }
            newFolders[folder.Role] = new ImapFolderState(open.FullName, open.UidValidity, lastUid);
        }

        if (alsoLabeled.Count > 0)
            await importer.AddSourceLabelsAsync(account.Id, alsoLabeled.ToDictionary(p => p.Key, p => (IReadOnlyCollection<string>)p.Value), ct);

        // Checkpoint only now that every download succeeded or was counted as that message's own failure.
        var newState = JsonSerializer.Serialize(new ImapSyncState(scope, newFolders), Json);
        var summary = MailSyncKit.Summary(incremental, downloaded, alreadyStored, gone, skipped, unreadable, "the mailbox");
        return new MailSyncOutcome(listed, downloaded, alreadyStored, gone, skipped + unreadable, incremental, newState, summary);
    }

    /// <summary>
    /// An IMAP email's id for the account: the login, server and port, the folder's full name, UIDVALIDITY and
    /// UID, as IMAP promises a UID only within one named mailbox of one login on one server. Changing the
    /// login or server in the settings therefore never makes another mailbox's mail look already stored.
    /// </summary>
    internal static string ProviderMessageId(ImapConnectionSettings settings, string folder, uint uidValidity, uint uid) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Uri.EscapeDataString(settings.Username.ToLowerInvariant())}@{settings.Host.ToLowerInvariant()}:{settings.Port}/{folder}/{uidValidity}/{uid}");

    /// <summary>
    /// The conversation an IMAP email belongs to, which IMAP does not say (ported from job-email-tracker's
    /// <c>ImapScanner.ResolveThreadId</c>): the thread of the email it replies to (In-Reply-To, then
    /// References newest first) when the account holds that email; else the first reference, the
    /// thread's root, so replies synced before their root still share a thread; else its own Message-ID.
    /// </summary>
    internal async Task<string?> ResolveThreadIdAsync(int accountId, byte[] raw, CancellationToken ct)
    {
        HeaderList headers;
        using (var stream = new MemoryStream(raw, writable: false))
        {
            try
            {
                headers = await HeaderList.LoadAsync(stream, ct);
            }
            catch (FormatException)
            {
                return null; // The import reports what it cannot read.
            }
        }
        var messageId = MailSyncKit.NormalizeMessageId(MimeUtils.ParseMessageId(headers[HeaderId.MessageId] ?? ""));
        var inReplyTo = MailSyncKit.NormalizeMessageId(MimeUtils.EnumerateReferences(headers[HeaderId.InReplyTo] ?? "").FirstOrDefault());
        var references = MimeUtils.EnumerateReferences(headers[HeaderId.References] ?? "")
            .Select(MailSyncKit.NormalizeMessageId).OfType<string>().ToList();

        var replyTargets = new[] { inReplyTo }.Concat(Enumerable.Reverse(references)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (replyTargets.Count > 0)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var threads = await db.MailMessageSources.AsNoTracking()
                .Where(s => s.MailAccountId == accountId && s.ProviderThreadId != null && s.MailMessage.MessageIdHeader != null
                    && replyTargets.Contains(s.MailMessage.MessageIdHeader))
                .Select(s => new { MessageId = s.MailMessage.MessageIdHeader!, ThreadId = s.ProviderThreadId! })
                .ToListAsync(ct);
            foreach (var target in replyTargets)
            {
                if (threads.FirstOrDefault(t => t.MessageId == target) is { } found) return found.ThreadId;
            }
        }
        return references.FirstOrDefault() ?? inReplyTo ?? messageId;
    }

    /// <summary>The mailbox and start date a cursor was taken with; a different one lists the folders again.</summary>
    internal static string ScopeKey(ImapConnectionSettings settings, DateTime? earliestStartDate) =>
        $"{settings.Host}:{settings.Port}|{settings.Username.ToLowerInvariant()}|{earliestStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "all"}";

    internal static ImapSyncState ReadState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new ImapSyncState(null, null);
        try
        {
            return JsonSerializer.Deserialize<ImapSyncState>(json, Json) ?? new ImapSyncState(null, null);
        }
        catch (JsonException)
        {
            return new ImapSyncState(null, null);
        }
    }

    internal sealed record ImapSyncState(string? Scope, Dictionary<string, ImapFolderState>? Folders);

    internal sealed record ImapFolderState(string FullName, uint UidValidity, uint LastUid);
}
