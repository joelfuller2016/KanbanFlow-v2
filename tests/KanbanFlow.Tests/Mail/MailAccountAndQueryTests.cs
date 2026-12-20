using System.Data.Common;
using System.Text;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests.Mail;

public sealed class MailAccountAndQueryTests
{
    private const string Me = "projects@example.com";

    [Fact]
    public async Task DeletingAnAccount_ReadsTheMailOnlyItHoldsInsideTheDeletionTransaction()
    {
        using var kit = new MailTestKit();
        var mine = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(mine, SampleMail.Build("jordan.ellis@example.edu", Me, "Only mine", messageId: "only@example.edu"));
        var probe = new CommandProbe();
        var accounts = new MailAccountService(new ProbedFactory(kit.Db, probe), kit.Storage);

        var deletion = await accounts.DeleteAccountAsync(mine, "test");

        Assert.Equal(1, deletion.MessagesRemoved);
        // The lookup of the account's own mail is the first query that reads RawPath.
        var lookup = probe.Commands.First(c => c.Text.StartsWith("SELECT", StringComparison.Ordinal) && c.Text.Contains("\"RawPath\"", StringComparison.Ordinal));
        Assert.True(lookup.InTransaction, "the account's own mail is read under the deletion's write transaction");
    }

    [Fact]
    public async Task DeletingAnAccount_KeepsTheFilesOfAnEmailAnotherAccountStoredAgainMeanwhile()
    {
        using var kit = new MailTestKit();
        var mine = await kit.CreateAccountAsync(Me);
        var other = await kit.CreateAccountAsync("owner@example.org");
        var raw = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, owner@example.org", "Shared", messageId: "shared@example.edu",
            attachments: [("a.txt", "text/plain", "abc"u8.ToArray())]);
        await kit.ImportAsync(mine, raw, "m-1");
        string rawPath;
        await using (var db = kit.Db.CreateDbContext())
            rawPath = (await db.MailMessages.SingleAsync()).RawPath;
        // Right after the deletion commits, and before its files are removed, the other account stores the email again.
        var hook = new SecondTransactionHook(() => kit.ImportAsync(other, raw, "o-1"));
        var accounts = new MailAccountService(new ProbedFactory(kit.Db, hook), kit.Storage);

        var deletion = await accounts.DeleteAccountAsync(mine, "test");

