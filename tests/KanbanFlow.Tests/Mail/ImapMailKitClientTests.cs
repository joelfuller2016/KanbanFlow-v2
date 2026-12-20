using System.Net;
using System.Net.Sockets;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// The real MailKit IMAP client (KF-43) against a scripted IMAP server on 127.0.0.1: what it sends
/// on the wire proves sync only examines folders and fetches with BODY.PEEK, so no flag changes.
/// </summary>
public sealed class ImapMailKitClientTests
{
    private const string Me = "projects@example.com";

    /// <summary>Commands that would change a mailbox. None may ever reach the server.</summary>
    private static readonly string[] WriteCommands = ["SELECT", "STORE", "UID STORE", "COPY", "UID COPY", "MOVE", "UID MOVE", "EXPUNGE",
        "UID EXPUNGE", "APPEND", "DELETE", "RENAME", "CREATE", "SUBSCRIBE", "UNSUBSCRIBE"];

    private static byte[] Mail(string subject, string id, DateTimeOffset? date = null, string from = "jordan.ellis@example.edu", string to = Me,
        string? inReplyTo = null) =>
        SampleMail.Build(from, to, subject, body: "Body of " + subject, messageId: id + "@example.edu", date: date,
            inReplyTo: inReplyTo is null ? null : inReplyTo + "@example.edu");

    private static ImapConnectionSettings Settings(ScriptedImapServer server, string username = Me) =>
        new("127.0.0.1", server.Port, UseSsl: false, username);

