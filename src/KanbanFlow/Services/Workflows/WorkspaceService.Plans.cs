using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Workflows;

public sealed partial class WorkspaceService
{
    public Task<MutationReceipt> SavePlanAsync(Guid id, int expected, TaskDraft[] drafts, string actor, string key, CancellationToken ct = default,
        IReadOnlyDictionary<int, string>? expectedTaskStates = null) =>
        ChangeAsync(id, expected, actor, "plan.save", key, new { drafts, expectedTaskStates }, async (db, request) =>
        {
            var brief = request.Briefs.MaxBy(b => b.Number) ?? throw Invalid("Save the improved brief before drafting tasks.");
            ValidatePlan(drafts);
            var repositoryIds = drafts.Where(d => d.RepositoryId is not null).Select(d => d.RepositoryId!.Value).Distinct().ToArray();
            if (await db.ProjectRepositories.CountAsync(r => repositoryIds.Contains(r.Id) && r.ProjectId == request.ProjectId, ct) != repositoryIds.Length)
                throw Invalid("Every repository must belong to this request's project.");
            if (request.WorkItems.Any(w => !drafts.Any(d => d.Id == w.DraftId)))
                throw Invalid("Published tasks must stay in the plan. Revise them or archive the request; task retirement needs a scope decision.");
            var baseline = new Dictionary<int, string>();
            if (request.WorkItems.Count > 0 && (expectedTaskStates is null
                || !request.WorkItems.Select(w => w.TaskItemId).ToHashSet().SetEquals(expectedTaskStates.Keys)))
                throw Invalid("Include taskBaselines from each current task's editToken when revising published work.");
            var taskSnapshot = await TaskSnapshot.LoadAsync(db, request.WorkItems.Select(w => w.TaskItemId), ct);
            foreach (var item in request.WorkItems)
            {
                var currentHash = taskSnapshot.PublicationHash(item.TaskItemId);
                if (expectedTaskStates![item.TaskItemId] != currentHash)
                    throw new WorkflowException("conflict", $"Task #{item.TaskItemId} changed on the board while this plan was being edited. Refresh, review its current details and combine your draft before saving.");
                baseline[item.TaskItemId] = currentHash;
            }
            request.Plans.Add(new PlanVersion { RequestId = id, Number = request.Plans.Count + 1, BriefRevisionId = brief.Id,
                DraftJson = JsonSerializer.Serialize(drafts), TaskBaselineJson = JsonSerializer.Serialize(baseline), CreatedAt = Now });
        }, ct);

