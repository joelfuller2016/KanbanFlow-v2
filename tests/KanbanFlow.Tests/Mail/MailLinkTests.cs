using System.Data.Common;
using System.Reflection;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests.Mail;

/// <summary>KF-38: the All mail and Project lists, email links, and the filters built on them.</summary>
public sealed class MailLinkTests
{
    private const string Me = "projects@example.com";

    private sealed class Setup : IDisposable
    {
        public MailTestKit Kit { get; } = new();
        public MailLinkService Links { get; }
        public int Project { get; private set; }
        public int Account { get; private set; }
        public int TaskId { get; private set; }

        public Setup() => Links = new MailLinkService(Kit.Db, TimeProvider.System);

        public static async Task<Setup> CreateAsync(bool allMail = false, string? participants = null)
        {
            var setup = new Setup();
            setup.Project = await setup.Kit.CreateProjectAsync();
            setup.Account = await setup.Kit.CreateAccountAsync(Me);
            await setup.Kit.AddBindingAsync(setup.Project, setup.Account, participants: participants, allMail: allMail);
            await using var db = setup.Kit.Db.CreateDbContext();
            var feature = new Feature { ProjectId = setup.Project, Name = "Feature" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Copy autoload rules" };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            setup.TaskId = task.Id;
            return setup;
        }

        public Task<MailImportResult> ImportAsync(string from, string subject, DateTimeOffset? date = null, string? id = null, string? inReplyTo = null,
            string to = Me, IEnumerable<(string, string, byte[])>? attachments = null) =>
            Kit.ImportAsync(Account, SampleMail.Build(from, to, subject, date: date, messageId: id, inReplyTo: inReplyTo,
                references: inReplyTo is null ? null : [inReplyTo], attachments: attachments));

        public async Task<IReadOnlyList<MailMessageSummary>> ListAsync(string scope = "project", string? linkState = null, bool? waiting = null,
            bool? files = null, string? participant = null, int? taskId = null) =>
            (await Kit.Queries.ListProjectMessagesAsync(Project, new MailMessageQuery(Limit: 200, Scope: scope, LinkState: linkState,
                WaitingOnReply: waiting, HasAttachments: files, Participant: participant, TaskId: taskId))).Items;

        public void Dispose() => Kit.Dispose();
    }

    [Fact]
    public async Task LinkingReadsTheEmailsLinksInsideItsWriteTransaction()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        var probe = new LinkLookupProbe();
        var links = new MailLinkService(new ProbedFactory(s.Kit.Db, probe), TimeProvider.System);

