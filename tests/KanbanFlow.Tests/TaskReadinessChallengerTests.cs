using System.Data.Common;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests;

public sealed class TaskReadinessChallengerTests
{
    private static async Task<(int ProjectId, int FeatureId, int TaskId)> SeedTaskAsync(
        IDbContextFactory<AppDbContext> f,
        ReadinessPolicy policy,
        WorkStatus status = WorkStatus.Todo,
        string? impact = null,
        string? plan = null,
        int? storyPoints = null,
        int criteriaCount = 0)
    {
        await using var db = await f.CreateDbContextAsync();
        var project = new Project { Name = "Challenger Project", ReadinessPolicy = policy };
        var feature = new Feature { Name = "Challenger Feature", Project = project };
        var now = DateTime.UtcNow;
        var task = new TaskItem
        {
            Name = "Challenger Task",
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
                Text = $"AC-{i + 1} criterion",
                SortOrder = i,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        db.Add(task);
        await db.SaveChangesAsync();
        return (project.Id, feature.Id, task.Id);
    }

    // ───────────────────────────────────────────────────────────────────────────
    // 1. Boundary & Input Probes
    // ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task BoundaryLengths_Impact2000_PlanRef64_Override1000_AcText1000_StoryPoints3To1000()
    {
        using var f = new SqliteTestFactory();
        var (_, featureId, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.Enforce, WorkStatus.Todo,
            impact: "Initial", plan: "Step 1", storyPoints: 3, criteriaCount: 1);
        var svc = new TaskService(f);

        // Impact: exact 2000 (and whitespace-padded 2000) succeeds; 2001 throws ValidationException.
        var impact2000 = new string('I', 2000);
        var impact2001 = new string('I', 2001);
        var createdMaxImpact = await svc.CreateAsync(
            new TaskCreate(featureId, "Max Impact", Impact: "  " + impact2000 + "  ", StoryPoints: 1000),
            "tester");
        Assert.Equal(2000, createdMaxImpact.Impact!.Length);
        Assert.Equal(1000, createdMaxImpact.StoryPoints);

        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.CreateAsync(new TaskCreate(featureId, "Over Impact", Impact: impact2001), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateAsync(taskId, new TaskUpdate(Impact: impact2001), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateImpactIfCurrentAsync(
                taskId,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Initial"u8)),
                impact2001,
                "tester"));

        // StoryPoints boundaries: 2 -> throws, 3 -> ok, 1000 -> ok, 1001 -> throws, null -> ok (unestimated)
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.CreateAsync(new TaskCreate(featureId, "SP 2", StoryPoints: 2), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.CreateAsync(new TaskCreate(featureId, "SP 1001", StoryPoints: 1001), "tester"));
        var sp3 = await svc.CreateAsync(new TaskCreate(featureId, "SP 3", StoryPoints: 3), "tester");
        Assert.Equal(3, sp3.StoryPoints);
        var spNull = await svc.CreateAsync(new TaskCreate(featureId, "SP null"), "tester");
        Assert.Null(spNull.StoryPoints);

        // PlanReference: exact 64 succeeds; 65 throws ValidationException.
        var ref64 = new string('R', 64);
        var ref65 = new string('R', 65);
        var ac = await svc.AddAcceptanceCriterionAsync(taskId, new string('T', 1000), planReference: " " + ref64 + " ");
        Assert.Equal(64, ac.PlanReference!.Length);
        Assert.Equal(1000, ac.Text.Length);

        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.AddAcceptanceCriterionAsync(taskId, "Valid", planReference: ref65));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.AddAcceptanceCriterionAsync(taskId, new string('T', 1001)));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateAcceptanceCriterionAsync(taskId, ac.Id, planReference: ref65));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateAcceptanceCriterionAsync(taskId, ac.Id, text: new string('T', 1001)));

        // Whitespace-only Plan cannot be approved.
        var (_, _, whitespacePlanTaskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
            impact: "Why", plan: null, storyPoints: 3, criteriaCount: 1);
        await svc.UpdateAsync(whitespacePlanTaskId, new TaskUpdate(Plan: "   \t\r\n  "), "tester");
        await Assert.ThrowsAsync<ValidationException>(() => svc.ApprovePlanAsync(whitespacePlanTaskId, "Reviewer"));

        // OverrideReason: whitespace-only -> DefinitionOfReadyNotMetException; 1001 -> ValidationException; 1000 -> succeeds.
        var (_, _, blockedTaskId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo);
        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(() =>
            svc.ChangeStatusAsync(blockedTaskId, WorkStatus.InProgress, "alice", "  \t\n  "));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.ChangeStatusAsync(blockedTaskId, WorkStatus.InProgress, "alice", new string('O', 1001)));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateAsync(blockedTaskId, new TaskUpdate(Status: WorkStatus.InProgress, OverrideReason: new string('O', 1001)), "alice"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.AssignAsync(blockedTaskId, "alice", "alice", claim: true, startWork: true, overrideReason: new string('O', 1001)));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.CreateAsync(new TaskCreate(featureId, "Over reason", Status: WorkStatus.InProgress, OverrideReason: new string('O', 1001)), "alice"));

        var overridden = await svc.ChangeStatusAsync(blockedTaskId, WorkStatus.InProgress, "alice", new string('O', 1000));
        Assert.Equal(WorkStatus.InProgress, overridden.Status);
    }

    [Fact]
    public void ParsePlanCriterionRefs_HandlesInvalidAndOverflowTokensCleanly()
    {
        var (refs, invalid) = TaskReadinessEvaluator.ParsePlanCriterionRefs(
            "Verify AC-0, ac-1, AC-2, AC-99, and AC-99999999999999999999999.", criteriaCount: 2);

        Assert.Equal(["AC-0", "AC-1", "AC-2", "AC-99", "AC-99999999999999999999999"], refs);
        Assert.Equal(["AC-0", "AC-99", "AC-99999999999999999999999"], invalid);
    }

    [Fact]
    public void ExportReport_SanitizesMarkdownXssAndPreservesNonAsciiInImpactAndPlan()
    {
        var project = new Project
        {
            Id = 1,
            Name = "XSS & Unicode Export",
            ReadinessPolicy = ReadinessPolicy.EnforceWithApproval
        };
        var feature = new Feature { Id = 1, ProjectId = 1, Name = "Security", SortOrder = 1 };
        var task = new TaskItem
        {
            Id = 10,
            FeatureId = 1,
            Feature = feature,
            Name = "Harden Readiness Export — 日本語 🚀",
            Impact = "Protects **users** (日本語 & naïve café 🚀) <script>alert('xss-impact')</script> <img src=x onerror=alert(1)>",
            Plan = "1. Sanitize [click](javascript:alert(2))\n2. Verify <svg onload=alert(3)> for AC-1",
            PlanUpdatedAt = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc),
            PlanApprovedBy = "Sec<script>alert(4)</script>",
            PlanApprovedAt = new DateTime(2026, 12, 17, 10, 5, 0, DateTimeKind.Utc),
            StoryPoints = 5,
            Status = WorkStatus.Todo,
            AcceptanceCriteria =
            [
                new AcceptanceCriterion
                {
                    Id = 100,
                    TaskItemId = 10,
                    Text = "Zero XSS <script>alert(5)</script>",
                    PlanReference = "<img src=x onerror=alert(6)>",
                    SortOrder = 0
                }
            ]
        };
        feature.Tasks.Add(task);
        project.Features.Add(feature);

        var builder = new ProjectPlanReportBuilder(new MarkdownRenderer());
        var html = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            DetailLevel = "full",
            IncludeImpact = true,
            IncludeImplementationPlans = true,
            IncludeAcceptanceCriteria = true,
            IncludeReadinessSummary = true
        });

        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload=\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=alert", html.Replace("&lt;img src=x onerror=alert(6)&gt;", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<svg onload", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:alert", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;img src=x onerror=alert(6)&gt;", html, StringComparison.Ordinal);
        Assert.Contains("日本語", html, StringComparison.Ordinal);
        Assert.Contains("naïve café", html, StringComparison.Ordinal);
        Assert.Contains("🚀", html, StringComparison.Ordinal);
    }

    // ───────────────────────────────────────────────────────────────────────────
    // 2. Subtask Inheritance & Cycle Probes
    // ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParentTaskIdCycles_SelfTwoNodeThreeNode_AndNavigationCycles_TerminateSafely()
    {
        // 1. Self-referential cycle (A -> A)
        var self = new TaskItem { Id = 1, FeatureId = 1, ParentTaskId = 1, Name = "Self" };
        var selfRes = TaskReadinessEvaluator.Evaluate(self, ReadinessPolicy.Enforce, [self]);
        Assert.False(selfRes.IsReady);
        Assert.Equal(4, selfRes.UnmetCount);

        // 2. 2-node cycle (A <-> B)
        var a2 = new TaskItem { Id = 10, FeatureId = 1, ParentTaskId = 11, Name = "A2" };
        var b2 = new TaskItem { Id = 11, FeatureId = 1, ParentTaskId = 10, Name = "B2" };
        var twoNodeMap = TaskReadinessEvaluator.EvaluateProject(ReadinessPolicy.EnforceWithApproval, [a2, b2]);
        Assert.False(twoNodeMap[10].IsReady);
        Assert.False(twoNodeMap[11].IsReady);

        // 3. 3-node cycle (A -> B -> C -> A)
        var a3 = new TaskItem { Id = 20, FeatureId = 1, ParentTaskId = 22, Name = "A3" };
        var b3 = new TaskItem { Id = 21, FeatureId = 1, ParentTaskId = 20, Name = "B3" };
        var c3 = new TaskItem { Id = 22, FeatureId = 1, ParentTaskId = 21, Name = "C3" };
        var threeNodeMap = TaskReadinessEvaluator.EvaluateProject(ReadinessPolicy.EnforceWithApproval, [a3, b3, c3]);
        Assert.False(threeNodeMap[20].IsReady);
        Assert.False(threeNodeMap[21].IsReady);
        Assert.False(threeNodeMap[22].IsReady);

        // 4. Navigation-only cycle (projectTasks omitted)
        a3.ParentTask = c3;
        c3.ParentTask = b3;
        b3.ParentTask = a3;
        a3.ChildTasks.Add(b3);
        b3.ChildTasks.Add(c3);
        c3.ChildTasks.Add(a3);
        var navCycleRes = TaskReadinessEvaluator.Evaluate(a3, ReadinessPolicy.EnforceWithApproval);
        Assert.False(navCycleRes.IsReady);
        Assert.Equal(5, navCycleRes.UnmetCount);
    }

    [Fact]
    public void SubtaskInheritance_MultiHopAncestorAndOwnPlanApprovalIsolation()
    {
        var t0 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var grandparent = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Epic",
            Impact = "Grandparent impact",
            Plan = "Grandparent plan",
            PlanUpdatedAt = t0,
            PlanApprovedBy = "Joel Fuller",
            PlanApprovedAt = t0.AddMinutes(5),
            StoryPoints = 8,
            AcceptanceCriteria = [new AcceptanceCriterion { Id = 1, TaskItemId = 1, Text = "Epic AC", SortOrder = 0 }]
        };
        var parent = new TaskItem
        {
            Id = 2,
            FeatureId = 1,
            ParentTaskId = 1,
            Name = "Mid",
            Impact = null,
            Plan = null,
            StoryPoints = 5,
            AcceptanceCriteria = [new AcceptanceCriterion { Id = 2, TaskItemId = 2, Text = "Mid AC", SortOrder = 0 }]
        };
        var grandchild = new TaskItem
        {
            Id = 3,
            FeatureId = 1,
            ParentTaskId = 2,
            Name = "Leaf Subtask",
            Impact = null,
            Plan = null,
            StoryPoints = null
        };

        var graph = new[] { grandparent, parent, grandchild };

        // Inherits Impact, Plan, and Grandparent's approval, but MUST still fail own Effort & AC.
        var missingOwn = TaskReadinessEvaluator.Evaluate(grandchild, ReadinessPolicy.EnforceWithApproval, graph);
        Assert.False(missingOwn.IsReady);
        Assert.Equal(["effort", "acceptance_criteria"], missingOwn.Missing);
        Assert.True(missingOwn.IsApproved);
        Assert.True(missingOwn.Checks.Single(c => c.Key == "impact").InheritedFromParent);
        Assert.True(missingOwn.Checks.Single(c => c.Key == "plan").InheritedFromParent);
        Assert.True(missingOwn.Checks.Single(c => c.Key == "plan_approval").InheritedFromParent);

        // If grandchild authors its OWN unapproved plan, it must NOT inherit grandparent's approval!
        grandchild.StoryPoints = 3;
        grandchild.AcceptanceCriteria.Add(new AcceptanceCriterion { Id = 3, TaskItemId = 3, Text = "Own AC", SortOrder = 0 });
        grandchild.Plan = "Subtask-specific plan";
        grandchild.PlanUpdatedAt = t0.AddMinutes(10);

        var ownUnapprovedPlan = TaskReadinessEvaluator.Evaluate(grandchild, ReadinessPolicy.EnforceWithApproval, graph);
        Assert.False(ownUnapprovedPlan.IsReady);
        Assert.False(ownUnapprovedPlan.IsApproved);
        Assert.Equal(["plan_approval"], ownUnapprovedPlan.Missing);
    }

    // ───────────────────────────────────────────────────────────────────────────
    // 3. Plan-Drift Probes
    // ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void PlanDrift_Ac1CompletedBeforePlanUpdate_RemainsStaleEvenAfterAc2EditedLater_AndCommentTypesFiltered()
    {
        var t0 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var ac1 = new AcceptanceCriterion { Id = 1, TaskItemId = 1, Text = "AC1", Completed = true, SortOrder = 0, CreatedAt = t0, UpdatedAt = t0.AddMinutes(5) };
        var ac2 = new AcceptanceCriterion { Id = 2, TaskItemId = 1, Text = "AC2", Completed = false, SortOrder = 1, CreatedAt = t0, UpdatedAt = t0.AddMinutes(30) };

        var task = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Drift Task",
            Impact = "Why",
            Plan = "Step 1: AC-1 and AC-2",
            PlanUpdatedAt = t0.AddMinutes(15),
            StoryPoints = 3,
            AcceptanceCriteria = [ac1, ac2],
            Comments =
            [
                // Non-verification comment before PlanUpdatedAt must NOT trigger VerificationBeforePlanUpdate
                new TaskComment { Id = 1, TaskItemId = 1, Type = CommentType.Note, Text = "Note before", CreatedAt = t0.AddMinutes(2) },
                // Verification comment AFTER PlanUpdatedAt must NOT trigger VerificationBeforePlanUpdate
                new TaskComment { Id = 2, TaskItemId = 1, Type = CommentType.Verification, Text = "Verified after", CreatedAt = t0.AddMinutes(20) }
            ]
        };

        var res1 = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Warn);
        Assert.True(res1.PlanDrift.IsStale);
        Assert.Equal([1], res1.PlanDrift.StaleCompletedCriterionIds);
        Assert.False(res1.PlanDrift.VerificationBeforePlanUpdate);
        Assert.Empty(res1.PlanDrift.InvalidCriterionRefs);

        // Verification comment BEFORE PlanUpdatedAt triggers VerificationBeforePlanUpdate
        task.Comments.Add(new TaskComment { Id = 3, TaskItemId = 1, Type = CommentType.Verification, Text = "Verified before", CreatedAt = t0.AddMinutes(10) });
        var res2 = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Warn);
        Assert.True(res2.PlanDrift.IsStale);
        Assert.True(res2.PlanDrift.VerificationBeforePlanUpdate);
    }

    // ───────────────────────────────────────────────────────────────────────────
    // 4. Concurrency, Transaction Span & ChangeAudit Probes
    // ───────────────────────────────────────────────────────────────────────────

    private sealed class ReadinessTxSpanProbe : DbCommandInterceptor
    {
        private readonly Lock _lock = new();
        private readonly List<(string Kind, DbTransaction? Tx)> _observations = [];

        public IReadOnlyList<(string Kind, DbTransaction? Tx)> Observations
        {
            get { lock (_lock) return _observations.ToArray(); }
        }

        public void Reset() { lock (_lock) _observations.Clear(); }

        private void Observe(DbCommand command)
        {
            var sql = command.CommandText;
            var trimmed = sql.TrimStart();

            if (sql.Contains("AcceptanceCriteria", StringComparison.OrdinalIgnoreCase)
                && trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("CriteriaRead", command.Transaction));
                return;
            }
            if (sql.Contains("Projects", StringComparison.OrdinalIgnoreCase)
                && trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("ProjectRead", command.Transaction));
                return;
            }
            if (sql.Contains("\"Tasks\"", StringComparison.OrdinalIgnoreCase)
                && trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("TaskRead", command.Transaction));
                return;
            }
            if (sql.Contains("UPDATE \"Tasks\"", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("TaskUpdate", command.Transaction));
                return;
            }
            if (sql.Contains("ActivityEvents", StringComparison.OrdinalIgnoreCase)
                && trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("AuditInsert", command.Transaction));
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    [Fact]
    public async Task GateStartTransition_ReadsPolicyCriteriaAndWritesStatus_InSingleTransactionAcrossAllPaths()
    {
        var probe = new ReadinessTxSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        int projectId, task1Id, task2Id, task3Id, task4Id;
        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project { Name = "Tx Span Project", ReadinessPolicy = ReadinessPolicy.Enforce };
            var feature = new Feature { Name = "Tx Span Feature", Project = project };
            db.Add(feature);
            await db.SaveChangesAsync();
            projectId = project.Id;

            var now = DateTime.UtcNow;
            var tasks = Enumerable.Range(1, 4).Select(i => new TaskItem
            {
                FeatureId = feature.Id,
                Name = $"Tx Task {i}",
                Status = WorkStatus.Todo,
                Impact = "Why",
                Plan = "Step 1",
                PlanUpdatedAt = now,
                StoryPoints = 3,
                AcceptanceCriteria = [new AcceptanceCriterion { Text = "AC", SortOrder = 0, CreatedAt = now, UpdatedAt = now }]
            }).ToArray();
            db.Tasks.AddRange(tasks);
            await db.SaveChangesAsync();
            (task1Id, task2Id, task3Id, task4Id) = (tasks[0].Id, tasks[1].Id, tasks[2].Id, tasks[3].Id);
        }

        var svc = new TaskService(f);

        foreach (var (name, action) in new (string, Func<Task>)[]
        {
            ("ChangeStatus", () => svc.ChangeStatusAsync(task1Id, WorkStatus.InProgress, "alice")),
            ("Update", () => svc.UpdateAsync(task2Id, new TaskUpdate(Status: WorkStatus.InProgress), "alice")),
            ("MoveOnBoard", () => svc.MoveOnBoardAsync(task3Id, WorkStatus.InProgress, projectId, 0, "alice")),
            ("AssignStartWork", () => svc.AssignAsync(task4Id, "alice", "alice", claim: true, startWork: true))
        })
        {
            probe.Reset();
            await action();

            var projReads = probe.Observations.Where(o => o.Kind == "ProjectRead").ToArray();
            var critReads = probe.Observations.Where(o => o.Kind == "CriteriaRead").ToArray();
            var writes = probe.Observations.Where(o => o.Kind == "TaskUpdate").ToArray();
            Assert.True(projReads.Length > 0, $"{name}: expected ProjectRead");
            Assert.True(critReads.Length > 0, $"{name}: expected CriteriaRead");
            Assert.True(writes.Length > 0, $"{name}: expected TaskUpdate");

            var tx = projReads[0].Tx;
            Assert.NotNull(tx);
            Assert.All(projReads, r => Assert.Same(tx, r.Tx));
            Assert.All(critReads, r => Assert.Same(tx, r.Tx));
            Assert.All(writes, w => Assert.Same(tx, w.Tx));
        }
    }

    [Fact]
    public async Task ReadinessEdits_UpdateAsync_HoldsSingleWriteTransaction_AndSerializesWithApprovePlan()
    {
        var probe = new ReadinessTxSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var (_, _, taskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
            impact: "Initial impact", plan: "Initial plan", storyPoints: 5, criteriaCount: 1);
        var svc = new TaskService(f);

        // 1. Every readiness/approval-invalidating UpdateAsync call must read Tasks and commit inside one non-null transaction.
        foreach (var (label, update) in new (string, TaskUpdate)[]
        {
            ("Impact", new TaskUpdate(Impact: "Expanded blast radius")),
            ("ClearImpact", new TaskUpdate(ClearImpact: true)),
            ("Plan", new TaskUpdate(Plan: "Step 1 -> Step 2")),
            ("ClearPlan", new TaskUpdate(ClearPlan: true)),
            ("StoryPoints", new TaskUpdate(StoryPoints: 8)),
            ("ClearStoryPoints", new TaskUpdate(ClearStoryPoints: true))
        })
        {
            probe.Reset();
            await svc.UpdateAsync(taskId, update, "Author");

            var taskReads = probe.Observations.Where(o => o.Kind == "TaskRead").ToArray();
            var writes = probe.Observations.Where(o => o.Kind == "TaskUpdate").ToArray();
            var audits = probe.Observations.Where(o => o.Kind == "AuditInsert").ToArray();
            Assert.True(taskReads.Length > 0, $"{label}: expected TaskRead");
            Assert.True(writes.Length > 0, $"{label}: expected TaskUpdate");
            Assert.True(audits.Length > 0, $"{label}: expected AuditInsert");

            var tx = taskReads[0].Tx;
            Assert.NotNull(tx);
            Assert.All(taskReads, r => Assert.Same(tx, r.Tx));
            Assert.All(writes, w => Assert.Same(tx, w.Tx));
            Assert.All(audits, a => Assert.Same(tx, a.Tx));
        }

        // 2. Concurrent ApprovePlanAsync vs UpdateAsync(Impact / StoryPoints / Plan) serializes cleanly:
        //    never leaves an approval predating the readiness edit.
        for (var i = 0; i < 6; i++)
        {
            var (_, _, raceTaskId) = await SeedTaskAsync(
                f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
                impact: $"Impact {i}", plan: $"Plan {i}", storyPoints: 5, criteriaCount: 1);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(SqliteFileTestFactory.DefaultBusyTimeoutSeconds));
            var updateDto = (i % 3) switch
            {
                0 => new TaskUpdate(Impact: $"Expanded blast radius {i}"),
                1 => new TaskUpdate(StoryPoints: 8),
                _ => new TaskUpdate(Plan: $"Revised plan {i}")
            };

            var approveTask = Task.Run(() => svc.ApprovePlanAsync(raceTaskId, "Reviewer", cts.Token), cts.Token);
            var updateTask = Task.Run(() => svc.UpdateAsync(raceTaskId, updateDto, "Author", cts.Token), cts.Token);

            var results = await Task.WhenAll(approveTask, updateTask);
            var approvedAt = results[0].PlanApprovedAt!.Value;
            var updateTime = results[1].UpdatedAt;

            await using var verifyDb = await f.CreateDbContextAsync();
            var final = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == raceTaskId);
            if (final.PlanApprovedAt.HasValue)
            {
                // Approve won second -> its timestamp must be >= the edit's UpdatedAt and >= PlanUpdatedAt.
                Assert.Equal(approvedAt, final.PlanApprovedAt.Value);
                Assert.True(final.PlanApprovedAt.Value >= updateTime,
                    $"Iteration {i}: stale approval {final.PlanApprovedAt:O} < update {updateTime:O}");
                Assert.True(final.PlanApprovedAt.Value >= final.PlanUpdatedAt!.Value);
            }
            else
            {
                // Update won second -> approval was cleanly invalidated.
                Assert.Null(final.PlanApprovedBy);
            }
        }
    }

    [Fact]
    public async Task Concurrent_ApprovePlan_Vs_UpdatePlanOrCriteria_MaintainsConsistentApprovalInvariant()
    {
        using var f = new SqliteFileTestFactory();
        var svc = new TaskService(f);

        for (var i = 0; i < 6; i++)
        {
            var (_, _, taskId) = await SeedTaskAsync(
                f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
                impact: "Impact", plan: $"Initial plan {i}", storyPoints: 5, criteriaCount: 1);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(SqliteFileTestFactory.DefaultBusyTimeoutSeconds));
            var approveTask = Task.Run(() => svc.ApprovePlanAsync(taskId, "Reviewer", cts.Token), cts.Token);
            var updateTask = Task.Run(() => svc.UpdateAsync(taskId, new TaskUpdate(Plan: $"Edited plan {i}"), "Author", cts.Token), cts.Token);

            await Task.WhenAll(approveTask, updateTask);

            await using var db = await f.CreateDbContextAsync();
            var final = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            if (final.PlanApprovedAt.HasValue)
            {
                Assert.True(final.PlanApprovedAt.Value >= final.PlanUpdatedAt!.Value,
                    $"Iteration {i}: stale PlanApprovedAt {final.PlanApprovedAt:O} < PlanUpdatedAt {final.PlanUpdatedAt:O}");
            }
            else
            {
                Assert.Equal($"Edited plan {i}", final.Plan);
            }
        }
    }

    [Fact]
    public async Task Concurrent_ApprovePlan_Vs_ClearPlanAndEditCriterion_NeverLeavesApprovedBlankPlan()
    {
        using var f = new SqliteFileTestFactory();
        var svc = new TaskService(f);

        for (var i = 0; i < 6; i++)
        {
            var (_, _, taskId) = await SeedTaskAsync(
                f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
                impact: "Impact", plan: $"Plan v{i}", storyPoints: 5, criteriaCount: 1);
            int acId;
            await using (var db = await f.CreateDbContextAsync())
                acId = await db.AcceptanceCriteria.Where(c => c.TaskItemId == taskId).Select(c => c.Id).SingleAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(SqliteFileTestFactory.DefaultBusyTimeoutSeconds));
            ValidationException? approveValidationEx = null;
            var approveTask = Task.Run(async () =>
            {
                try
                {
                    await svc.ApprovePlanAsync(taskId, "Reviewer", cts.Token);
                }
                catch (ValidationException ex)
                {
                    approveValidationEx = ex;
                }
            }, cts.Token);

            var mutateTask = Task.Run(() =>
                i % 2 == 0
                    ? (Task)svc.UpdateAsync(taskId, new TaskUpdate(ClearPlan: true), "Author", cts.Token)
                    : svc.UpdateAcceptanceCriterionAsync(taskId, acId, text: $"Edited AC {i}", actor: "Author", ct: cts.Token),
                cts.Token);

            await Task.WhenAll(approveTask, mutateTask);

            await using var verifyDb = await f.CreateDbContextAsync();
            var final = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            if (approveValidationEx is not null)
            {
                Assert.Null(final.Plan);
                Assert.Null(final.PlanApprovedAt);
                Assert.Null(final.PlanApprovedBy);
            }
            else if (i % 2 == 0)
            {
                Assert.Null(final.Plan);
                Assert.Null(final.PlanApprovedAt);
            }
            else
            {
                var ac = await verifyDb.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == acId);
                Assert.Equal($"Edited AC {i}", ac.Text);
                if (final.PlanApprovedAt.HasValue)
                    Assert.True(final.PlanApprovedAt.Value >= ac.UpdatedAt);
            }
        }
    }

    [Fact]
    public async Task Concurrent_GateStartTransition_Vs_DeleteCriterionOrClearStoryPoints_HasSingleWinnerAndZeroResidue()
    {
        using var f = new SqliteFileTestFactory();
        var svc = new TaskService(f);

        for (var i = 0; i < 6; i++)
        {
            var (_, _, taskId) = await SeedTaskAsync(
                f, ReadinessPolicy.Enforce, WorkStatus.Todo,
                impact: "Impact", plan: "Plan", storyPoints: 5, criteriaCount: 1);

            int acId;
            await using (var db = await f.CreateDbContextAsync())
                acId = await db.AcceptanceCriteria.Where(c => c.TaskItemId == taskId).Select(c => c.Id).SingleAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(SqliteFileTestFactory.DefaultBusyTimeoutSeconds));

            Exception? startEx = null;
            var startTask = Task.Run(async () =>
            {
                try
                {
                    await svc.AssignAsync(taskId, "worker", "worker", claim: true, startWork: true, cts.Token);
                }
                catch (DefinitionOfReadyNotMetException ex)
                {
                    startEx = ex;
                }
            }, cts.Token);

            var deleteAcTask = Task.Run(() =>
                i % 2 == 0
                    ? svc.DeleteAcceptanceCriterionAsync(taskId, acId, "editor", cts.Token)
                    : svc.UpdateAsync(taskId, new TaskUpdate(ClearStoryPoints: true), "editor", cts.Token), cts.Token);

            await Task.WhenAll(startTask, deleteAcTask);

            await using var verifyDb = await f.CreateDbContextAsync();
            var final = await verifyDb.Tasks.Include(t => t.AcceptanceCriteria).AsNoTracking().SingleAsync(t => t.Id == taskId);
            var comments = await verifyDb.TaskComments.Where(c => c.TaskItemId == taskId).AsNoTracking().ToListAsync();
            var events = await verifyDb.ActivityEvents.Where(e => e.EntityType == "Task" && e.EntityId == taskId).AsNoTracking().ToListAsync();

            if (startEx is not null)
            {
                Assert.Equal(WorkStatus.Todo, final.Status);
                Assert.Null(final.Assignee);
                Assert.Null(final.ClaimedBy);
                Assert.DoesNotContain(comments, c => c.Type is CommentType.StatusChange or CommentType.AssigneeChange or CommentType.Verification);
                Assert.DoesNotContain(events, e => e.EventType is "TaskStatusChanged" or "TaskStartOverridden" or "TaskClaimed");
            }
            else
            {
                Assert.Equal(WorkStatus.InProgress, final.Status);
                Assert.Equal("worker", final.Assignee);
                Assert.Single(events, e => e.EventType == "TaskStatusChanged");
            }
        }
    }

    [Fact]
    public async Task ChangeAudit_StartOverrideAndApprovePlan_DoNotEmitDuplicateTaskUpdatedEvents()
    {
        using var f = new SqliteTestFactory();
        var (_, _, overrideTaskId) = await SeedTaskAsync(f, ReadinessPolicy.Enforce, WorkStatus.Todo);
        var (_, _, approveTaskId) = await SeedTaskAsync(
            f, ReadinessPolicy.EnforceWithApproval, WorkStatus.Todo,
            impact: "Why", plan: "Step 1", storyPoints: 5, criteriaCount: 1);

        var svc = new TaskService(f);

        // 1. Start Override via ChangeStatusAsync
        await svc.ChangeStatusAsync(overrideTaskId, WorkStatus.InProgress, "alice", "Urgent incident");

        await using (var db = await f.CreateDbContextAsync())
        {
            var overrideEvents = await db.ActivityEvents
                .Where(e => e.EntityType == "Task" && e.EntityId == overrideTaskId)
                .OrderBy(e => e.Id)
                .ToListAsync();

            Assert.DoesNotContain(overrideEvents, e => e.EventType == "TaskUpdated");
            var statusChanged = Assert.Single(overrideEvents, e => e.EventType == "TaskStatusChanged");
            var startOverridden = Assert.Single(overrideEvents, e => e.EventType == "TaskStartOverridden");

            using var statusAfter = JsonDocument.Parse(statusChanged.AfterJson!);
            Assert.Equal("InProgress", statusAfter.RootElement.GetProperty("status").GetString());

            using var overrideAfter = JsonDocument.Parse(startOverridden.AfterJson!);
            Assert.Equal("Urgent incident", overrideAfter.RootElement.GetProperty("reason").GetString());
            Assert.Equal("Enforce", overrideAfter.RootElement.GetProperty("policy").GetString());
        }

        // 2. Plan Approval via ApprovePlanAsync
        await svc.ApprovePlanAsync(approveTaskId, "Joel Fuller");

        await using (var db = await f.CreateDbContextAsync())
        {
            var approveEvents = await db.ActivityEvents
                .Where(e => e.EntityType == "Task" && e.EntityId == approveTaskId)
                .OrderBy(e => e.Id)
                .ToListAsync();

            Assert.DoesNotContain(approveEvents, e => e.EventType == "TaskUpdated");
            var approvedEv = Assert.Single(approveEvents, e => e.EventType == "TaskPlanApproved");
            using var afterDoc = JsonDocument.Parse(approvedEv.AfterJson!);
            Assert.Equal("Joel Fuller", afterDoc.RootElement.GetProperty("planApprovedBy").GetString());
            Assert.NotEqual(JsonValueKind.Null, afterDoc.RootElement.GetProperty("planApprovedAt").ValueKind);
        }
    }
}
