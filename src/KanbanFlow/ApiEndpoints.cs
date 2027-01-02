using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow;

public static class ApiEndpoints
{
    /// <summary>Registers all API endpoint groups on <paramref name="app"/>.</summary>
    public static WebApplication MapApiEndpoints(this WebApplication app)
    {
        app.MapProjectEndpoints();
        app.MapProjectVelocityEndpoints();
        app.MapFeatureEndpoints();
        app.MapTaskEndpoints();
        app.MapDispatchEndpoints();
        app.MapFleetEndpoints();
        app.MapFleetQueueEndpoints();
        app.MapFleetHandoffEndpoints();
        app.MapOrchestratorDecisionEndpoints();
        app.MapExternalWorkItemEndpoints();
        app.MapTaskDependencyEndpoints();
        app.MapSubtaskEndpoints();
        app.MapAcceptanceCriterionEndpoints();
        app.MapRequirementEndpoints();
        app.MapTaskCommentEndpoints();
        app.MapActivityEndpoints();
        app.MapIdeaEndpoints();
        app.MapMemoryEndpoints();
        return app;
    }

    internal static void MapDispatchEndpoints(this WebApplication app)
    {
        // Dispatch is opt-in. A normal board claim or station placement cannot grant a start.
        app.MapPost("/api/projects/{projectId:int}/tasks/{taskId:int}/dispatch/{operation}", async (
            int projectId, int taskId, string operation, DispatchRequest request,
            [Microsoft.AspNetCore.Mvc.FromServices] IDbContextFactory<AppDbContext> factory,
            HttpContext http, CancellationToken ct) =>
        {
            var service = new TaskService(factory, http.RequestServices.GetService<ClaimTtlSetting>()?.Value);
            try
            {
                return Results.Ok(await service.DispatchAsync(projectId, taskId, operation, request, ct));
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (DispatchConflictException ex) { return Results.Conflict(new { message = ex.Message }); }
            catch (Services.ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });
    }

    // ── Project Endpoints ──────────────────────────────────────────────

    /// <summary>Registers project list, progress, next-task, active-claim, and detail endpoints.</summary>
    private static void MapProjectEndpoints(this WebApplication app)
    {
        // GET /api/projects — list all with feature/task counts, progress, next task,
        // last activity and active claims
        app.MapGet("/api/projects", async (string? company, int? organizationId, AppDbContext db, Services.ClaimTtlSetting claimTtlSetting, CancellationToken ct) =>
        {
            // #281: the summary is built by Services/ProjectSummaryService, which the Home page
            // also calls — so the list endpoint and the list PAGE cannot report different counts,
            // a different "next task", or different progress. It in turn delegates to the two
            // shared engines (ProjectProgressCalculator #125, TaskRanking #151/#188) rather than
            // deriving anything itself. The nine keys this endpoint already returned are unchanged
            // in name, type and order; everything new is appended.
            var summaries = await Services.ProjectSummaryService.LoadAsync(db, actor: null, ct, claimTtlSetting.Value);
            // KF-44: the projects of one organization. `company` still filters by its name.
            if (organizationId is int orgId)
                summaries = summaries.Where(s => s.OrganizationId == orgId).ToList();
            if (!string.IsNullOrWhiteSpace(company))
            {
                var target = company.Trim();
                summaries = summaries
                    .Where(s => string.Equals(s.Company?.Trim(), target, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            return Results.Ok(summaries);
        });

        // GET /api/projects/{id} — get one with features + task counts
        app.MapGet("/api/projects/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            // #157: project features + per-feature counts in SQL instead of loading every task.
            var project = await db.Projects
                .Where(p => p.Id == id)
                .AsNoTracking()
                .Select(p => new
                {
                    p.Id,
                    p.Name,
                    p.Description,
                    p.Goals,
                    p.Readme,
                    p.LocalDocsRootPath,
                    p.SystemMapStudioUrl,
                    p.SystemMapSlug,
                    p.SystemMapSourcePath,
                    p.Company,
                    p.OrganizationId,
                    OrganizationName = p.Organization != null ? p.Organization.Name : null,
                    p.RepositoryName,
                    p.RepositoryUrl,
                    p.SyncProvider,
                    p.SyncDirection,
                    p.SyncEnabled,
                    p.SyncIntervalHours,
                    p.SyncOrganization,
                    p.SyncProject,
                    p.SyncAssigneeFilter,
                    p.LastSyncedAtUtc,
                    p.LastSyncSummary,
                    p.LastSyncError,
                    p.TargetVelocityPointsPerDay,
                    p.IncludeWeekendsInForecast,
                    p.ExcludeUsHolidaysInForecast,
                    p.ReadinessPolicy,
                    CardTypes = CardTypeCatalog.Resolve(p.CardTypes),
                    p.CreatedAt,
                    p.UpdatedAt,
                    Features = p.Features.OrderBy(f => f.SortOrder).Select(f => new
                    {
                        f.Id,
                        f.ParentFeatureId,
                        f.Name,
                        f.Description,
                        f.SortOrder,
                        f.CreatedAt,
                        f.UpdatedAt,
                        TaskCount = f.Tasks.Count,
                        DoneCount = f.Tasks.Count(t => t.Status == WorkStatus.Done)
                    })
                })
                .FirstOrDefaultAsync(ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            // #125: derived progress comes from the single shared calculator, so this endpoint,
            // /context and every other surface report the SAME number for the same project.
            // Two narrow projections — three scalar columns per task, one per blocked task — so
            // the #157 fix still holds in spirit (no Feature→Task graph load, no tracked entities),
            // though this endpoint now reads O(tasks) rows rather than O(features) COUNT results.
            var progressTasks = await db.Tasks
                .Where(t => t.Feature.ProjectId == id)
                .AsNoTracking()
                .Select(t => new { t.Id, t.FeatureId, t.Status })
                .ToListAsync(ct);

            // A task is blocked when it depends on a task that is not yet Done — the same rule
            // /context applies per task, expressed here as one indexed query.
            var blockedTaskIds = await db.TaskDependencies
                .Where(d => d.ProjectId == id && d.DependsOnTaskItem.Status != WorkStatus.Done)
                .AsNoTracking()
                .Select(d => d.TaskItemId)
                .Distinct()
                .ToListAsync(ct);

            var progress = Services.ProjectProgressCalculator.Calculate(
                project.Features.Select(f => new Services.ProgressFeature(f.Id, f.ParentFeatureId)),
                progressTasks.Select(t => new Services.ProgressTask(t.Id, t.FeatureId, t.Status)),
                blockedTaskIds);

            return Results.Ok(new
            {
                project.Id,
                project.Name,
                project.Description,
                project.Goals,
                project.Readme,
                project.LocalDocsRootPath,
                project.SystemMapStudioUrl,
                project.SystemMapSlug,
                project.SystemMapSourcePath,
                project.Company,
                project.RepositoryName,
                project.RepositoryUrl,
                SyncProvider = project.SyncProvider.ToString(),
                SyncDirection = project.SyncDirection.ToString(),
                project.SyncEnabled,
                project.SyncIntervalHours,
                project.SyncOrganization,
                project.SyncProject,
                project.SyncAssigneeFilter,
                project.LastSyncedAtUtc,
                project.LastSyncSummary,
                project.LastSyncError,
                project.TargetVelocityPointsPerDay,
                project.IncludeWeekendsInForecast,
                project.ExcludeUsHolidaysInForecast,
                ReadinessPolicy = project.ReadinessPolicy.ToString(),
                project.CardTypes,
                project.CreatedAt,
                project.UpdatedAt,
                project.OrganizationId,
                project.OrganizationName,
                Progress = progress.Project,
                Features = project.Features.Select(f => new
                {
                    f.Id,
                    f.ParentFeatureId,
                    f.Name,
                    f.Description,
                    f.SortOrder,
                    f.CreatedAt,
                    f.UpdatedAt,
                    // taskCount/doneCount are this feature's OWN tasks; progress is the whole
                    // subtree (own + all descendant features'). They differ on a nested feature
                    // by design — consumers wanting the rollup must read progress.
                    f.TaskCount,
                    f.DoneCount,
                    Progress = progress.ForFeature(f.Id)
                })
            });
        });

        // GET /api/projects/{id}/context — full AI-readable project context bundle
        app.MapGet("/api/projects/{id:int}/context", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var project = await ProjectWorkQueries.Context(db, id)
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                        .ThenInclude(t => t.Subtasks)
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                        .ThenInclude(t => t.AcceptanceCriteria)
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                        .ThenInclude(t => t.Comments)
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                        .ThenInclude(t => t.ExternalLinks)
                .Include(p => p.Requirements)
                    .ThenInclude(r => r.Feature)
                .Include(p => p.Requirements)
                    .ThenInclude(r => r.TaskItem)
                .Include(p => p.TaskDependencies)
                .Include(p => p.Documents)
                .Include(p => p.Organization)
                .FirstOrDefaultAsync(ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var allTasks = project.Features
                .SelectMany(f => f.Tasks.Select(t => new { Task = t, Feature = f }))
                .OrderBy(x => x.Feature.SortOrder)
                    .ThenBy(x => x.Feature.Id)
                    .ThenBy(x => TaskOrdering.EffectiveRank(x.Task))
                    .ThenBy(x => x.Task.SortOrder)
                    .ThenBy(x => x.Task.Id)
                .ToList();

            object MapSubtaskContext(Subtask subtask, IReadOnlyCollection<Subtask> allSubtasks) => new
            {
                subtask.Id,
                subtask.ParentSubtaskId,
                subtask.Text,
                subtask.Completed,
                subtask.SortOrder,
                subtask.CreatedAt,
                Children = allSubtasks
                    .Where(s => s.ParentSubtaskId == subtask.Id)
                    .OrderBy(s => s.SortOrder)
                    .Select(child => MapSubtaskContext(child, allSubtasks))
            };

            var tasksById = allTasks.ToDictionary(x => x.Task.Id, x => x);
            var readinessByTaskId = Services.TaskReadinessEvaluator.EvaluateProject(
                project.ReadinessPolicy,
                allTasks.Select(x => x.Task).ToList());
            var dependenciesByBlockedTask = project.TaskDependencies.ToLookup(d => d.TaskItemId);
            var dependenciesByBlockingTask = project.TaskDependencies.ToLookup(d => d.DependsOnTaskItemId);

            // Single source for "is this dependency still open?" — the per-task IsBlocked flag and
            // the #125 progress.blocked counter both read THIS predicate, so the two halves of the
            // same payload can never disagree. Deliberately a predicate rather than a
            // list-returning helper: the two callers need different shapes, and only one of them
            // needs the list.
            bool IsOpenBlocker(TaskDependency dependency) =>
                !tasksById.TryGetValue(dependency.DependsOnTaskItemId, out var blocker) || blocker.Task.Status != WorkStatus.Done;

            // Existence only — no sort, no list allocation, for the progress pass that discards
            // everything except the boolean.
            bool HasOpenBlocker(int taskId) => dependenciesByBlockedTask[taskId].Any(IsOpenBlocker);

            object MapDependencyContext(TaskDependency dependency)
            {
                var blocked = tasksById.GetValueOrDefault(dependency.TaskItemId);
                var blocker = tasksById.GetValueOrDefault(dependency.DependsOnTaskItemId);

                return new
                {
                    dependency.Id,
                    dependency.ProjectId,
                    dependency.TaskItemId,
                    TaskName = blocked?.Task.Name,
                    TaskStatus = blocked?.Task.Status.ToString(),
                    dependency.DependsOnTaskItemId,
                    DependsOnTaskName = blocker?.Task.Name,
                    DependsOnTaskStatus = blocker?.Task.Status.ToString(),
                    BlockedTaskId = dependency.TaskItemId,
                    BlockedTaskName = blocked?.Task.Name,
                    BlockedTaskStatus = blocked?.Task.Status.ToString(),
                    BlockingTaskId = dependency.DependsOnTaskItemId,
                    BlockingTaskName = blocker?.Task.Name,
                    BlockingTaskStatus = blocker?.Task.Status.ToString(),
                    IsBlockingTaskDone = blocker?.Task.Status == WorkStatus.Done,
                    IsBlockingTaskUnfinished = blocker?.Task.Status != WorkStatus.Done,
                    Type = dependency.Type.ToString(),
                    dependency.CreatedAt
                };
            }

            object MapTaskContext(TaskItem task, Feature feature)
            {
                var dependencies = dependenciesByBlockedTask[task.Id]
                    .OrderBy(d => d.CreatedAt)
                    .ToList();
                var blocking = dependenciesByBlockingTask[task.Id]
                    .OrderBy(d => d.CreatedAt)
                    .ToList();
                // Filters the list built two lines up — already sourced from the same lookup and
                // already ordered by CreatedAt, so this neither re-queries nor re-sorts.
                var unfinishedBlockers = dependencies.Where(IsOpenBlocker).ToList();

                return new
                {
                    task.Id,
                    task.FeatureId,
                    task.ParentTaskId,
                    FeatureName = feature.Name,
                    task.Name,
                    task.ExecutiveSummary,
                    task.Description,
                    task.Impact,
                    task.Plan,
                    task.PlanUpdatedAt,
                    task.PlanApprovedBy,
                    task.PlanApprovedAt,
                    Status = task.Status.ToString(),
                    Priority = task.Priority.ToString(),
                    task.Assignee,
                    task.ClaimedBy,
                    task.ClaimedAt,
                    task.SortOrder,
                    task.CompletionOrder,
                    task.StoryPoints,
                    task.SystemMapViewSlug,
                    task.SystemMapNodeId,
                    task.CardType,
                    task.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                    task.PreferredCli,
                    task.RepositoryOverride,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.CompletedAt,
                    ExternalLinks = MapExternalWorkItemLinks(task.ExternalLinks),
                    IsBlocked = task.WorkerBlocked || unfinishedBlockers.Count > 0,
                    BlockedByUnfinishedTasks = unfinishedBlockers.Count > 0,
                    Dependencies = dependencies.Select(MapDependencyContext),
                    Blocks = blocking.Select(MapDependencyContext),
                    UnfinishedBlockers = unfinishedBlockers.Select(MapDependencyContext),
                    Subtasks = task.Subtasks
                    .Where(s => s.ParentSubtaskId == null)
                    .OrderBy(s => s.SortOrder)
                    .Select(subtask => MapSubtaskContext(subtask, task.Subtasks)),
                Readiness = TaskReadinessEvaluator.WithBlockers(readinessByTaskId.GetValueOrDefault(task.Id), unfinishedBlockers.Count > 0),
                AcceptanceCriteria = Services.TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria)
                    .Select(n => new
                    {
                        n.Criterion.Id,
                        n.Code,
                        n.Criterion.Text,
                        n.Criterion.Completed,
                        n.Criterion.SortOrder,
                        n.Criterion.PlanReference,
                        n.Criterion.CreatedAt,
                        n.Criterion.UpdatedAt
                    }),
                    Comments = task.Comments
                        .OrderBy(c => c.CreatedAt)
                        .Select(c => new
                        {
                            c.Id,
                            c.Text,
                            c.Author,
                            Type = c.Type.ToString(),
                            c.CreatedAt
                        })
                };
            }

            // #125: one server-side progress object, reused at project and feature level. The
            // blocked set is derived from the lookup this endpoint already built — no second query.
            var progress = Services.ProjectProgressCalculator.Calculate(
                project.Features.Select(f => new Services.ProgressFeature(f.Id, f.ParentFeatureId)),
                allTasks.Select(x => new Services.ProgressTask(x.Task.Id, x.Task.FeatureId, x.Task.Status)),
                allTasks.Where(x => HasOpenBlocker(x.Task.Id)).Select(x => x.Task.Id));

            object MapFeatureContext(Feature feature) => new
            {
                feature.Id,
                feature.ParentFeatureId,
                feature.Name,
                feature.Description,
                feature.SortOrder,
                feature.CreatedAt,
                feature.UpdatedAt,
                TaskCount = feature.Tasks.Count,
                DoneCount = feature.Tasks.Count(t => t.Status == WorkStatus.Done),
                Progress = progress.ForFeature(feature.Id),
                Tasks = feature.Tasks
                    .OrderBy(TaskOrdering.EffectiveRank)
                    .ThenBy(t => t.SortOrder)
                    .ThenBy(t => t.Id)
                    .Select(task => MapTaskContext(task, feature)),
                Children = project.Features
                    .Where(f => f.ParentFeatureId == feature.Id)
                    .OrderBy(f => f.SortOrder)
                    .Select(MapFeatureContext)
            };

            return Results.Ok(new
            {
                GeneratedAt = DateTime.UtcNow,
                Project = new
                {
                    project.Id,
                    project.Name,
                    project.Description,
                    project.Goals,
                    project.Readme,
                    project.LocalDocsRootPath,
                    project.SystemMapStudioUrl,
                    project.SystemMapSlug,
                    project.SystemMapSourcePath,
                    project.Company,
                    project.RepositoryName,
                    project.RepositoryUrl,
                    project.TargetVelocityPointsPerDay,
                    project.IncludeWeekendsInForecast,
                    project.ExcludeUsHolidaysInForecast,
                    ReadinessPolicy = project.ReadinessPolicy.ToString(),
                    CardTypes = CardTypeCatalog.Resolve(project.CardTypes),
                    project.CreatedAt,
                    project.UpdatedAt,
                    project.OrganizationId,
                    OrganizationName = project.Organization?.Name
                },
                Summary = new
                {
                    FeatureCount = project.Features.Count,
                    TaskCount = allTasks.Count,
                    RequirementCount = project.Requirements.Count,
                    ByStatus = Enum.GetValues<WorkStatus>()
                        .ToDictionary(status => status.ToString(), status => allTasks.Count(x => x.Task.Status == status)),
                    ByPriority = Enum.GetValues<TaskPriority>()
                        .ToDictionary(priority => priority.ToString(), priority => allTasks.Count(x => x.Task.Priority == priority))
                },
                Progress = progress.Project,
                Dependencies = project.TaskDependencies
                    .OrderBy(d => d.CreatedAt)
                    .Select(MapDependencyContext),
                Requirements = project.Requirements
                    .OrderBy(r => r.SortOrder)
                    .Select(r => new
                    {
                        r.Id,
                        r.Text,
                        r.Description,
                        Priority = r.Priority.ToString(),
                        Status = r.Status.ToString(),
                        r.FeatureId,
                        FeatureName = r.Feature?.Name,
                        r.TaskItemId,
                        TaskItemName = r.TaskItem?.Name,
                        r.SortOrder,
                        r.CreatedAt,
                        r.UpdatedAt
                    }),
                Features = project.Features
                    .Where(f => f.ParentFeatureId == null)
                    .OrderBy(f => f.SortOrder)
                    .Select(MapFeatureContext),
                Tasks = allTasks.Select(x => MapTaskContext(x.Task, x.Feature)),
                Documents = project.Documents
                    .OrderByDescending(d => d.IsPinned)
                    .ThenBy(d => d.SortOrder)
                    .ThenBy(d => d.Title)
                    .ThenBy(d => d.Id)
                    .Select(d => new
                    {
                        d.Id,
                        d.ParentDocumentId,
                        d.IsFolder,
                        d.Title,
                        d.Category,
                        d.IsPinned,
                        d.SortOrder,
                        d.UpdatedBy,
                        d.CreatedAt,
                        d.UpdatedAt
                    })
            });
        });

        // GET /api/projects/{id}/next-tasks — small ranked list of recommended next work
        app.MapGet("/api/projects/{id:int}/next-tasks", async (int id, int? limit, string? actor, bool? ready, bool? estimated, bool? planApproved, bool? available, AppDbContext db, Services.ClaimTtlSetting claimTtlSetting, CancellationToken ct) =>
        {
            var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var (projectTasks, dependencies) = await ProjectWorkQueries.LoadTasksAsync(db, id, ct);
            var tasksById = projectTasks.ToDictionary(t => t.Id);
            var dependenciesByBlockedTask = dependencies.ToLookup(d => d.TaskItemId);

            var blockedCandidates = projectTasks
                .Where(t => t.Status != WorkStatus.Done)
                .Select(task => new
                {
                    Task = task,
                    UnfinishedBlockers = dependenciesByBlockedTask[task.Id]
                        .Where(d => tasksById.TryGetValue(d.DependsOnTaskItemId, out var blocker) && blocker.Status != WorkStatus.Done)
                        .Select(d => tasksById[d.DependsOnTaskItemId])
                        .OrderBy(TaskOrdering.EffectiveRank)
                        .ThenBy(t => t.SortOrder)
                        .ThenBy(t => t.Id)
                        .ToList()
                })
                .Where(x => x.UnfinishedBlockers.Count > 0)
                .ToList();

            // Rank via the shared TaskRanking service (#151/#188) so this endpoint and the MCP
            // get_next_tasks tool can never drift: identical canonical order, actor de-prioritisation,
            // reason strings, and 1–50 limit clamp. We hand the ranker the open tasks, the
            // project-wide status map (to resolve blockers), and a depends-on lookup; it filters
            // blocked tasks and orders the rest. Only the result ORDER changes from the old inline
            // ranking (now actor-aware + deterministic by Id) — the response shape is unchanged.
            var recommendations = ProjectWorkQueries.Rank(project.ReadinessPolicy, projectTasks, dependencies,
                    claimTtlSetting.Value, ready, estimated, planApproved, actor, limit, availableOnly: available == true)
                .Select((ranked, index) => new
                {
                    Rank = index + 1,
                    ranked.Task.Id,
                    ranked.Task.FeatureId,
                    FeatureName = ranked.Task.Feature.Name,
                    ranked.Task.Name,
                    ranked.Task.ExecutiveSummary,
                    ranked.Task.Description,
                    Status = ranked.Task.Status.ToString(),
                    Priority = ranked.Task.Priority.ToString(),
                    ranked.Task.Assignee,
                    ranked.Task.ClaimedBy,
                    ranked.Task.ClaimedAt,
                    ranked.Task.StoryPoints,
                    ranked.Task.UpdatedAt,
                    ranked.IsBlocked,
                    BlockedByUnfinishedTasks = false,
                    ranked.Reason,
                    ranked.Readiness
                })
                .ToList();

            return Results.Ok(new
            {
                ProjectId = id,
                GeneratedAt = DateTime.UtcNow,
                Count = recommendations.Count,
                Recommendations = recommendations,
                BlockedTaskCount = blockedCandidates.Count,
                BlockedTasks = blockedCandidates.Select(x => new
                {
                    x.Task.Id,
                    x.Task.FeatureId,
                    FeatureName = x.Task.Feature.Name,
                    x.Task.Name,
                    x.Task.ExecutiveSummary,
                    Status = x.Task.Status.ToString(),
                    Priority = x.Task.Priority.ToString(),
                    IsBlocked = true,
                    BlockedByUnfinishedTasks = true,
                    UnfinishedBlockers = x.UnfinishedBlockers.Select(blocker => new
                    {
                        blocker.Id,
                        blocker.Name,
                        Status = blocker.Status.ToString(),
                        Priority = blocker.Priority.ToString(),
                        blocker.UpdatedAt
                    }),
                    Reason = BuildBlockedTaskReason(x.Task, x.UnfinishedBlockers)
                })
            });
        });

        // POST /api/projects — create
        app.MapPost("/api/projects", async (ProjectDto dto, IConfiguration config, AppDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            if (!TryParseSyncProvider(dto.SyncProvider, out var syncProvider, out var syncErr)
                || !TryParseSyncDirection(dto.SyncDirection, out var syncDirection, out syncErr))
            {
                return Results.UnprocessableEntity(new { message = syncErr });
            }

            if (!TryParseReadinessPolicy(dto.ReadinessPolicy, out var readinessPolicy, out var readinessErr))
                return Results.UnprocessableEntity(new { message = readinessErr });

            if (!CardTypeCatalog.TryNormalizeList(dto.CardTypes ?? [], out var cardTypes, out var cardTypesErr))
                return Results.UnprocessableEntity(new { message = cardTypesErr });

            if (dto.SyncIntervalHours is < 1 or > 168)
                return Results.UnprocessableEntity(new { message = "SyncIntervalHours must be between 1 and 168." });

            double? resolvedPostTv = null;
            if (dto.TargetVelocityPointsPerDay is { } postTv)
            {
                if (!double.IsFinite(postTv) || postTv <= 0 || postTv > 500)
                    return Results.UnprocessableEntity(new { message = "TargetVelocityPointsPerDay must be a finite positive number <= 500." });
                resolvedPostTv = Math.Round(postTv, 2, MidpointRounding.AwayFromZero);
                if (resolvedPostTv <= 0)
                    return Results.UnprocessableEntity(new { message = "TargetVelocityPointsPerDay must round to at least 0.01 SP/day." });
            }

            if (!TryNormalizeLocalDocsRootPath(dto.LocalDocsRootPath, config, out var resolvedDocsRoot, out var docsRootErr))
                return Results.UnprocessableEntity(new { message = docsRootErr });

            if (!Services.Exports.SystemMapSourceHelper.TryValidateProjectMapConfig(
                dto.SystemMapStudioUrl,
                dto.SystemMapSlug,
                dto.SystemMapSourcePath,
                config,
                out var resolvedStudioUrl,
                out var resolvedMapSlug,
                out var resolvedMapSourcePath,
                out var sysMapErr))
            {
                return Results.UnprocessableEntity(new { message = sysMapErr });
            }

            // KF-44: organizationId, organizationName or the older company choose the organization.
            if (!OrganizationService.TryCreateRequest(dto.OrganizationId, dto.OrganizationName, dto.Company, dto.ClearOrganization,
                    out var organizationRequest, out var organizationErr))
                return Results.UnprocessableEntity(new { message = organizationErr });

            if (!ProjectRepositoryHelper.TryNormalizeName(dto.RepositoryName, out var resolvedRepoName, out var repoNameErr))
                return Results.UnprocessableEntity(new { message = repoNameErr });

            if (!ProjectRepositoryHelper.TryNormalizeUrl(dto.RepositoryUrl, out var resolvedRepoUrl, out var repoUrlErr))
                return Results.UnprocessableEntity(new { message = repoUrlErr });

            var resolvedProvider = syncProvider ?? ProjectSyncProvider.None;
            var resolvedOrg = NormalizeOptionalString(dto.SyncOrganization);
            var resolvedSyncProject = NormalizeOptionalString(dto.SyncProject);
            if (resolvedProvider != ProjectSyncProvider.None && dto.SyncEnabled == true
                && (resolvedOrg is null || resolvedSyncProject is null))
            {
                return Results.UnprocessableEntity(new { message = "SyncOrganization and SyncProject are required when SyncEnabled is true." });
            }

            // One transaction, so a project that fails to save takes a new organization with it.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            OrganizationTarget organizationTarget;
            try
            {
                organizationTarget = await OrganizationService.ResolveAsync(db, organizationRequest, actor: null, ct);
            }
            catch (OrganizationNotFoundException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }

            var project = new Project
            {
                Name = dto.Name.Trim(),
                Description = dto.Description?.Trim(),
                Goals = dto.Goals?.Trim(),
                Readme = dto.Readme?.Trim(),
                LocalDocsRootPath = resolvedDocsRoot,
                SystemMapStudioUrl = resolvedStudioUrl,
                SystemMapSlug = resolvedMapSlug,
                SystemMapSourcePath = resolvedMapSourcePath,
                RepositoryName = resolvedRepoName,
                RepositoryUrl = resolvedRepoUrl,
                SyncProvider = resolvedProvider,
                SyncDirection = syncDirection ?? ProjectSyncDirection.LocalOnly,
                SyncEnabled = dto.SyncEnabled ?? false,
                SyncIntervalHours = dto.SyncIntervalHours ?? 24,
                SyncOrganization = resolvedOrg,
                SyncProject = resolvedSyncProject,
                SyncAssigneeFilter = NormalizeOptionalString(dto.SyncAssigneeFilter),
                TargetVelocityPointsPerDay = resolvedPostTv,
                IncludeWeekendsInForecast = dto.IncludeWeekendsInForecast ?? false,
                ExcludeUsHolidaysInForecast = dto.ExcludeUsHolidaysInForecast ?? true,
                ReadinessPolicy = readinessPolicy ?? ReadinessPolicy.Warn,
                CardTypes = cardTypes
            };
            OrganizationService.Apply(project, organizationTarget);

            db.Projects.Add(project);
            await db.SaveChangesWithAuditAsync(ct: ct);
            await transaction.CommitAsync(ct);

            return Results.Created($"/api/projects/{project.Id}", new
            {
                project.Id,
                project.Name,
                project.Description,
                project.Goals,
                project.Readme,
                project.LocalDocsRootPath,
                project.SystemMapStudioUrl,
                project.SystemMapSlug,
                project.SystemMapSourcePath,
                project.Company,
                project.RepositoryName,
                project.RepositoryUrl,
                SyncProvider = project.SyncProvider.ToString(),
                SyncDirection = project.SyncDirection.ToString(),
                project.SyncEnabled,
                project.SyncIntervalHours,
                project.SyncOrganization,
                project.SyncProject,
                project.SyncAssigneeFilter,
                project.LastSyncedAtUtc,
                project.LastSyncSummary,
                project.LastSyncError,
                project.TargetVelocityPointsPerDay,
                project.IncludeWeekendsInForecast,
                project.ExcludeUsHolidaysInForecast,
                ReadinessPolicy = project.ReadinessPolicy.ToString(),
                CardTypes = CardTypeCatalog.Resolve(project.CardTypes),
                project.CreatedAt,
                project.UpdatedAt,
                project.OrganizationId,
                OrganizationName = project.OrganizationId is null ? null : project.Company
            });
        });

        // PUT /api/projects/{id} — update
        app.MapPut("/api/projects/{id:int}", async (int id, ProjectDto dto, IConfiguration config, AppDbContext db, CancellationToken ct) =>
        {
            var project = await db.Projects.FindAsync([id], ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            if (dto.Name is not null && string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name cannot be blank." });

            if (!TryParseSyncProvider(dto.SyncProvider, out var parsedProvider, out var syncErr)
                || !TryParseSyncDirection(dto.SyncDirection, out var parsedDirection, out syncErr))
            {
                return Results.UnprocessableEntity(new { message = syncErr });
            }

            if (!TryParseReadinessPolicy(dto.ReadinessPolicy, out var parsedReadinessPolicy, out var readinessErr))
                return Results.UnprocessableEntity(new { message = readinessErr });

            if (!CardTypeCatalog.TryNormalizeList(dto.CardTypes ?? [], out var cardTypes, out var cardTypesErr))
                return Results.UnprocessableEntity(new { message = cardTypesErr });

            if (dto.SyncIntervalHours is < 1 or > 168)
                return Results.UnprocessableEntity(new { message = "SyncIntervalHours must be between 1 and 168." });

            double? resolvedPutTv = null;
            if (!dto.ClearTargetVelocity && dto.TargetVelocityPointsPerDay is { } putTv)
            {
                if (!double.IsFinite(putTv) || putTv <= 0 || putTv > 500)
                    return Results.UnprocessableEntity(new { message = "TargetVelocityPointsPerDay must be a finite positive number <= 500." });
                resolvedPutTv = Math.Round(putTv, 2, MidpointRounding.AwayFromZero);
                if (resolvedPutTv <= 0)
                    return Results.UnprocessableEntity(new { message = "TargetVelocityPointsPerDay must round to at least 0.01 SP/day." });
            }

            if (!TryNormalizeLocalDocsRootPath(dto.LocalDocsRootPath, config, out var resolvedDocsRoot, out var docsRootErr))
                return Results.UnprocessableEntity(new { message = docsRootErr });

            if (!Services.Exports.SystemMapSourceHelper.TryValidateProjectMapConfig(
                dto.SystemMapStudioUrl,
                dto.SystemMapSlug,
                dto.SystemMapSourcePath,
                config,
                out var resolvedStudioUrl,
                out var resolvedMapSlug,
                out var resolvedMapSourcePath,
                out var sysMapErr))
            {
                return Results.UnprocessableEntity(new { message = sysMapErr });
            }

            // KF-44: organizationId, organizationName or the older company choose the organization;
            // none of them sent keeps it.
            if (!OrganizationService.TryCreateRequest(dto.OrganizationId, dto.OrganizationName, dto.Company, dto.ClearOrganization,
                    out var organizationRequest, out var organizationErr))
                return Results.UnprocessableEntity(new { message = organizationErr });

            if (!ProjectRepositoryHelper.TryNormalizeName(dto.RepositoryName, out var resolvedRepoName, out var repoNameErr))
                return Results.UnprocessableEntity(new { message = repoNameErr });

            if (!ProjectRepositoryHelper.TryNormalizeUrl(dto.RepositoryUrl, out var resolvedRepoUrl, out var repoUrlErr))
                return Results.UnprocessableEntity(new { message = repoUrlErr });

            var nextProvider = parsedProvider ?? project.SyncProvider;
            var nextEnabled = dto.SyncEnabled ?? project.SyncEnabled;
            var nextOrg = dto.SyncOrganization is not null ? NormalizeOptionalString(dto.SyncOrganization) : project.SyncOrganization;
            var nextSyncProject = dto.SyncProject is not null ? NormalizeOptionalString(dto.SyncProject) : project.SyncProject;
            if (nextProvider != ProjectSyncProvider.None && nextEnabled && (nextOrg is null || nextSyncProject is null))
                return Results.UnprocessableEntity(new { message = "SyncOrganization and SyncProject are required when SyncEnabled is true." });

            // Partial update: only overwrite a field the caller actually sent. An omitted field arrives
            // as null and MUST be left untouched (otherwise an MCP rename that sends only `name` would
            // wipe the project's documentation — #203). An explicit empty/whitespace value clears the
            // column to null. UpdatedAt is bumped only when something actually changed (no-op PUTs don't
            // churn state). Mirrors TaskService.UpdateAsync's per-field guards.
            // The organization resolves first, before any field changes, so a new organization is
            // saved on its own; one transaction makes it commit or roll back with the project.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            OrganizationTarget organizationTarget;
            try
            {
                organizationTarget = await OrganizationService.ResolveAsync(db, organizationRequest, actor: null, ct);
            }
            catch (OrganizationNotFoundException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }

            var changed = false;
            if (dto.Name is not null)
            {
                var trimmedName = dto.Name.Trim();
                if (!string.Equals(project.Name, trimmedName, StringComparison.Ordinal)) { project.Name = trimmedName; changed = true; }
            }
            if (dto.Description is not null)
            {
                var next = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
                if (!string.Equals(project.Description, next, StringComparison.Ordinal)) { project.Description = next; changed = true; }
            }
            if (dto.Goals is not null)
            {
                var next = string.IsNullOrWhiteSpace(dto.Goals) ? null : dto.Goals.Trim();
                if (!string.Equals(project.Goals, next, StringComparison.Ordinal)) { project.Goals = next; changed = true; }
            }
            if (dto.Readme is not null)
            {
                var next = string.IsNullOrWhiteSpace(dto.Readme) ? null : dto.Readme.Trim();
                if (!string.Equals(project.Readme, next, StringComparison.Ordinal)) { project.Readme = next; changed = true; }
            }
            if (dto.LocalDocsRootPath is not null
                && !string.Equals(project.LocalDocsRootPath, resolvedDocsRoot, StringComparison.Ordinal))
            {
                project.LocalDocsRootPath = resolvedDocsRoot;
                changed = true;
            }
            if (dto.SystemMapStudioUrl is not null
                && !string.Equals(project.SystemMapStudioUrl, resolvedStudioUrl, StringComparison.Ordinal))
            {
                project.SystemMapStudioUrl = resolvedStudioUrl;
                changed = true;
            }
            if (dto.SystemMapSlug is not null
                && !string.Equals(project.SystemMapSlug, resolvedMapSlug, StringComparison.Ordinal))
            {
                project.SystemMapSlug = resolvedMapSlug;
                changed = true;
            }
            if (dto.SystemMapSourcePath is not null
                && !string.Equals(project.SystemMapSourcePath, resolvedMapSourcePath, StringComparison.Ordinal))
            {
                project.SystemMapSourcePath = resolvedMapSourcePath;
                changed = true;
            }
            if (OrganizationService.Apply(project, organizationTarget))
                changed = true;
            if (dto.RepositoryName is not null
                && !string.Equals(project.RepositoryName, resolvedRepoName, StringComparison.Ordinal))
            {
                project.RepositoryName = resolvedRepoName;
                changed = true;
            }
            if (dto.RepositoryUrl is not null
                && !string.Equals(project.RepositoryUrl, resolvedRepoUrl, StringComparison.Ordinal))
            {
                project.RepositoryUrl = resolvedRepoUrl;
                changed = true;
            }
            if (parsedProvider.HasValue && project.SyncProvider != parsedProvider.Value) { project.SyncProvider = parsedProvider.Value; changed = true; }
            if (parsedDirection.HasValue && project.SyncDirection != parsedDirection.Value) { project.SyncDirection = parsedDirection.Value; changed = true; }
            if (dto.SyncEnabled.HasValue && project.SyncEnabled != dto.SyncEnabled.Value) { project.SyncEnabled = dto.SyncEnabled.Value; changed = true; }
            if (dto.SyncIntervalHours.HasValue && project.SyncIntervalHours != dto.SyncIntervalHours.Value) { project.SyncIntervalHours = dto.SyncIntervalHours.Value; changed = true; }
            if (dto.SyncOrganization is not null && !string.Equals(project.SyncOrganization, nextOrg, StringComparison.Ordinal)) { project.SyncOrganization = nextOrg; changed = true; }
            if (dto.SyncProject is not null && !string.Equals(project.SyncProject, nextSyncProject, StringComparison.Ordinal)) { project.SyncProject = nextSyncProject; changed = true; }
            if (dto.SyncAssigneeFilter is not null)
            {
                var nextAssigneeFilter = NormalizeOptionalString(dto.SyncAssigneeFilter);
                if (!string.Equals(project.SyncAssigneeFilter, nextAssigneeFilter, StringComparison.Ordinal)) { project.SyncAssigneeFilter = nextAssigneeFilter; changed = true; }
            }
            if (dto.ClearTargetVelocity)
            {
                if (project.TargetVelocityPointsPerDay is not null)
                {
                    project.TargetVelocityPointsPerDay = null;
                    changed = true;
                }
            }
            else if (resolvedPutTv is { } nextTv && project.TargetVelocityPointsPerDay != nextTv)
            {
                project.TargetVelocityPointsPerDay = nextTv;
                changed = true;
            }
            if (dto.IncludeWeekendsInForecast is bool nextWk && project.IncludeWeekendsInForecast != nextWk)
            {
                project.IncludeWeekendsInForecast = nextWk;
                changed = true;
            }
            if (dto.ExcludeUsHolidaysInForecast is bool nextExHol && project.ExcludeUsHolidaysInForecast != nextExHol)
            {
                project.ExcludeUsHolidaysInForecast = nextExHol;
                changed = true;
            }
            if (parsedReadinessPolicy.HasValue && project.ReadinessPolicy != parsedReadinessPolicy.Value)
            {
                project.ReadinessPolicy = parsedReadinessPolicy.Value;
                changed = true;
            }
            if (dto.CardTypes is not null && !string.Equals(project.CardTypes, cardTypes, StringComparison.Ordinal))
            {
                project.CardTypes = cardTypes;
                changed = true;
            }
            if (changed) project.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesWithAuditAsync(ct: ct);
            await transaction.CommitAsync(ct);

            return Results.Ok(new
            {
                project.Id,
                project.Name,
                project.Description,
                project.Goals,
                project.Readme,
                project.LocalDocsRootPath,
                project.SystemMapStudioUrl,
                project.SystemMapSlug,
                project.SystemMapSourcePath,
                project.Company,
                project.RepositoryName,
                project.RepositoryUrl,
                SyncProvider = project.SyncProvider.ToString(),
                SyncDirection = project.SyncDirection.ToString(),
                project.SyncEnabled,
                project.SyncIntervalHours,
                project.SyncOrganization,
                project.SyncProject,
                project.SyncAssigneeFilter,
                project.LastSyncedAtUtc,
                project.LastSyncSummary,
                project.LastSyncError,
                project.TargetVelocityPointsPerDay,
                project.IncludeWeekendsInForecast,
                project.ExcludeUsHolidaysInForecast,
                ReadinessPolicy = project.ReadinessPolicy.ToString(),
                CardTypes = CardTypeCatalog.Resolve(project.CardTypes),
                project.CreatedAt,
                project.UpdatedAt,
                project.OrganizationId,
                OrganizationName = project.OrganizationId is null ? null : project.Company
            });
        });

        // POST /api/projects/{id}/sync — pull remote tracker items into local board (never pushes outbound)
        app.MapPost("/api/projects/{id:int}/sync", async (int id, HttpContext http, IProjectSyncService syncService, CancellationToken ct) =>
        {
            var actor = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim() is { Length: > 0 } h ? h : "api";
            try
            {
                var result = await syncService.SyncProjectAsync(id, actor, ct);
                return result.Succeeded
                    ? Results.Ok(result)
                    : Results.Json(result, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (ProjectNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // GET /api/attachments/{id} — serve stored task attachments (with HTTP range support for video)
        app.MapGet("/api/attachments/{id:int}", async (
            int id,
            bool? download,
            AppDbContext db,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ExternalSync.TaskAttachmentStorage attachmentStorage,
            CancellationToken ct) =>
        {
            var att = await db.TaskAttachments
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id, ct);

            if (att is null)
                return Results.NotFound(new { message = $"Attachment {id} not found." });

            if (Services.TaskResourceService.IsLinkAttachment(att))
            {
                if (!Services.ProjectRepositoryHelper.TryNormalizeUrl(att.SourceUrl, out var safeUrl, out _)
                    || string.IsNullOrEmpty(safeUrl))
                {
                    return Results.UnprocessableEntity(new { message = "Attachment link URL must be a valid http or https URL." });
                }

                return Results.Redirect(safeUrl);
            }

            if (!attachmentStorage.TryResolveExistingFile(att.RelativePath, out var fullPath))
                return Results.NotFound(new { message = $"Attachment file for {id} is missing from local storage." });

            var forceDownload = (download ?? false) || !Services.ExternalSync.TaskAttachmentStorage.IsSafeInlineContentType(att.ContentType);
            return Results.File(
                fullPath,
                contentType: att.ContentType,
                fileDownloadName: forceDownload ? att.FileName : null,
                enableRangeProcessing: true);
        });

        // GET /api/tasks/{taskId}/attachments — list locally synced attachments for a task
        app.MapGet("/api/tasks/{taskId:int}/attachments", async (int taskId, AppDbContext db, CancellationToken ct) =>
        {
            var exists = await db.Tasks.AsNoTracking().AnyAsync(t => t.Id == taskId, ct);
            if (!exists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var items = await db.TaskAttachments
                .AsNoTracking()
                .Where(a => a.TaskItemId == taskId)
                .OrderBy(a => a.IsInline)
                .ThenBy(a => a.Id)
                .Select(a => new
                {
                    a.Id,
                    a.TaskItemId,
                    a.ExternalAttachmentId,
                    a.FileName,
                    a.ContentType,
                    a.SizeBytes,
                    a.SourceUrl,
                    IsLink = a.ContentType == Services.TaskResourceService.LinkContentType && a.SourceUrl != "",
                    a.IsInline,
                    a.Comment,
                    a.CreatedAt,
                    Url = a.ContentType == Services.TaskResourceService.LinkContentType && a.SourceUrl != ""
                        ? a.SourceUrl
                        : $"/api/attachments/{a.Id}",
                    DownloadUrl = a.ContentType == Services.TaskResourceService.LinkContentType && a.SourceUrl != ""
                        ? (string?)null
                        : $"/api/attachments/{a.Id}?download=true"
                })
                .ToListAsync(ct);

            return Results.Ok(items);
        });

        // POST /api/tasks/{taskId}/links — attach a validated http(s) web link to any task or subtask folder
        app.MapPost("/api/tasks/{taskId:int}/links", async (
            int taskId,
            TaskLinkDto dto,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            try
            {
                var saved = await resourceSvc.AddLinkAsync(taskId, dto.Url, dto.Title, dto.Comment, dto.Actor, ct);
                return Results.Created($"/api/attachments/{saved.Id}", new
                {
                    saved.Id,
                    saved.TaskItemId,
                    saved.ExternalAttachmentId,
                    saved.FileName,
                    saved.ContentType,
                    saved.SizeBytes,
                    saved.SourceUrl,
                    IsLink = true,
                    saved.IsInline,
                    saved.Comment,
                    saved.CreatedAt,
                    Url = saved.SourceUrl,
                    DownloadUrl = (string?)null
                });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {taskId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // POST /api/tasks/{taskId}/attachments — upload a local file attachment onto any task or nested subtask
        app.MapPost("/api/tasks/{taskId:int}/attachments", async (
            int taskId,
            HttpRequest httpRequest,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            if (!httpRequest.HasFormContentType)
                return Results.UnprocessableEntity(new { message = "Multipart form-data with a 'file' field is required." });

            IFormCollection form;
            try
            {
                form = await httpRequest.ReadFormAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                return Results.BadRequest(new { message = "Malformed multipart form upload." });
            }
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
                return Results.UnprocessableEntity(new { message = "A non-empty file upload is required." });

            var comment = form["comment"].FirstOrDefault();
            var actor = form["actor"].FirstOrDefault();
            var isInline = false;
            var rawIsInline = form["isInline"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(rawIsInline))
            {
                var trimmedInline = rawIsInline.Trim();
                if (string.Equals(trimmedInline, "1", StringComparison.Ordinal))
                    isInline = true;
                else if (string.Equals(trimmedInline, "0", StringComparison.Ordinal))
                    isInline = false;
                else if (bool.TryParse(trimmedInline, out var parsedInline))
                    isInline = parsedInline;
                else
                    return Results.UnprocessableEntity(new { message = "isInline must be true or false." });
            }

            try
            {
                await using var stream = file.OpenReadStream();
                var saved = await resourceSvc.UploadAttachmentAsync(
                    taskId, file.FileName, file.ContentType, stream, comment, actor, isInline, ct);
                return Results.Created($"/api/attachments/{saved.Id}", MapTaskAttachmentResponse(saved));
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {taskId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        }).DisableAntiforgery();

        // DELETE /api/attachments/{id} — remove a task attachment record and its local binary
        app.MapDelete("/api/attachments/{id:int}", async (
            int id,
            string? actor,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            var deleted = await resourceSvc.DeleteAttachmentAsync(id, actor, ct);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { message = $"Attachment {id} not found." });
        });

        // PATCH /api/attachments/{id} — update attachment metadata (e.g. IsInline / Comment)
        app.MapPatch("/api/attachments/{id:int}", async (
            int id,
            UpdateAttachmentDto dto,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            var updated = await resourceSvc.UpdateAttachmentAsync(id, dto.IsInline, dto.Comment, dto.Actor, ct);
            return updated is null
                ? Results.NotFound(new { message = $"Attachment {id} not found." })
                : Results.Ok(MapTaskAttachmentResponse(updated));
        });

        // GET /api/tasks/{taskId}/documents — list wiki docs linked directly to this task
        app.MapGet("/api/tasks/{taskId:int}/documents", async (int taskId, AppDbContext db, CancellationToken ct) =>
        {
            var exists = await db.Tasks.AsNoTracking().AnyAsync(t => t.Id == taskId, ct);
            if (!exists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var docs = await db.TaskDocumentLinks
                .AsNoTracking()
                .Where(l => l.TaskItemId == taskId)
                .OrderByDescending(l => l.ProjectDocument.IsPinned)
                .ThenBy(l => l.ProjectDocument.SortOrder)
                .ThenBy(l => l.ProjectDocument.Title)
                .Select(l => new
                {
                    l.ProjectDocument.Id,
                    l.ProjectDocument.ProjectId,
                    l.ProjectDocument.Title,
                    l.ProjectDocument.Category,
                    l.ProjectDocument.IsFolder,
                    l.ProjectDocument.IsPinned,
                    l.ProjectDocument.UpdatedAt,
                    LinkedAt = l.CreatedAt
                })
                .ToListAsync(ct);

            return Results.Ok(docs);
        });

        // POST /api/tasks/{taskId}/documents — link an existing project doc or create & link a new one
        app.MapPost("/api/tasks/{taskId:int}/documents", async (
            int taskId,
            LinkTaskDocumentDto dto,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            try
            {
                if (dto.DocumentId is int docId && docId > 0)
                {
                    var link = await resourceSvc.LinkDocumentAsync(taskId, docId, dto.Actor, ct);
                    return Results.Ok(new { link.Id, link.TaskItemId, link.ProjectDocumentId, link.CreatedAt });
                }

                if (string.IsNullOrWhiteSpace(dto.Title))
                    return Results.UnprocessableEntity(new { message = "Either documentId or title is required." });

                var (doc, createdLink) = await resourceSvc.CreateAndLinkDocumentAsync(
                    taskId, dto.Title, dto.Category, dto.Content, dto.Actor, ct);
                return Results.Created($"/api/projects/{doc.ProjectId}/docs/{doc.Id}", new
                {
                    Document = new { doc.Id, doc.ProjectId, doc.Title, doc.Category, doc.CreatedAt, doc.UpdatedAt },
                    Link = new { createdLink.Id, createdLink.TaskItemId, createdLink.ProjectDocumentId, createdLink.CreatedAt }
                });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {taskId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // DELETE /api/tasks/{taskId}/documents/{docId} — unlink documentation from a task
        app.MapDelete("/api/tasks/{taskId:int}/documents/{docId:int}", async (
            int taskId,
            int docId,
            string? actor,
            [Microsoft.AspNetCore.Mvc.FromServices] Services.ITaskResourceService resourceSvc,
            CancellationToken ct) =>
        {
            var removed = await resourceSvc.UnlinkDocumentAsync(taskId, docId, actor, ct);
            return removed
                ? Results.NoContent()
                : Results.NotFound(new { message = $"Document link {docId} on task {taskId} not found." });
        });

        // GET /api/tasks/{taskId}/folder — Task-as-Folder tree with ancestor inherited attachments & docs
        app.MapGet("/api/tasks/{taskId:int}/folder", async (int taskId, AppDbContext db, CancellationToken ct) =>
        {
            var projectId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == taskId)
                .Select(t => (int?)t.Feature.ProjectId)
                .FirstOrDefaultAsync(ct);
            if (projectId is null)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var projectTasks = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Feature.ProjectId == projectId.Value)
                .Include(t => t.Attachments)
                .Include(t => t.DocumentLinks)
                    .ThenInclude(l => l.ProjectDocument)
                .AsSplitQuery()
                .ToListAsync(ct);

            var projectDocs = await db.ProjectDocuments
                .AsNoTracking()
                .Where(d => d.ProjectId == projectId.Value)
                .ToListAsync(ct);

            var snapshot = Services.TaskFolderHierarchy.Build(taskId, projectTasks, projectDocs);
            if (snapshot is null)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            object MapAttachment(TaskAttachment a)
            {
                var isLink = Services.TaskResourceService.IsLinkAttachment(a);
                return new
                {
                    a.Id,
                    a.TaskItemId,
                    a.FileName,
                    a.ContentType,
                    a.SizeBytes,
                    a.SourceUrl,
                    IsLink = isLink,
                    a.IsInline,
                    a.Comment,
                    a.CreatedAt,
                    Url = isLink ? a.SourceUrl : $"/api/attachments/{a.Id}",
                    DownloadUrl = isLink ? null : $"/api/attachments/{a.Id}?download=true"
                };
            }

            object MapDoc(ProjectDocument d) => new
            {
                d.Id,
                d.ProjectId,
                d.Title,
                d.Category,
                d.IsFolder,
                d.IsPinned,
                d.UpdatedAt
            };

            object MapNode(Services.TaskFolderNode n) => new
            {
                TaskId = n.Task.Id,
                n.Task.ParentTaskId,
                n.Task.FeatureId,
                n.Task.Name,
                Status = n.Task.Status.ToString(),
                Priority = n.Task.Priority.ToString(),
                n.TotalDescendants,
                n.CompletedDescendants,
                n.TotalAttachmentsInSubtree,
                n.TotalDocumentsInSubtree,
                Attachments = n.Attachments.Select(MapAttachment).ToList(),
                Documents = n.Documents.Select(MapDoc).ToList(),
                Children = n.Children.Select(MapNode).ToList()
            };

            return Results.Ok(new
            {
                Ancestors = snapshot.Ancestors.Select(a => new
                {
                    TaskId = a.Task.Id,
                    a.Task.Name,
                    Status = a.Task.Status.ToString(),
                    Attachments = a.Attachments.Select(MapAttachment).ToList(),
                    Documents = a.Documents.Select(MapDoc).ToList()
                }).ToList(),
                InheritedAttachments = snapshot.InheritedAttachments.Select(i => new
                {
                    i.SourceTaskId,
                    i.SourceTaskName,
                    Attachment = MapAttachment(i.Attachment)
                }).ToList(),
                InheritedDocuments = snapshot.InheritedDocuments.Select(i => new
                {
                    i.SourceTaskId,
                    i.SourceTaskName,
                    Document = MapDoc(i.Document)
                }).ToList(),
                CurrentFolder = MapNode(snapshot.CurrentFolder)
            });
        });

        // ── Project Documentation / Wiki Pages ──

        app.MapGet("/api/projects/{projectId:int}/docs", async (int projectId, AppDbContext db, CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var docs = await db.ProjectDocuments
                .AsNoTracking()
                .Where(d => d.ProjectId == projectId)
                .OrderByDescending(d => d.IsPinned)
                .ThenBy(d => d.SortOrder)
                .ThenBy(d => d.Title)
                .ThenBy(d => d.Id)
                .Select(d => new
                {
                    d.Id,
                    d.ProjectId,
                    d.ParentDocumentId,
                    d.IsFolder,
                    d.Title,
                    d.Category,
                    d.Content,
                    d.IsPinned,
                    d.SortOrder,
                    d.UpdatedBy,
                    d.CreatedAt,
                    d.UpdatedAt
                })
                .ToListAsync(ct);

            return Results.Ok(docs);
        });

        app.MapGet("/api/projects/{projectId:int}/docs/{docId:int}", async (int projectId, int docId, AppDbContext db, CancellationToken ct) =>
        {
            var doc = await db.ProjectDocuments
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == docId && d.ProjectId == projectId, ct);

            if (doc is null)
                return Results.NotFound(new { message = $"Document {docId} not found in project {projectId}." });

            return Results.Ok(new
            {
                doc.Id,
                doc.ProjectId,
                doc.ParentDocumentId,
                doc.IsFolder,
                doc.Title,
                doc.Category,
                doc.Content,
                doc.IsPinned,
                doc.SortOrder,
                doc.UpdatedBy,
                doc.CreatedAt,
                doc.UpdatedAt
            });
        });

        app.MapPost("/api/projects/{projectId:int}/docs", async (
            int projectId,
            CreateProjectDocumentDto dto,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Title))
                return Results.UnprocessableEntity(new { message = "Document title is required." });

            var title = dto.Title.Trim();
            if (title.Length > 200)
                return Results.UnprocessableEntity(new { message = "Document title must be at most 200 characters." });

            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var normalizedParentId = dto.ParentDocumentId is > 0 ? dto.ParentDocumentId : null;
            var parentError = await Services.ProjectGraphDeleter.ValidateParentDocumentAsync(
                db, projectId, docId: null, normalizedParentId, ct);
            if (parentError is not null)
                return Results.UnprocessableEntity(new { message = parentError });

            var maxSort = (await db.ProjectDocuments
                .Where(d => d.ProjectId == projectId)
                .Select(d => (int?)d.SortOrder)
                .MaxAsync(ct)) ?? 0;

            var actor = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim() is { Length: > 0 } h ? h : "api";
            var now = DateTime.UtcNow;
            var doc = new ProjectDocument
            {
                ProjectId = projectId,
                ParentDocumentId = normalizedParentId,
                IsFolder = dto.IsFolder ?? false,
                Title = title,
                Category = NormalizeOptionalString(dto.Category),
                Content = dto.Content ?? string.Empty,
                IsPinned = dto.IsPinned ?? false,
                SortOrder = dto.SortOrder ?? (maxSort + 1),
                UpdatedBy = actor,
                CreatedAt = now,
                UpdatedAt = now
            };

            db.ProjectDocuments.Add(doc);
            await db.SaveChangesWithAuditAsync(actor, ct);

            var payload = new
            {
                doc.Id,
                doc.ProjectId,
                doc.ParentDocumentId,
                doc.IsFolder,
                doc.Title,
                doc.Category,
                doc.Content,
                doc.IsPinned,
                doc.SortOrder,
                doc.UpdatedBy,
                doc.CreatedAt,
                doc.UpdatedAt
            };
            return Results.Created($"/api/projects/{projectId}/docs/{doc.Id}", payload);
        });

        app.MapPut("/api/projects/{projectId:int}/docs/{docId:int}", async (
            int projectId,
            int docId,
            UpdateProjectDocumentDto dto,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var doc = await db.ProjectDocuments.FirstOrDefaultAsync(d => d.Id == docId && d.ProjectId == projectId, ct);
            if (doc is null)
                return Results.NotFound(new { message = $"Document {docId} not found in project {projectId}." });

            if (dto.Title is not null)
            {
                if (string.IsNullOrWhiteSpace(dto.Title))
                    return Results.UnprocessableEntity(new { message = "Document title cannot be empty." });
                var trimmedTitle = dto.Title.Trim();
                if (trimmedTitle.Length > 200)
                    return Results.UnprocessableEntity(new { message = "Document title must be at most 200 characters." });
                doc.Title = trimmedTitle;
            }

            if (dto.ClearParent == true || dto.ParentDocumentId == 0)
            {
                doc.ParentDocumentId = null;
            }
            else if (dto.ParentDocumentId.HasValue)
            {
                var parentError = await Services.ProjectGraphDeleter.ValidateParentDocumentAsync(
                    db, projectId, doc.Id, dto.ParentDocumentId, ct);
                if (parentError is not null)
                    return Results.UnprocessableEntity(new { message = parentError });
                doc.ParentDocumentId = dto.ParentDocumentId.Value;
            }

            if (dto.IsFolder.HasValue)
                doc.IsFolder = dto.IsFolder.Value;

            if (dto.Category is not null)
                doc.Category = NormalizeOptionalString(dto.Category);

            if (dto.Content is not null)
                doc.Content = dto.Content;

            if (dto.IsPinned.HasValue)
                doc.IsPinned = dto.IsPinned.Value;

            if (dto.SortOrder.HasValue)
                doc.SortOrder = dto.SortOrder.Value;

            var actor = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim() is { Length: > 0 } h ? h : "api";
            doc.UpdatedBy = actor;
            doc.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesWithAuditAsync(actor, ct);

            return Results.Ok(new
            {
                doc.Id,
                doc.ProjectId,
                doc.ParentDocumentId,
                doc.IsFolder,
                doc.Title,
                doc.Category,
                doc.Content,
                doc.IsPinned,
                doc.SortOrder,
                doc.UpdatedBy,
                doc.CreatedAt,
                doc.UpdatedAt
            });
        });

        app.MapDelete("/api/projects/{projectId:int}/docs/{docId:int}", async (
            int projectId,
            int docId,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var removed = await Services.ProjectGraphDeleter.DeleteProjectDocumentSubtreeAsync(db, projectId, docId, ct);
            if (removed == 0)
                return Results.NotFound(new { message = $"Document {docId} not found in project {projectId}." });

            var actor = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim() is { Length: > 0 } h ? h : "api";
            await db.SaveChangesWithAuditAsync(actor, ct);
            return Results.NoContent();
        });

        // GET /api/projects/{projectId}/docs/assets — list uploaded managed documentation assets for a project
        app.MapGet("/api/projects/{projectId:int}/docs/assets", async (
            int projectId,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var managedAssets = http.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>();
            var assets = managedAssets is null ? [] : managedAssets.ListAssets(projectId);
            return Results.Ok(new
            {
                ProjectId = projectId,
                Items = assets.Select(a => MapProjectDocAssetResponse(projectId, a))
            });
        });

        // POST /api/projects/{projectId}/docs/assets — upload a managed documentation asset (multipart form-data)
        app.MapPost("/api/projects/{projectId:int}/docs/assets", async (
            int projectId,
            HttpRequest httpRequest,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var managedAssets = httpRequest.HttpContext.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>();
            if (managedAssets is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!httpRequest.HasFormContentType)
                return Results.UnprocessableEntity(new { message = "Multipart form-data with a 'file' field is required." });

            IFormCollection form;
            try
            {
                form = await httpRequest.ReadFormAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                return Results.BadRequest(new { message = "Malformed multipart form upload." });
            }

            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
                return Results.UnprocessableEntity(new { message = "A non-empty file upload is required." });

            var rawRelPath = form["relativePath"].FirstOrDefault();
            var targetRelPath = string.IsNullOrWhiteSpace(rawRelPath)
                ? Path.GetFileName(file.FileName?.Trim() ?? string.Empty)
                : rawRelPath.Trim();

            var actor = NormalizeDocAssetActor(
                form["actor"].FirstOrDefault() ?? httpRequest.Headers["X-KanbanFlow-Actor"].FirstOrDefault());

            try
            {
                await using var stream = file.OpenReadStream();
                var saved = await managedAssets.SaveAsync(projectId, targetRelPath, stream, ct);
                await RecordDocAssetAuditAsync(
                    db, projectId, actor, "ProjectDocAssetUploaded",
                    new { saved.RelativePath, saved.SizeBytes, saved.ContentType },
                    $"Uploaded project doc asset '{saved.RelativePath}'", ct);

                var payload = MapProjectDocAssetResponse(projectId, saved);
                return Results.Created(Services.ExternalSync.ProjectDocAssetStorage.BuildAssetUrl(projectId, saved.RelativePath), payload);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        }).DisableAntiforgery();

        // PUT /api/projects/{projectId}/docs/assets/{*relativePath} — upload or overwrite a managed asset at a fixed relative path
        app.MapPut("/api/projects/{projectId:int}/docs/assets/{*relativePath}", async (
            int projectId,
            string? relativePath,
            HttpRequest httpRequest,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (!Services.ExternalSync.ProjectDocAssetStorage.TryNormalizeRelativePath(relativePath, out var normalizedRel, out var pathError))
                return Results.BadRequest(new { message = pathError });

            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var managedAssets = httpRequest.HttpContext.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>();
            if (managedAssets is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            string? actorHeader = httpRequest.Headers["X-KanbanFlow-Actor"].FirstOrDefault();
            try
            {
                Services.ExternalSync.ProjectDocAssetInfo saved;
                string actor;

                if (httpRequest.HasFormContentType)
                {
                    IFormCollection form;
                    try
                    {
                        form = await httpRequest.ReadFormAsync(ct);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException && !ct.IsCancellationRequested)
                    {
                        return Results.BadRequest(new { message = "Malformed multipart form upload." });
                    }

                    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                    if (file is null || file.Length <= 0)
                        return Results.UnprocessableEntity(new { message = "A non-empty file upload is required." });

                    actor = NormalizeDocAssetActor(form["actor"].FirstOrDefault() ?? actorHeader);
                    await using var stream = file.OpenReadStream();
                    saved = await managedAssets.SaveAsync(projectId, normalizedRel, stream, ct);
                }
                else
                {
                    actor = NormalizeDocAssetActor(actorHeader);
                    saved = await managedAssets.SaveAsync(projectId, normalizedRel, httpRequest.Body, ct);
                }

                await RecordDocAssetAuditAsync(
                    db, projectId, actor, "ProjectDocAssetUploaded",
                    new { saved.RelativePath, saved.SizeBytes, saved.ContentType },
                    $"Uploaded project doc asset '{saved.RelativePath}'", ct);

                return Results.Ok(MapProjectDocAssetResponse(projectId, saved));
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        }).DisableAntiforgery();

        // DELETE /api/projects/{projectId}/docs/assets/{*relativePath} — delete a managed documentation asset
        app.MapDelete("/api/projects/{projectId:int}/docs/assets/{*relativePath}", async (
            int projectId,
            string? relativePath,
            string? actor,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (!Services.ExternalSync.ProjectDocAssetStorage.TryNormalizeRelativePath(relativePath, out var normalizedRel, out var pathError))
                return Results.BadRequest(new { message = pathError });

            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var managedAssets = http.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>();
            if (managedAssets is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!managedAssets.DeleteAsset(projectId, normalizedRel))
                return Results.NotFound(new { message = "Asset file not found." });

            var resolvedActor = NormalizeDocAssetActor(actor ?? http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault());
            await RecordDocAssetAuditAsync(
                db, projectId, resolvedActor, "ProjectDocAssetDeleted",
                new { RelativePath = normalizedRel },
                $"Deleted project doc asset '{normalizedRel}'", ct);

            return Results.NoContent();
        });

        // GET /api/projects/{projectId}/docs/assets/{*relativePath} — serve managed docs assets first, falling back to LocalDocsRootPath
        app.MapGet("/api/projects/{projectId:int}/docs/assets/{*relativePath}", async (
            int projectId,
            string? relativePath,
            HttpContext http,
            IConfiguration config,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (!Services.ExternalSync.ProjectDocAssetStorage.TryNormalizeRelativePath(relativePath, out var normalizedRel, out var pathError))
                return Results.BadRequest(new { message = pathError });

            var managedAssets = http.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>();
            if (managedAssets is not null
                && managedAssets.TryResolveExistingFile(projectId, normalizedRel, out var managedFullPath, out var managedContentType, out var managedDownloadOnly))
            {
                return BuildWikiAssetFileResult(http, managedFullPath, managedContentType, managedDownloadOnly);
            }

            var docsRoot = await db.Projects
                .AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => p.LocalDocsRootPath)
                .FirstOrDefaultAsync(ct);

            if (string.IsNullOrWhiteSpace(docsRoot) || !Directory.Exists(docsRoot))
                return Results.NotFound(new { message = "Local documentation assets root is not configured for this project." });

            if (!Services.ExternalSync.ProjectDocAssetStorage.TryResolveRealPath(docsRoot, out var realDocsRoot))
                return Results.NotFound(new { message = "Local documentation assets root could not be resolved." });

            var (hasAllowedRootConfig, allowedRoots) = Services.Exports.SystemMapSourceHelper.GetConfiguredAllowedDocsRoots(config);
            if (hasAllowedRootConfig && !allowedRoots.Any(r => Services.ExternalSync.ProjectDocAssetStorage.IsWithinDirectory(realDocsRoot, r, allowEqual: true)))
                return Results.NotFound(new { message = "Local documentation assets root is outside allowed directories." });

            var rootWithSep = Path.GetFullPath(docsRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            var osRelative = normalizedRel.Replace('/', Path.DirectorySeparatorChar);
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(rootWithSep, osRelative));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Results.BadRequest(new { message = "Invalid asset path." });
            }

            if (!Services.ExternalSync.ProjectDocAssetStorage.IsWithinDirectory(fullPath, docsRoot)
                || !File.Exists(fullPath))
                return Results.NotFound(new { message = "Asset file not found." });

            if (!Services.ExternalSync.ProjectDocAssetStorage.TryResolveRealPath(fullPath, out var realFilePath)
                || string.Equals(realFilePath, realDocsRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !Services.ExternalSync.ProjectDocAssetStorage.IsWithinDirectory(realFilePath, realDocsRoot)
                || !File.Exists(realFilePath))
                return Results.NotFound(new { message = "Asset file not found." });

            if (!Services.ExternalSync.ProjectDocAssetStorage.TryResolveAllowedContentType(realFilePath, out var contentType, out var downloadOnly))
                return Results.NotFound(new { message = "Asset file type is not permitted." });

            return BuildWikiAssetFileResult(http, realFilePath, contentType, downloadOnly);
        });

        // DELETE /api/projects/{id} — FK-safe, audited cascade delete.
        // Routes through ITaskService.DeleteProjectAsync so the leaf-first child cleanup
        // and the ProjectDeleted audit event are produced identically for REST and the
        // Blazor UI (#155). Mirrors the task-delete endpoint's exception mapping.
        app.MapDelete("/api/projects/{id:int}", async (int id, HttpContext http, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                await taskSvc.DeleteProjectAsync(id, actor: null, ct);
                http.RequestServices.GetService<Services.ExternalSync.ProjectDocAssetStorage>()?.DeleteProjectDirectoryIfExists(id);
                return Results.NoContent();
            }
            catch (Services.ProjectNotFoundException)
            {
                return Results.NotFound(new { message = $"Project {id} not found." });
            }
            catch (Services.ExternalWorkItemConflictException ex)
            {
                return MapExternalWorkItemConflict(ex);
            }
        });

        app.MapGet("/api/projects/{id:int}/export-plan/capabilities", async (
            int id,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var exportSvc = httpContext.RequestServices.GetRequiredService<Services.Exports.ProjectPlanExportService>();
            var caps = await exportSvc.GetCapabilitiesAsync(id, ct);
            return caps is null
                ? Results.NotFound(new { message = $"Project {id} not found." })
                : Results.Ok(caps);
        });

        // GET /api/system-map-studio/systems — discover systems from System Map Studio (?url= override)
        app.MapGet("/api/system-map-studio/systems", async (
            string? url,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(url)
                && !Services.Exports.SystemMapSourceHelper.TryNormalizeStudioUrl(url, out _, out var urlError))
            {
                return Results.UnprocessableEntity(new { message = urlError });
            }

            var mapLoader = httpContext.RequestServices.GetRequiredService<Services.Exports.SystemMapLoader>();
            var discovery = await mapLoader.DiscoverStudioSystemsAsync(url, ct);
            return Results.Ok(discovery);
        });

        app.MapGet("/api/projects/{id:int}/export-plan", async (
            int id,
            string? format,
            string? order,
            string? detail,
            bool? summary,
            bool? phaseRollup,
            bool? blockers,
            bool? tasks,
            bool? plainSummaries,
            bool? impact,
            bool? descriptions,
            bool? plans,
            bool? subtasks,
            bool? criteria,
            bool? readinessSummary,
            bool? systemMap,
            bool? mainDiagram,
            bool? dbMigration,
            bool? legends,
            string? audience,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var exportSvc = httpContext.RequestServices.GetRequiredService<Services.Exports.ProjectPlanExportService>();
            var httpRequest = httpContext.Request;
            var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "html" : format.Trim().ToLowerInvariant();
            if (normalizedFormat is not ("html" or "download-html" or "pdf"))
            {
                return Results.UnprocessableEntity(new
                {
                    message = $"Invalid export format '{format}'. Valid values: html, download-html, pdf."
                });
            }

            var isFullDetail = string.Equals(detail, "full", StringComparison.OrdinalIgnoreCase);

            static string BuildPreviewLink(int projectId, HttpRequest req, string newFormat)
            {
                var pairs = new List<string> { $"format={Uri.EscapeDataString(newFormat)}" };
                foreach (var kvp in req.Query)
                {
                    if (string.Equals(kvp.Key, "format", StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (var v in kvp.Value)
                    {
                        if (v is not null)
                            pairs.Add($"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(v)}");
                    }
                }
                return $"/api/projects/{projectId}/export-plan?{string.Join('&', pairs)}";
            }

            var options = new Services.Exports.ProjectPlanExportOptions
            {
                OrderMode = string.Equals(order, "board", StringComparison.OrdinalIgnoreCase) ? "board" : "completion",
                DetailLevel = isFullDetail ? "full" : "executive",
                IncludeExecutiveSummary = summary ?? true,
                IncludePhaseRollup = phaseRollup ?? true,
                IncludeBlockersAndNext = blockers ?? true,
                IncludeTaskTable = tasks ?? true,
                IncludePlainSummaries = plainSummaries ?? true,
                IncludeImpact = impact ?? true,
                IncludeDescriptions = descriptions ?? isFullDetail,
                IncludeImplementationPlans = plans ?? isFullDetail,
                IncludeSubtasks = subtasks ?? isFullDetail,
                IncludeAcceptanceCriteria = criteria ?? isFullDetail,
                IncludeReadinessSummary = readinessSummary ?? true,
                IncludeSystemMapping = systemMap ?? false,
                IncludeMainDiagram = mainDiagram ?? true,
                IncludeDbMigrationDiagram = dbMigration ?? true,
                IncludeDiagramLegends = legends ?? true,
                Audience = string.IsNullOrWhiteSpace(audience) ? "Executive Leadership" : audience.Trim(),
                PdfUrl = BuildPreviewLink(id, httpRequest, "pdf"),
                DownloadHtmlUrl = BuildPreviewLink(id, httpRequest, "download-html")
            };

            try
            {
                var isPdf = normalizedFormat == "pdf";
                var result = await exportSvc.ExportAsync(id, options, generatePdf: isPdf, ct);
                if (result is null)
                    return Results.NotFound(new { message = $"Project {id} not found." });

                if (isPdf)
                {
                    return Results.File(
                        result.PdfBytes!,
                        contentType: "application/pdf",
                        fileDownloadName: $"{result.FileNameBase}.pdf");
                }

                if (normalizedFormat == "download-html")
                {
                    return Results.File(
                        System.Text.Encoding.UTF8.GetBytes(result.HtmlContent),
                        contentType: "text/html; charset=utf-8",
                        fileDownloadName: $"{result.FileNameBase}.html");
                }

                return Results.Content(result.HtmlContent, "text/html; charset=utf-8");
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: 503);
            }
        });
    }

    internal static void MapProjectVelocityEndpoints(this WebApplication app)
    {
        // GET /api/projects/{id}/velocity — dynamic story-point velocity, burndown history, forecast curve & phase timeline
        app.MapGet("/api/projects/{id:int}/velocity", async (
            int id,
            double? velocity,
            bool? includeWeekends,
            double? workingHoursPerDay,
            bool? excludeUsHolidays,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (velocity is <= 0 or > 500 || (velocity.HasValue && !double.IsFinite(velocity.Value)))
                return Results.UnprocessableEntity(new { message = "velocity must be a finite positive number <= 500." });

            if (workingHoursPerDay is < 1.0 or > 16.0 || (workingHoursPerDay.HasValue && !double.IsFinite(workingHoursPerDay.Value)))
                return Results.UnprocessableEntity(new { message = "workingHoursPerDay must be a finite number between 1 and 16." });

            var project = await db.Projects
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                .Include(p => p.TimeOffEntries)
                .AsSplitQuery()
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == id, ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var allTasks = project.Features.SelectMany(f => f.Tasks).ToList();
            var snapshot = Services.ProjectVelocityCalculator.Calculate(
                project,
                project.Features.ToList(),
                allTasks,
                overrideVelocityPointsPerDay: velocity,
                overrideIncludeWeekends: includeWeekends,
                overrideWorkingHoursPerDay: workingHoursPerDay,
                overrideExcludeUsHolidays: excludeUsHolidays,
                timeOffEntries: project.TimeOffEntries);
            return Results.Ok(snapshot);
        });

        // PATCH /api/projects/{id}/velocity — update planned velocity target / schedule settings and return recalculated snapshot
        app.MapPatch("/api/projects/{id:int}/velocity", async (
            int id,
            UpdateProjectVelocityDto dto,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (!dto.ClearTargetVelocity
                && dto.TargetVelocityPointsPerDay is { } tv
                && (!double.IsFinite(tv) || tv <= 0 || tv > 500))
            {
                return Results.UnprocessableEntity(new { message = "TargetVelocityPointsPerDay must be a finite number between 0 (exclusive) and 500." });
            }

            if (dto.WorkingHoursPerDay is { } wh
                && (!double.IsFinite(wh) || wh < 1.0 || wh > 16.0))
            {
                return Results.UnprocessableEntity(new { message = "WorkingHoursPerDay must be a finite number between 1 and 16." });
            }

            string? normalizedStartTime = null;
            if (!string.IsNullOrWhiteSpace(dto.WorkdayStartTime))
            {
                if (!TimeOnly.TryParseExact(
                    dto.WorkdayStartTime.Trim(),
                    ["HH:mm", "H:mm"],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var parsedStart))
                {
                    return Results.UnprocessableEntity(new { message = "WorkdayStartTime must be in HH:mm format (for example 08:00)." });
                }
                normalizedStartTime = parsedStart.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            }

            var project = await db.Projects
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                .Include(p => p.TimeOffEntries)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Id == id, ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var changed = false;
            if (dto.ClearTargetVelocity)
            {
                if (project.TargetVelocityPointsPerDay is not null)
                {
                    project.TargetVelocityPointsPerDay = null;
                    changed = true;
                }
            }
            else if (dto.TargetVelocityPointsPerDay is { } targetVal)
            {
                var rounded = Math.Round(targetVal, 2);
                if (project.TargetVelocityPointsPerDay != rounded)
                {
                    project.TargetVelocityPointsPerDay = rounded;
                    changed = true;
                }
            }

            if (dto.IncludeWeekendsInForecast is bool incWk && project.IncludeWeekendsInForecast != incWk)
            {
                project.IncludeWeekendsInForecast = incWk;
                changed = true;
            }

            if (dto.WorkingHoursPerDay is { } whVal)
            {
                var roundedHours = Math.Round(whVal, 2);
                if (Math.Abs(project.WorkingHoursPerDay - roundedHours) > 0.001)
                {
                    project.WorkingHoursPerDay = roundedHours;
                    changed = true;
                }
            }

            if (normalizedStartTime is not null && !string.Equals(project.WorkdayStartTime, normalizedStartTime, StringComparison.Ordinal))
            {
                project.WorkdayStartTime = normalizedStartTime;
                changed = true;
            }

            if (dto.ExcludeUsHolidaysInForecast is bool exHol && project.ExcludeUsHolidaysInForecast != exHol)
            {
                project.ExcludeUsHolidaysInForecast = exHol;
                changed = true;
            }

            if (changed)
            {
                project.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesWithAuditAsync(string.IsNullOrWhiteSpace(dto.Actor) ? "User" : dto.Actor.Trim(), ct);
            }

            var allTasks = project.Features.SelectMany(f => f.Tasks).ToList();
            return Results.Ok(Services.ProjectVelocityCalculator.Calculate(
                project,
                project.Features.ToList(),
                allTasks,
                timeOffEntries: project.TimeOffEntries));
        });

        // GET /api/projects/{id}/time-off — list scheduled time-off blocks, schedule settings & US Federal Holidays
        app.MapGet("/api/projects/{id:int}/time-off", async (
            int id,
            int? year,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var project = await db.Projects
                .Include(p => p.TimeOffEntries)
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == id, ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var targetYear = year is >= 1900 and <= 2200 ? year.Value : DateOnly.FromDateTime(DateTime.Now).Year;
            var holidays = Services.UsHolidayCalendar.GetHolidaysInRange(
                new DateOnly(targetYear, 1, 1),
                new DateOnly(targetYear + 1, 12, 31));

            return Results.Ok(new
            {
                projectId = project.Id,
                project.WorkingHoursPerDay,
                project.WorkdayStartTime,
                project.ExcludeUsHolidaysInForecast,
                project.IncludeWeekendsInForecast,
                timeOffEntries = project.TimeOffEntries
                    .OrderBy(e => e.StartDate)
                    .ThenBy(e => e.EndDate)
                    .ThenBy(e => e.Id)
                    .Select(e => new { e.Id, e.ProjectId, e.Title, e.StartDate, e.EndDate, e.HoursOff, e.CreatedAt, e.UpdatedAt }),
                usHolidays = holidays
            });
        });

        // POST /api/projects/{id:int}/time-off — add a full-day or partial-day time-off block and return updated velocity snapshot
        app.MapPost("/api/projects/{id:int}/time-off", async (
            int id,
            CreateProjectTimeOffDto dto,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var title = dto.Title?.Trim();
            if (string.IsNullOrWhiteSpace(title) || title.Length > 120)
                return Results.UnprocessableEntity(new { message = "Title is required and must be <= 120 characters." });

            if (!DateOnly.TryParseExact(dto.StartDate?.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var startDate))
                return Results.UnprocessableEntity(new { message = "StartDate must be in yyyy-MM-dd format." });

            var endRaw = string.IsNullOrWhiteSpace(dto.EndDate) ? dto.StartDate.Trim() : dto.EndDate.Trim();
            if (!DateOnly.TryParseExact(endRaw, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var endDate))
                return Results.UnprocessableEntity(new { message = "EndDate must be in yyyy-MM-dd format." });

            if (endDate < startDate)
                return Results.UnprocessableEntity(new { message = "EndDate cannot be earlier than StartDate." });

            if (endDate.DayNumber - startDate.DayNumber > 365)
                return Results.UnprocessableEntity(new { message = "Time off span cannot exceed 365 days." });

            if (dto.HoursOff is { } ho && (!double.IsFinite(ho) || ho <= 0 || ho > 16.0))
                return Results.UnprocessableEntity(new { message = "HoursOff must be null (full day) or between 0 (exclusive) and 16." });

            var project = await db.Projects
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                .Include(p => p.TimeOffEntries)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Id == id, ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var entry = new ProjectTimeOff
            {
                ProjectId = project.Id,
                Title = title,
                StartDate = startDate,
                EndDate = endDate,
                HoursOff = dto.HoursOff is double h ? Math.Round(h, 2) : null,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.ProjectTimeOffEntries.Add(entry);
            await db.SaveChangesWithAuditAsync(string.IsNullOrWhiteSpace(dto.Actor) ? "User" : dto.Actor.Trim(), ct);

            var allTasks = project.Features.SelectMany(f => f.Tasks).ToList();
            var velocitySnapshot = Services.ProjectVelocityCalculator.Calculate(
                project,
                project.Features.ToList(),
                allTasks,
                timeOffEntries: project.TimeOffEntries);

            return Results.Created($"/api/projects/{project.Id}/time-off/{entry.Id}", new
            {
                entry = new { entry.Id, entry.ProjectId, entry.Title, entry.StartDate, entry.EndDate, entry.HoursOff, entry.CreatedAt, entry.UpdatedAt },
                velocity = velocitySnapshot
            });
        });

        // DELETE /api/projects/{id:int}/time-off/{entryId:int} — remove time-off block and return recalculated velocity snapshot
        app.MapDelete("/api/projects/{id:int}/time-off/{entryId:int}", async (
            int id,
            int entryId,
            string? actor,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var project = await db.Projects
                .Include(p => p.Features)
                    .ThenInclude(f => f.Tasks)
                .Include(p => p.TimeOffEntries)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Id == id, ct);

            if (project is null)
                return Results.NotFound(new { message = $"Project {id} not found." });

            var target = project.TimeOffEntries.FirstOrDefault(e => e.Id == entryId);
            if (target is null)
                return Results.NotFound(new { message = $"Time-off entry {entryId} not found on project {id}." });

            db.ProjectTimeOffEntries.Remove(target);
            project.TimeOffEntries.Remove(target);
            await db.SaveChangesWithAuditAsync(string.IsNullOrWhiteSpace(actor) ? "User" : actor.Trim(), ct);

            var allTasks = project.Features.SelectMany(f => f.Tasks).ToList();
            var velocitySnapshot = Services.ProjectVelocityCalculator.Calculate(
                project,
                project.Features.ToList(),
                allTasks,
                timeOffEntries: project.TimeOffEntries);

            return Results.Ok(new { deletedId = entryId, velocity = velocitySnapshot });
        });
    }

    // ── Activity Endpoints ─────────────────────────────────────────────

    private static void MapActivityEndpoints(this WebApplication app)
    {
        // Existing callers keep the array response; MCP can request explicit paging metadata.
        app.MapGet("/api/projects/{id:int}/activity", async (int id, int? limit, int? beforeId, bool? includePage, string? entityType, int? entityId, string? entityKey, AppDbContext db, CancellationToken ct) =>
        {
            ActivityPage page;
            try { page = await ActivityLogReader.ReadAsync(db, projectId: id, limit: limit, beforeId: beforeId, ct: ct, entityType: entityType, entityId: entityId, entityKey: entityKey); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            if (page.Total == 0 && !await db.Projects.AnyAsync(p => p.Id == id, ct))
                return Results.NotFound(new { message = $"Project {id} not found." });
            return includePage == true ? Results.Ok(new { items = page.Items.Select(MapActivityEvent), page.Total, page.NextBeforeId })
                : Results.Ok(page.Items.Select(MapActivityEvent));
        });

        app.MapGet("/api/tasks/{id:int}/activity", async (int id, int? limit, int? beforeId, bool? includePage, string? entityType, int? entityId, string? entityKey, AppDbContext db, CancellationToken ct) =>
        {
            ActivityPage page;
            try { page = await ActivityLogReader.ReadAsync(db, taskId: id, limit: limit, beforeId: beforeId, ct: ct, entityType: entityType, entityId: entityId, entityKey: entityKey); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            if (page.Total == 0 && !await db.Tasks.AnyAsync(t => t.Id == id, ct))
                return Results.NotFound(new { message = $"Task {id} not found." });
            return includePage == true ? Results.Ok(new { items = page.Items.Select(MapActivityEvent), page.Total, page.NextBeforeId })
                : Results.Ok(page.Items.Select(MapActivityEvent));
        });
    }

    // ── Idea Endpoints ─────────────────────────────────────────────────
    // The Ideas inbox (#180). Every mutation routes through IIdeaService so each
    // change emits a uniform ActivityEvent — the single-audit-boundary rule (#88).
    // Idea activity events are keyed by EntityType = "Idea" + the idea id, mirroring
    // how tasks use EntityType == "Task" (see the /api/tasks/{id}/activity endpoint).

    private static void MapIdeaEndpoints(this WebApplication app)
    {
        // GET /api/ideas — list newest-first with optional filters.
        app.MapGet("/api/ideas", async (string? status, string? tag, string? q, int? limit, int? offset, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            // Parse the status filter at the edge. A blank/absent status means "no
            // filter"; a present-but-invalid value is a client error (422) rather
            // than being silently ignored.
            IdeaStatus? statusFilter = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<IdeaStatus>(status, ignoreCase: true, out var parsed)
                    || !Enum.IsDefined(typeof(IdeaStatus), parsed))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {status}. Valid values: {string.Join(", ", Enum.GetNames<IdeaStatus>())}" });
                }
                statusFilter = parsed;
            }

            // The service clamps limit (1..500) and floors offset (>= 0) itself.
            var items = await ideaSvc.ListAsync(statusFilter, tag, q, limit ?? 100, offset ?? 0, ct);
            return Results.Ok(items.Select(MapIdea));
        });

        // GET /api/ideas/{id} — one idea, or 404.
        app.MapGet("/api/ideas/{id:int}", async (int id, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            var idea = await ideaSvc.GetByIdAsync(id, ct);
            if (idea is null)
                return Results.NotFound(new { message = $"Idea {id} not found." });

            return Results.Ok(MapIdea(idea));
        });

        // POST /api/ideas — create (201). Priority arrives as a string and is parsed
        // at the edge (a present-but-invalid value is 422); the service validates the
        // title (non-empty, <= 500 chars).
        app.MapPost("/api/ideas", async (IdeaCreateDto dto, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            TaskPriority? priority = null;
            if (dto.Priority is not null)
            {
                var raw = dto.Priority.Trim();
                if (raw.Length == 0 || !Enum.TryParse<TaskPriority>(raw, ignoreCase: true, out var p) || !Enum.IsDefined(p))
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}" });
                priority = p;
            }

            try
            {
                var create = new Services.IdeaCreate(
                    Title: dto.Title,
                    Body: dto.Body,
                    Plan: dto.Plan,
                    Tags: dto.Tags,
                    Priority: priority);
                var idea = await ideaSvc.CreateAsync(create, dto.Actor, ct);

                return Results.Created($"/api/ideas/{idea.Id}", MapIdea(idea));
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // PATCH /api/ideas/{id} — partial update (200). null/absent DTO fields mean
        // "leave unchanged". Status/Priority arrive as strings and are parsed at the
        // edge (a present-but-invalid value is 422), mirroring the GET ?status= filter.
        // clearPriority lets a caller explicitly unset the priority.
        app.MapPatch("/api/ideas/{id:int}", async (int id, IdeaUpdateDto dto, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            IdeaStatus? status = null;
            if (dto.Status is not null)
            {
                var raw = dto.Status.Trim();
                if (raw.Length == 0 || !Enum.TryParse<IdeaStatus>(raw, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<IdeaStatus>())}" });
                status = s;
            }

            TaskPriority? priority = null;
            if (dto.Priority is not null)
            {
                var raw = dto.Priority.Trim();
                if (raw.Length == 0 || !Enum.TryParse<TaskPriority>(raw, ignoreCase: true, out var p) || !Enum.IsDefined(p))
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}" });
                priority = p;
            }

            try
            {
                var update = new Services.IdeaUpdate(
                    Title: dto.Title,
                    Body: dto.Body,
                    Plan: dto.Plan,
                    Status: status,
                    Tags: dto.Tags,
                    Priority: priority,
                    ExpectedWorkflowVersion: dto.ExpectedWorkflowVersion,
                    ClearPriority: dto.ClearPriority == true);
                var idea = await ideaSvc.UpdateAsync(id, update, dto.Actor, ct);

                return Results.Ok(MapIdea(idea));
            }
            catch (Services.IdeaNotFoundException)
            {
                return Results.NotFound(new { message = $"Idea {id} not found." });
            }
            catch (WorkflowException ex) when (ex.Code == "conflict")
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // DELETE /api/ideas/{id} — delete (204). No actor param on this route, matching
        // the task DELETE; the audit row is written before removal by the service.
        app.MapDelete("/api/ideas/{id:int}", async (int id, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            try
            {
                await ideaSvc.DeleteAsync(id, actor: null, ct);
                return Results.NoContent();
            }
            catch (Services.IdeaNotFoundException)
            {
                return Results.NotFound(new { message = $"Idea {id} not found." });
            }
        });

        // POST /api/ideas/{id}/promote — promote the idea into a new project (200).
        // The body is optional (it only carries an actor), so dto may be null.
        // Promoting an already-promoted idea throws ValidationException → 422 (not 409).
        app.MapPost("/api/ideas/{id:int}/promote", async (int id, IdeaPromoteDto? dto, Services.IIdeaService ideaSvc, CancellationToken ct) =>
        {
            try
            {
                var result = await ideaSvc.PromoteAsync(id, dto?.Actor, ct: ct);
                return Results.Ok(new { ideaId = result.IdeaId, projectId = result.ProjectId });
            }
            catch (Services.IdeaNotFoundException)
            {
                return Results.NotFound(new { message = $"Idea {id} not found." });
            }
            catch (WorkflowException ex) when (ex.Code == "conflict")
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // GET /api/ideas/{id}/activity — durable idea event trail. Mirrors the
        // /api/tasks/{id}/activity endpoint: events are keyed by EntityType = "Idea".
        app.MapGet("/api/ideas/{id:int}/activity", async (int id, int? limit, AppDbContext db, CancellationToken ct) =>
        {
            var take = Math.Clamp(limit ?? 100, 1, 500);
            var events = await db.ActivityEvents
                .Where(e => e.EntityType == "Idea" && e.EntityId == id)
                .AsNoTracking()
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.Id)   // total order — see the note on /api/projects/{id}/activity
                .Take(take)
                .ToListAsync(ct);

            // Only probe for existence when there are no events, so a real-but-quiet
            // idea returns an empty trail rather than a 404.
            if (events.Count == 0 && !await db.Ideas.AnyAsync(i => i.Id == id, ct))
                return Results.NotFound(new { message = $"Idea {id} not found." });

            return Results.Ok(events.Select(MapActivityEvent));
        });
    }

    // ── Memory Endpoints (#224) ────────────────────────────────────────
    // mem0-style remember/recall over the bi-temporal memory store (#221) + hybrid retrieval
    // (#223). Remember routes through IMemoryService (one MemoryCreated ActivityEvent, #88);
    // recall is a read via IMemorySearch (no event — only the un-audited access-stat bump).
    // Open access by charter: no auth, no RequireHost — trust the network.

    private static void MapMemoryEndpoints(this WebApplication app)
    {
        // POST /api/memory — remember. Defaults: type=Semantic, scope=Agent,
        // scopeKey="knowledge-graph" (the same namespace the MCP knowledge-graph tools use, so a
        // REST-remembered fact is recallable by search_nodes and vice versa). Enums arrive as
        // strings and are parsed at the edge (present-but-invalid ⇒ 422, mirroring the idea
        // endpoints); the service validates content/scopeKey.
        app.MapPost("/api/memory", async (MemoryCreateDto? dto, Services.IMemoryService memorySvc, CancellationToken ct) =>
        {
            // A literal JSON `null` body binds dto as null — return a clean 400 instead of an NRE
            // 500 (Gemini review, PR #259).
            if (dto is null)
                return Results.BadRequest(new { message = "Request body is required: { content, type?, scope?, scopeKey?, tags?, source?, confidence?, actor? }." });

            var type = MemoryType.Semantic;
            if (dto.Type is not null)
            {
                var raw = dto.Type.Trim();
                if (raw.Length == 0 || !Enum.TryParse<MemoryType>(raw, ignoreCase: true, out var parsedType) || !Enum.IsDefined(parsedType))
                    return Results.UnprocessableEntity(new { message = $"Invalid type: {dto.Type}. Valid values: {string.Join(", ", Enum.GetNames<MemoryType>())}" });
                type = parsedType;
            }

            var scope = MemoryScope.Agent;
            if (dto.Scope is not null)
            {
                var raw = dto.Scope.Trim();
                if (raw.Length == 0 || !Enum.TryParse<MemoryScope>(raw, ignoreCase: true, out var parsedScope) || !Enum.IsDefined(parsedScope))
                    return Results.UnprocessableEntity(new { message = $"Invalid scope: {dto.Scope}. Valid values: {string.Join(", ", Enum.GetNames<MemoryScope>())}" });
                scope = parsedScope;
            }

            var scopeKey = string.IsNullOrWhiteSpace(dto.ScopeKey) ? "knowledge-graph" : dto.ScopeKey;

            try
            {
                var node = await memorySvc.CreateNodeAsync(
                    new Services.MemoryNodeCreate(type, scope, scopeKey, dto.Content, dto.Tags, dto.Source, dto.Confidence),
                    dto.Actor, ct);
                return Results.Created($"/api/memory/{node.Id}", MapMemoryNode(node));
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // GET /api/memory/search — recall: ranked hybrid retrieval with per-signal fields so a
        // result is explainable. Defaults: scope=Agent, scopeKey="knowledge-graph", k=10.
        // Blank q ⇒ 422 (an everything-matches recency scan is a caller mistake at this edge);
        // bad scope ⇒ 422; bad k ⇒ 422 (the service's ValidationException surfaces as 422).
        app.MapGet("/api/memory/search", async (string? q, string? scope, string? scopeKey, int? k, Services.IMemorySearch memorySearch, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.UnprocessableEntity(new { message = "Query parameter 'q' is required and must be non-empty." });

            var parsedScope = MemoryScope.Agent;
            if (!string.IsNullOrWhiteSpace(scope))
            {
                if (!Enum.TryParse<MemoryScope>(scope.Trim(), ignoreCase: true, out var s) || !Enum.IsDefined(s))
                    return Results.UnprocessableEntity(new { message = $"Invalid scope: {scope}. Valid values: {string.Join(", ", Enum.GetNames<MemoryScope>())}" });
                parsedScope = s;
            }

            var key = string.IsNullOrWhiteSpace(scopeKey) ? "knowledge-graph" : scopeKey.Trim();
            // CEILING ONLY. The upper bound keeps ranking work and payload size bounded on
            // this open endpoint (Copilot review, PR #259) and must stay.
            // The lower bound must NOT come back: Math.Clamp(.., 1, ..) rewrote k=0 to 1, so a
            // non-positive k returned 200 while the service guard and the catch below were both
            // structurally unreachable -- the contract comment above was a lie, and
            // scripts/smoke-api.ps1 was red on master. See #338.
            var take = Math.Min(k ?? 10, 100);

            try
            {
                var hits = await memorySearch.SearchAsync(parsedScope, key, q, take, opts: null, ct);
                return Results.Ok(new
                {
                    Query = q,
                    Scope = parsedScope.ToString(),
                    ScopeKey = key,
                    K = take,
                    Count = hits.Count,
                    Hits = hits.Select(h => new
                    {
                        h.Id,
                        h.Content,
                        h.FusedScore,
                        h.VectorRank,
                        h.KeywordRank,
                        h.RecencyScore,
                        h.UsefulnessScore
                    })
                });
            }
            catch (Services.ValidationException ex)
            {
                // e.g. k <= 0 — a caller mistake, same 422 contract as the enum parses above.
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });
    }

    // ── Feature Endpoints ──────────────────────────────────────────────

    private static void MapFeatureEndpoints(this WebApplication app)
    {
        // GET /api/projects/{projectId}/features — list features for project
        app.MapGet("/api/projects/{projectId:int}/features", async (int projectId, AppDbContext db) =>
        {
            var projectExists = await db.Projects.AnyAsync(p => p.Id == projectId);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var features = await db.Features
                .Where(f => f.ProjectId == projectId)
                .Include(f => f.Tasks)
                .AsNoTracking()
                .OrderBy(f => f.SortOrder)
                .ToListAsync();

            return Results.Ok(features.Select(f => new
            {
                f.Id,
                f.ProjectId,
                f.ParentFeatureId,
                f.Name,
                f.Description,
                f.SortOrder,
                f.CreatedAt,
                f.UpdatedAt,
                TaskCount = f.Tasks.Count,
                DoneCount = f.Tasks.Count(t => t.Status == WorkStatus.Done)
            }));
        });

        // GET /api/features/{id} — get one with task counts and children
        app.MapGet("/api/features/{id:int}", async (int id, AppDbContext db) =>
        {
            var feature = await db.Features
                .Include(f => f.Tasks)
                    .ThenInclude(t => t.ExternalLinks)
                .Include(f => f.ChildFeatures)
                .AsSplitQuery()
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == id);

            if (feature is null)
                return Results.NotFound(new { message = $"Feature {id} not found." });

            return Results.Ok(new
            {
                feature.Id,
                feature.ProjectId,
                feature.ParentFeatureId,
                feature.Name,
                feature.Description,
                feature.SortOrder,
                feature.CreatedAt,
                feature.UpdatedAt,
                TaskCount = feature.Tasks.Count,
                DoneCount = feature.Tasks.Count(t => t.Status == WorkStatus.Done),
                Tasks = feature.Tasks
                    .OrderBy(TaskOrdering.EffectiveRank)
                    .ThenBy(t => t.SortOrder)
                    .ThenBy(t => t.Id)
                    .Select(t => new
                    {
                        t.Id,
                        t.Name,
                        t.ExecutiveSummary,
                        Status = t.Status.ToString(),
                        Priority = t.Priority.ToString(),
                        t.Assignee,
                        t.SortOrder,
                        t.CompletionOrder,
                        t.CreatedAt,
                        t.UpdatedAt,
                        t.CompletedAt,
                        ExternalLinks = MapExternalWorkItemLinks(t.ExternalLinks)
                    }),
                ChildFeatures = feature.ChildFeatures.OrderBy(c => c.SortOrder).Select(c => new
                {
                    c.Id,
                    c.Name,
                    c.SortOrder
                })
            });
        });

        // POST /api/projects/{projectId}/features — create (optionally nested under parentFeatureId)
        app.MapPost("/api/projects/{projectId:int}/features", async (int projectId, FeatureDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            // Validate parent feature if provided
            if (dto.ParentFeatureId.HasValue)
            {
                var parentExists = await db.Features.AnyAsync(f => f.Id == dto.ParentFeatureId.Value && f.ProjectId == projectId, ct);
                if (!parentExists)
                    return Results.NotFound(new { message = $"Parent feature {dto.ParentFeatureId.Value} not found in project {projectId}." });
            }

            var siblingQuery = dto.ParentFeatureId.HasValue
                ? db.Features.Where(f => f.ParentFeatureId == dto.ParentFeatureId.Value)
                : db.Features.Where(f => f.ProjectId == projectId && f.ParentFeatureId == null);

            var maxSort = await siblingQuery.MaxAsync(f => (int?)f.SortOrder, ct) ?? -1;

            var feature = new Feature
            {
                ProjectId = projectId,
                ParentFeatureId = dto.ParentFeatureId,
                Name = dto.Name.Trim(),
                Description = dto.Description?.Trim(),
                SortOrder = dto.SortOrder ?? maxSort + 1
            };

            db.Features.Add(feature);
            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Created($"/api/features/{feature.Id}", new
            {
                feature.Id,
                feature.ProjectId,
                feature.ParentFeatureId,
                feature.Name,
                feature.Description,
                feature.SortOrder,
                feature.CreatedAt,
                feature.UpdatedAt
            });
        });

        // PUT /api/features/{id} — update
        app.MapPut("/api/features/{id:int}", async (int id, FeatureDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var feature = await db.Features.FindAsync([id], ct);
            if (feature is null)
                return Results.NotFound(new { message = $"Feature {id} not found." });

            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            // Partial update (#203): only overwrite Description when sent (null preserves, empty clears).
            // UpdatedAt is bumped only when something actually changed.
            var changed = false;
            var trimmedName = dto.Name.Trim();
            if (!string.Equals(feature.Name, trimmedName, StringComparison.Ordinal)) { feature.Name = trimmedName; changed = true; }
            if (dto.Description is not null)
            {
                var next = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
                if (!string.Equals(feature.Description, next, StringComparison.Ordinal)) { feature.Description = next; changed = true; }
            }
            if (dto.SortOrder.HasValue && feature.SortOrder != dto.SortOrder.Value) { feature.SortOrder = dto.SortOrder.Value; changed = true; }
            if (dto.ParentFeatureId.HasValue)
            {
                var newParentFeatureId = dto.ParentFeatureId.Value == 0 ? (int?)null : dto.ParentFeatureId.Value;
                if (newParentFeatureId == id)
                    return Results.UnprocessableEntity(new { message = "A feature cannot be its own parent." });

                if (newParentFeatureId.HasValue)
                {
                    var allProjectFeatures = await db.Features
                        .Where(f => f.ProjectId == feature.ProjectId)
                        .AsNoTracking()
                        .ToListAsync(ct);

                    var parentExists = allProjectFeatures.Any(f => f.Id == newParentFeatureId.Value);
                    if (!parentExists)
                        return Results.NotFound(new { message = $"Parent feature {newParentFeatureId.Value} not found in project {feature.ProjectId}." });

                    if (WouldCreateFeatureCycle(id, newParentFeatureId.Value, allProjectFeatures))
                        return Results.UnprocessableEntity(new { message = "A feature cannot be moved under one of its descendants." });
                }

                if (feature.ParentFeatureId != newParentFeatureId) { feature.ParentFeatureId = newParentFeatureId; changed = true; }
            }
            if (changed) feature.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Ok(new
            {
                feature.Id,
                feature.ProjectId,
                feature.ParentFeatureId,
                feature.Name,
                feature.Description,
                feature.SortOrder,
                feature.CreatedAt,
                feature.UpdatedAt
            });
        });

        // DELETE /api/features/{id} — cascade delete
        app.MapDelete("/api/features/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                return await DeleteFeatureAsync(id, db, ct);
            }
            catch (Services.ExternalWorkItemConflictException ex)
            {
                return MapExternalWorkItemConflict(ex);
            }
        });
    }

    /// <summary>
    /// Executes the production feature-delete transaction. Kept as a named handler so the
    /// guard/read/cascade boundary can be exercised directly with file-backed SQLite races.
    /// </summary>
    internal static async Task<IResult> DeleteFeatureAsync(
        int id,
        AppDbContext db,
        CancellationToken ct = default)
    {
        // Serialize the nonterminal-operation guard and graph removal with PrepareAsync.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var exists = await db.Features.AnyAsync(f => f.Id == id, ct);
        if (!exists)
            return Results.NotFound(new { message = $"Feature {id} not found." });

        await KanbanFlow.Services.ProjectGraphDeleter.DeleteFeatureTreeAsync(db, id, ct);
        await db.SaveChangesWithAuditAsync(ct: ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // ── Task Endpoints ─────────────────────────────────────────────────

    // internal (not private): TaskDeleteActorEndpointTests hosts this route group alone, over a
    // real Kestrel listener, without pulling in the LLM/embedding/memory stubs MapApiEndpoints'
    // other route groups would otherwise require (see that test's summary).
    internal static void MapTaskEndpoints(this WebApplication app)
    {
        // GET /api/features/{featureId}/tasks — list tasks for feature
        app.MapGet("/api/features/{featureId:int}/tasks", async (int featureId, AppDbContext db) =>
        {
            var featureExists = await db.Features.AnyAsync(f => f.Id == featureId);
            if (!featureExists)
                return Results.NotFound(new { message = $"Feature {featureId} not found." });

            var tasks = await db.Tasks
                .Where(t => t.FeatureId == featureId)
                .Include(t => t.Subtasks)
                .Include(t => t.AcceptanceCriteria)
                .Include(t => t.ExternalLinks)
                .AsSplitQuery() // #157: avoid the tasks x subtasks x criteria cartesian blow-up
                .AsNoTracking()
                .ToListAsync();
            tasks = TaskOrdering.Order(tasks).ToList();

            return Results.Ok(tasks.Select(MapTaskSummary));
        });

        app.MapGet("/api/tasks/search", (string? q, AppDbContext db, CancellationToken ct) =>
            CardSearch.FindAsync(db, q, null, ct));

        // GET /api/tasks — cross-project and per-project filterable task query with rollups (for UI, AI, & Fleet)
        app.MapGet("/api/tasks", async (
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryParseTaskQueryFilter(http.Request.Query, fixedProjectId: null, out var filter, out var errorMessage))
                return Results.UnprocessableEntity(new { message = errorMessage });

            var querySvc = ResolveTaskQueryService(http.RequestServices);
            try
            {
                var result = await querySvc.QueryTasksAsync(filter!, ct);
                return Results.Ok(result);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // GET /api/tasks/active-work — Fleet-friendly cross-project summary of active workers & assigned tasks
        app.MapGet("/api/tasks/active-work", async (
            HttpContext http,
            CancellationToken ct) =>
        {
            if (!TryParseActiveWorkFilter(http.Request.Query, projectId: null, out var filter, out var errorMessage))
                return Results.UnprocessableEntity(new { message = errorMessage });

            var querySvc = ResolveTaskQueryService(http.RequestServices);
            return Results.Ok(await querySvc.GetActiveWorkAsync(filter!, ct));
        });

        // GET /api/projects/{projectId}/active-work — per-project active workers & assigned tasks by status
        app.MapGet("/api/projects/{projectId:int}/active-work", async (
            int projectId,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            if (!TryParseActiveWorkFilter(http.Request.Query, projectId, out var filter, out var errorMessage))
                return Results.UnprocessableEntity(new { message = errorMessage });

            var querySvc = ResolveTaskQueryService(http.RequestServices);
            return Results.Ok(await querySvc.GetActiveWorkAsync(filter!, ct));
        });

        // GET /api/projects/{projectId}/tasks — list tasks in project (flat), with optional filters
        app.MapGet("/api/projects/{projectId:int}/tasks", async (
            int projectId,
            HttpContext http,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var project = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.ReadinessPolicy })
                .FirstOrDefaultAsync(ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            if (!TryParseTaskQueryFilter(http.Request.Query, fixedProjectId: projectId, out var filter, out var errorMessage))
                return Results.UnprocessableEntity(new { message = errorMessage });

            var hasOptionalFilters =
                filter!.FeatureId.HasValue
                || filter.ParentTaskId.HasValue
                || !filter.IncludeSubtasks
                || !string.IsNullOrWhiteSpace(filter.Assignee)
                || !string.IsNullOrWhiteSpace(filter.ClaimedBy)
                || !string.IsNullOrWhiteSpace(filter.Worker)
                || filter.UnassignedOnly.HasValue
                || filter.ClaimedOnly.HasValue
                || filter.ActiveWorkOnly.HasValue
                || filter.Statuses is { Count: > 0 }
                || filter.ExcludeDone
                || filter.Priorities is { Count: > 0 }
                || filter.IsBlocked.HasValue
                || filter.HasExternalLink.HasValue
                || !string.IsNullOrWhiteSpace(filter.ExternalProvider)
                || filter.ExternalNumber.HasValue
                || !string.IsNullOrWhiteSpace(filter.ExternalRepo)
                || !string.IsNullOrWhiteSpace(filter.Query)
                || filter.Ready.HasValue
                || filter.Estimated.HasValue
                || filter.PlanApproved.HasValue;

            IQueryable<TaskItem> query = db.Tasks
                .Where(t => t.Feature.ProjectId == projectId)
                .Include(t => t.Feature)
                    .ThenInclude(f => f.Project)
                .Include(t => t.Subtasks)
                .Include(t => t.AcceptanceCriteria)
                .Include(t => t.Comments)
                .Include(t => t.Dependencies)
                    .ThenInclude(d => d.DependsOnTaskItem)
                .Include(t => t.ExternalLinks)
                .AsSplitQuery() // #157: avoid the tasks x subtasks x criteria cartesian blow-up
                .AsNoTracking();

            if (hasOptionalFilters)
            {
                if (filter.FeatureId is int requestedFeatureId)
                {
                    if (filter.IncludeSubfeatures)
                    {
                        var projectFeatures = await db.Features.AsNoTracking()
                            .Where(f => f.ProjectId == projectId)
                            .ToListAsync(ct);
                        var allowed = projectFeatures.Any(f => f.Id == requestedFeatureId)
                            ? TaskFilter.ResolveFeatureSubtree(projectFeatures, requestedFeatureId)
                            : [];
                        query = query.Where(t => allowed.Contains(t.FeatureId));
                    }
                    else
                    {
                        query = query.Where(t => t.FeatureId == requestedFeatureId);
                    }
                }

                if (filter.ParentTaskId is int parentId)
                    query = query.Where(t => t.ParentTaskId == parentId);
                else if (!filter.IncludeSubtasks)
                    query = query.Where(t => t.ParentTaskId == null);

                if (filter.ExcludeDone)
                    query = query.Where(t => t.Status != WorkStatus.Done);
                if (filter.Statuses is { Count: > 0 } statuses)
                    query = query.Where(t => statuses.Contains(t.Status));
                if (filter.Priorities is { Count: > 0 } priorities)
                    query = query.Where(t => priorities.Contains(t.Priority));
            }

            var tasks = await query.ToListAsync(ct);
            // Index the hierarchy once; rebuilding it for every listed task is O(N²) on large boards.
            var hierarchyGraph = Services.TaskReadinessEvaluator.IndexProject(
                await LoadProjectHierarchyTasksAsync(db, projectId, ct));
            var readinessByTaskId = new Dictionary<int, Services.TaskReadinessResult>(tasks.Count);
            foreach (var t in tasks)
            {
                readinessByTaskId[t.Id] = Services.TaskReadinessEvaluator.EvaluateInGraph(
                    t,
                    project.ReadinessPolicy,
                    hierarchyGraph);
            }
            var now = DateTime.UtcNow;
            var claimTtl = http.RequestServices.GetService<Services.ClaimTtlSetting>()?.Value ?? Services.ClaimPolicy.DefaultTtl;

            if (hasOptionalFilters)
            {
                tasks = tasks
                    .Where(t =>
                    {
                        var projected = Services.TaskQueryService.ProjectTask(
                            t, now, claimTtl, includeDescription: false, readinessByTaskId.GetValueOrDefault(t.Id));
                        return Services.TaskQueryService.MatchesPostFilters(projected, filter!, t.Description);
                    })
                    .ToList();
            }

            tasks = tasks
                .OrderBy(t => t.Feature.SortOrder)
                .ThenBy(t => t.Feature.Id)
                .ThenBy(TaskOrdering.EffectiveRank)
                .ThenBy(t => t.SortOrder)
                .ThenBy(t => t.Id)
                .ToList();

            return Results.Ok(tasks.Select(t =>
            {
                var isClaimStale = !string.IsNullOrWhiteSpace(t.ClaimedBy)
                    && Services.ClaimPolicy.IsStale(t.ClaimedBy, t.ClaimedAt, now, claimTtl);
                var isClaimActive = !string.IsNullOrWhiteSpace(t.ClaimedBy) && !isClaimStale;
                var activeWorker = Services.ClaimPolicy.ResolveActiveWorker(
                    t.Status, t.Assignee, t.ClaimedBy, t.ClaimedAt, now, claimTtl);

                return new
                {
                    t.Id,
                    t.FeatureId,
                    t.ParentTaskId,
                    FeatureName = t.Feature.Name,
                    t.Name,
                    t.ExecutiveSummary,
                    t.Description,
                    t.Impact,
                    t.Plan,
                    t.PlanUpdatedAt,
                    t.PlanApprovedBy,
                    t.PlanApprovedAt,
                    Status = t.Status.ToString(),
                    Priority = t.Priority.ToString(),
                    t.Assignee,
                    t.ClaimedBy,
                    t.ClaimedAt,
                    IsClaimActive = isClaimActive,
                    IsClaimStale = isClaimStale,
                    ActiveWorker = activeWorker,
                    t.SortOrder,
                    t.CompletionOrder,
                    t.StoryPoints,
                    t.SystemMapViewSlug,
                    t.SystemMapNodeId,
                    t.CardType,
                    t.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(t.RequiredCapabilities),
                    t.PreferredCli,
                    t.CreatedAt,
                    t.UpdatedAt,
                    t.CompletedAt,
                    SubtaskCount = t.Subtasks.Count,
                    SubtaskDoneCount = t.Subtasks.Count(s => s.Completed),
                    AcceptanceCriteriaCount = t.AcceptanceCriteria.Count,
                    AcceptanceCriteriaDoneCount = t.AcceptanceCriteria.Count(c => c.Completed),
                    ExternalLinks = MapExternalWorkItemLinks(t.ExternalLinks),
                    IsBlocked = t.WorkerBlocked || t.Dependencies.Any(d => d.DependsOnTaskItem?.Status != WorkStatus.Done),
                    Readiness = readinessByTaskId.GetValueOrDefault(t.Id)
                };
            }));
        });

        // GET /api/projects/{projectId}/board — tasks grouped by status (for board view)
        app.MapGet("/api/projects/{projectId:int}/board", async (int projectId, AppDbContext db, CancellationToken ct) =>
        {
            var project = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.Name, p.ReadinessPolicy })
                .FirstOrDefaultAsync(ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var tasks = await db.Tasks
                .Where(t => t.Feature.ProjectId == projectId)
                .Include(t => t.Feature)
                .Include(t => t.Subtasks)
                .Include(t => t.AcceptanceCriteria)
                .Include(t => t.Comments)
                .Include(t => t.Dependencies).ThenInclude(d => d.DependsOnTaskItem)
                .Include(t => t.ExternalLinks)
                .AsSplitQuery() // #157: avoid the tasks x subtasks x criteria cartesian blow-up
                .AsNoTracking()
                .ToListAsync(ct);
            tasks = TaskOrdering.Order(tasks).ToList();

            var readinessByTaskId = Services.TaskReadinessEvaluator.EvaluateProject(project.ReadinessPolicy, tasks);
            var board = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var status in Enum.GetValues<WorkStatus>())
            {
                board[status.ToString()] = tasks
                    .Where(t => t.Status == status)
                    .Select(t => new
                    {
                        t.Id,
                        t.FeatureId,
                        t.ParentTaskId,
                        FeatureName = t.Feature.Name,
                        t.Name,
                        t.ExecutiveSummary,
                        t.Description,
                        t.Impact,
                        t.Plan,
                        t.PlanUpdatedAt,
                        t.PlanApprovedBy,
                        t.PlanApprovedAt,
                        Status = t.Status.ToString(),
                        Priority = t.Priority.ToString(),
                        t.Assignee,
                        t.ClaimedBy,
                        t.ClaimedAt,
                        t.SortOrder,
                        t.CompletionOrder,
                        t.StoryPoints,
                        t.SystemMapViewSlug,
                        t.SystemMapNodeId,
                        t.CardType,
                        t.AssignedRole,
                        RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(t.RequiredCapabilities),
                        t.PreferredCli,
                        t.CreatedAt,
                        t.UpdatedAt,
                        t.CompletedAt,
                        SubtaskCount = t.Subtasks.Count,
                        SubtaskDoneCount = t.Subtasks.Count(s => s.Completed),
                        AcceptanceCriteriaCount = t.AcceptanceCriteria.Count,
                        AcceptanceCriteriaDoneCount = t.AcceptanceCriteria.Count(c => c.Completed),
                        ExternalLinks = MapExternalWorkItemLinks(t.ExternalLinks),
                        IsBlocked = t.WorkerBlocked || t.Dependencies.Any(d => d.DependsOnTaskItem?.Status != WorkStatus.Done),
                        Readiness = readinessByTaskId.GetValueOrDefault(t.Id)
                    })
                    .ToList();
            }
            board["project"] = new
            {
                project.Id,
                project.Name,
                ReadinessPolicy = project.ReadinessPolicy.ToString()
            };

            return Results.Ok(board);
        });

        // GET /api/projects/{projectId}/system-map/tickets — linked Kanban tickets for System Map Studio popovers/inspector
        app.MapGet("/api/projects/{projectId:int}/system-map/tickets", async (
            int projectId,
            string? view,
            string? nodeId,
            bool? includeDone,
            string? taskIds,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var project = await db.Projects
                .AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.Name, p.SystemMapSlug })
                .FirstOrDefaultAsync(ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var explicitIds = new HashSet<int>();
            if (!string.IsNullOrWhiteSpace(taskIds))
            {
                foreach (var token in taskIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(token, out var parsedId) || parsedId <= 0)
                        return Results.BadRequest(new { message = "taskIds must be comma-separated positive integers." });
                    explicitIds.Add(parsedId);
                }
            }

            var includeCompleted = includeDone ?? true;
            var trimmedView = string.IsNullOrWhiteSpace(view) ? null : view.Trim();
            var trimmedNodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId.Trim();

            var query = db.Tasks
                .AsNoTracking()
                .Where(t => t.Feature.ProjectId == projectId);

            if (!includeCompleted)
                query = query.Where(t => t.Status != WorkStatus.Done);

            if (trimmedNodeId is not null && explicitIds.Count > 0)
            {
                query = query.Where(t =>
                    (t.SystemMapNodeId == trimmedNodeId
                        && (trimmedView == null || t.SystemMapViewSlug == trimmedView || t.SystemMapViewSlug == null))
                    || explicitIds.Contains(t.Id));
            }
            else if (trimmedNodeId is not null)
            {
                query = query.Where(t =>
                    t.SystemMapNodeId == trimmedNodeId
                    && (trimmedView == null || t.SystemMapViewSlug == trimmedView || t.SystemMapViewSlug == null));
            }
            else if (explicitIds.Count > 0)
            {
                query = query.Where(t => explicitIds.Contains(t.Id));
            }
            else
            {
                query = query.Where(t =>
                    t.SystemMapNodeId != null
                    && (trimmedView == null || t.SystemMapViewSlug == trimmedView || t.SystemMapViewSlug == null));
            }

            var rows = await query
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    t.Status,
                    t.Priority,
                    t.Assignee,
                    t.ClaimedBy,
                    t.FeatureId,
                    FeatureName = t.Feature.Name,
                    t.SystemMapViewSlug,
                    t.SystemMapNodeId,
                    t.UpdatedAt
                })
                .ToListAsync(ct);

            var tickets = rows
                .OrderBy(t => t.Status == WorkStatus.Done ? 1 : 0)
                .ThenByDescending(t => t.Priority)
                .ThenBy(t => t.Id)
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    Status = t.Status.ToString(),
                    Priority = t.Priority.ToString(),
                    t.Assignee,
                    t.ClaimedBy,
                    t.FeatureId,
                    t.FeatureName,
                    t.SystemMapViewSlug,
                    t.SystemMapNodeId,
                    t.UpdatedAt,
                    Url = $"/project/{projectId}?task={t.Id}"
                })
                .ToList();

            return Results.Ok(new
            {
                ProjectId = project.Id,
                ProjectName = project.Name,
                project.SystemMapSlug,
                Count = tickets.Count,
                Tickets = tickets
            });
        });

        // GET /api/projects/{projectId}/system-map/summary — per-node ticket counts & sample tickets for Studio badges
        app.MapGet("/api/projects/{projectId:int}/system-map/summary", async (
            int projectId,
            string? view,
            bool? includeDone,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var project = await db.Projects
                .AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.Name, p.SystemMapSlug })
                .FirstOrDefaultAsync(ct);
            if (project is null)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var includeCompleted = includeDone ?? true;
            var trimmedView = string.IsNullOrWhiteSpace(view) ? null : view.Trim();

            var query = db.Tasks
                .AsNoTracking()
                .Where(t => t.Feature.ProjectId == projectId && t.SystemMapNodeId != null);

            if (!includeCompleted)
                query = query.Where(t => t.Status != WorkStatus.Done);
            if (trimmedView is not null)
                query = query.Where(t => t.SystemMapViewSlug == trimmedView || t.SystemMapViewSlug == null);

            var rows = await query
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    t.Status,
                    t.Priority,
                    t.Assignee,
                    t.ClaimedBy,
                    t.FeatureId,
                    FeatureName = t.Feature.Name,
                    t.SystemMapViewSlug,
                    t.SystemMapNodeId,
                    t.UpdatedAt,
                    IsBlocked = t.Status != WorkStatus.Done
                        && (t.WorkerBlocked || t.Dependencies.Any(d => d.DependsOnTaskItem != null && d.DependsOnTaskItem.Status != WorkStatus.Done))
                })
                .ToListAsync(ct);

            var nodes = rows
                .GroupBy(
                    r => (ViewSlug: r.SystemMapViewSlug ?? trimmedView ?? string.Empty, NodeId: r.SystemMapNodeId!),
                    (key, group) =>
                    {
                        var ordered = group
                            .OrderBy(t => t.Status == WorkStatus.Done ? 1 : 0)
                            .ThenByDescending(t => t.Priority)
                            .ThenBy(t => t.Id)
                            .ToList();

                        return new
                        {
                            key.ViewSlug,
                            key.NodeId,
                            TotalCount = ordered.Count,
                            OpenCount = ordered.Count(t => t.Status is WorkStatus.Backlog or WorkStatus.Todo),
                            InProgressCount = ordered.Count(t => t.Status is WorkStatus.InProgress or WorkStatus.Review),
                            BlockedCount = ordered.Count(t => t.IsBlocked),
                            DoneCount = ordered.Count(t => t.Status == WorkStatus.Done),
                            SampleTickets = ordered.Take(5).Select(t => new
                            {
                                t.Id,
                                t.Name,
                                Status = t.Status.ToString(),
                                Priority = t.Priority.ToString(),
                                t.Assignee,
                                t.ClaimedBy,
                                t.FeatureId,
                                t.FeatureName,
                                t.SystemMapViewSlug,
                                t.SystemMapNodeId,
                                t.UpdatedAt,
                                Url = $"/project/{projectId}?task={t.Id}"
                            }).ToList()
                        };
                    })
                .OrderBy(n => n.ViewSlug, StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(new
            {
                ProjectId = project.Id,
                ProjectName = project.Name,
                project.SystemMapSlug,
                TotalLinkedTasks = rows.Count,
                Nodes = nodes
            });
        });

        // GET /api/tasks/{id} — get one with subtasks
        app.MapGet("/api/tasks/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var task = await db.Tasks
                .Include(t => t.Feature)
                    .ThenInclude(f => f.Project)
                .Include(t => t.Subtasks.OrderBy(s => s.SortOrder))
                .Include(t => t.AcceptanceCriteria.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
                .Include(t => t.Dependencies).ThenInclude(d => d.DependsOnTaskItem)
                .Include(t => t.Comments)
                .Include(t => t.ExternalLinks)
                .AsSplitQuery()
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == id, ct);

            if (task is null)
                return Results.NotFound(new { message = $"Task {id} not found." });

            var projectTasks = await LoadProjectHierarchyTasksAsync(db, task.Feature.ProjectId, ct);
            var readiness = Services.TaskReadinessEvaluator.Evaluate(
                task,
                task.Feature.Project.ReadinessPolicy,
                projectTasks,
                task.AcceptanceCriteria,
                task.Comments);
            var numberedCriteria = Services.TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria);

            return Results.Ok(new
            {
                task.Id,
                task.FeatureId,
                task.ParentTaskId,
                FeatureName = task.Feature.Name,
                task.Name,
                task.ExecutiveSummary,
                task.Description,
                task.Impact,
                task.Plan,
                task.PlanUpdatedAt,
                task.PlanApprovedBy,
                task.PlanApprovedAt,
                Status = task.Status.ToString(),
                Priority = task.Priority.ToString(),
                task.Assignee,
                task.ClaimedBy,
                task.ClaimedAt,
                task.SortOrder,
                task.CompletionOrder,
                task.StoryPoints,
                task.SystemMapViewSlug,
                task.SystemMapNodeId,
                task.CardType,
                task.AssignedRole,
                RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                task.PreferredCli,
                task.RepositoryOverride,
                task.CreatedAt,
                task.UpdatedAt,
                task.CompletedAt,
                IsBlocked = task.WorkerBlocked || task.Dependencies.Any(d => d.DependsOnTaskItem?.Status != WorkStatus.Done),
                Readiness = readiness,
                ExternalLinks = MapExternalWorkItemLinks(task.ExternalLinks),
                Subtasks = task.Subtasks.Select(s => new
                {
                    s.Id,
                    s.ParentSubtaskId,
                    s.Text,
                    s.Completed,
                    s.SortOrder,
                    s.CreatedAt
                }),
                AcceptanceCriteria = numberedCriteria.Select(n => new
                {
                    n.Criterion.Id,
                    n.Code,
                    n.Criterion.Text,
                    n.Criterion.Completed,
                    n.Criterion.SortOrder,
                    n.Criterion.PlanReference,
                    n.Criterion.CreatedAt,
                    n.Criterion.UpdatedAt
                })
            });
        });

        // GET /api/tasks/{id}/context — single-call AI bundle (R-1.6, R-3.4): task + feature
        // breadcrumb + criteria + recursive subtasks + resolved dependencies + recent comments
        // + related requirements + recent activity. Designed so an agent claiming a task can
        // act with full context in one round-trip.
        app.MapGet("/api/tasks/{id:int}/context", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var task = await db.Tasks
                .Include(t => t.Feature).ThenInclude(f => f.Project)
                .Include(t => t.AcceptanceCriteria.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
                .Include(t => t.Subtasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id))
                .Include(t => t.Comments)
                .Include(t => t.ExternalLinks)
                .AsSplitQuery()
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == id, ct);
            if (task is null)
                return Results.NotFound(new { message = $"Task {id} not found." });

            var projectId = task.Feature.ProjectId;
            var projectTasks = await LoadProjectHierarchyTasksAsync(db, projectId, ct);
            var readiness = Services.TaskReadinessEvaluator.Evaluate(
                task,
                task.Feature.Project.ReadinessPolicy,
                projectTasks,
                task.AcceptanceCriteria,
                task.Comments);
            var numberedCriteria = Services.TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria);

            // Recursive subtask materialisation. Pre-build a parent→children index so the
            // tree walk is O(n) instead of the previous O(n²) Where-scan-per-node.
            var subtasksFlat = task.Subtasks.ToList();
            var subtasksByParent = subtasksFlat
                .Where(s => s.ParentSubtaskId.HasValue)
                .GroupBy(s => s.ParentSubtaskId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToList());
            object MapSubtask(Subtask s) => new
            {
                s.Id,
                s.ParentSubtaskId,
                s.Text,
                s.Completed,
                s.SortOrder,
                s.CreatedAt,
                Children = subtasksByParent.TryGetValue(s.Id, out var kids)
                    ? kids.Select(MapSubtask).ToList()
                    : (IReadOnlyList<object>)Array.Empty<object>()
            };
            var subtaskTree = subtasksFlat
                .Where(s => s.ParentSubtaskId == null)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.Id)
                .Select(MapSubtask)
                .ToList();

            // Dependencies — both directions, with names + status of the other side.
            // Stable ordering (Id) so AI agents see deterministic output across runs.
            var deps = await db.TaskDependencies
                .Where(d => d.TaskItemId == id || d.DependsOnTaskItemId == id)
                .Include(d => d.TaskItem)
                .Include(d => d.DependsOnTaskItem)
                .OrderBy(d => d.Id)
                .AsNoTracking()
                .ToListAsync();
            var dependencies = deps.Select(d => new
            {
                d.Id,
                Direction = d.TaskItemId == id ? "DependsOn" : "Blocks",
                Type = d.Type.ToString(),
                Other = d.TaskItemId == id
                    ? new
                    {
                        d.DependsOnTaskItem!.Id,
                        d.DependsOnTaskItem.Name,
                        Status = d.DependsOnTaskItem.Status.ToString(),
                        d.DependsOnTaskItem.ClaimedBy,
                        IsComplete = d.DependsOnTaskItem.Status == WorkStatus.Done
                    }
                    : new
                    {
                        d.TaskItem!.Id,
                        d.TaskItem.Name,
                        Status = d.TaskItem.Status.ToString(),
                        d.TaskItem.ClaimedBy,
                        IsComplete = d.TaskItem.Status == WorkStatus.Done
                    },
                d.CreatedAt
            }).ToList();
            var openBlockerCount = dependencies.Count(x => x.Direction == "DependsOn" && !x.Other.IsComplete);

            // Recent comments (latest first, capped)
            var recentComments = await db.TaskComments
                .Where(c => c.TaskItemId == id)
                .OrderByDescending(c => c.CreatedAt)
                .Take(20)
                .AsNoTracking()
                .Select(c => new
                {
                    c.Id,
                    c.Text,
                    c.Author,
                    Type = c.Type.ToString(),
                    c.CreatedAt
                })
                .ToListAsync();

            // Requirements that link to this task (or to its feature). Project-scope filter
            // guards against cross-project leakage if any inconsistent linkage exists.
            // Sort by Priority ASC so P0 (highest priority) appears first — RequirementPriority
            // is defined as P0, P1, P2 with P0 as the most critical, so the smallest enum
            // value is the most important. (PR #106 had this backwards; it's the bug this fix
            // is correcting.)
            var relatedRequirements = await db.Requirements
                .Where(r => r.ProjectId == projectId
                    && (r.TaskItemId == id || r.FeatureId == task.FeatureId))
                .OrderBy(r => r.Priority).ThenBy(r => r.SortOrder).ThenBy(r => r.Id)
                .AsNoTracking()
                .Select(r => new
                {
                    r.Id,
                    r.Text,
                    r.Description,
                    Priority = r.Priority.ToString(),
                    Status = r.Status.ToString(),
                    Linkage = r.TaskItemId == id ? "Task" : "Feature"
                })
                .ToListAsync();

            // Recent activity touching this task (capped)
            var recentActivity = await db.ActivityEvents
                .Where(e => (e.EntityType == "Task" && e.EntityId == id) || e.TaskId == id || e.RelatedTaskId == id)
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.Id)   // total order — see the note on /api/projects/{id}/activity
                .Take(20)
                .AsNoTracking()
                .Select(e => new
                {
                    e.Id,
                    e.EventType,
                    e.Actor,
                    e.Message,
                    e.BeforeJson,
                    e.AfterJson,
                    OccurredAt = e.CreatedAt
                })
                .ToListAsync();

            return Results.Ok(new
            {
                Task = new
                {
                    task.Id,
                    task.FeatureId,
                    task.Name,
                    task.ExecutiveSummary,
                    task.Description,
                    task.Impact,
                    task.Plan,
                    task.PlanUpdatedAt,
                    task.PlanApprovedBy,
                    task.PlanApprovedAt,
                    Status = task.Status.ToString(),
                    Priority = task.Priority.ToString(),
                    task.Assignee,
                    task.ClaimedBy,
                    task.ClaimedAt,
                    task.SortOrder,
                    task.CompletionOrder,
                    task.StoryPoints,
                    task.SystemMapViewSlug,
                    task.SystemMapNodeId,
                    task.CardType,
                    task.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                    task.PreferredCli,
                    task.RepositoryOverride,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.CompletedAt,
                    ExternalLinks = MapExternalWorkItemLinks(task.ExternalLinks)
                },
                Feature = new
                {
                    task.Feature.Id,
                    task.Feature.Name,
                    ProjectId = projectId,
                    ProjectName = task.Feature.Project.Name
                },
                Readiness = TaskReadinessEvaluator.WithBlockers(readiness, openBlockerCount > 0),
                AcceptanceCriteria = numberedCriteria.Select(n => new
                {
                    n.Criterion.Id,
                    n.Code,
                    n.Criterion.Text,
                    n.Criterion.Completed,
                    n.Criterion.SortOrder,
                    n.Criterion.PlanReference,
                    n.Criterion.CreatedAt,
                    n.Criterion.UpdatedAt
                }),
                Subtasks = subtaskTree,
                Dependencies = dependencies,
                OpenBlockerCount = openBlockerCount,
                IsBlocked = task.WorkerBlocked || openBlockerCount > 0,
                RecentComments = recentComments,
                RelatedRequirements = relatedRequirements,
                RecentActivity = recentActivity
            });
        });

        // POST /api/features/{featureId}/tasks — create (default status: Backlog).
        // Routes through ITaskService.CreateAsync so the Created comment + TaskCreated
        // audit event fire identically whether the REST API, MCP, or a Blazor UI handler
        // creates the task (#88). Enums are validated at the edge to preserve the exact
        // 422 messages; the service re-validates defensively.
        app.MapPost("/api/features/{featureId:int}/tasks", async (int featureId, TaskDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            // Validate status enum. Enum.TryParse alone accepts numeric strings like "999"
            // (any in-range int), so pair it with Enum.IsDefined to reject out-of-range
            // values at the edge — mirroring the PUT /api/tasks/{id} validation exactly.
            WorkStatus? status = null;
            if (dto.Status is not null)
            {
                if (!Enum.TryParse<WorkStatus>(dto.Status, ignoreCase: true, out var parsedStatus)
                    || !Enum.IsDefined(typeof(WorkStatus), parsedStatus))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}" });
                }
                status = parsedStatus;
            }

            // Validate priority enum (same numeric-string guard as status).
            TaskPriority? priority = null;
            if (dto.Priority is not null)
            {
                if (!Enum.TryParse<TaskPriority>(dto.Priority, ignoreCase: true, out var parsedPriority)
                    || !Enum.IsDefined(typeof(TaskPriority), parsedPriority))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}" });
                }
                priority = parsedPriority;
            }

            try
            {
                var create = new Services.TaskCreate(
                    FeatureId: featureId,
                    Name: dto.Name,
                    Description: dto.Description,
                    Status: status,
                    Priority: priority,
                    Assignee: dto.Assignee,
                    SortOrder: dto.SortOrder,
                    CompletionOrder: dto.CompletionOrder,
                    ParentTaskId: dto.ParentTaskId,
                    StoryPoints: dto.StoryPoints,
                    CompletedAt: dto.CompletedAt,
                    ExecutiveSummary: dto.ExecutiveSummary,
                    Impact: dto.Impact,
                    Plan: dto.Plan,
                    OverrideReason: dto.OverrideReason,
                    SystemMapViewSlug: dto.SystemMapViewSlug,
                    SystemMapNodeId: dto.SystemMapNodeId,
                    CardType: dto.CardType,
                    AssignedRole: dto.AssignedRole,
                    RequiredCapabilities: dto.RequiredCapabilities,
                    PreferredCli: dto.PreferredCli);
                var task = await taskSvc.CreateAsync(create, dto.Actor, ct);

                return Results.Created($"/api/tasks/{task.Id}", new
                {
                    task.Id,
                    task.FeatureId,
                    task.ParentTaskId,
                    task.Name,
                    task.ExecutiveSummary,
                    task.Description,
                    task.Impact,
                    task.Plan,
                    task.PlanUpdatedAt,
                    task.PlanApprovedBy,
                    task.PlanApprovedAt,
                    Status = task.Status.ToString(),
                    Priority = task.Priority.ToString(),
                    task.Assignee,
                    task.ClaimedBy,
                    task.ClaimedAt,
                    task.SortOrder,
                    task.CompletionOrder,
                    task.StoryPoints,
                    task.SystemMapViewSlug,
                    task.SystemMapNodeId,
                    task.CardType,
                    task.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                    task.PreferredCli,
                    task.RepositoryOverride,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.CompletedAt
                });
            }
            catch (Services.FeatureNotFoundException)
            {
                return Results.NotFound(new { message = $"Feature {featureId} not found." });
            }
            catch (Services.DefinitionOfReadyNotMetException ex)
            {
                return MapDefinitionOfReadyNotMet(ex);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // POST /api/tasks/{parentTaskId}/child-tasks — create a full child TaskItem nested under parentTaskId
        app.MapPost("/api/tasks/{parentTaskId:int}/child-tasks", async (
            int parentTaskId,
            TaskDto dto,
            AppDbContext db,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            var parentFeatureId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == parentTaskId)
                .Select(t => (int?)t.FeatureId)
                .FirstOrDefaultAsync(ct);
            if (parentFeatureId is null)
                return Results.NotFound(new { message = $"Parent task {parentTaskId} not found." });

            WorkStatus? status = WorkStatus.Todo;
            if (dto.Status is not null)
            {
                if (!Enum.TryParse<WorkStatus>(dto.Status, ignoreCase: true, out var parsedStatus)
                    || !Enum.IsDefined(typeof(WorkStatus), parsedStatus))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}" });
                }
                status = parsedStatus;
            }

            TaskPriority? priority = null;
            if (dto.Priority is not null)
            {
                if (!Enum.TryParse<TaskPriority>(dto.Priority, ignoreCase: true, out var parsedPriority)
                    || !Enum.IsDefined(typeof(TaskPriority), parsedPriority))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}" });
                }
                priority = parsedPriority;
            }

            try
            {
                var task = await taskSvc.CreateAsync(new Services.TaskCreate(
                    FeatureId: parentFeatureId.Value,
                    Name: dto.Name,
                    Description: dto.Description,
                    Status: status,
                    Priority: priority,
                    Assignee: dto.Assignee,
                    SortOrder: dto.SortOrder,
                    CompletionOrder: dto.CompletionOrder,
                    ParentTaskId: parentTaskId,
                    StoryPoints: dto.StoryPoints,
                    ExecutiveSummary: dto.ExecutiveSummary,
                    Impact: dto.Impact,
                    Plan: dto.Plan,
                    OverrideReason: dto.OverrideReason,
                    SystemMapViewSlug: dto.SystemMapViewSlug,
                    SystemMapNodeId: dto.SystemMapNodeId,
                    CardType: dto.CardType,
                    AssignedRole: dto.AssignedRole,
                    RequiredCapabilities: dto.RequiredCapabilities,
                    PreferredCli: dto.PreferredCli), dto.Actor, ct);

                return Results.Created($"/api/tasks/{task.Id}", new
                {
                    task.Id,
                    task.FeatureId,
                    task.ParentTaskId,
                    task.Name,
                    task.ExecutiveSummary,
                    task.Description,
                    task.Impact,
                    task.Plan,
                    task.PlanUpdatedAt,
                    task.PlanApprovedBy,
                    task.PlanApprovedAt,
                    Status = task.Status.ToString(),
                    Priority = task.Priority.ToString(),
                    task.Assignee,
                    task.ClaimedBy,
                    task.ClaimedAt,
                    task.SortOrder,
                    task.CompletionOrder,
                    task.StoryPoints,
                    task.SystemMapViewSlug,
                    task.SystemMapNodeId,
                    task.CardType,
                    task.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                    task.PreferredCli,
                    task.RepositoryOverride,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.CompletedAt
                });
            }
            catch (Services.DefinitionOfReadyNotMetException ex)
            {
                return MapDefinitionOfReadyNotMet(ex);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // POST /api/projects/{projectId}/promote-subtasks & /api/tasks/{taskId}/promote-subtasks
        app.MapPost("/api/projects/{projectId:int}/promote-subtasks", async (
            int projectId,
            string? actor,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            try
            {
                var promotedCount = await taskSvc.PromoteSubtasksToChildTasksAsync(projectId, taskId: null, actor, ct);
                return Results.Ok(new { projectId, promotedCount });
            }
            catch (Services.ProjectNotFoundException)
            {
                return Results.NotFound(new { message = $"Project {projectId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        app.MapPost("/api/tasks/{taskId:int}/promote-subtasks", async (
            int taskId,
            string? actor,
            AppDbContext db,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var projectId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == taskId)
                .Select(t => (int?)t.Feature.ProjectId)
                .FirstOrDefaultAsync(ct);
            if (projectId is null)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            try
            {
                var promotedCount = await taskSvc.PromoteSubtasksToChildTasksAsync(projectId.Value, taskId, actor, ct);
                return Results.Ok(new { projectId = projectId.Value, taskId, promotedCount });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {taskId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // PUT /api/tasks/{id} — update. Routes through ITaskService.UpdateAsync so every
        // field change emits a uniform audit event regardless of caller (#88), and so the
        // whole update — audited fields AND the SortOrder reorder — persists in ONE atomic
        // transaction (#190). SortOrder rides along non-audited: it emits no activity
        // event/comment, and the response still reflects task.SortOrder exactly as before.
        app.MapPut("/api/tasks/{id:int}", async (int id, TaskDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.UnprocessableEntity(new { message = "Name is required." });

            // Validate enums up-front so the service never sees a malformed payload.
            WorkStatus? newStatus = null;
            if (dto.Status is not null)
            {
                if (!Enum.TryParse<WorkStatus>(dto.Status, ignoreCase: true, out var parsed)
                    || !Enum.IsDefined(typeof(WorkStatus), parsed))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}" });
                }
                newStatus = parsed;
            }

            TaskPriority? newPriority = null;
            if (dto.Priority is not null)
            {
                if (!Enum.TryParse<TaskPriority>(dto.Priority, ignoreCase: true, out var parsed)
                    || !Enum.IsDefined(typeof(TaskPriority), parsed))
                {
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}" });
                }
                newPriority = parsed;
            }

            try
            {
                // SortOrder folds into the single service transaction (#190) — it persists
                // atomically with the audited fields, non-audited, in one SaveChanges.
                var update = new Services.TaskUpdate(
                    Name: dto.Name,
                    Description: dto.Description,
                    Status: newStatus,
                    Priority: newPriority,
                    Assignee: dto.Assignee,
                    SortOrder: dto.SortOrder,
                    CompletionOrder: dto.CompletionOrder,
                    ClearCompletionOrder: dto.ClearCompletionOrder,
                    ParentTaskId: dto.ParentTaskId,
                    ClearParentTask: dto.ClearParentTask,
                    StoryPoints: dto.StoryPoints,
                    ClearStoryPoints: dto.ClearStoryPoints,
                    CompletedAt: dto.CompletedAt,
                    ExecutiveSummary: dto.ExecutiveSummary,
                    ClearExecutiveSummary: dto.ClearExecutiveSummary,
                    Impact: dto.Impact,
                    ClearImpact: dto.ClearImpact,
                    Plan: dto.Plan,
                    ClearPlan: dto.ClearPlan,
                    OverrideReason: dto.OverrideReason,
                    SystemMapViewSlug: dto.SystemMapViewSlug,
                    SystemMapNodeId: dto.SystemMapNodeId,
                    CardType: dto.CardType,
                    ClearSystemMapLink: dto.ClearSystemMapLink,
                    AssignedRole: dto.AssignedRole,
                    ClearAssignedRole: dto.ClearAssignedRole,
                    RequiredCapabilities: dto.RequiredCapabilities,
                    ClearRequiredCapabilities: dto.ClearRequiredCapabilities,
                    PreferredCli: dto.PreferredCli,
                    ClearPreferredCli: dto.ClearPreferredCli,
                    MachineId: dto.MachineId,
                    LaneId: dto.LaneId);
                var task = await taskSvc.UpdateAsync(id, update, dto.Actor, ct);

                return Results.Ok(new
                {
                    task.Id,
                    task.FeatureId,
                    task.ParentTaskId,
                    task.Name,
                    task.ExecutiveSummary,
                    task.Description,
                    task.Impact,
                    task.Plan,
                    task.PlanUpdatedAt,
                    task.PlanApprovedBy,
                    task.PlanApprovedAt,
                    Status = task.Status.ToString(),
                    Priority = task.Priority.ToString(),
                    task.Assignee,
                    task.ClaimedBy,
                    task.ClaimedAt,
                    task.SortOrder,
                    task.CompletionOrder,
                    task.StoryPoints,
                    task.SystemMapViewSlug,
                    task.SystemMapNodeId,
                    task.CardType,
                    task.AssignedRole,
                    RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
                    task.PreferredCli,
                    task.RepositoryOverride,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.CompletedAt
                });
            }
            catch (Services.FleetLeaseConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.Holder });
            }
            catch (Services.FleetLeaseRequiredException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (Services.DefinitionOfReadyNotMetException ex)
            {
                return MapDefinitionOfReadyNotMet(ex);
            }
            catch (Services.DefinitionOfDoneNotMetException ex)
            {
                // PUT is a gated path too — without this it would be an unguarded way to Done.
                return Results.UnprocessableEntity(new
                {
                    message = ex.Message,
                    taskId = ex.TaskId,
                    unmetCount = ex.UnmetCount,
                    unmet = ex.Unmet
                });
            }
            catch (ArgumentException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        app.MapPatch("/api/tasks/{id:int}/description", async (int id, TaskDescriptionUpdateDto dto,
            Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                return await taskSvc.UpdateDescriptionIfCurrentAsync(id, dto.ExpectedSha256, dto.Description, dto.Actor, ct)
                    ? Results.NoContent()
                    : Results.Conflict(new { message = "The task description changed. Read the current description before retrying." });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        app.MapPatch("/api/tasks/{id:int}/impact", async (int id, TaskImpactUpdateDto dto,
            Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                return await taskSvc.UpdateImpactIfCurrentAsync(id, dto.ExpectedSha256, dto.Impact, dto.Actor, ct)
                    ? Results.NoContent()
                    : Results.Conflict(new { message = "The task impact changed. Read the current impact before retrying." });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        app.MapPatch("/api/tasks/{id:int}/plan", async (int id, TaskPlanUpdateDto dto,
            Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                return await taskSvc.UpdatePlanIfCurrentAsync(id, dto.ExpectedSha256, dto.Plan, dto.Actor, ct)
                    ? Results.NoContent()
                    : Results.Conflict(new { message = "The task plan changed. Read the current plan before retrying." });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        app.MapPost("/api/tasks/{id:int}/plan/approve", async (int id, ApprovePlanDto? dto,
            AppDbContext db, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                var task = await taskSvc.ApprovePlanAsync(id, dto?.Actor, ct);
                var readiness = await BuildTaskReadinessAsync(db, id, ct);
                return Results.Ok(new
                {
                    id = task.Id,
                    planUpdatedAt = task.PlanUpdatedAt,
                    planApprovedBy = task.PlanApprovedBy,
                    planApprovedAt = task.PlanApprovedAt,
                    readiness
                });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // POST /api/tasks/{id}/claim — lightweight task claim for AI agents and humans.
        // Routes through ITaskService.ClaimAsync so the TaskClaimed audit event is
        // emitted uniformly with UI-driven claims (#88).
        app.MapPost("/api/tasks/{id:int}/claim", async (
            int id,
            ClaimDto dto,
            HttpContext http,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var actor = dto.Actor?.Trim();
            if (string.IsNullOrWhiteSpace(actor))
                return Results.UnprocessableEntity(new { message = "Actor is required." });

            var claimTtl = http.RequestServices.GetService<Services.ClaimTtlSetting>()?.Value
                ?? Services.ClaimPolicy.DefaultTtl;

            try
            {
                var claimedTask = await taskSvc.ClaimAsync(id, actor, ct, dto.AssignToActor);
                return Results.Ok(MapTaskClaimState(claimedTask, claimTtl));
            }
            catch (Services.FleetLeaseRevokedException) { return FleetEndpoints.Revoked(); }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.TaskClaimConflictException ex)
            {
                return Results.Conflict(new
                {
                    message = $"Task {id} is already claimed by {ex.ClaimedBy}.",
                    ex.ClaimedBy,
                    ex.ClaimedAt
                });
            }
        });

        // PATCH /api/tasks/{id}/assignee — assign/unassign a worker, optionally claiming and/or starting work atomically.
        app.MapPatch("/api/tasks/{id:int}/assignee", async (
            int id,
            AssignTaskDto dto,
            HttpContext http,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var claimTtl = http.RequestServices.GetService<Services.ClaimTtlSetting>()?.Value
                ?? Services.ClaimPolicy.DefaultTtl;

            try
            {
                var updated = await taskSvc.AssignAsync(
                    id, dto.Assignee, dto.Actor, dto.Claim, dto.StartWork, dto.OverrideReason, ct);
                return Results.Ok(MapTaskAssignmentState(updated, claimTtl));
            }
            catch (Services.FleetLeaseRevokedException) { return FleetEndpoints.Revoked(); }
            catch (Services.FleetLeaseConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.Holder });
            }
            catch (Services.FleetLeaseRequiredException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.DefinitionOfReadyNotMetException ex)
            {
                return MapDefinitionOfReadyNotMet(ex);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (Services.TaskClaimConflictException ex)
            {
                return Results.Conflict(new
                {
                    message = $"Task {id} is already claimed by {ex.ClaimedBy}.",
                    ex.ClaimedBy,
                    ex.ClaimedAt
                });
            }
        });

        // POST /api/tasks/{id}/release — release a task claimed by the same actor.
        app.MapPost("/api/tasks/{id:int}/release", async (
            int id,
            ClaimDto dto,
            HttpContext http,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var actor = dto.Actor?.Trim();
            if (string.IsNullOrWhiteSpace(actor))
                return Results.UnprocessableEntity(new { message = "Actor is required." });

            var claimTtl = http.RequestServices.GetService<Services.ClaimTtlSetting>()?.Value
                ?? Services.ClaimPolicy.DefaultTtl;

            try
            {
                var releasedTask = await taskSvc.ReleaseAsync(id, actor, ct);
                return Results.Ok(MapTaskClaimState(releasedTask, claimTtl));
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.TaskClaimConflictException ex)
            {
                return Results.Conflict(new
                {
                    message = $"Task {id} is claimed by {ex.ClaimedBy}; only that actor can release it.",
                    ex.ClaimedBy,
                    ex.ClaimedAt
                });
            }
            catch (Services.TaskClaimStateChangedException ex)
            {
                return Results.Conflict(new { message = ex.Message, ex.ClaimedBy, ex.ClaimedAt });
            }
        });

        // DELETE /api/tasks/{id} — delete.
        // Routes through ITaskService.DeleteAsync so the TaskDeleted audit event and the
        // FK-safe child cleanup (leaf-first subtasks + acceptance criteria) are produced
        // uniformly with UI-driven deletes (#88).
        // `actor` is an optional QUERY parameter (`?actor=`), not a request body: a DELETE has no
        // defined body semantics (RFC 9110 §9.3.5), and clients/proxies commonly drop one, so a
        // query parameter is the only reliably-transmitted way to attribute this action — the same
        // choice already made for `GET /api/projects/{id}/next-tasks?actor=&limit=` (see
        // docs/ARCHITECTURE.md's route map). Forwarded RAW — the same thin pass-through as the
        // create/update/status/reassign task routes (e.g. PATCH .../status forwards `dto.Actor` raw,
        // unnormalized); claim and release instead trim the actor and 422 a blank one.
        // Whitespace-only/omitted uses the shared audit boundary's request attribution (header or
        // "api" fallback), keeping normalization in the service layer rather than this route — a
        // caller that wants "mcp-agent" (the wrapper's `delete_task`, or a native tool) supplies it
        // itself.
        app.MapDelete("/api/tasks/{id:int}", async (int id, string? actor, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                await taskSvc.DeleteAsync(id, actor, ct);
                return Results.NoContent();
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ExternalWorkItemConflictException ex)
            {
                return MapExternalWorkItemConflict(ex);
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // PATCH /api/tasks/{id}/status — change status only
        // Routed through ITaskService so the same audit/comment side effects fire
        // whether this endpoint or a Blazor UI handler triggers the change (#88).
        app.MapPatch("/api/tasks/{id:int}/status", async (int id, StatusDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Status))
                return Results.UnprocessableEntity(new { message = "Status is required." });

            if (!Enum.TryParse<WorkStatus>(dto.Status, ignoreCase: true, out var newStatus)
                || !Enum.IsDefined(typeof(WorkStatus), newStatus))
            {
                return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}" });
            }

            try
            {
                var task = await taskSvc.ChangeStatusAsync(id, newStatus, dto.Actor, ct, dto.OverrideReason,
                    dto.MachineId, dto.LaneId);
                return Results.Ok(new
                {
                    task.Id,
                    task.FeatureId,
                    task.Name,
                    Status = task.Status.ToString(),
                    task.UpdatedAt,
                    task.CompletedAt
                });
            }
            catch (Services.FleetLeaseConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.Holder });
            }
            catch (Services.FleetLeaseRequiredException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.DefinitionOfReadyNotMetException ex)
            {
                return MapDefinitionOfReadyNotMet(ex);
            }
            catch (Services.DefinitionOfDoneNotMetException ex)
            {
                return Results.UnprocessableEntity(new
                {
                    message = ex.Message,
                    taskId = ex.TaskId,
                    unmetCount = ex.UnmetCount,
                    unmet = ex.Unmet
                });
            }
            catch (Services.ValidationException ex)
            {
                // The gate also rejects an over-length overrideReason. Without this the PUT
                // endpoint (which already catches ValidationException) would answer 422 while
                // this one answered 500 for the identical input.
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // PATCH /api/tasks/{id}/feature — reassign to different feature.
        // Routes through ITaskService so the project-boundary check (#83) and audit
        // event are produced uniformly with UI-driven reassignments.
        app.MapPatch("/api/tasks/{id:int}/feature", async (int id, ReassignDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
        {
            try
            {
                var task = await taskSvc.ReassignToFeatureAsync(id, dto.FeatureId, dto.Actor, ct);
                return Results.Ok(new
                {
                    task.Id,
                    task.FeatureId,
                    task.Name,
                    Status = task.Status.ToString(),
                    task.UpdatedAt
                });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.FeatureNotFoundException)
            {
                return Results.NotFound(new { message = $"Feature {dto.FeatureId} not found." });
            }
            catch (Services.CrossProjectReassignmentException ex)
            {
                return Results.UnprocessableEntity(new
                {
                    message = "Cannot reassign task across projects.",
                    taskId = ex.TaskId,
                    sourceProjectId = ex.SourceProjectId,
                    targetProjectId = ex.TargetProjectId
                });
            }
        });

        // PATCH /api/tasks/{id}/move-in-folder — reorder siblings, nest into another task folder, or promote to root
        app.MapPatch("/api/tasks/{id:int}/move-in-folder", async (
            int id,
            FolderTaskMoveDto dto,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            try
            {
                var task = await taskSvc.MoveChildTaskAsync(id, dto.ParentTaskId, dto.BeforeTaskId, dto.Actor, ct);
                return Results.Ok(new
                {
                    task.Id,
                    task.FeatureId,
                    task.ParentTaskId,
                    task.Name,
                    Status = task.Status.ToString(),
                    task.SortOrder,
                    task.UpdatedAt
                });
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });
    }

    // ── External Work Item Endpoints (#336) ──────────────────────────

    private static void MapExternalWorkItemEndpoints(this WebApplication app)
    {
        // Immutable node identity survives repository transfers. Sync consults this global lookup
        // before creating a task so a transferred issue can never be projected twice; projectId
        // tells the caller whether an in-project metadata refresh is safe or relocation is needed.
        app.MapGet("/api/external-work-item-links/github/by-node", async (
            string? externalNodeId,
            AppDbContext db,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                RequireText(externalNodeId, "ExternalNodeId");
                var link = await db.ExternalWorkItemLinks
                    .Include(candidate => candidate.Task)
                    .ThenInclude(task => task.Feature)
                    .AsNoTracking()
                    .SingleOrDefaultAsync(candidate =>
                        candidate.Provider == ExternalProvider.GitHub &&
                        candidate.Kind == ExternalLinkKind.Issue &&
                        candidate.State == ExternalLinkState.Active &&
                        candidate.ExternalNodeId == externalNodeId!.Trim(),
                        ct);
                if (link is null)
                {
                    return Results.NotFound(new
                    {
                        message = $"No active GitHub link exists for node '{externalNodeId!.Trim()}'.",
                        externalNodeId = externalNodeId.Trim()
                    });
                }

                return Results.Ok(new ExternalWorkItemNodeLookupResponse(
                    link.Task.Feature.ProjectId,
                    MapExternalWorkItemLink(link)));
            }));

        // Includes quarantined candidates: this is the project-level review surface as well as
        // the authoritative list used by sync. Consumers must inspect State rather than guessing
        // identity from a task title or description.
        app.MapGet("/api/projects/{projectId:int}/external-work-item-links", async (
            int projectId,
            AppDbContext db,
            CancellationToken ct) =>
        {
            if (!await db.Projects.AnyAsync(project => project.Id == projectId, ct))
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var links = await db.ExternalWorkItemLinks
                .Where(link => link.Task.Feature.ProjectId == projectId)
                .OrderBy(link => link.TaskId)
                .ThenBy(link => link.Provider)
                .ThenBy(link => link.Id)
                .AsNoTracking()
                .ToListAsync(ct);

            return Results.Ok(MapExternalWorkItemLinks(links));
        });

        app.MapPost("/api/features/{featureId:int}/external-work-item-projections/github",
            ProjectInboundGitHubIssueEndpointAsync)
            .WithSummary("Atomically project a verified GitHub issue into one board task.")
            .Produces<ExternalWorkItemProjectionResponse>(StatusCodes.Status201Created)
            .Produces<ExternalWorkItemProjectionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity);

        // A verified link is an explicit PUT because (TaskId, Provider) names one durable
        // identity. RegisterVerifiedLinkAsync owns idempotency, uniqueness and ActivityEvent audit.
        app.MapPut("/api/tasks/{taskId:int}/external-work-item-links/github", async (
            int taskId,
            RegisterExternalWorkItemLinkDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                var provider = ParseExternalProvider(dto.Provider);
                RequireGitHubRoute(provider);
                ValidateVerifiedGitHubIssue(
                    dto.RepositoryExternalId,
                    dto.RepositoryOwner,
                    dto.RepositoryName,
                    dto.ExternalNodeId,
                    dto.ExternalNumber,
                    dto.Url);

                var link = await service.RegisterVerifiedLinkAsync(
                    new Services.RegisterExternalWorkItemLinkRequest(
                        taskId,
                        provider,
                        dto.RepositoryExternalId!,
                        dto.RepositoryOwner!,
                        dto.RepositoryName!,
                        dto.ExternalNodeId!,
                        dto.ExternalNumber!.Value,
                        dto.Url!),
                    dto.Actor,
                    ct);

                return Results.Ok(MapExternalWorkItemLink(link));
            }));

        // The merged PR that closed a mirrored issue. Separate from the issue identity PUT so a
        // pull-request row cannot replace the durable issue link.
        app.MapPut("/api/tasks/{taskId:int}/external-work-item-links/github-pull", async (
            int taskId,
            RegisterMergedPullDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });
                var link = await service.RegisterMergedPullAsync(
                    new Services.RegisterMergedPullRequest(
                        taskId,
                        dto.RepositoryExternalId ?? "",
                        dto.RepositoryOwner ?? "",
                        dto.RepositoryName ?? "",
                        dto.ExternalNodeId ?? "",
                        dto.ExternalNumber ?? 0,
                        dto.Url ?? "",
                        dto.PullState ?? ""),
                    dto.Actor,
                    ct);
                return Results.Ok(MapExternalWorkItemLink(link));
            }));

        app.MapDelete("/api/tasks/{taskId:int}/external-work-item-links/github-pull", async (
            int taskId,
            string? actor,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                await service.ClearMergedPullAsync(taskId, actor, ct);
                return Results.NoContent();
            }));

        // Ambiguous legacy candidates are persisted for review, never promoted from mutable text.
        app.MapPost("/api/tasks/{taskId:int}/external-work-item-quarantines/github", async (
            int taskId,
            QuarantineExternalWorkItemDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                var provider = ParseExternalProvider(dto.Provider);
                RequireGitHubRoute(provider);
                RequireText(dto.RepositoryExternalId, "RepositoryExternalId");
                RequireText(dto.RepositoryOwner, "RepositoryOwner");
                RequireText(dto.RepositoryName, "RepositoryName");
                RequireText(dto.Reason, "Reason");
                if (dto.CandidateNumber is <= 0)
                    throw new Services.ValidationException("CandidateNumber must be positive when supplied.");
                if (dto.CandidateUrl is not null)
                    ValidateGitHubIssueUrl(dto.CandidateUrl, dto.CandidateNumber);

                var link = await service.QuarantineAsync(
                    new Services.QuarantineExternalWorkItemRequest(
                        taskId,
                        provider,
                        dto.RepositoryExternalId!,
                        dto.RepositoryOwner!,
                        dto.RepositoryName!,
                        dto.CandidateNumber,
                        dto.CandidateUrl,
                        dto.Reason!),
                    dto.Actor,
                    ct);

                return Results.Ok(MapExternalWorkItemLink(link));
            }));

        // Persist/freeze the exact request before any GitHub call. The response intentionally
        // returns Operation.Body verbatim because it contains the server-generated recovery marker.
        app.MapPost("/api/tasks/{taskId:int}/external-write-operations", async (
            int taskId,
            PrepareExternalWriteOperationDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                var provider = ParseExternalProvider(dto.Provider);
                RequireText(dto.RepositoryExternalId, "RepositoryExternalId");
                RequireText(dto.RepositoryOwner, "RepositoryOwner");
                RequireText(dto.RepositoryName, "RepositoryName");
                RequireText(dto.Title, "Title");
                if (dto.Body is null)
                    throw new Services.ValidationException("Body is required.");
                if (!dto.ExpectedTaskUpdatedAt.HasValue || dto.ExpectedTaskUpdatedAt.Value == default)
                    throw new Services.ValidationException("ExpectedTaskUpdatedAt is required.");

                var lease = await service.PrepareAsync(
                    new Services.PrepareExternalWriteRequest(
                        taskId,
                        provider,
                        dto.RepositoryExternalId!,
                        dto.RepositoryOwner!,
                        dto.RepositoryName!,
                        dto.Title!,
                        dto.Body,
                        dto.MilestoneTitle,
                        dto.Label,
                        dto.ExpectedTaskUpdatedAt!.Value),
                    ct);

                return Results.Created(
                    $"/api/external-write-operations/{lease.Operation.OperationId:D}",
                    MapExternalWriteLease(lease));
            }));

        app.MapGet("/api/external-write-operations/{operationId:guid}", async (
            Guid operationId,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                var operation = await service.GetOperationAsync(operationId, ct);
                if (operation is null)
                    throw new Services.ExternalWriteOperationNotFoundException(operationId);

                return Results.Ok(MapExternalWriteOperation(operation));
            }));

        app.MapPost("/api/external-write-operations/{operationId:guid}/resume", async (
            Guid operationId,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
                Results.Ok(MapExternalWriteLease(await service.ResumeAsync(operationId, ct)))));

        app.MapPost("/api/external-write-operations/{operationId:guid}/dispatch", async (
            Guid operationId,
            ExternalWriteLeaseDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                RequireText(dto.LeaseToken, "LeaseToken");
                var hasManualRetryEvidence =
                    dto.ConfirmationOperationId.HasValue ||
                    dto.ExpectedAttemptCount.HasValue ||
                    dto.ScanComplete.HasValue ||
                    dto.ObservedMatchCount.HasValue ||
                    dto.ObservedRawTargetOccurrenceCount.HasValue ||
                    dto.ScanCompletedAt.HasValue;
                var evidence = hasManualRetryEvidence
                    ? new Services.ManualRetryDispatchEvidence(
                        dto.ConfirmationOperationId ?? Guid.Empty,
                        dto.ExpectedAttemptCount ?? 0,
                        dto.ScanComplete ?? false,
                        dto.ObservedMatchCount ?? -1,
                        dto.ObservedRawTargetOccurrenceCount ?? -1,
                        dto.ScanCompletedAt ?? default)
                    : null;
                var operation = await service.MarkDispatchedAsync(
                    operationId,
                    dto.LeaseToken!,
                    evidence,
                    ct);
                return Results.Ok(MapExternalWriteOperation(operation));
            }));

        app.MapPost("/api/external-write-operations/{operationId:guid}/finalize", async (
            Guid operationId,
            FinalizeExternalWriteOperationDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                RequireText(dto.RepositoryExternalId, "RepositoryExternalId");
                RequireText(dto.RepositoryOwner, "RepositoryOwner");
                RequireText(dto.RepositoryName, "RepositoryName");
                RequireText(dto.ExternalNodeId, "ExternalNodeId");
                if (dto.ExternalNumber is not > 0)
                    throw new Services.ValidationException("ExternalNumber must be positive.");
                ValidateGitHubIssueUrl(
                    dto.Url,
                    dto.ExternalNumber,
                    dto.RepositoryOwner,
                    dto.RepositoryName);

                var link = await service.FinalizeAsync(
                    new Services.FinalizeExternalWriteRequest(
                        operationId,
                        string.IsNullOrWhiteSpace(dto.LeaseToken) ? null : dto.LeaseToken.Trim(),
                        dto.RepositoryExternalId!,
                        dto.RepositoryOwner!,
                        dto.RepositoryName!,
                        dto.ExternalNodeId!,
                        dto.ExternalNumber.Value,
                        dto.Url!),
                    dto.Actor,
                    ct);

                return Results.Ok(MapExternalWorkItemLink(link));
            }));

        app.MapPost("/api/external-write-operations/{operationId:guid}/failure", async (
            Guid operationId,
            ExternalWriteFailureDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                RequireText(dto.LeaseToken, "LeaseToken");
                RequireText(dto.Error, "Error");
                if (!EnumParse.TryParseDefined<Services.ExternalWriteFailureKind>(dto.Kind, out var kind))
                {
                    throw new Services.ValidationException(
                        $"Invalid failure kind: {dto.Kind}. Valid values: " +
                        string.Join(", ", Enum.GetNames<Services.ExternalWriteFailureKind>()));
                }

                var operation = await service.RecordFailureAsync(
                    operationId,
                    dto.LeaseToken!,
                    kind,
                    dto.Error!,
                    ct);
                return Results.Ok(MapExternalWriteOperation(operation));
            }));

        // GitHub exposes no issue-create idempotency key. A complete negative scan therefore
        // remains an operator risk decision, never an automatic state downgrade. This endpoint
        // records that decision only; a separate resume invocation is required before creation.
        app.MapPost("/api/external-write-operations/{operationId:guid}/authorize-ambiguous-retry", async (
            Guid operationId,
            AuthorizeAmbiguousExternalWriteRetryDto? dto,
            Services.IExternalWorkItemService service,
            CancellationToken ct) =>
            await ExecuteExternalWorkItemEndpointAsync(async () =>
            {
                if (dto is null)
                    return Results.BadRequest(new { message = "Request body is required." });

                var operation = await service.AuthorizeAmbiguousRetryAsync(
                    new Services.AuthorizeAmbiguousExternalWriteRetryRequest(
                        operationId,
                        dto.ConfirmationOperationId ?? Guid.Empty,
                        dto.ExpectedAttemptCount ?? 0,
                        dto.ScanComplete ?? false,
                        dto.ObservedMatchCount ?? -1,
                        dto.ObservedRawTargetOccurrenceCount ?? -1,
                        dto.ScanCompletedAt ?? default,
                        dto.Actor ?? string.Empty,
                        dto.Reason ?? string.Empty),
                    ct);
                return Results.Ok(MapExternalWriteOperation(operation));
            }));
    }

    // ── Task Dependency Endpoints ─────────────────────────────────────

    private static void MapTaskDependencyEndpoints(this WebApplication app)
    {
        // GET /api/tasks/{taskId}/dependencies — list dependencies involving a task
        app.MapGet("/api/tasks/{taskId:int}/dependencies", async (int taskId, AppDbContext db) =>
        {
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId);
            if (!taskExists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var dependencies = await db.TaskDependencies
                .Where(d => d.TaskItemId == taskId || d.DependsOnTaskItemId == taskId)
                .Include(d => d.TaskItem)
                .Include(d => d.DependsOnTaskItem)
                .AsNoTracking()
                .OrderBy(d => d.CreatedAt)
                .ToListAsync();

            return Results.Ok(dependencies.Select(MapTaskDependency));
        });

        // GET /api/task-dependencies/{id} — get a single dependency
        app.MapGet("/api/task-dependencies/{id:int}", async (int id, AppDbContext db) =>
        {
            var dependency = await db.TaskDependencies
                .Include(d => d.TaskItem)
                .Include(d => d.DependsOnTaskItem)
                .AsNoTracking()
                .SingleOrDefaultAsync(d => d.Id == id);

            if (dependency is null)
                return Results.NotFound(new { message = $"Task dependency {id} not found." });

            return Results.Ok(MapTaskDependency(dependency));
        });

        // POST /api/tasks/{taskId}/dependencies — create a dependency for a task
        app.MapPost("/api/tasks/{taskId:int}/dependencies", async (
            int taskId,
            TaskDependencyDto dto,
            Services.ITaskDependencyService dependencyService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!EnumParse.TryParseDefined<TaskDependencyType>(dto.Type ?? nameof(TaskDependencyType.DependsOn), out var type))
                return Results.UnprocessableEntity(new { message = $"Invalid dependency type: {dto.Type}. Valid values: {string.Join(", ", Enum.GetNames<TaskDependencyType>())}" });

            var (blockedTaskId, blockingTaskId, missingTaskMessage) = ResolveDependencyTaskIds(taskId, dto, type);
            if (!blockedTaskId.HasValue || !blockingTaskId.HasValue)
                return Results.UnprocessableEntity(new { message = missingTaskMessage });

            if (blockedTaskId.Value == blockingTaskId.Value)
                return Results.UnprocessableEntity(new { message = "A task cannot depend on itself." });

            try
            {
                var created = await dependencyService.CreateAsync(
                    new Services.TaskDependencyCreate(
                        blockedTaskId.Value,
                        blockingTaskId.Value,
                        type),
                    ct);

                return Results.Created(
                    $"/api/task-dependencies/{created.Dependency.Id}",
                    MapTaskDependency(
                        created.Dependency,
                        created.BlockedTaskName,
                        created.BlockingTaskName));
            }
            catch (Services.TaskNotFoundException ex)
            {
                return Results.NotFound(new { message = $"Task {ex.TaskId} not found." });
            }
            catch (Services.TaskDependencyAlreadyExistsException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (Services.StoreBusyException ex)
            {
                return StoreBusy(httpContext, ex);
            }
        });

        // DELETE /api/task-dependencies/{id} — delete a dependency
        app.MapDelete("/api/task-dependencies/{id:int}", async (
            int id, Services.ITaskDependencyService dependencyService, HttpContext httpContext, CancellationToken ct) =>
        {
            try
            {
                if (!await dependencyService.DeleteAsync(id, ct))
                    return Results.NotFound(new { message = $"Task dependency {id} not found." });

                return Results.NoContent();
            }
            catch (Services.StoreBusyException ex)
            {
                return StoreBusy(httpContext, ex);
            }
        });

        static IResult StoreBusy(HttpContext httpContext, Services.StoreBusyException error)
        {
            httpContext.Response.Headers.RetryAfter = "1";
            return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // ── Subtask Endpoints ──────────────────────────────────────────────

    private static void MapSubtaskEndpoints(this WebApplication app)
    {
        // GET /api/tasks/{taskId}/subtasks — list
        app.MapGet("/api/tasks/{taskId:int}/subtasks", async (int taskId, AppDbContext db) =>
        {
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId);
            if (!taskExists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var subtasks = await db.Subtasks
                .Where(s => s.TaskItemId == taskId)
                .AsNoTracking()
                .OrderBy(s => s.SortOrder)
                .ToListAsync();

            return Results.Ok(subtasks.Select(MapSubtask));
        });

        // POST /api/tasks/{taskId}/subtasks — create (optionally nested under parentSubtaskId)
        app.MapPost("/api/tasks/{taskId:int}/subtasks", async (int taskId, SubtaskDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId, ct);
            if (!taskExists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.UnprocessableEntity(new { message = "Text is required." });

            // Validate parent subtask if provided
            if (dto.ParentSubtaskId.HasValue)
            {
                var parentExists = await db.Subtasks.AnyAsync(s => s.Id == dto.ParentSubtaskId.Value && s.TaskItemId == taskId, ct);
                if (!parentExists)
                    return Results.NotFound(new { message = $"Parent subtask {dto.ParentSubtaskId.Value} not found in task {taskId}." });
            }

            var siblingQuery = dto.ParentSubtaskId.HasValue
                ? db.Subtasks.Where(s => s.ParentSubtaskId == dto.ParentSubtaskId.Value)
                : db.Subtasks.Where(s => s.TaskItemId == taskId && s.ParentSubtaskId == null);

            var maxSort = await siblingQuery.MaxAsync(s => (int?)s.SortOrder, ct) ?? -1;

            var subtask = new Subtask
            {
                TaskItemId = taskId,
                ParentSubtaskId = dto.ParentSubtaskId,
                Text = dto.Text.Trim(),
                Completed = dto.Completed ?? false,
                SortOrder = dto.SortOrder ?? maxSort + 1
            };

            db.Subtasks.Add(subtask);
            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Created($"/api/subtasks/{subtask.Id}", new
            {
                subtask.Id,
                subtask.TaskItemId,
                subtask.ParentSubtaskId,
                subtask.Text,
                subtask.Completed,
                subtask.SortOrder,
                subtask.CreatedAt
            });
        });

        // GET /api/subtasks/{id} — get by ID
        app.MapGet("/api/subtasks/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var subtask = await db.Subtasks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (subtask is null)
                return Results.NotFound(new { message = $"Subtask {id} not found." });

            return Results.Ok(MapSubtask(subtask));
        });

        // PUT /api/subtasks/{id} — update
        app.MapPut("/api/subtasks/{id:int}", async (int id, SubtaskDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var subtask = await db.Subtasks.FindAsync([id], ct);
            if (subtask is null)
                return Results.NotFound(new { message = $"Subtask {id} not found." });

            if (dto.Text is not null)
            {
                if (string.IsNullOrWhiteSpace(dto.Text))
                    return Results.UnprocessableEntity(new { message = "Text cannot be empty." });
                subtask.Text = dto.Text.Trim();
            }
            if (dto.Completed.HasValue) subtask.Completed = dto.Completed.Value;
            if (dto.SortOrder.HasValue) subtask.SortOrder = dto.SortOrder.Value;
            if (dto.ParentSubtaskId.HasValue)
            {
                var newParentSubtaskId = dto.ParentSubtaskId.Value == 0 ? (int?)null : dto.ParentSubtaskId.Value;
                if (newParentSubtaskId == id)
                    return Results.UnprocessableEntity(new { message = "A subtask cannot be its own parent." });

                if (newParentSubtaskId.HasValue)
                {
                    var allTaskSubtasks = await db.Subtasks
                        .Where(s => s.TaskItemId == subtask.TaskItemId)
                        .AsNoTracking()
                        .ToListAsync(ct);

                    var parentExists = allTaskSubtasks.Any(s => s.Id == newParentSubtaskId.Value);
                    if (!parentExists)
                        return Results.NotFound(new { message = $"Parent subtask {newParentSubtaskId.Value} not found in task {subtask.TaskItemId}." });

                    if (WouldCreateSubtaskCycle(id, newParentSubtaskId.Value, allTaskSubtasks))
                        return Results.UnprocessableEntity(new { message = "A subtask cannot be moved under one of its descendants." });
                }

                subtask.ParentSubtaskId = newParentSubtaskId;
            }

            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Ok(new
            {
                subtask.Id,
                subtask.TaskItemId,
                subtask.ParentSubtaskId,
                subtask.Text,
                subtask.Completed,
                subtask.SortOrder,
                subtask.CreatedAt
            });
        });

        // DELETE /api/subtasks/{id} — delete
        app.MapDelete("/api/subtasks/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var exists = await db.Subtasks.AnyAsync(s => s.Id == id, ct);
            if (!exists)
                return Results.NotFound(new { message = $"Subtask {id} not found." });

            await KanbanFlow.Services.ProjectGraphDeleter.DeleteSubtaskTreeAsync(db, id, ct);
            await db.SaveChangesWithAuditAsync(ct: ct);
            await transaction.CommitAsync(ct);
            return Results.NoContent();
        });
    }

    // ── Acceptance Criterion Endpoints ─────────────────────────────────────────

    private static void MapAcceptanceCriterionEndpoints(this WebApplication app)
    {
        // GET /api/tasks/{taskId}/acceptance-criteria — list acceptance criteria for a task
        app.MapGet("/api/tasks/{taskId:int}/acceptance-criteria", async (int taskId, AppDbContext db, CancellationToken ct) =>
        {
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId, ct);
            if (!taskExists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var criteria = await db.AcceptanceCriteria
                .Where(c => c.TaskItemId == taskId)
                .AsNoTracking()
                .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
                .ToListAsync(ct);

            var numbered = Services.TaskReadinessEvaluator.NumberCriteria(criteria);
            return Results.Ok(numbered.Select(n => MapAcceptanceCriterion(n.Criterion, n.Code)));
        });

        // POST /api/tasks/{taskId}/acceptance-criteria — create via ITaskService
        app.MapPost("/api/tasks/{taskId:int}/acceptance-criteria", async (
            int taskId,
            AcceptanceCriterionDto dto,
            HttpContext http,
            AppDbContext db,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var actor = ResolveApiActor(http, dto.Actor);
            try
            {
                var criterion = await taskSvc.AddAcceptanceCriterionAsync(
                    taskId,
                    dto.Text ?? string.Empty,
                    dto.SortOrder,
                    dto.Completed ?? false,
                    dto.PlanReference,
                    actor,
                    ct);
                var code = await ResolveCriterionCodeAsync(db, criterion.TaskItemId, criterion.Id, ct);
                return Results.Created($"/api/acceptance-criteria/{criterion.Id}", MapAcceptanceCriterion(criterion, code));
            }
            catch (Services.TaskNotFoundException)
            {
                return Results.NotFound(new { message = $"Task {taskId} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // GET /api/acceptance-criteria/{id} — get by ID
        app.MapGet("/api/acceptance-criteria/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var criterion = await db.AcceptanceCriteria.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (criterion is null)
                return Results.NotFound(new { message = $"Acceptance criterion {id} not found." });

            var code = await ResolveCriterionCodeAsync(db, criterion.TaskItemId, criterion.Id, ct);
            return Results.Ok(MapAcceptanceCriterion(criterion, code));
        });

        // PUT /api/acceptance-criteria/{id} — update via ITaskService (preserves empty-payload no-op and "" -> 422)
        app.MapPut("/api/acceptance-criteria/{id:int}", async (
            int id,
            AcceptanceCriterionDto dto,
            HttpContext http,
            AppDbContext db,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            var actor = ResolveApiActor(http, dto.Actor);
            try
            {
                var criterion = await taskSvc.UpdateAcceptanceCriterionAsync(
                    taskId: 0,
                    criterionId: id,
                    text: dto.Text,
                    completed: dto.Completed,
                    sortOrder: dto.SortOrder,
                    planReference: dto.PlanReference,
                    clearPlanReference: dto.ClearPlanReference,
                    actor: actor,
                    ct: ct);
                var code = await ResolveCriterionCodeAsync(db, criterion.TaskItemId, criterion.Id, ct);
                return Results.Ok(MapAcceptanceCriterion(criterion, code));
            }
            catch (Services.AcceptanceCriterionNotFoundException)
            {
                return Results.NotFound(new { message = $"Acceptance criterion {id} not found." });
            }
            catch (Services.ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
        });

        // DELETE /api/acceptance-criteria/{id} — delete via ITaskService
        app.MapDelete("/api/acceptance-criteria/{id:int}", async (
            int id,
            string? actor,
            HttpContext http,
            Services.ITaskService taskSvc,
            CancellationToken ct) =>
        {
            try
            {
                await taskSvc.DeleteAcceptanceCriterionAsync(
                    taskId: 0,
                    criterionId: id,
                    actor: ResolveApiActor(http, actor),
                    ct: ct);
                return Results.NoContent();
            }
            catch (Services.AcceptanceCriterionNotFoundException)
            {
                return Results.NotFound(new { message = $"Acceptance criterion {id} not found." });
            }
        });
    }

    // ── Requirement Endpoints ─────────────────────────────────────────

    private static void MapRequirementEndpoints(this WebApplication app)
    {
        // GET /api/projects/{projectId}/requirements — list all requirements for a project
        app.MapGet("/api/projects/{projectId:int}/requirements", async (int projectId, AppDbContext db) =>
        {
            var projectExists = await db.Projects.AnyAsync(p => p.Id == projectId);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            var requirements = await db.Requirements
                .Where(r => r.ProjectId == projectId)
                .Include(r => r.Feature)
                .Include(r => r.TaskItem)
                .AsNoTracking()
                .OrderBy(r => r.SortOrder)
                .ToListAsync();

            return Results.Ok(requirements.Select(MapRequirement));
        });

        // POST /api/projects/{projectId}/requirements — create
        app.MapPost("/api/projects/{projectId:int}/requirements", async (int projectId, RequirementDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var projectExists = await db.Projects.AnyAsync(p => p.Id == projectId, ct);
            if (!projectExists)
                return Results.NotFound(new { message = $"Project {projectId} not found." });

            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.UnprocessableEntity(new { message = "Text is required." });

            RequirementPriority priority = RequirementPriority.P1;
            if (dto.Priority is not null && !EnumParse.TryParseDefined<RequirementPriority>(dto.Priority, out priority))
                return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<RequirementPriority>())}" });

            RequirementStatus status = RequirementStatus.Open;
            if (dto.Status is not null && !EnumParse.TryParseDefined<RequirementStatus>(dto.Status, out status))
                return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<RequirementStatus>())}" });

            // Validate feature/task links exist AND belong to this project (#82). Missing → 404,
            // cross-project → 422 (mirrors the CrossProjectReassignmentException convention).
            var linkValidation = await ValidateRequirementLinksScopedAsync(projectId, dto.FeatureId, dto.TaskItemId, db, ct);
            if (MapRequirementLinkError(linkValidation) is { } linkError)
                return linkError;

            var maxSort = await db.Requirements
                .Where(r => r.ProjectId == projectId)
                .MaxAsync(r => (int?)r.SortOrder, ct) ?? -1;

            var requirement = new Requirement
            {
                ProjectId = projectId,
                Text = dto.Text.Trim(),
                Description = dto.Description?.Trim(),
                Priority = priority,
                Status = status,
                // Normalize the 0 "clear-link" sentinel to null so it matches the
                // validator (which skips 0) — persisting a raw 0 would violate the
                // Feature/Task FK (no entity has Id 0) and 500 (#82 regression).
                FeatureId = NormalizeLink(dto.FeatureId),
                TaskItemId = NormalizeLink(dto.TaskItemId),
                SortOrder = dto.SortOrder ?? maxSort + 1
            };

            db.Requirements.Add(requirement);
            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Created($"/api/requirements/{requirement.Id}", new
            {
                requirement.Id,
                requirement.ProjectId,
                requirement.Text,
                requirement.Description,
                Priority = requirement.Priority.ToString(),
                Status = requirement.Status.ToString(),
                requirement.FeatureId,
                requirement.TaskItemId,
                requirement.SortOrder,
                requirement.CreatedAt,
                requirement.UpdatedAt
            });
        });

        // GET /api/requirements/{id} — get by ID
        app.MapGet("/api/requirements/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var requirement = await db.Requirements
                .Include(r => r.Feature)
                .Include(r => r.TaskItem)
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == id, ct);
            if (requirement is null)
                return Results.NotFound(new { message = $"Requirement {id} not found." });

            return Results.Ok(MapRequirement(requirement));
        });

        // PUT /api/requirements/{id} — update
        app.MapPut("/api/requirements/{id:int}", async (int id, RequirementDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var requirement = await db.Requirements.FindAsync([id], ct);
            if (requirement is null)
                return Results.NotFound(new { message = $"Requirement {id} not found." });

            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.UnprocessableEntity(new { message = "Text is required." });

            // Parse each enum ONCE at validation time and reuse the captured value below (#153 — the
            // handler previously validated with `out _` then RE-PARSED via Enum.Parse). EnumParse.TryParseDefined
            // pairs Enum.TryParse with Enum.IsDefined so numeric strings like "99" are rejected (#205),
            // matching the create path and the task endpoints.
            RequirementPriority? newPriority = null;
            if (dto.Priority is not null)
            {
                if (!EnumParse.TryParseDefined<RequirementPriority>(dto.Priority, out var parsedPriority))
                    return Results.UnprocessableEntity(new { message = $"Invalid priority: {dto.Priority}. Valid values: {string.Join(", ", Enum.GetNames<RequirementPriority>())}" });
                newPriority = parsedPriority;
            }

            RequirementStatus? newStatus = null;
            if (dto.Status is not null)
            {
                if (!EnumParse.TryParseDefined<RequirementStatus>(dto.Status, out var parsedStatus))
                    return Results.UnprocessableEntity(new { message = $"Invalid status: {dto.Status}. Valid values: {string.Join(", ", Enum.GetNames<RequirementStatus>())}" });
                newStatus = parsedStatus;
            }

            // Validate feature/task links exist AND belong to this requirement's project (#82).
            // PUT previously applied NO link validation, so it could point a requirement at a
            // non-existent or cross-project feature/task — now identical to POST/PATCH.
            // Missing → 404, cross-project → 422.
            var linkValidation = await ValidateRequirementLinksScopedAsync(requirement.ProjectId, dto.FeatureId, dto.TaskItemId, db, ct);
            if (MapRequirementLinkError(linkValidation) is { } linkError)
                return linkError;

            // Partial update mirrors PUT /api/projects/{id} (#203): only overwrite a field the caller
            // actually sent, and bump UpdatedAt only when something truly changed so a no-op PUT (identical
            // values resent) doesn't churn state. An omitted Description (null) is PRESERVED; an explicit
            // empty/whitespace value clears it (#260) — single-sourced via NormalizeOptionalText. Enums
            // apply only when explicitly provided; 0 clears a link (→ null) via NormalizeLink (#82).
            var changed = false;
            var trimmedText = dto.Text.Trim();
            if (!string.Equals(requirement.Text, trimmedText, StringComparison.Ordinal)) { requirement.Text = trimmedText; changed = true; }
            var nextDescription = NormalizeOptionalText(dto.Description, requirement.Description);
            if (!string.Equals(requirement.Description, nextDescription, StringComparison.Ordinal)) { requirement.Description = nextDescription; changed = true; }
            if (newPriority is not null && requirement.Priority != newPriority.Value) { requirement.Priority = newPriority.Value; changed = true; }
            if (newStatus is not null && requirement.Status != newStatus.Value) { requirement.Status = newStatus.Value; changed = true; }
            if (dto.FeatureId.HasValue) { var next = NormalizeLink(dto.FeatureId); if (requirement.FeatureId != next) { requirement.FeatureId = next; changed = true; } }
            if (dto.TaskItemId.HasValue) { var next = NormalizeLink(dto.TaskItemId); if (requirement.TaskItemId != next) { requirement.TaskItemId = next; changed = true; } }
            if (dto.SortOrder.HasValue && requirement.SortOrder != dto.SortOrder.Value) { requirement.SortOrder = dto.SortOrder.Value; changed = true; }
            if (changed) requirement.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Ok(new
            {
                requirement.Id,
                requirement.ProjectId,
                requirement.Text,
                requirement.Description,
                Priority = requirement.Priority.ToString(),
                Status = requirement.Status.ToString(),
                requirement.FeatureId,
                requirement.TaskItemId,
                requirement.SortOrder,
                requirement.CreatedAt,
                requirement.UpdatedAt
            });
        });

        // DELETE /api/requirements/{id} — delete
        app.MapDelete("/api/requirements/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var requirement = await db.Requirements.FindAsync([id], ct);
            if (requirement is null)
                return Results.NotFound(new { message = $"Requirement {id} not found." });

            db.Requirements.Remove(requirement);
            await db.SaveChangesWithAuditAsync(ct: ct);
            return Results.NoContent();
        });

        // PATCH /api/requirements/{id}/assign — assign to feature or task
        app.MapPatch("/api/requirements/{id:int}/assign", async (int id, RequirementAssignDto dto, AppDbContext db, CancellationToken ct) =>
        {
            var requirement = await db.Requirements.FindAsync([id], ct);
            if (requirement is null)
                return Results.NotFound(new { message = $"Requirement {id} not found." });

            var before = RequirementActivitySnapshot(requirement);

            // Validate feature/task links exist AND belong to this requirement's project (#82)
            // before mutating. A value of 0 clears the link and is skipped by the validator.
            // Missing → 404, cross-project → 422.
            var linkValidation = await ValidateRequirementLinksScopedAsync(requirement.ProjectId, dto.FeatureId, dto.TaskItemId, db, ct);
            if (MapRequirementLinkError(linkValidation) is { } linkError)
                return linkError;

            // 0 clears the link (→ null); a non-zero id was validated above. Same rule as the
            // validator-skip and the create/update paths — single-sourced via NormalizeLink (#82).
            if (dto.FeatureId.HasValue)
                requirement.FeatureId = NormalizeLink(dto.FeatureId);

            if (dto.TaskItemId.HasValue)
                requirement.TaskItemId = NormalizeLink(dto.TaskItemId);

            requirement.UpdatedAt = DateTime.UtcNow;
            // Always emit as a Requirement-typed event so entityType matches the
            // RequirementActivitySnapshot shape. Previously this wrote entityType="Task"/entityId=taskId
            // when assigned to a task, dropping a Requirement-shaped snapshot into the task's activity
            // stream (a different schema than every other "Task" event). The snapshot already carries
            // TaskItemId/FeatureId for consumers that want the link. (#186)
            AddActivityEvent(db, requirement.ProjectId, "Requirement", requirement.Id, null, "RequirementAssigned", before, RequirementActivitySnapshot(requirement), $"Requirement '{requirement.Text}' assignment updated");
            await db.SaveChangesWithAuditAsync(ct: ct);

            return Results.Ok(new
            {
                requirement.Id,
                requirement.ProjectId,
                requirement.Text,
                requirement.FeatureId,
                requirement.TaskItemId,
                requirement.UpdatedAt
            });
        });
    }

    // ── TaskComment Endpoints ────────────────────────────────────────────

    private static void MapTaskCommentEndpoints(this WebApplication app)
    {
        // GET /api/tasks/{taskId}/comments — list comments/activity
        app.MapGet("/api/tasks/{taskId:int}/comments", async (int taskId, AppDbContext db) =>
        {
            var taskExists = await db.Tasks.AnyAsync(t => t.Id == taskId);
            if (!taskExists)
                return Results.NotFound(new { message = $"Task {taskId} not found." });

            var comments = await db.TaskComments
                .Where(c => c.TaskItemId == taskId)
                .AsNoTracking()
                .OrderBy(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.TaskItemId,
                    c.Text,
                    c.Author,
                    Type = c.Type.ToString(),
                    c.CreatedAt
                })
                .ToListAsync();

            return Results.Ok(comments);
        });

        // POST /api/tasks/{taskId}/comments — add comment.
        // Routes through ITaskService so the TaskCommentAdded audit event
        // is emitted uniformly with the Blazor comment writers (#88). Comment-type parsing
        // stays at the edge so the {message, allowedTypes} 422 body remains byte-identical;
        // the typed CommentType is then handed to the service (R3).
        app.MapPost("/api/tasks/{taskId:int}/comments",
            (int taskId, TaskCommentDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
                PostTaskCommentAsync(taskId, dto.Text, dto.Author, dto.Type, githubCommentId: null, taskSvc, ct));

        // Older servers return 404 for the dedicated import route before a comment can be written.
        app.MapPost("/api/tasks/{taskId:int}/comment-imports/github",
            async (int taskId, GitHubCommentImportDto dto, Services.ITaskService taskSvc, CancellationToken ct) =>
            {
                if (dto.GitHubCommentId is null)
                    return Results.UnprocessableEntity(new { message = "githubCommentId is required." });

                return await PostTaskCommentAsync(taskId, dto.Text, dto.Author, dto.Type, dto.GitHubCommentId, taskSvc, ct);
            });

        // DELETE /api/comments/{id}
        app.MapDelete("/api/comments/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var comment = await db.TaskComments.FindAsync([id], ct);
            if (comment is null)
                return Results.NotFound(new { message = $"Comment {id} not found." });

            db.TaskComments.Remove(comment);
            await db.SaveChangesWithAuditAsync(ct: ct);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> PostTaskCommentAsync(
        int taskId, string? text, string? author, string? type, string? githubCommentId,
        Services.ITaskService taskSvc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Results.UnprocessableEntity(new { message = "Text is required." });

        if (!TryParseCommentType(type, out var commentType))
        {
            return Results.UnprocessableEntity(new
            {
                message = $"Invalid comment type '{type}'. Allowed values: {string.Join(", ", AllowedUserCommentTypes)}.",
                allowedTypes = AllowedUserCommentTypes
            });
        }

        try
        {
            TaskComment comment;
            bool? created = null;
            if (githubCommentId is not null)
            {
                (comment, created) = await taskSvc.ImportGitHubCommentAsync(
                    taskId, githubCommentId, text, author, commentType, actor: author, ct);
            }
            else
            {
                comment = await taskSvc.AddCommentAsync(taskId, text, author, commentType, actor: author, ct);
            }

            var response = new TaskCommentResponse(
                comment.Id, comment.TaskItemId, comment.Text, comment.Author, comment.Type.ToString(), comment.CreatedAt, created);
            return created == false
                ? Results.Ok(response)
                : Results.Created($"/api/tasks/{taskId}/comments/{comment.Id}", response);
        }
        catch (Services.TaskNotFoundException)
        {
            return Results.NotFound(new { message = $"Task {taskId} not found." });
        }
        catch (Services.ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
    }

    private sealed record TaskCommentResponse(
        int Id,
        int TaskItemId,
        string Text,
        string? Author,
        string Type,
        DateTime CreatedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Created);

    // ── Helper ─────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions ActivityJsonOptions = new(JsonSerializerDefaults.Web);

    private static object MapActivityEvent(ActivityEvent e) => new
    {
        e.Id,
        e.ProjectId,
        e.EntityType,
        e.EntityId,
        e.EntityKey,
        e.TaskId,
        e.RelatedTaskId,
        e.Actor,
        e.EventType,
        e.BeforeJson,
        e.AfterJson,
        e.Message,
        e.CreatedAt
    };

    private static void AddActivityEvent(AppDbContext db, int projectId, string entityType, int entityId, string? actor, string eventType, object? before, object? after, string? message)
    {
        db.ActivityEvents.Add(new ActivityEvent
        {
            ProjectId = projectId,
            EntityType = entityType,
            EntityId = entityId,
            Actor = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            EventType = eventType,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before, ActivityJsonOptions),
            AfterJson = after is null ? null : JsonSerializer.Serialize(after, ActivityJsonOptions),
            Message = message
        });
    }

    private static object TaskActivitySnapshot(TaskItem task) => new
    {
        task.Id,
        task.FeatureId,
        task.Name,
        task.Description,
        Status = task.Status.ToString(),
        Priority = task.Priority.ToString(),
        task.Assignee,
        task.ClaimedBy,
        task.ClaimedAt,
        task.SortOrder,
        task.CompletedAt
    };

    private static object RequirementActivitySnapshot(Requirement requirement) => new
    {
        requirement.Id,
        requirement.ProjectId,
        requirement.Text,
        requirement.FeatureId,
        requirement.TaskItemId,
        Status = requirement.Status.ToString(),
        Priority = requirement.Priority.ToString()
    };

    /// <summary>
    /// Validates that a requirement's optional Feature/Task links exist AND belong to the
    /// SAME project as the requirement (#82). A linked Feature is checked against its
    /// <see cref="Feature.ProjectId"/>; a linked TaskItem has no direct ProjectId, so its
    /// project is its parent <see cref="Feature.ProjectId"/>. A value of 0 means "clear the
    /// link" and is skipped here (the caller maps 0 → null).
    /// </summary>
    /// <returns>
    /// A <see cref="RequirementLinkValidation"/> distinguishing the outcome so callers can map it
    /// to the right HTTP status: a missing entity → <c>404 NotFound</c>; an entity that exists but
    /// lives in another project → <c>422 UnprocessableEntity</c> (matching the
    /// <c>CrossProjectReassignmentException</c> precedent for the task-move endpoint). Both error
    /// kinds carry an actionable message; <see cref="RequirementLinkValidation.Valid"/> means OK.
    /// </returns>
    internal static async Task<RequirementLinkValidation> ValidateRequirementLinksScopedAsync(
        int projectId, int? featureId, int? taskItemId, AppDbContext db, CancellationToken ct = default)
    {
        if (featureId.HasValue && featureId.Value != 0)
        {
            // Project ids are positive autoincrement values, so a null projection means "no such feature".
            var featureProjectId = await db.Features
                .Where(f => f.Id == featureId.Value)
                .Select(f => (int?)f.ProjectId)
                .FirstOrDefaultAsync(ct);
            if (featureProjectId is null)
                return RequirementLinkValidation.NotFound($"Feature {featureId.Value} not found.");
            if (featureProjectId.Value != projectId)
                return RequirementLinkValidation.CrossProject($"Feature {featureId.Value} does not belong to project {projectId}.");
        }

        if (taskItemId.HasValue && taskItemId.Value != 0)
        {
            // A TaskItem has no ProjectId of its own — its project is its parent Feature's project.
            var taskProjectId = await db.Tasks
                .Where(t => t.Id == taskItemId.Value)
                .Select(t => (int?)t.Feature.ProjectId)
                .FirstOrDefaultAsync(ct);
            if (taskProjectId is null)
                return RequirementLinkValidation.NotFound($"Task {taskItemId.Value} not found.");
            if (taskProjectId.Value != projectId)
                return RequirementLinkValidation.CrossProject($"Task {taskItemId.Value} does not belong to project {projectId}.");
        }

        return RequirementLinkValidation.Valid;
    }

    /// <summary>
    /// Maps a <see cref="RequirementLinkValidation"/> error to the HTTP result the requirement
    /// endpoints return, keeping the create/update/assign paths DRY and on the same status
    /// convention: <c>404 NotFound</c> for a missing entity, <c>422 UnprocessableEntity</c> for an
    /// entity that exists but belongs to another project (mirrors <c>CrossProjectReassignmentException</c>
    /// at the task-move endpoint). Returns <c>null</c> when the validation passed.
    /// </summary>
    private static IResult? MapRequirementLinkError(RequirementLinkValidation validation) => validation.Kind switch
    {
        RequirementLinkErrorKind.NotFound => Results.NotFound(new { message = validation.Message }),
        RequirementLinkErrorKind.CrossProject => Results.UnprocessableEntity(new { message = validation.Message }),
        _ => null
    };

    /// <summary>
    /// Normalizes a requirement Feature/Task link value for persistence: both <c>null</c> and the
    /// <c>0</c> "clear-link" sentinel mean "no link" and become <c>null</c>; any other id is kept
    /// as-is. This MUST agree with <see cref="ValidateRequirementLinksScopedAsync"/>, which skips
    /// <c>0</c> during validation — so the create/update/assign paths persist <c>null</c> rather
    /// than a raw <c>0</c> that would violate the Feature/Task foreign key (no entity has Id 0) and
    /// surface as a 500 (#82 regression).
    /// </summary>
    internal static int? NormalizeLink(int? id) => id is null or 0 ? null : id;

    /// <summary>
    /// Applies a partial-update string field: an omitted value (<paramref name="incoming"/> is null)
    /// PRESERVES <paramref name="current"/>; an explicit empty/whitespace value CLEARS the column to
    /// null; otherwise the trimmed value is used. Single-sources the #203/#260 partial-update rule —
    /// a rename that omits the field must NOT wipe it — so it stays consistent and unit-testable.
    /// </summary>
    internal static string? NormalizeOptionalText(string? incoming, string? current) =>
        incoming is null ? current : (string.IsNullOrWhiteSpace(incoming) ? null : incoming.Trim());

    private static object MapTaskSummary(TaskItem t) => new
    {
        t.Id,
        t.FeatureId,
        t.ParentTaskId,
        t.Name,
        t.ExecutiveSummary,
        t.Description,
        Status = t.Status.ToString(),
        Priority = t.Priority.ToString(),
        t.Assignee,
        t.SortOrder,
        t.CompletionOrder,
        t.StoryPoints,
        t.CardType,
        t.AssignedRole,
        RequiredCapabilities = KanbanFlow.Services.FleetRouting.ParseRequiredCapabilities(t.RequiredCapabilities),
        t.PreferredCli,
        t.CreatedAt,
        t.UpdatedAt,
        t.CompletedAt,
        SubtaskCount = t.Subtasks.Count,
        SubtaskDoneCount = t.Subtasks.Count(s => s.Completed),
        AcceptanceCriteriaCount = t.AcceptanceCriteria.Count,
        AcceptanceCriteriaDoneCount = t.AcceptanceCriteria.Count(c => c.Completed),
        ExternalLinks = MapExternalWorkItemLinks(t.ExternalLinks)
    };

    /// <summary>
    /// Stable, structured projection used by every task-shaped REST payload. Mutable task text is
    /// deliberately absent: external identity comes only from these durable rows (#336).
    /// </summary>
    internal static IReadOnlyList<ExternalWorkItemLinkResponse> MapExternalWorkItemLinks(
        IEnumerable<ExternalWorkItemLink> links) =>
        links
            .OrderBy(link => link.Provider)
            .ThenBy(link => link.Id)
            .Select(link => new ExternalWorkItemLinkResponse(
                link.Id,
                link.TaskId,
                link.Provider.ToString(),
                link.State.ToString(),
                link.RepositoryExternalId,
                link.RepositoryOwner,
                link.RepositoryName,
                link.ExternalNodeId,
                link.ExternalNumber,
                link.Url,
                link.QuarantineReason,
                AsUtc(link.CreatedAt),
                AsUtc(link.UpdatedAt),
                link.Kind.ToString(),
                link.PullState))
            .ToList();

    private static ExternalWorkItemLinkResponse MapExternalWorkItemLink(ExternalWorkItemLink link) =>
        MapExternalWorkItemLinks([link])[0];

    private static ExternalWriteLeaseResponse MapExternalWriteLease(
        Services.ExternalWriteLeaseResult lease) =>
        new(MapExternalWriteOperation(lease.Operation), lease.LeaseToken, lease.SafeToCreate);

    internal static ExternalWriteOperationResponse MapExternalWriteOperation(
        ExternalWriteOperation operation) =>
        new(
            operation.OperationId,
            operation.TaskId,
            operation.ProjectId,
            operation.Provider.ToString(),
            operation.RepositoryExternalId,
            operation.RepositoryOwner,
            operation.RepositoryName,
            operation.Title,
            operation.Body,
            operation.MilestoneTitle,
            operation.Label,
            operation.RequestHash,
            AsUtc(operation.ExpectedTaskUpdatedAt),
            operation.State.ToString(),
            AsUtc(operation.LeaseExpiresAt),
            operation.AttemptCount,
            AsUtc(operation.LastAttemptAt),
            AsUtc(operation.DispatchedAt),
            operation.LastError,
            operation.ResultingExternalNodeId,
            operation.ResultingExternalNumber,
            operation.ResultingUrl,
            AsUtc(operation.CreatedAt),
            AsUtc(operation.UpdatedAt),
            AsUtc(operation.CompletedAt));

    // SQLite restores DateTime values with Kind=Unspecified even though every external-write
    // timestamp is stored as UTC. Stamp that contract at the JSON boundary so JavaScript,
    // PowerShell, and other offset-aware clients never reinterpret a lease in local time.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static DateTime? AsUtc(DateTime? value) =>
        value.HasValue ? AsUtc(value.Value) : null;

    internal static Task<IResult> ProjectInboundGitHubIssueEndpointAsync(
        int featureId,
        ProjectInboundGitHubIssueDto? dto,
        Services.IExternalWorkItemService service,
        CancellationToken ct) => ExecuteExternalWorkItemEndpointAsync(async () =>
        {
            if (dto is null)
                return Results.BadRequest(new { message = "Request body is required." });
            var result = await service.ProjectInboundGitHubIssueAsync(
                ToInboundGitHubIssueRequest(featureId, dto), dto.Actor, ct);
            var response = MapExternalWorkItemProjection(result);
            return result.Created
                ? Results.Created($"/api/tasks/{result.Task.Id}", response)
                : Results.Ok(response);
        });

    internal static Services.ProjectInboundGitHubIssueRequest ToInboundGitHubIssueRequest(
        int featureId, ProjectInboundGitHubIssueDto dto)
    {
        ValidateVerifiedGitHubIssue(dto.RepositoryExternalId, dto.RepositoryOwner,
            dto.RepositoryName, dto.ExternalNodeId, dto.ExternalNumber, dto.Url);
        WorkStatus? status = null;
        TaskPriority? priority = null;
        if (dto.Status is not null)
        {
            if (!EnumParse.TryParseDefined<WorkStatus>(dto.Status, out var parsed))
                throw new Services.ValidationException($"Invalid status: {dto.Status}.");
            status = parsed;
        }
        if (dto.Priority is not null)
        {
            if (!EnumParse.TryParseDefined<TaskPriority>(dto.Priority, out var parsed))
                throw new Services.ValidationException($"Invalid priority: {dto.Priority}.");
            priority = parsed;
        }
        return new(new Services.TaskCreate(featureId, dto.Name!, dto.Description, status,
            priority, dto.Assignee, dto.SortOrder, OverrideReason: dto.OverrideReason), dto.RepositoryExternalId!, dto.RepositoryOwner!,
            dto.RepositoryName!, dto.ExternalNodeId!, dto.ExternalNumber!.Value, dto.Url!);
    }

    internal static ExternalWorkItemProjectionResponse MapExternalWorkItemProjection(
        Services.ExternalWorkItemProjectionResult result) => new(
            new ProjectedTaskResponse(result.Task.Id, result.Task.FeatureId, result.Task.Name,
                result.Task.Description, result.Task.Status.ToString(), result.Task.Priority.ToString(),
                result.Task.Assignee, result.Task.SortOrder),
            MapExternalWorkItemLink(result.Link), result.Created);

    internal static async Task<IResult> ExecuteExternalWorkItemEndpointAsync(
        Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Services.TaskNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message, taskId = ex.TaskId });
        }
        catch (Services.FeatureNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message, featureId = ex.FeatureId });
        }
        catch (Services.ExternalWriteOperationNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message, operationId = ex.OperationId });
        }
        catch (Services.ExternalWorkItemConflictException ex)
        {
            return MapExternalWorkItemConflict(ex);
        }
        catch (Services.DefinitionOfReadyNotMetException ex)
        {
            // Projecting straight into InProgress under an enforced ReadinessPolicy.
            return MapDefinitionOfReadyNotMet(ex);
        }
        catch (Services.ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
    }

    private static IResult MapExternalWorkItemConflict(
        Services.ExternalWorkItemConflictException ex) =>
        Results.Conflict(new
        {
            message = ex.Message,
            conflictCode = ex.ConflictCode,
            ex.TaskId,
            provider = ex.Provider?.ToString(),
            ex.OperationId,
            operationState = ex.OperationState?.ToString(),
            LeaseExpiresAt = AsUtc(ex.LeaseExpiresAt)
        });

    internal static ExternalProvider ParseExternalProvider(string? value)
    {
        var candidate = string.IsNullOrWhiteSpace(value)
            ? nameof(ExternalProvider.GitHub)
            : value.Trim();

        if (!EnumParse.TryParseDefined<ExternalProvider>(candidate, out var provider))
        {
            throw new Services.ValidationException(
                $"Invalid provider: {value}. Valid values: {string.Join(", ", Enum.GetNames<ExternalProvider>())}");
        }

        return provider;
    }

    private static void RequireGitHubRoute(ExternalProvider provider)
    {
        if (provider != ExternalProvider.GitHub)
            throw new Services.ValidationException("The /github route requires provider GitHub.");
    }

    private static void ValidateVerifiedGitHubIssue(
        string? repositoryExternalId,
        string? repositoryOwner,
        string? repositoryName,
        string? externalNodeId,
        int? externalNumber,
        string? url)
    {
        RequireText(repositoryExternalId, "RepositoryExternalId");
        RequireText(repositoryOwner, "RepositoryOwner");
        RequireText(repositoryName, "RepositoryName");
        RequireText(externalNodeId, "ExternalNodeId");
        if (externalNumber is not > 0)
            throw new Services.ValidationException("ExternalNumber must be positive.");

        ValidateGitHubIssueUrl(url, externalNumber, repositoryOwner, repositoryName);
    }

    internal static void ValidateGitHubIssueUrl(
        string? value,
        int? expectedNumber = null,
        string? expectedOwner = null,
        string? expectedRepository = null)
    {
        RequireText(value, "Url");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new Services.ValidationException("Url must be an absolute https://github.com issue URL.");
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();
        if (segments.Length != 4
            || !string.Equals(segments[2], "issues", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(segments[3], out var actualNumber)
            || actualNumber <= 0
            || expectedNumber.HasValue && actualNumber != expectedNumber.Value
            || expectedOwner is not null && !string.Equals(segments[0], expectedOwner.Trim(), StringComparison.OrdinalIgnoreCase)
            || expectedRepository is not null && !string.Equals(segments[1], expectedRepository.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new Services.ValidationException("Url must match the supplied GitHub owner, repository, and issue number.");
        }
    }

    private static void RequireText(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new Services.ValidationException($"{field} is required.");
    }

    // Idea list/single/create/update projection. Field set deliberately matches
    // IdeaService.IdeaActivitySnapshot so REST output and audit snapshots stay aligned.
    private static object MapIdea(Idea idea) => new
    {
        idea.Id,
        idea.Title,
        idea.Body,
        idea.Plan,
        status = idea.Status.ToString(),
        idea.Tags,
        priority = idea.Priority?.ToString(),   // nullable enum
        idea.PromotedProjectId,
        idea.CreatedAt,
        idea.UpdatedAt,
        idea.WorkflowVersion
    };

    // Memory node projection (#224). Enums → strings (no JsonStringEnumConverter in this repo);
    // vector bytes are never serialized — presence + shape only, matching MemoryService's
    // audit-snapshot convention.
    private static object MapMemoryNode(MemoryNode node) => new
    {
        node.Id,
        Type = node.Type.ToString(),
        Scope = node.Scope.ToString(),
        node.ScopeKey,
        node.Content,
        node.Tags,
        node.Source,
        node.Confidence,
        node.CreatedAt,
        node.ValidFrom,
        node.ValidTo,
        node.SupersededById,
        node.AccessCount,
        node.LastAccessedAt,
        HasEmbedding = node.EmbeddingBlob is not null,
        node.EmbeddingDim
    };

    private static readonly string[] AllowedUserCommentTypes =
    [
        nameof(CommentType.Note),
        nameof(CommentType.Decision),
        nameof(CommentType.Question),
        nameof(CommentType.Blocked),
        nameof(CommentType.Handoff),
        nameof(CommentType.Verification),
        nameof(CommentType.Comment)
    ];

    private static bool TryParseCommentType(string? value, out CommentType commentType)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            commentType = CommentType.Note;
            return true;
        }

        if (Enum.TryParse<CommentType>(value.Trim(), ignoreCase: true, out var parsed) &&
            AllowedUserCommentTypes.Any(type => string.Equals(type, parsed.ToString(), StringComparison.Ordinal)))
        {
            commentType = parsed;
            return true;
        }

        commentType = default;
        return false;
    }

    private static object MapTaskDependency(TaskDependency d) => MapTaskDependency(d, d.TaskItem.Name, d.DependsOnTaskItem.Name);

    private static object MapTaskDependency(TaskDependency d, string? taskName, string? dependsOnTaskName) => new
    {
        d.Id,
        d.ProjectId,
        d.TaskItemId,
        TaskName = taskName,
        d.DependsOnTaskItemId,
        DependsOnTaskName = dependsOnTaskName,
        BlockedTaskId = d.TaskItemId,
        BlockingTaskId = d.DependsOnTaskItemId,
        Type = d.Type.ToString(),
        d.CreatedAt
    };

    private static object MapSubtask(Subtask subtask) => new
    {
        subtask.Id,
        subtask.TaskItemId,
        subtask.ParentSubtaskId,
        subtask.Text,
        subtask.Completed,
        subtask.SortOrder,
        subtask.CreatedAt
    };

    private static object MapAcceptanceCriterion(AcceptanceCriterion criterion, string? code = null) => new
    {
        criterion.Id,
        criterion.TaskItemId,
        Code = code,
        criterion.Text,
        criterion.Completed,
        criterion.SortOrder,
        criterion.PlanReference,
        criterion.CreatedAt,
        criterion.UpdatedAt
    };

    private static object MapRequirement(Requirement requirement) => new
    {
        requirement.Id,
        requirement.ProjectId,
        requirement.Text,
        requirement.Description,
        Priority = requirement.Priority.ToString(),
        Status = requirement.Status.ToString(),
        requirement.FeatureId,
        FeatureName = requirement.Feature?.Name,
        requirement.TaskItemId,
        TaskItemName = requirement.TaskItem?.Name,
        requirement.SortOrder,
        requirement.CreatedAt,
        requirement.UpdatedAt
    };

    private static (int? BlockedTaskId, int? BlockingTaskId, string MissingTaskMessage) ResolveDependencyTaskIds(int routeTaskId, TaskDependencyDto dto, TaskDependencyType type)
    {
        if (type == TaskDependencyType.Blocks)
        {
            // For Blocks, the route task is the blocker; require the blocked task via explicit blocked aliases.
            // Do not treat DependsOnTaskItemId as a blocked-task alias because that inverts the relationship.
            var blockedTaskId = dto.BlockedTaskId ?? dto.TaskItemId;
            return (blockedTaskId, routeTaskId, "BlockedTaskId or TaskItemId is required when type is Blocks.");
        }

        // For DependsOn, the route task is blocked by another task; accept the blocking-task aliases only.
        var blockingTaskId = dto.DependsOnTaskItemId ?? dto.BlockingTaskItemId ?? dto.BlockingTaskId;
        return (routeTaskId, blockingTaskId, "DependsOnTaskItemId, BlockingTaskItemId, or BlockingTaskId is required.");
    }

    private static bool WouldCreateFeatureCycle(int featureId, int proposedParentFeatureId, IReadOnlyCollection<Feature> allProjectFeatures)
    {
        var visited = new HashSet<int>();
        var currentParentId = proposedParentFeatureId;

        while (visited.Add(currentParentId))
        {
            if (currentParentId == featureId)
                return true;

            var current = allProjectFeatures.FirstOrDefault(f => f.Id == currentParentId);
            if (current?.ParentFeatureId is not int nextParentId)
                return false;

            currentParentId = nextParentId;
        }

        return false;
    }

    private static bool WouldCreateSubtaskCycle(int subtaskId, int proposedParentSubtaskId, IReadOnlyCollection<Subtask> allTaskSubtasks)
    {
        var visited = new HashSet<int>();
        var currentParentId = proposedParentSubtaskId;

        while (visited.Add(currentParentId))
        {
            if (currentParentId == subtaskId)
                return true;

            var current = allTaskSubtasks.FirstOrDefault(s => s.Id == currentParentId);
            if (current?.ParentSubtaskId is not int nextParentId)
                return false;

            currentParentId = nextParentId;
        }

        return false;
    }

    private static Services.ITaskQueryService ResolveTaskQueryService(IServiceProvider services) =>
        services.GetService<Services.ITaskQueryService>()
        ?? new Services.TaskQueryService(
            services.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            services.GetService<Services.ClaimTtlSetting>());

    private static object MapTaskClaimState(TaskItem task, TimeSpan claimTtl)
    {
        var now = DateTime.UtcNow;
        var isClaimStale = !string.IsNullOrWhiteSpace(task.ClaimedBy)
            && Services.ClaimPolicy.IsStale(task.ClaimedBy, task.ClaimedAt, now, claimTtl);
        var isClaimActive = !string.IsNullOrWhiteSpace(task.ClaimedBy) && !isClaimStale;
        var activeWorker = Services.ClaimPolicy.ResolveActiveWorker(
            task.Status, task.Assignee, task.ClaimedBy, task.ClaimedAt, now, claimTtl);

        return new
        {
            task.Id,
            task.Name,
            task.Assignee,
            task.ClaimedBy,
            task.ClaimedAt,
            IsClaimActive = isClaimActive,
            IsClaimStale = isClaimStale,
            ActiveWorker = activeWorker,
            task.UpdatedAt
        };
    }

    private static object MapTaskAssignmentState(TaskItem task, TimeSpan claimTtl)
    {
        var now = DateTime.UtcNow;
        var isClaimStale = !string.IsNullOrWhiteSpace(task.ClaimedBy)
            && Services.ClaimPolicy.IsStale(task.ClaimedBy, task.ClaimedAt, now, claimTtl);
        var isClaimActive = !string.IsNullOrWhiteSpace(task.ClaimedBy) && !isClaimStale;
        var activeWorker = Services.ClaimPolicy.ResolveActiveWorker(
            task.Status, task.Assignee, task.ClaimedBy, task.ClaimedAt, now, claimTtl);

        return new
        {
            task.Id,
            task.Name,
            Status = task.Status.ToString(),
            task.Assignee,
            task.ClaimedBy,
            task.ClaimedAt,
            IsClaimActive = isClaimActive,
            IsClaimStale = isClaimStale,
            ActiveWorker = activeWorker,
            task.UpdatedAt
        };
    }

    private static bool TryParseTaskQueryFilter(
        IQueryCollection query,
        int? fixedProjectId,
        out Services.TaskQueryFilter? filter,
        out string? errorMessage)
    {
        filter = null;
        errorMessage = null;

        if (!TryParseOptionalInt(query, "projectId", out var parsedProjectId, out errorMessage))
            return false;
        if (parsedProjectId is <= 0)
        {
            errorMessage = "projectId must be a positive integer.";
            return false;
        }

        List<int>? projectIds = null;
        if (query.TryGetValue("projectIds", out var projectIdsRaw))
        {
            projectIds = [];
            foreach (var token in projectIdsRaw
                         .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            {
                if (!int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedId) || parsedId <= 0)
                {
                    errorMessage = $"Invalid projectIds entry '{token}'. Expected positive integers.";
                    return false;
                }
                if (!projectIds.Contains(parsedId))
                    projectIds.Add(parsedId);
            }
        }

        if (!TryParseOptionalInt(query, "featureId", out var featureId, out errorMessage)
            || !TryParseOptionalInt(query, "parentTaskId", out var parentTaskId, out errorMessage)
            || !TryParseOptionalInt(query, "externalNumber", out var externalNumber, out errorMessage)
            || !TryParseOptionalInt(query, "limit", out var limit, out errorMessage)
            || !TryParseOptionalInt(query, "offset", out var offset, out errorMessage))
            return false;

        if (offset is < 0)
        {
            errorMessage = "offset must be 0 or greater.";
            return false;
        }

        if (!TryParseOptionalBool(query, "includeSubfeatures", out var includeSubfeatures, out errorMessage)
            || !TryParseOptionalBool(query, "includeSubtasks", out var includeSubtasks, out errorMessage)
            || !TryParseOptionalBool(query, "exactMatch", out var exactMatch, out errorMessage)
            || !TryParseOptionalBool(query, "unassignedOnly", out var unassignedOnly, out errorMessage)
            || !TryParseOptionalBool(query, "claimedOnly", out var claimedOnly, out errorMessage)
            || !TryParseOptionalBool(query, "activeWorkOnly", out var activeWorkOnly, out errorMessage)
            || !TryParseOptionalBool(query, "includeStaleClaims", out var includeStaleClaims, out errorMessage)
            || !TryParseOptionalBool(query, "excludeDone", out var excludeDone, out errorMessage)
            || !TryParseOptionalBool(query, "isBlocked", out var isBlocked, out errorMessage)
            || !TryParseOptionalBool(query, "hasExternalLink", out var hasExternalLink, out errorMessage)
            || !TryParseOptionalBool(query, "includeDescription", out var includeDescription, out errorMessage)
            || !TryParseOptionalBool(query, "ready", out var ready, out errorMessage)
            || !TryParseOptionalBool(query, "estimated", out var estimated, out errorMessage)
            || !TryParseOptionalBool(query, "planApproved", out var planApproved, out errorMessage))
            return false;

        if (!TryParseEnumList<WorkStatus>(query, "status", out var statuses, out errorMessage))
            return false;
        if (!TryParseEnumList<TaskPriority>(query, "priority", out var priorities, out errorMessage))
            return false;

        if (!TryParseOptionalUtcDateTime(query, "updatedSinceUtc", out var updatedSinceUtc, out errorMessage)
            || !TryParseOptionalUtcDateTime(query, "updatedBeforeUtc", out var updatedBeforeUtc, out errorMessage))
            return false;

        filter = new Services.TaskQueryFilter(
            ProjectId: fixedProjectId ?? parsedProjectId,
            ProjectIds: fixedProjectId.HasValue ? null : projectIds,
            FeatureId: featureId,
            IncludeSubfeatures: includeSubfeatures ?? true,
            ParentTaskId: parentTaskId,
            IncludeSubtasks: includeSubtasks ?? true,
            Assignee: NormalizeOptionalString(query["assignee"].FirstOrDefault()),
            ClaimedBy: NormalizeOptionalString(query["claimedBy"].FirstOrDefault()),
            Worker: NormalizeOptionalString(query["worker"].FirstOrDefault()),
            ExactMatch: exactMatch ?? false,
            UnassignedOnly: unassignedOnly,
            ClaimedOnly: claimedOnly,
            ActiveWorkOnly: activeWorkOnly,
            IncludeStaleClaims: includeStaleClaims ?? false,
            Statuses: statuses,
            ExcludeDone: excludeDone ?? false,
            Priorities: priorities,
            IsBlocked: isBlocked,
            HasExternalLink: hasExternalLink,
            ExternalProvider: NormalizeOptionalString(query["externalProvider"].FirstOrDefault()),
            ExternalNumber: externalNumber,
            ExternalRepo: NormalizeOptionalString(query["externalRepo"].FirstOrDefault()),
            Query: NormalizeOptionalString(query["q"].FirstOrDefault()),
            UpdatedSinceUtc: updatedSinceUtc,
            UpdatedBeforeUtc: updatedBeforeUtc,
            IncludeDescription: includeDescription ?? false,
            SortBy: NormalizeOptionalString(query["sortBy"].FirstOrDefault()),
            SortDir: NormalizeOptionalString(query["sortDir"].FirstOrDefault()),
            Limit: limit ?? Services.TaskQueryService.DefaultLimit,
            Offset: offset ?? 0,
            Ready: ready,
            Estimated: estimated,
            PlanApproved: planApproved);

        return true;
    }

    private static bool TryParseActiveWorkFilter(
        IQueryCollection query,
        int? projectId,
        out Services.ActiveWorkFilter? filter,
        out string? errorMessage)
    {
        filter = null;
        if (!TryParseOptionalBool(query, "exactMatch", out var exactMatch, out errorMessage)
            || !TryParseOptionalBool(query, "includeDone", out var includeDone, out errorMessage))
            return false;

        int? resolvedProjectId = projectId;
        if (!resolvedProjectId.HasValue)
        {
            if (!TryParseOptionalInt(query, "projectId", out resolvedProjectId, out errorMessage))
                return false;
            if (resolvedProjectId is <= 0)
            {
                errorMessage = "projectId must be a positive integer.";
                return false;
            }
        }

        filter = new Services.ActiveWorkFilter(
            ProjectId: resolvedProjectId,
            Worker: NormalizeOptionalString(query["worker"].FirstOrDefault()),
            ExactMatch: exactMatch ?? false,
            IncludeDone: includeDone ?? false);
        return true;
    }

    private static bool TryParseOptionalInt(IQueryCollection query, string key, out int? value, out string? errorMessage)
    {
        value = null;
        errorMessage = null;
        var raw = query[key].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            errorMessage = $"Invalid integer for '{key}': '{raw}'.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseOptionalBool(IQueryCollection query, string key, out bool? value, out string? errorMessage)
    {
        value = null;
        errorMessage = null;
        var raw = query[key].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        if (!bool.TryParse(raw.Trim(), out var parsed))
        {
            errorMessage = $"Invalid boolean for '{key}': '{raw}'. Valid values: true, false.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseOptionalUtcDateTime(IQueryCollection query, string key, out DateTime? value, out string? errorMessage)
    {
        value = null;
        errorMessage = null;
        var raw = query[key].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        if (!DateTimeOffset.TryParse(
                raw.Trim(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            errorMessage = $"Invalid ISO-8601 timestamp for '{key}': '{raw}'.";
            return false;
        }

        value = parsed.UtcDateTime;
        return true;
    }

    private static bool TryParseEnumList<TEnum>(
        IQueryCollection query,
        string key,
        out List<TEnum>? values,
        out string? errorMessage)
        where TEnum : struct, Enum
    {
        values = null;
        errorMessage = null;
        if (!query.TryGetValue(key, out var rawValues))
            return true;

        var parsedList = new List<TEnum>();
        foreach (var token in rawValues
                     .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!Enum.TryParse<TEnum>(token, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                errorMessage = $"Invalid {key} '{token}'. Valid values: {string.Join(", ", Enum.GetNames<TEnum>())}.";
                return false;
            }
            if (!parsedList.Contains(parsed))
                parsedList.Add(parsed);
        }

        if (parsedList.Count > 0)
            values = parsedList;
        return true;
    }

    private static async Task<TaskClaimState?> GetTaskClaimStateOrDefaultAsync(AppDbContext db, int id)
    {
        return await db.Tasks
            .Where(task => task.Id == id)
            .Select(task => new TaskClaimState(task.Id, task.Name, task.ClaimedBy, task.ClaimedAt, task.UpdatedAt))
            .SingleOrDefaultAsync();
    }

    private sealed record TaskClaimState(int Id, string Name, string? ClaimedBy, DateTime? ClaimedAt, DateTime UpdatedAt);

    private static string BuildBlockedTaskReason(TaskItem task, IReadOnlyCollection<TaskItem> unfinishedBlockers)
    {
        var blockerNames = unfinishedBlockers
            .OrderBy(TaskOrdering.EffectiveRank)
            .ThenBy(t => t.SortOrder)
            .ThenBy(t => t.Id)
            .Select(t => $"{t.Name} ({t.Status})");

        return $"{task.Priority} priority task is blocked until {string.Join(", ", blockerNames)} is Done.";
    }

    private static string? NormalizeOptionalString(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseSyncProvider(string? value, out ProjectSyncProvider? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (value is null)
            return true;

        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = ProjectSyncProvider.None;
            return true;
        }

        if (Enum.TryParse<ProjectSyncProvider>(value.Trim(), ignoreCase: true, out var enumValue) && Enum.IsDefined(enumValue))
        {
            parsed = enumValue;
            return true;
        }

        error = $"Invalid SyncProvider '{value}'. Expected None, GitHub, or AzureDevOps.";
        return false;
    }

    private static bool TryParseSyncDirection(string? value, out ProjectSyncDirection? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (value is null)
            return true;

        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = ProjectSyncDirection.LocalOnly;
            return true;
        }

        if (Enum.TryParse<ProjectSyncDirection>(value.Trim(), ignoreCase: true, out var enumValue) && Enum.IsDefined(enumValue))
        {
            parsed = enumValue;
            return true;
        }

        error = $"Invalid SyncDirection '{value}'. Expected LocalOnly or TwoWay.";
        return false;
    }

    private static bool TryNormalizeLocalDocsRootPath(
        string? value,
        IConfiguration? config,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        if (value is null)
            return true;

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return true;

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "LocalDocsRootPath must be an absolute directory path.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "LocalDocsRootPath is not a valid directory path.";
            return false;
        }

        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(fullPath) || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            error = "LocalDocsRootPath cannot be a bare drive or filesystem root.";
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            error = $"LocalDocsRootPath directory '{fullPath}' does not exist.";
            return false;
        }

        if (!Services.ExternalSync.ProjectDocAssetStorage.TryResolveRealPath(fullPath, out var realPath))
        {
            error = "LocalDocsRootPath could not be resolved.";
            return false;
        }

        var realRoot = Path.GetPathRoot(realPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(realPath) || string.Equals(realPath, realRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = "LocalDocsRootPath cannot be a bare drive or filesystem root.";
            return false;
        }

        var (hasAllowedRootConfig, allowedRoots) = Services.Exports.SystemMapSourceHelper.GetConfiguredAllowedDocsRoots(config);
        if (hasAllowedRootConfig && !allowedRoots.Any(r => Services.ExternalSync.ProjectDocAssetStorage.IsWithinDirectory(realPath, r, allowEqual: true)))
        {
            error = "LocalDocsRootPath must be inside a configured allowed root directory.";
            return false;
        }

        normalized = realPath;
        return true;
    }

    private static IResult BuildWikiAssetFileResult(
        HttpContext http,
        string realFilePath,
        string contentType,
        bool downloadOnly)
    {
        http.Response.Headers.CacheControl = "private, max-age=60";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.Headers["Content-Security-Policy"] =
                "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; form-action 'none'; base-uri 'none'";
        }

        return Results.File(
            realFilePath,
            contentType: contentType,
            fileDownloadName: downloadOnly ? Path.GetFileName(realFilePath) : null,
            enableRangeProcessing: true);
    }

    private static object MapTaskAttachmentResponse(TaskAttachment a)
    {
        var isLink = Services.TaskResourceService.IsLinkAttachment(a);
        return new
        {
            a.Id,
            a.TaskItemId,
            a.ExternalAttachmentId,
            a.FileName,
            a.ContentType,
            a.SizeBytes,
            a.SourceUrl,
            IsLink = isLink,
            a.IsInline,
            a.Comment,
            a.CreatedAt,
            Url = isLink ? a.SourceUrl : $"/api/attachments/{a.Id}",
            DownloadUrl = isLink ? null : $"/api/attachments/{a.Id}?download=true"
        };
    }

    private static object MapProjectDocAssetResponse(int projectId, Services.ExternalSync.ProjectDocAssetInfo info) => new
    {
        ProjectId = projectId,
        info.RelativePath,
        info.SizeBytes,
        info.ContentType,
        info.UpdatedAtUtc,
        Url = Services.ExternalSync.ProjectDocAssetStorage.BuildAssetUrl(projectId, info.RelativePath)
    };

    private static string NormalizeDocAssetActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? "api" : actor.Trim();

    private static async Task RecordDocAssetAuditAsync(
        AppDbContext db,
        int projectId,
        string actor,
        string eventType,
        object afterPayload,
        string message,
        CancellationToken ct)
    {
        db.ActivityEvents.Add(new ActivityEvent
        {
            ProjectId = projectId,
            EntityType = "Project",
            EntityId = projectId,
            Actor = actor,
            EventType = eventType,
            AfterJson = System.Text.Json.JsonSerializer.Serialize(afterPayload),
            Message = message
        });
        await db.SaveChangesWithAuditAsync(actor, ct);
    }

    private static IResult MapDefinitionOfReadyNotMet(Services.DefinitionOfReadyNotMetException ex) =>
        Results.UnprocessableEntity(new
        {
            message = ex.Message,
            taskId = ex.TaskId,
            policy = ex.Policy.ToString(),
            unmetCount = ex.UnmetCount,
            missing = ex.Missing,
            readiness = ex.Readiness
        });

    private static bool TryParseReadinessPolicy(string? value, out ReadinessPolicy? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (value is null)
            return true;

        var trimmed = value.Trim();
        if (trimmed.Length == 0
            || !Enum.TryParse<ReadinessPolicy>(trimmed, ignoreCase: true, out var enumValue)
            || !Enum.IsDefined(enumValue))
        {
            error = $"Invalid ReadinessPolicy '{value}'. Expected Off, Warn, Enforce, or EnforceWithApproval.";
            return false;
        }

        parsed = enumValue;
        return true;
    }

    private static string ResolveApiActor(HttpContext http, string? explicitActor)
    {
        if (!string.IsNullOrWhiteSpace(explicitActor))
            return explicitActor.Trim();
        var header = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(header) ? "User" : header.Trim();
    }

    private static async Task<string> ResolveCriterionCodeAsync(
        AppDbContext db,
        int taskId,
        int criterionId,
        CancellationToken ct)
    {
        var siblings = await db.AcceptanceCriteria
            .AsNoTracking()
            .Where(c => c.TaskItemId == taskId)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToListAsync(ct);
        var map = Services.TaskReadinessEvaluator.BuildCriterionCodeMap(siblings);
        return map.GetValueOrDefault(criterionId, "AC-1");
    }

    private static Task<List<TaskItem>> LoadProjectHierarchyTasksAsync(
        AppDbContext db,
        int projectId,
        CancellationToken ct) => Services.TaskService.LoadReadinessHierarchyAsync(db, projectId, ct);

    private static async Task<Services.TaskReadinessResult?> BuildTaskReadinessAsync(
        AppDbContext db,
        int taskId,
        CancellationToken ct)
    {
        var task = await db.Tasks
            .AsNoTracking()
            .Include(t => t.Feature).ThenInclude(f => f.Project)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            return null;

        var projectTasks = await LoadProjectHierarchyTasksAsync(db, task.Feature.ProjectId, ct);
        return Services.TaskReadinessEvaluator.Evaluate(
            task,
            task.Feature.Project.ReadinessPolicy,
            projectTasks,
            task.AcceptanceCriteria,
            task.Comments);
    }
}

// ── DTOs ───────────────────────────────────────────────────────────────

public record ProjectDto(
    string? Name,
    string? Description,
    string? Goals,
    string? Readme,
    string? SyncProvider = null,
    string? SyncDirection = null,
    bool? SyncEnabled = null,
    int? SyncIntervalHours = null,
    string? SyncOrganization = null,
    string? SyncProject = null,
    string? SyncAssigneeFilter = null,
    string? LocalDocsRootPath = null,
    double? TargetVelocityPointsPerDay = null,
    bool? IncludeWeekendsInForecast = null,
    string? RepositoryName = null,
    string? RepositoryUrl = null,
    string? SystemMapStudioUrl = null,
    string? SystemMapSlug = null,
    string? SystemMapSourcePath = null,
    string? Company = null,
    bool? ExcludeUsHolidaysInForecast = null,
    bool ClearTargetVelocity = false,
    string? ReadinessPolicy = null,
    // KF-44: the project's organization. organizationName matches an organization by name or
    // creates it; a blank name or clearOrganization removes the project from its organization.
    int? OrganizationId = null,
    string? OrganizationName = null,
    bool ClearOrganization = false,
    // The project's card types in dropdown order; omitted keeps them, an empty list restores the defaults.
    IReadOnlyList<string?>? CardTypes = null);

public sealed record UpdateProjectVelocityDto(
    double? TargetVelocityPointsPerDay = null,
    bool ClearTargetVelocity = false,
    bool? IncludeWeekendsInForecast = null,
    double? WorkingHoursPerDay = null,
    string? WorkdayStartTime = null,
    bool? ExcludeUsHolidaysInForecast = null,
    string? Actor = null);

public sealed record CreateProjectTimeOffDto(
    string Title,
    string StartDate,
    string? EndDate = null,
    double? HoursOff = null,
    string? Actor = null);

public record FeatureDto(string? Name, string? Description, int? SortOrder, int? ParentFeatureId);

public record TaskDto(
    string? Name,
    string? Description,
    string? Status,
    string? Priority,
    string? Assignee,
    double? SortOrder,
    string? Actor = null,
    double? CompletionOrder = null,
    bool ClearCompletionOrder = false,
    int? ParentTaskId = null,
    bool ClearParentTask = false,
    int? StoryPoints = null,
    bool ClearStoryPoints = false,
    DateTime? CompletedAt = null,
    string? ExecutiveSummary = null,
    bool ClearExecutiveSummary = false,
    string? Impact = null,
    bool ClearImpact = false,
    string? Plan = null,
    bool ClearPlan = false,
    string? OverrideReason = null,
    string? SystemMapViewSlug = null,
    string? SystemMapNodeId = null,
    bool ClearSystemMapLink = false,
    string? CardType = null,
    string? AssignedRole = null,
    bool ClearAssignedRole = false,
    IReadOnlyList<string>? RequiredCapabilities = null,
    bool ClearRequiredCapabilities = false,
    string? PreferredCli = null,
    bool ClearPreferredCli = false,
    string? MachineId = null,
    string? LaneId = null);

public sealed record UpdateAttachmentDto(
    bool? IsInline = null,
    string? Comment = null,
    string? Actor = null);

public sealed record LinkTaskDocumentDto(
    int? DocumentId = null,
    string? Title = null,
    string? Category = null,
    string? Content = null,
    string? Actor = null);

public sealed record TaskLinkDto(
    string Url,
    string? Title = null,
    string? Comment = null,
    string? Actor = null);

public sealed record FolderTaskMoveDto(
    int? ParentTaskId,
    int BeforeTaskId = 0,
    string? Actor = null);

public record TaskDescriptionUpdateDto(string? ExpectedSha256, string? Description, string? Actor = null);

public record TaskImpactUpdateDto(string? ExpectedSha256, string? Impact, string? Actor = null);

public record TaskPlanUpdateDto(string? ExpectedSha256, string? Plan, string? Actor = null);

public sealed record ApprovePlanDto(string? Actor = null);

/// <summary>Complete task content and verified immutable identity for atomic inbound projection.</summary>
public sealed record ProjectInboundGitHubIssueDto(
    string? Name,
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    string? ExternalNodeId,
    int? ExternalNumber,
    string? Url,
    string? Description = null,
    string? Status = null,
    string? Priority = null,
    string? Assignee = null,
    double? SortOrder = null,
    string? Actor = null,
    string? OverrideReason = null);

/// <summary>Current task fields returned without exposing tracked navigation graphs.</summary>
public sealed record ProjectedTaskResponse(int Id, int FeatureId, string Name, string? Description,
    string Status, string Priority, string? Assignee, double SortOrder);

/// <summary>One durable projection; Created is false for an unchanged idempotent replay.</summary>
public sealed record ExternalWorkItemProjectionResponse(
    ProjectedTaskResponse Task, ExternalWorkItemLinkResponse Link, bool Created);

public sealed record RegisterExternalWorkItemLinkDto(
    string? Provider,
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    string? ExternalNodeId,
    int? ExternalNumber,
    string? Url,
    string? Actor = null);

public sealed record RegisterMergedPullDto(
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    string? ExternalNodeId,
    int? ExternalNumber,
    string? Url,
    string? PullState,
    string? Actor = null);

public sealed record QuarantineExternalWorkItemDto(
    string? Provider,
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    int? CandidateNumber,
    string? CandidateUrl,
    string? Reason,
    string? Actor = null);

public sealed record PrepareExternalWriteOperationDto(
    string? Provider,
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    string? Title,
    string? Body,
    string? MilestoneTitle,
    string? Label,
    DateTime? ExpectedTaskUpdatedAt);

public sealed record ExternalWriteLeaseDto(
    string? LeaseToken,
    Guid? ConfirmationOperationId = null,
    int? ExpectedAttemptCount = null,
    bool? ScanComplete = null,
    int? ObservedMatchCount = null,
    int? ObservedRawTargetOccurrenceCount = null,
    DateTimeOffset? ScanCompletedAt = null);

public sealed record FinalizeExternalWriteOperationDto(
    string? LeaseToken,
    string? RepositoryExternalId,
    string? RepositoryOwner,
    string? RepositoryName,
    string? ExternalNodeId,
    int? ExternalNumber,
    string? Url,
    string? Actor = null);

public sealed record ExternalWriteFailureDto(
    string? LeaseToken,
    string? Kind,
    string? Error);

public sealed record AuthorizeAmbiguousExternalWriteRetryDto(
    Guid? ConfirmationOperationId,
    int? ExpectedAttemptCount,
    bool? ScanComplete,
    int? ObservedMatchCount,
    int? ObservedRawTargetOccurrenceCount,
    DateTimeOffset? ScanCompletedAt,
    string? Actor,
    string? Reason);

public sealed record ExternalWorkItemLinkResponse(
    int Id,
    int TaskId,
    string Provider,
    string State,
    string RepositoryExternalId,
    string RepositoryOwner,
    string RepositoryName,
    string? ExternalNodeId,
    int? ExternalNumber,
    string? Url,
    string? QuarantineReason,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string Kind = "Issue",
    string? PullState = null);

public sealed record ExternalWorkItemNodeLookupResponse(
    int ProjectId,
    ExternalWorkItemLinkResponse Link);

public sealed record ExternalWriteLeaseResponse(
    ExternalWriteOperationResponse Operation,
    string LeaseToken,
    bool SafeToCreate);

public sealed record ExternalWriteOperationResponse(
    Guid OperationId,
    int TaskId,
    int ProjectId,
    string Provider,
    string RepositoryExternalId,
    string RepositoryOwner,
    string RepositoryName,
    string Title,
    string Body,
    string? MilestoneTitle,
    string? Label,
    string RequestHash,
    DateTime ExpectedTaskUpdatedAt,
    string State,
    DateTime? LeaseExpiresAt,
    int AttemptCount,
    DateTime? LastAttemptAt,
    DateTime? DispatchedAt,
    string? LastError,
    string? ResultingExternalNodeId,
    int? ResultingExternalNumber,
    string? ResultingUrl,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? CompletedAt);

/// <param name="OverrideReason">
/// Optional. When non-blank, permits a move to <c>Done</c> that the Definition-of-Done gate would
/// otherwise refuse (422), and records why as an audited <c>Verification</c> comment plus a
/// <c>TaskDoneOverridden</c> activity event.
/// </param>
public record StatusDto(string? Status, string? Actor = null, string? OverrideReason = null,
    string? MachineId = null, string? LaneId = null);

public record ClaimDto(string? Actor, bool? AssignToActor = null);

public sealed record AssignTaskDto(
    string? Assignee,
    string? Actor = null,
    bool Claim = false,
    bool StartWork = false,
    string? OverrideReason = null);

public record ReassignDto(int FeatureId, string? Actor = null);

public record SubtaskDto(string? Text, bool? Completed, int? SortOrder, int? ParentSubtaskId);

public record AcceptanceCriterionDto(
    string? Text,
    bool? Completed,
    int? SortOrder,
    string? PlanReference = null,
    bool ClearPlanReference = false,
    string? Actor = null);

/// <summary>
/// The kind of failure produced by <see cref="ApiEndpoints.ValidateRequirementLinksScopedAsync"/>,
/// used to pick the HTTP status: <see cref="None"/> = valid; <see cref="NotFound"/> = the linked
/// Feature/Task does not exist (→ 404); <see cref="CrossProject"/> = it exists but belongs to a
/// different project (→ 422).
/// </summary>
internal enum RequirementLinkErrorKind
{
    None,
    NotFound,
    CrossProject
}

/// <summary>
/// Result of validating a requirement's Feature/Task links (#82). Distinguishes "not found" from
/// "exists but cross-project" so the create/update/assign endpoints can return the matching status
/// (404 vs 422) while sharing a single validator.
/// </summary>
internal readonly record struct RequirementLinkValidation(RequirementLinkErrorKind Kind, string? Message)
{
    /// <summary>The links are absent or in-project — no error.</summary>
    public static readonly RequirementLinkValidation Valid = new(RequirementLinkErrorKind.None, null);

    /// <summary>The linked Feature/Task does not exist (caller returns 404).</summary>
    public static RequirementLinkValidation NotFound(string message) => new(RequirementLinkErrorKind.NotFound, message);

    /// <summary>The linked Feature/Task exists but belongs to another project (caller returns 422).</summary>
    public static RequirementLinkValidation CrossProject(string message) => new(RequirementLinkErrorKind.CrossProject, message);

    /// <summary><c>true</c> when there is no error.</summary>
    public bool IsValid => Kind == RequirementLinkErrorKind.None;
}

public record RequirementDto(string? Text, string? Description, string? Priority, string? Status, int? FeatureId, int? TaskItemId, int? SortOrder);

public record RequirementAssignDto(int? FeatureId, int? TaskItemId);

public record TaskCommentDto(string? Text, string? Author, string? Type);

public record GitHubCommentImportDto(
    string? Text,
    string? Author,
    string? Type,
    [property: JsonPropertyName("githubCommentId")] string? GitHubCommentId);

public record TaskDependencyDto(int? TaskItemId, int? BlockedTaskId, int? DependsOnTaskItemId, int? BlockingTaskItemId, int? BlockingTaskId, string? Type);

// Idea inbox DTOs (#180). Priority/Status are freeform strings parsed at the edge:
// the repo has no JsonStringEnumConverter, so typed enum fields can't bind from JSON
// strings like "High"/"Triaging" (they'd 400). This mirrors the /api/tasks/{id}/status
// convention — accept the enum as a string and parse it manually.
public record IdeaCreateDto(string Title, string? Body, string? Plan, string? Tags, string? Priority, string? Actor);

public record IdeaUpdateDto(string? Title, string? Body, string? Plan, string? Status, string? Tags, string? Priority, string? Actor, int? ExpectedWorkflowVersion = null, bool? ClearPriority = null);

public record IdeaPromoteDto(string? Actor);

// Remember payload (#224). Type/Scope arrive as strings and are parsed at the edge (422 on a
// present-but-invalid value); null Type/Scope/ScopeKey take the documented defaults
// (Semantic / Agent / "knowledge-graph"). Actor is recorded in the audit trail by the service.
public record MemoryCreateDto(string Content, string? Type, string? Scope, string? ScopeKey, string? Tags, string? Source, double? Confidence, string? Actor);

public record CreateProjectDocumentDto(string Title, string? Category = null, string? Content = null, bool? IsPinned = null, int? SortOrder = null, int? ParentDocumentId = null, bool? IsFolder = null);

public record UpdateProjectDocumentDto(string? Title = null, string? Category = null, string? Content = null, bool? IsPinned = null, int? SortOrder = null, int? ParentDocumentId = null, bool? ClearParent = null, bool? IsFolder = null);