    private static void AssertOnlyRead(ScriptedImapServer server)
    {
        var commands = server.Commands.ToList();
        Assert.DoesNotContain(commands, c => WriteCommands.Any(w => c.StartsWith(w + " ", StringComparison.OrdinalIgnoreCase)
            || c.Equals(w, StringComparison.OrdinalIgnoreCase)));
        var fetches = commands.Where(c => c.StartsWith("UID FETCH", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.All(fetches.Where(f => f.Contains("BODY", StringComparison.OrdinalIgnoreCase)),
            f => Assert.Contains("BODY.PEEK[", f, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MailKitClient_ExaminesFoldersAndDownloadsTheOriginalBytesWithPeek()
    {
        await using var server = await ScriptedImapServer.StartAsync();
        var first = Mail("Scope", "one");
        server.Add(server.Inbox, first);
        server.Add(server.Inbox, Mail("Invoice", "two"), SampleMail.BaseDate.AddDays(1));
        server.Add(server.Sent, Mail("Re: Scope", "three", from: Me, to: "jordan.ellis@example.edu", inReplyTo: "one"));

        await using (var client = new MailKitImapMailClient())
        {
            await client.ConnectAsync(Settings(server), server.Password, CancellationToken.None);
            var folders = await client.ListSyncFoldersAsync(CancellationToken.None);
            Assert.Equal([new ImapFolderInfo("INBOX", "INBOX"), new ImapFolderInfo("SENT", "Sent Items")], folders);

            var inbox = await client.OpenReadOnlyAsync("INBOX", CancellationToken.None);
            Assert.Equal(1700000101u, inbox.UidValidity);
            Assert.Equal(2, inbox.Count);
            var listed = await client.ListMessagesAsync(0, null, CancellationToken.None);
            Assert.Equal([1u, 2u], listed.Select(m => m.Uid));
            Assert.Equal("one@example.edu", MailSyncKit.NormalizeMessageId(listed[0].MessageId));
            Assert.Equal(SampleMail.BaseDate.UtcDateTime, listed[0].InternalDateUtc);
            // A range above the highest UID still matches the last message on the wire; the client drops it.
            Assert.Empty(await client.ListMessagesAsync(2, null, CancellationToken.None));
            // SINCE compares days, one day early; the exact time is checked by the sync.
            Assert.Equal([2u], (await client.ListMessagesAsync(0, SampleMail.BaseDate.UtcDateTime.AddDays(2), CancellationToken.None))
                .Select(m => m.Uid));

            Assert.Equal(first, await client.DownloadAsync(1, CancellationToken.None));
            Assert.Null(await client.DownloadAsync(99, CancellationToken.None));
        }

        var commands = server.Commands.ToList();
        Assert.Contains("EXAMINE INBOX", commands);
        Assert.Contains(commands, c => c.StartsWith("UID FETCH 1 (BODY.PEEK[])", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(commands, c => c.StartsWith("UID SEARCH", StringComparison.OrdinalIgnoreCase) && c.Contains("SINCE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("LOGOUT", commands[^1]);
        AssertOnlyRead(server);
    }

    [Fact]
    public async Task MailKitClient_ReportsAMessageTheServerRefusesAsThatMessagesOwnFailure()
    {
        await using var server = await ScriptedImapServer.StartAsync();
        var first = Mail("Scope", "one");
        server.Add(server.Inbox, first);
        server.Add(server.Inbox, Mail("Damaged", "two"), SampleMail.BaseDate.AddDays(1));
        server.RefusedFetches.Add(2);

        await using var client = new MailKitImapMailClient();
        await client.ConnectAsync(Settings(server), server.Password, CancellationToken.None);
        await client.OpenReadOnlyAsync("INBOX", CancellationToken.None);

        var refused = await Assert.ThrowsAsync<ImapMessageUnreadableException>(() => client.DownloadAsync(2, CancellationToken.None));
        Assert.Equal(2u, refused.Uid);
        // The connection is still good for the other messages.
        Assert.Equal(first, await client.DownloadAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task ImapSync_ThroughMailKitStoresTheMailboxAndChangesNothingInIt()
    {
        await using var server = await ScriptedImapServer.StartAsync();
        server.Add(server.Inbox, Mail("Scope", "one"));
        server.Add(server.Inbox, Mail("Invoice", "two"), SampleMail.BaseDate.AddHours(3));
        server.Add(server.Sent, Mail("Re: Scope", "three", SampleMail.BaseDate.AddHours(1), from: Me, to: "jordan.ellis@example.edu", inReplyTo: "one"));
        using var kit = new MailTestKit();
        var protector = new MailCredentialProtector(new EphemeralDataProtectionProvider());
        var settings = new ImapConnectionService(kit.Db, protector, kit.Accounts, TimeProvider.System);
        var provider = new ImapSyncProvider(new MailKitImapMailClientFactory(), protector, kit.Importer, kit.Db, NullLogger<ImapSyncProvider>.Instance);
        var sync = new MailSyncService(kit.Db, [provider], new MailSyncLocks(), MailSyncOptions.Default, TimeProvider.System, NullLogger<MailSyncService>.Instance);
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me, provider: MailProvider.Imap);
        await settings.SaveAsync(account, new ImapSettingsInput("127.0.0.1", server.Port, false, Me, server.Password), "test");
        await kit.AddBindingAsync(project, account, allMail: true);

        var first = await sync.SyncAccountAsync(account);
        server.Add(server.Inbox, Mail("Re: Invoice", "four", SampleMail.BaseDate.AddHours(4), inReplyTo: "two"));
        var second = await sync.SyncAccountAsync(account);

        Assert.Equal("completed", first.Status);
        Assert.Equal(3, first.Downloaded);
        Assert.Equal("completed", second.Status);
        Assert.True(second.Incremental);
        Assert.Equal(1, second.Downloaded);
        var page = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery());
        Assert.Equal(4, page.Total);
        Assert.Equal(2, (await kit.Queries.ListProjectConversationsAsync(project, null, null)).Total);
        Assert.Contains(page.Items, m => m.Subject == "Re: Scope" && m.Direction == nameof(MailDirection.Outbound));
        AssertOnlyRead(server);
        Assert.Equal(2, server.Commands.Count(c => c.StartsWith("LOGIN", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task MailKitClient_ReportsAWrongPasswordForTheUser()
    {
        await using var server = await ScriptedImapServer.StartAsync();
        await using var client = new MailKitImapMailClient();

        var error = await Assert.ThrowsAsync<MailSyncException>(() => client.ConnectAsync(Settings(server), "not-the-password", CancellationToken.None));

        Assert.Contains("refused the sign-in", error.Message);
        Assert.Contains("app password", error.Message);
    }

    [Fact]
    public async Task MailKitClient_ReportsAServerThatCannotBeReached()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        await using var client = new MailKitImapMailClient();

        var error = await Assert.ThrowsAsync<MailSyncException>(() =>
            client.ConnectAsync(new ImapConnectionSettings("127.0.0.1", port, false, Me), "pw", CancellationToken.None));

        Assert.Contains($"127.0.0.1:{port}", error.Message);
    }
}
