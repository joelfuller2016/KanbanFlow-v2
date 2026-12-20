using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class TaskReadinessEvaluatorTests
{
    [Fact]
    public async Task CreateAsync_OmittedStoryPoints_PersistsNull_WhileVelocityUsesBaseline3()
    {
        using var f = new SqliteTestFactory();
        int projectId, featureId;
        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project { Name = "Effort Visibility" };
            var feature = new Feature { Name = "Phase 1", Project = project };
            db.Add(feature);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
        }

        var svc = new TaskService(f);
        var unestimated = await svc.CreateAsync(new TaskCreate(featureId, "Unestimated leaf"), "tester");
        var sized = await svc.CreateAsync(new TaskCreate(featureId, "Sized leaf", StoryPoints: 5), "tester");

        Assert.Null(unestimated.StoryPoints);
        Assert.Equal(5, sized.StoryPoints);

        await using var verifyDb = await f.CreateDbContextAsync();
        var reloaded = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == unestimated.Id);
        Assert.Null(reloaded.StoryPoints);

        var loadedProject = await verifyDb.Projects
            .Include(p => p.Features).ThenInclude(fe => fe.Tasks)
            .AsNoTracking()
            .SingleAsync(p => p.Id == projectId);
        var velocity = ProjectVelocityCalculator.Calculate(loadedProject, loadedProject.Features, null, new DateOnly(2026, 12, 17));
        Assert.Equal(8, velocity.TotalPoints); // 3 (baseline) + 5 (explicit)
        Assert.True(velocity.ByTaskId[unestimated.Id].UsesDefaultBaseline);
        Assert.False(velocity.ByTaskId[sized.Id].UsesDefaultBaseline);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(1001)]
    public async Task CreateAndUpdate_InvalidStoryPoints_ThrowsValidationException(int badPoints)
    {
        using var f = new SqliteTestFactory();
        int featureId;
        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project { Name = "Validation" };
            var feature = new Feature { Name = "F", Project = project };
            db.Add(feature);
            await db.SaveChangesAsync();
            featureId = feature.Id;
        }

        var svc = new TaskService(f);
        await Assert.ThrowsAsync<ValidationException>(
            () => svc.CreateAsync(new TaskCreate(featureId, "Bad", StoryPoints: badPoints), "tester"));

        var valid = await svc.CreateAsync(new TaskCreate(featureId, "Good", StoryPoints: 3), "tester");
        await Assert.ThrowsAsync<ValidationException>(
            () => svc.UpdateAsync(valid.Id, new TaskUpdate(StoryPoints: badPoints), "tester"));
    }

    [Fact]
    public void LeafTask_RequiresOwnStoryPoints_AndAllFourChecks()
    {
        var task = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Leaf",
            Impact = "Cuts latency by 40% for API callers.",
            Plan = "1. Add cache (AC-1)",
            StoryPoints = null,
            AcceptanceCriteria =
            [
                new AcceptanceCriterion { Id = 10, TaskItemId = 1, Text = "P95 < 100ms", SortOrder = 0 }
            ]
        };

        var unestimated = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Enforce);
        Assert.False(unestimated.IsReady);
        Assert.Equal(["effort"], unestimated.Missing);
        Assert.Equal(1, unestimated.UnmetCount);

        task.StoryPoints = 3;
        var ready = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Enforce);
        Assert.True(ready.IsReady);
        Assert.Empty(ready.Missing);
        Assert.Equal(0, ready.UnmetCount);
    }

    [Fact]
    public void ParentTask_EffortPasses_WhenOwnPointsSet_OrAllChildrenEstimated()
    {
        var parent = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Parent",
            Impact = "Why",
            Plan = "How",
            StoryPoints = null,
            AcceptanceCriteria = [new AcceptanceCriterion { Id = 1, TaskItemId = 1, Text = "Done", SortOrder = 0 }]
        };
        var child1 = new TaskItem { Id = 2, FeatureId = 1, ParentTaskId = 1, Name = "C1", StoryPoints = 3 };
        var child2 = new TaskItem { Id = 3, FeatureId = 1, ParentTaskId = 1, Name = "C2", StoryPoints = null };
        var graph = new[] { parent, child1, child2 };

        var partialChildren = TaskReadinessEvaluator.Evaluate(parent, ReadinessPolicy.Enforce, graph);
        Assert.False(partialChildren.IsReady);
        Assert.Contains("effort", partialChildren.Missing);

        child2.StoryPoints = 5;
        var allChildrenSized = TaskReadinessEvaluator.Evaluate(parent, ReadinessPolicy.Enforce, graph);
        Assert.True(allChildrenSized.IsReady);
        Assert.Empty(allChildrenSized.Missing);

        child2.StoryPoints = null;
        parent.StoryPoints = 8;
        var explicitParentPoints = TaskReadinessEvaluator.Evaluate(parent, ReadinessPolicy.Enforce, graph);
        Assert.True(explicitParentPoints.IsReady);
    }

    [Fact]
    public void Subtask_InheritsImpactPlanAndApproval_RequiresOwnEffortAndCriteria()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var parent = new TaskItem
        {
            Id = 10,
            FeatureId = 1,
            Name = "Parent",
            Impact = "Parent impact",
            Plan = "Parent plan",
            PlanUpdatedAt = now.AddMinutes(-10),
            PlanApprovedBy = "Joel Fuller",
            PlanApprovedAt = now,
            StoryPoints = 8,
            AcceptanceCriteria = [new AcceptanceCriterion { Id = 1, TaskItemId = 10, Text = "Parent AC", SortOrder = 0 }]
        };
        var subtaskMissingOwn = new TaskItem
        {
            Id = 11,
            FeatureId = 1,
            ParentTaskId = 10,
            Name = "Subtask",
            Impact = null,
            Plan = null,
            StoryPoints = null
        };

        var result = TaskReadinessEvaluator.Evaluate(subtaskMissingOwn, ReadinessPolicy.EnforceWithApproval, [parent, subtaskMissingOwn]);
        Assert.False(result.IsReady);
        Assert.Equal(["effort", "acceptance_criteria"], result.Missing);
        Assert.True(result.IsApproved);
        Assert.False(result.NeedsApproval);
        Assert.True(result.Checks.Single(c => c.Key == "impact").InheritedFromParent);
        Assert.True(result.Checks.Single(c => c.Key == "plan").InheritedFromParent);
        Assert.True(result.Checks.Single(c => c.Key == "plan_approval").InheritedFromParent);

        subtaskMissingOwn.StoryPoints = 3;
        subtaskMissingOwn.AcceptanceCriteria.Add(new AcceptanceCriterion { Id = 2, TaskItemId = 11, Text = "Own AC", SortOrder = 0 });
        var ready = TaskReadinessEvaluator.Evaluate(subtaskMissingOwn, ReadinessPolicy.EnforceWithApproval, [parent, subtaskMissingOwn]);
        Assert.True(ready.IsReady);
        Assert.Empty(ready.Missing);
    }

    [Theory]
    [InlineData(ReadinessPolicy.Off)]
    [InlineData(ReadinessPolicy.Enforce)]
    [InlineData(ReadinessPolicy.EnforceWithApproval)]
    public void EvaluateInGraph_MatchesPerTaskEvaluation_ForEveryTaskOfTheProject(ReadinessPolicy policy)
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        // Query rows: full instances that carry their own criteria, as the task queries load them.
        TaskItem Row(int id, int? parentId, string? impact = null, string? plan = null, int? points = null, bool approved = false, int criteria = 0) => new()
        {
            Id = id,
            FeatureId = 1,
            ParentTaskId = parentId,
            Name = $"T{id}",
            Impact = impact,
            Plan = plan,
            PlanUpdatedAt = plan is null ? null : now.AddMinutes(-5),
            PlanApprovedBy = approved ? "Reviewer" : null,
            PlanApprovedAt = approved ? now : null,
            StoryPoints = points,
            AcceptanceCriteria = Enumerable.Range(1, criteria)
                .Select(i => new AcceptanceCriterion { Id = id * 10 + i, TaskItemId = id, Text = $"Check {i}", SortOrder = i })
                .ToList()
        };
        TaskItem[] rows =
        [
            Row(1, null, impact: "Root impact", plan: "Root plan", approved: true, criteria: 2),
            Row(2, 1, points: 3, criteria: 1),     // inherits impact, plan and approval
            Row(3, 1, criteria: 1),                // effort rolls up from its children
            Row(4, 3, points: 5),
            Row(5, 3, plan: "Own plan", points: 8, criteria: 1),
            Row(6, 5, criteria: 1),                // unsized leaf under a sized parent
            Row(7, 8, points: 3), Row(8, 7)        // corrupt parent cycle
        ];
        // Hierarchy rows: the lighter per-project projection (no criteria), loaded separately.
        var hierarchy = rows.Select(t => new TaskItem
        {
            Id = t.Id, FeatureId = t.FeatureId, ParentTaskId = t.ParentTaskId, Name = t.Name, Impact = t.Impact, Plan = t.Plan,
            PlanUpdatedAt = t.PlanUpdatedAt, PlanApprovedBy = t.PlanApprovedBy, PlanApprovedAt = t.PlanApprovedAt,
            StoryPoints = t.StoryPoints, Status = t.Status
        }).ToList();

        var graph = TaskReadinessEvaluator.IndexProject(hierarchy);
        Assert.NotNull(graph);
        var expected = rows.Select(t => TaskReadinessEvaluator.Evaluate(t, policy, hierarchy)).ToList();
        var actual = rows.Select(t => TaskReadinessEvaluator.EvaluateInGraph(t, policy, graph)).ToList();
        Assert.Equal(expected.Select(r => JsonSerializer.Serialize(r)), actual.Select(r => JsonSerializer.Serialize(r)));

        // The fixture reaches the graph-dependent paths, so the equality above is not vacuous.
        Assert.Contains(expected, r => r.IsReady);
        Assert.Contains(expected, r => !r.IsReady);
        Assert.True(expected[1].Checks.Single(c => c.Key == "impact").InheritedFromParent);
        Assert.Equal("Effort rolled up from sized child tasks.", expected[2].Checks.Single(c => c.Key == "effort").Detail);

        // Without a hierarchy both fall back to the task's navigation properties.
        Assert.Null(TaskReadinessEvaluator.IndexProject([]));
        Assert.Null(TaskReadinessEvaluator.IndexProject(null));
        Assert.Equal(JsonSerializer.Serialize(TaskReadinessEvaluator.Evaluate(rows[1], policy)),
            JsonSerializer.Serialize(TaskReadinessEvaluator.EvaluateInGraph(rows[1], policy, null)));
    }

    [Fact]
    public void EvaluatePlanDrift_IgnoresOverrideAuditRecords_ButCountsOtherVerificationComments()
    {
        var planUpdatedAt = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var task = new TaskItem { Id = 1, FeatureId = 1, Name = "T", Plan = "1. Do it (AC-1)", PlanUpdatedAt = planUpdatedAt };
        TaskComment Verification(string text) => new()
        {
            TaskItemId = 1, Text = text, Type = CommentType.Verification, CreatedAt = planUpdatedAt.AddHours(-1)
        };
        TaskComment[] overrides =
        [
            Verification("[Readiness Override] Started work despite unmet readiness (plan): Production hotfix"),
            Verification("Definition of Done overridden: Shipped behind a flag\n\nUnmet acceptance criteria (1):\n- AC-1")
        ];

        var withOverridesOnly = TaskReadinessEvaluator.EvaluatePlanDrift(task, [], overrides);
        Assert.False(withOverridesOnly.VerificationBeforePlanUpdate);
        Assert.False(withOverridesOnly.IsStale);

        var withEvidence = TaskReadinessEvaluator.EvaluatePlanDrift(task, [], [.. overrides, Verification("Ran the smoke suite: green")]);
        Assert.True(withEvidence.VerificationBeforePlanUpdate);
        Assert.True(withEvidence.IsStale);
    }

    [Fact]
    public void CorruptParentCycle_TerminatesSafelyWithoutStackOverflow()
    {
        var a = new TaskItem { Id = 100, FeatureId = 1, ParentTaskId = 101, Name = "A" };
        var b = new TaskItem { Id = 101, FeatureId = 1, ParentTaskId = 100, Name = "B" };

        var resA = TaskReadinessEvaluator.Evaluate(a, ReadinessPolicy.Enforce, [a, b]);
        Assert.False(resA.IsReady);
        Assert.Equal(4, resA.UnmetCount);
    }

    [Fact]
    public void NumberCriteria_AndParsePlanCriterionRefs_HandleOrderingAndInvalidCodes()
    {
        var criteria = new[]
        {
            new AcceptanceCriterion { Id = 20, Text = "Second", SortOrder = 2 },
            new AcceptanceCriterion { Id = 10, Text = "First", SortOrder = 1 },
            new AcceptanceCriterion { Id = 15, Text = "Tie-break lower id", SortOrder = 2 }
        };

        var numbered = TaskReadinessEvaluator.NumberCriteria(criteria);
        Assert.Equal(["AC-1", "AC-2", "AC-3"], numbered.Select(n => n.Code).ToArray());
        Assert.Equal([10, 15, 20], numbered.Select(n => n.Criterion.Id).ToArray());

        var (refs, invalid) = TaskReadinessEvaluator.ParsePlanCriterionRefs(
            "Step 1 covers ac-1 and AC-2; Step 2 breaks AC-0 and AC-9.", criteria.Length);
        Assert.Equal(["AC-1", "AC-2", "AC-0", "AC-9"], refs);
        Assert.Equal(["AC-0", "AC-9"], invalid);
    }

    [Fact]
    public void EvaluatePlanDrift_FlagsStaleCompletedCriteria_AndVerificationBeforePlanUpdate_WithoutFalsePositives()
    {
        var t0 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var ac1 = new AcceptanceCriterion { Id = 1, TaskItemId = 1, Text = "AC one", Completed = false, SortOrder = 0, CreatedAt = t0, UpdatedAt = t0 };
        var ac2 = new AcceptanceCriterion { Id = 2, TaskItemId = 1, Text = "AC two", Completed = false, SortOrder = 1, CreatedAt = t0, UpdatedAt = t0 };
        var task = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Drift test",
            Impact = "High",
            Plan = "Cover AC-1 and AC-2",
            PlanUpdatedAt = t0.AddMinutes(5),
            StoryPoints = 3,
            AcceptanceCriteria = [ac1, ac2]
        };

        // Initial authoring with uncompleted criteria must NOT report false-positive drift.
        var initial = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Warn);
        Assert.False(initial.PlanDrift.IsStale);
        Assert.Empty(initial.PlanDrift.StaleCompletedCriterionIds);
        Assert.False(initial.PlanDrift.VerificationBeforePlanUpdate);
        Assert.Empty(initial.PlanDrift.InvalidCriterionRefs);

        // Complete AC-1, log a verification comment, then edit ac2 later, then update Plan after both.
        ac1.Completed = true;
        ac1.UpdatedAt = t0.AddMinutes(10);
        task.Comments.Add(new TaskComment { Id = 9, TaskItemId = 1, Type = CommentType.Verification, Text = "Verified", CreatedAt = t0.AddMinutes(12) });
        ac2.UpdatedAt = t0.AddMinutes(30); // Later unrelated edit on AC-2 must NOT hide stale AC-1!
        task.Plan = "Revised plan covering AC-1, AC-2, and AC-5";
        task.PlanUpdatedAt = t0.AddMinutes(20);

        var drifted = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.Warn);
        Assert.True(drifted.PlanDrift.IsStale);
        Assert.Equal([1], drifted.PlanDrift.StaleCompletedCriterionIds);
        Assert.True(drifted.PlanDrift.VerificationBeforePlanUpdate);
        Assert.Equal(["AC-5"], drifted.PlanDrift.InvalidCriterionRefs);
    }

    [Fact]
    public void EnforceWithApproval_ChecksPlanApprovedAtAgainstPlanUpdatedAt()
    {
        var t0 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var task = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Approval test",
            Impact = "High",
            Plan = "Step 1",
            PlanUpdatedAt = t0,
            StoryPoints = 5,
            AcceptanceCriteria = [new AcceptanceCriterion { Id = 1, TaskItemId = 1, Text = "Works", SortOrder = 0 }]
        };

        var unapproved = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.EnforceWithApproval);
        Assert.False(unapproved.IsReady);
        Assert.False(unapproved.IsApproved);
        Assert.True(unapproved.NeedsApproval);
        Assert.Equal(["plan_approval"], unapproved.Missing);

        task.PlanApprovedBy = "Reviewer";
        task.PlanApprovedAt = t0.AddMinutes(1);
        var approved = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.EnforceWithApproval);
        Assert.True(approved.IsReady);
        Assert.True(approved.IsApproved);
        Assert.False(approved.NeedsApproval);
        Assert.Empty(approved.Missing);

        task.PlanUpdatedAt = t0.AddMinutes(2);
        var staleApproval = TaskReadinessEvaluator.Evaluate(task, ReadinessPolicy.EnforceWithApproval);
        Assert.False(staleApproval.IsReady);
        Assert.False(staleApproval.IsApproved);
        Assert.True(staleApproval.NeedsApproval);
        Assert.Equal(["plan_approval"], staleApproval.Missing);
    }
}
