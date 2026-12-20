using System.Net;
using System.Web;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests.Mail;

/// <summary>Microsoft 365 sync and sign-in (KF-43) against a fake identity platform and Graph.</summary>
public sealed class MicrosoftSyncTests
{
    private const string Me = "projects@example.com";

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Factory = new FakeHttpClientFactory(Microsoft);
            Protector = new MailCredentialProtector(new EphemeralDataProtectionProvider());
            OAuth = new MicrosoftOAuthClient(Factory, Options);
            var provider = new MicrosoftSyncProvider(Factory, OAuth, Protector, Kit.Importer, Kit.Db, TimeProvider.System,
                NullLogger<MicrosoftSyncProvider>.Instance,
                new GraphRequestPolicy(TimeSpan.Zero, TimeSpan.FromMilliseconds(1), maxRetries: 2, maxRetryAfter: TimeSpan.FromMilliseconds(5)));
            Sync = new MailSyncService(Kit.Db, [provider], new MailSyncLocks(), MailSyncOptions.Default, TimeProvider.System, NullLogger<MailSyncService>.Instance);
            Connection = new MicrosoftConnectionService(Kit.Db, OAuth, Options, Protector, TimeProvider.System);
        }

        public MailTestKit Kit { get; } = new();
        public FakeMicrosoft Microsoft { get; } = new();
        public FakeHttpClientFactory Factory { get; }
        public MicrosoftMailOptions Options { get; } = new("client-id-ms", "client-secret-ms", "common", "https://kanban.example.test");
        public MailCredentialProtector Protector { get; }
        public MicrosoftOAuthClient OAuth { get; }
        public MailSyncService Sync { get; }
        public MicrosoftConnectionService Connection { get; }

        public async Task<(int Account, int Project, int Binding)> ConnectedAccountAsync(DateTime? startDate = null)
        {
            var project = await Kit.CreateProjectAsync();
            await using var db = Kit.Db.CreateDbContext();
            var account = new MailAccount
            {
                Address = Me,
                Provider = MailProvider.Microsoft365,
                ProtectedCredential = Protector.ProtectCredential(new StoredMailCredential("ms-refresh-1", "Mail.Read", DateTime.UtcNow))
            };
            db.MailAccounts.Add(account);
            await db.SaveChangesAsync();
            var binding = await Kit.AddBindingAsync(project, account.Id, startDate, allMail: true);
            return (account.Id, project, binding);
        }

        public async Task<MailAccount> AccountAsync(int id)
        {
            await using var db = Kit.Db.CreateDbContext();
            return await db.MailAccounts.AsNoTracking().SingleAsync(a => a.Id == id);
        }

        public void Dispose() => Kit.Dispose();
    }

    private static byte[] Mail(string subject, string id, DateTimeOffset? date = null, string? inReplyTo = null, string from = "jordan.ellis@example.edu",
        string to = Me) =>
        SampleMail.Build(from, to, subject, messageId: id + "@example.edu", date: date, inReplyTo: inReplyTo is null ? null : inReplyTo + "@example.edu");

    [Fact]
    public async Task ANoteToSelfInInboxAndSentItems_IsOneEmailWithBothFoldersLabels()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var note = Mail("Note to self", "note", from: Me, to: Me);
        h.Microsoft.Add("n-in", "inbox", "conv-n", note, "<note@example.edu>");
        h.Microsoft.Add("n-sent", "sentitems", "conv-n", note, "<note@example.edu>");

        await h.Sync.SyncAccountAsync(account);

        await using var db = h.Kit.Db.CreateDbContext();
        Assert.Single(await db.MailMessages.AsNoTracking().ToListAsync());
        // One email; each Outlook copy is a source of it with its own folder's labels, and nothing was downloaded twice.
        var sources = await db.MailMessageSources.AsNoTracking().OrderBy(s => s.ProviderMessageId).ToListAsync();
        Assert.Equal(["n-in", "n-sent"], sources.Select(s => s.ProviderMessageId));
        Assert.Contains("INBOX", MailAddressing.LabelsFromKey(sources[0].Labels));
        Assert.Contains("SENT", MailAddressing.LabelsFromKey(sources[1].Labels));
        Assert.Equal(sources[0].MailMessageId, sources[1].MailMessageId);
        Assert.Single(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal));
        Assert.Equal(1, (await h.Kit.Accounts.GetAccountAsync(account)).MessageCount);
    }

    [Fact]
    public async Task ACategoryChangeOnTheSecondCopyOfANoteToSelf_ReplacesThatCopysCategories()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var note = Mail("Note to self", "note", from: Me, to: Me);
        h.Microsoft.Add("n-in", "inbox", "conv-n", note, "<note@example.edu>");
        h.Microsoft.Add("n-sent", "sentitems", "conv-n", note, "<note@example.edu>", categories: ["Clients/Alpha"]);
        await h.Sync.SyncAccountAsync(account);

        // A person moves the Sent Items copy from one category to another; the delta lists only that copy.
        h.Microsoft.Add("n-sent", "sentitems", "conv-n", note, "<note@example.edu>", categories: ["Clients/Beta"]);
        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Contains("labels changed on 1", result.Summary);
        await using var db = h.Kit.Db.CreateDbContext();
        var labels = (await db.MailMessageSources.AsNoTracking().ToListAsync()).SelectMany(s => MailAddressing.LabelsFromKey(s.Labels)).ToList();
        Assert.Contains("Clients/Beta", labels);
        Assert.DoesNotContain("Clients/Alpha", labels);
        Assert.Contains("SENT", labels);
    }

    [Fact]
    public async Task LaterSync_FollowsCategoryChangesOnStoredMail_AndKeepsItsFolderLabels()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var proposal = Mail("Proposal", "proposal");
        h.Microsoft.Add("m1", "inbox", "conv-1", proposal, "<proposal@example.edu>", categories: ["Clients/Alpha"]);
        await h.Sync.SyncAccountAsync(account);

        // A person moves the email from one category to another in Outlook; the delta returns it again.
        h.Microsoft.Add("m1", "inbox", "conv-1", proposal, "<proposal@example.edu>", categories: ["Clients/Beta"]);
        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Contains("labels changed on 1", result.Summary);
        Assert.Equal(0, result.Downloaded);
        await using var db = h.Kit.Db.CreateDbContext();
        var labels = MailAddressing.LabelsFromKey(Assert.Single(await db.MailMessageSources.AsNoTracking().ToListAsync()).Labels);
        Assert.Contains("INBOX", labels); // the folder's label and its display name, one label in any case
        Assert.Contains("Clients/Beta", labels);
        Assert.DoesNotContain("Clients/Alpha", labels);
    }

    [Fact]
    public async Task AStoredEmailMovedToAnotherFolder_TakesThatFoldersLabels()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var inboxProject = await h.Kit.CreateProjectAsync("Inbox mail");
        await h.Kit.AddBindingAsync(inboxProject, account, labels: "INBOX");
        var reply = Mail("Re: Scope", "reply", from: Me, to: "jordan.ellis@example.edu");
        h.Microsoft.Add("m1", "sentitems", "conv-1", reply, "<reply@example.edu>", categories: ["Clients/Alpha"]);
        await h.Sync.SyncAccountAsync(account);
        Assert.Empty((await h.Kit.Queries.ListProjectMessagesAsync(inboxProject, new MailMessageQuery())).Items);

        // A person moves the email to the Inbox; Graph lists it there with the same immutable id.
        h.Microsoft.Add("m1", "inbox", "conv-1", reply, "<reply@example.edu>", categories: ["Clients/Alpha"]);
        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal(0, result.Downloaded);
        Assert.Contains("labels changed on 1", result.Summary);
        await using var db = h.Kit.Db.CreateDbContext();
        var labels = MailAddressing.LabelsFromKey(Assert.Single(await db.MailMessageSources.AsNoTracking().ToListAsync()).Labels);
        Assert.Contains("INBOX", labels);
        Assert.Contains("SENT", labels); // sync never removes mail, nor where it was
        Assert.Contains("Clients/Alpha", labels);
        Assert.Single((await h.Kit.Queries.ListProjectMessagesAsync(inboxProject, new MailMessageQuery())).Items);
    }

    [Fact]
    public async Task AnItemListedTwiceInOneRound_IsTakenInItsLastState()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var proposal = Mail("Proposal", "proposal");
        h.Microsoft.Add("m1", "inbox", "conv-1", proposal, "<proposal@example.edu>", categories: ["Clients/Alpha"]);
        await h.Sync.SyncAccountAsync(account);

        // The next round lists the email with a new category, then once more, later, with another.
        h.Microsoft.Add("m1", "inbox", "conv-1", proposal, "<proposal@example.edu>", categories: ["Clients/Beta"]);
        h.Microsoft.RepeatAtEnd.Add(("m1", ["Clients/Gamma"]));
        await h.Sync.SyncAccountAsync(account);

        await using var db = h.Kit.Db.CreateDbContext();
        var labels = MailAddressing.LabelsFromKey(Assert.Single(await db.MailMessageSources.AsNoTracking().ToListAsync()).Labels);
        Assert.Contains("Clients/Gamma", labels);
        Assert.DoesNotContain("Clients/Beta", labels);
    }

    [Fact]
    public async Task FirstSync_ListsInboxAndSentItemsWithDeltaQueriesAndOnlyReads()
    {
        using var h = new Harness();
        var (account, project, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("Scope", "one"), "<one@example.edu>", categories: "Clients");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Invoice", "two"), "<two@example.edu>");
        h.Microsoft.Add("m3", "sentitems", "conv-1", Mail("Re: Scope", "three", SampleMail.BaseDate.AddHours(1), inReplyTo: "one", from: Me,
            to: "jordan.ellis@example.edu"), "<three@example.edu>");
        h.Microsoft.Add("d1", "inbox", "conv-9", Mail("Draft", "draft"), "<draft@example.edu>", isDraft: true);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(3, result.Downloaded);
        Assert.Equal(1, result.Skipped);
        Assert.False(result.Incremental);
        // Graph is only read, always with immutable ids; only the token endpoint is posted to.
        Assert.All(h.Microsoft.GraphRequests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.All(h.Microsoft.GraphRequests, r => Assert.Contains("IdType=\"ImmutableId\"", r.Prefer));
        Assert.All(h.Microsoft.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.Equal(FakeMicrosoft.LoginHost, r.Uri.Host));
        Assert.Contains(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath == "/v1.0/me/mailFolders/inbox/messages/delta"
            && HttpUtility.ParseQueryString(r.Uri.Query)["$select"]!.Contains("conversationId", StringComparison.Ordinal));
        Assert.Contains(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath == "/v1.0/me/mailFolders/sentitems/messages/delta");
        Assert.Contains(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath == "/v1.0/me/messages/m3/$value");
        Assert.DoesNotContain(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath.Contains("/d1/", StringComparison.Ordinal));
        var refresh = h.Microsoft.Requests.First(r => r.Uri.Host == FakeMicrosoft.LoginHost);
        Assert.Equal("/common/oauth2/v2.0/token", refresh.Uri.AbsolutePath);
        Assert.Contains("grant_type=refresh_token", refresh.Body);
        Assert.Contains(Uri.EscapeDataString(MicrosoftMailOptions.MailReadScope), refresh.Body);

        await using var db = h.Kit.Db.CreateDbContext();
        var sources = await db.MailMessageSources.OrderBy(s => s.ProviderMessageId).ToListAsync();
        Assert.Equal(["m1", "m2", "m3"], sources.Select(s => s.ProviderMessageId));
        Assert.Equal(",INBOX,Clients,", sources[0].Labels);
        Assert.Equal(",SENT,Sent Items,", sources[2].Labels);
        Assert.Equal("conv-1", sources[0].ProviderThreadId);
        Assert.StartsWith("https://outlook.office365.com/owa/?ItemID=m1", sources[0].WebLink);
        Assert.Equal(MailDirection.Outbound, sources[2].Direction);
        // Outlook's conversation id groups the reply with its question, as Outlook shows them.
        var page = await h.Kit.Queries.ListProjectConversationsAsync(project, null, null);
        Assert.Equal(2, page.Total);
        Assert.Contains(page.Items, c => c.MessageCount == 2 && c.Subject == "Scope");
        var saved = await h.AccountAsync(account);
        var state = MicrosoftSyncProvider.ReadState(saved.SyncState);
        Assert.Equal("all", state.Since);
        Assert.Equal(["inbox", "sentitems"], state.DeltaLinks!.Keys.Order());
        Assert.All(state.DeltaLinks.Values, link => Assert.Contains("$deltatoken=", link));
        Assert.Contains("3 downloaded", saved.LastSyncSummary);
    }

    [Fact]
    public async Task LaterSync_FollowsTheSavedDeltaLinksAndDownloadsOnlyNewMail()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        await h.Sync.SyncAccountAsync(account);
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.Requests.Clear();

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.True(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(0, result.AlreadyStored);
        var deltas = h.Microsoft.GraphRequests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages/delta", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, deltas.Count);
        Assert.All(deltas, r => Assert.NotNull(HttpUtility.ParseQueryString(r.Uri.Query)["$deltatoken"]));
        Assert.Single(h.Microsoft.GraphRequests, r => r.Uri.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpiredDeltaLink_ListsTheFolderAgainAndDownloadsOnlyWhatIsMissing()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        await h.Sync.SyncAccountAsync(account);
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.ExpireTokensBefore = long.MaxValue;

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.False(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.AlreadyStored);
        Assert.Contains(h.Microsoft.Requests, r => r.Uri.Query.Contains("$deltatoken", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedDownload_KeepsTheDeltaLinksAndTheMailAlreadySaved()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.MimeFailures["m2"] = (HttpStatusCode.InternalServerError, -1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("failed", result.Status);
        Assert.NotNull(result.Error);
        var saved = await h.AccountAsync(account);
        Assert.Null(saved.SyncState); // No checkpoint: the next sync lists the folders again.
        Assert.NotNull(saved.LastSyncError);
        await using (var db = h.Kit.Db.CreateDbContext())
            Assert.Equal("m1", (await db.MailMessageSources.SingleAsync()).ProviderMessageId);

        h.Microsoft.MimeFailures.Clear();
        var retry = await h.Sync.SyncAccountAsync(account);
        Assert.Equal(1, retry.Downloaded);
        Assert.Equal(1, retry.AlreadyStored);
        Assert.Null((await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task AnEmailMicrosoftRefusesOrGivesNoContentFor_IsCountedAndTheSyncMovesPastIt()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.Add("m3", "inbox", "conv-3", [], "<three@example.edu>");
        h.Microsoft.Add("m4", "inbox", "conv-4", Mail("Four", "four"), "<four@example.edu>");
        h.Microsoft.MimeFailures["m2"] = (HttpStatusCode.BadRequest, -1);
        h.Microsoft.MimeFailures["m4"] = (HttpStatusCode.Forbidden, -1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, result.Downloaded);
        var saved = await h.AccountAsync(account);
        Assert.NotNull(saved.SyncState); // the delta links moved past the three
        Assert.Null(saved.LastSyncError);
        Assert.Contains("3 could not be read and were skipped", saved.LastSyncSummary);

        var next = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("completed", next.Status);
        Assert.Equal(0, next.Downloaded);
    }

    [Fact]
    public async Task AnEmailThatTimesOut_StopsTheSyncWithoutMovingPastIt_AndTheNextSyncDownloadsIt()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.MimeFailures["m2"] = (HttpStatusCode.RequestTimeout, 1);

        var result = await h.Sync.SyncAccountAsync(account);

        // A timeout says nothing about the email: skipping it would lose it, so no delta link is saved.
        Assert.Equal("failed", result.Status);
        var saved = await h.AccountAsync(account);
        Assert.Null(saved.SyncState);
        Assert.NotNull(saved.LastSyncError);

        var next = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("completed", next.Status);
        Assert.Equal(1, next.Downloaded);
        await using var db = h.Kit.Db.CreateDbContext();
        Assert.Equal(["m1", "m2"], (await db.MailMessageSources.Select(s => s.ProviderMessageId).ToListAsync()).Order());
    }

    [Fact]
    public async Task ThrottledRequestsAreRetriedAndDeletedMailIsCounted()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        h.Microsoft.MimeFailures["m1"] = (HttpStatusCode.TooManyRequests, 1);
        h.Microsoft.MimeFailures["m2"] = (HttpStatusCode.NotFound, -1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.NoLongerAvailable);
        Assert.Equal(2, h.Microsoft.GraphRequests.Count(r => r.Uri.AbsolutePath == "/v1.0/me/messages/m1/$value"));
    }

    [Fact]
    public async Task StartDate_SkipsOlderMailAndAnEarlierStartDateListsTheFoldersAgain()
    {
        using var h = new Harness();
        var (account, project, binding) = await h.ConnectedAccountAsync(new DateTime(2026, 12, 1));
        h.Microsoft.Add("old", "inbox", "conv-1", Mail("Old", "old"), "<old@example.edu>", new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));
        h.Microsoft.Add("new", "inbox", "conv-2", Mail("New", "new"), "<new@example.edu>", new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

        var first = await h.Sync.SyncAccountAsync(account);
        Assert.Equal(1, first.Downloaded);
        Assert.Equal(1, first.Skipped);

        await h.Kit.Accounts.UpdateBindingAsync(project, binding, new MailBindingUpdate(ClearStartDate: true), "test");
        var second = await h.Sync.SyncAccountAsync(account);

        Assert.False(second.Incremental);
        Assert.Equal(1, second.Downloaded);
        Assert.Equal(1, second.AlreadyStored);
        Assert.Equal("all", MicrosoftSyncProvider.ReadState((await h.AccountAsync(account)).SyncState).Since);
    }

    [Fact]
    public async Task RotatedRefreshTokensAreKeptAndARevokedSignInAsksToReconnect()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");

        await h.Sync.SyncAccountAsync(account);
        var credential = h.Protector.UnprotectCredential((await h.AccountAsync(account)).ProtectedCredential);
        Assert.Equal("ms-refresh-2", credential!.RefreshToken);
        await h.Sync.SyncAccountAsync(account);
        Assert.Equal(["ms-refresh-1", "ms-refresh-2"], h.Microsoft.RefreshTokensUsed);

        h.Microsoft.RefreshTokenRevoked = true;
        var revoked = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("failed", revoked.Status);
        Assert.Contains("Reconnect", revoked.Error);
        Assert.Contains("Reconnect", (await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task AnEmailInBothInboxAndSentItemsIsKeptOnceForTheAccount()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var toSelf = Mail("Note to self", "self", from: Me, to: Me);
        h.Microsoft.Add("in-1", "inbox", "conv-self", toSelf, "<self@example.edu>");
        h.Microsoft.Add("sent-1", "sentitems", "conv-self", toSelf, "<self@example.edu>");

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.AlreadyStored);
        await using var db = h.Kit.Db.CreateDbContext();
        var message = await db.MailMessages.SingleAsync();
        // Each Outlook copy is a source of the one email.
        Assert.Equal(["in-1", "sent-1"], await db.MailMessageSources.Where(s => s.MailMessageId == message.Id).OrderBy(s => s.ProviderMessageId)
            .Select(s => s.ProviderMessageId).ToListAsync());
    }

    [Fact]
    public async Task EmailsThatLeaveAFolderStayStored()
    {
        using var h = new Harness();
        var (account, project, _) = await h.ConnectedAccountAsync();
        h.Microsoft.Add("m1", "inbox", "conv-1", Mail("One", "one"), "<one@example.edu>");
        h.Microsoft.Add("m2", "inbox", "conv-2", Mail("Two", "two"), "<two@example.edu>");
        await h.Sync.SyncAccountAsync(account);
        h.Microsoft.Remove("m1");

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.True(result.Incremental);
        Assert.Equal(0, result.Downloaded);
        Assert.Equal(2, (await h.Kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Total);
    }

    [Fact]
    public async Task Connect_BuildsAReadOnlyPkceSignInWhoseStateRoundTrips()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me, provider: MailProvider.Microsoft365);

        var url = new Uri(await h.Connection.BeginAsync(account, "/project/5?view=board", "http://127.0.0.1:5123", CancellationToken.None));

        Assert.Equal(FakeMicrosoft.LoginHost, url.Host);
        Assert.Equal("/common/oauth2/v2.0/authorize", url.AbsolutePath);
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("client-id-ms", query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("query", query["response_mode"]);
        Assert.Equal("https://kanban.example.test/api/mail/oauth/microsoft/callback", query["redirect_uri"]);
        var scopes = query["scope"]!.Split(' ');
        Assert.Contains(MicrosoftMailOptions.MailReadScope, scopes);
        Assert.Contains("offline_access", scopes);
        Assert.DoesNotContain(scopes, s => s.Contains("ReadWrite", StringComparison.OrdinalIgnoreCase) || s.Contains("Send", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Me, query["login_hint"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        var state = h.Protector.UnprotectState(query["state"]);
        Assert.NotNull(state);
        Assert.Equal(account, state.AccountId);
        Assert.Equal("/project/5?view=board", state.ReturnUrl);
        Assert.Equal(MicrosoftOAuthClient.CodeChallenge(state.CodeVerifier!), query["code_challenge"]);
    }

    [Theory]
    [InlineData("https://kanban.example.test/api/mail/oauth/microsoft/callback", true)]
    [InlineData("http://localhost:5221/api/mail/oauth/microsoft/callback", true)]
    [InlineData("http://127.0.0.1:5221/api/mail/oauth/microsoft/callback", true)]
    [InlineData("http://kanban.example.test/api/mail/oauth/microsoft/callback", false)]
    [InlineData("http://[::1]:5221/api/mail/oauth/microsoft/callback", false)]
    [InlineData("http://192.168.1.20:5221/api/mail/oauth/microsoft/callback", false)]
    public void Connect_NeedsHttpsExceptOnLocalhost(string redirectUri, bool allowed)
    {
        if (allowed)
        {
            MicrosoftConnectionService.RequireAllowedRedirect(redirectUri);
            return;
        }
        var error = Assert.Throws<MailSyncException>(() => MicrosoftConnectionService.RequireAllowedRedirect(redirectUri));
        Assert.Contains(GoogleMailOptions.PublicUrlVariable, error.Message);
    }

    [Fact]
    public async Task Connect_OverPlainHttpOnAPublicNameIsRefusedBeforeAnySignIn()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me, provider: MailProvider.Microsoft365);
        var plain = new MicrosoftConnectionService(h.Kit.Db, h.OAuth, h.Options with { PublicBaseUrl = null }, h.Protector, TimeProvider.System);

        await Assert.ThrowsAsync<MailSyncException>(() => plain.BeginAsync(account, "/", "http://kanban.example.test", CancellationToken.None));
        Assert.StartsWith("https://login.microsoftonline.com/", await plain.BeginAsync(account, "/", "http://localhost:5221", CancellationToken.None));
    }

    [Fact]
    public async Task CompleteConnect_SavesTheSignInOnlyForTheMatchingMailboxWithMailRead()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var state = new MailOAuthState(account, "/project/1", "https://kanban.example.test" + MicrosoftConnectionService.CallbackPath, "n", "verifier-123");

        h.Microsoft.SignedInAs = h.Microsoft.SignedInEmail = "someone.else@example.com";
        var wrong = await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Contains("someone.else@example.com", wrong.Message);
        Assert.Null((await h.AccountAsync(account)).ProtectedCredential);

        h.Microsoft.SignedInAs = h.Microsoft.SignedInEmail = Me;
        h.Microsoft.GrantedScope = "openid profile email";
        var noMail = await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Contains("Mail.Read", noMail.Message);

        h.Microsoft.GrantedScope = "Mail.Read openid profile email";
        h.Microsoft.OmitRefreshTokenOnExchange = true;
        await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Null((await h.AccountAsync(account)).ProtectedCredential);

        // A work account whose sign-in name differs from its mailbox address matches by its email claim.
        h.Microsoft.OmitRefreshTokenOnExchange = false;
        h.Microsoft.SignedInAs = "projects.upn@example.org";
        await h.Connection.CompleteAsync(state, "good-code", CancellationToken.None);

        var saved = await h.AccountAsync(account);
        Assert.Equal(MailProvider.Microsoft365, saved.Provider);
        Assert.NotNull(saved.ConnectedAtUtc);
        Assert.DoesNotContain("ms-refresh-1", saved.ProtectedCredential);
        Assert.Equal("ms-refresh-1", h.Protector.UnprotectCredential(saved.ProtectedCredential)!.RefreshToken);
        var exchange = h.Microsoft.Requests.Last(r => r.Uri.Host == FakeMicrosoft.LoginHost);
        Assert.Contains("grant_type=authorization_code", exchange.Body);
        Assert.Contains("code_verifier=verifier-123", exchange.Body);
        Assert.Contains("redirect_uri=https%3A%2F%2Fkanban.example.test%2Fapi%2Fmail%2Foauth%2Fmicrosoft%2Fcallback", exchange.Body);
        await Assert.ThrowsAsync<MicrosoftOAuthException>(() => h.Connection.CompleteAsync(state, "bad-code", CancellationToken.None));
        // A Google sign-in's state carries no PKCE verifier and is refused here.
        await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state with { CodeVerifier = null }, "good-code", CancellationToken.None));
    }

    [Fact]
    public async Task CompleteConnect_MatchesTheMailboxByItsGraphAddressesAndTheAccountsOwnAddresses()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var state = new MailOAuthState(account, "/project/1", "https://kanban.example.test" + MicrosoftConnectionService.CallbackPath, "n", "verifier-123");
        // A work account: the user principal name is not the mail address, and the token carries no email claim.
        h.Microsoft.SignedInAs = "projects@contoso.onmicrosoft.com";
        h.Microsoft.SignedInEmail = null;

        // The mailbox's primary address, read from /me, is the account's.
        h.Microsoft.MailboxMail = Me;
        await h.Connection.CompleteAsync(state, "good-code", CancellationToken.None);
        Assert.NotNull((await h.AccountAsync(account)).ConnectedAtUtc);
        Assert.Contains(h.Microsoft.Requests, r => r.Uri.AbsolutePath == "/v1.0/me" && r.Uri.Query.Contains("proxyAddresses", StringComparison.Ordinal));

        // Or one of its SMTP aliases is.
        h.Microsoft.MailboxMail = "primary@contoso.com";
        h.Microsoft.MailboxProxyAddresses.AddRange(["SMTP:primary@contoso.com", "smtp:" + Me]);
        await h.Connection.CompleteAsync(state, "good-code", CancellationToken.None);

        // Without /me, the ID token's names still count, against the account's own addresses too.
        h.Microsoft.MailboxReadRefused = true;
        var refused = await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Contains("projects@contoso.onmicrosoft.com", refused.Message);
        await using (var db = h.Kit.Db.CreateDbContext())
        {
            var stored = await db.MailAccounts.SingleAsync(a => a.Id == account);
            stored.OwnAddresses = "projects@contoso.onmicrosoft.com";
            await db.SaveChangesAsync();
        }
        await h.Connection.CompleteAsync(state, "good-code", CancellationToken.None);
        Assert.Contains("User.Read", MicrosoftMailOptions.Scopes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteConnect_RefusesToMoveAnAccountsSyncedMailToMicrosoft_ButAnAccountWithOnlyImportedMailCanConnect()
    {
        using var h = new Harness();
        var gmail = await h.Kit.CreateAccountAsync(Me, provider: MailProvider.Gmail);
        await h.Kit.ImportAsync(gmail, SampleMail.Build("jordan.ellis@example.edu", Me, "Synced", messageId: "synced@example.edu"), providerId: "gmail-1");
        var state = new MailOAuthState(gmail, "/project/1", "https://kanban.example.test" + MicrosoftConnectionService.CallbackPath, "n", "verifier-123");

        var refused = await Assert.ThrowsAsync<MailSyncException>(() => h.Connection.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Contains("already holds mail synced from Gmail", refused.Message);
        var kept = await h.AccountAsync(gmail);
        Assert.Equal(MailProvider.Gmail, kept.Provider);
        Assert.Null(kept.ProtectedCredential);

        // A Gmail account that holds only mail imported from files can still become a Microsoft 365 account.
        var filesOnly = await h.Kit.CreateAccountAsync("files@example.com", provider: MailProvider.Gmail);
        await h.Kit.ImportAsync(filesOnly, SampleMail.Build("jordan.ellis@example.edu", "files@example.com", "From a file", messageId: "file@example.edu"));
        h.Microsoft.SignedInAs = h.Microsoft.SignedInEmail = "files@example.com";
        await h.Connection.CompleteAsync(state with { AccountId = filesOnly }, "good-code", CancellationToken.None);
        Assert.Equal(MailProvider.Microsoft365, (await h.AccountAsync(filesOnly)).Provider);
    }

    [Fact]
    public void AMicrosoftErrorsFirstLine_IsKeptWhole_AndOnlyTheTraceLinesAreLeftOut()
    {
        var cause = "AADSTS700082: The refresh token has expired due to inactivity. " + new string('x', 320);

        Assert.Equal(cause, MicrosoftOAuthClient.FirstLine(cause + "\r\nTrace ID: 1\r\nCorrelation ID: 2"));
        Assert.Null(MicrosoftOAuthClient.FirstLine("\r\n"));
    }

    [Fact]
    public async Task CompleteConnect_RefusesAnIdTokenMadeForAnotherApplication()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var state = new MailOAuthState(account, "/", "https://kanban.example.test" + MicrosoftConnectionService.CallbackPath, "n", "verifier-123");
        var other = new MicrosoftConnectionService(h.Kit.Db, new MicrosoftOAuthClient(h.Factory, h.Options),
            h.Options with { ClientId = "another-app" }, h.Protector, TimeProvider.System);

        // The code is redeemed with this server's client id, but the service expects another one in the ID token.
        var error = await Assert.ThrowsAsync<MailSyncException>(() => other.CompleteAsync(state, "good-code", CancellationToken.None));
        Assert.Contains("another application", error.Message);
    }

    [Fact]
    public async Task Connect_WithoutMicrosoftSettingsSaysWhatToSet()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync(Me);
        var none = new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null);
        var unconfigured = new MicrosoftConnectionService(h.Kit.Db, new MicrosoftOAuthClient(h.Factory, none), none, h.Protector, TimeProvider.System);

        var error = await Assert.ThrowsAsync<MailSyncException>(() => unconfigured.BeginAsync(account, "/", "http://localhost", CancellationToken.None));
        Assert.Contains(MicrosoftMailOptions.ClientIdVariable, error.Message);

        var badTenant = h.Options with { Tenant = "common/../evil" };
        Assert.False(badTenant.IsConfigured);
        var tenantError = await Assert.ThrowsAsync<MailSyncException>(() =>
            new MicrosoftConnectionService(h.Kit.Db, h.OAuth, badTenant, h.Protector, TimeProvider.System).BeginAsync(account, "/", "http://localhost", CancellationToken.None));
        Assert.Contains(MicrosoftMailOptions.TenantVariable, tenantError.Message);
    }

    [Fact]
    public void Options_ReadTheEnvironmentAndKeepTheSecretOutOfToString()
    {
        var environment = new Dictionary<string, string?>
        {
            [MicrosoftMailOptions.ClientIdVariable] = " app-id ",
            [MicrosoftMailOptions.ClientSecretVariable] = "secret-value-7",
            [GoogleMailOptions.PublicUrlVariable] = "https://kanban.example.test/"
        };
        var options = MicrosoftMailOptions.FromEnvironment(name => environment.GetValueOrDefault(name));

        Assert.Equal("app-id", options.ClientId);
        Assert.Equal(MicrosoftMailOptions.DefaultTenant, options.Tenant);
        Assert.Equal("https://kanban.example.test", options.PublicBaseUrl);
        Assert.True(options.IsConfigured);
        Assert.DoesNotContain("secret-value-7", options.ToString());
    }
}