        Assert.Equal(1, deletion.MessagesRemoved);
        Assert.True(hook.Ran);
        await using var after = kit.Db.CreateDbContext();
        var kept = await after.MailMessages.Include(m => m.Attachments).SingleAsync();
        Assert.True(kit.Storage.Exists(kept.RawPath));
        Assert.All(kept.Attachments, a => Assert.True(kit.Storage.Exists(a.StoredPath)));
        Assert.Equal(rawPath, kept.RawPath);
    }

    /// <summary>Runs an action just before a context begins its second transaction (test double: test project only).</summary>
    private sealed class SecondTransactionHook(Func<Task> action) : DbTransactionInterceptor
    {
        private int _starts;
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (++_starts == 2)
            {
                await action();
                Ran = true;
            }
            return result;
        }
    }

    /// <summary>Records each command a context runs and whether it ran inside a transaction (test double: test project only).</summary>
    private sealed class CommandProbe : DbCommandInterceptor
    {
        public List<(string Text, bool InTransaction)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, command.Transaction is not null));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ProbedFactory(SqliteTestFactory inner, IInterceptor probe) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>(inner.Options).AddInterceptors(probe).Options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task ChangingOwnAddresses_ResortsTheMailAlreadyHeld()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.ImportAsync(account, SampleMail.Build("Alex Rivera <alex.alias@example.com>", "jordan.ellis@example.edu", "From my alias"));
        async Task<string> DirectionAsync() => (await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items.Single().Direction;
        Assert.Equal("Inbound", await DirectionAsync());

        await kit.Accounts.UpdateAccountAsync(account, new MailAccountUpdate(OwnAddresses: "alex.alias@example.com"), "test");
        Assert.Equal("Outbound", await DirectionAsync());
        Assert.Single((await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Direction: "Outbound"))).Items);

        await kit.Accounts.UpdateAccountAsync(account, new MailAccountUpdate(OwnAddresses: ""), "test");
        Assert.Equal("Inbound", await DirectionAsync());
    }

    [Fact]
    public async Task BccRecipients_CountForParticipantRules()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, participants: "@client.example");
        var raw = System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n",
            $"From: {Me}", "To: jordan.ellis@example.edu", "Bcc: Sam Patel <sam.patel@client.example>", "Subject: Quote",
            "Date: Tue, 01 Dec 2026 15:00:00 +0000", "Message-ID: <quote@example.com>", "MIME-Version: 1.0", "Content-Type: text/plain", "", "Hello.", ""));

        await kit.ImportAsync(account, raw);

        Assert.Equal("Quote", Assert.Single((await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items).Subject);
    }

    [Fact]
    public async Task AddBinding_ByAddressCreatesTheAccountAndRecordsItInProjectHistory()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();

        var binding = await kit.Accounts.AddBindingAsync(project, new MailBindingInput(Address: " Projects@Example.COM ",
            OwnAddresses: "Me.Too@example.net; me.too@example.net", Labels: "INBOX, Clients/Alpha,inbox",
            ParticipantFilter: "example.edu, @partner.org, Jordan.Ellis@example.edu", StartDate: new DateTime(2026, 11, 1, 18, 30, 0)), "Alex Rivera");

        Assert.Equal(Me, binding.Account.Address);
        Assert.Equal(nameof(MailProvider.Gmail), binding.Account.Provider);
        Assert.Equal(["me.too@example.net"], binding.Account.OwnAddresses);
        Assert.Equal(["INBOX", "Clients/Alpha"], binding.Labels);
        Assert.Equal(["@example.edu", "@partner.org", "jordan.ellis@example.edu"], binding.ParticipantFilter);
        Assert.Equal(new DateTime(2026, 11, 1), binding.StartDate);
        Assert.False(binding.Account.Connected);
        await using var db = kit.Db.CreateDbContext();
        var audit = Assert.Single(await db.ActivityEvents.Where(a => a.EventType == "ProjectMailAccountCreated").ToListAsync());
        Assert.Equal(project, audit.ProjectId);
        Assert.Equal("Alex Rivera", audit.Actor);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("two words@example.com")]
    [InlineData("")]
    public async Task AddBinding_RejectsAnInvalidAddress(string address)
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        await Assert.ThrowsAsync<ValidationException>(() => kit.Accounts.AddBindingAsync(project, new MailBindingInput(Address: address), "test"));
    }

    [Fact]
    public async Task AddBinding_RejectsASecondBindingOfTheSameAccountAndAMissingProject()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        await kit.Accounts.AddBindingAsync(project, new MailBindingInput(Address: Me), "test");

        await Assert.ThrowsAsync<ValidationException>(() => kit.Accounts.AddBindingAsync(project, new MailBindingInput(Address: Me), "test"));
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => kit.Accounts.AddBindingAsync(project + 100, new MailBindingInput(Address: Me), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Accounts.AddBindingAsync(project, new MailBindingInput(Address: "x@example.com",
            ParticipantFilter: "nodot"), "test"));
    }

    [Fact]
    public async Task LabelRules_MatchInAnyCase_AndReadACommaInALabelsNameAsASpace()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var inbox = await kit.CreateAccountAsync("inbox@example.com");
        var client = await kit.CreateAccountAsync("client@example.com");
        await kit.AddBindingAsync(project, inbox, labels: "Inbox");
        await kit.AddBindingAsync(project, client, labels: "Client Acme");
        var fromInbox = (await kit.ImportAsync(inbox, SampleMail.Build("jordan.ellis@example.edu", "inbox@example.com", "In the inbox"),
            labels: ["INBOX"])).MessageId;
        var fromClient = (await kit.ImportAsync(client, SampleMail.Build("pat@acme.example", "client@example.com", "Acme"),
            labels: ["Client, Acme"])).MessageId;
        var otherLabel = (await kit.ImportAsync(client, SampleMail.Build("pat@acme.example", "client@example.com", "Elsewhere",
            date: SampleMail.BaseDate.AddHours(1)), labels: ["Client"])).MessageId;

        var page = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Limit: 200));

        Assert.Equal(new[] { fromInbox, fromClient }.Order(), page.Items.Select(m => m.Id).Order());
        Assert.DoesNotContain(otherLabel, page.Items.Select(m => m.Id));
        await using var db = kit.Db.CreateDbContext();
        Assert.Equal(",Client Acme,", (await db.MailMessageSources.SingleAsync(s => s.MailMessageId == fromClient)).Labels);
    }

    [Fact]
    public async Task UpdateBinding_ChangesOnlyWhatWasSentAndCanClearTheStartDate()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        var bindingId = await kit.AddBindingAsync(project, account, startDate: new DateTime(2026, 1, 1), labels: "INBOX");

        var updated = await kit.Accounts.UpdateBindingAsync(project, bindingId, new MailBindingUpdate(SyncEnabled: false), "test");
        Assert.Equal(["INBOX"], updated.Labels);
        Assert.False(updated.SyncEnabled);
        Assert.Equal(new DateTime(2026, 1, 1), updated.StartDate);

        var cleared = await kit.Accounts.UpdateBindingAsync(project, bindingId, new MailBindingUpdate(Labels: "", ClearStartDate: true), "test");
        Assert.Empty(cleared.Labels);
        Assert.Null(cleared.StartDate);
        await Assert.ThrowsAsync<MailBindingNotFoundException>(() => kit.Accounts.UpdateBindingAsync(project + 1, bindingId, new MailBindingUpdate(), "test"));
    }

    [Fact]
    public async Task DeleteAccount_RemovesMailOnlyThatAccountHeldAndKeepsSharedMail()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var mine = await kit.CreateAccountAsync(Me);
        var other = await kit.CreateAccountAsync("owner@example.org");
        await kit.AddBindingAsync(project, mine);
        var own = await kit.ImportAsync(mine, SampleMail.Build("jordan.ellis@example.edu", Me, "Only mine", messageId: "only@example.edu",
            attachments: [("a.txt", "text/plain", "abc"u8.ToArray())]));
        var shared = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, owner@example.org", "Both", messageId: "both@example.edu");
        await kit.ImportAsync(mine, shared, "m-1");
        await kit.ImportAsync(other, shared, "o-1");
        string rawPath;
        await using (var db = kit.Db.CreateDbContext())
            rawPath = (await db.MailMessages.SingleAsync(m => m.Id == own.MessageId)).RawPath;
        Assert.True(kit.Storage.Exists(rawPath));

        var deletion = await kit.Accounts.DeleteAccountAsync(mine, "test");

        Assert.Equal(1, deletion.BindingsRemoved);
        Assert.Equal(1, deletion.MessagesRemoved);
        Assert.False(kit.Storage.Exists(rawPath));
        await using var after = kit.Db.CreateDbContext();
        var remaining = await after.MailMessages.Include(m => m.Sources).SingleAsync();
        Assert.Equal("both@example.edu", remaining.MessageIdHeader);
        Assert.Equal(other, Assert.Single(remaining.Sources).MailAccountId);
        Assert.Single(await after.MailConversations.ToListAsync());
        Assert.Equal(1, await after.ActivityEvents.CountAsync(a => a.EventType == "ProjectMailAccountDeleted" && a.ProjectId == project));
    }

    [Fact]
    public async Task DeletingAProject_RecordsTheRemovalOfItsAccountBindings_AndKeepsTheAccount()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync("projects@example.com");
        await kit.AddBindingAsync(project, account);

        await new TaskService(kit.Db).DeleteProjectAsync(project, "test-deleter");

        await using var db = kit.Db.CreateDbContext();
        var removed = Assert.Single(await db.ActivityEvents.Where(a => a.EventType == "ProjectMailAccountDeleted").ToListAsync());
        Assert.Equal(project, removed.ProjectId);
        Assert.Equal("test-deleter", removed.Actor);
        Assert.False(await db.ProjectMailAccounts.AnyAsync());
        Assert.True(await db.MailAccounts.AnyAsync(a => a.Id == account));
    }

    [Fact]
    public async Task ProjectMail_AppliesEachBindingsStartDateLabelsAndParticipants()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var otherProject = await kit.CreateProjectAsync("Other");
        var dated = await kit.CreateAccountAsync("dated@example.com");
        var labelled = await kit.CreateAccountAsync("labelled@example.com");
        var shared = await kit.CreateAccountAsync("shared@example.com");
        var unbound = await kit.CreateAccountAsync("unbound@example.com");
        await kit.AddBindingAsync(project, dated, startDate: new DateTime(2026, 12, 1), allMail: true);
        await kit.AddBindingAsync(project, labelled, labels: "Clients/Alpha");
        await kit.AddBindingAsync(project, shared, participants: "@example.edu, pat@partner.org");
        await kit.AddBindingAsync(otherProject, unbound);

        async Task<int> Add(int account, string subject, DateTimeOffset date, string from = "jordan.ellis@example.edu", string[]? labels = null) =>
            (await kit.ImportAsync(account, SampleMail.Build(from, "x@example.com", subject, date: date), labels: labels)).MessageId;

        var tooEarly = await Add(dated, "Before start", new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));
        var onTime = await Add(dated, "After start", new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        var labelMatch = await Add(labelled, "Alpha mail", SampleMail.BaseDate, labels: ["INBOX", "Clients/Alpha"]);
        var labelMiss = await Add(labelled, "Other mail", SampleMail.BaseDate, labels: ["INBOX", "Clients/Alpha Two"]);
        var domainMatch = await Add(shared, "From the school", SampleMail.BaseDate, "sam.patel@example.edu");
        var addressMatch = await Add(shared, "From the partner", SampleMail.BaseDate, "pat@partner.org");
        var participantMiss = await Add(shared, "Unrelated", SampleMail.BaseDate, "someone@elsewhere.com");
        var otherProjects = await Add(unbound, "Not ours", SampleMail.BaseDate);

        var page = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Limit: 200));

        Assert.Equal(new[] { onTime, labelMatch, domainMatch, addressMatch }.Order(), page.Items.Select(m => m.Id).Order());
        Assert.Equal(4, page.Total);
        Assert.DoesNotContain(tooEarly, page.Items.Select(m => m.Id));
        Assert.DoesNotContain(labelMiss, page.Items.Select(m => m.Id));
        Assert.DoesNotContain(participantMiss, page.Items.Select(m => m.Id));
        Assert.DoesNotContain(otherProjects, page.Items.Select(m => m.Id));
        Assert.Empty((await kit.Queries.ListProjectMessagesAsync(await kit.CreateProjectAsync("Empty"), new MailMessageQuery())).Items);
    }

    [Fact]
    public async Task ProjectMail_PagesNewestFirstWithoutGapsAndFiltersByKindDirectionAndText()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        for (var i = 0; i < 5; i++)
            await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, $"Update {i}", date: SampleMail.BaseDate.AddHours(i)));
        await kit.ImportAsync(account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Sent by me", date: SampleMail.BaseDate.AddHours(10)));
        await kit.ImportAsync(account, SampleMail.Build("no-reply@example.com", Me, "Automated notice", date: SampleMail.BaseDate.AddHours(11)));

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Limit: 3, Cursor: cursor));
            Assert.Equal(7, page.Total);
            seen.AddRange(page.Items.Select(m => m.Subject));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(["Automated notice", "Sent by me", "Update 4", "Update 3", "Update 2", "Update 1", "Update 0"], seen);

        var outbound = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Direction: "outbound"));
        Assert.Equal("Sent by me", Assert.Single(outbound.Items).Subject);
        Assert.Equal(6, (await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Direction: "Inbound"))).Total);
        Assert.Equal("Automated notice", Assert.Single((await kit.Queries.ListProjectMessagesAsync(project,
            new MailMessageQuery(Kind: "Notification"))).Items).Subject);
        Assert.Equal(5, (await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Search: "UPDATE"))).Total);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Kind: "Fax")));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(Cursor: "%%%")));
    }

    [Fact]
    public async Task Conversations_ListTheProjectsThreadsAndReturnTheirEmailsInOrder()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Budget", messageId: "b1@example.edu"));
        await kit.ImportAsync(account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Budget", inReplyTo: "b1@example.edu",
            date: SampleMail.BaseDate.AddDays(1), cc: "sam.patel@example.edu"));
        await kit.ImportAsync(account, SampleMail.Build("pat.lee@example.edu", Me, "Schedule", date: SampleMail.BaseDate.AddDays(2)));

        var conversations = await kit.Queries.ListProjectConversationsAsync(project, null, null);

        Assert.Equal(2, conversations.Total);
        Assert.Equal(["Schedule", "Budget"], conversations.Items.Select(c => c.Subject));
        var budget = conversations.Items[1];
        Assert.Equal(2, budget.MessageCount);
        Assert.Equal(["jordan.ellis@example.edu", Me, "sam.patel@example.edu"], budget.Participants.Select(p => p.Address).Order());
        Assert.Equal("Re: Budget", budget.LatestMessage.Subject);
        Assert.Equal("Outbound", budget.LatestMessage.Direction);

        var detail = await kit.Queries.GetConversationAsync(budget.Id, project);
        Assert.Equal(["Budget", "Re: Budget"], detail.Messages.Select(m => m.Subject));
        await Assert.ThrowsAsync<MailConversationNotFoundException>(() => kit.Queries.GetConversationAsync(9999, null));
    }

    [Fact]
    public async Task GetMessage_ReturnsBodiesAttachmentsAndEverySource()
    {
        using var kit = new MailTestKit();
        var a = await kit.CreateAccountAsync(Me);
        var b = await kit.CreateAccountAsync("owner@example.org");
        var raw = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, owner@example.org", "Report", "Body text", messageId: "r@example.edu",
            attachments: [("report.pdf", "application/pdf", "%PDF"u8.ToArray())]);
        var imported = await kit.ImportAsync(a, raw, "g-a", "thread-a", ["INBOX"]);
        await kit.ImportAsync(b, raw, "g-b");

        var detail = await kit.Queries.GetMessageAsync(imported.MessageId);

        Assert.Equal("Report", detail.Summary.Subject);
        Assert.Contains("Body text", detail.BodyText);
        Assert.Equal("r@example.edu", detail.MessageIdHeader);
        var attachment = Assert.Single(detail.Attachments);
        Assert.Equal($"/api/mail/messages/{imported.MessageId}/attachments/{attachment.Id}", attachment.DownloadUrl);
        Assert.Equal(["owner@example.org", Me], detail.Sources.Select(s => s.AccountAddress)); // sorted by address
        Assert.Equal(["INBOX"], detail.Sources[1].Labels);
        Assert.Equal("thread-a", detail.Sources[1].ProviderThreadId);
        Assert.Empty(detail.Sources[0].Labels);
        Assert.Equal($"/api/mail/messages/{imported.MessageId}/raw", detail.RawUrl);
        var (_, rawPath) = await kit.Queries.GetRawFileAsync(imported.MessageId);
        Assert.Equal(raw, await File.ReadAllBytesAsync(rawPath));
        await Assert.ThrowsAsync<MailMessageNotFoundException>(() => kit.Queries.GetMessageAsync(9999));
    }

    [Fact]
    public void Storage_RefusesPathsOutsideItsFolderAndCleansFileNames()
    {
        var storage = new MailStorage(Path.Combine(Path.GetTempPath(), "kf-mail-storage-check"));
        Assert.Throws<InvalidOperationException>(() => storage.Resolve("../outside.txt"));
        Assert.Throws<InvalidOperationException>(() => storage.Resolve("raw/../../outside.txt"));
        Assert.Equal("b_c.pdf", MailStorage.SafeFileName("a/b:c.pdf")); // folders are dropped, then unsafe characters
        Assert.Equal("attachment", MailStorage.SafeFileName("..."));
        Assert.EndsWith(".docx", MailStorage.SafeFileName(new string('x', 300) + ".docx"));
        Assert.True(MailStorage.SafeFileName(new string('x', 300) + ".docx").Length <= 120);
    }

    [Fact]
    public void SafeFileName_HoldsANameOfMultiByteCharactersToTheBytesLinuxAllows_AndNeverSplitsACharacter()
    {
        // 80 CJK characters (U+65E5, three bytes each in UTF-8) are under 120 characters but 240 bytes: with the
        // write's temporary suffix (a dot, 32 hex digits and ".tmp") the name would pass the 255 bytes Linux allows.
        var cjk = MailStorage.SafeFileName(new string('\u65E5', 80) + ".pdf");
        Assert.EndsWith(".pdf", cjk);
        Assert.True(Encoding.UTF8.GetByteCount(cjk) <= 150, cjk);
        Assert.True(Encoding.UTF8.GetByteCount("99-" + cjk + "." + Guid.NewGuid().ToString("N") + ".tmp") <= 255);
        // A character outside the basic plane (U+20000) is two UTF-16 units and four bytes; the cut keeps it whole.
        var wide = MailStorage.SafeFileName(string.Concat(Enumerable.Repeat("\U00020000", 100)) + ".txt");
        Assert.EndsWith(".txt", wide);
        Assert.True(Encoding.UTF8.GetByteCount(wide) <= 150, wide);
        Assert.Equal(wide, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(wide)));
        // A Latin name keeps the 120-character limit.
        Assert.Equal(120, MailStorage.SafeFileName(new string('x', 300) + ".docx").Length);
    }

    [Fact]
    public void AddingAnExistingAddress_SaysItKeepsItsProvider_AndHowAFilesAccountConnects()
    {
        var files = new MailAccountView(1, nameof(MailProvider.ImportOnly), "sam@example.org", null, [], false, null, null, null, null, 3, [1],
            DateTime.UtcNow, DateTime.UtcNow);
        var binding = new ProjectMailBindingView(1, 1, files, [], null, [], false, true, DateTime.UtcNow, DateTime.UtcNow);
        static string Added(ProjectMailBindingView added, string chosen) => (string)typeof(KanbanFlow.Components.Shared.ProjectMailSettings)
            .GetMethod("AddedMessage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [added, chosen])!;

        Assert.Equal("sam@example.org added to this project. It is already a Files account, so it keeps that provider. "
            + "Enter its IMAP settings below to read it over IMAP.", Added(binding, nameof(MailProvider.Imap)));
        Assert.EndsWith("Use Connect Microsoft on it below to read it through Microsoft 365.", Added(binding, nameof(MailProvider.Microsoft365)));
        var gmail = binding with { Account = files with { Provider = nameof(MailProvider.Gmail), Connected = true } };
        Assert.Equal("sam@example.org added to this project. It is already a Gmail account, so it keeps that provider.",
            Added(gmail, nameof(MailProvider.Imap)));
        Assert.Equal("sam@example.org added to this project.", Added(gmail, nameof(MailProvider.Gmail)));
    }
}
