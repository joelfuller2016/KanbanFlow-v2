using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>Shared in-process reads for the server-rendered board and the HTTP API.</summary>
internal static class ProjectWorkQueries
{
    internal static IQueryable<Project> Context(AppDbContext db, int projectId) =>
        db.Projects.Where(p => p.Id == projectId)
            .Include(p => p.Features).ThenInclude(f => f.Tasks)
            .Include(p => p.Requirements)
            .AsSplitQuery()
            .AsNoTracking();

    internal static async Task<(List<TaskItem> Tasks, List<TaskDependency> Dependencies)> LoadTasksAsync(
        AppDbContext db, int projectId, CancellationToken ct)
    {
        var tasks = await db.Tasks.Where(t => t.Feature.ProjectId == projectId)
            .Include(t => t.Feature)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .AsSplitQuery().AsNoTracking().ToListAsync(ct);

        // Do not filter by target id. Missing or out-of-scope targets must still block the task.
        var dependencies = await db.TaskDependencies.AsNoTracking()
            .Where(d => d.ProjectId == projectId).ToListAsync(ct);
        return (tasks, dependencies);
    }

    // Readiness measures the work description and prerequisites. The board also
    // requests availability, excluding work under review, underway or claimed.
    internal static IReadOnlyList<RankedTask> Rank(ReadinessPolicy policy,
        List<TaskItem> projectTasks, List<TaskDependency> dependencies, TimeSpan claimTtl,
        bool? ready, bool? estimated = null, bool? planApproved = null,
        string? actor = null, int? limit = null, bool availableOnly = false)
    {
        var openTasks = projectTasks.Where(t => t.Status != WorkStatus.Done
            && (!availableOnly || (t.Status == WorkStatus.Todo && string.IsNullOrWhiteSpace(t.ClaimedBy)))).ToList();
        if (ready.HasValue || estimated.HasValue || planApproved.HasValue)
        {
            var readinessById = TaskReadinessEvaluator.EvaluateProject(policy, projectTasks);
            openTasks = openTasks.Where(t =>
            {
                var r = readinessById.GetValueOrDefault(t.Id);
                if (ready.HasValue && (r?.IsReady ?? false) != ready.Value)
                    return false;
                if (estimated.HasValue && (t.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints) != estimated.Value)
                    return false;
                if (planApproved.HasValue && (r?.IsApproved ?? false) != planApproved.Value)
                    return false;
                return true;
            }).ToList();
        }
        var statusById = projectTasks.ToDictionary(t => t.Id, t => t.Status);
        var dependsOnByTask = dependencies.ToLookup(d => d.TaskItemId, d => d.DependsOnTaskItemId);

        return TaskRanking
            .RankNextTasks(openTasks, statusById, dependsOnByTask, actor, limit ?? 5, claimTtl: claimTtl, readinessPolicy: policy, allProjectTasks: projectTasks);
    }
}
