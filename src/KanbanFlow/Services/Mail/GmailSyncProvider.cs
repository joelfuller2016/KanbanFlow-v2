using System.Globalization;
using System.Net;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>What one sync of an account did.</summary>
public sealed record MailSyncOutcome(int Listed, int Downloaded, int AlreadyStored, int NoLongerAvailable, int Skipped, bool Incremental,
    string? NewSyncState, string Summary, int Failed = 0);

/// <summary>
/// The Gmail sync loop (KF-37), ported from job-email-tracker's durable Gmail sync: the first run
/// lists all mail and downloads only what is missing; later runs read Gmail's history from the
/// saved history id; an expired history falls back to a full listing; and the checkpoint moves
/// only after every download succeeded. It only reads the mailbox.
/// </summary>
public sealed class GmailSyncProvider(
    IHttpClientFactory httpFactory,
    GoogleOAuthClient oauth,
    MailCredentialProtector protector,
    IMailImportService importer,
    IDbContextFactory<AppDbContext> dbFactory,
    ILogger<GmailSyncProvider> logger,
    GmailRequestPolicy? policy = null) : IMailSyncProvider
{
    private const string BaseQuery = "in:anywhere -in:drafts -in:spam";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly GmailRequestPolicy _policy = policy ?? new GmailRequestPolicy();

    public MailProvider Provider => MailProvider.Gmail;

    /// <summary>The Gmail search for an account: all mail except drafts and spam, after the earliest start date.</summary>
    public static string QueryFor(DateTime? earliestStartDate) =>
        earliestStartDate is DateTime start
            ? $"{BaseQuery} after:{start.AddDays(-1).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}"
            : BaseQuery;

    public async Task<MailSyncOutcome> SyncAsync(MailAccount account, DateTime? earliestStartDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        var credential = protector.UnprotectCredential(account.ProtectedCredential)
            ?? throw new MailSyncException("This account is not connected to Google. Use Connect Google in Project Settings.");

        string? cachedToken = null;
        async Task<string> AccessToken(bool forceRefresh, CancellationToken token)
        {
            if (cachedToken is not null && !forceRefresh) return cachedToken;
            try
            {
                cachedToken = await oauth.RefreshAccessTokenAsync(credential.RefreshToken, token);
            }
            catch (GoogleOAuthException ex) when (ex.Error is "invalid_grant" or "unauthorized_client")
            {
                throw new MailSyncException("Google no longer accepts this account's saved sign-in. Reconnect it in Project Settings.", ex);
            }
            return cachedToken;
        }

        var api = new GmailApiClient(httpFactory.CreateClient(GoogleMailOptions.HttpClientName), AccessToken);
        var profile = await Request(() => api.GetProfileAsync(ct), ct);
        if (!string.Equals(profile.EmailAddress, account.Address, StringComparison.OrdinalIgnoreCase))
            throw new MailSyncException($"The Google sign-in belongs to {profile.EmailAddress}, not {account.Address}. Reconnect with the right account.");

        var labels = (await Request(() => api.ListLabelsAsync(ct), ct)).ToDictionary(l => l.Id, l => l.Name, StringComparer.Ordinal);
        var query = QueryFor(earliestStartDate);
        var state = ReadState(account.SyncState);
        HashSet<string> known;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            known = (await db.MailMessageSources.AsNoTracking().Where(s => s.MailAccountId == account.Id)
                .Select(s => s.ProviderMessageId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }

        List<GmailMessageRef>? candidates = null;
        IReadOnlyList<GmailLabelChange> labelChanges = [];
        var storedBefore = known.ToHashSet(StringComparer.Ordinal);
        var nextHistory = profile.HistoryId;
        var incremental = false;
        if (state.HistoryId is not null && state.Query == query)
        {
            try
            {
                (candidates, labelChanges, nextHistory) = await ListChangesAsync(api, state.HistoryId, ct);
                // Mail skipped before (in spam, say) shows up again only as a label change when it is moved out:
                // it becomes a candidate too, and the checks below decide under its current labels and date.
                candidates.AddRange(labelChanges.Where(c => !known.Contains(c.Id)).Select(c => new GmailMessageRef(c.Id, null)));
                incremental = true;
            }
            catch (GmailApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                logger.LogInformation("[mail] Gmail history for {Address} expired; listing all mail again.", account.Address);
            }
        }
        candidates ??= await ListAllAsync(api, query, ct);

        int downloaded = 0, alreadyStored = 0, gone = 0, skipped = 0, failed = 0;
        foreach (var candidate in candidates.DistinctBy(c => c.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (known.Contains(candidate.Id))
            {
                alreadyStored++;
                continue;
            }
            try
            {
                GmailRawMessage raw;
                try
                {
                    raw = await Request(() => api.GetRawMessageAsync(candidate.Id, ct), ct);
                }
                catch (GmailApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    gone++; // Removed from Gmail after it was listed; nothing to keep.
                    continue;
                }
                if (raw.LabelIds.Contains("DRAFT") || raw.LabelIds.Contains("SPAM")
                    || (earliestStartDate is DateTime start && raw.InternalDateUtc is DateTime at && at < start))
                {
                    skipped++;
                    continue;
                }
                var labelNames = raw.LabelIds.Select(id => labels.GetValueOrDefault(id, id)).ToList();
                var webLink = raw.ThreadId is null ? null
                    : $"https://mail.google.com/mail/u/?authuser={Uri.EscapeDataString(account.Address)}#all/{Uri.EscapeDataString(raw.ThreadId)}";
                await importer.ImportAsync(new MailImportRequest(account.Id, raw.Raw, raw.Id, raw.ThreadId, labelNames, webLink, raw.InternalDateUtc), ct);
                known.Add(raw.Id);
                downloaded++;
            }
            catch (Exception ex) when (IsThisEmailsFailure(ex))
            {
                // One email Gmail refuses to give, or that cannot be read, must not hold up the rest: it is counted and
                // logged, and the checkpoint still moves past it. A failure of the account or of Gmail stops the run.
                failed++;
                logger.LogWarning(ex, "[mail] Gmail message {MessageId} of {Address} could not be stored.", candidate.Id, account.Address);
            }
        }

        // Labels added or removed on mail stored before this run (KF-37 review): binding label rules read
        // the stored labels, so they follow Gmail. Mail downloaded now already has its current labels.
        var relabel = labelChanges.Where(c => storedBefore.Contains(c.Id)).GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Last().LabelIds.Select(id => labels.GetValueOrDefault(id, id)).ToList(),
                StringComparer.Ordinal);
        var relabeled = relabel.Count == 0 ? 0 : await importer.UpdateSourceLabelsAsync(account.Id, relabel, ct);

        // Checkpoint only now that every download succeeded. A full listing keeps the history id
        // read before it started, so mail that arrived while it ran is caught by the next sync.
        var newState = JsonSerializer.Serialize(new GmailSyncState(nextHistory, query), Json);
        var summary = $"{(incremental ? "Checked new mail" : "Listed all mail")}: {downloaded} downloaded, {alreadyStored} already stored"
            + (gone > 0 ? $", {gone} removed from Gmail during sync" : "")
            + (skipped > 0 ? $", {skipped} drafts, spam or before the start date skipped" : "")
            + (failed > 0 ? $", {failed} could not be stored (Gmail refused them or they could not be read)" : "")
            + (relabeled > 0 ? $", labels changed on {relabeled}" : "") + ".";
        return new MailSyncOutcome(candidates.Count, downloaded, alreadyStored, gone, skipped, incremental, newState, summary, failed);
    }

    private async Task<List<GmailMessageRef>> ListAllAsync(GmailApiClient api, string query, CancellationToken ct)
    {
        var messages = new List<GmailMessageRef>();
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            var result = await Request(() => api.ListMessagesAsync(query, page, ct), ct);
            messages.AddRange(result.Messages);
            page = result.NextPageToken;
            if (page is not null && !seenPages.Add(page))
                throw new MailSyncException("Gmail repeated a page of the mailbox listing; the listing is incomplete. Try the sync again.");
        } while (page is not null);
        return messages;
    }

    private async Task<(List<GmailMessageRef>, List<GmailLabelChange>, string?)> ListChangesAsync(GmailApiClient api, string historyId,
        CancellationToken ct)
    {
        var messages = new List<GmailMessageRef>();
        var labelChanges = new List<GmailLabelChange>();
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        string? next = null;
        do
        {
            var result = await Request(() => api.ListHistoryAsync(historyId, page, ct), ct);
            messages.AddRange(result.MessagesAdded);
            labelChanges.AddRange(result.LabelChanges ?? []);
            next = result.HistoryId ?? next;
            page = result.NextPageToken;
            if (page is not null && !seenPages.Add(page))
                throw new MailSyncException("Gmail repeated a page of the mailbox history; the sync is incomplete. Try again.");
        } while (page is not null);
        return (messages, labelChanges, next ?? historyId);
    }

    /// <summary>
    /// A failure that belongs to one email: Gmail refused that message (HTTP 400) or gave no content for it, or its
    /// content could not be read or stored as an email. Sign-in, rate limits, outages and storage errors are the
    /// account's or the server's.
    /// </summary>
    private static bool IsThisEmailsFailure(Exception ex) =>
        ex is ValidationException or FormatException or ArgumentException
        || ex is GmailApiException { StatusCode: HttpStatusCode.BadRequest } or GmailApiException { Reason: "emptyRaw" };

    private Task<T> Request<T>(Func<Task<T>> call, CancellationToken ct) =>
        _policy.ExecuteAsync(call, wait => logger.LogInformation("[mail] Gmail limited requests; retrying in {Delay}.", wait), ct);

    internal static GmailSyncState ReadState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new GmailSyncState(null, null);
        try
        {
            return JsonSerializer.Deserialize<GmailSyncState>(json, Json) ?? new GmailSyncState(null, null);
        }
        catch (JsonException)
        {
            return new GmailSyncState(null, null);
        }
    }

    internal sealed record GmailSyncState(string? HistoryId, string? Query);
}
