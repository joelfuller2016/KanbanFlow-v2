using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Workflows;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using static KanbanFlow.Tests.WorkflowSqliteTestFactory;

namespace KanbanFlow.Tests.Services;

public sealed partial class WorkspaceServiceTests
{
    public static IEnumerable<object[]> InvalidDraftGraphs()
    {
        var a = Draft("A");
        var b = Draft("B");
        var c = Draft("C");
        yield return ["null-plan", null!];
        yield return ["null-draft", new TaskDraft[] { null! }];
        yield return ["empty-id", new[] { a with { Id = Guid.Empty } }];
        yield return ["duplicate-id", new[] { a, a }];
        yield return ["self-dependency", new[] { a with { Dependencies = [a.Id] } }];
        yield return ["cycle", new[] { a with { Dependencies = [b.Id] }, b with { Dependencies = [c.Id] }, c with { Dependencies = [a.Id] } }];
        yield return ["missing-dependency", new[] { a with { Dependencies = [b.Id] } }];
        yield return ["duplicate-dependency", new[] { a, b with { Dependencies = [a.Id, a.Id] } }];
        yield return ["null-dependencies", new[] { a with { Dependencies = null! } }];
        yield return ["invalid-priority", new[] { a with { Priority = (TaskPriority)99 } }];
        yield return ["no-acceptance", new[] { a with { Acceptance = " \n " } }];
        yield return ["references-without-repository", new[] { a with { FileReferences = "src/Code.cs" } }];
        yield return ["parent-reference", new[] { a with { RepositoryId = 1, FileReferences = "../outside.cs" } }];
    }