        await links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId), "test");
        await links.RejectAsync(s.Project, email.MessageId, null, "test");

        // Linking reads the conversation's "not this project" marks, then the email's own links; rejecting reads the email's links.
        Assert.Equal(3, probe.Lookups.Count);
        Assert.All(probe.Lookups, inTransaction => Assert.True(inTransaction, "the lookup of the email's links runs under the write lock"));
    }

    [Fact]
    public async Task ASuggestion_NeverReplacesAPersonsDecision_ReadUnderTheWriteLock()
    {
        using var s = await Setup.CreateAsync();
        var verified = await s.ImportAsync("jordan.ellis@example.edu", "Verified", id: "verified@example.edu");
        var rejected = await s.ImportAsync("jordan.ellis@example.edu", "Rejected", id: "rejected@example.edu");
        var reply = await s.ImportAsync("jordan.ellis@example.edu", "Re: Rejected", id: "reply@example.edu", inReplyTo: "rejected@example.edu");
        var open = await s.ImportAsync("sam.patel@example.edu", "Open", id: "open@example.edu");
        Assert.Equal(rejected.ConversationId, reply.ConversationId);
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: verified.MessageId), "Alex Rivera");
        await s.Links.RejectAsync(s.Project, null, rejected.ConversationId, "Alex Rivera");
        var probe = new LinkLookupProbe();
        var links = new MailLinkService(new ProbedFactory(s.Kit.Db, probe), TimeProvider.System);
        MailLinkInput Suggestion(int messageId, int? taskId = null) =>
            new(MessageId: messageId, TaskId: taskId, State: "Suggested", Source: "Ai", Confidence: 0.9, Evidence: "Mentions the rules.");

        Assert.Null(await links.SuggestLinkAsync(s.Project, Suggestion(verified.MessageId), "Mail AI"));
        Assert.Null(await links.SuggestLinkAsync(s.Project, Suggestion(reply.MessageId, s.TaskId), "Mail AI")); // its conversation is not this project
        var saved = await links.SuggestLinkAsync(s.Project, Suggestion(open.MessageId), "Mail AI");
        var beside = await links.SuggestLinkAsync(s.Project, Suggestion(verified.MessageId, s.TaskId), "Mail AI"); // no one decided about the task

        Assert.Equal(("Suggested", "Ai", "Mentions the rules."), (saved!.State, saved.Source, saved.Evidence));
        Assert.Equal(("Suggested", "Ai", s.TaskId), (beside!.State, beside.Source, beside.TaskId));
        var kept = (await s.Links.ListLinksAsync(s.Project, verified.MessageId, null, null)).Single(l => l.TaskId is null);
        Assert.Equal(("Verified", "User", (string?)null), (kept.State, kept.Source, kept.Evidence));
        Assert.Equal("Rejected", Assert.Single(await s.Links.ListLinksAsync(s.Project, null, rejected.ConversationId, null)).State);
        Assert.NotEmpty(probe.Lookups);
        Assert.All(probe.Lookups, inTransaction => Assert.True(inTransaction, "a person's decision is read under the write lock"));
    }

    /// <summary>Records whether each read of an email's links ran inside a transaction (test double: test project only).</summary>
    private sealed class LinkLookupProbe : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<bool> Lookups { get; } = [];

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("FROM \"MailLinks\" AS", StringComparison.Ordinal)
                && command.CommandText.Contains("\"MailConversationId\" =", StringComparison.Ordinal) | command.CommandText.Contains("\"MailConversationId\" IS NULL", StringComparison.Ordinal))
                Lookups.Add(command.Transaction is not null);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ProbedFactory(SqliteTestFactory inner, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor probe)
        : Microsoft.EntityFrameworkCore.IDbContextFactory<KanbanFlow.Data.AppDbContext>
    {
        public KanbanFlow.Data.AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<KanbanFlow.Data.AppDbContext>(inner.Options).AddInterceptors(probe).Options);

        public Task<KanbanFlow.Data.AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task VerifyingASuggestion_KeepsItsConfidenceAndEvidence()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, State: "Suggested", Source: "Ai", Confidence: 0.7,
            Evidence: "Mentions the autoload rules."), "Mail AI");

        var verified = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, State: "Verified"), "Alex Rivera");

        Assert.Equal(("Verified", 0.7, "Mentions the autoload rules."), (verified.State, verified.Confidence, verified.Evidence));
        Assert.Single(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
    }

    [Fact]
    public async Task DeletingAnAccount_RemovesTheLinksOfItsOwnMail_InTheHistory()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        var onMessage = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, TaskId: s.TaskId), "test");
        var onConversation = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: email.ConversationId), "test");

        await s.Kit.Accounts.DeleteAccountAsync(s.Account, "Alex Rivera");

        await using var db = s.Kit.Db.CreateDbContext();
        Assert.Empty(await db.MailLinks.ToListAsync());
        var removed = await db.ActivityEvents.AsNoTracking().Where(e => e.EntityType == "MailLink" && e.EventType == "MailLinkDeleted").ToListAsync();
        Assert.Equal([onMessage.Id, onConversation.Id], removed.Select(e => e.EntityId).Order());
        Assert.All(removed, e => Assert.Equal("Alex Rivera", e.Actor));
        Assert.Contains(removed, e => e.ProjectId == s.Project && e.TaskId == s.TaskId);
    }

    [Fact]
    public async Task ChangingALinksState_KeepsItsTaskSourceConfidenceAndEvidence()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        var link = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, TaskId: s.TaskId, Source: "Ai",
            Confidence: 0.82, Evidence: "Asks to copy the autoload rules."), "Alex Rivera");

        var demoted = await s.Links.SetLinkStateAsync(s.Project, link.Id, "Suggested", "Sam Patel");

        Assert.Equal(("Suggested", "Ai", 0.82, "Asks to copy the autoload rules.", s.TaskId), (demoted.State, demoted.Source, demoted.Confidence,
            demoted.Evidence, demoted.TaskId));
        await using var db = s.Kit.Db.CreateDbContext();
        var change = await db.ActivityEvents.AsNoTracking().Where(e => e.EntityType == "MailLink" && e.EventType == "MailLinkUpdated").SingleAsync();
        Assert.Equal("Sam Patel", change.Actor);
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkStateAsync(s.Project, link.Id, "Rejected", "Sam Patel"));
        await Assert.ThrowsAsync<MailLinkNotFoundException>(() => s.Links.SetLinkStateAsync(s.Project, link.Id + 100, "Verified", "Sam Patel"));
    }

    [Fact]
    public async Task DeletingATaskOrFeature_TurnsItsEmailLinksIntoProjectLinks_InTheHistory()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        var second = await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(1), id: "budget@example.edu");
        int featureId;
        await using (var db = s.Kit.Db.CreateDbContext())
            featureId = await db.Tasks.Where(t => t.Id == s.TaskId).Select(t => t.FeatureId).SingleAsync();
        var onTask = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: first.MessageId, TaskId: s.TaskId), "test");
        var onFeature = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: second.MessageId, FeatureId: featureId), "test");

        await new TaskService(s.Kit.Db).DeleteAsync(s.TaskId, "Alex Rivera");
        await using (var db = s.Kit.Db.CreateDbContext())
        {
            await ProjectGraphDeleter.DeleteFeatureTreeAsync(db, featureId);
            await db.SaveChangesWithAuditAsync("Sam Patel");
        }

        await using var after = s.Kit.Db.CreateDbContext();
        var links = await after.MailLinks.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.All(links, l => Assert.Null(l.TaskItemId));
        Assert.All(links, l => Assert.Null(l.FeatureId));
        var changes = await after.ActivityEvents.AsNoTracking().Where(e => e.EntityType == "MailLink" && e.EventType == "MailLinkUpdated")
            .OrderBy(e => e.Id).ToListAsync();
        Assert.Equal([(onTask.Id, "Alex Rivera"), (onFeature.Id, "Sam Patel")], changes.Select(e => (e.EntityId, e.Actor!)));
        Assert.Contains($"\"taskItemId\":{s.TaskId}", changes[0].BeforeJson);
        Assert.Contains($"\"featureId\":{featureId}", changes[1].BeforeJson);
    }

    [Fact]
    public async Task WaitingOnReply_IgnoresNewerMailOnlyAnotherAccountHolds()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var question = await s.ImportAsync("jordan.ellis@example.edu", "Question", id: "question@example.edu");
        // A reply held only by an account this project does not read.
        var elsewhere = await s.Kit.CreateAccountAsync("other@example.org");
        await s.Kit.ImportAsync(elsewhere, SampleMail.Build("other@example.org", "jordan.ellis@example.edu", "Re: Question",
            date: SampleMail.BaseDate.AddHours(1), messageId: "reply@example.org", inReplyTo: "question@example.edu", references: ["question@example.edu"]));

        var waiting = await s.ListAsync(scope: "all", waiting: true);

        Assert.Equal(question.MessageId, Assert.Single(waiting).Id);
    }

    [Fact]
    public async Task ConversationMerges_MoveLinksThroughTheAuditedSave()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "scope@example.edu");
        var second = await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(1), id: "budget@example.edu");
        Assert.NotEqual(first.ConversationId, second.ConversationId);
        var later = new[] { first.ConversationId!.Value, second.ConversationId!.Value }.Max();
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: later, TaskId: s.TaskId), "Alex Rivera");

        // One reply that references both emails joins their conversations.
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Scope and budget", date: SampleMail.BaseDate.AddHours(2),
            messageId: "both@example.edu", inReplyTo: "scope@example.edu", references: ["scope@example.edu", "budget@example.edu"]);
        var merged = await s.Kit.ImportAsync(s.Account, raw);

        var link = Assert.Single(await s.Links.ListLinksAsync(s.Project, null, merged.ConversationId, null));
        Assert.Equal(merged.ConversationId, link.ConversationId);
        await using var db = s.Kit.Db.CreateDbContext();
        var moved = await db.ActivityEvents.SingleAsync(e => e.EventType == "MailLinkUpdated");
        Assert.Equal(MailImportService.SystemActor, moved.Actor);
        Assert.Equal(s.TaskId, moved.TaskId);
    }

    [Fact]
    public async Task TaskMail_ShowsOnlyMailInTheProjectsAccounts()
    {
        using var s = await Setup.CreateAsync();
        var kickoff = await s.ImportAsync("jordan.ellis@example.edu", "Kickoff", id: "kickoff@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: kickoff.ConversationId, TaskId: s.TaskId), "Alex Rivera");
        // A reply in the same conversation, held only by an account the project does not use.
        var elsewhere = await s.Kit.CreateAccountAsync("other@example.com");
        await s.Kit.ImportAsync(elsewhere, SampleMail.Build("jordan.ellis@example.edu", "other@example.com", "Re: Kickoff",
            date: SampleMail.BaseDate.AddHours(1), messageId: "elsewhere@example.edu", inReplyTo: "kickoff@example.edu", references: ["kickoff@example.edu"]));

        var taskMail = await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId);

        Assert.Equal("Kickoff", Assert.Single(taskMail.Items).Subject);
    }

    [Fact]
    public async Task ParticipantFilter_FindsTheSenderBehindANotice_AndFiltersApplyToConversations()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        // An email from Jordan first, so the later notice's actor resolves to Jordan's address.
        await s.ImportAsync("Jordan Ellis <jordan.ellis@example.edu>", "Hello", SampleMail.BaseDate.AddHours(-1), id: "hello@example.edu");
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("\"Jordan Ellis (via Google Drive)\" <drive-shares-dm-noreply@google.com>", Me,
            "Document shared with you: \"Scope\"", "Jordan Ellis shared a document.", messageId: "share@example.edu"));
        await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(1), id: "budget2@example.edu");

        var fromJordan = await s.ListAsync(participant: "jordan.ellis@example.edu");
        var conversations = await s.Kit.Queries.ListProjectConversationsAsync(s.Project, 50, null, default, "project",
            new MailMessageQuery(Search: "budget"));
        var timeline = await s.Kit.Queries.GetProjectTimelineAsync(s.Project, "project", 50, default, new MailMessageQuery(Search: "budget"));

        Assert.Equal(2, fromJordan.Count);
        Assert.Contains(fromJordan, m => m.Kind == "FileShare" && m.ActorAddress == "jordan.ellis@example.edu");
        Assert.Equal("Budget", Assert.Single(conversations.Items).Subject);
        Assert.Single(timeline.Rows);
    }

    [Fact]
    public async Task AnAccountBoundWithoutARule_FillsAllMailOnlyUntilEmailsAreLinked()
    {
        using var s = await Setup.CreateAsync();
        var a = await s.ImportAsync("jordan.ellis@example.edu", "Scope question");
        var b = await s.ImportAsync("sam.patel@example.edu", "Lunch", SampleMail.BaseDate.AddHours(1));

        Assert.Equal(2, (await s.ListAsync("all")).Count);
        Assert.Empty(await s.ListAsync("project"));

        var link = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId), "Alex Rivera");

        var project = Assert.Single(await s.ListAsync("project"));
        Assert.Equal(a.MessageId, project.Id);
        Assert.Equal("Verified", project.Link!.State);
        Assert.Equal("User", project.Link.Source);
        var all = await s.ListAsync("all");
        Assert.Equal("None", all.Single(m => m.Id == b.MessageId).Link!.State);
        await using var db = s.Kit.Db.CreateDbContext();
        var audit = await db.ActivityEvents.SingleAsync(e => e.EventType == "MailLinkCreated");
        Assert.Equal(s.Project, audit.ProjectId);
        Assert.Equal(link.Id, audit.EntityId);
        Assert.Equal("Alex Rivera", audit.Actor);
    }

    [Fact]
    public async Task Rules_PutMatchingMailInTheProjectAsVerified()
    {
        using var s = await Setup.CreateAsync(participants: "@example.edu");
        await s.ImportAsync("jordan.ellis@example.edu", "From the school");
        await s.ImportAsync("someone@elsewhere.org", "Unrelated", SampleMail.BaseDate.AddHours(1));

        var project = Assert.Single(await s.ListAsync());
        Assert.Equal("From the school", project.Subject);
        Assert.Equal("Rule", project.Link!.Source);
        Assert.Equal(2, (await s.ListAsync("all")).Count);
        Assert.Single(await s.ListAsync("all", linkState: "unlinked"));
        Assert.Single(await s.ListAsync("all", linkState: "verified"));
    }

    [Fact]
    public async Task ConversationLinks_CoverLaterRepliesAndTaskLinksListTheTasksMail()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Autoload rules", id: "auto-1@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: first.ConversationId, TaskId: s.TaskId), "test");

        var reply = await s.ImportAsync(Me, "Re: Autoload rules", SampleMail.BaseDate.AddHours(2), "auto-2@example.com", "auto-1@example.edu",
            to: "jordan.ellis@example.edu");

        Assert.Equal(first.ConversationId, reply.ConversationId);
        var project = await s.ListAsync();
        Assert.Equal(2, project.Count);
        Assert.All(project, m => Assert.Equal([s.TaskId], m.Link!.TaskIds));
        Assert.Equal(2, (await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items.Count);
        Assert.Equal(2, (await s.ListAsync("all", taskId: s.TaskId)).Count);
        await using var db = s.Kit.Db.CreateDbContext();
        Assert.Equal(s.TaskId, (await db.ActivityEvents.SingleAsync(e => e.EventType == "MailLinkCreated")).TaskId);
    }

    [Fact]
    public async Task VerifiedEmails_SuggestTheRestOfTheirConversation()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Budget", id: "b-1@example.edu");
        var second = await s.ImportAsync(Me, "Re: Budget", SampleMail.BaseDate.AddHours(1), "b-2@example.com", "b-1@example.edu",
            to: "jordan.ellis@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: first.MessageId), "test");

        var project = await s.ListAsync();
        Assert.Equal(2, project.Count);
        var suggested = project.Single(m => m.Id == second.MessageId).Link!;
        Assert.Equal("Suggested", suggested.State);
        Assert.Equal("Thread", suggested.Source);
        Assert.Equal(second.MessageId, Assert.Single(await s.ListAsync("all", linkState: "suggested")).Id);
    }

    [Fact]
    public async Task Rejection_RemovesMailFromTheProjectUntilUndoneOrLinkedAgain()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var a = await s.ImportAsync("jordan.ellis@example.edu", "Newsletter");
        await s.ImportAsync("sam.patel@example.edu", "Real work", SampleMail.BaseDate.AddHours(1));
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId, TaskId: s.TaskId), "test");

        var rejection = await s.Links.RejectAsync(s.Project, a.MessageId, null, "test");

        Assert.Equal("Rejected", rejection.State);
        Assert.DoesNotContain(a.MessageId, (await s.ListAsync()).Select(m => m.Id));
        Assert.Equal(a.MessageId, Assert.Single(await s.ListAsync("all", linkState: "rejected")).Id);
        Assert.Empty((await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items); // the task link went with the rejection
        Assert.Equal("Rejected", (await s.ListAsync("all")).Single(m => m.Id == a.MessageId).Link!.State);

        await s.Links.RemoveLinkAsync(s.Project, rejection.Id, "test");
        Assert.Contains(a.MessageId, (await s.ListAsync()).Select(m => m.Id)); // the rule applies again

        await s.Links.RejectAsync(s.Project, a.MessageId, null, "test");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId), "test");
        Assert.Contains(a.MessageId, (await s.ListAsync()).Select(m => m.Id)); // linking clears the rejection
        Assert.DoesNotContain((await s.Links.ListLinksAsync(s.Project, a.MessageId, null, null)), l => l.State == "Rejected");
    }

    [Fact]
    public async Task LinkingOneEmailOfARejectedConversation_LinksIt_AndKeepsTheRestRejected()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Housing form", id: "h-1@example.edu");
        var second = await s.ImportAsync(Me, "Re: Housing form", SampleMail.BaseDate.AddHours(1), "h-2@example.com", "h-1@example.edu",
            to: "jordan.ellis@example.edu");
        var third = await s.ImportAsync("jordan.ellis@example.edu", "Re: Housing form", SampleMail.BaseDate.AddHours(2), "h-3@example.edu",
            "h-2@example.com");
        await s.Links.RejectAsync(s.Project, null, first.ConversationId, "test");

        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: second.MessageId, TaskId: s.TaskId), "test");

        Assert.Equal(second.MessageId, Assert.Single((await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items).Id);
        Assert.Equal("Verified", (await s.ListAsync("all")).Single(m => m.Id == second.MessageId).Link!.State);
        Assert.Equal([first.MessageId, third.MessageId], (await s.ListAsync("all", linkState: "rejected")).Select(m => m.Id).Order());
        Assert.Equal([second.MessageId], (await s.ListAsync()).Select(m => m.Id));
    }

    [Fact]
    public async Task LinkingAWholeConversation_ClearsNotThisProjectOnItsEmails()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Budget", id: "bg-1@example.edu");
        var second = await s.ImportAsync(Me, "Re: Budget", SampleMail.BaseDate.AddHours(1), "bg-2@example.com", "bg-1@example.edu",
            to: "jordan.ellis@example.edu");
        await s.Links.RejectAsync(s.Project, second.MessageId, null, "test");

        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: first.ConversationId, TaskId: s.TaskId), "test");

        Assert.Empty(await s.ListAsync("all", linkState: "rejected"));
        Assert.Equal(2, (await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items.Count);
    }

    [Fact]
    public async Task TaskMail_PagesNewestFirst_WithTheTotal()
    {
        using var s = await Setup.CreateAsync();
        var ids = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            var email = await s.ImportAsync("jordan.ellis@example.edu", $"Update {i}", SampleMail.BaseDate.AddHours(i), $"u-{i}@example.edu");
            await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, TaskId: s.TaskId), "test");
            ids.Add(email.MessageId);
        }

        var first = await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId, limit: 2);
        var second = await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId, limit: 2, cursor: first.NextCursor);

        Assert.Equal(3, first.Total);
        Assert.Equal([ids[2], ids[1]], first.Items.Select(m => m.Id));
        Assert.NotNull(first.NextCursor);
        Assert.Equal([ids[0]], second.Items.Select(m => m.Id));
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task DeletingAProject_RecordsTheRemovalOfEachOfItsEmailLinks()
    {
        using var s = await Setup.CreateAsync();
        var linked = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "sc-1@example.edu");
        var toTask = await s.ImportAsync("jordan.ellis@example.edu", "Plan", SampleMail.BaseDate.AddHours(1), "pl-1@example.edu");
        var rejected = await s.ImportAsync("alex.rivera@example.org", "Lunch", SampleMail.BaseDate.AddHours(2), "lu-1@example.org");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: linked.MessageId), "test");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: toTask.MessageId, TaskId: s.TaskId), "test");
        await s.Links.RejectAsync(s.Project, rejected.MessageId, null, "test");

        await new TaskService(s.Kit.Db).DeleteProjectAsync(s.Project, "test-deleter");

        await using var db = s.Kit.Db.CreateDbContext();
        Assert.False(await db.MailLinks.AnyAsync());
        var removals = await db.ActivityEvents.Where(e => e.EventType == "MailLinkDeleted").ToListAsync();
        Assert.Equal(3, removals.Count);
        Assert.All(removals, e => Assert.Equal("test-deleter", e.Actor));
    }

    [Fact]
    public async Task Demote_TurnsAVerifiedLinkIntoASuggestionAndRelinkingUpdatesTheSameLink()
    {
        using var s = await Setup.CreateAsync();
        var a = await s.ImportAsync("jordan.ellis@example.edu", "Maybe related");
        var link = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId), "test");

        var demoted = await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId, State: "Suggested", Source: "Ai",
            Confidence: 0.4, Evidence: "Mentions the budget."), "test");

        Assert.Equal(link.Id, demoted.Id);
        var state = Assert.Single(await s.ListAsync()).Link!;
        Assert.Equal("Suggested", state.State);
        Assert.Equal("Ai", state.Source);
        Assert.Equal(0.4, state.Confidence);
        Assert.Equal("Mentions the budget.", state.Evidence);
        Assert.Single(await s.Links.ListLinksAsync(s.Project, a.MessageId, null, null));
    }

    [Fact]
    public async Task Links_AreValidatedAgainstTheProject()
    {
        using var s = await Setup.CreateAsync();
        var a = await s.ImportAsync("jordan.ellis@example.edu", "Ours");
        var stranger = await s.Kit.CreateAccountAsync("other@example.org");
        var foreign = await s.Kit.ImportAsync(stranger, SampleMail.Build("x@example.org", "other@example.org", "Not ours"));
        var otherProject = await s.Kit.CreateProjectAsync("Other");

        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: foreign.MessageId), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project,
            new MailLinkInput(MessageId: a.MessageId, ConversationId: a.ConversationId), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(otherProject, new MailLinkInput(MessageId: a.MessageId), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId, State: "Rejected"), "test"));
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId, Confidence: 2), "test"));
        await Assert.ThrowsAsync<MailMessageNotFoundException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: 9999), "test"));
        await Assert.ThrowsAsync<MailLinkNotFoundException>(() => s.Links.RemoveLinkAsync(s.Project, 9999, "test"));
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => s.Links.ListLinksAsync(9999, null, null, null));

        int otherTask;
        await using (var db = s.Kit.Db.CreateDbContext())
        {
            var feature = new Feature { ProjectId = otherProject, Name = "F" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Other task" };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            otherTask = task.Id;
        }
        await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: a.MessageId, TaskId: otherTask), "test"));
    }

    [Fact]
    public async Task MergingConversations_MovesTheirLinks()
    {
        using var s = await Setup.CreateAsync();
        var left = await s.ImportAsync("jordan.ellis@example.edu", "Alpha", id: "alpha@example.edu");
        var right = await s.ImportAsync("sam.patel@example.edu", "Beta", SampleMail.BaseDate.AddHours(1), "beta@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: right.ConversationId, TaskId: s.TaskId), "test");

        await s.Kit.ImportAsync(s.Account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Alpha and Beta", date: SampleMail.BaseDate.AddHours(2),
            references: ["alpha@example.edu", "beta@example.edu"]));

        await using var db = s.Kit.Db.CreateDbContext();
        var conversation = await db.MailConversations.SingleAsync();
        Assert.Equal(conversation.Id, (await db.MailLinks.SingleAsync()).MailConversationId);
        Assert.Equal(3, (await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items.Count);
        Assert.Equal(Math.Min(left.ConversationId!.Value, right.ConversationId!.Value), conversation.Id);
    }

    [Fact]
    public async Task Filters_FindMailWaitingOnAReplyAttachmentsAndParticipants()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        await s.ImportAsync("jordan.ellis@example.edu", "Answered", id: "q-1@example.edu");
        await s.ImportAsync(Me, "Re: Answered", SampleMail.BaseDate.AddHours(1), "q-2@example.com", "q-1@example.edu", to: "jordan.ellis@example.edu");
        await s.ImportAsync("sam.patel@example.edu", "Still open", SampleMail.BaseDate.AddHours(2), "open@example.edu",
            attachments: [("plan.pdf", "application/pdf", "%PDF"u8.ToArray())]);
        await s.ImportAsync("no-reply@example.com", "Automated", SampleMail.BaseDate.AddHours(3));

        Assert.Equal("Still open", Assert.Single(await s.ListAsync(waiting: true)).Subject);
        Assert.Equal("Still open", Assert.Single(await s.ListAsync(files: true)).Subject);
        Assert.Equal(3, (await s.ListAsync(files: false)).Count);
        Assert.Equal(2, (await s.ListAsync(participant: "jordan.ellis@example.edu")).Count);
        Assert.Equal(3, (await s.ListAsync(participant: "@example.edu")).Count);
    }

    [Fact]
    public async Task TimelineAndParticipants_DescribeTheProjectsConversations()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        await s.ImportAsync("Jordan Ellis <jordan.ellis@example.edu>", "Kickoff", id: "k-1@example.edu");
        await s.ImportAsync(Me, "Re: Kickoff", SampleMail.BaseDate.AddDays(1), "k-2@example.com", "k-1@example.edu", to: "jordan.ellis@example.edu");
        await s.ImportAsync("Sam Patel <sam.patel@example.edu>", "Invoice", SampleMail.BaseDate.AddDays(3));

        var timeline = await s.Kit.Queries.GetProjectTimelineAsync(s.Project, "project", null);

        Assert.Equal(2, timeline.TotalConversations);
        Assert.Equal(["Invoice", "Kickoff"], timeline.Rows.Select(r => r.Subject));
        var kickoff = timeline.Rows[1];
        Assert.Equal(["Inbound", "Outbound"], kickoff.Points.Select(p => p.Direction));
        Assert.Equal(SampleMail.BaseDate.UtcDateTime, timeline.From);
        Assert.Equal(SampleMail.BaseDate.AddDays(3).UtcDateTime, timeline.To);

        var people = await s.Kit.Queries.ListProjectParticipantsAsync(s.Project, "project", 10);
        Assert.Equal("jordan.ellis@example.edu", people[0].Participant.Address);
        Assert.Equal("Jordan Ellis", people[0].Participant.Name);
        Assert.Equal(2, people[0].Count);
        Assert.DoesNotContain(people, p => p.Participant.Address == Me); // the mailbox owner is not a "person" here
    }
    // ── KF-38 review fixes ──

    [Fact]
    public async Task ASuggestionFromARuleTheThreadAiOrATie_NeverBringsBackMailMarkedNotThisProject()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Housing form", id: "s-1@example.edu");
        var reply = await s.ImportAsync(Me, "Re: Housing form", SampleMail.BaseDate.AddHours(1), "s-2@example.com", "s-1@example.edu",
            to: "jordan.ellis@example.edu");
        await s.Links.RejectAsync(s.Project, first.MessageId, null, "Alex Rivera");
        await s.Links.RejectAsync(s.Project, null, reply.ConversationId, "Alex Rivera");

        foreach (var source in new[] { "Ai", "Rule", "Thread", "Tie" })
        {
            await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project,
                new MailLinkInput(MessageId: first.MessageId, State: "Suggested", Source: source, Confidence: 0.6), "Mail AI"));
            await Assert.ThrowsAsync<ValidationException>(() => s.Links.SetLinkAsync(s.Project,
                new MailLinkInput(ConversationId: reply.ConversationId, State: "Suggested", Source: source), "Mail AI"));
        }
        Assert.Empty(await s.ListAsync());
        Assert.Equal(2, (await s.Links.ListLinksAsync(s.Project, null, reply.ConversationId, null)).Count(l => l.State == "Rejected"));

        // A person's own suggestion, like a verified link, still overrides the mark.
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: first.MessageId, State: "Suggested"), "Alex Rivera");
        Assert.Equal([first.MessageId], (await s.ListAsync()).Select(m => m.Id));
    }

    [Fact]
    public async Task RejectingAConversation_RemovesItsEmailsOwnLinksHere_AndKeepsAMarkOnOneEmail()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Budget", id: "r-1@example.edu");
        var reply = await s.ImportAsync(Me, "Re: Budget", SampleMail.BaseDate.AddHours(1), "r-2@example.com", "r-1@example.edu",
            to: "jordan.ellis@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: reply.MessageId, TaskId: s.TaskId), "Alex Rivera");
        await s.Links.RejectAsync(s.Project, first.MessageId, null, "Alex Rivera");

        var rejection = await s.Links.RejectAsync(s.Project, null, first.ConversationId, "Alex Rivera");
        await s.Links.RemoveLinkAsync(s.Project, rejection.Id, "Alex Rivera");

        Assert.Empty((await s.Kit.Queries.ListTaskMessagesAsync(s.TaskId)).Items);
        var left = await s.Links.ListLinksAsync(s.Project, null, first.ConversationId, null);
        Assert.Equal([(first.MessageId, "Rejected")], left.Select(l => (l.MessageId, l.State)));
    }

    [Fact]
    public async Task UndoOnOneEmail_BringsBackOnlyIt_AndTheToggleBringsBackTheWholeConversation()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var first = await s.ImportAsync("jordan.ellis@example.edu", "Offer", id: "u-1@example.edu");
        var second = await s.ImportAsync("jordan.ellis@example.edu", "Re: Offer", SampleMail.BaseDate.AddHours(1), "u-2@example.edu", "u-1@example.edu");
        var third = await s.ImportAsync("jordan.ellis@example.edu", "Re: Offer", SampleMail.BaseDate.AddHours(2), "u-3@example.edu", "u-2@example.edu");
        await s.Links.RejectAsync(s.Project, null, first.ConversationId, "Alex Rivera");

        await s.Links.UndoRejectionAsync(s.Project, second.MessageId, wholeConversation: false, "Alex Rivera");

        Assert.Equal([second.MessageId], (await s.ListAsync()).Select(m => m.Id));
        Assert.Equal([first.MessageId, third.MessageId], (await s.ListAsync("all", linkState: "rejected")).Select(m => m.Id).Order());

        await s.Links.UndoRejectionAsync(s.Project, third.MessageId, wholeConversation: true, "Alex Rivera");

        Assert.Equal(3, (await s.ListAsync()).Count);
        Assert.Empty(await s.Links.ListLinksAsync(s.Project, null, first.ConversationId, null));
    }

    [Fact]
    public async Task ConversationMerges_KeepOneLinkPerTask_AndTheLatestDecisionBetweenAMarkAndALink()
    {
        using var s = await Setup.CreateAsync();
        var scope = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "m-scope@example.edu");
        var budget = await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(1), id: "m-budget@example.edu");
        var notes = await s.ImportAsync("sam.patel@example.edu", "Notes", SampleMail.BaseDate.AddHours(2), id: "m-notes@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: scope.ConversationId, TaskId: s.TaskId), "Alex Rivera");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: budget.ConversationId, TaskId: s.TaskId), "Alex Rivera");
        // "Not this project" on the notes, then a newer verified link on the budget: the link is the latest decision.
        await s.Links.RejectAsync(s.Project, null, notes.ConversationId, "Alex Rivera");
        await Task.Delay(20);
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: budget.ConversationId), "Alex Rivera");

        var merged = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: all of it",
            date: SampleMail.BaseDate.AddHours(3), messageId: "m-all@example.edu", inReplyTo: "m-scope@example.edu",
            references: ["m-scope@example.edu", "m-budget@example.edu", "m-notes@example.edu"]));

        var links = await s.Links.ListLinksAsync(s.Project, null, merged.ConversationId, null);
        Assert.DoesNotContain(links, l => l.State == "Rejected");
        Assert.Single(links, l => l.TaskId == s.TaskId);
        Assert.Single(links, l => l.TaskId is null);
        Assert.Equal(4, (await s.ListAsync()).Count);
    }

    [Fact]
    public async Task ConversationMerges_KeepARejection_OverANewerSuggestionFromAi()
    {
        using var s = await Setup.CreateAsync();
        var notes = await s.ImportAsync("sam.patel@example.edu", "Notes", id: "r-notes@example.edu");
        var budget = await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(1), id: "r-budget@example.edu");
        await s.Links.RejectAsync(s.Project, null, notes.ConversationId, "Alex Rivera");
        await Task.Delay(20);
        // A newer suggestion from AI on the other conversation is not a decision: it never brings rejected mail back.
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: budget.ConversationId, State: "Suggested", Source: "Ai", Confidence: 0.9),
            "KanbanFlow AI");

        var merged = await s.Kit.ImportAsync(s.Account, SampleMail.Build("sam.patel@example.edu", Me, "Re: both", date: SampleMail.BaseDate.AddHours(2),
            messageId: "r-both@example.edu", inReplyTo: "r-notes@example.edu", references: ["r-notes@example.edu", "r-budget@example.edu"]));

        var links = await s.Links.ListLinksAsync(s.Project, null, merged.ConversationId, null);
        Assert.Single(links, l => l.State == "Rejected");
        Assert.DoesNotContain(links, l => l.State == "Suggested");
    }

    [Fact]
    public async Task SuccessiveConversationMerges_KeepTheOrderOfThePeoplesDecisions()
    {
        using var s = await Setup.CreateAsync();
        var oldest = await s.ImportAsync("sam.patel@example.edu", "Plan", id: "o-plan@example.edu");
        var rejected = await s.ImportAsync("sam.patel@example.edu", "Lunch", SampleMail.BaseDate.AddHours(1), id: "o-lunch@example.edu");
        var verified = await s.ImportAsync("sam.patel@example.edu", "Budget", SampleMail.BaseDate.AddHours(2), id: "o-budget@example.edu");
        await s.Links.RejectAsync(s.Project, null, rejected.ConversationId, "Alex Rivera");
        await Task.Delay(20);
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(ConversationId: verified.ConversationId), "Alex Rivera"); // the latest decision

        // First the rejected conversation joins the oldest, then the verified one joins them.
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("sam.patel@example.edu", Me, "Re: plan and lunch", date: SampleMail.BaseDate.AddHours(3),
            messageId: "o-join1@example.edu", inReplyTo: "o-plan@example.edu", references: ["o-plan@example.edu", "o-lunch@example.edu"]));
        await Task.Delay(20);
        var merged = await s.Kit.ImportAsync(s.Account, SampleMail.Build("sam.patel@example.edu", Me, "Re: all", date: SampleMail.BaseDate.AddHours(4),
            messageId: "o-join2@example.edu", inReplyTo: "o-plan@example.edu", references: ["o-plan@example.edu", "o-budget@example.edu"]));

        var links = await s.Links.ListLinksAsync(s.Project, null, merged.ConversationId, null);
        Assert.DoesNotContain(links, l => l.State == "Rejected");
        Assert.Single(links, l => l.State == "Verified");
    }

    [Fact]
    public async Task DeletingATask_LeavesOneProjectLinkWhereTheEmailAlreadyHadOne()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync("jordan.ellis@example.edu", "Scope", id: "d-1@example.edu");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId), "Alex Rivera");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId, TaskId: s.TaskId), "Alex Rivera");

        await new TaskService(s.Kit.Db).DeleteAsync(s.TaskId, "Alex Rivera");

        var link = Assert.Single(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
        Assert.Null(link.TaskId);
        await using var db = s.Kit.Db.CreateDbContext();
        Assert.Single(await db.ActivityEvents.Where(e => e.EntityType == "MailLink" && e.EventType == "MailLinkDeleted").ToListAsync());
    }

    [Fact]
    public async Task ConversationLists_SkipAConversationThatLeavesTheScopeBetweenTheirTwoReads()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var kept = await s.ImportAsync("jordan.ellis@example.edu", "Kept", id: "kept@example.edu");
        var leaving = await s.ImportAsync("sam.patel@example.edu", "Leaving", SampleMail.BaseDate.AddHours(1), id: "leaving@example.edu");
        // Someone marks one conversation "not this project" after its id is read and before its emails are.
        var probe = new RejectBeforeTheEmailsAreRead(s.Kit.Db.Options, s.Project, leaving.ConversationId!.Value);
        var queries = new MailQueryService(new ProbedFactory(s.Kit.Db, probe), s.Kit.Storage);

        var timeline = await queries.GetProjectTimelineAsync(s.Project, "project", 50);
        Assert.Equal([kept.ConversationId!.Value], timeline.Rows.Select(r => r.ConversationId));

        await using (var db = s.Kit.Db.CreateDbContext())
            await db.MailLinks.Where(l => l.ProjectId == s.Project).ExecuteDeleteAsync();
        probe.Arm();
        var conversations = await queries.ListProjectConversationsAsync(s.Project, 50, null, default, "project");
        Assert.Equal([kept.ConversationId!.Value], conversations.Items.Select(c => c.Id));
    }

    /// <summary>Marks a conversation "not this project" just before the conversations' subjects are read (test double).</summary>
    private sealed class RejectBeforeTheEmailsAreRead(DbContextOptions<KanbanFlow.Data.AppDbContext> options, int projectId, int conversationId)
        : DbCommandInterceptor
    {
        private bool armed = true;

        public void Arm() => armed = true;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (armed && command.CommandText.Contains("FROM \"MailConversations\"", StringComparison.Ordinal))
            {
                armed = false;
                await using var db = new KanbanFlow.Data.AppDbContext(options);
                db.MailLinks.Add(new MailLink
                {
                    ProjectId = projectId,
                    MailConversationId = conversationId,
                    State = MailLinkState.Rejected,
                    Source = MailLinkSource.User,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync(cancellationToken);
            }
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task RejectedFilter_ListsMarkedMailFromTheProjectScopeToo()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var newsletter = await s.ImportAsync("jordan.ellis@example.edu", "Newsletter");
        await s.ImportAsync("sam.patel@example.edu", "Real work", SampleMail.BaseDate.AddHours(1));
        await s.Links.RejectAsync(s.Project, newsletter.MessageId, null, "Alex Rivera");

        Assert.Equal([newsletter.MessageId], (await s.ListAsync("project", linkState: "rejected")).Select(m => m.Id));
        Assert.Equal([newsletter.MessageId], (await s.ListAsync("all", linkState: "rejected")).Select(m => m.Id));
    }

    [Fact]
    public async Task PeopleCounts_ReadOnlyTheNewestEmails()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        await s.ImportAsync("oldest@example.edu", "First", SampleMail.BaseDate);
        await s.ImportAsync("middle@example.edu", "Second", SampleMail.BaseDate.AddHours(1));
        await s.ImportAsync("newest@example.edu", "Third", SampleMail.BaseDate.AddHours(2));

        var people = await s.Kit.Queries.ListProjectParticipantsAsync(s.Project, "project", 10, scanLimit: 2, CancellationToken.None);

        Assert.Equal(["middle@example.edu", "newest@example.edu"], people.Select(p => p.Participant.Address).Order());
        Assert.Equal(2000, MailQueryService.ParticipantScanLimit);
    }

    [Fact]
    public void ProjectSettings_DescribeABindingWithoutARuleAsAllMailOnly()
    {
        var account = new MailAccountView(1, "ImportOnly", Me, null, [], false, null, null, null, null, 0, [1], DateTime.UtcNow, DateTime.UtcNow);
        var bare = new ProjectMailBindingView(1, 1, account, [], null, [], false, true, DateTime.UtcNow, DateTime.UtcNow);
        static string Describe(ProjectMailBindingView binding) => (string)typeof(KanbanFlow.Components.Shared.ProjectMailSettings)
            .GetMethod("FilterText", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [binding])!;

        Assert.Equal("In All mail only; link an email to add it to the project.", Describe(bare));
        Assert.Equal("Mail from this account; labels Clients.", Describe(bare with { Labels = ["Clients"] }));
        Assert.Equal("Every email belongs to this project.", Describe(bare with { AllMailBelongsToProject = true }));
    }
}
