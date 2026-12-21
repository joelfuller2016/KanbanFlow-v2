using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests.Mail;

/// <summary>A scripted ILlmClient for tests (test double: test project only). It records every call.</summary>
internal sealed class FakeLlmClient : ILlmClient
{
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];
    public Func<IReadOnlyList<ChatMessage>, LlmResult> Responder { get; set; } = _ => LlmResult.Failure("No reply scripted.");

    public Task<LlmResult> CompleteAsync(string? systemPrompt, string userPrompt, CancellationToken ct = default) =>
        CompleteAsync([new ChatMessage(ChatRole.System, systemPrompt ?? ""), new ChatMessage(ChatRole.User, userPrompt)], null, ct);

    /// <summary>Runs before each reply, to change the stored data while the model writes, as another request could.</summary>
    public Func<IReadOnlyList<ChatMessage>, Task>? BeforeReply { get; set; }

    public async Task<LlmResult> CompleteAsync(IReadOnlyList<ChatMessage> messages, LlmCompleteOptions? options, CancellationToken ct = default)
    {
        Calls.Add(messages.ToList());
        if (BeforeReply is not null) await BeforeReply(messages);
        return Responder(messages);
    }

    public static bool IsConversation(IReadOnlyList<ChatMessage> messages) =>
        messages[0].Text?.Contains("summarize an email conversation", StringComparison.OrdinalIgnoreCase) == true;
}

public sealed class MailAiTests
{
    private const string Me = "projects@example.com";

    private sealed class Setup : IDisposable
    {
        public MailTestKit Kit { get; } = new();
        public FakeLlmClient Llm { get; } = new();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        public MailLinkService Links { get; }
        public MailAiService Ai { get; }
        public int Project { get; private set; }
        public int Account { get; private set; }
        public int TaskId { get; private set; }

        private Setup()
        {
            Links = new MailLinkService(Kit.Db, Clock);
            Ai = new MailAiService(Kit.Db, Llm, Links, Kit.Queries, Kit.Matcher, MailAiOptions.Default, Clock, NullLogger<MailAiService>.Instance);
        }

        public static async Task<Setup> CreateAsync(bool allMail = false)
        {
            var s = new Setup();
            s.Project = await s.Kit.CreateProjectAsync("Financial aid automation");
            s.Account = await s.Kit.CreateAccountAsync(Me);
            await s.Kit.AddBindingAsync(s.Project, s.Account, allMail: allMail);
            await using var db = s.Kit.Db.CreateDbContext();
            var feature = new Feature { ProjectId = s.Project, Name = "Delivery" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Copy the autoload rules forward" };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            s.TaskId = task.Id;
            return s;
        }

        public string Reply(double projectConfidence = 0.9, double taskConfidence = 0.8, bool needsReply = true) => JsonSerializer.Serialize(new
        {
            summary = "Jordan asks to copy the autoload rules to next year by Friday.",
            kind = "request",
            importance = "high",
            needsReply,
            nextStep = "Confirm the copy plan.",
            requests = new[] { new { from = "Jordan Ellis", to = "Project Inbox", what = "Copy the autoload rules", due = "2026-12-24" } },
            decisions = new[] { "Use the test environment first." },
            projects = new[] { new { projectId = Project, confidence = projectConfidence, evidence = "Mentions the autoload rules." } },
            tasks = new[] { new { taskId = TaskId, confidence = taskConfidence, evidence = "Asks for the copy." } }
        });

        public void Answer(string emailJson, string? conversationJson = null) =>
            Llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages)
                ? conversationJson ?? "{\"summary\":\"A request to copy the rules.\",\"openQuestions\":[],\"decisions\":[]}"
                : emailJson, "test-model");

        public Task<MailImportResult> ImportAsync(string subject = "Autoload rules", DateTimeOffset? date = null, string from = "Jordan Ellis <jordan.ellis@example.edu>") =>
            Kit.ImportAsync(Account, SampleMail.Build(from, Me, subject, "Please copy the autoload rules to next year by Friday.", date: date));

