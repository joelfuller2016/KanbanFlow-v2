using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Workflows;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class DefinitionOfReadyGateTests
{
    private static async Task<(int ProjectId, int FeatureId, int TaskId)> SeedTaskAsync(
        SqliteTestFactory f,
        ReadinessPolicy policy,
        WorkStatus status = WorkStatus.Todo,
        string? impact = null,
        string? plan = null,
        int? storyPoints = null,
        int criteriaCount = 0)
    {
        await using var db = await f.CreateDbContextAsync();
        var project = new Project { Name = "Readiness Project", ReadinessPolicy = policy };
        var feature = new Feature { Name = "Feature 1", Project = project };
        var now = DateTime.UtcNow;
        var task = new TaskItem
        {
            Name = "Task 1",
            Feature = feature,
            Status = status,
            Impact = impact,
            Plan = plan,
            PlanUpdatedAt = plan is not null ? now : null,
            StoryPoints = storyPoints
        };
        for (var i = 0; i < criteriaCount; i++)
        {
            task.AcceptanceCriteria.Add(new AcceptanceCriterion
            {
                Text = $"AC-{i + 1} check",
                SortOrder = i,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        db.Add(task);
        await db.SaveChangesAsync();
        return (project.Id, feature.Id, task.Id);
    }

    private static async Task AssertNoStartSideEffectsAsync(SqliteTestFactory f, int taskId)
    {
        await using var db = await f.CreateDbContextAsync();
        Assert.Empty(await db.TaskComments
            .Where(c => c.TaskItemId == taskId
                        && (c.Type == CommentType.StatusChange || c.Type == CommentType.Verification))
            .ToListAsync());
        Assert.Empty(await db.ActivityEvents
            .Where(e => e.EntityType == "Task" && e.EntityId == taskId
                        && (e.EventType == "TaskStatusChanged" || e.EventType == "TaskStartOverridden"))
            .ToListAsync());
    }

    [Fact]
    public async Task SchemaPatcher_EnsureReadinessSchema_IsIdempotent_AndDefaultsLegacyProjectsToOff()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE TABLE Tasks (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    FeatureId INTEGER NOT NULL,
                    Name TEXT NOT NULL,
                    Status INTEGER NOT NULL,
                    Priority INTEGER NOT NULL,
                    SortOrder REAL NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE TABLE AcceptanceCriteria (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    TaskItemId INTEGER NOT NULL,
                    Text TEXT NOT NULL,
                    Completed INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Name, CreatedAt, UpdatedAt)
                VALUES ('Legacy Board', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        SchemaPatcher.EnsureReadinessSchema(conn);
        SchemaPatcher.EnsureReadinessSchema(conn);

        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT ReadinessPolicy FROM Projects WHERE Name = 'Legacy Board'";
        var policy = Convert.ToInt32(await check.ExecuteScalarAsync());
        Assert.Equal((int)ReadinessPolicy.Off, policy);

        // Fresh C# Project defaults to Warn.
        Assert.Equal(ReadinessPolicy.Warn, new Project { Name = "New" }.ReadinessPolicy);
    }

    [Fact]
    public async Task AllEntryPoints_RefuseStartUnderEnforce_WithZeroSideEffects()
    {
        using var f = new SqliteTestFactory();
        var (projectId, featureId, taskId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo);
        var svc = new TaskService(f);

        // 1. ChangeStatusAsync
        var ex1 = await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice"));
        Assert.Equal(taskId, ex1.TaskId);
        Assert.Equal(ReadinessPolicy.Enforce, ex1.Policy);
        Assert.Equal(["impact", "plan", "effort", "acceptance_criteria"], ex1.Missing);

        // 2. MoveOnBoardAsync
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.MoveOnBoardAsync(taskId, WorkStatus.InProgress, projectId, 0, "alice"));

        // 3. UpdateAsync
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.UpdateAsync(taskId, new TaskUpdate(Status: WorkStatus.InProgress), "alice"));

        // 4. AssignAsync with startWork: true
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.AssignAsync(taskId, "alice", "alice", claim: true, startWork: true));

        // 5. CreateAsync directly into InProgress
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.CreateAsync(new TaskCreate(featureId, "Immediate start", Status: WorkStatus.InProgress), "alice"));

        await using (var db = await f.CreateDbContextAsync())
        {
            var reloaded = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, reloaded.Status);
            Assert.Null(reloaded.Assignee);
            Assert.Null(reloaded.ClaimedBy);
            Assert.Single(await db.Tasks.Where(t => t.FeatureId == featureId).ToListAsync());
        }
        await AssertNoStartSideEffectsAsync(f, taskId);
    }

    [Fact]
    public async Task PlanReferenceOnlyEdit_WithoutApproval_StalesSavedRevisedPlan_SoPublishRefuses()
    {
        using var wf = new WorkflowSqliteTestFactory();
        var draft = WorkflowSqliteTestFactory.Draft("Workflow Task");
        var request = await wf.PublishedAsync(draft);
        var item = Assert.Single(request.WorkItems);

        // Save a revised plan against the current board tokens (no plan approval exists on the task).
        var tokens = await wf.ReadTaskTokensAsync(request.Id);
        await wf.Service.SavePlanAsync(request.Id, request.Version,
            [draft with { Description = "Revised specification" }], WorkflowSqliteTestFactory.Actor, WorkflowSqliteTestFactory.Key(), expectedTaskStates: tokens);
        request = await wf.LoadAsync(request.Id);
        var revised = request.Plans.MaxBy(p => p.Number)!;

        // A board-authored edit that only changes a criterion's PlanReference.
        int criterionId;
        await using (var db = wf.CreateDbContext())
        {
            var task = await db.Tasks.AsNoTracking().Include(t => t.AcceptanceCriteria).SingleAsync(t => t.Id == item.TaskItemId);
            Assert.Null(task.PlanApprovedAt);
            criterionId = task.AcceptanceCriteria.OrderBy(c => c.Id).First().Id;
        }
        await new TaskService(wf).UpdateAcceptanceCriterionAsync(item.TaskItemId, criterionId, planReference: "Plan step 2", actor: "board-user");

        Assert.NotEqual(tokens[item.TaskItemId], (await wf.ReadTaskTokensAsync(request.Id))[item.TaskItemId]);
        await WorkflowSqliteTestFactory.RejectAsync("conflict",
            () => wf.Service.PublishPlanAsync(request.Id, request.Version, revised.Id, WorkflowSqliteTestFactory.Actor, WorkflowSqliteTestFactory.Key()));
        await using (var db = wf.CreateDbContext())
        {
            var criterion = await db.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == criterionId);
            Assert.Equal("Plan step 2", criterion.PlanReference);
        }
    }

    [Fact]
    public async Task WorkspaceService_SetTaskStateAsync_RefusesAndAcceptsOverride()
    {
        using var wf = new WorkflowSqliteTestFactory();
        var request = await wf.PublishedAsync(WorkflowSqliteTestFactory.Draft("Workflow Task"));
        var item = Assert.Single(request.WorkItems);

        await using (var db = wf.CreateDbContext())
        {
            var proj = await db.Projects.SingleAsync(p => p.Id == request.ProjectId);
            proj.ReadinessPolicy = ReadinessPolicy.Enforce;
            await db.SaveChangesAsync();
        }

        // Refused without overrideReason -> zero mutation, zero receipt.
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => wf.Service.SetTaskStateAsync(request.Id, request.Version, item.Id, WorkStatus.InProgress, "ai-agent", "start-refused"));
        await using (var db = wf.CreateDbContext())
        {
            Assert.Equal(WorkStatus.Todo, (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == item.TaskItemId)).Status);
            Assert.False(await db.WorkflowReceipts.AnyAsync(r => r.Key == "start-refused"));
        }

        // Succeeds via WorkflowCommandInput.OverrideReason -> audited override + status change.
        var result = await wf.Service.ExecuteAsync(new WorkflowCommandInput
        {
            Operation = "set_task_state",
            Actor = "ai-agent",
            Key = "start-override",
            RequestId = request.Id,
            ExpectedVersion = request.Version,
            ItemId = item.Id,
            Status = WorkStatus.InProgress,
            OverrideReason = "Urgent production hotfix"
        }, new WorkflowOptions());

        Assert.Equal(request.Version + 1, result.Version);
        await using (var db = wf.CreateDbContext())
        {
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == item.TaskItemId)).Status);
            var ev = await db.ActivityEvents.SingleAsync(e => e.EntityType == "Task" && e.EntityId == item.TaskItemId && e.EventType == "TaskStartOverridden");
            Assert.Equal("ai-agent", ev.Actor);
            var comment = await db.TaskComments.SingleAsync(c => c.TaskItemId == item.TaskItemId && c.Type == CommentType.Verification);
            Assert.Contains("[Readiness Override]", comment.Text);
            Assert.Contains("Urgent production hotfix", comment.Text);
        }
    }

    [Fact]
    public async Task StartOverride_ValidatesReason_AndWritesVerificationAndTaskStartOverridden()
    {
        using var f = new SqliteTestFactory();
        var (projectId, _, taskId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Backlog);
        var svc = new TaskService(f);

        // Whitespace is refused.
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice", "   "));

        // Over-length > 1000 throws ValidationException.
        await Assert.ThrowsAsync<ValidationException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice", new string('x', 1001)));

        await AssertNoStartSideEffectsAsync(f, taskId);

        // Valid override via AssignAsync(startWork: true)
        var updated = await svc.AssignAsync(taskId, "alice", "alice", claim: true, startWork: true, "Emergency incident");
        Assert.Equal(WorkStatus.InProgress, updated.Status);

        await using var db = await f.CreateDbContextAsync();
        var comment = await db.TaskComments.SingleAsync(c => c.TaskItemId == taskId && c.Type == CommentType.Verification);
        Assert.Contains("[Readiness Override] Started work despite unmet readiness (impact, plan, effort, acceptance_criteria): Emergency incident", comment.Text);

        var ev = await db.ActivityEvents.SingleAsync(e => e.EntityType == "Task" && e.EntityId == taskId && e.EventType == "TaskStartOverridden");
        Assert.Equal(projectId, ev.ProjectId);
        Assert.Equal("alice", ev.Actor);

        // Clean MoveOnBoardAsync with overrideReason on ready task must NOT write TaskStartOverridden.
        var (readyProjectId, _, readyId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo, "Why", "How", 3, 1);
        await svc.MoveOnBoardAsync(readyId, WorkStatus.InProgress, readyProjectId, 0, "alice", "unneeded reason");
        Assert.Empty(await db.ActivityEvents.Where(e => e.EntityId == readyId && e.EventType == "TaskStartOverridden").ToListAsync());
    }

    [Fact]
    public async Task StartOverride_ThenWritingThePlan_DoesNotReportPlanDrift_ButRealVerificationStillDoes()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo);
        var svc = new TaskService(f);
        await svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice", "Production hotfix");

        // Writing the missing plan is the usual next step after an override. The override's
        // audit comment is not evidence of verified work, so it must not read as drift.
        await svc.UpdateAsync(taskId, new TaskUpdate(Plan: "1. Patch the handler (AC-1)"), "alice");
        var drift = (await ReadinessAsync(f, taskId)).PlanDrift;
        Assert.False(drift.VerificationBeforePlanUpdate);
        Assert.False(drift.IsStale);

        // A real verification note logged before a later plan change is still drift.
        await svc.AddCommentAsync(taskId, "Verified the patch on staging", "alice", CommentType.Verification, "alice");
        await svc.UpdateAsync(taskId, new TaskUpdate(Plan: "1. Patch the handler and the retry path (AC-1)"), "alice");
        drift = (await ReadinessAsync(f, taskId)).PlanDrift;
        Assert.True(drift.VerificationBeforePlanUpdate);
        Assert.True(drift.IsStale);
    }

    [Fact]
    public async Task Gate_ResolvesInheritanceApprovalAndEffortRollupFromTheStoredHierarchy()
    {
        using var f = new SqliteTestFactory();
        int parentId, childId, unsizedChildId;
        await using (var db = await f.CreateDbContextAsync())
        {
            var now = DateTime.UtcNow;
            var feature = new Feature
            {
                Name = "Feature",
                Project = new Project { Name = "Hierarchy", ReadinessPolicy = ReadinessPolicy.EnforceWithApproval }
            };
            var parent = new TaskItem
            {
                Name = "Parent", Feature = feature, Status = WorkStatus.Todo, Impact = "Why", Plan = "1. Do it (AC-1)",
                PlanUpdatedAt = now.AddMinutes(-5), PlanApprovedBy = "Reviewer", PlanApprovedAt = now
            };
            parent.AcceptanceCriteria.Add(new AcceptanceCriterion { Text = "Parent check", SortOrder = 0 });
            var child = new TaskItem { Name = "Child", Feature = feature, ParentTask = parent, Status = WorkStatus.Todo, StoryPoints = 3 };
            child.AcceptanceCriteria.Add(new AcceptanceCriterion { Text = "Child check", SortOrder = 0 });
            var unsizedChild = new TaskItem { Name = "Unsized child", Feature = feature, ParentTask = parent, Status = WorkStatus.Todo };
            db.AddRange(parent, child, unsizedChild);
            await db.SaveChangesAsync();
            (parentId, childId, unsizedChildId) = (parent.Id, child.Id, unsizedChild.Id);
        }
        var svc = new TaskService(f);

        // The child inherits Impact, Plan and the parent's approval, with its own effort and criterion.
        Assert.Equal(WorkStatus.InProgress, (await svc.ChangeStatusAsync(childId, WorkStatus.InProgress, "alice")).Status);

        // The parent has no points of its own: effort passes only when every child is sized.
        var refused = await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(parentId, WorkStatus.InProgress, "alice"));
        Assert.Equal(["effort"], refused.Missing);
        await svc.UpdateAsync(unsizedChildId, new TaskUpdate(StoryPoints: 5), "alice");
        Assert.Equal(WorkStatus.InProgress, (await svc.ChangeStatusAsync(parentId, WorkStatus.InProgress, "alice")).Status);
    }

    private static async Task<TaskReadinessResult> ReadinessAsync(SqliteTestFactory f, int taskId)
    {
        await using var db = await f.CreateDbContextAsync();
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature).ThenInclude(x => x.Project)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .AsSplitQuery()
            .SingleAsync(t => t.Id == taskId);
        return TaskReadinessEvaluator.Evaluate(task, task.Feature.Project.ReadinessPolicy);
    }

    [Fact]
    public async Task GateBoundaries_AllowOffWarn_GateRework_AndAllowInlineReadyUpdate()
    {
        using var f = new SqliteTestFactory();
        var svc = new TaskService(f);

        var (_, _, warnId) = await SeedTaskAsync(f, ReadinessPolicy.Warn, WorkStatus.Todo);
        await svc.ChangeStatusAsync(warnId, WorkStatus.InProgress, "alice");
        await using (var db = await f.CreateDbContextAsync())
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.FindAsync(warnId))!.Status);

        // Rework (Review -> InProgress, Done -> InProgress) is a start like any other under
        // Enforce: an unready task is refused, and a ready one goes back to work unhindered.
        var (_, _, reviewId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Review);
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(reviewId, WorkStatus.InProgress, "alice"));
        var (_, _, doneId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Done);
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(doneId, WorkStatus.InProgress, "alice"));
        var (_, _, readyReviewId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Review,
            impact: "Reduces manual toil", plan: "1. Fix the review notes (AC-1)", storyPoints: 5, criteriaCount: 1);
        Assert.Equal(WorkStatus.InProgress,
            (await svc.ChangeStatusAsync(readyReviewId, WorkStatus.InProgress, "alice")).Status);

        // Supplying missing fields alongside Status = InProgress in UpdateAsync succeeds atomically.
        var (_, _, inlineId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo, criteriaCount: 1);
        await svc.UpdateAsync(inlineId, new TaskUpdate(
            Status: WorkStatus.InProgress,
            Impact: "Reduces manual toil",
            Plan: "1. Build\n2. Verify AC-1",
            StoryPoints: 5), "alice");

        await using var verifyDb = await f.CreateDbContextAsync();
        var reloaded = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == inlineId);
        Assert.Equal(WorkStatus.InProgress, reloaded.Status);
        Assert.Equal("Reduces manual toil", reloaded.Impact);
        Assert.NotNull(reloaded.PlanUpdatedAt);
    }

    [Fact]
    public async Task EnforceWithApproval_ApprovePlan_AndInvalidationRules()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
            impact: "Improves onboarding", plan: null, storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);

        // Cannot approve an empty plan -> ValidationException (422).
        await Assert.ThrowsAsync<ValidationException>(() => svc.ApprovePlanAsync(taskId, "Joel Fuller"));

        // Save plan -> still blocked until approved.
        await svc.UpdateAsync(taskId, new TaskUpdate(Plan: "Step 1: Implement\nStep 2: Verify AC-1"), "alice");
        var unapprovedEx = await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice"));
        Assert.Equal(["plan_approval"], unapprovedEx.Missing);

        // Approve plan -> emits TaskPlanApproved with EntityType = "Task".
        var approved = await svc.ApprovePlanAsync(taskId, "Joel Fuller");
        Assert.Equal("Joel Fuller", approved.PlanApprovedBy);
        Assert.NotNull(approved.PlanApprovedAt);
        await using (var db = await f.CreateDbContextAsync())
        {
            var ev = await db.ActivityEvents.SingleAsync(e => e.EntityId == taskId && e.EventType == "TaskPlanApproved");
            Assert.Equal("Task", ev.EntityType);
            Assert.Equal("Joel Fuller", ev.Actor);
        }

        // Toggling AC Completed alone does NOT invalidate approval.
        int acId;
        await using (var db = await f.CreateDbContextAsync())
            acId = await db.AcceptanceCriteria.Where(c => c.TaskItemId == taskId).Select(c => c.Id).SingleAsync();
        await svc.UpdateAcceptanceCriterionAsync(taskId, acId, completed: true, actor: "alice");
        await using (var db = await f.CreateDbContextAsync())
            Assert.NotNull((await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).PlanApprovedAt);

        // No-op AC update produces zero UpdatedAt bump, zero ActivityEvent, and preserves approval.
        DateTime beforeNoOpUpdatedAt;
        int auditCountBefore;
        await using (var db = await f.CreateDbContextAsync())
        {
            beforeNoOpUpdatedAt = (await db.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == acId)).UpdatedAt;
            auditCountBefore = await db.ActivityEvents.CountAsync();
        }
        await svc.UpdateAcceptanceCriterionAsync(taskId, acId, completed: true, actor: "alice");
        await using (var db = await f.CreateDbContextAsync())
        {
            Assert.Equal(beforeNoOpUpdatedAt, (await db.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == acId)).UpdatedAt);
            Assert.Equal(auditCountBefore, await db.ActivityEvents.CountAsync());
        }

        // Structural AC edit (PlanReference) invalidates approval!
        await svc.UpdateAcceptanceCriterionAsync(taskId, acId, planReference: "Step 2", actor: "alice");
        await using (var db = await f.CreateDbContextAsync())
            Assert.Null((await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).PlanApprovedAt);

        // Re-approve, then start succeeds!
        await svc.ApprovePlanAsync(taskId, "Joel Fuller");
        var started = await svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice");
        Assert.Equal(WorkStatus.InProgress, started.Status);
    }

    [Fact]
    public async Task AcceptanceCriterion_And_OptimisticPatch_Validations()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(f, ReadinessPolicy.Warn, impact: "Initial impact", plan: "Initial plan");
        var svc = new TaskService(f);

        await Assert.ThrowsAsync<ValidationException>(() => svc.AddAcceptanceCriterionAsync(taskId, "   "));
        await Assert.ThrowsAsync<ValidationException>(() => svc.AddAcceptanceCriterionAsync(taskId, new string('a', 1001)));
        await Assert.ThrowsAsync<ValidationException>(() => svc.AddAcceptanceCriterionAsync(taskId, "Valid", planReference: new string('p', 65)));

        var ac = await svc.AddAcceptanceCriterionAsync(taskId, "Valid AC", planReference: "Step 1");
        Assert.Equal("Step 1", ac.PlanReference);

        await Assert.ThrowsAsync<ValidationException>(() => svc.UpdateAcceptanceCriterionAsync(taskId, ac.Id, text: ""));
        await Assert.ThrowsAsync<ValidationException>(() => svc.UpdateAcceptanceCriterionAsync(taskId, ac.Id, planReference: new string('p', 65)));
        await Assert.ThrowsAsync<ValidationException>(() => svc.UpdateAsync(taskId, new TaskUpdate(Impact: new string('i', 2001)), "alice"));

        await svc.UpdateAcceptanceCriterionAsync(taskId, ac.Id, clearPlanReference: true);
        await using (var db = await f.CreateDbContextAsync())
            Assert.Null((await db.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == ac.Id)).PlanReference);

        await svc.DeleteAcceptanceCriterionAsync(taskId, ac.Id);
        await using (var db = await f.CreateDbContextAsync())
            Assert.Empty(await db.AcceptanceCriteria.Where(c => c.TaskItemId == taskId).ToListAsync());

        // Optimistic PATCH helpers
        var wrongHash = new string('0', 64);
        Assert.False(await svc.UpdateImpactIfCurrentAsync(taskId, wrongHash, "New impact", "alice"));
        Assert.False(await svc.UpdatePlanIfCurrentAsync(taskId, wrongHash, "New plan", "alice"));

        var impactHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Initial impact"u8));
        var planHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Initial plan"u8));
        Assert.True(await svc.UpdateImpactIfCurrentAsync(taskId, impactHash, "Updated impact", "alice"));
        Assert.True(await svc.UpdatePlanIfCurrentAsync(taskId, planHash, "Updated plan", "alice"));
    }

    [Fact]
    public async Task TaskQueryService_FiltersByReadyEstimatedAndPlanApproved()
    {
        using var f = new SqliteTestFactory();
        var (projectId, _, readyId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
            impact: "Why", plan: "How", storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);
        await svc.ApprovePlanAsync(readyId, "Joel Fuller");

        await using (var db = await f.CreateDbContextAsync())
        {
            var featureId = await db.Features.Where(fe => fe.ProjectId == projectId).Select(fe => fe.Id).SingleAsync();
            db.Tasks.Add(new TaskItem { FeatureId = featureId, Name = "Unready task", Status = WorkStatus.Todo });
            await db.SaveChangesAsync();
        }

        var querySvc = new TaskQueryService(f);
        var all = await querySvc.QueryTasksAsync(new TaskQueryFilter(ProjectId: projectId));
        Assert.Equal(2, all.Total);
        Assert.Equal(1, all.Summary.UnreadyCount);
        Assert.Equal(1, all.Summary.UnestimatedCount);

        var onlyReady = await querySvc.QueryTasksAsync(new TaskQueryFilter(ProjectId: projectId, Ready: true));
        Assert.Equal(readyId, Assert.Single(onlyReady.Items).Id);

        var onlyUnestimated = await querySvc.QueryTasksAsync(new TaskQueryFilter(ProjectId: projectId, Estimated: false));
        Assert.Equal("Unready task", Assert.Single(onlyUnestimated.Items).Name);

        var onlyApproved = await querySvc.QueryTasksAsync(new TaskQueryFilter(ProjectId: projectId, PlanApproved: true));
        Assert.Equal(readyId, Assert.Single(onlyApproved.Items).Id);
    }

    [Fact]
    public async Task ProjectSyncService_PreservesBoardOwnedReadinessFields_AndPullsInProgressCleanly()
    {
        using var f = new SqliteTestFactory();
        int projectId, taskId;
        var approvedAt = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project
            {
                Name = "Synced Board",
                ReadinessPolicy = ReadinessPolicy.EnforceWithApproval,
                SyncProvider = ProjectSyncProvider.GitHub,
                SyncOrganization = "joelfuller2016",
                SyncProject = "sample-repo"
            };
            var feature = new Feature { Name = "Synced", Project = project };
            var task = new TaskItem
            {
                Feature = feature,
                Name = "Old title",
                Impact = "Board-authored impact",
                Plan = "Board-authored plan",
                PlanUpdatedAt = approvedAt.AddMinutes(-5),
                PlanApprovedBy = "Joel Fuller",
                PlanApprovedAt = approvedAt,
                StoryPoints = 8,
                Status = WorkStatus.Todo
            };
            task.AcceptanceCriteria.Add(new AcceptanceCriterion { Text = "Board AC", PlanReference = "Step 1", SortOrder = 0 });
            task.ExternalLinks.Add(new ExternalWorkItemLink
            {
                Provider = ExternalProvider.GitHub,
                State = ExternalLinkState.Active,
                RepositoryExternalId = "repo-1",
                RepositoryOwner = "joelfuller2016",
                RepositoryName = "sample-repo",
                ExternalNumber = 42,
                ExternalNodeId = "node-42"
            });
            db.Add(task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            taskId = task.Id;
        }

        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.GitHub,
        [
            new RemoteWorkItem(
                Provider: ExternalProvider.GitHub,
                ExternalNumber: 42,
                ExternalNodeId: "node-42",
                RepositoryExternalId: "repo-1",
                RepositoryOwner: "joelfuller2016",
                RepositoryName: "sample-repo",
                Title: "Updated remote title",
                Description: "Updated remote description",
                WorkItemType: "Issue",
                RemoteState: "open",
                MappedStatus: WorkStatus.InProgress,
                MappedPriority: TaskPriority.High,
                Assignee: "remote-dev",
                AreaPath: null,
                IterationPath: null,
                Tags: null,
                WebUrl: "https://github.com/joelfuller2016/sample-repo/issues/42",
                ChangedAtUtc: null,
                MatchesQuery: true),
            new RemoteWorkItem(
                Provider: ExternalProvider.GitHub,
                ExternalNumber: 99,
                ExternalNodeId: "node-99",
                RepositoryExternalId: "repo-1",
                RepositoryOwner: "joelfuller2016",
                RepositoryName: "sample-repo",
                Title: "Brand new InProgress issue",
                Description: "Remote started already",
                WorkItemType: "Issue",
                RemoteState: "open",
                MappedStatus: WorkStatus.InProgress,
                MappedPriority: TaskPriority.Medium,
                Assignee: null,
                AreaPath: null,
                IterationPath: null,
                Tags: null,
                WebUrl: "https://github.com/joelfuller2016/sample-repo/issues/99",
                ChangedAtUtc: null,
                MatchesQuery: true)
        ]);

        var tempAttach = Path.Combine(Path.GetTempPath(), $"kf-sync-test-{Guid.NewGuid():N}");
        try
        {
            var syncSvc = new ProjectSyncService(
                f,
                [fakeClient],
                new TaskAttachmentStorage(tempAttach),
                new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero)),
                NullLogger<ProjectSyncService>.Instance);

            var syncResult = await syncSvc.SyncProjectAsync(projectId);
            Assert.True(syncResult.Succeeded, syncResult.Error);
            Assert.Equal(1, syncResult.Created);
            Assert.Equal(1, syncResult.Updated);

            await using var verifyDb = await f.CreateDbContextAsync();
            var proj = await verifyDb.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId);
            Assert.Equal(ReadinessPolicy.EnforceWithApproval, proj.ReadinessPolicy);

            var updated = await verifyDb.Tasks.Include(t => t.AcceptanceCriteria).AsNoTracking().SingleAsync(t => t.Id == taskId);
            Assert.Equal("Updated remote title", updated.Name);
            Assert.Equal(WorkStatus.InProgress, updated.Status);
            Assert.Equal("Board-authored impact", updated.Impact);
            Assert.Equal("Board-authored plan", updated.Plan);
            Assert.Equal("Joel Fuller", updated.PlanApprovedBy);
            Assert.Equal(approvedAt, updated.PlanApprovedAt);
            Assert.Equal(8, updated.StoryPoints);
            Assert.Equal("Board AC", Assert.Single(updated.AcceptanceCriteria).Text);

            var newlyPulled = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Name == "Brand new InProgress issue");
            Assert.Equal(WorkStatus.InProgress, newlyPulled.Status);
            Assert.Null(newlyPulled.StoryPoints);
        }
        finally
        {
            if (Directory.Exists(tempAttach))
                Directory.Delete(tempAttach, recursive: true);
        }
    }

    // Spec rules from docs/TASK-READINESS.md that the tests above do not assert.

    [Fact]
    public async Task ClearingThePlan_StampsPlanUpdatedAtForward_ThroughTheClearFlagAndTheOptimisticPatch()
    {
        using var f = new SqliteTestFactory();
        const string plan = "1. Ship the importer (AC-1)";
        var (_, _, clearFlagId) = await SeedTaskAsync(f, ReadinessPolicy.Warn, plan: plan);
        var (_, _, patchId) = await SeedTaskAsync(f, ReadinessPolicy.Warn, plan: plan);

        // Push the existing stamp into the past so "stamped on clear" cannot pass by keeping the old value.
        var earlierStamp = DateTime.UtcNow.AddDays(-3);
        await using (var db = await f.CreateDbContextAsync())
        {
            foreach (var task in await db.Tasks.Where(t => t.Id == clearFlagId || t.Id == patchId).ToListAsync())
                task.PlanUpdatedAt = earlierStamp;
            await db.SaveChangesAsync();
        }
        var svc = new TaskService(f);

        var beforeClear = DateTime.UtcNow;
        await svc.UpdateAsync(clearFlagId, new TaskUpdate(ClearPlan: true), "alice");
        var planHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plan)));
        Assert.True(await svc.UpdatePlanIfCurrentAsync(patchId, planHash, "", "alice"));
        var afterClear = DateTime.UtcNow;

        await using var verifyDb = await f.CreateDbContextAsync();
        foreach (var id in new[] { clearFlagId, patchId })
        {
            var cleared = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == id);
            Assert.Null(cleared.Plan);
            Assert.NotNull(cleared.PlanUpdatedAt);
            var stamp = cleared.PlanUpdatedAt!.Value;
            Assert.True(stamp > earlierStamp, $"Task {id}: PlanUpdatedAt {stamp:O} did not move past {earlierStamp:O}.");
            Assert.InRange(stamp, beforeClear, afterClear);
        }
    }

    [Theory]
    [InlineData(ReadinessPolicy.Off)]
    [InlineData(ReadinessPolicy.Warn)]
    public async Task StartingAnUnreadyTodoTask_IsNeverRefused_UnderOffOrWarn_OnAnyServiceEntryPoint(ReadinessPolicy policy)
    {
        using var f = new SqliteTestFactory();
        var (_, _, statusId) = await SeedTaskAsync(f, policy);
        var (boardProjectId, _, boardId) = await SeedTaskAsync(f, policy);
        var (_, _, updateId) = await SeedTaskAsync(f, policy);
        var (_, featureId, assignId) = await SeedTaskAsync(f, policy);
        foreach (var id in new[] { statusId, boardId, updateId, assignId })
            Assert.Equal(["impact", "plan", "effort", "acceptance_criteria"], (await ReadinessAsync(f, id)).Missing);
        var svc = new TaskService(f);

        Assert.Equal(WorkStatus.InProgress, (await svc.ChangeStatusAsync(statusId, WorkStatus.InProgress, "alice")).Status);
        Assert.Equal(WorkStatus.InProgress, (await svc.MoveOnBoardAsync(boardId, WorkStatus.InProgress, boardProjectId, 0, "alice")).Status);
        Assert.Equal(WorkStatus.InProgress, (await svc.UpdateAsync(updateId, new TaskUpdate(Status: WorkStatus.InProgress), "alice")).Status);
        Assert.Equal(WorkStatus.InProgress, (await svc.AssignAsync(assignId, "alice", "alice", claim: true, startWork: true)).Status);
        var created = await svc.CreateAsync(new TaskCreate(featureId, "Immediate start", Status: WorkStatus.InProgress), "alice");

        await using var db = await f.CreateDbContextAsync();
        foreach (var id in new[] { statusId, boardId, updateId, assignId, created.Id })
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == id)).Status);

        // The starts went through as plain starts: no override was needed, so none was recorded.
        Assert.Empty(await db.ActivityEvents.Where(e => e.EventType == "TaskStartOverridden").ToListAsync());
        Assert.Empty(await db.TaskComments.Where(c => c.Type == CommentType.Verification).ToListAsync());
    }

    [Theory]
    [InlineData(ReadinessPolicy.Enforce)]
    [InlineData(ReadinessPolicy.EnforceWithApproval)]
    public async Task UnreadyTask_CannotSkipTheGate_ThroughReviewOrDone_OnAnyEntryPoint(ReadinessPolicy policy)
    {
        using var f = new SqliteTestFactory();
        var (projectId, _, taskId) = await SeedTaskAsync(f, policy, WorkStatus.Todo);
        var svc = new TaskService(f);

        // Todo -> Review is not a start, so it is allowed; the move on into InProgress is.
        Assert.Equal(WorkStatus.Review, (await svc.ChangeStatusAsync(taskId, WorkStatus.Review, "alice")).Status);
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice"));
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.MoveOnBoardAsync(taskId, WorkStatus.InProgress, projectId, 0, "alice"));
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.UpdateAsync(taskId, new TaskUpdate(Status: WorkStatus.InProgress), "alice"));

        // Through Done (no criteria, so Done itself passes), reopening into InProgress is refused too.
        Assert.Equal(WorkStatus.Done, (await svc.ChangeStatusAsync(taskId, WorkStatus.Done, "alice")).Status);
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(
            () => svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice"));

        await using (var db = await f.CreateDbContextAsync())
        {
            Assert.Equal(WorkStatus.Done, (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).Status);
            Assert.Empty(await db.ActivityEvents.Where(e => e.EventType == "TaskStartOverridden").ToListAsync());
        }

        // The audited override still works from Done, as it does from Todo.
        Assert.Equal(WorkStatus.InProgress,
            (await svc.ChangeStatusAsync(taskId, WorkStatus.InProgress, "alice", overrideReason: "Reopened for a hotfix")).Status);
        await using var verifyDb = await f.CreateDbContextAsync();
        Assert.Single(await verifyDb.ActivityEvents
            .Where(e => e.EntityId == taskId && e.EventType == "TaskStartOverridden").ToListAsync());
        Assert.Single(await verifyDb.TaskComments
            .Where(c => c.TaskItemId == taskId && c.Type == CommentType.Verification && c.Text.Contains("Reopened for a hotfix"))
            .ToListAsync());
    }

    [Theory]
    [InlineData(ReadinessPolicy.Enforce)]
    [InlineData(ReadinessPolicy.EnforceWithApproval)]
    public async Task UnreadyInProgressTasks_ReorderWithinInProgressAndMoveToReview_WithoutRefusal_UnderEnforcingPolicies(ReadinessPolicy policy)
    {
        using var f = new SqliteTestFactory();
        int projectId, firstId, secondId, thirdId;
        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project { Name = "Enforced Board", ReadinessPolicy = policy };
            var feature = new Feature { Name = "Feature 1", Project = project };

            // Work already in progress (started before the policy was tightened) with no readiness fields at all.
            var first = new TaskItem { Name = "First", Feature = feature, Status = WorkStatus.InProgress, SortOrder = 1 };
            var second = new TaskItem { Name = "Second", Feature = feature, Status = WorkStatus.InProgress, SortOrder = 2 };
            var third = new TaskItem { Name = "Third", Feature = feature, Status = WorkStatus.InProgress, SortOrder = 3 };
            db.AddRange(first, second, third);
            await db.SaveChangesAsync();
            (projectId, firstId, secondId, thirdId) = (project.Id, first.Id, second.Id, third.Id);
        }
        foreach (var id in new[] { firstId, secondId, thirdId })
            Assert.False((await ReadinessAsync(f, id)).IsReady);
        var svc = new TaskService(f);

        // Board drag within the InProgress column: Third moves above First.
        Assert.Equal(WorkStatus.InProgress, (await svc.MoveOnBoardAsync(thirdId, WorkStatus.InProgress, projectId, firstId, "alice")).Status);
        await using (var db = await f.CreateDbContextAsync())
        {
            var column = TaskOrdering.Order(await db.Tasks.AsNoTracking().Where(t => t.Status == WorkStatus.InProgress).ToListAsync())
                .Select(t => t.Id)
                .ToList();
            Assert.Equal([thirdId, firstId, secondId], column);
        }

        // InProgress -> Review through the status dropdown, a board drag and a field update.
        Assert.Equal(WorkStatus.Review, (await svc.ChangeStatusAsync(firstId, WorkStatus.Review, "alice")).Status);
        Assert.Equal(WorkStatus.Review, (await svc.MoveOnBoardAsync(secondId, WorkStatus.Review, projectId, 0, "alice")).Status);
        Assert.Equal(WorkStatus.Review, (await svc.UpdateAsync(thirdId, new TaskUpdate(Status: WorkStatus.Review), "alice")).Status);

        await using var verifyDb = await f.CreateDbContextAsync();
        Assert.All(await verifyDb.Tasks.AsNoTracking().ToListAsync(), t => Assert.Equal(WorkStatus.Review, t.Status));
        Assert.Empty(await verifyDb.ActivityEvents.Where(e => e.EventType == "TaskStartOverridden").ToListAsync());
    }

    [Fact]
    public async Task ApprovePlan_RejectsAnApproverOver100Characters_AndAPlanThatIsNowEmpty_WithoutStampingApproval()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval,
            impact: "Unblocks onboarding", plan: "1. Build the form (AC-1)", storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);

        async Task AssertNotApprovedAsync(int expectedApprovalEvents)
        {
            await using var db = await f.CreateDbContextAsync();
            var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            Assert.Null(task.PlanApprovedBy);
            Assert.Null(task.PlanApprovedAt);
            Assert.Equal(expectedApprovalEvents, await db.ActivityEvents.CountAsync(e => e.EntityId == taskId && e.EventType == "TaskPlanApproved"));
        }

        var tooLong = await Assert.ThrowsAsync<ValidationException>(() => svc.ApprovePlanAsync(taskId, new string('r', 101)));
        Assert.Contains("100", tooLong.Message);
        await AssertNotApprovedAsync(expectedApprovalEvents: 0);

        // 100 characters is the documented limit, and the plan itself is approvable.
        var approver = new string('r', 100);
        var approved = await svc.ApprovePlanAsync(taskId, approver);
        Assert.Equal(approver, approved.PlanApprovedBy);
        Assert.NotNull(approved.PlanApprovedAt);

        // Once the plan is cleared there is nothing to approve.
        await svc.UpdateAsync(taskId, new TaskUpdate(ClearPlan: true), "alice");
        var emptyPlan = await Assert.ThrowsAsync<ValidationException>(() => svc.ApprovePlanAsync(taskId, "Reviewer"));
        Assert.Contains("empty plan", emptyPlan.Message);
        await AssertNotApprovedAsync(expectedApprovalEvents: 1);
    }

    [Fact]
    public async Task ClearingImpactOrStoryPoints_ClearsAnExistingPlanApproval()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval,
            impact: "Unblocks onboarding", plan: "1. Build the form (AC-1)", storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);

        async Task<TaskItem> ReloadAsync()
        {
            await using var db = await f.CreateDbContextAsync();
            return await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        }

        await svc.ApprovePlanAsync(taskId, "Reviewer");
        Assert.True((await ReadinessAsync(f, taskId)).IsApproved);
        await svc.UpdateAsync(taskId, new TaskUpdate(ClearImpact: true), "alice");
        var afterImpactCleared = await ReloadAsync();
        Assert.Null(afterImpactCleared.Impact);
        Assert.Null(afterImpactCleared.PlanApprovedBy);
        Assert.Null(afterImpactCleared.PlanApprovedAt);
        Assert.False((await ReadinessAsync(f, taskId)).IsApproved);

        await svc.ApprovePlanAsync(taskId, "Reviewer");
        Assert.True((await ReadinessAsync(f, taskId)).IsApproved);
        await svc.UpdateAsync(taskId, new TaskUpdate(ClearStoryPoints: true), "alice");
        var afterPointsCleared = await ReloadAsync();
        Assert.Null(afterPointsCleared.StoryPoints);
        Assert.Null(afterPointsCleared.PlanApprovedBy);
        Assert.Null(afterPointsCleared.PlanApprovedAt);
        Assert.False((await ReadinessAsync(f, taskId)).IsApproved);
    }

    [Fact]
    public async Task PlanApproval_SurvivesComments_ClaimAndRelease_TaskSortOrder_AndCriterionCompletionToggles()
    {
        using var f = new SqliteTestFactory();
        var (_, _, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval,
            impact: "Unblocks onboarding", plan: "1. Build the form (AC-1)", storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);
        var approvedAt = (await svc.ApprovePlanAsync(taskId, "Reviewer")).PlanApprovedAt;
        Assert.NotNull(approvedAt);

        async Task AssertApprovalKeptAsync(string afterWhat)
        {
            await using var db = await f.CreateDbContextAsync();
            var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            Assert.Equal("Reviewer", task.PlanApprovedBy);
            Assert.Equal(approvedAt, task.PlanApprovedAt);
            Assert.True((await ReadinessAsync(f, taskId)).IsApproved, $"Plan approval was lost after {afterWhat}.");
        }

        await svc.AddCommentAsync(taskId, "Looks right to me", "bob", CommentType.Comment, "bob");
        await svc.AddCommentAsync(taskId, "Verified on staging", "qa", CommentType.Verification, "qa");
        await AssertApprovalKeptAsync("adding comments");

        Assert.Equal("alice", (await svc.ClaimAsync(taskId, "alice")).ClaimedBy);
        await AssertApprovalKeptAsync("claiming");
        Assert.Null((await svc.ReleaseAsync(taskId, "alice")).ClaimedBy);
        await AssertApprovalKeptAsync("releasing");

        Assert.Equal(42.5, (await svc.UpdateAsync(taskId, new TaskUpdate(SortOrder: 42.5), "alice")).SortOrder);
        await AssertApprovalKeptAsync("changing the task's SortOrder");

        int criterionId;
        await using (var db = await f.CreateDbContextAsync())
            criterionId = await db.AcceptanceCriteria.Where(c => c.TaskItemId == taskId).Select(c => c.Id).SingleAsync();
        Assert.True((await svc.UpdateAcceptanceCriterionAsync(taskId, criterionId, completed: true, actor: "alice")).Completed);
        await AssertApprovalKeptAsync("ticking a criterion");
        Assert.False((await svc.UpdateAcceptanceCriterionAsync(taskId, criterionId, completed: false, actor: "alice")).Completed);
        await AssertApprovalKeptAsync("reopening a criterion");
    }

    private sealed class FakeTrackerClient(ProjectSyncProvider provider, IReadOnlyList<RemoteWorkItem> items) : IExternalTrackerClient
    {
        public ProjectSyncProvider Provider { get; } = provider;

        public Task<IReadOnlyList<RemoteWorkItem>> FetchWorkItemsAsync(Project project, IReadOnlyCollection<int> existingNumbers, CancellationToken ct = default)
            => Task.FromResult(items);

        public Task<DownloadedAttachmentContent?> DownloadAttachmentAsync(Project project, RemoteAttachmentRef attachment, CancellationToken ct = default)
            => Task.FromResult<DownloadedAttachmentContent?>(null);
    }
}
