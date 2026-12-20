using System.Globalization;
using System.Net;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// The Microsoft 365 sync loop (KF-43). Inbox and Sent Items each sync with a Graph delta query: the
/// first run lists the folder, later runs follow the saved delta link, and an expired link falls back
/// to listing the folder again. Each new email's MIME source comes from <c>/messages/{id}/$value</c>.
/// The delta links are saved only after every download succeeded or was counted as that email's own failure
/// (<see cref="IsThisEmailsFailure"/>). It only reads the mailbox.
/// </summary>
public sealed class MicrosoftSyncProvider(
    IHttpClientFactory httpFactory,
    MicrosoftOAuthClient oauth,
    MailCredentialProtector protector,
    IMailImportService importer,
    IDbContextFactory<AppDbContext> dbFactory,
    TimeProvider time,
    ILogger<MicrosoftSyncProvider> logger,
    GraphRequestPolicy? policy = null) : IMailSyncProvider
{
    /// <summary>
    /// The folders synced, by Graph's well-known name, with the label their emails carry. The labels
    /// are Gmail's, so one binding filter such as <c>SENT</c> fits every provider.
    /// </summary>
    internal static readonly IReadOnlyList<(string Folder, string Label)> Folders = [("inbox", "INBOX"), ("sentitems", "SENT")];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly GraphRequestPolicy _policy = policy ?? new GraphRequestPolicy();

    public MailProvider Provider => MailProvider.Microsoft365;

    public async Task<MailSyncOutcome> SyncAsync(MailAccount account, DateTime? earliestStartDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        var credential = protector.UnprotectCredential(account.ProtectedCredential)
            ?? throw new MailSyncException("This account is not connected to Microsoft. Use Connect Microsoft in Project Settings.");

        var savedCredential = account.ProtectedCredential!;
        var refreshToken = credential.RefreshToken;
        string? cachedToken = null;
        async Task<string> AccessToken(bool forceRefresh, CancellationToken token)
        {
            if (cachedToken is not null && !forceRefresh) return cachedToken;
            MicrosoftTokens fresh;
            try
            {
                fresh = await oauth.RefreshAsync(refreshToken, token);
            }
            catch (MicrosoftOAuthException ex) when (ex.Error is "invalid_grant" or "interaction_required" or "consent_required")
            {
                throw new MailSyncException("Microsoft no longer accepts this account's saved sign-in. Reconnect it in Project Settings.", ex);
            }
            catch (MicrosoftOAuthException ex) when (ex.Error is "invalid_client" or "unauthorized_client")
            {
                throw new MailSyncException($"Microsoft refused this server's app registration ({ex.Error}). Check {MicrosoftMailOptions.ClientIdVariable} and {MicrosoftMailOptions.ClientSecretVariable}.", ex);
            }
            cachedToken = fresh.AccessToken;
            if (!string.IsNullOrWhiteSpace(fresh.RefreshToken) && fresh.RefreshToken != refreshToken)
            {
                // Microsoft rotates refresh tokens. Keep the newest, unless the account was disconnected
                // or reconnected while this sync ran.
                var rotated = protector.ProtectCredential(credential with { RefreshToken = fresh.RefreshToken, ObtainedAtUtc = time.GetUtcNow().UtcDateTime });
                if (await SaveRotatedCredentialAsync(account.Id, savedCredential, rotated)) savedCredential = rotated;
                refreshToken = fresh.RefreshToken;
            }
            return cachedToken;
        }

        var graph = new MicrosoftGraphClient(httpFactory.CreateClient(MicrosoftMailOptions.HttpClientName), AccessToken);
        var since = SinceKey(earliestStartDate);
        var state = ReadState(account.SyncState);
        var savedLinks = state.Since == since ? state.DeltaLinks ?? [] : [];
        var (known, held) = await MailSyncKit.HeldAsync(dbFactory, account.Id, ct);
        // Stored mail the delta returns again (moved to another folder, or its categories changed): the labels of
        // the folders it is listed in now, and its latest categories. Then the labels of the synced folders.
        var relisted = new Dictionary<string, (HashSet<string> Folders, IReadOnlyCollection<string> Categories)>(StringComparer.Ordinal);
        var folderLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int listed = 0, downloaded = 0, alreadyStored = 0, gone = 0, skipped = 0, unreadable = 0;
        var incremental = true;
        var newLinks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (folderName, label) in Folders)
        {
            var folder = await Request(() => graph.GetFolderAsync(folderName, ct), ct);
            folderLabels.Add(label);
            folderLabels.Add(folder.DisplayName);
            var (entries, deltaLink, fromSaved) = await ListChangesAsync(graph, folderName, savedLinks.GetValueOrDefault(folderName), ct);
            incremental &= fromSaved;
            // An item can come back anywhere in a delta round, and its last entry is its current state; an entry
            // that left the folder stays stored, as sync never removes mail.
            var candidates = entries.GroupBy(e => e.Id).Select(g => g.Last()).Where(e => !e.Removed).ToList();
            listed += candidates.Count;
            foreach (var message in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var messageId = MailSyncKit.NormalizeMessageId(message.InternetMessageId);
                if (known.Contains(message.Id))
                {
                    // The delta returns stored mail again when it changed: moved here (with the same immutable id),
                    // it takes this folder's labels, and its categories follow Outlook.
                    var folders = relisted.TryGetValue(message.Id, out var earlier) ? earlier.Folders : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    folders.UnionWith([label, folder.DisplayName]);
                    relisted[message.Id] = (folders, message.Categories.ToList());
                    alreadyStored++;
                    continue;
                }
                // The same email under a second id (a note to self in Inbox and Sent Items) keeps one record; this
                // copy becomes another source of it with its own labels, so label rules see both folders, and a later
                // change to this copy's categories replaces this copy's labels as for any stored email.
                if (messageId is not null && held.Contains(messageId) && await importer.AddSourceCopyAsync(account.Id, messageId,
                        new MailSourceCopy(message.Id, message.ConversationId, [label, folder.DisplayName, .. message.Categories], message.WebLink), ct))
                {
                    known.Add(message.Id);
                    alreadyStored++;
                    continue;
                }
                if (message.IsDraft || (earliestStartDate is DateTime start && message.ReceivedAtUtc is DateTime at && at < start))
                {
                    skipped++;
                    continue;
                }
                byte[] raw;
                try
                {
                    raw = await Request(() => graph.GetMimeAsync(message.Id, ct), ct);
                }
                catch (GraphApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    gone++; // Deleted after it was listed; nothing to keep.
                    continue;
                }
                catch (GraphApiException ex) when (IsThisEmailsFailure(ex))
                {
                    // One email Microsoft refuses to give, or gives no content for, must not hold up the rest: it is
                    // counted and logged, and the delta links still move past it. A refused sign-in, throttling and
                    // outages still stop the run.
                    unreadable++;
                    logger.LogWarning(ex, "[mail] Microsoft 365 message {MessageId} of {Address} could not be downloaded.", message.Id, account.Address);
                    continue;
                }
                var labels = new List<string> { label, folder.DisplayName };
                labels.AddRange(message.Categories);
                try
                {
                    await importer.ImportAsync(new MailImportRequest(account.Id, raw, message.Id, message.ConversationId, labels, message.WebLink,
                        message.ReceivedAtUtc), ct);
                }
                catch (Exception ex) when (ex is ValidationException or FormatException or ArgumentException)
                {
                    // MimeKit reads nearly anything; an email it cannot read would fail every later sync too.
                    unreadable++;
                    logger.LogWarning("[mail] A Microsoft 365 email of {Address} could not be read and was skipped: {Reason}", account.Address, ex.Message);
                    continue;
                }
                known.Add(message.Id);
                if (messageId is not null) held.Add(messageId);
                downloaded++;
            }
            newLinks[folderName] = deltaLink;
        }

        var labelsChanged = relisted.Count == 0 ? 0 : await importer.ReplaceSourceCategoriesAsync(account.Id,
            relisted.ToDictionary(p => p.Key, p => (IReadOnlyCollection<string>)[.. p.Value.Folders, .. p.Value.Categories]), folderLabels, ct);

        // Checkpoint only now that every download succeeded or was counted as that email's own failure.
        var newState = JsonSerializer.Serialize(new MicrosoftSyncState(since, newLinks), Json);
        var summary = MailSyncKit.Summary(incremental, downloaded, alreadyStored, gone, skipped, unreadable, "Microsoft 365");
        if (labelsChanged > 0) summary = summary.TrimEnd('.') + $", labels changed on {labelsChanged}.";
        return new MailSyncOutcome(listed, downloaded, alreadyStored, gone, skipped + unreadable, incremental, newState, summary);
    }

    private async Task<(List<GraphMessageRef> Entries, string DeltaLink, bool FromSaved)> ListChangesAsync(MicrosoftGraphClient graph, string folder,
        string? savedLink, CancellationToken ct)
    {
        if (savedLink is not null)
        {
            if (Uri.TryCreate(savedLink, UriKind.Absolute, out var saved) && MicrosoftGraphClient.IsGraphUri(saved))
            {
                try
                {
                    var (entries, link) = await ReadRoundAsync(graph, saved, folder, ct);
                    return (entries, link, true);
                }
                catch (GraphApiException ex) when (IsExpiredDelta(ex))
                {
                    logger.LogInformation("[mail] The Microsoft 365 sync position for {Folder} expired; listing the folder again.", folder);
                }
            }
            else
            {
                logger.LogWarning("[mail] Ignoring a saved Microsoft 365 sync position for {Folder} that does not point at Microsoft Graph.", folder);
            }
        }
        var (all, deltaLink) = await ReadRoundAsync(graph, MicrosoftGraphClient.InitialDeltaUri(folder), folder, ct);
        return (all, deltaLink, false);
    }

    /// <summary>Follows one delta round's pages to its delta link.</summary>
    private async Task<(List<GraphMessageRef>, string)> ReadRoundAsync(MicrosoftGraphClient graph, Uri start, string folder, CancellationToken ct)
    {
        var entries = new List<GraphMessageRef>();
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        var next = start;
        while (true)
        {
            var url = next;
            var page = await Request(() => graph.GetDeltaPageAsync(url, ct), ct);
            entries.AddRange(page.Messages);
            if (!string.IsNullOrEmpty(page.DeltaLink)) return (entries, page.DeltaLink);
            if (string.IsNullOrEmpty(page.NextLink) || !Uri.TryCreate(page.NextLink, UriKind.Absolute, out var parsed))
                throw new MailSyncException($"Microsoft 365 ended the {folder} listing without a sync position; the listing is incomplete. Try the sync again.");
            if (!seenPages.Add(page.NextLink))
                throw new MailSyncException($"Microsoft 365 repeated a page of the {folder} listing; the listing is incomplete. Try the sync again.");
            next = parsed;
        }
    }

    /// <summary>
    /// A download failure that belongs to one email: Microsoft refused that message (400 or 403), or gave no content
    /// for it. A refused sign-in, throttling and outages belong to the account or the service, and stop the run. So does
    /// a timeout (408, or a body that stopped arriving): the email may be fine, and skipping it would lose it for good,
    /// because the saved delta links never list an unchanged email again. The next run asks for it again.
    /// </summary>
    internal static bool IsThisEmailsFailure(GraphApiException ex) =>
        ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
        || string.Equals(ex.Code, "emptyMime", StringComparison.Ordinal);

    /// <summary>Graph's answers for a delta link it no longer knows: 410 Gone, or a sync-state error code.</summary>
    internal static bool IsExpiredDelta(GraphApiException ex) =>
        ex.StatusCode == HttpStatusCode.Gone
        || (ex.Code is { } code && (code.Equals("syncStateNotFound", StringComparison.OrdinalIgnoreCase)
            || code.Equals("syncStateInvalid", StringComparison.OrdinalIgnoreCase)
            || code.Equals("resyncRequired", StringComparison.OrdinalIgnoreCase)));

    private async Task<bool> SaveRotatedCredentialAsync(int accountId, string expected, string rotated)
    {
        // Not cancelled with the sync: a refresh token Microsoft already rotated is worth keeping.
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        return await db.MailAccounts.Where(a => a.Id == accountId && a.ProtectedCredential == expected)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.ProtectedCredential, rotated), CancellationToken.None) == 1;
    }

    private Task<T> Request<T>(Func<Task<T>> call, CancellationToken ct) =>
        _policy.ExecuteAsync(call, wait => logger.LogInformation("[mail] Microsoft 365 limited requests; retrying in {Delay}.", wait), ct);

    /// <summary>The start date a sync position was taken with; a different one lists the folders again.</summary>
    internal static string SinceKey(DateTime? earliestStartDate) =>
        earliestStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "all";

    internal static MicrosoftSyncState ReadState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new MicrosoftSyncState(null, null);
        try
        {
            return JsonSerializer.Deserialize<MicrosoftSyncState>(json, Json) ?? new MicrosoftSyncState(null, null);
        }
        catch (JsonException)
        {
            return new MicrosoftSyncState(null, null);
        }
    }

    internal sealed record MicrosoftSyncState(string? Since, Dictionary<string, string>? DeltaLinks);
}