        public void Dispose() => Kit.Dispose();
    }

    [Fact]
    public async Task ReadsAnEmailIntoAStoredResultAndSuggestsItsProjectAndTask()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());

        var batch = await s.Ai.ReadPendingAsync();

        Assert.Equal(new MailAiBatchResult(1, 1, 0, false), batch);
        var insight = await s.Ai.GetMessageInsightAsync(email.MessageId);
        Assert.Equal("Done", insight!.Status);
        Assert.Equal("test-model", insight.Model);
        Assert.Equal(1, insight.PromptVersion);
        var result = insight.Result!.Value;
        Assert.Equal("Jordan asks to copy the autoload rules to next year by Friday.", insight.Summary);
        Assert.True(result.GetProperty("needsReply").GetBoolean());
        Assert.Equal(0, result.GetProperty("people").GetArrayLength()); // missing lists are stored empty
        Assert.Equal("2026-12-24", result.GetProperty("requests")[0].GetProperty("due").GetString());

        var userPrompt = s.Llm.Calls[0][1].Text!;
        Assert.Contains($"Project {s.Project}: Financial aid automation", userPrompt);
        Assert.Contains($"Task {s.TaskId}: Copy the autoload rules forward", userPrompt);
        Assert.Contains("Please copy the autoload rules", userPrompt);

        var links = await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null);
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal(("Suggested", "Ai"), (l.State, l.Source)));
        Assert.Equal(0.9, links.Single(l => l.TaskId is null).Confidence);
        Assert.Equal("Asks for the copy.", links.Single(l => l.TaskId == s.TaskId).Evidence);
        var listed = Assert.Single((await s.Kit.Queries.ListProjectMessagesAsync(s.Project, new MailMessageQuery())).Items);
        Assert.Equal(("Suggested", "Ai"), (listed.Link!.State, listed.Link.Source));
        await using var db = s.Kit.Db.CreateDbContext();
        Assert.All(await db.ActivityEvents.Where(e => e.EventType == "MailLinkCreated").ToListAsync(), e => Assert.Equal(MailAiService.AiActor, e.Actor));
        // The email was the latest of its conversation, so the conversation got its summary too.
        Assert.Equal("A request to copy the rules.", (await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value))!.Summary);
    }

    [Fact]
    public async Task AFailedConversationSummary_IsRetriedWhenDue_WithoutReadingItsEmailsAgain()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        var summaryUp = false;
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages)
            ? summaryUp
                ? LlmResult.Success("{\"summary\":\"A request to copy the rules.\",\"openQuestions\":[],\"decisions\":[]}", "test-model")
                : LlmResult.Success("not json", "test-model")
            : LlmResult.Success(s.Reply(), "test-model");

        await s.Ai.ReadPendingAsync();
        var conversationId = email.ConversationId!.Value;
        Assert.Equal("Failed", (await s.Ai.GetConversationInsightAsync(conversationId))!.Status);
        var emailCalls = s.Llm.Calls.Count(c => !FakeLlmClient.IsConversation(c));

        // Before the wait is over nothing is retried; after it, the summary is, and the email is not read again.
        summaryUp = true;
        await s.Ai.ReadPendingAsync();
        Assert.Equal("Failed", (await s.Ai.GetConversationInsightAsync(conversationId))!.Status);
        s.Clock.Advance(TimeSpan.FromHours(2));
        await s.Ai.ReadPendingAsync();

        var insight = await s.Ai.GetConversationInsightAsync(conversationId);
        Assert.Equal(("Done", "A request to copy the rules."), (insight!.Status, insight.Summary));
        Assert.Equal(emailCalls, s.Llm.Calls.Count(c => !FakeLlmClient.IsConversation(c)));
    }

    [Fact]
    public async Task SummariesTheModelWasDownFor_WaitForTheNextPass()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("Autoload rules", s.Clock.GetUtcNow().AddDays(-1));
        var second = await s.ImportAsync("Budget review", s.Clock.GetUtcNow().AddDays(-2), "Sam Patel <sam.patel@example.edu>");
        Assert.NotEqual(first.ConversationId, second.ConversationId);
        var modelUp = false;
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages)
            ? modelUp ? LlmResult.Success("{\"summary\":\"A request.\",\"openQuestions\":[],\"decisions\":[]}", "test-model")
                : LlmResult.Failure("The model is unavailable.")
            : LlmResult.Success(s.Reply(), "test-model");

        var down = await s.Ai.ReadPendingAsync();

        Assert.True(down.ProviderUnavailable);
        var statuses = new List<string>();
        foreach (var email in new[] { first, second })
            statuses.Add((await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value))!.Status);
        Assert.Contains("Failed", statuses);  // the summary the model was down for
        Assert.Contains("Pending", statuses); // the one not tried, kept for later
        modelUp = true;
        s.Clock.Advance(TimeSpan.FromHours(2));
        await s.Ai.ReadPendingAsync();

        foreach (var email in new[] { first, second })
            Assert.Equal(("Done", "A request."), ((await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value))!.Status,
                (await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value))!.Summary));
    }

    [Fact]
    public async Task PostponedSummaries_AreAllKept_WhenAnotherReaderStoresOneMeanwhile()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("Autoload rules", s.Clock.GetUtcNow().AddDays(-1));
        var second = await s.ImportAsync("Budget review", s.Clock.GetUtcNow().AddDays(-2), "Sam Patel <sam.patel@example.edu>");
        await s.ImportAsync("Housing", s.Clock.GetUtcNow().AddDays(-3), "Riley Chen <riley.chen@example.edu>");
        // The model reads the first two emails, then goes down.
        var emailCalls = 0;
        var modelUp = false;
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages)
            ? LlmResult.Success("{\"summary\":\"A request.\",\"openQuestions\":[],\"decisions\":[]}", "test-model")
            : modelUp || ++emailCalls <= 2 ? LlmResult.Success(s.Reply(), "test-model") : LlmResult.Failure("The model is unavailable.");
        var firstConversation = first.ConversationId!.Value;
        var meanwhile = new SummaryStoredMeanwhile(s.Kit.Db, firstConversation);
        var ai = new MailAiService(new ProbedFactory(s.Kit.Db, meanwhile), s.Llm, s.Links, s.Kit.Queries, s.Kit.Matcher, MailAiOptions.Default, s.Clock,
            NullLogger<MailAiService>.Instance);

        Assert.True((await ai.ReadPendingAsync()).ProviderUnavailable);

        Assert.True(meanwhile.Stored);
        var stored = await s.Ai.GetConversationInsightAsync(firstConversation);
        Assert.Equal(("Done", "Written by another reader."), (stored!.Status, stored.Summary)); // it stands,
        Assert.NotNull(stored.NextAttemptAt);                                                   // and is written again later
        var waiting = await s.Ai.GetConversationInsightAsync(second.ConversationId!.Value);
        Assert.Equal("Pending", waiting!.Status); // not lost with the refused insert
        Assert.NotNull(waiting.NextAttemptAt);

        modelUp = true;
        s.Clock.Advance(TimeSpan.FromHours(2));
        await ai.ReadPendingAsync();
        foreach (var conversation in new[] { firstConversation, second.ConversationId!.Value })
        {
            var insight = await s.Ai.GetConversationInsightAsync(conversation);
            Assert.Equal(("Done", "A request."), (insight!.Status, insight.Summary));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewEmailInAConversationWhoseSummaryRanOutOfAttempts_IsSummarizedAfterAnOutage(bool downWhileSummarizing)
    {
        using var s = await Setup.CreateAsync();
        var first = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Rules", "First question.",
            date: s.Clock.GetUtcNow().AddDays(-2), messageId: "rules1@example.edu"));
        var conversation = first.ConversationId!.Value;
        var summaries = "bad"; // bad replies, then the model down, then up
        var housingDown = false;
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages)
            ? summaries switch
            {
                "up" => LlmResult.Success("{\"summary\":\"Two questions about the rules.\",\"openQuestions\":[],\"decisions\":[]}", "test-model"),
                "down" => LlmResult.Failure("The model is unavailable."),
                _ => LlmResult.Success("not json", "test-model")
            }
            : housingDown && messages[1].Text!.Contains("Subject: Housing") ? LlmResult.Failure("The model is unavailable.")
            : LlmResult.Success(s.Reply(), "test-model");
        for (var i = 0; i < MailAiOptions.Default.MaxAttempts; i++)
        {
            await s.Ai.ReadPendingAsync();
            s.Clock.Advance(TimeSpan.FromHours(2));
        }
        var exhausted = await s.Ai.GetConversationInsightAsync(conversation);
        Assert.Equal(("Failed", MailAiOptions.Default.MaxAttempts), (exhausted!.Status, exhausted.Attempts));

        // A reply arrives, and the model goes down in the same pass: while reading an older email, or while writing this summary.
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Rules", "Second question.",
            date: s.Clock.GetUtcNow().AddHours(-1), messageId: "rules2@example.edu", inReplyTo: "rules1@example.edu", references: ["rules1@example.edu"]));
        if (downWhileSummarizing) summaries = "down";
        else
        {
            housingDown = true;
            await s.Kit.ImportAsync(s.Account, SampleMail.Build("riley.chen@example.edu", Me, "Housing", "A housing question.",
                date: s.Clock.GetUtcNow().AddHours(-2), messageId: "housing@example.edu"));
        }
        Assert.True((await s.Ai.ReadPendingAsync()).ProviderUnavailable);

        summaries = "up";
        housingDown = false;
        s.Clock.Advance(TimeSpan.FromHours(2));
        await s.Ai.ReadPendingAsync();

        var insight = await s.Ai.GetConversationInsightAsync(conversation);
        Assert.Equal(("Done", "Two questions about the rules."), (insight!.Status, insight.Summary));
    }

    /// <summary>
    /// Stores a conversation's summary from another reader just before the first save that would add a Pending
    /// one for it (test double: test project only).
    /// </summary>
    private sealed class SummaryStoredMeanwhile(SqliteTestFactory db, int conversationId) : SaveChangesInterceptor
    {
        public bool Stored { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Stored && eventData.Context!.ChangeTracker.Entries<MailInsight>().Any(e => e.State == EntityState.Added
                && e.Entity.MailConversationId == conversationId && e.Entity.Status == MailInsightStatus.Pending))
            {
                Stored = true;
                await using var other = db.CreateDbContext();
                other.MailInsights.Add(new MailInsight { MailConversationId = conversationId, Status = MailInsightStatus.Done, PromptVersion = 1,
                    Summary = "Written by another reader." });
                await other.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class ProbedFactory(SqliteTestFactory inner, IInterceptor probe) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>(inner.Options).AddInterceptors(probe).Options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task AnAnswerWrittenAfterAQuotedQuestion_ReachesTheModel()
    {
        using var s = await Setup.CreateAsync();
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Re: Budget",
            "Answers below.\n\nOn Mon, Dec 14, 2026 at 9:00 AM Sam Patel <sam.patel@example.edu> wrote:\n> Can we approve the budget?\n\nApproved; ship Friday.\n",
            date: s.Clock.GetUtcNow().AddDays(-1)));
        s.Answer(s.Reply());

        await s.Ai.ReadPendingAsync();

        var userPrompt = s.Llm.Calls.First(c => !FakeLlmClient.IsConversation(c))[1].Text!;
        Assert.Contains("Answers below.", userPrompt);
        Assert.Contains("Approved; ship Friday.", userPrompt);
        Assert.DoesNotContain("Can we approve the budget?", userPrompt);
        Assert.DoesNotContain("wrote:", userPrompt);
    }

    [Theory]
    [InlineData("Answers below.\n> Can we approve?\nApproved.\n> And the date?\nFriday.", "Answers below.\nApproved.\nFriday.")]
    [InlineData("Sounds good.\n\n-----Original Message-----\nFrom: Sam\nSent: Monday\n\nCan we approve?", "Sounds good.")]
    [InlineData("Sounds good.\n\nFrom: Sam Patel\nSent: Monday\nSubject: Budget\n\nCan we approve?", "Sounds good.")]
    [InlineData("> only quoted\n> nothing new", "> only quoted\n> nothing new")]
    public void WithoutQuotedText_KeepsTheEmailsOwnText(string body, string expected) =>
        Assert.Equal(expected, MailMessageParser.WithoutQuotedText(body));

    [Fact]
    public async Task ABadReplyIsRepairedOnceAndTwoBadRepliesFailAndWaitToRetry()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        var replies = new Queue<string>(["I think it is about autoload rules.", s.Reply()]);
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages)
            ? LlmResult.Success("{\"summary\":\"x\"}", "m")
            : LlmResult.Success(replies.Dequeue(), "m");

        var repaired = await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        Assert.Equal("Done", repaired.Status);
        var emailCalls = s.Llm.Calls.Where(c => !FakeLlmClient.IsConversation(c)).ToList();
        Assert.Equal(2, emailCalls.Count);
        Assert.Contains("does not match the requested JSON", emailCalls[1].Last().Text);

        // Two bad replies: the email fails, and the background pass waits before trying again.
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages) ? LlmResult.Success("{\"summary\":\"x\"}", "m")
            : LlmResult.Success("{\"summary\":\"\"}", "m");
        var failed = await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(1, failed.Attempts);
        Assert.Contains("summary", failed.Error);
        Assert.Equal(0, (await s.Ai.ReadPendingAsync()).Attempted);
        s.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, (await s.Ai.ReadPendingAsync()).Attempted);
    }

    [Fact]
    public async Task UnknownProjectIdsAreRefusedAndAnUnreachableModelStopsTheBatch()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("One", s.Clock.GetUtcNow().AddDays(-1));
        await s.ImportAsync("Two", s.Clock.GetUtcNow().AddDays(-2));
        var bogus = s.Reply().Replace($"\"projectId\":{s.Project}", "\"projectId\":9999");
        s.Answer(bogus);
        var refused = await s.Ai.ReadMessageAsync(first.MessageId, force: true);
        Assert.Equal("Failed", refused.Status);
        Assert.Contains("9999", refused.Error);

        s.Llm.Responder = _ => LlmResult.Failure("Connection refused (localhost:5256)");
        var batch = await s.Ai.ReadPendingAsync();
        Assert.True(batch.ProviderUnavailable);
        Assert.Equal(1, batch.Failed); // stopped after the first unreachable call
    }

    [Fact]
    public async Task APersonsChoiceIsNeverOverwritten()
    {
        using var s = await Setup.CreateAsync();
        var rejected = await s.ImportAsync("Rejected", s.Clock.GetUtcNow().AddDays(-1));
        var verified = await s.ImportAsync("Verified", s.Clock.GetUtcNow().AddDays(-2));
        await s.Links.RejectAsync(s.Project, rejected.MessageId, null, "Alex Rivera");
        await s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: verified.MessageId), "Alex Rivera");
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(rejected.MessageId, force: true);
        await s.Ai.ReadMessageAsync(verified.MessageId, force: true);

        Assert.Equal("Rejected", Assert.Single(await s.Links.ListLinksAsync(s.Project, rejected.MessageId, null, null)).State);
        var kept = await s.Links.ListLinksAsync(s.Project, verified.MessageId, null, null);
        Assert.Equal(("Verified", "User"), (kept.Single(l => l.TaskId is null).State, kept.Single(l => l.TaskId is null).Source));
        // A task suggestion may still be added beside the person's project link.
        Assert.Equal(("Suggested", "Ai"), (kept.Single(l => l.TaskId == s.TaskId).State, kept.Single(l => l.TaskId == s.TaskId).Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APersonsDecisionMadeWhileAIReadsTheEmail_Stands(bool reject)
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        var links = new DecisionBeforeSuggestion(s.Links, () => reject
            ? s.Links.RejectAsync(s.Project, email.MessageId, null, "Alex Rivera")
            : s.Links.SetLinkAsync(s.Project, new MailLinkInput(MessageId: email.MessageId), "Alex Rivera"));
        var ai = new MailAiService(s.Kit.Db, s.Llm, links, s.Kit.Queries, s.Kit.Matcher, MailAiOptions.Default, s.Clock, NullLogger<MailAiService>.Instance);

        await ai.ReadMessageAsync(email.MessageId, force: true);

        var stored = await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null);
        if (reject)
        {
            Assert.Equal("Rejected", Assert.Single(stored).State);
            return;
        }
        var project = stored.Single(l => l.TaskId is null);
        Assert.Equal(("Verified", "User"), (project.State, project.Source));
        // The task, which no one decided about, still gets its suggestion.
        var task = stored.Single(l => l.TaskId == s.TaskId);
        Assert.Equal(("Suggested", "Ai"), (task.State, task.Source));
    }

    /// <summary>
    /// Makes a person's decision once, just before AI saves its first link: after AI has read the email and chosen
    /// what to suggest (test double: test project only).
    /// </summary>
    private sealed class DecisionBeforeSuggestion(MailLinkService inner, Func<Task> decide) : IMailLinkService
    {
        private Func<Task>? pending = decide;

        private async Task DecideAsync()
        {
            if (Interlocked.Exchange(ref pending, null) is { } run) await run();
        }

        public async Task<MailLinkView> SetLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default)
        {
            await DecideAsync();
            return await inner.SetLinkAsync(projectId, input, actor, ct);
        }

        public async Task<MailLinkView?> SuggestLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default)
        {
            await DecideAsync();
            return await inner.SuggestLinkAsync(projectId, input, actor, ct);
        }

        public Task<MailLinkView> SetLinkStateAsync(int projectId, int linkId, string? state, string? actor, CancellationToken ct = default) =>
            inner.SetLinkStateAsync(projectId, linkId, state, actor, ct);

        public Task<IReadOnlyList<MailLinkView>> ListLinksAsync(int projectId, int? messageId, int? conversationId, int? taskId,
            CancellationToken ct = default) => inner.ListLinksAsync(projectId, messageId, conversationId, taskId, ct);

        public Task RemoveLinkAsync(int projectId, int linkId, string? actor, CancellationToken ct = default) =>
            inner.RemoveLinkAsync(projectId, linkId, actor, ct);

        public Task UndoRejectionAsync(int projectId, int messageId, bool wholeConversation, string? actor, CancellationToken ct = default) =>
            inner.UndoRejectionAsync(projectId, messageId, wholeConversation, actor, ct);

        public Task<MailLinkView> RejectAsync(int projectId, int? messageId, int? conversationId, string? actor, CancellationToken ct = default) =>
            inner.RejectAsync(projectId, messageId, conversationId, actor, ct);
    }

    [Fact]
    public async Task MailAlreadyInTheProjectByARuleGetsNoProjectSuggestion()
    {
        using var s = await Setup.CreateAsync(allMail: true);
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        var link = Assert.Single(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
        Assert.Equal(s.TaskId, link.TaskId);
    }

    [Fact]
    public async Task LowConfidenceSuggestionsAreNotLinked()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply(projectConfidence: 0.3, taskConfidence: 0.2));

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        Assert.Empty(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
    }

    [Fact]
    public async Task SwitchedOffAccountsAndNotificationsAreLeftAlone()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        await s.ImportAsync("Your account is ready", s.Clock.GetUtcNow().AddDays(-2), "Account Team <no-reply@example.com>");
        s.Answer(s.Reply());
        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: false), "test");

        Assert.Equal(0, (await s.Ai.ReadPendingAsync()).Attempted);
        await Assert.ThrowsAsync<ValidationException>(() => s.Ai.ReadMessageAsync(email.MessageId, force: false));
        Assert.Empty(s.Llm.Calls);

        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: true), "test");
        var batch = await s.Ai.ReadPendingAsync();
        Assert.Equal(1, batch.Attempted); // the no-reply notice is not read automatically
    }

    [Fact]
    public async Task AReadAskedForByHand_IsRefusedToo_WhenAiIsOffForEveryAccountThatHoldsTheEmail()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        Assert.True(await s.Ai.CanReadMessageAsync(email.MessageId));
        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: false), "test");

        Assert.False(await s.Ai.CanReadMessageAsync(email.MessageId));
        await Assert.ThrowsAsync<ValidationException>(() => s.Ai.ReadMessageAsync(email.MessageId, force: true));
        Assert.Empty(s.Llm.Calls);
    }

    [Fact]
    public async Task OnlyTheProjectsOfAccountsWithAiOn_AreOfferedToTheModel()
    {
        using var s = await Setup.CreateAsync();
        var archive = await s.Kit.CreateProjectAsync("Housing office archive");
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.AddBindingAsync(archive, quiet);
        await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "Autoload rules", "Please copy the autoload rules.", cc: "quiet@example.com",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "both@example.edu");
        var email = await s.Kit.ImportAsync(s.Account, raw);
        await s.Kit.ImportAsync(quiet, raw);
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        var emailCall = s.Llm.Calls.First(c => !FakeLlmClient.IsConversation(c));
        Assert.Contains("Financial aid automation", emailCall.Last().Text);
        Assert.DoesNotContain("Housing office archive", emailCall.Last().Text);
    }

    /// <summary>The lines naming a mailbox owner in the text the first email was read from.</summary>
    private static List<string> OwnerLines(Setup s) =>
        s.Llm.Calls.First(c => !FakeLlmClient.IsConversation(c))[1].Text!.ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.StartsWith("Mailbox owner", StringComparison.Ordinal)).ToList();

    [Theory]
    [InlineData("", "Mailbox owner: projects@example.com")]
    [InlineData("Project.Inbox@example.net, me.too@example.net", "Mailbox owner: projects@example.com (also project.inbox@example.net, me.too@example.net)")]
    [InlineData("projects@example.com", "Mailbox owner: projects@example.com")] // the mailbox's own address, entered again
    public async Task TheModelIsToldWhoOwnsTheMailbox(string otherAddresses, string expected)
    {
        using var s = await Setup.CreateAsync();
        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(OwnAddresses: otherAddresses), "test");
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        Assert.Equal([expected], OwnerLines(s));
        Assert.Contains("\"Mailbox owner\" line", s.Llm.Calls[0][0].Text); // the instructions point at it by that name
    }

    [Theory]
    [InlineData("Alex Rivera <projects@example.com>")]
    [InlineData("Alex Rivera <Me.Too@example.net>")] // from another of the owner's addresses
    public async Task AnEmailTheOwnerSent_IsMarkedSoForTheModel(string from)
    {
        using var s = await Setup.CreateAsync();
        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(OwnAddresses: "me.too@example.net"), "test");
        var email = await s.Kit.ImportAsync(s.Account, SampleMail.Build(from, "jordan.ellis@example.edu", "Autoload rules", "Can you confirm the copy plan?",
            date: s.Clock.GetUtcNow().AddDays(-1)));
        s.Answer(s.Reply(needsReply: false));

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        Assert.Equal(["Mailbox owner: projects@example.com (also me.too@example.net), who sent this email"], OwnerLines(s));
    }

    [Fact]
    public async Task EachAccountWithAiOnThatHoldsTheEmail_IsNamedAsAnOwner()
    {
        using var s = await Setup.CreateAsync();
        var alex = await s.Kit.CreateAccountAsync("alex@example.com", "alex.alias@example.com");
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");
        // Alex's sent copy is stored first, then the copies of the two accounts that received it.
        var raw = SampleMail.Build("Alex Rivera <alex@example.com>", $"{Me}, quiet@example.com", "Autoload rules", "Please copy the autoload rules.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "all@example.com");
        var email = await s.Kit.ImportAsync(alex, raw);
        await s.Kit.ImportAsync(quiet, raw);
        await s.Kit.ImportAsync(s.Account, raw);
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        // In the order the accounts were added, whichever copy came first; the account switched off is left out.
        Assert.Equal(["Mailbox owner: projects@example.com", "Mailbox owner: alex@example.com (also alex.alias@example.com), who sent this email"],
            OwnerLines(s));
    }

    [Fact]
    public async Task AnEmailTwoAccountsHold_IsReadAgainOnlyWhenWhoOwnsItChanges()
    {
        using var s = await Setup.CreateAsync();
        var alex = await s.Kit.CreateAccountAsync("alex@example.com");
        var raw = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, alex@example.com", "Autoload rules", "Please copy the autoload rules.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "both@example.edu");
        var email = await s.Kit.ImportAsync(s.Account, raw, "inbox-1");
        await s.Kit.ImportAsync(alex, raw, "inbox-2");
        s.Answer(s.Reply());
        async Task<int> ReadsAfterReadingAsync()
        {
            await s.Ai.ReadMessageAsync(email.MessageId, force: false);
            return s.Llm.Calls.Count(c => !FakeLlmClient.IsConversation(c));
        }
        Assert.Equal(1, await ReadsAfterReadingAsync());

        Assert.Equal(1, await ReadsAfterReadingAsync());
        await s.Kit.ImportAsync(s.Account, raw, "archive-1"); // a copy in another folder of the same mailbox: the same owner
        Assert.Equal(1, await ReadsAfterReadingAsync());

        await s.Kit.Accounts.UpdateAccountAsync(alex, new MailAccountUpdate(OwnAddresses: "alex.alias@example.com"), "test");
        Assert.Equal(2, await ReadsAfterReadingAsync());
        Assert.Equal(2, await ReadsAfterReadingAsync());
    }

    [Fact]
    public async Task AnOverlongConversationSummary_IsAskedForAgain_AndNeverStoredShortened()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        var overlong = JsonSerializer.Serialize(new { summary = new string('x', 2100), openQuestions = Array.Empty<string>(), decisions = Array.Empty<string>() });
        var replies = new Queue<string>([overlong, "{\"summary\":\"A request to copy the rules.\",\"openQuestions\":[],\"decisions\":[]}"]);
        s.Llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages) ? replies.Dequeue() : s.Reply(), "test-model");

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        var summary = await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value);
        Assert.Equal("Done", summary!.Status);
        Assert.Equal("A request to copy the rules.", summary.Summary);
        Assert.Equal(2, s.Llm.Calls.Count(FakeLlmClient.IsConversation));
    }

    [Fact]
    public async Task AModelOutage_UsesUpNoAttempt_SoTheEmailIsReadWhenTheModelIsBack()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Llm.Responder = _ => LlmResult.Failure("The model is unavailable.");
        for (var pass = 0; pass < 4; pass++)
        {
            await s.Ai.ReadPendingAsync();
            s.Clock.Advance(TimeSpan.FromMinutes(31));
        }
        Assert.Equal(0, (await s.Ai.GetMessageInsightAsync(email.MessageId))!.Attempts);

        s.Answer(s.Reply());

        Assert.Equal(1, (await s.Ai.ReadPendingAsync()).Read);
        Assert.Equal("Done", (await s.Ai.GetMessageInsightAsync(email.MessageId))!.Status);
    }

    [Fact]
    public async Task AConversationsSummary_IsStillDue_WhenAPassStopsBeforeItsSummaries()
    {
        using var s = await Setup.CreateAsync();
        var first = await s.ImportAsync("Autoload rules", s.Clock.GetUtcNow().AddDays(-1));
        await s.ImportAsync("Budget", s.Clock.GetUtcNow().AddDays(-2), "Sam Patel <sam.patel@example.edu>");
        using var stop = new CancellationTokenSource();
        var emailCalls = 0;
        s.Llm.Responder = messages =>
        {
            if (FakeLlmClient.IsConversation(messages)) throw new InvalidOperationException("No summary runs in the pass that stopped.");
            if (++emailCalls == 2) stop.Cancel(); // the app shuts down while the second email is read
            return LlmResult.Success(s.Reply(), "test-model");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Ai.ReadPendingAsync(null, stop.Token));

        s.Answer(s.Reply());
        s.Clock.Advance(MailAiOptions.Default.RetryDelay);
        await s.Ai.ReadPendingAsync();
        Assert.Equal("Done", (await s.Ai.GetConversationInsightAsync(first.ConversationId!.Value))!.Status);
    }

    [Fact]
    public async Task SwitchingAiOffForAnAccount_ClearsTheConversationSummariesItsMailMayBeIn()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        Assert.Equal("Done", (await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value))!.Status);

        await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: false), "test");

        var cleared = await s.Ai.GetConversationInsightAsync(email.ConversationId!.Value);
        Assert.Equal("Pending", cleared!.Status);
        Assert.Null(cleared.Summary);
    }

    [Fact]
    public async Task UnchangedMailIsNotReadTwiceAndANewPromptVersionRereadsRecentMail()
    {
        using var s = await Setup.CreateAsync();
        var recent = await s.ImportAsync("Recent", s.Clock.GetUtcNow().AddDays(-2));
        var old = await s.ImportAsync("Old", s.Clock.GetUtcNow().AddDays(-60));
        s.Answer(s.Reply());
        Assert.Equal(2, (await s.Ai.ReadPendingAsync()).Read);
        var calls = s.Llm.Calls.Count;

        Assert.Equal(0, (await s.Ai.ReadPendingAsync()).Attempted);
        await s.Ai.ReadMessageAsync(recent.MessageId, force: false); // same input and version: answered from the stored result
        Assert.Equal(calls, s.Llm.Calls.Count);

        var prompt = await s.Ai.UpdatePromptAsync("Read the email and reply with JSON.", "Alex Rivera");
        Assert.Equal(2, prompt.Version);
        Assert.Equal(prompt.Version, (await s.Ai.UpdatePromptAsync(" Read the email and reply with JSON. ", "x")).Version); // unchanged text adds no version
        var reread = await s.Ai.ReadPendingAsync();
        Assert.Equal(1, reread.Attempted);
        Assert.Equal(2, (await s.Ai.GetMessageInsightAsync(recent.MessageId))!.PromptVersion);
        Assert.Equal(1, (await s.Ai.GetMessageInsightAsync(old.MessageId))!.PromptVersion);
        await Assert.ThrowsAsync<ValidationException>(() => s.Ai.UpdatePromptAsync("  ", "x"));
    }

    [Fact]
    public async Task ConversationSummaries_LeaveOutMailOnlyAnAiOffAccountHolds()
    {
        using var s = await Setup.CreateAsync();
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");
        await s.Kit.ImportAsync(quiet, SampleMail.Build("jordan.ellis@example.edu", "quiet@example.com", "Budget", "The private budget figure is 42.",
            date: s.Clock.GetUtcNow().AddDays(-2), messageId: "private@example.edu"));
        var reply = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Budget", "Please confirm.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "public@example.edu", inReplyTo: "private@example.edu", references: ["private@example.edu"]));
        s.Answer(s.Reply());

        await s.Ai.ReadMessageAsync(reply.MessageId, force: true);

        var conversationCall = Assert.Single(s.Llm.Calls, FakeLlmClient.IsConversation);
        Assert.DoesNotContain("42", conversationCall.Last().Text);
        Assert.Contains("Jordan asks to copy the autoload rules", conversationCall.Last().Text);
    }

    [Fact]
    public async Task ASummaryWrittenWhileAnAccountSwitchesAiReadingOff_IsDropped_AndWrittenAgainWithoutThatAccountsMail()
    {
        using var s = await Setup.CreateAsync();
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.ImportAsync(quiet, SampleMail.Build("jordan.ellis@example.edu", "quiet@example.com", "Budget", "The private budget figure is 42.",
            date: s.Clock.GetUtcNow().AddDays(-2), messageId: "private@example.edu"));
        var reply = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Budget", "Please confirm.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "public@example.edu", inReplyTo: "private@example.edu", references: ["private@example.edu"]));
        var conversation = reply.ConversationId!.Value;
        // The quiet account switches AI reading off while the model writes the first summary, which still holds its mail.
        s.Llm.BeforeReply = async messages =>
        {
            if (FakeLlmClient.IsConversation(messages) && messages.Last().Text!.Contains("42"))
                await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");
        };
        s.Llm.Responder = messages => LlmResult.Success(!FakeLlmClient.IsConversation(messages) ? s.Reply()
            : messages.Last().Text!.Contains("42") ? "{\"summary\":\"The budget figure is 42.\"}" : "{\"summary\":\"Jordan asks for a confirmation.\"}", "m");

        var first = await s.Ai.SummarizeConversationAsync(conversation);

        Assert.NotEqual("Done", first.Status);
        Assert.Null((await s.Ai.GetConversationInsightAsync(conversation))!.Summary);
        // The summary is due again: the next pass writes it from the mail an account with AI reading on holds, and the
        // dropped answer is never sent back to the model.
        await s.Ai.ReadPendingAsync();
        Assert.Equal("Jordan asks for a confirmation.", (await s.Ai.GetConversationInsightAsync(conversation))!.Summary);
        Assert.All(s.Llm.Calls.Skip(1), call => Assert.DoesNotContain("42", call.Last().Text));
    }

    [Fact]
    public async Task AReadingAnsweredAfterTheEmailsAccountSwitchedAiReadingOff_IsDropped_WithNoSuggestions()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        s.Llm.BeforeReply = async messages =>
        {
            if (!FakeLlmClient.IsConversation(messages))
                await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: false), "test");
        };

        var reading = await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        Assert.NotEqual("Done", reading.Status);
        Assert.Null(await s.Ai.GetMessageInsightAsync(email.MessageId));
        Assert.Empty(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
    }

    [Fact]
    public async Task AReadingAnsweredAfterAnOwnersAddressesChanged_IsDropped()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        s.Llm.BeforeReply = _ => s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(OwnAddresses: "jordan.ellis@example.edu"), "test");

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        // It was read as mail from someone else, and the owner turned out to have sent it.
        Assert.Null(await s.Ai.GetMessageInsightAsync(email.MessageId));
        Assert.Empty(await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null));
    }

    [Fact]
    public async Task AnEmailTheModelRefuses_UsesAnAttempt_AndTheOlderEmailsAreStillRead()
    {
        using var s = await Setup.CreateAsync();
        var older = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-2));
        var refused = await s.Kit.ImportAsync(s.Account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Oversized export",
            "The export below is too long for the model.", date: s.Clock.GetUtcNow().AddDays(-1)));
        // The real client over the SDK's own pipeline. The provider refuses the newer email with HTTP 400, as it does for
        // a prompt over the model's context, and answers everything else.
        var (client, handler) = LlmClientSdkShapeTests.Build();
        handler.Respond = body => body.Contains("Oversized export")
            ? LlmClientSdkShapeTests.Error(System.Net.HttpStatusCode.BadRequest)
            : LlmClientSdkShapeTests.Reply(body.Contains("summarize an email conversation", StringComparison.OrdinalIgnoreCase)
                ? "{\"summary\":\"A request to copy the rules.\"}" : s.Reply());
        var ai = new MailAiService(s.Kit.Db, client, s.Links, s.Kit.Queries, s.Kit.Matcher, MailAiOptions.Default, s.Clock, NullLogger<MailAiService>.Instance);

        var batch = await ai.ReadPendingAsync();

        Assert.False(batch.ProviderUnavailable);
        Assert.Equal("Done", (await ai.GetMessageInsightAsync(older.MessageId))!.Status);
        var reading = (await ai.GetMessageInsightAsync(refused.MessageId))!;
        Assert.Equal("Failed", reading.Status);
        Assert.Equal(1, reading.Attempts);
        Assert.Contains("HTTP 400", reading.Error);
    }

    [Fact]
    public async Task WithAiReadingSwitchedOffEverywhere_NoEmailReachesTheModel_ByHandOrInASummary()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        var off = new MailAiService(s.Kit.Db, s.Llm, s.Links, s.Kit.Queries, s.Kit.Matcher, MailAiOptions.Default with { Enabled = false }, s.Clock,
            NullLogger<MailAiService>.Instance);

        Assert.False(await off.CanReadMessageAsync(email.MessageId));
        Assert.Equal(MailAiService.AiReadingOffEverywhere,
            (await Assert.ThrowsAsync<ValidationException>(() => off.ReadMessageAsync(email.MessageId, force: true))).Message);
        await Assert.ThrowsAsync<ValidationException>(() => off.SummarizeConversationAsync(email.ConversationId!.Value));
        Assert.Equal(0, (await off.ReadPendingAsync()).Attempted);
        Assert.Empty(s.Llm.Calls);
    }

    [Fact]
    public async Task AnEmailThatCannotBeReadAnyMore_IsCountedAsFailed_AndThePassGoesOn()
    {
        using var s = await Setup.CreateAsync();
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.AddBindingAsync(s.Project, quiet);
        await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-2));
        var newer = await s.Kit.ImportAsync(quiet, SampleMail.Build("jordan.ellis@example.edu", "quiet@example.com", "From the quiet mailbox",
            "Please copy the autoload rules.", date: s.Clock.GetUtcNow().AddDays(-1)));
        s.Answer(s.Reply());
        // While the newer email is read, the other account switches AI reading off: the older email, chosen for this pass,
        // can no longer be read.
        s.Llm.BeforeReply = async messages =>
        {
            if (!FakeLlmClient.IsConversation(messages) && messages.Last().Text!.Contains("From the quiet mailbox"))
                await s.Kit.Accounts.UpdateAccountAsync(s.Account, new MailAccountUpdate(AiReadingEnabled: false), "test");
        };

        var batch = await s.Ai.ReadPendingAsync();

        Assert.Equal(2, batch.Attempted);
        Assert.Equal(1, batch.Read);
        Assert.Equal(1, batch.Failed);
        Assert.Equal("Done", (await s.Ai.GetMessageInsightAsync(newer.MessageId))!.Status);
    }

    [Fact]
    public async Task AFailedReRead_KeepsTheReadingBeforeIt_AndTheConversationSummaryStillUsesIt()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        // The next reading fails its check twice.
        s.Llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages) ? "{\"summary\":\"Rewritten.\"}" : "{\"summary\":\"\"}", "m");

        var failed = await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        await s.Ai.SummarizeConversationAsync(email.ConversationId!.Value);

        Assert.Equal("Failed", failed.Status);
        Assert.Equal("Jordan asks to copy the autoload rules to next year by Friday.", failed.Summary);
        Assert.Contains("Jordan asks to copy the autoload rules", s.Llm.Calls.Last(FakeLlmClient.IsConversation).Last().Text);
    }

    [Fact]
    public async Task ARemovedAiSuggestion_IsNotSuggestedAgainByALaterReading()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer(s.Reply());
        await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        var taskSuggestion = (await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null)).Single(l => l.TaskId == s.TaskId);
        await s.Links.RemoveLinkAsync(s.Project, taskSuggestion.Id, "Alex Rivera");

        await s.Ai.ReadMessageAsync(email.MessageId, force: true);

        var links = await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null);
        Assert.DoesNotContain(links, l => l.TaskId == s.TaskId);
        Assert.Contains(links, l => l.TaskId is null); // the project suggestion, which stayed, is still there
    }

    [Fact]
    public async Task DeletingAnAccount_ClearsWhatAiWroteAboutTheConversationsItsMailLeaves()
    {
        using var s = await Setup.CreateAsync();
        var (quiet, reply) = await CrossAccountConversationAsync(s);

        await s.Kit.Accounts.DeleteAccountAsync(quiet, "test");

        var summary = (await s.Ai.GetConversationInsightAsync(reply.ConversationId!.Value))!;
        Assert.Equal("Pending", summary.Status);
        Assert.Null(summary.Summary);
        Assert.Null((await s.Ai.GetMessageInsightAsync(reply.MessageId))!.Summary); // its reading had that summary as context
    }

    [Fact]
    public async Task SwitchingAnAccountOff_AlsoClearsTheReadingsOfTheOtherEmailsInItsConversations()
    {
        using var s = await Setup.CreateAsync();
        var (quiet, reply) = await CrossAccountConversationAsync(s);

        await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");

        Assert.Null((await s.Ai.GetConversationInsightAsync(reply.ConversationId!.Value))!.Summary);
        var reading = (await s.Ai.GetMessageInsightAsync(reply.MessageId))!;
        Assert.Equal("Pending", reading.Status);
        Assert.Null(reading.Summary);
    }

    [Fact]
    public async Task AReadingSentWithASummaryThatAnOptOutClearedMeanwhile_IsDropped()
    {
        using var s = await Setup.CreateAsync();
        var (quiet, reply) = await CrossAccountConversationAsync(s);
        // A new email in the conversation, not read yet: its reading is sent with the summary that holds the quiet mail.
        var later = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Budget", "Thanks.",
            date: s.Clock.GetUtcNow().AddHours(-1), messageId: "later@example.edu", inReplyTo: "public@example.edu", references: ["public@example.edu"]));
        Assert.Equal(reply.ConversationId, later.ConversationId);
        s.Llm.BeforeReply = async messages =>
        {
            if (!FakeLlmClient.IsConversation(messages) && messages.Last().Text!.Contains("Thanks."))
                await s.Kit.Accounts.UpdateAccountAsync(quiet, new MailAccountUpdate(AiReadingEnabled: false), "test");
        };

        var reading = await s.Ai.ReadMessageAsync(later.MessageId, force: true);

        Assert.NotEqual("Done", reading.Status);
        Assert.Null(await s.Ai.GetMessageInsightAsync(later.MessageId));
    }

    /// <summary>
    /// A conversation across two accounts, both with AI reading on: the quiet account's email and a reply the main
    /// account holds, read and summarized, so both the summary and the reply's reading had the quiet email in view.
    /// </summary>
    private static async Task<(int Quiet, MailImportResult Reply)> CrossAccountConversationAsync(Setup s)
    {
        var quiet = await s.Kit.CreateAccountAsync("quiet@example.com");
        await s.Kit.ImportAsync(quiet, SampleMail.Build("jordan.ellis@example.edu", "quiet@example.com", "Budget", "The private budget figure is 42.",
            date: s.Clock.GetUtcNow().AddDays(-2), messageId: "private@example.edu"));
        var reply = await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Budget", "Please confirm.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "public@example.edu", inReplyTo: "private@example.edu", references: ["private@example.edu"]));
        s.Answer(s.Reply(), "{\"summary\":\"The budget figure is 42.\"}");
        await s.Ai.ReadMessageAsync(reply.MessageId, force: true);
        Assert.Equal("The budget figure is 42.", (await s.Ai.GetConversationInsightAsync(reply.ConversationId!.Value))!.Summary);
        Assert.NotNull((await s.Ai.GetMessageInsightAsync(reply.MessageId))!.Summary);
        return (quiet, reply);
    }

    [Fact]
    public async Task EmptyEntriesAndOverlongEvidenceFailValidationAndAreRepaired()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        var replies = new Queue<string>([
            "{\"summary\":\"An update\",\"projects\":[null]}",
            "{\"summary\":\"An update\",\"projects\":[{\"projectId\":" + s.Project + ",\"confidence\":0.9,\"evidence\":\"" + new string('x', 2001) + "\"}]}",
            s.Reply()]);
        s.Llm.Responder = messages => FakeLlmClient.IsConversation(messages) ? LlmResult.Success("{\"summary\":\"x\"}", "m")
            : LlmResult.Success(replies.Dequeue(), "m");

        var first = await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        Assert.Equal("Failed", first.Status); // null entry, then the long evidence: both refused, nothing thrown
        Assert.Contains("evidence", first.Error);
        var second = await s.Ai.ReadMessageAsync(email.MessageId, force: true);
        Assert.Equal("Done", second.Status);
        Assert.Equal("Mentions the autoload rules.", (await s.Links.ListLinksAsync(s.Project, email.MessageId, null, null)).Single(l => l.TaskId is null).Evidence);
    }

    [Fact]
    public async Task NewInstructionsGiveFailedRecentMailAnotherTry()
    {
        using var s = await Setup.CreateAsync();
        var email = await s.ImportAsync(date: s.Clock.GetUtcNow().AddDays(-1));
        s.Answer("{\"summary\":\"\"}");
        for (var i = 0; i < MailAiOptions.Default.MaxAttempts; i++)
        {
            await s.Ai.ReadPendingAsync();
            s.Clock.Advance(TimeSpan.FromHours(2));
        }
        Assert.Equal(MailAiOptions.Default.MaxAttempts, (await s.Ai.GetMessageInsightAsync(email.MessageId))!.Attempts);
        Assert.Equal(0, (await s.Ai.ReadPendingAsync()).Attempted); // out of attempts under these instructions

        await s.Ai.UpdatePromptAsync("Read the email carefully and reply with JSON.", "Alex Rivera");
        s.Answer(s.Reply());
        var batch = await s.Ai.ReadPendingAsync();

        Assert.Equal((1, 1), (batch.Attempted, batch.Read));
        Assert.Equal("Done", (await s.Ai.GetMessageInsightAsync(email.MessageId))!.Status);
    }

    [Fact]
    public async Task ABatchSummarizesEachConversationOnceAfterReadingItsEmails()
    {
        using var s = await Setup.CreateAsync();
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Rules", "First question.",
            date: s.Clock.GetUtcNow().AddDays(-2), messageId: "rules1@example.edu"));
        await s.Kit.ImportAsync(s.Account, SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Rules", "Second question.",
            date: s.Clock.GetUtcNow().AddDays(-1), messageId: "rules2@example.edu", inReplyTo: "rules1@example.edu", references: ["rules1@example.edu"]));
        s.Answer(s.Reply());

        Assert.Equal(2, (await s.Ai.ReadPendingAsync()).Read);

        var conversationCall = Assert.Single(s.Llm.Calls, FakeLlmClient.IsConversation);
        // Both emails appear by their readings, not by snippets.
        Assert.Equal(2, conversationCall.Last().Text!.Split("Jordan asks to copy the autoload rules").Length - 1);
    }

    [Fact]
    public void ExtractJsonObject_FindsTheObjectInsideFencesOrProse()
    {
        Assert.Equal("{\"a\":1}", MailAiService.ExtractJsonObject("```json\n{\"a\":1}\n```"));
        Assert.Equal("{\"a\":{\"b\":2}}", MailAiService.ExtractJsonObject("Here: {\"a\":{\"b\":2}} done"));
        Assert.Null(MailAiService.ExtractJsonObject("no object"));
        Assert.Null(MailAiService.ExtractJsonObject(null));
    }
}
