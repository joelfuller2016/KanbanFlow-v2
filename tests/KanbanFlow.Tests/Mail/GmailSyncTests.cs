using System.Net;
using System.Web;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests.Mail;

public sealed class GmailSyncTests
{
    private const string Me = "projects@example.com";

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Factory = new FakeHttpClientFactory(Google);
            Protector = new MailCredentialProtector(new EphemeralDataProtectionProvider());
            var oauth = new GoogleOAuthClient(Factory, Options);
            var provider = new GmailSyncProvider(Factory, oauth, Protector, Kit.Importer, Kit.Db, NullLogger<GmailSyncProvider>.Instance,
                new GmailRequestPolicy(TimeSpan.Zero, TimeSpan.FromMilliseconds(1), maxRetries: 2));
            Sync = new MailSyncService(Kit.Db, [provider], new MailSyncLocks(), MailSyncOptions.Default, TimeProvider.System, NullLogger<MailSyncService>.Instance);
            Connection = new GmailConnectionService(Kit.Db, oauth, Options, Protector, Factory, TimeProvider.System);
        }

        public MailTestKit Kit { get; } = new();
        public FakeGoogle Google { get; } = new();
        public FakeHttpClientFactory Factory { get; }
        public GoogleMailOptions Options { get; } = new("client-id", "client-secret", "https://kanban.example.test");
        public MailCredentialProtector Protector { get; }
        public MailSyncService Sync { get; }
        public GmailConnectionService Connection { get; }

        public async Task<int> ConnectedAccountAsync(DateTime? startDate = null, string address = Me, bool syncEnabled = true)
        {
            var project = await Kit.CreateProjectAsync();
            await using var db = Kit.Db.CreateDbContext();
            var account = new MailAccount
            {
                Address = address,
                Provider = MailProvider.Gmail,
                ProtectedCredential = Protector.ProtectCredential(new StoredMailCredential("refresh-1", GoogleMailOptions.GmailReadOnlyScope, DateTime.UtcNow))
            };
            db.MailAccounts.Add(account);
            await db.SaveChangesAsync();
            await Kit.AddBindingAsync(project, account.Id, startDate, syncEnabled: syncEnabled);
            return account.Id;
        }

        public async Task<MailAccount> AccountAsync(int id)
        {
            await using var db = Kit.Db.CreateDbContext();
            return await db.MailAccounts.AsNoTracking().SingleAsync(a => a.Id == id);
        }

        public void Dispose() => Kit.Dispose();
    }

    private static byte[] Mail(string subject, string id, DateTimeOffset? date = null) =>
        SampleMail.Build("jordan.ellis@example.edu", Me, subject, messageId: id + "@example.edu", date: date);

    [Fact]
    public async Task FirstSync_ListsAllMailDownloadsEachEmailOnceAndOnlyReads()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        h.Google.Add("m2", "t1", Mail("Re: One", "two"), labels: ["INBOX", "Label_7"]);
        h.Google.Add("m3", "t3", Mail("Draft", "three"), labels: ["DRAFT"]);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(2, result.Downloaded);
        Assert.Equal(1, result.Skipped);
        Assert.False(result.Incremental);
        Assert.All(h.Google.GmailRequests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.All(h.Google.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.Equal("oauth2.googleapis.com", r.Uri.Host));
        Assert.All(h.Google.Requests.Where(r => r.Uri.Host == "gmail.googleapis.com"), r => Assert.Equal("Bearer access-from-refresh", r.Authorization));
        var listing = h.Google.GmailRequests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal));
        Assert.Equal("in:anywhere -in:drafts -in:spam", HttpUtility.ParseQueryString(listing.Uri.Query)["q"]);

        await using var db = h.Kit.Db.CreateDbContext();
        var sources = await db.MailMessageSources.OrderBy(s => s.ProviderMessageId).ToListAsync();
        Assert.Equal(["m1", "m2"], sources.Select(s => s.ProviderMessageId));
        Assert.Equal(",INBOX,Clients/Alpha,", sources[1].Labels);
        Assert.Equal($"https://mail.google.com/mail/u/?authuser={Uri.EscapeDataString(Me)}#all/t1", sources[0].WebLink);
        Assert.Single(await db.MailConversations.ToListAsync());
        var saved = await h.AccountAsync(account);
        Assert.Contains("\"historyId\":\"500\"", saved.SyncState);
        Assert.Null(saved.LastSyncError);
        Assert.Contains("2 downloaded", saved.LastSyncSummary);
    }

    [Fact]
    public async Task EmailsThatCannotBeStored_AreCounted_AndTheSyncStillDownloadsTheRestAndAdvancesItsCheckpoint()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("empty", "t1", []); // Gmail gives no content, so it cannot be read as an email
        h.Google.Add("refused", "t2", Mail("Refused", "refused"));
        h.Google.RawFailures["refused"] = (HttpStatusCode.BadRequest, -1);
        h.Google.Add("m1", "t3", Mail("One", "one"));

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, result.Downloaded);
        var saved = await h.AccountAsync(account);
        Assert.Contains("2 could not be stored", saved.LastSyncSummary);
        Assert.Contains("\"historyId\":\"500\"", saved.SyncState); // the checkpoint moved past them
    }

    [Fact]
    public async Task LaterSync_ReadsHistoryAndDownloadsOnlyNewMail()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        await h.Sync.SyncAccountAsync(account);
        h.Google.Add("m2", "t2", Mail("Two", "two"));
        h.Google.HistoryAdded.AddRange(["m1", "m2"]);
        h.Google.Requests.Clear();

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.True(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.AlreadyStored);
        Assert.DoesNotContain(h.Google.GmailRequests, r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal));
        Assert.Contains(h.Google.GmailRequests, r => r.Uri.AbsolutePath.EndsWith("/history", StringComparison.Ordinal)
            && HttpUtility.ParseQueryString(r.Uri.Query)["startHistoryId"] == "500");
        Assert.Contains("\"historyId\":\"600\"", (await h.AccountAsync(account)).SyncState);
    }

    [Fact]
    public async Task LaterSync_FollowsLabelChangesOnStoredMail_SoLabelRulesMatch()
    {
        using var h = new Harness();
        var project = await h.Kit.CreateProjectAsync("Alpha");
        await using (var db = h.Kit.Db.CreateDbContext())
        {
            var account = new MailAccount
            {
                Address = Me,
                Provider = MailProvider.Gmail,
                ProtectedCredential = h.Protector.ProtectCredential(new StoredMailCredential("refresh-1", GoogleMailOptions.GmailReadOnlyScope, DateTime.UtcNow))
            };
            db.MailAccounts.Add(account);
            await db.SaveChangesAsync();
            await h.Kit.AddBindingAsync(project, account.Id, labels: "Clients/Alpha");
        }
        var accountId = (await h.Kit.Accounts.ListAccountsAsync()).Single().Id;
        h.Google.Add("m1", "t1", Mail("Proposal", "proposal"));
        await h.Sync.SyncAccountAsync(accountId);
        Assert.Empty((await h.Kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items);

        h.Google.HistoryLabelChanges.Add(("m1", ["INBOX", "Label_7"]));
        var result = await h.Sync.SyncAccountAsync(accountId);

        Assert.True(result.Incremental);
        Assert.Contains("labels changed on 1", result.Summary);
        Assert.Single((await h.Kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items);
        Assert.Contains(h.Google.GmailRequests, r => r.Uri.Query.Contains("historyTypes=labelAdded", StringComparison.Ordinal));

        h.Google.HistoryLabelChanges.Clear();
        h.Google.HistoryLabelChanges.Add(("m1", ["INBOX"]));
        await h.Sync.SyncAccountAsync(accountId);
        Assert.Empty((await h.Kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items);
    }

    [Fact]
    public async Task LaterSync_DownloadsMailALabelChangeMakesEligible_SuchAsMailMovedOutOfSpam()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("Proposal", "proposal"), labels: ["SPAM"]);
        var first = await h.Sync.SyncAccountAsync(account);
        Assert.Equal((0, 1), (first.Downloaded, first.Skipped));

        h.Google.Messages["m1"] = h.Google.Messages["m1"] with { Labels = ["INBOX"] };
        h.Google.HistoryLabelChanges.Add(("m1", ["INBOX"]));
        var result = await h.Sync.SyncAccountAsync(account);

        Assert.True(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        await using var db = h.Kit.Db.CreateDbContext();
        Assert.Equal("Proposal", (await db.MailMessages.SingleAsync()).Subject);

        // Moved into spam instead, an email not stored stays out.
        h.Google.Add("m2", "t2", Mail("Offer", "offer"), labels: ["SPAM"]);
        h.Google.HistoryLabelChanges.Clear();
        h.Google.HistoryLabelChanges.Add(("m2", ["SPAM"]));
        var again = await h.Sync.SyncAccountAsync(account);
        Assert.Equal((0, 1), (again.Downloaded, again.Skipped));
    }

    [Fact]
    public async Task ExpiredHistory_FallsBackToAFullListingAndStillDownloadsOnlyWhatIsMissing()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        await h.Sync.SyncAccountAsync(account);
        h.Google.Add("m2", "t2", Mail("Two", "two"));
        h.Google.HistoryExpired = true;

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.False(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.AlreadyStored);
    }

    [Fact]
    public async Task FailedDownload_KeepsTheCheckpointAndTheMailAlreadySaved()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        h.Google.Add("m2", "t2", Mail("Two", "two"));
        h.Google.RawFailures["m2"] = (HttpStatusCode.InternalServerError, -1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("failed", result.Status);
        Assert.NotNull(result.Error);
        var saved = await h.AccountAsync(account);
        Assert.Null(saved.SyncState); // No checkpoint: the next sync lists everything again.
        Assert.NotNull(saved.LastSyncError);
        await using var db = h.Kit.Db.CreateDbContext();
        Assert.Equal("m1", (await db.MailMessageSources.SingleAsync()).ProviderMessageId);

        h.Google.RawFailures.Clear();
        var retry = await h.Sync.SyncAccountAsync(account);
        Assert.Equal(1, retry.Downloaded);
        Assert.Equal(1, retry.AlreadyStored);
        Assert.Null((await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task TemporaryLimitsAreRetriedAndRemovedMailIsCounted()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        h.Google.Add("m2", "t2", Mail("Two", "two"));
        h.Google.RawFailures["m1"] = (HttpStatusCode.TooManyRequests, 1);
        h.Google.RawFailures["m2"] = (HttpStatusCode.NotFound, -1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.NoLongerAvailable);
    }

    [Fact]
    public async Task StartDate_NarrowsTheQueryAndSkipsOlderMail()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync(new DateTime(2026, 12, 1));
        h.Google.Add("old", "t1", Mail("Old", "old"), new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));
        h.Google.Add("new", "t2", Mail("New", "new"), new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.Skipped);
        var listing = h.Google.GmailRequests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal));
        Assert.Equal("in:anywhere -in:drafts -in:spam after:2026/11/30", HttpUtility.ParseQueryString(listing.Uri.Query)["q"]);
    }

    [Fact]
    public async Task SyncNow_KeepsTheStartDate_WhenNoBindingSyncsInTheBackground()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync(new DateTime(2026, 12, 1), syncEnabled: false);
        h.Google.Add("old", "t1", Mail("Old", "old"), new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));
        h.Google.Add("new", "t2", Mail("New", "new"), new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.Skipped);
        var listing = h.Google.GmailRequests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal));
        Assert.Equal("in:anywhere -in:drafts -in:spam after:2026/11/30", HttpUtility.ParseQueryString(listing.Uri.Query)["q"]);
    }

    [Fact]
    public async Task AnUnexpectedError_IsSavedOnTheAccount_AndTheBackgroundPassGoesOnToTheNextAccount()
    {
        using var h = new Harness();
        var first = await h.ConnectedAccountAsync();
        // A second account, due later in the pass. Its sign-in belongs to the first address, so it fails the ordinary way.
        var second = await h.ConnectedAccountAsync(address: "second@example.com");
        var earlier = DateTime.UtcNow.AddDays(-1);
        await using (var db = h.Kit.Db.CreateDbContext())
        {
            (await db.MailAccounts.SingleAsync(a => a.Id == second)).LastSyncedAtUtc = earlier;
            await db.SaveChangesAsync();
        }
        h.Google.OnList = () => throw new IOException("The disk is full.");

        await h.Sync.SyncDueAccountsAsync();

        var failed = await h.AccountAsync(first);
        Assert.NotNull(failed.LastSyncedAtUtc);
        Assert.Contains("unexpected error", failed.LastSyncError);
        Assert.Contains("The disk is full.", failed.LastSyncError);
        var next = await h.AccountAsync(second);
        Assert.True(next.LastSyncedAtUtc > earlier, "the pass went on to the next account");
        Assert.Contains("second@example.com", next.LastSyncError);
    }

    [Fact]
    public async Task WrongGoogleAccountAndRevokedSignInAreReportedForTheUser()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.ProfileEmail = "someone.else@example.com";
        var wrong = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("failed", wrong.Status);
        Assert.Contains("someone.else@example.com", wrong.Error);

        h.Google.ProfileEmail = Me;
        h.Google.RefreshTokenRevoked = true;
        var revoked = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("failed", revoked.Status);
        Assert.Contains("Reconnect", revoked.Error);
        Assert.Contains("Reconnect", (await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task ImportOnlyAccountsAndOverlappingSyncsAreRefused()
    {
        using var h = new Harness();
        var importOnly = await h.Kit.CreateAccountAsync("files@example.com");
        await Assert.ThrowsAsync<ValidationException>(() => h.Sync.SyncAccountAsync(importOnly));

        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        h.Google.OnList = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var first = h.Sync.SyncAccountAsync(account);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(h.Sync.IsRunning(account));
        await Assert.ThrowsAsync<MailSyncBusyException>(() => h.Sync.SyncAccountAsync(account));
        release.SetResult();
        Assert.Equal("completed", (await first).Status);
    }

    [Fact]
    public async Task SyncDueAccounts_SyncsConnectedAccountsWithAnEnabledBinding()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));

        Assert.Equal(1, await h.Sync.SyncDueAccountsAsync());
        // Just synced, so not due again within the interval.
        Assert.Equal(0, await h.Sync.SyncDueAccountsAsync());
        Assert.NotNull((await h.AccountAsync(account)).LastSyncedAtUtc);
    }

    [Fact]
    public async Task BurstPasses_CheckAccountsThatJustReceivedMail_UntilTheyGoQuiet()
    {
        using var h = new Harness();
        var account = await h.ConnectedAccountAsync();
        h.Google.Add("m1", "t1", Mail("One", "one"));
        var active = new HashSet<int>();

        Assert.Equal(1, await h.Sync.SyncDueAccountsAsync(active));
        Assert.Equal([account], active);

        // Not due yet, but it just received mail, so the burst pass checks it again.
        h.Google.Add("m2", "t2", Mail("Two", "two"));
        h.Google.HistoryAdded.Add("m2");
        Assert.Equal(1, await h.Sync.SyncDueAccountsAsync(active));
        Assert.Equal([account], active);

        // Nothing new: the account leaves the burst.
        h.Google.HistoryAdded.Clear();
        Assert.Equal(0, await h.Sync.SyncDueAccountsAsync(active));
        Assert.Empty(active);
        Assert.Equal(0, await h.Sync.SyncDueAccountsAsync(active));
    }

    [Fact]
    public async Task Connect_BuildsAReadOnlyOfflineSignInWhoseStateRoundTrips()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me, provider: MailProvider.Gmail);

        var url = new Uri(await h.Connection.BeginAsync(account, "/project/5?view=board", "http://127.0.0.1:5123", CancellationToken.None));

        Assert.Equal("accounts.google.com", url.Host);
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("client-id", query["client_id"]);
        Assert.Equal("https://kanban.example.test/api/mail/oauth/google/callback", query["redirect_uri"]);
        Assert.Equal(GoogleMailOptions.GmailReadOnlyScope, query["scope"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal(Me, query["login_hint"]);
        var state = h.Protector.UnprotectState(query["state"]);
        Assert.NotNull(state);
        Assert.Equal(account, state.AccountId);
        Assert.Equal("/project/5?view=board", state.ReturnUrl);
        Assert.Null(h.Protector.UnprotectState(query["state"] + "x"));
    }

    [Theory]
    [InlineData("https://evil.example/path", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData(null, "/")]
    [InlineData("/project/3?view=board", "/project/3?view=board")]
    public void Connect_ReturnsOnlyToLocalPaths(string? requested, string expected) =>
        Assert.Equal(expected, GmailConnectionService.SafeReturnUrl(requested));

    [Fact]
    public async Task CompleteConnect_SavesTheSignInOnlyForTheMatchingGoogleAccount()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var state = new MailOAuthState(account, "/project/1", "https://kanban.example.test/api/mail/oauth/google/callback", "n");

        h.Google.ProfileEmail = "someone.else@example.com";
        await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Null((await h.AccountAsync(account)).ProtectedCredential);

        h.Google.ProfileEmail = Me;
        h.Google.OmitRefreshTokenOnExchange = true;
        await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));

        h.Google.OmitRefreshTokenOnExchange = false;
        await h.Connection.CompleteAsync(state, "good-code", CancellationToken.None);

        var saved = await h.AccountAsync(account);
        Assert.Equal(MailProvider.Gmail, saved.Provider);
        Assert.NotNull(saved.ConnectedAtUtc);
        Assert.DoesNotContain("refresh-xyz", saved.ProtectedCredential);
        Assert.Equal("refresh-xyz", h.Protector.UnprotectCredential(saved.ProtectedCredential)!.RefreshToken);
        var exchange = h.Google.Requests.Last(r => r.Uri.Host == "oauth2.googleapis.com");
        Assert.Contains("grant_type=authorization_code", exchange.Body);
        Assert.Contains("redirect_uri=https%3A%2F%2Fkanban.example.test%2Fapi%2Fmail%2Foauth%2Fgoogle%2Fcallback", exchange.Body);
        await Assert.ThrowsAsync<GoogleOAuthException>(() => h.Connection.CompleteAsync(state, "bad-code", CancellationToken.None));
    }

    [Fact]
    public async Task Connect_WithoutGoogleSettingsSaysWhatToSet()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var unconfigured = new GmailConnectionService(h.Kit.Db, new GoogleOAuthClient(h.Factory, new GoogleMailOptions(null, null, null)),
            new GoogleMailOptions(null, null, null), h.Protector, h.Factory, TimeProvider.System);

        var error = await Assert.ThrowsAsync<MailSyncException>(() => unconfigured.BeginAsync(account, "/", "http://localhost", CancellationToken.None));
        Assert.Contains(GoogleMailOptions.ClientIdVariable, error.Message);
    }
}