    [Theory]
    [MemberData(nameof(InvalidDraftGraphs))]
    public async Task SavePlan_RejectsInvalidGraphWithoutMutation(string invalidCase, TaskDraft[] drafts)
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.BriefedAsync();
        var error = await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version, drafts, Actor, invalidCase));
        if (invalidCase == "null-plan") Assert.Equal("The task list is required.", error.Message);
        var after = await f.LoadAsync(request.Id);
        Assert.Empty(after.Plans);
        Assert.Empty(after.WorkItems);
        Assert.Equal(request.Version, after.Version);
        await using var db = f.CreateDbContext();
        Assert.False(await db.WorkflowReceipts.AnyAsync(r => r.Key == invalidCase));
        Assert.False(await db.ActivityEvents.AnyAsync(a => a.EventType == "plan.save"));
    }

    [Fact]
    public void ValidatePlan_AcceptsZeroAndHundredTasksButRejectsHundredAndOne()
    {
        WorkspaceService.ValidatePlan([]);
        var hundred = Enumerable.Range(1, 100).Select(i => Draft($"Task {i}")).ToArray();
        WorkspaceService.ValidatePlan(hundred);
        Assert.Equal("invalid", Assert.Throws<WorkflowException>(() => WorkspaceService.ValidatePlan([.. hundred, Draft("Overflow")])).Code);
        Assert.Empty(WorkspaceService.Drafts(null));
    }

    [Fact]
    public async Task SavePlan_RejectsDependencyOnTaskInAnotherRequest()
    {
        using var f = new WorkflowSqliteTestFactory();
        var foreignDraft = Draft("Foreign task");
        var foreign = await f.PublishedAsync(foreignDraft);
        var request = await f.BriefedAsync();
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version, [Draft("Dependent", foreignDraft.Id)], Actor, "cross-request"));
        Assert.Empty((await f.LoadAsync(request.Id)).Plans);
        Assert.Equal(foreign.WorkItems.Single().TaskItemId, (await f.LoadAsync(foreign.Id)).WorkItems.Single().TaskItemId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavePlan_RejectsNonexistentOrOtherProjectRepository(bool repositoryExistsElsewhere)
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.BriefedAsync();
        var repositoryId = int.MaxValue;
        if (repositoryExistsElsewhere)
        {
            var other = await f.Service.CreateProjectAsync("Other", Actor, "other");
            await using var db = f.CreateDbContext();
            var repository = new ProjectRepository { ProjectId = other, Name = "Other repository", LocalPath = Path.Combine(f.ScratchDirectory, "other") };
            db.ProjectRepositories.Add(repository);
            await db.SaveChangesAsync();
            repositoryId = repository.Id;
        }
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version,
            [Draft() with { RepositoryId = repositoryId, FileReferences = "src/Code.cs" }], Actor, "bad-repository"));
        Assert.Empty((await f.LoadAsync(request.Id)).Plans);
    }

    [Fact]
    public async Task SavePlan_RequiresBriefAndPreservesDraftAsAuthored()
    {
        using var f = new WorkflowSqliteTestFactory();
        var receipt = await f.Service.CaptureAsync(new CaptureRequest("Request", "Original", null), Actor, "capture");
        var draft = Draft("  Authored title  ") with { Description = "  Description\r\n", Acceptance = "  One check  \n\nTwo checks", Assignee = "  assignee  " };
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(receipt.RequestId, receipt.Version, [draft], Actor, "no-brief"));
        var brief = await f.Service.SaveBriefAsync(receipt.RequestId, receipt.Version, Brief(), Actor, "brief");
        await f.Service.SavePlanAsync(receipt.RequestId, brief.Version, [draft], Actor, "plan");
        var request = await f.LoadAsync(receipt.RequestId);
        var plan = Assert.Single(request.Plans);
        Assert.Equal(request.Briefs.Single().Id, plan.BriefRevisionId);
        Assert.Null(plan.PublishedAt);
        var reloadedDraft = Assert.Single(WorkspaceService.Drafts(plan));
        Assert.Equal(draft.Id, reloadedDraft.Id);
        Assert.Equal(draft.Title, reloadedDraft.Title);
        Assert.Equal(draft.Description, reloadedDraft.Description);
        Assert.Equal(draft.Acceptance, reloadedDraft.Acceptance);
        Assert.Equal(draft.Assignee, reloadedDraft.Assignee);
        Assert.Empty(request.WorkItems);
    }

    [Fact]
    public async Task PublishPlan_PersistsCompleteGraphAuditAndReceipt()
    {
        using var f = new WorkflowSqliteTestFactory();
        var first = Draft("  First task  ") with { Acceptance = "  Criterion one\n\nCriterion two  ", Assignee = "  owner  " };
        var second = Draft("Second task", first.Id);
        var third = Draft("Third task", first.Id, second.Id);
        var request = await f.PlannedAsync(first, second, third);
        var planId = request.Plans.Single().Id;
        var publishedAt = f.Clock.GetUtcNow().UtcDateTime;
        var receipt = await f.Service.PublishPlanAsync(request.Id, request.Version, planId, "publisher", "publish");

        var after = await f.LoadAsync(request.Id);
        Assert.Equal(request.Version + 1, receipt.Version);
        Assert.Equal(receipt.Version, after.Version);
        Assert.Equal(publishedAt, after.Plans.Single().PublishedAt);
        Assert.Equal(3, after.WorkItems.Count);
        var firstItem = after.WorkItems.Single(w => w.DraftId == first.Id);
        var secondItem = after.WorkItems.Single(w => w.DraftId == second.Id);
        var thirdItem = after.WorkItems.Single(w => w.DraftId == third.Id);
        Assert.Equal("First task", firstItem.Task.Name);
        Assert.Equal(first.Description, firstItem.Task.Description);
        Assert.Equal(TaskPriority.High, firstItem.Task.Priority);
        Assert.Equal("owner", firstItem.Task.Assignee);
        Assert.Equal(new[] { 0d, 1d, 2d }, new[] { firstItem.Task.SortOrder, secondItem.Task.SortOrder, thirdItem.Task.SortOrder });
        Assert.Collection(firstItem.Task.AcceptanceCriteria.OrderBy(c => c.SortOrder),
            c => { Assert.Equal("Criterion one", c.Text); Assert.Equal(0, c.SortOrder); Assert.False(c.Completed); },
            c => { Assert.Equal("Criterion two", c.Text); Assert.Equal(1, c.SortOrder); Assert.False(c.Completed); });
        Assert.All(after.WorkItems, item =>
        {
            Assert.Equal(planId, item.PlanVersionId);
            Assert.Equal(request.Id, item.RequestId);
            Assert.Equal(1, item.SpecificationVersion);
            Assert.Equal(64, item.SpecificationHash.Length);
            Assert.Equal(item.DraftId, JsonSerializer.Deserialize<TaskDraft>(item.SpecificationJson)!.Id);
            Assert.Equal(WorkStatus.Todo, item.Task.Status);
            Assert.Null(item.Task.CompletedAt);
        });
        Assert.Empty(firstItem.Task.Dependencies);
        Assert.Equal(firstItem.TaskItemId, Assert.Single(secondItem.Task.Dependencies).DependsOnTaskItemId);
        Assert.Equal(new[] { firstItem.TaskItemId, secondItem.TaskItemId }.Order(), thirdItem.Task.Dependencies.Select(d => d.DependsOnTaskItemId).Order());

        await using var db = f.CreateDbContext();
        var feature = Assert.Single(await db.Features.ToListAsync());
        Assert.Equal(request.ProjectId, feature.ProjectId);
        Assert.Equal(request.Title, feature.Name);
        Assert.All(after.WorkItems, w => Assert.Equal(feature.Id, w.Task.FeatureId));
        Assert.Equal(3, await db.Tasks.CountAsync());
        Assert.Equal(6, await db.AcceptanceCriteria.CountAsync());
        Assert.All(await db.TaskDependencies.ToListAsync(), d => Assert.Equal(request.ProjectId, d.ProjectId));
        var audit = Assert.Single(await db.ActivityEvents.Where(a => a.EventType == "plan.publish").ToListAsync());
        Assert.Equal("publisher", audit.Actor);
        Assert.Equal(request.Id, JsonDocument.Parse(audit.AfterJson!).RootElement.GetProperty("requestId").GetGuid());
        var storedReceipt = Assert.Single(await db.WorkflowReceipts.Where(r => r.Operation == "plan.publish").ToListAsync());
        Assert.Equal("publisher", storedReceipt.Actor);
        Assert.Equal("publish", storedReceipt.Key);
        Assert.Equal(receipt, JsonSerializer.Deserialize<MutationReceipt>(storedReceipt.ResultJson));
    }

    [Fact]
    public async Task PublishPlan_DatabaseFailureRollsBackGraphAuditAndReceipt()
    {
        using var f = new WorkflowSqliteTestFactory();
        var first = Draft("First");
        var request = await f.PlannedAsync(first, Draft("Dependent", first.Id));
        var planId = request.Plans.Single().Id;
        int originalAuditCount;
        int originalReceiptCount;
        await using (var db = f.CreateDbContext())
        {
            originalAuditCount = await db.ActivityEvents.CountAsync();
            originalReceiptCount = await db.WorkflowReceipts.CountAsync();
            // Fails at the final receipt insert, after PublishPlan's intermediate SaveChanges calls.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER reject_publish_receipt BEFORE INSERT ON WorkflowReceipts
                WHEN NEW.Operation = 'plan.publish'
                BEGIN SELECT RAISE(ABORT, 'publication failure injected by test'); END;
                """);
        }
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish"));
        var sqlite = Assert.IsType<SqliteException>(failure.InnerException);
        Assert.Equal(19, sqlite.SqliteErrorCode);
        Assert.Contains("publication failure injected by test", sqlite.Message);
        var rolledBack = await f.LoadAsync(request.Id);
        Assert.Equal(request.Version, rolledBack.Version);
        Assert.Null(rolledBack.Plans.Single().PublishedAt);
        Assert.Empty(rolledBack.WorkItems);
        await using (var db = f.CreateDbContext())
        {
            Assert.Empty(await db.Features.ToListAsync());
            Assert.Empty(await db.Tasks.ToListAsync());
            Assert.Empty(await db.AcceptanceCriteria.ToListAsync());
            Assert.Empty(await db.TaskDependencies.ToListAsync());
            Assert.Equal(originalAuditCount, await db.ActivityEvents.CountAsync());
            Assert.Equal(originalReceiptCount, await db.WorkflowReceipts.CountAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_publish_receipt;");
        }
        // The failed operation key remains usable after the database fault is removed.
        await f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish");
        Assert.Equal(2, (await f.LoadAsync(request.Id)).WorkItems.Count);
    }

    [Fact]
    public async Task PublishPlan_RetryDoesNotDuplicatePublishedGraph()
    {
        using var f = new WorkflowSqliteTestFactory();
        var first = Draft("First");
        var request = await f.PlannedAsync(first, Draft("Second", first.Id));
        var planId = request.Plans.Single().Id;
        var receipt = await f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish");
        var retry = await f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish");
        Assert.Equal(receipt, retry);
        var initialItems = (await f.LoadAsync(request.Id)).WorkItems.Select(w => (w.Id, w.TaskItemId)).OrderBy(w => w.Id).ToArray();
        // A fresh operation against the already published plan also cannot materialize it twice.
        await f.Service.PublishPlanAsync(request.Id, receipt.Version, planId, Actor, "publish-again");
        Assert.Equal(initialItems, (await f.LoadAsync(request.Id)).WorkItems.Select(w => (w.Id, w.TaskItemId)).OrderBy(w => w.Id).ToArray());
        await using var db = f.CreateDbContext();
        Assert.Equal(1, await db.Features.CountAsync());
        Assert.Equal(2, await db.Tasks.CountAsync());
        Assert.Equal(4, await db.AcceptanceCriteria.CountAsync());
        Assert.Equal(1, await db.TaskDependencies.CountAsync());
        Assert.Equal(1, await db.WorkflowReceipts.CountAsync(r => r.Operation == "plan.publish" && r.Key == "publish"));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unassigned")]
    [InlineData("older-plan")]
    [InlineData("changed-brief")]
    public async Task PublishPlan_RequiresTasksProjectAndLatestBriefAndPlan(string invalidCase)
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.PlannedAsync(invalidCase == "empty" ? [] : [Draft()]);
        var planId = request.Plans.Single().Id;
        if (invalidCase == "unassigned")
        {
            await using var db = f.CreateDbContext();
            (await db.WorkRequests.FindAsync(request.Id))!.ProjectId = null;
            await db.SaveChangesAsync();
        }
        if (invalidCase == "older-plan") await f.Service.SavePlanAsync(request.Id, request.Version, [Draft("New plan")], Actor, "new-plan");
        if (invalidCase == "changed-brief") await f.Service.SaveBriefAsync(request.Id, request.Version, Brief("Changed brief"), Actor, "new-brief");
        request = await f.LoadAsync(request.Id);
        await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "invalid-publish"));
        Assert.Empty((await f.LoadAsync(request.Id)).WorkItems);
        await using var verify = f.CreateDbContext();
        Assert.Empty(await verify.Tasks.ToListAsync());
        Assert.False(await verify.WorkflowReceipts.AnyAsync(r => r.Key == "invalid-publish"));
    }

    [Fact]
    public async Task SavePlan_CannotRetireAnAlreadyPublishedTask()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft();
        var request = await f.PublishedAsync(draft);
        var taskTokens = await f.ReadTaskTokensAsync(request.Id);
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version, [Draft("Replacement identity")], Actor, "retire", expectedTaskStates: taskTokens));
        var after = await f.LoadAsync(request.Id);
        Assert.Equal(draft.Id, Assert.Single(after.WorkItems).DraftId);
        Assert.Single(after.Plans);
    }

    [Fact]
    public async Task PublishPlan_CannotChangeSpecificationWhileTaskIsInProgress()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft();
        var request = await f.PublishedAsync(draft);
        var item = request.WorkItems.Single();
        await f.Service.SetTaskStateAsync(request.Id, request.Version, item.Id, WorkStatus.InProgress, Actor, "start");
        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft with { Description = "Changed specification" }], Actor, "replan", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "republish"));
        var after = await f.LoadAsync(request.Id);
        Assert.Equal(WorkStatus.InProgress, after.WorkItems.Single().Task.Status);
        Assert.Equal(item.SpecificationVersion, after.WorkItems.Single().SpecificationVersion);
        Assert.Equal(item.SpecificationHash, after.WorkItems.Single().SpecificationHash);
        Assert.Null(after.Plans.MaxBy(p => p.Number)!.PublishedAt);
    }

    [Fact]
    public async Task Replan_PreservesTaskIdentityAndRejectsEvidenceForOldSpecification()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft();
        var request = await f.PublishedAsync(draft);
        var original = request.WorkItems.Single();
        request = await f.ReportAsync(request, original.Id);
        request = await f.AcceptAsync(request, original.Id);
        var oldEvidence = request.WorkItems.Single().Evidence.Single();
        var oldCriterionIds = request.WorkItems.Single().Task.AcceptanceCriteria.Select(c => c.Id).ToArray();
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft with { Description = "Changed specification", Acceptance = "Replacement acceptance" }], Actor, "replan", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        var newPlan = request.Plans.MaxBy(p => p.Number)!;
        await f.Service.PublishPlanAsync(request.Id, request.Version, newPlan.Id, Actor, "republish");
        request = await f.LoadAsync(request.Id);
        var changed = Assert.Single(request.WorkItems);
        Assert.Equal(original.Id, changed.Id);
        Assert.Equal(original.TaskItemId, changed.TaskItemId);
        Assert.Equal(draft.Id, changed.DraftId);
        Assert.Equal(2, changed.SpecificationVersion);
        Assert.NotEqual(original.SpecificationHash, changed.SpecificationHash);
        Assert.Equal(newPlan.Id, changed.PlanVersionId);
        Assert.Equal("Changed specification", changed.Task.Description);
        Assert.Equal(WorkStatus.Todo, changed.Task.Status);
        Assert.Null(changed.Task.CompletedAt);
        var criterion = Assert.Single(changed.Task.AcceptanceCriteria);
        Assert.Equal("Replacement acceptance", criterion.Text);
        Assert.False(criterion.Completed);
        Assert.DoesNotContain(criterion.Id, oldCriterionIds);
        Assert.Equal(oldEvidence.Id, Assert.Single(changed.Evidence).Id);
        Assert.Equal(1, changed.Evidence.Single().SpecificationVersion);
        await RejectAsync("invalid", () => f.Service.AcceptEvidenceAsync(request.Id, request.Version, changed.Id, oldEvidence.Id, [criterion.Id], Actor, "old-evidence"));
        Assert.Equal(WorkStatus.Todo, (await f.LoadAsync(request.Id)).WorkItems.Single().Task.Status);
        request = await f.ReportAsync(request, changed.Id);
        request = await f.AcceptAsync(request, changed.Id);
        Assert.Equal(WorkStatus.Done, request.WorkItems.Single().Task.Status);
        Assert.Equal(2, request.WorkItems.Single().Evidence.Count);
    }

    [Fact]
    public async Task Replan_UnchangedSpecificationKeepsAcceptedTaskAndEvidence()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft();
        var request = await f.PublishedAsync(draft);
        var itemId = request.WorkItems.Single().Id;
        request = await f.ReportAsync(request, itemId);
        request = await f.AcceptAsync(request, itemId);
        var before = request.WorkItems.Single();
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft], Actor, "same-spec", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "same-publish");
        var after = (await f.LoadAsync(request.Id)).WorkItems.Single();
        Assert.Equal(before.TaskItemId, after.TaskItemId);
        Assert.Equal(before.SpecificationVersion, after.SpecificationVersion);
        Assert.Equal(before.SpecificationHash, after.SpecificationHash);
        Assert.Equal(WorkStatus.Done, after.Task.Status);
        Assert.Equal(before.Task.CompletedAt, after.Task.CompletedAt);
        Assert.Equal(before.Evidence.Single().Id, after.Evidence.Single().Id);
        Assert.Equal(before.Task.AcceptanceCriteria.Select(c => c.Id).Order(), after.Task.AcceptanceCriteria.Select(c => c.Id).Order());
        Assert.All(after.Task.AcceptanceCriteria, c => Assert.True(c.Completed));
    }

    [Fact]
    public async Task Replan_TitleChangePreservesBoardDependencyAndKeepsTaskBlocked()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft("Original title");
        var request = await f.PublishedAsync(draft);
        var item = Assert.Single(request.WorkItems);
        var blocker = await new TaskService(f).CreateAsync(new TaskCreate(item.Task.FeatureId, "Outside-plan prerequisite", Status: WorkStatus.Todo), "human");
        var created = await new TaskDependencyService(f).CreateAsync(new TaskDependencyCreate(item.TaskItemId, blocker.Id, TaskDependencyType.Blocks));

        await f.Service.SavePlanAsync(request.Id, request.Version, [draft with { Title = "Revised title" }], Actor, "title-only-plan", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-title-only-plan");
        request = await f.LoadAsync(request.Id);

        var updated = Assert.Single(request.WorkItems);
        Assert.Equal("Revised title", updated.Task.Name);
        var rejection = await RejectAsync("invalid", () => f.Service.SetTaskStateAsync(request.Id, request.Version, item.Id, WorkStatus.InProgress, Actor, "start-blocked-task"));
        Assert.Contains("dependencies", rejection.Message);
        var edge = Assert.Single(updated.Task.Dependencies);
        Assert.Equal(created.Dependency.Id, edge.Id);
        Assert.Equal(blocker.Id, edge.DependsOnTaskItemId);
        Assert.Equal(TaskDependencyType.Blocks, edge.Type);
    }

    [Fact]
    public async Task Replan_TitleChangeDoesNotRestorePlanDependencyRemovedOnBoard()
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Prerequisite");
        var draft = Draft("Original title", prerequisite.Id);
        var request = await f.PublishedAsync(prerequisite, draft);
        var item = request.WorkItems.Single(w => w.DraftId == draft.Id);
        var edgeId = Assert.Single(item.Task.Dependencies).Id;
        await using (var db = f.CreateDbContext())
        {
            db.TaskDependencies.Remove((await db.TaskDependencies.FindAsync(edgeId))!);
            await db.SaveChangesWithAuditAsync("human");
        }

        await f.Service.SavePlanAsync(request.Id, request.Version, [prerequisite, draft with { Title = "Revised title" }], Actor, "title-only-plan", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-title-only-plan");

        var updated = (await f.LoadAsync(request.Id)).WorkItems.Single(w => w.DraftId == draft.Id);
        Assert.Equal("Revised title", updated.Task.Name);
        Assert.Empty(updated.Task.Dependencies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replan_RestoresDeclaredDependencyWhenPrerequisiteTaskIsRecreated(bool editDependentTitle)
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Prerequisite");
        var dependent = Draft("Dependent", prerequisite.Id);
        var request = await f.PublishedAsync(prerequisite, dependent);
        var oldPrerequisiteId = request.WorkItems.Single(w => w.DraftId == prerequisite.Id).TaskItemId;
        var originalDependent = request.WorkItems.Single(w => w.DraftId == dependent.Id);
        await new TaskService(f).DeleteAsync(oldPrerequisiteId, "human");
        request = await f.LoadAsync(request.Id);
        Assert.Empty(Assert.Single(request.WorkItems).Task.Dependencies);
        request = await f.ReportAsync(request, originalDependent.Id);
        request = await f.AcceptAsync(request, originalDependent.Id);
        var approved = Assert.Single(request.WorkItems);

        var revised = editDependentTitle ? dependent with { Title = "Revised dependent" } : dependent;
        await f.Service.SavePlanAsync(request.Id, request.Version, [revised, prerequisite], Actor, "restore-prerequisite", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-restored-prerequisite");
        request = await f.LoadAsync(request.Id);

        var recreated = request.WorkItems.Single(w => w.DraftId == prerequisite.Id);
        var updated = request.WorkItems.Single(w => w.DraftId == dependent.Id);
        Assert.NotEqual(oldPrerequisiteId, recreated.TaskItemId);
        Assert.Equal(originalDependent.TaskItemId, updated.TaskItemId);
        Assert.Equal(revised.Title, updated.Task.Name);
        Assert.Equal(recreated.TaskItemId, Assert.Single(updated.Task.Dependencies).DependsOnTaskItemId);
        Assert.Equal(WorkStatus.Todo, updated.Task.Status);
        Assert.All(updated.Task.AcceptanceCriteria, c => Assert.False(c.Completed));
        Assert.Equal(approved.SpecificationVersion + 1, updated.SpecificationVersion);
        if (!editDependentTitle)
            Assert.Equal(approved.Task.AcceptanceCriteria.Select(c => c.Id).Order(), updated.Task.AcceptanceCriteria.Select(c => c.Id).Order());
        Assert.Equal(approved.Evidence.Single().Id, Assert.Single(updated.Evidence).Id);

        var rejection = await RejectAsync("invalid", () => f.Service.SetTaskStateAsync(request.Id, request.Version, updated.Id, WorkStatus.InProgress, Actor, "start-blocked-task"));
        Assert.Contains("dependencies", rejection.Message);
        await using var db = f.CreateDbContext();
        var audit = Assert.Single(await db.ActivityEvents.Where(a => a.EventType == "TaskDependencyCreated" && a.RelatedTaskId == recreated.TaskItemId).ToListAsync());
        Assert.Equal(updated.TaskItemId, audit.TaskId);
        Assert.Equal(Actor, audit.Actor);
    }

    [Fact]
    public async Task Replan_CannotRestorePrerequisiteWhileDependentTaskIsInProgress()
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Prerequisite");
        var dependent = Draft("Dependent", prerequisite.Id);
        var request = await f.PublishedAsync(prerequisite, dependent);
        await new TaskService(f).DeleteAsync(request.WorkItems.Single(w => w.DraftId == prerequisite.Id).TaskItemId, "human");
        request = await f.LoadAsync(request.Id);
        var item = Assert.Single(request.WorkItems);
        await f.Service.SetTaskStateAsync(request.Id, request.Version, item.Id, WorkStatus.InProgress, Actor, "start-dependent");
        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version, [prerequisite, dependent], Actor, "restore-prerequisite", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);

        var rejection = await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-restored-prerequisite"));
        Assert.Contains("In progress", rejection.Message);
        var after = await f.LoadAsync(request.Id);
        Assert.Null(after.Plans.MaxBy(p => p.Number)!.PublishedAt);
        Assert.Equal(WorkStatus.InProgress, Assert.Single(after.WorkItems).Task.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replan_CannotInvalidateActiveTransitiveDependent(bool restorePrerequisite)
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Prerequisite");
        var direct = Draft("Direct dependent", prerequisite.Id);
        var intermediate = Draft("Intermediate dependent", direct.Id);
        var active = Draft("Active dependent", intermediate.Id);
        var request = await f.PublishedAsync(prerequisite, direct, intermediate, active);
        var originalPrerequisite = request.WorkItems.Single(w => w.DraftId == prerequisite.Id);
        if (restorePrerequisite)
        {
            await new TaskService(f).DeleteAsync(originalPrerequisite.TaskItemId, "human");
            request = await f.LoadAsync(request.Id);
        }

        var prerequisiteDraftIds = restorePrerequisite ? new[] { direct.Id, intermediate.Id } : [prerequisite.Id, direct.Id, intermediate.Id];
        foreach (var draftId in prerequisiteDraftIds)
        {
            var item = request.WorkItems.Single(w => w.DraftId == draftId);
            request = await f.ReportAsync(request, item.Id);
            request = await f.AcceptAsync(request, item.Id);
        }
        var activeItem = request.WorkItems.Single(w => w.DraftId == active.Id);
        await f.Service.SetTaskStateAsync(request.Id, request.Version, activeItem.Id, WorkStatus.InProgress, Actor, "start-transitive-dependent");
        request = await f.LoadAsync(request.Id);
        var revised = restorePrerequisite ? prerequisite : prerequisite with { Title = "Revised prerequisite" };
        await f.Service.SavePlanAsync(request.Id, request.Version, [revised, direct, intermediate, active], Actor, "replan-with-active-dependent",
            expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        var planId = request.Plans.MaxBy(p => p.Number)!.Id;
        var before = request.WorkItems.ToDictionary(w => w.TaskItemId, w => (w.Task.Name, w.Task.Status, w.SpecificationVersion));
        await using var db = f.CreateDbContext();
        var initialAuditCount = await db.ActivityEvents.CountAsync();

        var rejection = await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish-active-dependent"));
        Assert.Contains("In progress", rejection.Message);
        Assert.Contains($"#{activeItem.TaskItemId}", rejection.Message);
        var after = await f.LoadAsync(request.Id);
        Assert.Equal(request.Version, after.Version);
        Assert.Null(after.Plans.Single(p => p.Id == planId).PublishedAt);
        Assert.Equal(before.Keys.Order(), after.WorkItems.Select(w => w.TaskItemId).Order());
        Assert.All(after.WorkItems, item => Assert.Equal(before[item.TaskItemId], (item.Task.Name, item.Task.Status, item.SpecificationVersion)));
        Assert.False(await db.WorkflowReceipts.AnyAsync(r => r.Key == "publish-active-dependent"));
        Assert.Equal(initialAuditCount, await db.ActivityEvents.CountAsync());
    }

    [Fact]
    public async Task Replan_CannotInvalidateActiveDependentThroughBoardOnlyTask()
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Request prerequisite");
        var dependent = Draft("Active request task");
        var request = await f.PublishedAsync(prerequisite, dependent);
        var prerequisiteItem = request.WorkItems.Single(w => w.DraftId == prerequisite.Id);
        var activeItem = request.WorkItems.Single(w => w.DraftId == dependent.Id);
        request = await f.ReportAsync(request, prerequisiteItem.Id);
        request = await f.AcceptAsync(request, prerequisiteItem.Id);

        var bridge = await new TaskService(f).CreateAsync(
            new TaskCreate(prerequisiteItem.Task.FeatureId, "Completed board-only intermediary", Status: WorkStatus.Done), "human");
        var dependencies = new TaskDependencyService(f);
        await dependencies.CreateAsync(new TaskDependencyCreate(bridge.Id, prerequisiteItem.TaskItemId, TaskDependencyType.Blocks));
        await dependencies.CreateAsync(new TaskDependencyCreate(activeItem.TaskItemId, bridge.Id, TaskDependencyType.Blocks));
        await f.Service.SetTaskStateAsync(request.Id, request.Version, activeItem.Id, WorkStatus.InProgress, Actor, "start-bridged-dependent");
        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version, [prerequisite with { Title = "Revised prerequisite" }, dependent], Actor,
            "replan-bridged-dependent", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        var planId = request.Plans.MaxBy(p => p.Number)!.Id;
        var before = request.WorkItems.ToDictionary(w => w.TaskItemId, w => (w.Task.Name, w.Task.Status, w.SpecificationVersion));
        await using var db = f.CreateDbContext();
        var auditCount = await db.ActivityEvents.CountAsync();

        var rejection = await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, planId, Actor, "publish-bridged-dependent"));

        Assert.Contains($"#{activeItem.TaskItemId}", rejection.Message);
        Assert.Contains("In progress", rejection.Message);
        var after = await f.LoadAsync(request.Id);
        Assert.Equal(request.Version, after.Version);
        Assert.Null(after.Plans.Single(p => p.Id == planId).PublishedAt);
        Assert.All(after.WorkItems, item => Assert.Equal(before[item.TaskItemId], (item.Task.Name, item.Task.Status, item.SpecificationVersion)));
        Assert.Equal(WorkStatus.Done, (await db.Tasks.FindAsync(bridge.Id))!.Status);
        Assert.False(await db.WorkflowReceipts.AnyAsync(r => r.Key == "publish-bridged-dependent"));
        Assert.Equal(auditCount, await db.ActivityEvents.CountAsync());
    }

    [Fact]
    public async Task Replan_RestoringPrerequisiteRequiresCurrentBaselineForUnchangedDependent()
    {
        using var f = new WorkflowSqliteTestFactory();
        var prerequisite = Draft("Prerequisite");
        var dependent = Draft("Dependent", prerequisite.Id);
        var request = await f.PublishedAsync(prerequisite, dependent);
        await f.Service.SavePlanAsync(request.Id, request.Version, [prerequisite, dependent], Actor, "replan-before-delete", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await new TaskService(f).DeleteAsync(request.WorkItems.Single(w => w.DraftId == prerequisite.Id).TaskItemId, "human");
        request = await f.LoadAsync(request.Id);

        await RejectAsync("conflict", () => f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-after-delete"));
        var after = await f.LoadAsync(request.Id);
        Assert.Null(after.Plans.MaxBy(p => p.Number)!.PublishedAt);
        Assert.Equal(dependent.Id, Assert.Single(after.WorkItems).DraftId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replan_ReplacesDependencyEdgesAndKeepsTaskIdentity(bool replacementAlreadyOnBoard)
    {
        using var f = new WorkflowSqliteTestFactory();
        var a = Draft("A");
        var b = Draft("B", a.Id);
        var c = Draft("C");
        var request = await f.PublishedAsync(a, b, c);
        var oldB = request.WorkItems.Single(w => w.DraftId == b.Id);
        var aTaskId = request.WorkItems.Single(w => w.DraftId == a.Id).TaskItemId;
        var cTaskId = request.WorkItems.Single(w => w.DraftId == c.Id).TaskItemId;
        TaskDependency? existingEdge = null;
        if (replacementAlreadyOnBoard)
            existingEdge = (await new TaskDependencyService(f).CreateAsync(new TaskDependencyCreate(oldB.TaskItemId, cTaskId, TaskDependencyType.Blocks))).Dependency;

        await f.Service.SavePlanAsync(request.Id, request.Version, [a with { Dependencies = [b.Id] }, b with { Dependencies = [c.Id] }, c], Actor, "different-edge", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "publish-different-edge");
        var after = await f.LoadAsync(request.Id);
        var afterB = after.WorkItems.Single(w => w.DraftId == b.Id);
        Assert.Equal(oldB.Id, afterB.Id);
        Assert.Equal(oldB.TaskItemId, afterB.TaskItemId);
        Assert.Equal(2, afterB.SpecificationVersion);
        var replacement = Assert.Single(afterB.Task.Dependencies);
        Assert.Equal(cTaskId, replacement.DependsOnTaskItemId);
        if (existingEdge is not null)
        {
            Assert.Equal(existingEdge.Id, replacement.Id);
            Assert.Equal(TaskDependencyType.Blocks, replacement.Type);
        }
        Assert.Equal(oldB.TaskItemId, Assert.Single(after.WorkItems.Single(w => w.DraftId == a.Id).Task.Dependencies).DependsOnTaskItemId);
        await using var db = f.CreateDbContext();
        Assert.Equal(2, await db.TaskDependencies.CountAsync());
        Assert.False(await db.TaskDependencies.AnyAsync(d => d.DependsOnTaskItemId == aTaskId));
        Assert.Equal(3, await db.Tasks.CountAsync());
    }

    [Theory]
    [InlineData("repository-transferred")]
    [InlineData("repository-removed")]
    public async Task PublishPlan_RevalidatesRepositoryOwnershipAndExistenceAfterDrafting(string change)
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.BriefedAsync();
        var path = Path.Combine(f.ScratchDirectory, "repository");
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        var repositoryId = await f.Service.RegisterRepositoryAsync(request.ProjectId!.Value, "Repository", path, f.ScratchDirectory, Actor, "repository");
        var draft = Draft() with { RepositoryId = repositoryId, FileReferences = "src/Implementation.cs\ndocs/design.md" };
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft], Actor, "valid-plan");
        request = await f.LoadAsync(request.Id);
        var persistedDraft = Assert.Single(WorkspaceService.Drafts(request.Plans.Single()));
        Assert.Equal(repositoryId, persistedDraft.RepositoryId);
        Assert.Equal(draft.FileReferences, persistedDraft.FileReferences);
        if (change == "repository-transferred")
        {
            var newProject = await f.Service.CreateProjectAsync("Other project", Actor, "new-project");
            await using var db = f.CreateDbContext();
            (await db.ProjectRepositories.FindAsync(repositoryId))!.ProjectId = newProject;
            await db.SaveChangesAsync();
        }
        else
        {
            await using var db = f.CreateDbContext();
            db.ProjectRepositories.Remove((await db.ProjectRepositories.FindAsync(repositoryId))!);
            await db.SaveChangesAsync();
        }
        request = await f.LoadAsync(request.Id);
        await RejectAsync("invalid", () => f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.Single().Id, Actor, "stale-repository-publish"));
        var after = await f.LoadAsync(request.Id);
        Assert.Equal(request.Version, after.Version);
        Assert.Empty(after.WorkItems);
        Assert.Null(after.Plans.Single().PublishedAt);
        await using var verify = f.CreateDbContext();
        Assert.Empty(await verify.Tasks.ToListAsync());
        Assert.False(await verify.WorkflowReceipts.AnyAsync(r => r.Key == "stale-repository-publish"));
    }

    [Fact]
    public async Task SaveAndPublishPlan_SeedsImpactPlanAndStoryPoints_ValidatesBounds_AndClearsApprovalOnRepublish()
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.BriefedAsync();
        var repoPath = Path.Combine(f.ScratchDirectory, "repo");
        Directory.CreateDirectory(Path.Combine(repoPath, ".git"));
        var repoId = await f.Service.RegisterRepositoryAsync(request.ProjectId!.Value, "Repo", repoPath, f.ScratchDirectory, Actor, "repo");

        // Validation rejects Impact > 2000 and StoryPoints < 3 or > 1000
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version,
            [Draft("Over-impact") with { Impact = new string('x', 2001) }], Actor, "bad-impact"));
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version,
            [Draft("Under-sp") with { StoryPoints = 2 }], Actor, "bad-sp-low"));
        await RejectAsync("invalid", () => f.Service.SavePlanAsync(request.Id, request.Version,
            [Draft("Over-sp") with { StoryPoints = 1001 }], Actor, "bad-sp-high"));

        var explicitDraft = Draft("Explicit Plan") with
        {
            Impact = "Cuts deployment risk",
            Plan = "1. Add readiness gate (AC-1)\n2. Run tests",
            StoryPoints = 8
        };
        var fileRefFallbackDraft = Draft("FileRefs Fallback") with
        {
            RepositoryId = repoId,
            FileReferences = "src/Gate.cs\ntests/GateTests.cs"
        };

        await f.Service.SavePlanAsync(request.Id, request.Version, [explicitDraft, fileRefFallbackDraft], Actor, "save-readiness");
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.Single().Id, Actor, "pub-readiness");
        request = await f.LoadAsync(request.Id);

        var explicitTask = request.WorkItems.Single(w => w.DraftId == explicitDraft.Id).Task;
        var fallbackTask = request.WorkItems.Single(w => w.DraftId == fileRefFallbackDraft.Id).Task;
        Assert.Equal("Cuts deployment risk", explicitTask.Impact);
        Assert.Equal("1. Add readiness gate (AC-1)\n2. Run tests", explicitTask.Plan);
        Assert.NotNull(explicitTask.PlanUpdatedAt);
        Assert.Equal(8, explicitTask.StoryPoints);

        Assert.Null(fallbackTask.Impact);
        Assert.Equal("### Files & Scope\nsrc/Gate.cs\ntests/GateTests.cs", fallbackTask.Plan);
        Assert.Null(fallbackTask.StoryPoints);

        // Approve the published task's plan, then re-publish a changed specification -> approval is cleared.
        var taskSvc = new TaskService(f);
        await taskSvc.ApprovePlanAsync(explicitTask.Id, "Joel Fuller");
        request = await f.LoadAsync(request.Id);
        Assert.NotNull(request.WorkItems.Single(w => w.DraftId == explicitDraft.Id).Task.PlanApprovedAt);

        await f.Service.SavePlanAsync(request.Id, request.Version,
            [explicitDraft with { Acceptance = "Updated AC-1 check" }, fileRefFallbackDraft],
            Actor, "resave-readiness", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "repub-readiness");

        var afterRepublish = (await f.LoadAsync(request.Id)).WorkItems.Single(w => w.DraftId == explicitDraft.Id).Task;
        Assert.Null(afterRepublish.PlanApprovedBy);
        Assert.Null(afterRepublish.PlanApprovedAt);
        Assert.Equal("Updated AC-1 check", Assert.Single(afterRepublish.AcceptanceCriteria).Text);
    }

    [Fact]
    public async Task Replan_ChangedSpecification_KeepsBoardPlanReferencesOnCriteriaWhoseTextSurvives()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft() with { Acceptance = "First check\nSecond check" };
        var request = await f.PublishedAsync(draft);
        var task = request.WorkItems.Single().Task;
        var criteria = task.AcceptanceCriteria.OrderBy(c => c.SortOrder).ToList();
        var taskService = new TaskService(f);
        await taskService.UpdateAcceptanceCriterionAsync(task.Id, criteria[0].Id, planReference: "Step 1", actor: "alice");
        await taskService.UpdateAcceptanceCriterionAsync(task.Id, criteria[1].Id, planReference: "Step 2", actor: "alice");

        // Reword the first check and add a third; the second survives unchanged.
        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version,
            [draft with { Acceptance = "First check, reworded\nSecond check\nThird check" }], Actor, "replan-refs",
            expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "republish-refs");

        var after = (await f.LoadAsync(request.Id)).WorkItems.Single().Task.AcceptanceCriteria.OrderBy(c => c.SortOrder).ToList();
        Assert.Equal(["First check, reworded", "Second check", "Third check"], after.Select(c => c.Text));
        Assert.Equal([null, "Step 2", null], after.Select(c => c.PlanReference));
        Assert.All(after, c => Assert.False(c.Completed));
    }

    [Fact]
    public async Task Replan_ChangedSpecification_KeepsImpactPlanAndPointsEditedOnTheBoard()
    {
        using var f = new WorkflowSqliteTestFactory();
        var request = await f.BriefedAsync();
        var repoPath = Path.Combine(f.ScratchDirectory, "repo");
        Directory.CreateDirectory(Path.Combine(repoPath, ".git"));
        var repoId = await f.Service.RegisterRepositoryAsync(request.ProjectId!.Value, "Repo", repoPath, f.ScratchDirectory, Actor, "repo");
        var draft = Draft("Seeded") with { RepositoryId = repoId, FileReferences = "src/Gate.cs", Impact = "Draft impact", StoryPoints = 5 };
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft], Actor, "seed");
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.Single().Id, Actor, "seed-publish");
        request = await f.LoadAsync(request.Id);
        var task = request.WorkItems.Single().Task;
        Assert.Equal("### Files & Scope\nsrc/Gate.cs", task.Plan);

        // A person replaces all three seeds on the board.
        await new TaskService(f).UpdateAsync(task.Id,
            new TaskUpdate(Plan: "1. Real plan (AC-1)", Impact: "Board impact", StoryPoints: 8), "alice");

        // The request is revised (title) and the draft drops its points; the board edits must survive.
        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft with { Title = "Seeded, renamed", StoryPoints = null }], Actor,
            "rename", expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "rename-publish");

        var after = (await f.LoadAsync(request.Id)).WorkItems.Single().Task;
        Assert.Equal("Seeded, renamed", after.Name);
        Assert.Equal("1. Real plan (AC-1)", after.Plan);
        Assert.Equal("Board impact", after.Impact);
        Assert.Equal(8, after.StoryPoints);
    }

    [Fact]
    public async Task Replan_ChangedSpecification_AppliesDraftReadinessChangesWhileTheBoardStillHoldsTheSeed()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft("Seeded") with { Impact = "Draft impact", Plan = "1. Draft plan (AC-1)", StoryPoints = 5 };
        var request = await f.PublishedAsync(draft);

        request = await f.LoadAsync(request.Id);
        await f.Service.SavePlanAsync(request.Id, request.Version,
            [draft with { Impact = "Revised impact", Plan = "1. Revised plan (AC-1)", StoryPoints = null }], Actor, "revise",
            expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "revise-publish");

        var after = (await f.LoadAsync(request.Id)).WorkItems.Single().Task;
        Assert.Equal("Revised impact", after.Impact);
        Assert.Equal("1. Revised plan (AC-1)", after.Plan);
        Assert.Null(after.StoryPoints);
    }

    // TaskDraft as it was before Impact, Plan and StoryPoints were added: the shape every
    // SpecificationHash and SpecificationJson published before that upgrade was computed from.
    private sealed record LegacyTaskDraft(Guid Id, string Title, string Description, string Acceptance,
        int? RepositoryId, string FileReferences, TaskPriority Priority, string Assignee, Guid[] Dependencies);

    [Fact]
    public async Task Replan_LegacySpecificationHashKeepsAcceptedTaskWhenReadinessFieldsAreUnset()
    {
        using var f = new WorkflowSqliteTestFactory();
        var draft = Draft();
        var request = await f.PublishedAsync(draft);
        var itemId = request.WorkItems.Single().Id;
        request = await f.ReportAsync(request, itemId);
        request = await f.AcceptAsync(request, itemId);

        // Put the mapping and its evidence back in the form the pre-upgrade code persisted.
        var legacy = new LegacyTaskDraft(draft.Id, draft.Title, draft.Description, draft.Acceptance, draft.RepositoryId,
            draft.FileReferences, draft.Priority, draft.Assignee, draft.Dependencies);
        var legacyHash = WorkspaceService.Hash(legacy);
        Assert.NotEqual(WorkspaceService.Hash(draft), legacyHash);
        await using (var db = f.CreateDbContext())
        {
            await db.PlannedTasks.Where(w => w.Id == itemId).ExecuteUpdateAsync(s => s
                .SetProperty(w => w.SpecificationHash, legacyHash)
                .SetProperty(w => w.SpecificationJson, JsonSerializer.Serialize(legacy)));
            await db.TaskEvidence.Where(e => e.WorkItemId == itemId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.SpecificationHash, legacyHash));
        }
        request = await f.LoadAsync(request.Id);
        var before = request.WorkItems.Single();
        Assert.Equal(WorkStatus.Done, before.Task.Status);

        // Saving and publishing the unchanged plan after the upgrade must not revise completed work.
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft], Actor, "legacy-same-spec",
            expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "legacy-same-publish");
        request = await f.LoadAsync(request.Id);
        var after = request.WorkItems.Single();
        Assert.Equal(before.SpecificationVersion, after.SpecificationVersion);
        Assert.Equal(legacyHash, after.SpecificationHash);
        Assert.Equal(WorkStatus.Done, after.Task.Status);
        Assert.Equal(before.Task.CompletedAt, after.Task.CompletedAt);
        Assert.Equal(before.Evidence.Single().Id, after.Evidence.Single().Id);
        Assert.Equal(before.Task.AcceptanceCriteria.Select(c => c.Id).Order(), after.Task.AcceptanceCriteria.Select(c => c.Id).Order());
        Assert.All(after.Task.AcceptanceCriteria, c => Assert.True(c.Completed));

        // Setting a readiness field is still a specification change for a legacy mapping.
        await f.Service.SavePlanAsync(request.Id, request.Version, [draft with { Impact = "Cuts deployment risk" }], Actor, "legacy-impact",
            expectedTaskStates: await f.ReadTaskTokensAsync(request.Id));
        request = await f.LoadAsync(request.Id);
        await f.Service.PublishPlanAsync(request.Id, request.Version, request.Plans.MaxBy(p => p.Number)!.Id, Actor, "legacy-impact-publish");
        var revised = (await f.LoadAsync(request.Id)).WorkItems.Single();
        Assert.Equal(before.SpecificationVersion + 1, revised.SpecificationVersion);
        Assert.Equal(WorkStatus.Todo, revised.Task.Status);
        Assert.Equal("Cuts deployment risk", revised.Task.Impact);
    }
}