    public Task<MutationReceipt> PublishPlanAsync(Guid id, int expected, Guid planId, string actor, string key, CancellationToken ct = default) =>
        ChangeAsync(id, expected, actor, "plan.publish", key, new { planId }, async (db, request) =>
        {
            var plan = request.Plans.SingleOrDefault(p => p.Id == planId) ?? throw Missing("Plan");
            if (plan.PublishedAt is not null) return;
            if (request.Plans.MaxBy(p => p.Number)!.Id != planId) throw Invalid("Publish the latest plan version.");
            if (request.Briefs.MaxBy(b => b.Number)!.Id != plan.BriefRevisionId) throw Invalid("The brief has changed. Save a new plan version before publishing.");
            if (request.Briefs.MaxBy(b => b.Number)!.IntentHash != IntentHash(request))
                throw Invalid("Review the latest clarifications and decisions, then save a new brief and plan before publishing.");
            if (request.ProjectId is null) throw Invalid("Attach this request to a project before publishing tasks.");
            var drafts = Drafts(plan);
            ValidatePlan(drafts);
            if (drafts.Length == 0) throw Invalid("Add at least one task before publishing.");
            var repositoryIds = drafts.Where(d => d.RepositoryId is not null).Select(d => d.RepositoryId!.Value).Distinct().ToArray();
            if (await db.ProjectRepositories.CountAsync(r => repositoryIds.Contains(r.Id) && r.ProjectId == request.ProjectId, ct) != repositoryIds.Length)
                throw Invalid("A draft repository no longer belongs to this request's project. Update the plan before publishing.");
            var baseline = JsonSerializer.Deserialize<Dictionary<int, string>>(plan.TaskBaselineJson)!;
            // A deleted prerequisite can keep its draft identity when publication creates a replacement board task.
            var mappedDraftIds = request.WorkItems.Select(item => item.DraftId).ToHashSet();
            var affectedTaskIds = request.WorkItems.Where(item =>
            {
                var draft = drafts.Single(d => d.Id == item.DraftId);
                return !SpecificationUnchanged(item, draft) || draft.Dependencies.Any(dependency => !mappedDraftIds.Contains(dependency));
            }).Select(item => item.TaskItemId).ToHashSet();
            var taskSnapshot = await TaskSnapshot.LoadAsync(db, affectedTaskIds, ct);
            foreach (var item in request.WorkItems)
            {
                if (item.Task.Feature.ProjectId != request.ProjectId) throw Invalid($"Task #{item.TaskItemId} moved to another project. Resolve its request mapping before publishing.");
                if (affectedTaskIds.Contains(item.TaskItemId) && (!baseline.TryGetValue(item.TaskItemId, out var savedHash)
                    || savedHash != taskSnapshot.PublicationHash(item.TaskItemId)))
                    throw new WorkflowException("conflict", $"Task #{item.TaskItemId} changed on the board after this plan was saved. Review its current fields and save a revised plan before publishing.");
            }
            await RequireNoActivePlanDependentsAsync(db, request, affectedTaskIds, ct);
            Feature? feature = request.FeatureId is int featureId ? await db.Features.FindAsync([featureId], ct) : null;
            feature ??= new Feature { Name = request.Title, ProjectId = request.ProjectId.Value, CreatedAt = Now, UpdatedAt = Now };
            if (feature.Id == 0) db.Features.Add(feature);
            await db.SaveChangesWithAuditAsync(actor, ct);
            request.FeatureId = feature.Id;
            var changed = new List<(PlannedTask Item, Guid[] RemovedDependencies, Guid[] AddedDependencies)>();
            for (var index = 0; index < drafts.Length; index++)
            {
                var draft = drafts[index];
                var hash = Hash(draft);
                var item = request.WorkItems.SingleOrDefault(w => w.DraftId == draft.Id);
                if (item is not null)
                {
                    if (!affectedTaskIds.Contains(item.TaskItemId)) { item.Task.SortOrder = index; continue; }
                    if (item.Task.Status == WorkStatus.InProgress) throw Invalid("Move active work out of In progress before adopting a changed specification or restoring a prerequisite.");
                    if (SpecificationUnchanged(item, draft))
                    {
                        // The draft is unchanged, but the replacement prerequisite invalidates prior work.
                        item.Task.SortOrder = index;
                        item.SpecificationVersion++;
                        await TaskService.ChangeStatusInContextAsync(db, item.TaskItemId, WorkStatus.Todo, actor, ct);
                        foreach (var criterion in item.Task.AcceptanceCriteria) { criterion.Completed = false; criterion.UpdatedAt = Now; }
                        changed.Add((item, [], draft.Dependencies.Where(dependency => !mappedDraftIds.Contains(dependency)).ToArray()));
                        continue;
                    }
                }

                // Compare the previously published specification with the revised draft. Board dependencies can change independently.
                TaskDraft? previousDraft = item is null ? null : JsonSerializer.Deserialize<TaskDraft>(item.SpecificationJson);
                Guid[] previousDependencies = previousDraft is null ? [] : previousDraft.Dependencies;
                var seedPlan = !string.IsNullOrWhiteSpace(draft.Plan)
                    ? draft.Plan
                    : (!string.IsNullOrWhiteSpace(draft.FileReferences) ? $"### Files & Scope\n{draft.FileReferences.Trim()}" : null);
                var previousSeedPlan = previousDraft is null
                    ? null
                    : (!string.IsNullOrWhiteSpace(previousDraft.Plan)
                        ? previousDraft.Plan
                        : (!string.IsNullOrWhiteSpace(previousDraft.FileReferences) ? $"### Files & Scope\n{previousDraft.FileReferences.Trim()}" : null));

                // Criterion plan references are board-owned: each one moves to the recreated criterion
                // with the same text (in order, for repeated texts).
                var previousPlanReferences = new Dictionary<string, Queue<string?>>(StringComparer.Ordinal);
                if (item is null)
                {
                    var task = await TaskService.CreateInContextAsync(db,
                        new TaskCreate(
                            feature.Id,
                            draft.Title,
                            draft.Description,
                            WorkStatus.Todo,
                            draft.Priority,
                            draft.Assignee,
                            index,
                            StoryPoints: draft.StoryPoints,
                            Impact: draft.Impact,
                            Plan: seedPlan),
                        actor, ct);
                    item = new PlannedTask { RequestId = id, DraftId = draft.Id, Task = task, Plan = plan, SpecificationHash = hash, SpecificationJson = JsonSerializer.Serialize(draft) };
                    request.WorkItems.Add(item);
                }
                else
                {
                    item.SpecificationVersion++;
                    foreach (var criterion in item.Task.AcceptanceCriteria.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
                    {
                        var text = criterion.Text.Trim();
                        if (!previousPlanReferences.TryGetValue(text, out var references))
                            previousPlanReferences[text] = references = new Queue<string?>();
                        references.Enqueue(criterion.PlanReference);
                    }
                    db.AcceptanceCriteria.RemoveRange(item.Task.AcceptanceCriteria);
                    item.Task.AcceptanceCriteria.Clear();
                }
                item.Plan = plan;
                item.SpecificationHash = hash;
                item.SpecificationJson = JsonSerializer.Serialize(draft);

                // Impact, Plan and StoryPoints are board-owned once published; the draft only seeds them.
                // A revised draft replaces one only while the board still holds what the previous
                // publication wrote (or nothing), so edits made on the board survive a republish.
                var board = item.Task;
                var previousImpact = previousDraft is { Impact: { } draftImpact } && !string.IsNullOrWhiteSpace(draftImpact)
                    ? draftImpact.Trim()
                    : null;
                var applyImpact = previousDraft is null || board.Impact is null || board.Impact == previousImpact;
                var applyPlan = previousDraft is null || board.Plan is null || board.Plan == previousSeedPlan;
                var applyStoryPoints = previousDraft is null || board.StoryPoints is null || board.StoryPoints == previousDraft.StoryPoints;
                await TaskService.UpdateInContextAsync(db, item.Task.Id,
                    new TaskUpdate(
                        draft.Title,
                        draft.Description,
                        WorkStatus.Todo,
                        draft.Priority,
                        draft.Assignee,
                        index,
                        StoryPoints: applyStoryPoints ? draft.StoryPoints : null,
                        ClearStoryPoints: applyStoryPoints && previousDraft?.StoryPoints is not null && draft.StoryPoints is null,
                        Impact: applyImpact ? draft.Impact : null,
                        ClearImpact: applyImpact && previousDraft?.Impact is not null && draft.Impact is null,
                        Plan: applyPlan ? seedPlan : null,
                        ClearPlan: applyPlan && previousSeedPlan is not null && seedPlan is null),
                    actor, ct);
                item.Task.PlanApprovedBy = null;
                item.Task.PlanApprovedAt = null;
                item.Task.AcceptanceCriteria.AddRange(draft.Acceptance.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select((text, order) => new AcceptanceCriterion
                    {
                        Text = text,
                        SortOrder = order,
                        PlanReference = previousPlanReferences.TryGetValue(text, out var references) && references.Count > 0
                            ? references.Dequeue()
                            : null,
                        CreatedAt = Now,
                        UpdatedAt = Now
                    }));
                changed.Add((item, previousDependencies.Except(draft.Dependencies).ToArray(),
                    draft.Dependencies.Where(dependency => !previousDependencies.Contains(dependency) || !mappedDraftIds.Contains(dependency)).ToArray()));
            }
            await InvalidateDependentsAsync(db, request, changed.Select(change => change.Item.TaskItemId).Where(taskId => taskId != 0).ToHashSet(),
                actor, ct);
            // IDs become available here; the surrounding transaction still owns every write and receipt.
            await db.SaveChangesWithAuditAsync(actor, ct);
            if (changed.Any(change => change.RemovedDependencies.Length > 0 || change.AddedDependencies.Length > 0))
            {
                var taskIdsByDraft = request.WorkItems.ToDictionary(item => item.DraftId, item => item.TaskItemId);
                var resultingEdges = await db.TaskDependencies.Where(d => d.ProjectId == request.ProjectId)
                    .ToDictionaryAsync(d => (d.TaskItemId, d.DependsOnTaskItemId), ct);

                // Apply all removals before cycle checks. A deleted board task has no mapping or edges to remove.
                foreach (var (item, removedDependencies, _) in changed)
                {
                    foreach (var dependency in removedDependencies)
                    {
                        if (taskIdsByDraft.TryGetValue(dependency, out var blocker)
                            && resultingEdges.Remove((item.TaskItemId, blocker), out var edge))
                            db.TaskDependencies.Remove(edge);
                    }
                }

                foreach (var (item, _, addedDependencies) in changed)
                {
                    foreach (var dependency in addedDependencies)
                    {
                        var blocker = taskIdsByDraft[dependency];
                        var pair = (item.TaskItemId, blocker);
                        if (resultingEdges.ContainsKey(pair)) continue;
                        if (TaskDependencyService.WouldCreateCycle(item.TaskItemId, blocker, resultingEdges.Values))
                            throw Invalid("This plan conflicts with dependencies edited on the board and would create a cycle. Revise the plan.");
                        var edge = new TaskDependency { ProjectId = request.ProjectId.Value, TaskItemId = item.TaskItemId,
                            DependsOnTaskItemId = blocker, CreatedAt = Now };
                        resultingEdges.Add(pair, edge);
                        db.TaskDependencies.Add(edge);
                    }
                }
            }
            plan.PublishedAt = Now;
        }, ct);

    // Mappings published before TaskDraft gained Impact, Plan and StoryPoints stored a SpecificationHash over the
    // original nine members. While all three are unset that legacy hash still names the same specification, so an
    // upgrade alone never reads as a change that would reset completed tasks and their checks. Any value set is a
    // change, because only the full draft hash can match it.
    private static bool SpecificationUnchanged(PlannedTask item, TaskDraft draft) =>
        item.SpecificationHash == Hash(draft)
        || (draft is { Impact: null, Plan: null, StoryPoints: null }
            && item.SpecificationHash == Hash(new
            {
                draft.Id, draft.Title, draft.Description, draft.Acceptance, draft.RepositoryId, draft.FileReferences,
                draft.Priority, draft.Assignee, draft.Dependencies
            }));

    public static void ValidatePlan(TaskDraft[]? drafts)
    {
        if (drafts is null) throw Invalid("The task list is required.");
        if (drafts.Length > 100) throw Invalid("A plan supports up to 100 tasks.");
        if (drafts.Any(d => d is null || d.Id == Guid.Empty) || drafts.Select(d => d.Id).Distinct().Count() != drafts.Length)
            throw Invalid("Each task draft needs a distinct non-empty identity.");
        var lookup = drafts.ToDictionary(d => d.Id);
        foreach (var draft in drafts)
        {
            Required(draft.Title, "Task title", 200);
            Bounded(draft.Description, "Task description", 10000);
            Required(draft.Acceptance, "Task acceptance checks", 10000);
            Bounded(draft.FileReferences, "File references", 10000);
            Bounded(draft.Assignee, "Assignee", 200);
            if (draft.Impact is not null)
            {
                Bounded(draft.Impact.Trim(), "Task impact", TaskService.MaxImpactLength);
                if (draft.Impact.Contains('\0'))
                    throw Invalid($"Task impact must contain at most {TaskService.MaxImpactLength} characters and no null bytes.");
            }
            if (draft.Plan is not null && draft.Plan.Contains('\0'))
                throw Invalid("Task plan must not contain null bytes.");
            if (draft.StoryPoints is not null && (draft.StoryPoints < ProjectVelocityCalculator.MinStoryPoints || draft.StoryPoints > ProjectVelocityCalculator.MaxStoryPoints))
                throw Invalid($"StoryPoints must be between {ProjectVelocityCalculator.MinStoryPoints} and {ProjectVelocityCalculator.MaxStoryPoints}.");
            if (!Enum.IsDefined(draft.Priority)) throw Invalid("Select a valid priority.");
            RepositoryPaths.ValidateReferences(draft.FileReferences);
            if (draft.FileReferences.Length > 0 && draft.RepositoryId is null) throw Invalid("Select a repository for file references.");
            if (draft.Dependencies is null || draft.Dependencies.Distinct().Count() != draft.Dependencies.Length || draft.Dependencies.Any(d => d == draft.Id || !lookup.ContainsKey(d)))
                throw Invalid("Dependencies must identify other distinct tasks in this plan.");
        }
        var visited = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        bool Visit(Guid id)
        {
            if (active.Contains(id)) return false;
            if (!visited.Add(id)) return true;
            active.Add(id);
            foreach (var dependency in lookup[id].Dependencies) if (!Visit(dependency)) return false;
            active.Remove(id);
            return true;
        }
        if (drafts.Any(d => !Visit(d.Id))) throw Invalid("Task dependencies contain a cycle.");
    }
}
