using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests.Mail;

/// <summary>IMAP sync and settings (KF-43) against a fake IMAP client; the MailKit client itself is in ImapMailKitClientTests.</summary>
public sealed class ImapSyncTests
{
    private const string Me = "projects@example.com";

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            Protector = new MailCredentialProtector(new EphemeralDataProtectionProvider());
            Provider = new ImapSyncProvider(new FakeImapMailClientFactory(Mailbox), Protector, Kit.Importer, Kit.Db, NullLogger<ImapSyncProvider>.Instance);
            Sync = new MailSyncService(Kit.Db, [Provider], new MailSyncLocks(), MailSyncOptions.Default, TimeProvider.System, NullLogger<MailSyncService>.Instance);
            Settings = new ImapConnectionService(Kit.Db, Protector, Kit.Accounts, TimeProvider.System);
        }

        public MailTestKit Kit { get; } = new();
        public FakeImapMailbox Mailbox { get; } = new();
        public MailCredentialProtector Protector { get; }
        public ImapSyncProvider Provider { get; }
        public MailSyncService Sync { get; }
        public ImapConnectionService Settings { get; }

        public async Task<(int Account, int Project, int Binding)> ConnectedAccountAsync(DateTime? startDate = null, string address = Me)
        {
            var project = await Kit.CreateProjectAsync();
            var account = await Kit.CreateAccountAsync(address, provider: MailProvider.Imap);
            await Settings.SaveAsync(account, new ImapSettingsInput("imap.example.com", 993, true, address, Mailbox.Password), "test");
            var binding = await Kit.AddBindingAsync(project, account, startDate, allMail: true);
            return (account, project, binding);
        }

        public async Task<MailAccount> AccountAsync(int id)
        {
            await using var db = Kit.Db.CreateDbContext();
            return await db.MailAccounts.AsNoTracking().SingleAsync(a => a.Id == id);
        }

        public async Task<List<MailMessageSource>> SourcesAsync()
        {
            await using var db = Kit.Db.CreateDbContext();
            return await db.MailMessageSources.AsNoTracking().Include(s => s.MailMessage).OrderBy(s => s.Id).ToListAsync();
        }

        public void Dispose() => Kit.Dispose();
    }

    private static byte[] Mail(string subject, string id, DateTimeOffset? date = null, string from = "jordan.ellis@example.edu", string to = Me,
        string? inReplyTo = null, IEnumerable<string>? references = null) =>
        SampleMail.Build(from, to, subject, messageId: id + "@example.edu", date: date,
            inReplyTo: inReplyTo is null ? null : inReplyTo + "@example.edu", references: references?.Select(r => r + "@example.edu"));

    [Fact]
    public async Task ANoteToSelfInInboxAndSent_IsOneEmailWithBothFoldersLabels()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        var note = Mail("Note to self", "note", from: Me, to: Me);
        h.Mailbox.Add(h.Mailbox.Inbox, note);
        h.Mailbox.Add(h.Mailbox.Sent!, note);

        await h.Sync.SyncAccountAsync(account);

        var source = Assert.Single(await h.SourcesAsync());
        var labels = MailAddressing.LabelsFromKey(source.Labels);
        Assert.Contains("INBOX", labels);
        Assert.Contains("SENT", labels);
        Assert.Contains("Sent Items", labels);
    }

    [Fact]
    public async Task SavingImapSettings_IsRecordedInTheProjectHistoryWithoutThePassword()
    {
        using var h = new Harness();
        var (account, project, _) = await h.ConnectedAccountAsync();

        await h.Settings.SaveAsync(account, new ImapSettingsInput(Username: "pat", Password: "app-password-9"), "Alex Rivera");

        await using var db = h.Kit.Db.CreateDbContext();
        var saved = await db.ActivityEvents.AsNoTracking().Where(e => e.ProjectId == project && e.EventType == "MailAccountImapSaved").ToListAsync();
        var latest = Assert.Single(saved);
        Assert.Equal("Alex Rivera", latest.Actor);
        Assert.Contains("pat", latest.AfterJson);
        Assert.Contains("with a new password", latest.Message);
        Assert.DoesNotContain("app-password-9", latest.AfterJson + latest.BeforeJson + latest.Message);
        Assert.DoesNotContain("protectedCredential", latest.AfterJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnotherLoginOnTheSameServer_IsANewMailbox_EvenWhereItsUidsRepeat()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Scope", "one"));
        h.Mailbox.Sent = null;
        await h.Sync.SyncAccountAsync(account);

        // The settings now name another login whose INBOX has the same UIDVALIDITY and UID for another email.
        h.Mailbox.Inbox.Messages.Clear();
        h.Mailbox.Inbox.NextUid = 1;
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Invoice", "two", SampleMail.BaseDate.AddHours(2)));
        await h.Settings.SaveAsync(account, new ImapSettingsInput(Username: "pat", Password: h.Mailbox.Password), "Alex Rivera");
        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal(("completed", 1), (result.Status, result.Downloaded));
        Assert.Equal(["pat@imap.example.com:993/INBOX/1700000001/1", "projects%40example.com@imap.example.com:993/INBOX/1700000001/1"],
            (await h.SourcesAsync()).Select(s => s.ProviderMessageId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task FirstSync_ReadsInboxAndSentNewestFirstAndKeepsEachFoldersCursor()
    {
        using var h = new Harness();
        var (account, project, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Scope", "one"));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Invoice", "two", SampleMail.BaseDate.AddHours(2)));
        h.Mailbox.Add(h.Mailbox.Sent!, Mail("Re: Scope", "three", SampleMail.BaseDate.AddHours(1), from: Me, to: "jordan.ellis@example.edu", inReplyTo: "one"));

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(3, result.Downloaded);
        Assert.False(result.Incremental);
        Assert.Equal(
            ["connect imap.example.com:993 ssl=True user=projects@example.com", "folders", "examine INBOX", "list INBOX after 0", "download INBOX 2",
                "download INBOX 1", "examine Sent Items", "list Sent Items after 0", "download Sent Items 1", "logout"],
            h.Mailbox.Calls);
        var sources = await h.SourcesAsync();
        Assert.Equal(["projects%40example.com@imap.example.com:993/INBOX/1700000001/2", "projects%40example.com@imap.example.com:993/INBOX/1700000001/1",
                "projects%40example.com@imap.example.com:993/Sent Items/1700000002/1"],
            sources.Select(s => s.ProviderMessageId));
        Assert.Equal(",INBOX,", sources[0].Labels);
        Assert.Equal(",SENT,Sent Items,", sources[2].Labels);
        Assert.Equal(MailDirection.Outbound, sources[2].Direction);
        // The reply in Sent joins its question's thread and conversation.
        Assert.Equal(sources[1].ProviderThreadId, sources[2].ProviderThreadId);
        Assert.Equal(sources[1].MailMessage.ConversationId, sources[2].MailMessage.ConversationId);
        Assert.Equal(2, (await h.Kit.Queries.ListProjectConversationsAsync(project, null, null)).Total);
        var state = ImapSyncProvider.ReadState((await h.AccountAsync(account)).SyncState);
        Assert.Equal(new ImapSyncProvider.ImapFolderState("INBOX", 1700000001, 2), state.Folders!["INBOX"]);
        Assert.Equal(new ImapSyncProvider.ImapFolderState("Sent Items", 1700000002, 1), state.Folders["SENT"]);
    }

    [Fact]
    public async Task LaterSync_ListsOnlyHigherUids()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("One", "one"));
        await h.Sync.SyncAccountAsync(account);
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Two", "two"));
        h.Mailbox.Calls.Clear();

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.True(result.Incremental);
        Assert.Equal(1, result.Downloaded);
        Assert.Contains("list INBOX after 1", h.Mailbox.Calls);
        Assert.Contains("list Sent Items after 0", h.Mailbox.Calls);
        Assert.Equal(["download INBOX 2"], h.Mailbox.Calls.Where(c => c.StartsWith("download", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ANewUidValidity_ListsTheFolderAgainWithoutKeepingCopiesTwice()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("One", "one"));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Two", "two"));
        await h.Sync.SyncAccountAsync(account);
        h.Mailbox.Renumber(h.Mailbox.Inbox);
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Three", "three"));
        h.Mailbox.Calls.Clear();

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.False(result.Incremental);
        Assert.Contains("list INBOX after 0", h.Mailbox.Calls);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(2, result.AlreadyStored); // Held by Message-ID, so not downloaded again.
        Assert.Equal(3, (await h.SourcesAsync()).Count);
        Assert.Equal(1700000002u, ImapSyncProvider.ReadState((await h.AccountAsync(account)).SyncState).Folders!["INBOX"].UidValidity);
    }

    [Fact]
    public async Task FailedDownload_KeepsTheCursorAndTheMailAlreadySaved()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("One", "one"));
        var second = h.Mailbox.Add(h.Mailbox.Inbox, Mail("Two", "two"));
        h.Mailbox.FailingDownloads.Add(1);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("failed", result.Status);
        Assert.Contains("connection reset", result.Error);
        var saved = await h.AccountAsync(account);
        Assert.Null(saved.SyncState);
        Assert.Equal([$"projects%40example.com@imap.example.com:993/INBOX/1700000001/{second}"], (await h.SourcesAsync()).Select(s => s.ProviderMessageId));

        h.Mailbox.FailingDownloads.Clear();
        var retry = await h.Sync.SyncAccountAsync(account);
        Assert.Equal(1, retry.Downloaded);
        Assert.Equal(1, retry.AlreadyStored);
        Assert.Null((await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task AMessageTheServerRefuses_IsCountedAndTheCheckpointMovesPastIt()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("One", "one"));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Two", "two"));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Three", "three"));
        h.Mailbox.RefusedDownloads.Add(2);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(2, result.Downloaded);
        var saved = await h.AccountAsync(account);
        Assert.NotNull(saved.SyncState);
        Assert.Null(saved.LastSyncError);
        Assert.Contains("1 could not be read and were skipped", saved.LastSyncSummary);

        // The checkpoint is past the refused message, so the next sync does not stop on it again.
        var next = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("completed", next.Status);
        Assert.Equal(0, next.Downloaded);
    }

    [Fact]
    public async Task SavingImapSettings_RefusesAnAccountWithMailFromAnotherProvider_ButAnImportOnlyAccountSwitches()
    {
        using var h = new Harness();
        var gmail = await h.Kit.CreateAccountAsync("synced@example.com", provider: MailProvider.Gmail);
        await h.Kit.ImportAsync(gmail, SampleMail.Build("jordan.ellis@example.edu", "synced@example.com", "Synced", messageId: "synced@example.edu"), providerId: "gmail-1");

        var refused = await Assert.ThrowsAsync<MailSyncException>(() =>
            h.Settings.SaveAsync(gmail, new ImapSettingsInput(Host: "imap.example.com", Password: "app-password-1"), "User"));
        Assert.Contains("already holds mail synced from Gmail", refused.Message);
        Assert.Equal(MailProvider.Gmail, (await h.AccountAsync(gmail)).Provider);

        // Mail imported from files stays when an import-only account starts syncing over IMAP.
        var files = await h.Kit.CreateAccountAsync("files@example.com");
        await h.Kit.ImportAsync(files, SampleMail.Build("jordan.ellis@example.edu", "files@example.com", "From a file", messageId: "file@example.edu"));
        await h.Settings.SaveAsync(files, new ImapSettingsInput(Host: "imap.example.com", Password: "app-password-1"), "User");
        Assert.Equal(MailProvider.Imap, (await h.AccountAsync(files)).Provider);
    }

    [Fact]
    public async Task DeletedMailIsCountedAndTheStartDateSkipsOlderMail()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync(new DateTime(2026, 12, 1));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Old", "old"), new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Much older", "older"), new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("New", "new"), new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var gone = h.Mailbox.Add(h.Mailbox.Inbox, Mail("Gone", "gone"), new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
        h.Mailbox.DeletedAfterListing.Add(gone);

        var result = await h.Sync.SyncAccountAsync(account);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.NoLongerAvailable);
        Assert.Equal(1, result.Skipped); // The server's SINCE day filter left out "Much older"; the exact time skips "Old".
        Assert.Contains("list INBOX after 0 since 2026-12-01", h.Mailbox.Calls);
    }

    [Fact]
    public async Task RepliesShareTheirThreadWhicheverArrivesFirst()
    {
        using var h = new Harness();
        var (account, project, _) = await h.ConnectedAccountAsync();
        // Newest first: the reply to the reply is read before the reply and the question it answers.
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Kickoff", "root"));
        h.Mailbox.Add(h.Mailbox.Inbox, Mail("Re: Kickoff", "reply-2", SampleMail.BaseDate.AddHours(2), inReplyTo: "reply-1", references: ["root", "reply-1"]));
        h.Mailbox.Add(h.Mailbox.Sent!, Mail("Re: Kickoff", "reply-1", SampleMail.BaseDate.AddHours(1), from: Me, to: "jordan.ellis@example.edu",
            inReplyTo: "root", references: ["root"]));

        await h.Sync.SyncAccountAsync(account);

        var sources = await h.SourcesAsync();
        Assert.Equal(3, sources.Count);
        Assert.All(sources, s => Assert.Equal("root@example.edu", s.ProviderThreadId));
        Assert.Single(sources.Select(s => s.MailMessage.ConversationId).Distinct());
        Assert.Equal(1, (await h.Kit.Queries.ListProjectConversationsAsync(project, null, null)).Total);
    }

    [Fact]
    public async Task ThreadOfAReply_IsTheStoredThreadOfTheEmailItAnswers()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        await h.Kit.ImportAsync(account, Mail("Kickoff", "root"), "INBOX/1/1", "thread-from-earlier-sync");

        var thread = await h.Provider.ResolveThreadIdAsync(account, Mail("Re: Kickoff", "reply", inReplyTo: "root"), CancellationToken.None);
        var unrelated = await h.Provider.ResolveThreadIdAsync(account, Mail("Hello", "solo"), CancellationToken.None);

        Assert.Equal("thread-from-earlier-sync", thread);
        Assert.Equal("solo@example.edu", unrelated);
    }

    [Fact]
    public async Task SignInFailuresAndMissingSettingsAreReportedForTheUser()
    {
        using var h = new Harness();
        var (account, _, _) = await h.ConnectedAccountAsync();
        h.Mailbox.Password = "changed-on-the-server";
        var refused = await h.Sync.SyncAccountAsync(account);
        Assert.Equal("failed", refused.Status);
        Assert.Contains("app password", refused.Error);

        h.Mailbox.Unreachable = true;
        var unreachable = await h.Sync.SyncAccountAsync(account);
        Assert.Contains("Could not connect", unreachable.Error);

        await h.Kit.Accounts.DisconnectAsync(account, "test");
        var noPassword = await h.Sync.SyncAccountAsync(account);
        Assert.Contains("no saved password", noPassword.Error);
        Assert.Contains("no saved password", (await h.AccountAsync(account)).LastSyncError);
    }

    [Fact]
    public async Task Settings_UseThePresetForTheDomainAndNeverReturnThePassword()
    {
        using var h = new Harness();
        // Gmail usernames cannot hold "_" or "-", so this address cannot be anyone's real mailbox.
        var account = await h.Kit.CreateAccountAsync("kf_sample-user@gmail.com");

        var view = await h.Settings.SaveAsync(account, new ImapSettingsInput(Password: "app-password-1"), "Alex Rivera");

        Assert.Equal(nameof(MailProvider.Imap), view.Provider);
        Assert.True(view.Connected);
        Assert.Equal(new ImapConnectionSettings("imap.gmail.com", 993, true, "kf_sample-user@gmail.com"), view.Imap);
        var saved = await h.AccountAsync(account);
        Assert.DoesNotContain("app-password-1", saved.ProtectedCredential);
        Assert.DoesNotContain("app-password-1", saved.ProviderSettings);
        Assert.Equal("app-password-1", h.Protector.UnprotectImapPassword(saved.ProtectedCredential)!.Password);
        // The password store is separate from OAuth sign-ins: neither reads as the other.
        Assert.Null(h.Protector.UnprotectCredential(saved.ProtectedCredential));
        Assert.DoesNotContain("app-password-1", System.Text.Json.JsonSerializer.Serialize(await h.Kit.Accounts.ListAccountsAsync()));
    }

    [Fact]
    public async Task Settings_KeepTheSavedPasswordWhenItIsOmittedAndValidateTheServer()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync("sam.patel@example.org", provider: MailProvider.Imap);

        var noHost = await Assert.ThrowsAsync<ValidationException>(() => h.Settings.SaveAsync(account, new ImapSettingsInput(Password: "pw"), null));
        Assert.Contains("No preset", noHost.Message);
        await Assert.ThrowsAsync<ValidationException>(() => h.Settings.SaveAsync(account, new ImapSettingsInput("mail.example.org"), null));
        await Assert.ThrowsAsync<ValidationException>(() => h.Settings.SaveAsync(account, new ImapSettingsInput("https://mail.example.org", Password: "pw"), null));
        await Assert.ThrowsAsync<ValidationException>(() => h.Settings.SaveAsync(account, new ImapSettingsInput("mail.example.org", 70000, Password: "pw"), null));

        await h.Settings.SaveAsync(account, new ImapSettingsInput("Mail.Example.org", Password: "first-password"), null);
        var moved = await h.Settings.SaveAsync(account, new ImapSettingsInput(UseSsl: false, Username: "sam"), null);

        Assert.Equal(new ImapConnectionSettings("mail.example.org", 143, false, "sam"), moved.Imap);
        Assert.Equal("first-password", h.Protector.UnprotectImapPassword((await h.AccountAsync(account)).ProtectedCredential)!.Password);

        var disconnected = await h.Kit.Accounts.DisconnectAsync(account, null);
        Assert.False(disconnected.Connected);
        Assert.Equal("mail.example.org", disconnected.Imap!.Host); // The server settings stay for reconnecting.
        await Assert.ThrowsAsync<ValidationException>(() => h.Settings.SaveAsync(account, new ImapSettingsInput(), null));
    }

    [Fact]
    public async Task Settings_TurnAnImportOnlyAccountIntoAnImapAccountAndResetItsCursor()
    {
        using var h = new Harness();
        var account = await h.Kit.CreateAccountAsync("files@example.org");
        await using (var db = h.Kit.Db.CreateDbContext())
        {
            var row = await db.MailAccounts.SingleAsync(a => a.Id == account);
            row.SyncState = "{\"historyId\":\"5\"}";
            await db.SaveChangesAsync();
        }

        await h.Settings.SaveAsync(account, new ImapSettingsInput("imap.example.org", Password: "pw"), null);

        var saved = await h.AccountAsync(account);
        Assert.Equal(MailProvider.Imap, saved.Provider);
        Assert.Null(saved.SyncState);
        Assert.NotNull(saved.ConnectedAtUtc);
        await Assert.ThrowsAsync<MailAccountNotFoundException>(() => h.Settings.SaveAsync(account + 99, new ImapSettingsInput(), null));
    }

    [Theory]
    [InlineData("imap.example.com", true, SecureSocketOptions.SslOnConnect)]
    [InlineData("imap.example.com", false, SecureSocketOptions.StartTls)]
    [InlineData("127.0.0.1", false, SecureSocketOptions.StartTlsWhenAvailable)]
    [InlineData("localhost", false, SecureSocketOptions.StartTlsWhenAvailable)]
    [InlineData("127.0.0.1", true, SecureSocketOptions.SslOnConnect)]
    public void Connection_RequiresTlsUnlessTheServerIsOnThisMachine(string host, bool useSsl, SecureSocketOptions expected) =>
        Assert.Equal(expected, MailKitImapMailClient.SocketOptionsFor(new ImapConnectionSettings(host, 993, useSsl, Me)));

    // Only the domain matters, so no mailbox on a real provider is named here.
    [Theory]
    [InlineData("@gmail.com", "imap.gmail.com")]
    [InlineData("@ICLOUD.com", "imap.mail.me.com")]
    [InlineData("@proton.me", "127.0.0.1")]
    [InlineData("@example.org", null)]
    [InlineData("@outlook.com", null)]
    public void Presets_AreFoundByTheAddressesDomain(string domain, string? host) =>
        Assert.Equal(host, ImapProviderPreset.ForAddress(domain)?.Host);
}
