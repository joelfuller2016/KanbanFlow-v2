using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Default <see cref="ITaskService"/> implementation. Uses
/// <see cref="IDbContextFactory{AppDbContext}"/> so each call gets its own
/// short-lived <see cref="AppDbContext"/> — safe for concurrent Blazor Server
/// circuits and Minimal API requests alike.
/// </summary>
/// <param name="claimTtl">
/// How long a task claim stays fresh before another actor may take it over (#429). Optional so
/// the ~850 existing <c>new TaskService(factory)</c> call sites keep compiling and keep the
/// production default; tests inject a short TTL rather than sleeping in real time.
/// </param>
/// <param name="clock">
/// Optional clock function. Defaults to <see cref="DateTime.UtcNow"/>. Injected for
/// deterministic testing so audit-age assertions do not depend on wall-clock sampling.
/// </param>
public sealed partial class TaskService(
    IDbContextFactory<AppDbContext> dbFactory,
    TimeSpan? claimTtl = null,
    Func<DateTime>? clock = null) : ITaskService
{
    // ClaimPolicy.ValidateTtl, not a local `<= Zero` check: the upper bound was missing here, so
    // `new TaskService(factory, TimeSpan.MaxValue)` constructed fine and then threw on the next
    // claim from inside StaleCutoff. One validator, every entry point. (codex, PR #435 round 3.)
    private readonly TimeSpan _claimTtl = ValidatedTtl(claimTtl);

    private static TimeSpan ValidatedTtl(TimeSpan? claimTtl)
    {
        if (claimTtl is not { } t) return ClaimPolicy.DefaultTtl;
        ClaimPolicy.ValidateTtl(t, nameof(claimTtl));
        return t;
    }

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    internal static readonly JsonSerializerOptions ActivityJsonOptions = new(JsonSerializerDefaults.Web);

    internal static object TaskActivitySnapshot(TaskItem task) => new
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
        task.LeaseExpiresAt,
        // Keep the retained worker log on the task row. Copying the body into every
        // BeforeJson/AfterJson would duplicate an unbounded diagnostic blob.
        HasLastWorkerLog = !string.IsNullOrEmpty(task.LastWorkerLog),
        LastWorkerLogLineCount = string.IsNullOrEmpty(task.LastWorkerLog)
            ? 0
            : task.LastWorkerLog.Count(c => c == '\n') + 1,
        LastWorkerLogSha256 = ComputeLastWorkerLogSha256(task.LastWorkerLog),
        task.SortOrder,
        task.CompletionOrder,
        task.StoryPoints,
        task.SystemMapViewSlug,
        task.SystemMapNodeId,
        task.CardType,
        task.AssignedRole,
        task.RequiredCapabilities,
        task.PreferredCli,
        task.RepositoryOverride,
        task.CompletedAt
    };

    internal static string? ComputeLastWorkerLogSha256(string? log) =>
        string.IsNullOrEmpty(log)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(log))).ToLowerInvariant();

    private static DateTime NormalizeCompletedAt(DateTime dt) =>
        dt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : dt.ToUniversalTime();

    // A worker lease is only meaningful while the card is InProgress. Leaving that
    // status (Review, Done, Todo, …) must drop LeaseExpiresAt so stall recovery
    // cannot treat finished work as a missed heartbeat.
    private static void ClearWorkerLeaseWhenLeavingInProgress(TaskItem task, WorkStatus oldStatus)
    {
        if (oldStatus == WorkStatus.InProgress && task.Status != WorkStatus.InProgress)
            task.LeaseExpiresAt = null;
    }

    /// <summary>
    /// Definition-of-Done gate. Returns the unmet acceptance criteria when the caller supplied a
    /// valid override (so the caller can audit it); returns empty when the transition is clean;
    /// throws <see cref="DefinitionOfDoneNotMetException"/> when the transition must be refused.
    /// </summary>
    /// <remarks>
    /// Shared by <em>every</em> path that can reach <see cref="WorkStatus.Done"/> —
    /// <see cref="ChangeStatusAsync"/>, <see cref="MoveOnBoardAsync"/>, <see cref="ToggleDoneAsync"/>
    /// and <see cref="UpdateAsync"/>. Gating only the obvious one would leave drag-to-Done, the
    /// toggle and a plain field update as unguarded ways around it.
    /// <para>
    /// A task with zero acceptance criteria is never gated, and <c>Done → Done</c> never fires
    /// (the <paramref name="oldStatus"/> check), so the gate applies strictly to a transition
    /// <em>into</em> Done on a task that has criteria.
    /// </para>
    /// </remarks>
    private static async Task<IReadOnlyList<string>> GateDoneTransitionAsync(
        AppDbContext db, int taskId, WorkStatus oldStatus, WorkStatus newStatus,
        string? overrideReason, CancellationToken ct)
    {
        if (newStatus != WorkStatus.Done || oldStatus == WorkStatus.Done)
            return [];

        var unmet = await db.AcceptanceCriteria
            .Where(c => c.TaskItemId == taskId && !c.Completed)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .Select(c => c.Text)
            .ToListAsync(ct);

        if (unmet.Count == 0)
            return [];

        // Whitespace is not an override — otherwise " " silently defeats the gate.
        if (string.IsNullOrWhiteSpace(overrideReason))
            throw new DefinitionOfDoneNotMetException(taskId, unmet);

        // The reason arrives from untrusted edges (REST body, MCP argument) and is persisted
        // TWICE — into TaskComment.Text and into the activity event's AfterJson and Message — so
        // an unbounded string is written to three columns. Bound it at the gate, where every
        // caller passes through, rather than at each edge.
        if (overrideReason.Trim().Length > MaxOverrideReasonLength)
            throw new ValidationException(
                $"Override reason must be {MaxOverrideReasonLength} characters or fewer.");

        return unmet;
    }

    /// <summary>Upper bound for an audited override reason (Definition of Done / Definition of Ready).</summary>
    private const int MaxOverrideReasonLength = 1000;
    internal const int MaxImpactLength = 2000;
    internal const int MaxCriterionTextLength = 1000;
    internal const int MaxPlanReferenceLength = 64;
    private const int MaxPlanApprovedByLength = 100;

    /// <summary>
    /// Definition-of-Ready gate. Runs inside the caller's <c>BEGIN IMMEDIATE</c> transaction
    /// BEFORE reading project policy, criteria, story points, hierarchy, or verification comments.
    /// Fires on every transition into <see cref="WorkStatus.InProgress"/> from another status
    /// (Backlog, Todo, Review or Done) under <see cref="ReadinessPolicy.Enforce"/> or
    /// <see cref="ReadinessPolicy.EnforceWithApproval"/>. Gating only Backlog/Todo would let a task
    /// start unchecked by passing through Review or Done first.
    /// </summary>
    private static async Task<(TaskReadinessResult? Readiness, bool WasOverridden)> GateStartTransitionAsync(
        AppDbContext db,
        TaskItem task,
        int projectId,
        WorkStatus oldStatus,
        WorkStatus newStatus,
        string? overrideReason,
        CancellationToken ct)
    {
        if (newStatus != WorkStatus.InProgress || oldStatus == WorkStatus.InProgress)
            return (null, false);

        // This is a hard ordering constraint, independent of advisory plan checks.
        // Read persisted blockers inside the same write lock as the status change.
        if (task.Id > 0 && await db.TaskDependencies.AsNoTracking().AnyAsync(
            edge => edge.TaskItemId == task.Id && !db.Tasks.Any(blocker =>
                blocker.Id == edge.DependsOnTaskItemId && blocker.Feature.ProjectId == projectId
                && blocker.Status == WorkStatus.Done), ct))
            throw new ValidationException("Complete the dependency blockers before starting this task.");

        var policy = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.ReadinessPolicy)
            .FirstOrDefaultAsync(ct);

        if (policy is not (ReadinessPolicy.Enforce or ReadinessPolicy.EnforceWithApproval))
            return (null, false);

        // This runs while the write lock is held, so read only what the checks use: the hierarchy
        // columns for inheritance, approval and effort rollups, plus this task's own persisted
        // criteria and comments. Ancestors' and children's criteria and comments never count.
        var projectTasks = await LoadReadinessHierarchyAsync(db, projectId, ct);
        IReadOnlyCollection<AcceptanceCriterion> criteria = task.AcceptanceCriteria;
        IReadOnlyCollection<TaskComment> comments = task.Comments;
        if (task.Id > 0)
        {
            criteria = await db.AcceptanceCriteria.AsNoTracking().Where(c => c.TaskItemId == task.Id).ToListAsync(ct);
            comments = await db.TaskComments.AsNoTracking().Where(c => c.TaskItemId == task.Id).ToListAsync(ct);
        }

        var readiness = TaskReadinessEvaluator.Evaluate(task, policy, projectTasks, criteria, comments);

        if (readiness.IsReady)
            return (readiness, false);

        if (string.IsNullOrWhiteSpace(overrideReason))
            throw new DefinitionOfReadyNotMetException(task.Id, task.Name, readiness);

        if (overrideReason.Trim().Length > MaxOverrideReasonLength)
            throw new ValidationException(
                $"Override reason must be {MaxOverrideReasonLength} characters or fewer.");

        return (readiness, true);
    }

    /// <summary>
    /// The project's tasks with only the columns readiness reads from ancestors and children
    /// (inheritance, plan approval, effort rollups): no criteria or comments.
    /// </summary>
    internal static async Task<List<TaskItem>> LoadReadinessHierarchyAsync(
        AppDbContext db, int projectId, CancellationToken ct)
    {
        var rows = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Select(t => new
            {
                t.Id,
                t.FeatureId,
                t.ParentTaskId,
                t.Name,
                t.Impact,
                t.Plan,
                t.PlanUpdatedAt,
                t.PlanApprovedBy,
                t.PlanApprovedAt,
                t.StoryPoints,
                t.Status
            })
            .ToListAsync(ct);

        return rows.Select(r => new TaskItem
        {
            Id = r.Id,
            FeatureId = r.FeatureId,
            ParentTaskId = r.ParentTaskId,
            Name = r.Name,
            Impact = r.Impact,
            Plan = r.Plan,
            PlanUpdatedAt = r.PlanUpdatedAt,
            PlanApprovedBy = r.PlanApprovedBy,
            PlanApprovedAt = r.PlanApprovedAt,
            StoryPoints = r.StoryPoints,
            Status = r.Status
        }).ToList();
    }

    private static void AddStartOverrideRecords(
        AppDbContext db,
        TaskItem task,
        int projectId,
        string? actor,
        string overrideReason,
        TaskReadinessResult readiness)
    {
        var reason = overrideReason.Trim();
        var missingCsv = string.Join(", ", readiness.Missing);

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = $"{TaskReadinessEvaluator.ReadinessOverrideCommentPrefix} Started work despite unmet readiness ({missingCsv}): {reason}",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.Verification,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, projectId, "Task", task.Id, actor,
            "TaskStartOverridden", before: null,
            after: new
            {
                policy = readiness.Policy.ToString(),
                unmetCount = readiness.UnmetCount,
                missing = readiness.Missing,
                reason
            },
            message: $"Task '{task.Name}' started despite unmet readiness ({missingCsv}): {reason}");
    }

    /// <summary>
    /// Records an audited Definition-of-Done override: one <see cref="CommentType.Verification"/>
    /// comment (giving that previously-unread comment type its first real consumer) and one
    /// <c>TaskDoneOverridden</c> activity event. Called inside the caller's existing
    /// <c>SaveChanges</c> so the override can never persist without its audit trail (#156).
    /// </summary>
    private static void AddDoneOverrideRecords(
        AppDbContext db, TaskItem task, int projectId, string? actor,
        string overrideReason, IReadOnlyList<string> unmet)
    {
        var reason = overrideReason.Trim();
        var criteriaList = string.Join("\n", unmet.Select(t => $"- {t}"));

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = $"{TaskReadinessEvaluator.DoneOverrideCommentPrefix} {reason}\n\n"
                   + $"Unmet acceptance criteria ({unmet.Count}):\n{criteriaList}",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.Verification,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, projectId, "Task", task.Id, actor,
            "TaskDoneOverridden", before: null,
            after: new { unmetCount = unmet.Count, unmet, reason },
            message: $"Task '{task.Name}' marked Done with {unmet.Count} unmet acceptance criteria: {reason}");
    }

    internal static void AddActivityEvent(
        AppDbContext db, int projectId, string entityType, int entityId,
        string? actor, string eventType, object? before, object? after, string? message)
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

    /// <summary>Moves a task to <paramref name="newStatus"/>, enforcing Definition-of-Ready and Definition-of-Done gates, and records an audit event.</summary>
    public async Task<TaskItem> ChangeStatusAsync(int taskId, WorkStatus newStatus, string? actor, CancellationToken ct = default, string? overrideReason = null,
        string? machineId = null, string? laneId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // BEGIN IMMEDIATE keeps a reassignment from racing the holder check and the status write.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (string.IsNullOrWhiteSpace(actor) && machineId != null && laneId != null)
            actor = $"{machineId}/{laneId}";
        var task = await ChangeStatusInContextAsync(db, taskId, newStatus, actor, ct, overrideReason,
            machineId, laneId, verifyLeaseAt: _clock());
        await tx.CommitAsync(ct);
        return task;
    }

    public Task<TaskItem> ChangeStatusAsync(int taskId, WorkStatus newStatus, string? actor, string? reason, CancellationToken ct = default)
        => ChangeStatusAsync(taskId, newStatus, actor, ct, reason);

    internal static Task<TaskItem> ChangeStatusInContextAsync(AppDbContext db, int taskId, WorkStatus newStatus, string? actor, CancellationToken ct,
        string? overrideReason = null, string? machineId = null, string? laneId = null, DateTime? verifyLeaseAt = null) =>
        ChangeStatusCoreAsync(db, taskId, newStatus, actor, ct, overrideReason, machineId, laneId, verifyLeaseAt);

    // WorkerLeaseService validates the exact claim and timestamp under this same writer lock.
    internal static Task<TaskItem> StartClaimedWorkerAsync(AppDbContext db, TaskItem task, CancellationToken ct) =>
        ChangeStatusCoreAsync(db, task.Id, WorkStatus.InProgress, task.ClaimedBy, ct, claimedWorkerStart: true);

    private static async Task<TaskItem> ChangeStatusCoreAsync(AppDbContext db, int taskId, WorkStatus newStatus,
        string? actor, CancellationToken ct, string? overrideReason = null, string? machineId = null, string? laneId = null,
        DateTime? verifyLeaseAt = null, bool claimedWorkerStart = false)
    {
        // Serialize the Definition-of-Done and Definition-of-Ready read-modify-write. The gate reads
        // AcceptanceCriteria/Project/Task hierarchy and the status write happens at SaveChanges; without
        // a lock spanning both, a concurrent edit can commit in between. Microsoft.Data.Sqlite issues
        // BEGIN IMMEDIATE for this overload, so the write lock is taken before the reads.

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var oldStatus = task.Status;

        // Idempotent: if no actual change, skip side effects entirely. Deliberately BEFORE the
        // Definition-of-Done / Definition-of-Ready gates so same-status stays a no-op.
        if (oldStatus == newStatus)
            return task;

        if (!claimedWorkerStart)
            await FleetStatusLease.EnsureHolderAsync(db, task, actor, verifyLeaseAt ?? DateTime.UtcNow, ct, machineId, laneId);

        // Definition-of-Done and Definition-of-Ready gates.
        var overriddenCriteria = await GateDoneTransitionAsync(db, taskId, oldStatus, newStatus, overrideReason, ct);
        var (startReadiness, wasStartOverridden) = await GateStartTransitionAsync(
            db, task, task.Feature.ProjectId, oldStatus, newStatus, overrideReason, ct);
        if (newStatus == WorkStatus.Review)
            await FleetHandoffPipelineGates.EnsureReviewMoveAllowedAsync(db, taskId, ct);
        if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, ct);

        var before = TaskActivitySnapshot(task);

        task.Status = newStatus;
        task.UpdatedAt = DateTime.UtcNow;
        if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            task.CompletedAt = DateTime.UtcNow;
        else if (newStatus != WorkStatus.Done)
            task.CompletedAt = null;
        ClearWorkerLeaseWhenLeavingInProgress(task, oldStatus);

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = $"Status changed from {oldStatus} to {newStatus}",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.StatusChange,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, actor,
            "TaskStatusChanged", before, TaskActivitySnapshot(task),
            $"Task '{task.Name}' status changed from {oldStatus} to {newStatus}");

        // Atomic with the status change: an override can never persist without its audit trail.
        if (overriddenCriteria.Count > 0)
            AddDoneOverrideRecords(db, task, task.Feature.ProjectId, actor, overrideReason!, overriddenCriteria);
        if (wasStartOverridden)
            AddStartOverrideRecords(db, task, task.Feature.ProjectId, actor, overrideReason!, startReadiness!);

        if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EmitCleanupIfDoneAsync(db, taskId, ct);
        else if (oldStatus == WorkStatus.Done && newStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.ReopenAsync(db, taskId, newStatus, actor, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return task;
    }

    public Task<TaskItem> MoveOnBoardAsync(
        int taskId,
        WorkStatus newStatus,
        int projectId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default)
        => MoveOnBoardAsync(taskId, newStatus, projectId, beforeTaskId, actor, overrideReason: null, ct);

    public async Task<TaskItem> MoveOnBoardAsync(
        int taskId,
        WorkStatus newStatus,
        int projectId,
        int beforeTaskId,
        string? actor,
        string? overrideReason,
        CancellationToken ct = default)
    {
        if (!Enum.IsDefined(newStatus))
            throw new ValidationException($"Invalid status '{newStatus}'.");
        if (beforeTaskId < 0)
            throw new ValidationException("The before-task id must be zero or a positive task id.");
        if (beforeTaskId == taskId)
            throw new ValidationException("A task cannot be positioned before itself.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Serialize the whole read-modify-write. The destination read below and the rank write at
        // the end are one logical operation: without a lock spanning them, two concurrent moves
        // into the same gap both read the same neighbours, both compute the same midpoint, and
        // both persist it — leaving duplicate ranks that TaskOrdering can only break by Id, so one
        // user's drop silently lands in the wrong place. A concurrent move could also retire the
        // anchor between the read and the write, persisting a position that was never validated.
        // Microsoft.Data.Sqlite issues BEGIN IMMEDIATE for this overload (it only defers when the
        // caller passes deferred: true), so the write lock is taken HERE, before the neighbour
        // read — the same pattern CreateAsync/ClaimAsync/ReleaseAsync already use in this file.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");
        if (task.Feature.ProjectId != projectId)
            throw new ValidationException($"Task {taskId} does not belong to project {projectId}.");

        // This is the complete persisted destination scope. The browser may have rendered any
        // subset of it; beforeTaskId is the only ordering fact received from the DOM (#307).
        var destinationTasks = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId && t.Status == newStatus)
            .ToListAsync(ct);
        destinationTasks = TaskOrdering.Order(destinationTasks).ToList();
        var originalOrder = destinationTasks.Select(t => t.Id).ToArray();

        destinationTasks.RemoveAll(t => t.Id == taskId);
        var insertIndex = ResolveAnchorIndex(destinationTasks, beforeTaskId, "project/status column");
        var desiredOrder = destinationTasks.Select(t => t.Id).ToList();
        desiredOrder.Insert(insertIndex, taskId);

        var oldStatus = task.Status;
        var statusChanged = oldStatus != newStatus;
        var orderChanged = !originalOrder.SequenceEqual(desiredOrder);
        if (!statusChanged && !orderChanged)
            return task;

        // Allocate before mutating status so an invalid/exhausted rank cannot leave the tracked
        // entity partially changed. Only the dragged row receives a new rank; every sibling keeps
        // its exact persisted value, including siblings omitted from the rendered board (#307).
        var newSortOrder = orderChanged
            ? AllocateSortOrder(destinationTasks, insertIndex, taskId)
            : task.SortOrder;

        // Definition-of-Done & Definition-of-Ready gates.
        TaskReadinessResult? startReadiness = null;
        var wasStartOverridden = false;
        if (statusChanged)
        {
            await FleetStatusLease.EnsureHolderAsync(db, task, actor, _clock(), ct);
            await GateDoneTransitionAsync(db, taskId, oldStatus, newStatus, overrideReason: null, ct);
            (startReadiness, wasStartOverridden) = await GateStartTransitionAsync(
                db, task, projectId, oldStatus, newStatus, overrideReason, ct);
            if (newStatus == WorkStatus.Review)
                await FleetHandoffPipelineGates.EnsureReviewMoveAllowedAsync(db, taskId, ct);
            if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
                await FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, ct);
        }

        var before = TaskActivitySnapshot(task);
        var now = DateTime.UtcNow;

        if (statusChanged)
        {
            task.Status = newStatus;
            task.CompletedAt = newStatus == WorkStatus.Done ? now : null;
            ClearWorkerLeaseWhenLeavingInProgress(task, oldStatus);
        }

        if (orderChanged)
        {
            task.SortOrder = newSortOrder;
        }

        task.UpdatedAt = now;

        if (statusChanged)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Status changed from {oldStatus} to {newStatus}",
                Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
                Type = CommentType.StatusChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, projectId, "Task", task.Id, actor,
                "TaskStatusChanged", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' status changed from {oldStatus} to {newStatus}");
            if (wasStartOverridden)
                AddStartOverrideRecords(db, task, projectId, actor, overrideReason!, startReadiness!);
        }

        if (statusChanged && newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EmitCleanupIfDoneAsync(db, taskId, ct);
        else if (oldStatus == WorkStatus.Done && newStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.ReopenAsync(db, taskId, newStatus, actor, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskItem> ToggleDoneAsync(int taskId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Serialize the Definition-of-Done read-modify-write: the gate reads
        // AcceptanceCriteria and the status lands at SaveChanges, so without a lock
        // spanning both, a concurrent criterion insert can commit in between and Done
        // persists against criteria the gate never saw. BEGIN IMMEDIATE takes the write
        // lock here, before the reads — same pattern as MoveOnBoardAsync.
        //
        // Unconditional here: this method derives its
        // target status from the CURRENT status, so that read must already be inside the span.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .Include(t => t.Subtasks)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var oldStatus = task.Status;
        var newStatus = oldStatus == WorkStatus.Done ? WorkStatus.Todo : WorkStatus.Done;
        var markSubtasksCompleted = newStatus == WorkStatus.Done;
        await FleetStatusLease.EnsureHolderAsync(db, task, actor, _clock(), ct);

        // Definition-of-Done gate. The toggle carries no reason, so it refuses rather than
        // overriding; un-toggling (Done → Todo) is unaffected because the gate is Done-only.
        await GateDoneTransitionAsync(db, taskId, oldStatus, newStatus, overrideReason: null, ct);
        if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, ct);

        var before = TaskActivitySnapshot(task);

        task.Status = newStatus;
        task.UpdatedAt = DateTime.UtcNow;
        task.CompletedAt = newStatus == WorkStatus.Done ? DateTime.UtcNow : null;
        ClearWorkerLeaseWhenLeavingInProgress(task, oldStatus);

        foreach (var subtask in task.Subtasks)
        {
            subtask.Completed = markSubtasksCompleted;
        }

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = $"Status changed from {oldStatus} to {newStatus}",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.StatusChange,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, actor,
            "TaskStatusChanged", before, TaskActivitySnapshot(task),
            $"Task '{task.Name}' status changed from {oldStatus} to {newStatus}");

        if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EmitCleanupIfDoneAsync(db, taskId, ct);
        else if (oldStatus == WorkStatus.Done && newStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.ReopenAsync(db, taskId, newStatus, actor, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskItem> ReassignToFeatureAsync(int taskId, int newFeatureId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var oldFeatureId = task.FeatureId;
        var oldProjectId = task.Feature.ProjectId;

        // Idempotent: same feature → no audit, no comment, no UpdatedAt churn.
        if (newFeatureId == oldFeatureId)
            return task;

        // Distinct exception (vs TaskNotFoundException) so the API layer can surface
        // a clear "target feature missing" message — the source task DOES exist here.
        var newFeature = await db.Features.FirstOrDefaultAsync(f => f.Id == newFeatureId, ct);
        if (newFeature is null)
            throw new FeatureNotFoundException(newFeatureId);

        // #83: project-boundary enforcement. Reassigning across projects would orphan
        // requirements/dependencies/activity history rooted in the source project.
        if (newFeature.ProjectId != oldProjectId)
            throw new CrossProjectReassignmentException(taskId, oldProjectId, newFeature.ProjectId);

        var before = TaskActivitySnapshot(task);

        // #207: SortOrder is per-feature, so keeping the source-feature SortOrder would collide with an
        // existing task in the destination (feature-scoped views order by SortOrder with no Id tie-break
        // → silent, non-deterministic order). Append to the END of the destination, mirroring CreateAsync.
        // MaxAsync runs before SaveChanges while the task still has its OLD FeatureId in the DB, so it
        // correctly excludes the moved task and yields a clean, collision-free append.
        var featureChanged = oldFeatureId != newFeatureId;
        var targetParentTaskId = featureChanged ? (int?)null : task.ParentTaskId;
        var maxSort = await db.Tasks
            .Where(t => t.FeatureId == newFeatureId && t.ParentTaskId == targetParentTaskId)
            .MaxAsync(t => (double?)t.SortOrder, ct);
        task.FeatureId = newFeatureId;
        if (featureChanged)
            task.ParentTaskId = null;
        task.SortOrder = AllocateAppendSortOrder(maxSort);
        task.UpdatedAt = DateTime.UtcNow;

        await CascadeFeatureToDescendantsAsync(db, task.Id, oldProjectId, newFeatureId, task.UpdatedAt, ct);

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = $"Feature changed: was feature {oldFeatureId}, now feature {newFeatureId}",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.FeatureChange,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, oldProjectId, "Task", task.Id, actor,
            "TaskFeatureChanged", before, TaskActivitySnapshot(task),
            $"Task '{task.Name}' reassigned from feature {oldFeatureId} to feature {newFeatureId}");

        await db.SaveChangesWithAuditAsync(actor, ct);
        return task;
    }

    public async Task<TaskItem> MoveInOutlineAsync(
        int taskId,
        int newFeatureId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default)
    {
        if (beforeTaskId < 0)
            throw new ValidationException("The before-task id must be zero or a positive task id.");
        if (beforeTaskId == taskId)
            throw new ValidationException("A task cannot be positioned before itself.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Same read-modify-write serialization as MoveOnBoardAsync — see the note there. The
        // outline scope is feature-scoped rather than project/status-scoped, but the race and the
        // BEGIN IMMEDIATE guarantee are identical.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var destinationFeature = await db.Features.FirstOrDefaultAsync(f => f.Id == newFeatureId, ct);
        if (destinationFeature is null)
            throw new FeatureNotFoundException(newFeatureId);

        var oldFeatureId = task.FeatureId;
        var projectId = task.Feature.ProjectId;
        if (destinationFeature.ProjectId != projectId)
            throw new CrossProjectReassignmentException(taskId, projectId, destinationFeature.ProjectId);

        var featureChanged = oldFeatureId != newFeatureId;
        var targetParentTaskId = featureChanged ? (int?)null : task.ParentTaskId;

        // Unlike the board, outline order is feature-scoped across every status. Expanded
        // subtask DOM siblings are deliberately absent from this persisted candidate list.
        var destinationTasks = await db.Tasks
            .AsNoTracking()
            .Where(t => t.FeatureId == newFeatureId && t.ParentTaskId == targetParentTaskId)
            .ToListAsync(ct);
        destinationTasks = TaskOrdering.Order(destinationTasks).ToList();
        var originalOrder = destinationTasks.Select(t => t.Id).ToArray();

        destinationTasks.RemoveAll(t => t.Id == taskId);
        var insertIndex = ResolveAnchorIndex(destinationTasks, beforeTaskId, "feature");
        var desiredOrder = destinationTasks.Select(t => t.Id).ToList();
        desiredOrder.Insert(insertIndex, taskId);

        var orderChanged = !originalOrder.SequenceEqual(desiredOrder);
        if (!featureChanged && !orderChanged)
            return task;

        var newSortOrder = orderChanged
            ? AllocateSortOrder(destinationTasks, insertIndex, taskId)
            : task.SortOrder;

        var before = TaskActivitySnapshot(task);
        var now = DateTime.UtcNow;

        if (featureChanged)
        {
            task.FeatureId = newFeatureId;
            task.Feature = destinationFeature;
            task.ParentTaskId = null;
            await CascadeFeatureToDescendantsAsync(db, task.Id, projectId, newFeatureId, now, ct);
        }

        if (orderChanged)
        {
            task.SortOrder = newSortOrder;
        }

        task.UpdatedAt = now;

        if (featureChanged)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Feature changed: was feature {oldFeatureId}, now feature {newFeatureId}",
                Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
                Type = CommentType.FeatureChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, projectId, "Task", task.Id, actor,
                "TaskFeatureChanged", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' reassigned from feature {oldFeatureId} to feature {newFeatureId}");
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskItem> MoveChildTaskAsync(
        int taskId,
        int? newParentTaskId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default)
    {
        if (beforeTaskId < 0)
            throw new ValidationException("The before-task id must be zero or a positive task id.");
        if (beforeTaskId == taskId)
            throw new ValidationException("A task cannot be positioned before itself.");
        if (newParentTaskId is <= 0)
            throw new ValidationException("ParentTaskId must be a positive task id.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var projectId = task.Feature.ProjectId;
        var oldFeatureId = task.FeatureId;
        var oldParentTaskId = task.ParentTaskId;
        var targetFeatureId = task.FeatureId;

        if (newParentTaskId is int pid)
        {
            var parentError = await ProjectGraphDeleter.ValidateParentTaskAsync(
                db, projectId, task.Id, pid, ct);
            if (parentError is not null)
                throw new ValidationException(parentError);

            targetFeatureId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == pid)
                .Select(t => t.FeatureId)
                .FirstAsync(ct);
        }

        var destinationTasks = await db.Tasks
            .AsNoTracking()
            .Where(t => t.FeatureId == targetFeatureId && t.ParentTaskId == newParentTaskId)
            .ToListAsync(ct);
        destinationTasks = TaskOrdering.Order(destinationTasks).ToList();
        var originalOrder = destinationTasks.Select(t => t.Id).ToArray();

        destinationTasks.RemoveAll(t => t.Id == taskId);
        var insertIndex = ResolveAnchorIndex(destinationTasks, beforeTaskId, "folder");
        var desiredOrder = destinationTasks.Select(t => t.Id).ToList();
        desiredOrder.Insert(insertIndex, taskId);

        var parentChanged = oldParentTaskId != newParentTaskId;
        var featureChanged = oldFeatureId != targetFeatureId;
        var orderChanged = !originalOrder.SequenceEqual(desiredOrder);
        if (!parentChanged && !featureChanged && !orderChanged)
            return task;

        var newSortOrder = orderChanged
            ? AllocateSortOrder(destinationTasks, insertIndex, taskId)
            : task.SortOrder;

        var before = TaskActivitySnapshot(task);
        var now = DateTime.UtcNow;

        task.ParentTaskId = newParentTaskId;
        if (featureChanged)
        {
            task.FeatureId = targetFeatureId;
            await CascadeFeatureToDescendantsAsync(db, task.Id, projectId, targetFeatureId, now, ct);
        }
        if (orderChanged)
        {
            task.SortOrder = newSortOrder;
        }
        task.UpdatedAt = now;

        if (parentChanged || featureChanged)
        {
            var changedFields = new List<string>();
            if (parentChanged) changedFields.Add("ParentTask");
            if (featureChanged) changedFields.Add("Feature");

            AddActivityEvent(
                db, projectId, "Task", task.Id, actor,
                "TaskUpdated", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' updated: {string.Join(", ", changedFields)}");
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskItem> MoveInOutlineByCompletionOrderAsync(
        int taskId,
        int newFeatureId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default)
    {
        if (beforeTaskId < 0)
            throw new ValidationException("The before-task id must be zero or a positive task id.");
        if (beforeTaskId == taskId)
            throw new ValidationException("A task cannot be positioned before itself.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var destinationFeature = await db.Features.FirstOrDefaultAsync(f => f.Id == newFeatureId, ct);
        if (destinationFeature is null)
            throw new FeatureNotFoundException(newFeatureId);

        var oldFeatureId = task.FeatureId;
        var projectId = task.Feature.ProjectId;
        if (destinationFeature.ProjectId != projectId)
            throw new CrossProjectReassignmentException(taskId, projectId, destinationFeature.ProjectId);

        var projectTasks = await db.Tasks
            .AsNoTracking()
            .Include(t => t.Feature)
            .Include(t => t.Dependencies)
            .Where(t => t.Feature.ProjectId == projectId)
            .AsSplitQuery()
            .ToListAsync(ct);

        var featureChanged = oldFeatureId != newFeatureId;
        var targetParentTaskId = featureChanged ? (int?)null : task.ParentTaskId;

        var projectRanks = TaskCompletionOrdering.ComputeRanks(projectTasks);
        var destinationTasks = TaskCompletionOrdering
            .OrderTasks(projectTasks.Where(t => t.FeatureId == newFeatureId && t.ParentTaskId == targetParentTaskId), projectRanks)
            .ToList();
        var originalOrder = destinationTasks.Select(t => t.Id).ToArray();

        destinationTasks.RemoveAll(t => t.Id == taskId);
        var insertIndex = ResolveAnchorIndex(destinationTasks, beforeTaskId, "feature");
        var desiredOrder = destinationTasks.Select(t => t.Id).ToList();
        desiredOrder.Insert(insertIndex, taskId);

        var orderChanged = !originalOrder.SequenceEqual(desiredOrder);
        if (!featureChanged && !orderChanged)
            return task;

        var before = TaskActivitySnapshot(task);
        var now = DateTime.UtcNow;

        if (orderChanged)
        {
            var siblingRanks = await EnsureMonotonicCompletionRanksAsync(
                db, destinationTasks, projectRanks, now, ct);
            var newCompletionOrder = AllocateCompletionOrder(
                task, destinationTasks, siblingRanks, insertIndex, projectTasks, projectRanks, newFeatureId);
            task.CompletionOrder = newCompletionOrder;
        }

        if (featureChanged)
        {
            task.FeatureId = newFeatureId;
            task.Feature = destinationFeature;
            task.ParentTaskId = null;
            await CascadeFeatureToDescendantsAsync(db, task.Id, projectId, newFeatureId, now, ct);
        }

        task.UpdatedAt = now;

        if (featureChanged)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Feature changed: was feature {oldFeatureId}, now feature {newFeatureId}",
                Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
                Type = CommentType.FeatureChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, projectId, "Task", task.Id, actor,
                "TaskFeatureChanged", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' reassigned from feature {oldFeatureId} to feature {newFeatureId}");
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    private static async Task<double[]> EnsureMonotonicCompletionRanksAsync(
        AppDbContext db,
        IReadOnlyList<TaskItem> orderedWithoutMoved,
        IReadOnlyDictionary<int, int> projectRanks,
        DateTime now,
        CancellationToken ct)
    {
        var ranks = new double[orderedWithoutMoved.Count];
        var needsMaterialization = false;
        for (var i = 0; i < orderedWithoutMoved.Count; i++)
        {
            var c = orderedWithoutMoved[i].CompletionOrder;
            if (c is null || !double.IsFinite(c.Value))
            {
                needsMaterialization = true;
                break;
            }

            ranks[i] = c.Value;
            if (i > 0 && ranks[i] <= ranks[i - 1])
            {
                needsMaterialization = true;
                break;
            }
        }

        if (!needsMaterialization)
            return ranks;

        // Materialize unique global project completion ranks on siblings lacking explicit monotonic
        // CompletionOrder so subsequent fractional midpoint math stays strictly bounded without
        // touching board SortOrder.
        var siblingIds = orderedWithoutMoved.Select(t => t.Id).ToList();
        var tracked = await db.Tasks
            .Where(t => siblingIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, ct);

        for (var i = 0; i < orderedWithoutMoved.Count; i++)
        {
            var sibling = orderedWithoutMoved[i];
            var candidate = projectRanks.TryGetValue(sibling.Id, out var r) ? (double)r : (double)(i + 1);
            if (i > 0 && candidate <= ranks[i - 1])
                candidate = ranks[i - 1] + 1d;

            ranks[i] = candidate;
            if (tracked.TryGetValue(sibling.Id, out var trackedSibling) && trackedSibling.CompletionOrder != candidate)
            {
                trackedSibling.CompletionOrder = candidate;
                trackedSibling.UpdatedAt = now;
            }
        }

        return ranks;
    }

    private static double AllocateCompletionOrder(
        TaskItem movingTask,
        IReadOnlyList<TaskItem> orderedWithoutMoved,
        IReadOnlyList<double> siblingRanks,
        int insertIndex,
        IReadOnlyCollection<TaskItem> projectTasks,
        IReadOnlyDictionary<int, int> projectRanks,
        int destinationFeatureId)
    {
        if (orderedWithoutMoved.Count == 0)
        {
            if (movingTask.CompletionOrder is { } existing && double.IsFinite(existing))
                return existing;
            return projectRanks.TryGetValue(movingTask.Id, out var rank) ? (double)rank : 1d;
        }

        var lower = insertIndex > 0 ? siblingRanks[insertIndex - 1] : (double?)null;
        var upper = insertIndex < siblingRanks.Count ? siblingRanks[insertIndex] : (double?)null;

        if (lower is null)
        {
            var u = upper!.Value;
            var lowerOther = projectTasks
                .Where(t => t.FeatureId != destinationFeatureId && t.CompletionOrder is { } c && double.IsFinite(c) && c < u)
                .Select(t => t.CompletionOrder!.Value)
                .DefaultIfEmpty(double.NegativeInfinity)
                .Max();

            var candidate = u - 1d;
            if (double.IsFinite(candidate) && candidate < u && candidate > lowerOther)
                return candidate;
            if (double.IsFinite(lowerOther))
            {
                var mid = Midpoint(lowerOther, u);
                if (double.IsFinite(mid) && mid > lowerOther && mid < u)
                    return mid;
            }

            var dec = Math.BitDecrement(u);
            if (double.IsFinite(dec) && dec < u && dec > lowerOther)
                return dec;

            throw OrderingSpaceExhausted();
        }

        if (upper is null)
        {
            var l = lower.Value;
            var higherOther = projectTasks
                .Where(t => t.FeatureId != destinationFeatureId && t.CompletionOrder is { } c && double.IsFinite(c) && c > l)
                .Select(t => t.CompletionOrder!.Value)
                .DefaultIfEmpty(double.PositiveInfinity)
                .Min();

            var candidate = l + 1d;
            if (double.IsFinite(candidate) && candidate > l && candidate < higherOther)
                return candidate;
            if (double.IsFinite(higherOther))
            {
                var mid = Midpoint(l, higherOther);
                if (double.IsFinite(mid) && mid > l && mid < higherOther)
                    return mid;
            }

            var inc = Math.BitIncrement(l);
            if (double.IsFinite(inc) && inc > l && inc < higherOther)
                return inc;

            throw OrderingSpaceExhausted();
        }

        var lBound = lower.Value;
        var uBound = upper.Value;
        var between = Midpoint(lBound, uBound);
        if (double.IsFinite(between) && between > lBound && between < uBound)
            return between;

        var step = Math.BitIncrement(lBound);
        if (double.IsFinite(step) && step > lBound && step < uBound)
            return step;

        throw OrderingSpaceExhausted();
    }

    private static int ResolveAnchorIndex(List<TaskItem> destinationTasks, int beforeTaskId, string scopeName)
    {
        if (beforeTaskId == 0)
            return destinationTasks.Count;

        var anchorIndex = destinationTasks.FindIndex(t => t.Id == beforeTaskId);
        if (anchorIndex < 0)
        {
            throw new ValidationException(
                $"Anchor task {beforeTaskId} is not in the destination {scopeName}.");
        }

        return anchorIndex;
    }

    /// <summary>
    /// Return a rank that places one task at <paramref name="insertIndex"/> without changing
    /// any existing rank. The Id tie-break is used only when no distinct IEEE-754 value exists.
    /// If neither a value nor a safe tie can represent the requested identity order, fail visibly
    /// instead of silently renumbering siblings.
    /// </summary>
    private static double AllocateSortOrder(
        IReadOnlyList<TaskItem> orderedWithoutMoved,
        int insertIndex,
        int movingTaskId)
    {
        if (insertIndex < 0 || insertIndex > orderedWithoutMoved.Count)
            throw new ArgumentOutOfRangeException(nameof(insertIndex));

        if (orderedWithoutMoved.Count == 0)
            return 0d;

        var lower = insertIndex > 0 ? orderedWithoutMoved[insertIndex - 1] : null;
        var upper = insertIndex < orderedWithoutMoved.Count ? orderedWithoutMoved[insertIndex] : null;
        if (lower is not null) EnsureFiniteSortOrder(lower);
        if (upper is not null) EnsureFiniteSortOrder(upper);

        if (lower is null)
        {
            var upperRank = TaskOrdering.EffectiveRank(upper!);
            if (TryCandidate(upper!.SortOrder - 1d, movingTaskId, null, upper, out var beforeFirst)
                || TryCandidate(upperRank - 1d, movingTaskId, null, upper, out beforeFirst)
                || TryCandidate(Math.BitDecrement(upperRank), movingTaskId, null, upper, out beforeFirst)
                || TryCandidate(upper!.SortOrder, movingTaskId, null, upper, out beforeFirst))
            {
                return beforeFirst;
            }

            throw OrderingSpaceExhausted();
        }

        if (upper is null)
        {
            var lowerRank = TaskOrdering.EffectiveRank(lower);
            if (TryCandidate(lower.SortOrder + 1d, movingTaskId, lower, null, out var afterLast)
                || TryCandidate(lowerRank + 1d, movingTaskId, lower, null, out afterLast)
                || TryCandidate(Math.BitIncrement(lowerRank), movingTaskId, lower, null, out afterLast)
                || TryCandidate(lower.SortOrder, movingTaskId, lower, null, out afterLast))
            {
                return afterLast;
            }

            throw OrderingSpaceExhausted();
        }

        if (TaskOrdering.Compare(lower.SortOrder, lower.Id, upper) >= 0)
            throw new ValidationException("Persisted task ordering is invalid.");

        // Prefer the intuitive raw midpoint when the persisted values differ (for example,
        // 0 and 1 -> 0.5). Validation uses effective ordering, so legacy integral expansion
        // cannot accidentally put the candidate on the wrong side of either identity.
        if (lower.SortOrder < upper.SortOrder)
        {
            var rawMidpoint = Midpoint(lower.SortOrder, upper.SortOrder);
            if (TryCandidate(rawMidpoint, movingTaskId, lower, upper, out var betweenRawRanks))
                return betweenRawRanks;
        }

        // Equal integral ranks are normal across features. Their effective ranks are distinct
        // legacy positions derived from Id, so persist a fractional midpoint between them.
        // The two raw-value fallbacks below reuse a neighbour's exact rank and rely on the Id
        // tie-break in TaskOrdering.Compare. That only represents the requested order when
        // movingTaskId itself sorts between lower.Id and upper.Id — the same drag succeeds or
        // fails depending on the creation order of unrelated rows. Failing is deliberate: the
        // alternative is renumbering siblings the caller never saw (#307).
        var effectiveMidpoint = Midpoint(
            TaskOrdering.EffectiveRank(lower),
            TaskOrdering.EffectiveRank(upper));
        if (TryCandidate(effectiveMidpoint, movingTaskId, lower, upper, out var betweenEffectiveRanks)
            || TryCandidate(lower.SortOrder, movingTaskId, lower, upper, out betweenEffectiveRanks)
            || TryCandidate(upper.SortOrder, movingTaskId, lower, upper, out betweenEffectiveRanks))
        {
            return betweenEffectiveRanks;
        }

        throw OrderingSpaceExhausted();
    }

    private static double Midpoint(double lower, double upper)
        => (lower / 2d) + (upper / 2d);

    private static bool TryCandidate(
        double candidate,
        int movingTaskId,
        TaskItem? lower,
        TaskItem? upper,
        out double persistedSortOrder)
    {
        // An integral candidate is virtually expanded by Id. Its adjacent representable values
        // are fractional and therefore encode the candidate literally, so try both as fallbacks.
        var candidates = new[] { candidate, Math.BitIncrement(candidate), Math.BitDecrement(candidate) };
        foreach (var rawSortOrder in candidates)
        {
            if (!double.IsFinite(rawSortOrder))
                continue;
            if (lower is not null && TaskOrdering.Compare(rawSortOrder, movingTaskId, lower) <= 0)
                continue;
            if (upper is not null && TaskOrdering.Compare(rawSortOrder, movingTaskId, upper) >= 0)
                continue;

            persistedSortOrder = rawSortOrder;
            return true;
        }

        persistedSortOrder = default;
        return false;
    }

    private static double AllocateAppendSortOrder(double? maxSortOrder)
    {
        if (maxSortOrder is null)
            return 0d;
        if (!double.IsFinite(maxSortOrder.Value))
            throw new ValidationException("Persisted task ordering contains a non-finite rank.");

        var candidate = maxSortOrder.Value + 1d;
        if (double.IsFinite(candidate) && candidate > maxSortOrder.Value)
            return candidate;

        candidate = Math.BitIncrement(maxSortOrder.Value);
        if (double.IsFinite(candidate) && candidate > maxSortOrder.Value)
            return candidate;

        throw OrderingSpaceExhausted();
    }

    private static void EnsureFiniteSortOrder(TaskItem task)
    {
        if (!double.IsFinite(task.SortOrder))
        {
            throw new ValidationException(
                $"Task {task.Id} has a non-finite ordering rank.");
        }
    }

    private static ValidationException OrderingSpaceExhausted()
        => new("No ordering space remains between the selected tasks.");

    public async Task<TaskItem> UpdateAsync(int taskId, TaskUpdate dto, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Serialize read-modify-write for Definition-of-Done, Definition-of-Ready, and
        // approval-invalidating readiness edits (Plan/Impact/StoryPoints) so a concurrent
        // ApprovePlanAsync or criterion edit cannot race between read and SaveChanges.
        var needsWriteLock = dto.Status.HasValue
            || dto.Plan is not null || dto.ClearPlan
            || dto.Impact is not null || dto.ClearImpact
            || dto.StoryPoints.HasValue || dto.ClearStoryPoints;
        await using var tx = needsWriteLock
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var result = await UpdateInContextAsync(db, taskId, dto, actor, ct, _clock());
        if (tx is not null) await tx.CommitAsync(ct);
        return result;
    }

    public async Task<bool> UpdateDescriptionIfCurrentAsync(int taskId, string? expectedSha256, string? description,
        string? actor, CancellationToken ct = default)
    {
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(Uri.IsHexDigit))
            throw new ValidationException("ExpectedSha256 must contain 64 hexadecimal characters.");
        if (description is null)
            throw new ValidationException("Description is required.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // SQLite BEGIN IMMEDIATE reserves the writer before reading the description.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.Where(t => t.Id == taskId).Select(t => new { t.Description }).SingleOrDefaultAsync(ct)
            ?? throw new TaskNotFoundException(taskId);
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Description ?? "")));
        if (!string.Equals(expectedSha256, actual, StringComparison.OrdinalIgnoreCase))
            return false;

        await UpdateInContextAsync(db, taskId, new TaskUpdate(Description: description), actor, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> UpdateImpactIfCurrentAsync(int taskId, string? expectedSha256, string? impact,
        string? actor, CancellationToken ct = default)
    {
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(Uri.IsHexDigit))
            throw new ValidationException("ExpectedSha256 must contain 64 hexadecimal characters.");
        if (impact is null)
            throw new ValidationException("Impact is required.");
        if (impact.Trim().Length > MaxImpactLength)
            throw new ValidationException($"Impact must be {MaxImpactLength} characters or fewer.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.Where(t => t.Id == taskId).Select(t => new { t.Impact }).SingleOrDefaultAsync(ct)
            ?? throw new TaskNotFoundException(taskId);
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Impact ?? "")));
        if (!string.Equals(expectedSha256, actual, StringComparison.OrdinalIgnoreCase))
            return false;

        await UpdateInContextAsync(db, taskId, new TaskUpdate(Impact: impact), actor, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> UpdatePlanIfCurrentAsync(int taskId, string? expectedSha256, string? plan,
        string? actor, CancellationToken ct = default)
    {
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(Uri.IsHexDigit))
            throw new ValidationException("ExpectedSha256 must contain 64 hexadecimal characters.");
        if (plan is null)
            throw new ValidationException("Plan is required.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.Where(t => t.Id == taskId).Select(t => new { t.Plan }).SingleOrDefaultAsync(ct)
            ?? throw new TaskNotFoundException(taskId);
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Plan ?? "")));
        if (!string.Equals(expectedSha256, actual, StringComparison.OrdinalIgnoreCase))
            return false;

        await UpdateInContextAsync(db, taskId, new TaskUpdate(Plan: plan), actor, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<TaskItem> ApprovePlanAsync(int taskId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        if (string.IsNullOrWhiteSpace(task.Plan))
            throw new ValidationException("Cannot approve an empty plan. Save a Plan first.");

        var resolvedActor = string.IsNullOrWhiteSpace(actor) ? "User" : actor.Trim();
        if (resolvedActor.Length > MaxPlanApprovedByLength)
            throw new ValidationException($"Actor must be {MaxPlanApprovedByLength} characters or fewer.");

        var now = DateTime.UtcNow;
        var before = TaskActivitySnapshot(task);
        task.PlanApprovedBy = resolvedActor;
        task.PlanApprovedAt = now;
        task.UpdatedAt = now;

        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, resolvedActor,
            "TaskPlanApproved", before,
            new { task.PlanUpdatedAt, task.PlanApprovedBy, task.PlanApprovedAt },
            $"Task '{task.Name}' plan approved by {resolvedActor}");

        await db.SaveChangesWithAuditAsync(resolvedActor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<AcceptanceCriterion> AddAcceptanceCriterionAsync(
        int taskId,
        string text,
        int? sortOrder = null,
        bool completed = false,
        string? planReference = null,
        string actor = "User",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ValidationException("Text cannot be empty.");
        var trimmedText = text.Trim();
        if (trimmedText.Length > MaxCriterionTextLength)
            throw new ValidationException($"Acceptance criterion text must be {MaxCriterionTextLength} characters or fewer.");
        if (sortOrder is < 0)
            throw new ValidationException("sortOrder must be 0 or greater.");

        var trimmedPlanRef = string.IsNullOrWhiteSpace(planReference) ? null : planReference.Trim();
        if (trimmedPlanRef is not null && trimmedPlanRef.Length > MaxPlanReferenceLength)
            throw new ValidationException($"Plan reference must be {MaxPlanReferenceLength} characters or fewer.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);

        var resolvedSortOrder = sortOrder ?? ((await db.AcceptanceCriteria
            .Where(c => c.TaskItemId == taskId)
            .Select(c => (int?)c.SortOrder)
            .MaxAsync(ct)) ?? -1) + 1;

        var now = DateTime.UtcNow;
        var criterion = new AcceptanceCriterion
        {
            TaskItemId = taskId,
            Text = trimmedText,
            Completed = completed,
            SortOrder = resolvedSortOrder,
            PlanReference = trimmedPlanRef,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.AcceptanceCriteria.Add(criterion);
        if (task.PlanApprovedBy is not null || task.PlanApprovedAt is not null)
        {
            task.PlanApprovedBy = null;
            task.PlanApprovedAt = null;
            task.UpdatedAt = now;
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return criterion;
    }

    public async Task<AcceptanceCriterion> UpdateAcceptanceCriterionAsync(
        int taskId,
        int criterionId,
        string? text = null,
        bool? completed = null,
        int? sortOrder = null,
        string? planReference = null,
        bool clearPlanReference = false,
        string actor = "User",
        CancellationToken ct = default)
    {
        if (sortOrder is < 0)
            throw new ValidationException("sortOrder must be 0 or greater.");
        if (text is not null)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ValidationException("Text cannot be empty.");
            if (text.Trim().Length > MaxCriterionTextLength)
                throw new ValidationException($"Acceptance criterion text must be {MaxCriterionTextLength} characters or fewer.");
        }
        if (!clearPlanReference && planReference is not null && planReference.Trim().Length > MaxPlanReferenceLength)
            throw new ValidationException($"Plan reference must be {MaxPlanReferenceLength} characters or fewer.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var criterion = await db.AcceptanceCriteria
            .Include(c => c.TaskItem)
            .FirstOrDefaultAsync(c => c.Id == criterionId, ct);
        if (criterion is null || (taskId > 0 && criterion.TaskItemId != taskId))
            throw new AcceptanceCriterionNotFoundException(criterionId);

        if (text is null && completed is null && sortOrder is null && planReference is null && !clearPlanReference)
            return criterion;

        var nextText = text is not null ? text.Trim() : criterion.Text;
        var nextCompleted = completed ?? criterion.Completed;
        var nextSortOrder = sortOrder ?? criterion.SortOrder;
        var nextPlanRef = clearPlanReference
            ? null
            : planReference is not null
                ? (string.IsNullOrWhiteSpace(planReference) ? null : planReference.Trim())
                : criterion.PlanReference;

        var textChanged = !string.Equals(nextText, criterion.Text, StringComparison.Ordinal);
        var completedChanged = nextCompleted != criterion.Completed;
        var sortOrderChanged = nextSortOrder != criterion.SortOrder;
        var planRefChanged = !string.Equals(nextPlanRef, criterion.PlanReference, StringComparison.Ordinal);

        if (!textChanged && !completedChanged && !sortOrderChanged && !planRefChanged)
            return criterion;

        var now = DateTime.UtcNow;
        criterion.Text = nextText;
        criterion.Completed = nextCompleted;
        criterion.SortOrder = nextSortOrder;
        criterion.PlanReference = nextPlanRef;
        criterion.UpdatedAt = now;

        // Structural/plan-linked criterion edits invalidate plan approval; completion toggle alone does not.
        if ((textChanged || sortOrderChanged || planRefChanged)
            && (criterion.TaskItem.PlanApprovedBy is not null || criterion.TaskItem.PlanApprovedAt is not null))
        {
            criterion.TaskItem.PlanApprovedBy = null;
            criterion.TaskItem.PlanApprovedAt = null;
            criterion.TaskItem.UpdatedAt = now;
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return criterion;
    }

    public async Task DeleteAcceptanceCriterionAsync(
        int taskId,
        int criterionId,
        string actor = "User",
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var criterion = await db.AcceptanceCriteria
            .Include(c => c.TaskItem)
            .FirstOrDefaultAsync(c => c.Id == criterionId, ct);
        if (criterion is null || (taskId > 0 && criterion.TaskItemId != taskId))
            throw new AcceptanceCriterionNotFoundException(criterionId);

        if (criterion.TaskItem.PlanApprovedBy is not null || criterion.TaskItem.PlanApprovedAt is not null)
        {
            criterion.TaskItem.PlanApprovedBy = null;
            criterion.TaskItem.PlanApprovedAt = null;
            criterion.TaskItem.UpdatedAt = DateTime.UtcNow;
        }

        db.AcceptanceCriteria.Remove(criterion);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<TaskItem> UpdateInContextAsync(AppDbContext db, int taskId, TaskUpdate dto, string? actor, CancellationToken ct,
        DateTime? verifyLeaseAt = null)
    {

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        // No-op: caller passed nothing to change (SortOrder / CompletionOrder included — #190).
        if (dto.Name is null && dto.ExecutiveSummary is null && !dto.ClearExecutiveSummary && dto.Description is null
            && dto.Impact is null && !dto.ClearImpact && dto.Plan is null && !dto.ClearPlan
            && dto.Status is null && dto.Priority is null && dto.Assignee is null && dto.SortOrder is null
            && dto.CompletionOrder is null && !dto.ClearCompletionOrder && dto.ParentTaskId is null
            && !dto.ClearParentTask && dto.StoryPoints is null && !dto.ClearStoryPoints && dto.CompletedAt is null
            && dto.SystemMapViewSlug is null && dto.SystemMapNodeId is null && !dto.ClearSystemMapLink
            && dto.CardType is null
            && dto.AssignedRole is null && !dto.ClearAssignedRole
            && dto.RequiredCapabilities is null && !dto.ClearRequiredCapabilities
            && dto.PreferredCli is null && !dto.ClearPreferredCli)
            return task;

        // Validate up-front so we never do half a mutation. Service is the trust boundary
        // — every entry point (REST, MCP, future UI direct calls) flows through here.
        if (dto.Name is not null)
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                throw new ValidationException("Name cannot be empty or whitespace.");
            if (dto.Name.Length > MaxNameLength)
                throw new ValidationException($"Name cannot exceed {MaxNameLength} characters.");
        }
        if (!dto.ClearExecutiveSummary && dto.ExecutiveSummary is not null && dto.ExecutiveSummary.Trim().Length > MaxExecutiveSummaryLength)
            throw new ValidationException($"ExecutiveSummary cannot exceed {MaxExecutiveSummaryLength} characters.");
        if (!dto.ClearImpact && dto.Impact is not null && dto.Impact.Trim().Length > MaxImpactLength)
            throw new ValidationException($"Impact must be {MaxImpactLength} characters or fewer.");
        if (dto.Status is not null && !Enum.IsDefined(dto.Status.Value))
            throw new ValidationException($"Invalid status '{dto.Status.Value}'.");
        if (dto.Priority is not null && !Enum.IsDefined(dto.Priority.Value))
            throw new ValidationException($"Invalid priority '{dto.Priority.Value}'.");
        if (dto.SortOrder is not null && !double.IsFinite(dto.SortOrder.Value))
            throw new ValidationException("SortOrder must be a finite number.");
        if (dto.CompletionOrder is not null && !double.IsFinite(dto.CompletionOrder.Value))
            throw new ValidationException("CompletionOrder must be a finite number.");
        if (dto.ParentTaskId is < 0)
            throw new ValidationException("ParentTaskId must be a non-negative task id.");
        if (dto.StoryPoints is < ProjectVelocityCalculator.MinStoryPoints or > ProjectVelocityCalculator.MaxStoryPoints)
            throw new ValidationException($"StoryPoints must be between {ProjectVelocityCalculator.MinStoryPoints} and {ProjectVelocityCalculator.MaxStoryPoints}.");

        string? normalizedViewSlug = null;
        string? normalizedNodeId = null;
        if (!dto.ClearSystemMapLink)
        {
            if (dto.SystemMapViewSlug is not null
                && !Exports.SystemMapSourceHelper.TryNormalizeMapIdentifier(dto.SystemMapViewSlug, "SystemMapViewSlug", out normalizedViewSlug, out var viewErr))
            {
                throw new ValidationException(viewErr!);
            }

            if (dto.SystemMapNodeId is not null
                && !Exports.SystemMapSourceHelper.TryNormalizeMapIdentifier(dto.SystemMapNodeId, "SystemMapNodeId", out normalizedNodeId, out var nodeErr))
            {
                throw new ValidationException(nodeErr!);
            }
        }

        // A blank type clears it. Sending back the type the card already has is always accepted,
        // so an edit that touches other fields still saves after that type leaves the project's list.
        var nextCardType = task.CardType;
        if (dto.CardType is not null
            && !string.Equals(dto.CardType.Trim(), task.CardType, StringComparison.Ordinal))
            nextCardType = await ResolveCardTypeAsync(db, task.Feature.ProjectId, dto.CardType, ct);

        var nextAssignedRole = task.AssignedRole;
        if (dto.ClearAssignedRole || dto.AssignedRole is "")
            nextAssignedRole = null;
        else if (dto.AssignedRole is not null)
            nextAssignedRole = FleetRouting.NormalizeRole(dto.AssignedRole);

        var nextRequired = task.RequiredCapabilities;
        if (dto.ClearRequiredCapabilities)
            nextRequired = null;
        else if (dto.RequiredCapabilities is not null)
        {
            var normalized = FleetRouting.NormalizeRequiredCapabilities(dto.RequiredCapabilities);
            nextRequired = normalized.Count == 0 ? null : FleetRouting.SerializeList(normalized);
        }

        var nextPreferredCli = task.PreferredCli;
        if (dto.ClearPreferredCli || dto.PreferredCli is "")
            nextPreferredCli = null;
        else if (dto.PreferredCli is not null)
            nextPreferredCli = FleetRouting.OptionalCli(dto.PreferredCli);

        var effectiveStatus = dto.Status ?? task.Status;
        if (effectiveStatus != task.Status)
            await FleetStatusLease.EnsureHolderAsync(db, task, actor, verifyLeaseAt ?? DateTime.UtcNow, ct, dto.MachineId, dto.LaneId);
        if (dto.CompletedAt.HasValue && effectiveStatus != WorkStatus.Done)
            throw new ValidationException("CompletedAt can only be set when task status is Done.");

        int? resolvedParentFeatureId = null;
        if (!dto.ClearParentTask && dto.ParentTaskId is > 0 && dto.ParentTaskId != task.ParentTaskId)
        {
            var parentError = await ProjectGraphDeleter.ValidateParentTaskAsync(
                db, task.Feature.ProjectId, task.Id, dto.ParentTaskId, ct);
            if (parentError is not null)
                throw new ValidationException(parentError);

            resolvedParentFeatureId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == dto.ParentTaskId.Value)
                .Select(t => t.FeatureId)
                .FirstAsync(ct);
        }

        var before = TaskActivitySnapshot(task);
        var oldStatus = task.Status;
        var changedFields = new List<string>();
        var statusChanged = false;
        var sortOrderChanged = false;
        var completionOrderChanged = false;
        var invalidateApproval = false;
        WorkStatus newStatus = oldStatus;
        var now = DateTime.UtcNow;

        if (dto.Name is not null && task.Name != dto.Name.Trim())
        {
            task.Name = dto.Name.Trim();
            changedFields.Add("Name");
        }

        if (dto.ClearExecutiveSummary)
        {
            if (task.ExecutiveSummary is not null)
            {
                task.ExecutiveSummary = null;
                changedFields.Add("ExecutiveSummary");
            }
        }
        else if (dto.ExecutiveSummary is not null)
        {
            var summary = string.IsNullOrWhiteSpace(dto.ExecutiveSummary) ? null : dto.ExecutiveSummary.Trim();
            if (task.ExecutiveSummary != summary)
            {
                task.ExecutiveSummary = summary;
                changedFields.Add("ExecutiveSummary");
            }
        }

        if (dto.Description is not null)
        {
            // Nonblank bodies are authored content: indentation, hard breaks and trailing
            // newlines can be meaningful Markdown. Only an explicit blank value clears it.
            var description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description;
            if (task.Description != description)
            {
                task.Description = description;
                changedFields.Add("Description");
            }
        }

        if (dto.ClearImpact)
        {
            if (task.Impact is not null)
            {
                task.Impact = null;
                changedFields.Add("Impact");
                invalidateApproval = true;
            }
        }
        else if (dto.Impact is not null)
        {
            var impact = string.IsNullOrWhiteSpace(dto.Impact) ? null : dto.Impact.Trim();
            if (task.Impact != impact)
            {
                task.Impact = impact;
                changedFields.Add("Impact");
                invalidateApproval = true;
            }
        }

        if (dto.ClearPlan)
        {
            if (task.Plan is not null)
            {
                task.Plan = null;
                task.PlanUpdatedAt = now;
                changedFields.Add("Plan");
                invalidateApproval = true;
            }
        }
        else if (dto.Plan is not null)
        {
            var plan = string.IsNullOrWhiteSpace(dto.Plan) ? null : dto.Plan;
            if (task.Plan != plan)
            {
                task.Plan = plan;
                task.PlanUpdatedAt = now;
                changedFields.Add("Plan");
                invalidateApproval = true;
            }
        }

        if (dto.Priority is not null && dto.Priority.Value != task.Priority)
        {
            task.Priority = dto.Priority.Value;
            changedFields.Add("Priority");
        }

        if (dto.Assignee is not null)
        {
            var trimmed = string.IsNullOrWhiteSpace(dto.Assignee) ? null : dto.Assignee.Trim();
            if (task.Assignee != trimmed)
            {
                task.Assignee = trimmed;
                changedFields.Add("Assignee");
            }
        }

        // #190: fold SortOrder into THIS save so the whole PUT is one atomic transaction
        // (the endpoint previously persisted it on a SECOND context, leaving a partial-write
        // window). U-13 records a bare reorder through ChangeAudit. It keeps the ordinary
        // field-change comment contract and does not add a discussion comment for a drag.
        if (dto.SortOrder.HasValue && task.SortOrder != dto.SortOrder.Value)
        {
            task.SortOrder = dto.SortOrder.Value;
            sortOrderChanged = true;
        }

        if (dto.ClearCompletionOrder)
        {
            if (task.CompletionOrder is not null)
            {
                task.CompletionOrder = null;
                completionOrderChanged = true;
            }
        }
        else if (dto.CompletionOrder.HasValue && task.CompletionOrder != dto.CompletionOrder.Value)
        {
            task.CompletionOrder = dto.CompletionOrder.Value;
            completionOrderChanged = true;
        }

        var parentFeatureToCascade = (int?)null;
        if (dto.ClearParentTask || dto.ParentTaskId == 0)
        {
            if (task.ParentTaskId is not null)
            {
                task.ParentTaskId = null;
                changedFields.Add("ParentTask");
            }
        }
        else if (dto.ParentTaskId is > 0 && task.ParentTaskId != dto.ParentTaskId.Value)
        {
            task.ParentTaskId = dto.ParentTaskId.Value;
            changedFields.Add("ParentTask");
            if (resolvedParentFeatureId is int pfId && pfId != task.FeatureId)
            {
                task.FeatureId = pfId;
                changedFields.Add("Feature");
                parentFeatureToCascade = pfId;
            }
        }

        if (dto.ClearStoryPoints)
        {
            if (task.StoryPoints is not null)
            {
                task.StoryPoints = null;
                changedFields.Add("StoryPoints");
                invalidateApproval = true;
            }
        }
        else if (dto.StoryPoints.HasValue && task.StoryPoints != dto.StoryPoints.Value)
        {
            task.StoryPoints = dto.StoryPoints.Value;
            changedFields.Add("StoryPoints");
            invalidateApproval = true;
        }

        if (invalidateApproval && (task.PlanApprovedBy is not null || task.PlanApprovedAt is not null))
        {
            task.PlanApprovedBy = null;
            task.PlanApprovedAt = null;
        }

        TaskReadinessResult? startReadiness = null;
        var wasStartOverridden = false;
        if (dto.Status is not null && dto.Status.Value != oldStatus)
        {
            newStatus = dto.Status.Value;

            // Definition-of-Done and Definition-of-Ready gates run before committing any mutation.
            await GateDoneTransitionAsync(db, taskId, oldStatus, newStatus, overrideReason: null, ct);
            (startReadiness, wasStartOverridden) = await GateStartTransitionAsync(
                db, task, task.Feature.ProjectId, oldStatus, newStatus, dto.OverrideReason, ct);
            if (newStatus == WorkStatus.Review)
                await FleetHandoffPipelineGates.EnsureReviewMoveAllowedAsync(db, taskId, ct);
            if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
                await FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, ct);

            task.Status = newStatus;
            // Mirror ChangeStatusAsync's CompletedAt invariant unless caller supplied an explicit CompletedAt for Done.
            if (newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
                task.CompletedAt = dto.CompletedAt.HasValue ? NormalizeCompletedAt(dto.CompletedAt.Value) : now;
            else if (newStatus != WorkStatus.Done)
                task.CompletedAt = null;
            else if (dto.CompletedAt.HasValue)
                task.CompletedAt = NormalizeCompletedAt(dto.CompletedAt.Value);
            ClearWorkerLeaseWhenLeavingInProgress(task, oldStatus);
            changedFields.Add("Status");
            statusChanged = true;
        }
        else if (dto.CompletedAt.HasValue)
        {
            var normalizedCompletedAt = NormalizeCompletedAt(dto.CompletedAt.Value);
            if (task.CompletedAt != normalizedCompletedAt)
            {
                task.CompletedAt = normalizedCompletedAt;
                changedFields.Add("CompletedAt");
            }
        }

        if (dto.ClearSystemMapLink)
        {
            if (task.SystemMapViewSlug is not null || task.SystemMapNodeId is not null)
            {
                task.SystemMapViewSlug = null;
                task.SystemMapNodeId = null;
                changedFields.Add("SystemMapLink");
            }
        }
        else if (dto.SystemMapViewSlug is not null || dto.SystemMapNodeId is not null)
        {
            var nextNodeId = dto.SystemMapNodeId is not null ? normalizedNodeId : task.SystemMapNodeId;
            var nextViewSlug = dto.SystemMapViewSlug is not null ? normalizedViewSlug : task.SystemMapViewSlug;
            if (nextNodeId is null)
            {
                if (normalizedViewSlug is not null)
                    throw new ValidationException("SystemMapNodeId is required when SystemMapViewSlug is provided.");
                nextViewSlug = null;
            }

            if (!string.Equals(task.SystemMapViewSlug, nextViewSlug, StringComparison.Ordinal))
            {
                task.SystemMapViewSlug = nextViewSlug;
                changedFields.Add("SystemMapViewSlug");
            }
            if (!string.Equals(task.SystemMapNodeId, nextNodeId, StringComparison.Ordinal))
            {
                task.SystemMapNodeId = nextNodeId;
                changedFields.Add("SystemMapNodeId");
            }
        }

        if (!string.Equals(task.CardType, nextCardType, StringComparison.Ordinal))
        {
            task.CardType = nextCardType;
            changedFields.Add("CardType");
        }

        if (!string.Equals(task.AssignedRole, nextAssignedRole, StringComparison.Ordinal))
        {
            task.AssignedRole = nextAssignedRole;
            changedFields.Add("AssignedRole");
        }
        if (!string.Equals(task.RequiredCapabilities, nextRequired, StringComparison.Ordinal))
        {
            task.RequiredCapabilities = nextRequired;
            changedFields.Add("RequiredCapabilities");
        }
        if (!string.Equals(task.PreferredCli, nextPreferredCli, StringComparison.Ordinal))
        {
            task.PreferredCli = nextPreferredCli;
            changedFields.Add("PreferredCli");
        }

        // All proposed values matched current state → idempotent, skip save + audit.
        // sortOrderChanged / completionOrderChanged keep a pure reorder from being dropped as a no-op (#190).
        if (changedFields.Count == 0 && !sortOrderChanged && !completionOrderChanged)
            return task;

        if (parentFeatureToCascade is int cascadeFeatureId)
            await CascadeFeatureToDescendantsAsync(db, task.Id, task.Feature.ProjectId, cascadeFeatureId, now, ct);

        task.UpdatedAt = now;

        // If status changed in this Update, emit a StatusChange comment + TaskStatusChanged
        // event (matching ChangeStatusAsync) so the audit trail stays consistent regardless
        // of whether the caller used the dedicated status endpoint or the bulk update path.
        // If other fields also changed, emit an additional Note comment for them.
        if (statusChanged)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Status changed from {oldStatus} to {newStatus}",
                Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
                Type = CommentType.StatusChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, actor,
                "TaskStatusChanged", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' status changed from {oldStatus} to {newStatus}");
            if (wasStartOverridden)
                AddStartOverrideRecords(db, task, task.Feature.ProjectId, actor, dto.OverrideReason!, startReadiness!);
        }

        var nonStatusChanges = changedFields.Where(f => f != "Status").ToList();
        if (nonStatusChanges.Count > 0)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Updated: {string.Join(", ", nonStatusChanges)}",
                Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
                Type = CommentType.Note,
                CreatedAt = now
            });
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, actor,
                "TaskUpdated", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' updated: {string.Join(", ", nonStatusChanges)}");
        }

        if (statusChanged && newStatus == WorkStatus.Done && oldStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.EmitCleanupIfDoneAsync(db, taskId, ct);
        else if (oldStatus == WorkStatus.Done && newStatus != WorkStatus.Done)
            await FleetHandoffPipelineGates.ReopenAsync(db, taskId, newStatus, actor, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return task;
    }

    public async Task<TaskItem> SetRepositoryOverrideAsync(
        int taskId, string? repository, string? actor, CancellationToken ct = default)
    {
        var normalized = string.IsNullOrWhiteSpace(repository) ? null : FleetRepoResolver.NormalizeOwnerName(repository);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Feature).FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (string.Equals(task.RepositoryOverride, normalized, StringComparison.Ordinal))
            return task;

        var now = clock?.Invoke() ?? DateTime.UtcNow;
        var before = TaskActivitySnapshot(task);
        task.RepositoryOverride = normalized;
        task.UpdatedAt = now;
        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = normalized is null
                ? "Cleared the card repository override."
                : $"Set the card repository override to {normalized}.",
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor.Trim(),
            Type = CommentType.Note,
            CreatedAt = now
        });
        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, actor, "TaskUpdated",
            before, TaskActivitySnapshot(task),
            normalized is null ? "Cleared repository override" : $"Repository override {normalized}");
        await db.SaveChangesWithAuditAsync(actor, ct);
        return task;
    }

    private const int MaxNameLength = 500;
    internal const int MaxExecutiveSummaryLength = 1000;

    public async Task<TaskItem> CreateAsync(TaskCreate dto, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await CreateInContextAsync(db, dto, actor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    // Shared with atomic external projection (#507): the caller owns the transaction, including
    // every task, Created comment, TaskCreated event and any additional durable identity rows.
    internal static async Task<TaskItem> CreateInContextAsync(
        AppDbContext db, TaskCreate dto, string? actor, CancellationToken ct = default)
    {
        ValidateCreate(dto);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Task creation requires a caller-owned transaction.");

        // Resolve the project for audit attribution; a missing feature is a distinct,
        // actionable error (the task itself does not exist yet).
        var projectId = await db.Features
            .Where(f => f.Id == dto.FeatureId)
            .Select(f => (int?)f.ProjectId)
            .SingleOrDefaultAsync(ct);
        if (projectId is null)
            throw new FeatureNotFoundException(dto.FeatureId);

        if (dto.ParentTaskId is int parentId)
        {
            var parentError = await ProjectGraphDeleter.ValidateParentTaskAsync(
                db, projectId.Value, taskId: null, parentId, ct);
            if (parentError is not null)
                throw new ValidationException(parentError);

            var parentFeatureId = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == parentId)
                .Select(t => t.FeatureId)
                .FirstAsync(ct);
            if (parentFeatureId != dto.FeatureId)
                throw new ValidationException($"Parent task {parentId} belongs to feature {parentFeatureId}, not feature {dto.FeatureId}.");
        }

        var status = dto.Status ?? WorkStatus.Backlog;
        var priority = dto.Priority ?? TaskPriority.Low;

        var maxSort = await db.Tasks
            .Where(t => t.FeatureId == dto.FeatureId && t.ParentTaskId == dto.ParentTaskId)
            .MaxAsync(t => (double?)t.SortOrder, ct);

        var (createViewSlug, createNodeId) = ValidateCreateSystemMapLink(dto.SystemMapViewSlug, dto.SystemMapNodeId);
        var cardType = await ResolveCardTypeAsync(db, projectId.Value, dto.CardType, ct);
        var assignedRole = string.IsNullOrWhiteSpace(dto.AssignedRole) ? null : FleetRouting.NormalizeRole(dto.AssignedRole);
        var requiredCapabilities = dto.RequiredCapabilities is null
            ? null
            : FleetRouting.SerializeList(FleetRouting.NormalizeRequiredCapabilities(dto.RequiredCapabilities));
        if (requiredCapabilities == "[]") requiredCapabilities = null;
        var preferredCli = FleetRouting.OptionalCli(dto.PreferredCli);

        var now = DateTime.UtcNow;
        var impact = string.IsNullOrWhiteSpace(dto.Impact) ? null : dto.Impact.Trim();
        var plan = string.IsNullOrWhiteSpace(dto.Plan) ? null : dto.Plan;

        var task = new TaskItem
        {
            FeatureId = dto.FeatureId,
            ParentTaskId = dto.ParentTaskId,
            Name = dto.Name.Trim(),
            ExecutiveSummary = string.IsNullOrWhiteSpace(dto.ExecutiveSummary) ? null : dto.ExecutiveSummary.Trim(),
            Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description,
            Impact = impact,
            Plan = plan,
            PlanUpdatedAt = plan is not null ? now : null,
            Status = status,
            Priority = priority,
            Assignee = string.IsNullOrWhiteSpace(dto.Assignee) ? null : dto.Assignee.Trim(),
            SortOrder = dto.SortOrder ?? AllocateAppendSortOrder(maxSort),
            CompletionOrder = dto.CompletionOrder,
            StoryPoints = dto.StoryPoints,
            SystemMapViewSlug = createViewSlug,
            SystemMapNodeId = createNodeId,
            CardType = cardType,
            AssignedRole = assignedRole,
            RequiredCapabilities = requiredCapabilities,
            PreferredCli = preferredCli,
            CompletedAt = status == WorkStatus.Done
                ? (dto.CompletedAt.HasValue ? NormalizeCompletedAt(dto.CompletedAt.Value) : now)
                : null
        };

        TaskReadinessResult? startReadiness = null;
        var wasStartOverridden = false;
        if (status == WorkStatus.InProgress)
        {
            (startReadiness, wasStartOverridden) = await GateStartTransitionAsync(
                db, task, projectId.Value, WorkStatus.Todo, WorkStatus.InProgress, dto.OverrideReason, ct);
        }

        // Atomic create + audit: the first save assigns task.Id (needed by the comment +
        // activity event), the second persists those audit rows. Wrap both in one
        // transaction so a failure can't leave a task without its Created comment /
        // TaskCreated event. EF Core + SQLite supports explicit transactions.
        db.Tasks.Add(task);
        // First save assigns task.Id so the comment + activity event can reference it.
        await db.SaveChangesWithAuditAsync(actor, ct);

        db.TaskComments.Add(new TaskComment
        {
            TaskItemId = task.Id,
            Text = "Task created",
            // Inline REST hardcoded "System"; honor the actor here for parity with the
            // other audit-aware methods (R6). The Created comment is audit-internal.
            Author = string.IsNullOrWhiteSpace(actor) ? "System" : actor!.Trim(),
            Type = CommentType.Created,
            CreatedAt = DateTime.UtcNow
        });

        AddActivityEvent(
            db, projectId.Value, "Task", task.Id, actor,
            "TaskCreated", null, TaskActivitySnapshot(task),
            $"Task '{task.Name}' created");

        if (wasStartOverridden)
            AddStartOverrideRecords(db, task, projectId.Value, actor, dto.OverrideReason!, startReadiness!);

        await db.SaveChangesWithAuditAsync(actor, ct);
        return task;
    }

    /// <summary>The project's spelling of a requested card type, or null for a blank request.</summary>
    private static async Task<string?> ResolveCardTypeAsync(
        AppDbContext db, int projectId, string? requested, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;

        var stored = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.CardTypes)
            .SingleOrDefaultAsync(ct);
        return CardTypeCatalog.TryMatch(stored, requested, out var cardType, out var error)
            ? cardType
            : throw new ValidationException(error);
    }

    internal static void ValidateCreate(TaskCreate dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ValidationException("Name cannot be empty or whitespace.");
        if (dto.Name.Length > MaxNameLength)
            throw new ValidationException($"Name cannot exceed {MaxNameLength} characters.");
        if (dto.ExecutiveSummary is not null && dto.ExecutiveSummary.Trim().Length > MaxExecutiveSummaryLength)
            throw new ValidationException($"ExecutiveSummary cannot exceed {MaxExecutiveSummaryLength} characters.");
        if (dto.Impact is not null && dto.Impact.Trim().Length > MaxImpactLength)
            throw new ValidationException($"Impact must be {MaxImpactLength} characters or fewer.");
        if (dto.Status is not null && !Enum.IsDefined(dto.Status.Value))
            throw new ValidationException($"Invalid status '{dto.Status.Value}'.");
        if (dto.Priority is not null && !Enum.IsDefined(dto.Priority.Value))
            throw new ValidationException($"Invalid priority '{dto.Priority.Value}'.");
        if (dto.SortOrder is not null && !double.IsFinite(dto.SortOrder.Value))
            throw new ValidationException("SortOrder must be a finite number.");
        if (dto.CompletionOrder is not null && !double.IsFinite(dto.CompletionOrder.Value))
            throw new ValidationException("CompletionOrder must be a finite number.");
        if (dto.ParentTaskId is <= 0)
            throw new ValidationException("ParentTaskId must be a positive task id.");
        if (dto.StoryPoints is < ProjectVelocityCalculator.MinStoryPoints or > ProjectVelocityCalculator.MaxStoryPoints)
            throw new ValidationException($"StoryPoints must be between {ProjectVelocityCalculator.MinStoryPoints} and {ProjectVelocityCalculator.MaxStoryPoints}.");

        var effectiveStatus = dto.Status ?? WorkStatus.Backlog;
        if (dto.CompletedAt.HasValue && effectiveStatus != WorkStatus.Done)
            throw new ValidationException("CompletedAt can only be set when task status is Done.");
        _ = ValidateCreateSystemMapLink(dto.SystemMapViewSlug, dto.SystemMapNodeId);
    }

    private static (string? ViewSlug, string? NodeId) ValidateCreateSystemMapLink(string? rawViewSlug, string? rawNodeId)
    {
        if (!Exports.SystemMapSourceHelper.TryNormalizeMapIdentifier(rawViewSlug, "SystemMapViewSlug", out var viewSlug, out var viewErr))
            throw new ValidationException(viewErr!);
        if (!Exports.SystemMapSourceHelper.TryNormalizeMapIdentifier(rawNodeId, "SystemMapNodeId", out var nodeId, out var nodeErr))
            throw new ValidationException(nodeErr!);
        if (viewSlug is not null && nodeId is null)
            throw new ValidationException("SystemMapNodeId is required when SystemMapViewSlug is provided.");
        return (viewSlug, nodeId);
    }

    public async Task DeleteAsync(int taskId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var subtreeTasks = await ProjectGraphDeleter.CollectTaskSubtreeAsync(db, taskId, ct);
        if (subtreeTasks.Count == 0)
            subtreeTasks = [task];
        var subtreeIds = subtreeTasks.Select(t => t.Id).ToList();

        await ProjectGraphDeleter.EnsureNoNonTerminalExternalWritesAsync(db, subtreeIds, ct);

        var deleteMsg = subtreeIds.Count > 1
            ? $"Task '{task.Name}' and {subtreeIds.Count - 1} nested subtask(s) deleted"
            : $"Task '{task.Name}' deleted";
        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, actor,
            "TaskDeleted", TaskActivitySnapshot(task), null,
            deleteMsg);

        await ProjectGraphDeleter.DeleteSubtasksForTasksAsync(db, subtreeIds, ct);
        await ProjectGraphDeleter.DeleteAcceptanceCriteriaForTasksAsync(db, subtreeIds, ct);
        await ProjectGraphDeleter.DeleteTaskLinksAsync(db, subtreeIds, ct);

        db.Tasks.RemoveRange(subtreeTasks);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<int> PromoteSubtasksToChildTasksAsync(
        int projectId,
        int? taskId = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectExists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
        if (!projectExists)
            throw new ProjectNotFoundException(projectId);

        if (taskId is int singleTaskId)
        {
            var singleInfo = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == singleTaskId)
                .Select(t => new { t.Id, ProjectId = t.Feature.ProjectId })
                .FirstOrDefaultAsync(ct);
            if (singleInfo is null)
                throw new TaskNotFoundException(singleTaskId);
            if (singleInfo.ProjectId != projectId)
                throw new ValidationException($"Task {singleTaskId} does not belong to project {projectId}.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var query = db.Tasks
            .Include(t => t.Feature)
            .Include(t => t.Subtasks)
            .Where(t => t.Feature.ProjectId == projectId);
        if (taskId.HasValue)
            query = query.Where(t => t.Id == taskId.Value);

        var parentTasks = (await query.ToListAsync(ct))
            .Where(t => t.Subtasks.Count > 0)
            .OrderBy(t => t.Id)
            .ToList();
        if (parentTasks.Count == 0)
            return 0;

        var existingChildSortMax = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId && t.ParentTaskId != null)
            .GroupBy(t => t.ParentTaskId!.Value)
            .Select(g => new { ParentTaskId = g.Key, MaxSort = g.Max(x => x.SortOrder) })
            .ToDictionaryAsync(x => x.ParentTaskId, x => x.MaxSort, ct);

        var nextSortByParent = new Dictionary<int, double>(existingChildSortMax);
        var now = DateTime.UtcNow;
        var resolvedActor = string.IsNullOrWhiteSpace(actor) ? "User" : actor.Trim();
        var pendingBatch = new List<(Subtask Source, TaskItem Created)>();
        var allMigratedTaskIds = parentTasks.Select(t => t.Id).ToList();
        var promotedCount = 0;

        var taskStateByTask = new Dictionary<int, (TaskItem Owner, Dictionary<int, List<Subtask>> ChildrenBySub, Queue<(Subtask Sub, int ParentTaskId)> Queue, HashSet<int> Visited)>();
        foreach (var owner in parentTasks)
        {
            var subs = owner.Subtasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id).ToList();
            var bySubId = subs.ToDictionary(s => s.Id);
            var childrenBySub = new Dictionary<int, List<Subtask>>();
            var roots = new List<Subtask>();

            foreach (var sub in subs)
            {
                if (sub.ParentSubtaskId is int psid && psid != sub.Id && bySubId.ContainsKey(psid))
                {
                    if (!childrenBySub.TryGetValue(psid, out var list))
                    {
                        list = [];
                        childrenBySub[psid] = list;
                    }
                    list.Add(sub);
                }
                else
                {
                    roots.Add(sub);
                }
            }

            var queue = new Queue<(Subtask, int)>();
            foreach (var r in roots)
                queue.Enqueue((r, owner.Id));

            taskStateByTask[owner.Id] = (owner, childrenBySub, queue, []);
        }

        while (true)
        {
            pendingBatch.Clear();

            foreach (var owner in parentTasks)
            {
                var (taskOwner, childrenBySub, queue, visited) = taskStateByTask[owner.Id];
                var waveCount = queue.Count;
                for (var i = 0; i < waveCount; i++)
                {
                    var (sub, parentTaskId) = queue.Dequeue();
                    if (!visited.Add(sub.Id))
                        continue;

                    var rawText = string.IsNullOrWhiteSpace(sub.Text) ? "Subtask" : sub.Text.Trim();
                    string name;
                    string? desc = null;
                    if (rawText.Length > MaxNameLength)
                    {
                        name = rawText[..(MaxNameLength - 3)].TrimEnd() + "...";
                        desc = rawText;
                    }
                    else
                    {
                        name = rawText;
                    }

                    var sortOrder = nextSortByParent.TryGetValue(parentTaskId, out var prevSort) ? prevSort + 1d : 0d;
                    nextSortByParent[parentTaskId] = sortOrder;

                    var created = new TaskItem
                    {
                        FeatureId = taskOwner.FeatureId,
                        ParentTaskId = parentTaskId,
                        Name = name,
                        Description = desc,
                        Status = sub.Completed ? WorkStatus.Done : WorkStatus.Todo,
                        Priority = taskOwner.Priority,
                        Assignee = taskOwner.Assignee,
                        SortOrder = sortOrder,
                        CreatedAt = sub.CreatedAt == default ? now : sub.CreatedAt,
                        UpdatedAt = now,
                        CompletedAt = sub.Completed ? now : null
                    };

                    db.Tasks.Add(created);
                    pendingBatch.Add((sub, created));
                    promotedCount++;
                }
            }

            if (pendingBatch.Count == 0)
                break;

            await db.SaveChangesWithAuditAsync(resolvedActor, ct);

            foreach (var (sourceSub, createdTask) in pendingBatch)
            {
                db.TaskComments.Add(new TaskComment
                {
                    TaskItemId = createdTask.Id,
                    Text = "Promoted from checklist item to full child task",
                    Author = resolvedActor,
                    Type = CommentType.Created,
                    CreatedAt = now
                });
                AddActivityEvent(
                    db, projectId, "Task", createdTask.Id, resolvedActor,
                    "TaskCreated", null, TaskActivitySnapshot(createdTask),
                    $"Subtask '{createdTask.Name}' promoted to child task");

                var rootOwnerId = sourceSub.TaskItemId;
                if (taskStateByTask.TryGetValue(rootOwnerId, out var state)
                    && state.ChildrenBySub.TryGetValue(sourceSub.Id, out var kids))
                {
                    foreach (var kid in kids)
                        state.Queue.Enqueue((kid, createdTask.Id));
                }
            }
        }

        await ProjectGraphDeleter.DeleteSubtasksForTasksAsync(db, allMigratedTaskIds, ct);
        await db.SaveChangesWithAuditAsync(resolvedActor, ct);
        await tx.CommitAsync(ct);

        return promotedCount;
    }

    private static async Task CascadeFeatureToDescendantsAsync(
        AppDbContext db,
        int rootTaskId,
        int projectId,
        int newFeatureId,
        DateTime now,
        CancellationToken ct)
    {
        var projectTasks = await db.Tasks
            .Where(t => t.Feature.ProjectId == projectId)
            .ToListAsync(ct);

        var childrenByParent = projectTasks
            .Where(t => t.ParentTaskId.HasValue)
            .GroupBy(t => t.ParentTaskId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var visited = new HashSet<int> { rootTaskId };
        var stack = new Stack<int>();
        stack.Push(rootTaskId);

        while (stack.Count > 0)
        {
            var currentId = stack.Pop();
            if (!childrenByParent.TryGetValue(currentId, out var kids))
                continue;

            foreach (var kid in kids)
            {
                if (!visited.Add(kid.Id))
                    continue;

                if (kid.FeatureId != newFeatureId)
                {
                    kid.FeatureId = newFeatureId;
                    kid.UpdatedAt = now;
                }
                stack.Push(kid.Id);
            }
        }
    }

    public async Task DeleteProjectAsync(int projectId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null)
            throw new ProjectNotFoundException(projectId);

        // Snapshot + emit the audit event BEFORE removal. ActivityEvent has no FK to the
        // project (Project is Ignored in AppDbContext), so the row survives the delete.
        AddActivityEvent(
            db, projectId, "Project", projectId, actor,
            "ProjectDeleted", ProjectActivitySnapshot(project), null,
            $"Project '{project.Name}' deleted");

        // FK-safe child cleanup (features -> tasks -> leaf-first subtasks + acceptance criteria
        // + comments; requirement links nulled) — shared with the REST delete path via the
        // service-layer ProjectGraphDeleter so both surfaces behave identically (#155). A single
        // SaveChanges makes the children removal, the project removal, and the audit row one
        // atomic unit.
        await ProjectGraphDeleter.DeleteProjectChildrenAsync(db, projectId, ct, actor);
        db.Projects.Remove(project);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
    }

    private static object ProjectActivitySnapshot(Project project) => new
    {
        project.Id,
        project.Name,
        project.Description,
        project.Goals,
        project.Readme
    };

    /// <summary>
    /// Claims <paramref name="taskId"/> for <paramref name="actor"/>, taking over stale claims
    /// and throwing <see cref="TaskClaimConflictException"/> for fresh claims held by someone else (#429).
    /// Also assigns <see cref="TaskItem.Assignee"/> atomically when unassigned (or when
    /// <paramref name="assignToActor"/> is <c>true</c>).
    /// </summary>
    public async Task EnsureReadyToStartAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Feature).FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for readiness.");
        if (task.Status == WorkStatus.InProgress)
            return;
        await GateStartTransitionAsync(db, task, task.Feature.ProjectId, task.Status, WorkStatus.InProgress, null, ct);
    }

    public async Task<TaskItem> ClaimAsync(int taskId, string actor, CancellationToken ct = default, bool? assignToActor = null)
    {
        // The REST endpoint maps a blank actor to 422; surface it as a ValidationException.
        if (string.IsNullOrWhiteSpace(actor))
            throw new ValidationException("Actor is required.");
        var trimmedActor = actor.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Open the write lock BEFORE reading the task row so the check-then-update is fully
        // serialized (#156, #429). Without a transaction spanning both, a concurrent ClaimAsync
        // that commits between our read and our UPDATE could produce two holders for the same task.
        // Microsoft.Data.Sqlite issues BEGIN IMMEDIATE for this overload, reserving the write slot
        // up front rather than on first write — the same pattern ChangeStatusAsync uses.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var result = await ClaimInContextAsync(db, taskId, trimmedActor, _clock(), _claimTtl, assignToActor, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    internal static async Task<TaskItem> ClaimInContextAsync(AppDbContext db, int taskId,
        string trimmedActor, DateTime now, TimeSpan ttl, bool? assignToActor, CancellationToken ct)
    {
        // #195: AsNoTracking — the claim is persisted via the conditional ExecuteUpdateAsync
        // below, so the loaded entity is only for validation + the audit snapshot. Not tracking
        // it stops SaveChanges from emitting a redundant Tasks UPDATE next to the event insert.
        var task = await db.Tasks
            .Include(t => t.Feature)
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        GuardOrdinaryClaim(task, trimmedActor);
        await FleetLeaseStore.CheckStopAsync(db, taskId, trimmedActor, ct);
        // A claim past its TTL is abandoned and may be taken over (#429). Without this a crashed
        // or rate-limited agent holds its task forever and nothing can recover it: ClaimedAt was
        // written and displayed but never compared to the clock anywhere in src/.
        var existingClaimIsStale = ClaimPolicy.IsStale(
            task.ClaimedBy, task.ClaimedAt, now, ttl);
        var previousHolder = task.ClaimedBy;
        var previousClaimedAt = task.ClaimedAt;

        // Claimed by someone else and still FRESH → conflict (API → 409). Same actor is idempotent.
        if (!string.IsNullOrWhiteSpace(task.ClaimedBy)
            && !ClaimPolicy.IsSameActor(task.ClaimedBy, trimmedActor)
            && !existingClaimIsStale)
        {
            throw new TaskClaimConflictException(taskId, task.ClaimedBy, task.ClaimedAt);
        }

        // Same-actor re-claim IS the heartbeat (#443). It must refresh ClaimedAt on BOTH the fresh
        // and the stale path.
        if (ClaimPolicy.IsSameActor(task.ClaimedBy, trimmedActor))
        {
            var renewedFromStale = existingClaimIsStale;
            var beforeRenew = TaskActivitySnapshot(task);
            var heldBy = task.ClaimedBy;   // captured for the EF Core closure
            var shouldAssignSameActor =
                (assignToActor == true && !string.Equals(task.Assignee, trimmedActor, StringComparison.Ordinal))
                || (assignToActor is null && renewedFromStale && string.IsNullOrWhiteSpace(task.Assignee));
            var targetSameActorAssignee = shouldAssignSameActor ? trimmedActor : task.Assignee;

            int renewed;
            if (renewedFromStale)
            {
                renewed = await db.Tasks
                    .Where(t => t.Id == taskId && t.ClaimedBy == heldBy)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.ClaimedAt, now)
                        .SetProperty(t => t.UpdatedAt, now)
                        .SetProperty(t => t.Assignee, targetSameActorAssignee)
                        .SetProperty(t => t.LeaseExpiresAt, (DateTime?)null), ct);
            }
            else if (shouldAssignSameActor)
            {
                renewed = await db.Tasks
                    .Where(t => t.Id == taskId && t.ClaimedBy == heldBy)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.ClaimedAt, now)
                        .SetProperty(t => t.UpdatedAt, now)
                        .SetProperty(t => t.Assignee, targetSameActorAssignee)
                        .SetProperty(t => t.LeaseExpiresAt, (DateTime?)null), ct);
            }
            else
            {
                // Fresh heartbeat: ClaimedAt ONLY. UpdatedAt stays put so a 5-minute cadence cannot
                // fake task activity on Home. The saved lease timestamp has its own audit event.
                // Ordinary claim renewals clear a leftover worker lease so the stall sweeper cannot
                // treat a later 24-hour claim as an expired 10-minute lease. WorkerLeaseService
                // writes LeaseExpiresAt again immediately after its own heartbeat claim.
                renewed = await db.Tasks
                    .Where(t => t.Id == taskId && t.ClaimedBy == heldBy)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.ClaimedAt, now)
                        .SetProperty(t => t.LeaseExpiresAt, (DateTime?)null), ct);
            }

            if (renewed == 0)
            {
                var current = await db.Tasks.AsNoTracking()
                    .Where(t => t.Id == taskId)
                    .Select(t => new { t.ClaimedBy, t.ClaimedAt, t.UpdatedAt, t.Assignee })
                    .FirstOrDefaultAsync(ct)
                    ?? throw new TaskNotFoundException(taskId);
                if (!string.IsNullOrWhiteSpace(current.ClaimedBy)
                    && !ClaimPolicy.IsSameActor(current.ClaimedBy, trimmedActor))
                    throw new TaskClaimConflictException(taskId, current.ClaimedBy, current.ClaimedAt);
                task.ClaimedBy = current.ClaimedBy;
                task.ClaimedAt = current.ClaimedAt;
                task.UpdatedAt = current.UpdatedAt;
                task.Assignee = current.Assignee;
                if (!string.IsNullOrWhiteSpace(current.ClaimedBy))
                {
                    return task;
                }
            }
            else
            {
                task.ClaimedAt = now;
                task.Assignee = targetSameActorAssignee;
                task.LeaseExpiresAt = null;
                if (renewedFromStale)
                {
                    // Recovering an already-expired claim IS worth a timeline row: it explains why the
                    // task did not get stolen. Fresh renewals use a separate heartbeat event below.
                    task.UpdatedAt = now;
                    AddActivityEvent(
                        db, task.Feature.ProjectId, "Task", task.Id, trimmedActor,
                        "TaskClaimRenewed", beforeRenew, TaskActivitySnapshot(task),
                        $"Task '{task.Name}' claim renewed by {trimmedActor} "
                        + $"({ClaimPolicy.DescribeClaimAge(now, previousClaimedAt, ttl)})");
                    await db.SaveChangesWithAuditAsync(trimmedActor, ct);
                }
                else
                {
                    if (shouldAssignSameActor)
                        task.UpdatedAt = now;
                    AddActivityEvent(db, task.Feature.ProjectId, "Task", task.Id, trimmedActor,
                        "TaskClaimHeartbeat", beforeRenew, TaskActivitySnapshot(task),
                        $"Task '{task.Name}' claim heartbeat by {trimmedActor}");
                    await db.SaveChangesWithAuditAsync(trimmedActor, ct);
                }

                return task;
            }
        }

        var before = TaskActivitySnapshot(task);

        // Race-safe claim (R4) with atomic assignee sync when unassigned (or assignToActor=true).
        var isUnclaimedHolder = string.IsNullOrWhiteSpace(task.ClaimedBy);
        var capturedClaimedBy = task.ClaimedBy;   // captured for EF Core closure
        var staleCutoff = ClaimPolicy.StaleCutoff(now, ttl);
        var skewHorizon = now + ClaimPolicy.MaxClockSkew;
        var shouldAssign = assignToActor == true || (assignToActor is null && string.IsNullOrWhiteSpace(task.Assignee));
        var targetAssignee = shouldAssign ? trimmedActor : task.Assignee;
        var claimed = await db.Tasks
            .Where(t => t.Id == taskId
                        && ((isUnclaimedHolder && t.ClaimedBy == capturedClaimedBy)
                            || (!isUnclaimedHolder && existingClaimIsStale
                                && (t.ClaimedAt == null || t.ClaimedAt < staleCutoff
                                    || t.ClaimedAt > skewHorizon))))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ClaimedBy, trimmedActor)
                .SetProperty(t => t.ClaimedAt, now)
                .SetProperty(t => t.UpdatedAt, now)
                .SetProperty(t => t.Assignee, targetAssignee)
                .SetProperty(t => t.LeaseExpiresAt, (DateTime?)null), ct);

        if (claimed == 0)
        {
            // Another request claimed the task between our check and our write. Re-read the
            // current owner: same actor ⇒ idempotent success, otherwise a genuine 409 conflict.
            var current = await db.Tasks.AsNoTracking()
                .Where(t => t.Id == taskId)
                .Select(t => new { t.ClaimedBy, t.ClaimedAt, t.UpdatedAt, t.Assignee })
                .FirstOrDefaultAsync(ct)
                ?? throw new TaskNotFoundException(taskId);
            if (ClaimPolicy.IsSameActor(current.ClaimedBy, trimmedActor))
            {
                // Reconcile the stale loaded entity with the concurrent winner's values.
                task.ClaimedBy = current.ClaimedBy;
                task.ClaimedAt = current.ClaimedAt;
                task.UpdatedAt = current.UpdatedAt;
                task.Assignee = current.Assignee;
                return task;
            }
            throw new TaskClaimConflictException(taskId, current.ClaimedBy!, current.ClaimedAt);
        }

        // We won the claim. Mirror the persisted values onto the loaded entity so the audit
        // snapshot + return value are accurate, then emit the TaskClaimed event.
        task.ClaimedBy = trimmedActor;
        task.ClaimedAt = now;
        task.UpdatedAt = now;
        task.Assignee = targetAssignee;
        task.LeaseExpiresAt = null;

        // A steal is audited as its OWN event type, not a plain TaskClaimed. Someone reading the
        // timeline needs to see that a claim was taken from a named holder, and how old it was —
        // a TaskClaimed row here would silently overwrite that fact.
        var wasSteal = existingClaimIsStale && !string.IsNullOrWhiteSpace(previousHolder);
        if (wasSteal)
        {
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, trimmedActor,
                "TaskClaimStolen", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' claim taken over by {trimmedActor} from {previousHolder} "
                + $"({ClaimPolicy.DescribeClaimAge(now, previousClaimedAt, ttl)})");
        }
        else
        {
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, trimmedActor,
                "TaskClaimed", before, TaskActivitySnapshot(task),
                $"Task '{task.Name}' claimed by {trimmedActor}");
        }

        await db.SaveChangesWithAuditAsync(trimmedActor, ct);
        return task;
    }

    /// <inheritdoc />
    public Task<TaskItem> AssignAsync(
        int taskId,
        string? assignee,
        string? actor,
        bool claim = false,
        bool startWork = false,
        CancellationToken ct = default)
        => AssignAsync(taskId, assignee, actor, claim, startWork, overrideReason: null, ct);

    /// <inheritdoc />
    public async Task<TaskItem> AssignAsync(
        int taskId,
        string? assignee,
        string? actor,
        bool claim,
        bool startWork,
        string? overrideReason,
        CancellationToken ct = default)
    {
        var trimmedAssignee = string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim();
        if (trimmedAssignee is not null && trimmedAssignee.Length > 200)
            throw new ValidationException("Assignee must be 200 characters or fewer.");

        var trimmedActor = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim();
        var claimActor = claim ? trimmedAssignee ?? trimmedActor : null;
        if (claim && string.IsNullOrWhiteSpace(claimActor))
            throw new ValidationException("An assignee or actor is required when claiming a task.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var task = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var now = _clock();
        string? claimEventType = null;
        string? claimMessage = null;
        bool isFreshHeartbeatOnly = false;

        if (claim)
        {
            GuardOrdinaryClaim(task, claimActor);
            await FleetLeaseStore.CheckStopAsync(db, taskId, claimActor, ct);
            var previousHolder = task.ClaimedBy;
            var previousClaimedAt = task.ClaimedAt;
            var existingClaimIsStale = ClaimPolicy.IsStale(previousHolder, previousClaimedAt, now, _claimTtl);

            if (!string.IsNullOrWhiteSpace(previousHolder)
                && !ClaimPolicy.IsSameActor(previousHolder, claimActor)
                && !existingClaimIsStale)
            {
                throw new TaskClaimConflictException(taskId, previousHolder, previousClaimedAt);
            }

            if (ClaimPolicy.IsSameActor(previousHolder, claimActor))
            {
                if (existingClaimIsStale)
                {
                    claimEventType = "TaskClaimRenewed";
                    claimMessage = $"Task '{task.Name}' claim renewed by {claimActor} ({ClaimPolicy.DescribeClaimAge(now, previousClaimedAt, _claimTtl)})";
                }
                else
                {
                    claimEventType = "TaskClaimHeartbeat";
                    claimMessage = $"Task '{task.Name}' claim heartbeat by {claimActor}";
                    isFreshHeartbeatOnly = true;
                }
            }
            else if (existingClaimIsStale && !string.IsNullOrWhiteSpace(previousHolder))
            {
                claimEventType = "TaskClaimStolen";
                claimMessage = $"Task '{task.Name}' claim taken over by {claimActor} from {previousHolder} ({ClaimPolicy.DescribeClaimAge(now, previousClaimedAt, _claimTtl)})";
            }
            else
            {
                claimEventType = "TaskClaimed";
                claimMessage = $"Task '{task.Name}' claimed by {claimActor}";
            }
        }

        var oldStatus = task.Status;
        var statusChanged = startWork && (oldStatus is WorkStatus.Backlog or WorkStatus.Todo);

        TaskReadinessResult? startReadiness = null;
        var wasStartOverridden = false;
        if (statusChanged)
        {
            await FleetStatusLease.EnsureHolderAsync(db, task, trimmedActor, now, ct);
            (startReadiness, wasStartOverridden) = await GateStartTransitionAsync(
                db, task, task.Feature.ProjectId, oldStatus, WorkStatus.InProgress, overrideReason, ct);
        }

        var before = TaskActivitySnapshot(task);
        var auditActor = trimmedActor ?? claimActor;
        var commentAuthor = auditActor ?? "System";

        var assigneeChanged = !string.Equals(task.Assignee, trimmedAssignee, StringComparison.Ordinal);
        if (assigneeChanged)
            task.Assignee = trimmedAssignee;

        if (statusChanged)
        {
            task.Status = WorkStatus.InProgress;
            task.CompletedAt = null;
        }

        if (claim)
        {
            task.ClaimedBy = claimActor;
            task.ClaimedAt = now;
            task.LeaseExpiresAt = null;
        }

        if (!assigneeChanged && !statusChanged && !claim)
            return task;

        if (assigneeChanged || statusChanged || !isFreshHeartbeatOnly)
            task.UpdatedAt = now;

        var after = TaskActivitySnapshot(task);

        if (assigneeChanged)
        {
            var assigneeText = trimmedAssignee is null ? "Unassigned" : $"Assigned to {trimmedAssignee}";
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = assigneeText,
                Author = commentAuthor,
                Type = CommentType.AssigneeChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, auditActor,
                "TaskUpdated", before, after,
                $"Task '{task.Name}' {(trimmedAssignee is null ? "unassigned" : $"assigned to {trimmedAssignee}")}");
        }

        if (statusChanged)
        {
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = task.Id,
                Text = $"Status changed from {oldStatus} to {WorkStatus.InProgress}",
                Author = commentAuthor,
                Type = CommentType.StatusChange,
                CreatedAt = now
            });
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, auditActor,
                "TaskStatusChanged", before, after,
                $"Task '{task.Name}' status changed from {oldStatus} to {WorkStatus.InProgress}");
            if (wasStartOverridden)
                AddStartOverrideRecords(db, task, task.Feature.ProjectId, auditActor, overrideReason!, startReadiness!);
        }

        if (claim && claimEventType is not null)
        {
            AddActivityEvent(
                db, task.Feature.ProjectId, "Task", task.Id, claimActor,
                claimEventType, before, after, claimMessage);
        }

        await db.SaveChangesWithAuditAsync(auditActor, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskItem> ReleaseAsync(int taskId, string actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new ValidationException("Actor is required.");
        var trimmedActor = actor.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await ReleaseInContextAsync(db, taskId, trimmedActor, ct);
    }

    internal static async Task<TaskItem> ReleaseInContextAsync(AppDbContext db, int taskId,
        string trimmedActor, CancellationToken ct)
    {
        // The conditional update persists the release. The loaded task supplies the response
        // and audit snapshot, with no tracked entity update to duplicate the write.
        var candidates = db.Tasks.Include(t => t.Feature).AsNoTracking();
        var task = await candidates.FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        GuardOrdinaryClaim(task, trimmedActor);
        var authorizedHolder = task.ClaimedBy;
        if (authorizedHolder is null && task.ClaimedAt is null)
            return task;
        if (string.IsNullOrWhiteSpace(authorizedHolder))
            throw new TaskClaimStateChangedException(taskId, authorizedHolder, task.ClaimedAt);
        if (!ClaimPolicy.IsSameActor(authorizedHolder, trimmedActor))
            throw new TaskClaimConflictException(taskId, authorizedHolder, task.ClaimedAt);

        var authorizedClaimedAt = task.ClaimedAt;
        var before = TaskActivitySnapshot(task);
        var now = DateTime.UtcNow;

        // The claim clear and TaskReleased event commit together (#156).
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;

        // Match the exact authorized lease snapshot. SQLite does not participate in actor
        // case folding, and a renewal or re-claim may change the lease with the same holder.
        var released = await db.Tasks
            .Where(t => t.Id == taskId && t.ClaimedBy == authorizedHolder
                        && t.ClaimedAt == authorizedClaimedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ClaimedBy, (string?)null)
                .SetProperty(t => t.ClaimedAt, (DateTime?)null)
                .SetProperty(t => t.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(t => t.UpdatedAt, now), ct);

        if (released == 0)
        {
            var current = await candidates.FirstOrDefaultAsync(t => t.Id == taskId, ct)
                ?? throw new TaskNotFoundException(taskId);
            if (!string.IsNullOrWhiteSpace(current.ClaimedBy)
                && !ClaimPolicy.IsSameActor(current.ClaimedBy, trimmedActor))
                throw new TaskClaimConflictException(taskId, current.ClaimedBy, current.ClaimedAt);
            if (current.ClaimedBy is not null || current.ClaimedAt is not null)
                throw new TaskClaimStateChangedException(taskId, current.ClaimedBy, current.ClaimedAt);
            return current;
        }

        task.ClaimedBy = null;
        task.ClaimedAt = null;
        task.LeaseExpiresAt = null;
        task.UpdatedAt = now;

        AddActivityEvent(
            db, task.Feature.ProjectId, "Task", task.Id, trimmedActor,
            "TaskReleased", before, TaskActivitySnapshot(task),
            $"Task '{task.Name}' released by {trimmedActor}");

        await db.SaveChangesWithAuditAsync(trimmedActor, ct);
        if (tx != null) await tx.CommitAsync(ct);
        return task;
    }

    public async Task<TaskComment> AddCommentAsync(int taskId, string text, string? author, CommentType type, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await AddCommentInContextAsync(db, taskId, text, author, type, actor, ct);
    }

    private const string CompleteGitHubCommentMarker = "<!-- kanbanflow-comment:complete -->";
    private const string LegacyCommentTruncationFooter = "…(truncated — read it on GitHub)";
    private static readonly Regex GitHubReviewHeader = new(
        @"\A_\[PR #(?<number>[1-9][0-9]*) review · \*\*[A-Z_]+\*\*\]\(https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/pull/\k<number>(?:#pullrequestreview-[1-9][0-9]*)?\)_\r?\n\r?\n",
        RegexOptions.CultureInvariant);

    public async Task<(TaskComment Comment, bool Created)> ImportGitHubCommentAsync(
        int taskId, string githubCommentId, string text, string? author, CommentType type, string? actor, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(githubCommentId) ||
            githubCommentId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>'))
            throw new ValidationException("A valid GitHub comment node ID is required.");

        var sourceMarker = $"<!-- gh:{githubCommentId} -->";
        var sourceMarkerLength = LeadingCommentLineLength(text, sourceMarker);
        var completeMarkerLength = sourceMarkerLength < 0
            ? -1
            : LeadingCommentLineLength(text.AsSpan(sourceMarkerLength), CompleteGitHubCommentMarker);
        if (completeMarkerLength < 0)
            throw new ValidationException("Text must start with the matching GitHub comment marker and a complete-comment marker.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // SQLite begins an immediate transaction here. Reserve its writer before checking for an
        // existing copy so concurrent imports through any app instance serialize.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var candidates = await db.TaskComments.AsNoTracking()
            .Where(c => c.TaskItemId == taskId && c.Text.StartsWith(sourceMarker))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);

        var bodyOffset = sourceMarkerLength + completeMarkerLength;
        var existing = candidates.FirstOrDefault(c => IsCompleteGitHubComment(c.Text, sourceMarker, text.AsSpan(bodyOffset)));
        if (existing is not null)
        {
            await transaction.CommitAsync(ct);
            return (existing, false);
        }

        var comment = await AddCommentInContextAsync(db, taskId, text, author, type, actor, ct);
        await transaction.CommitAsync(ct);
        return (comment, true);
    }

    private static int LeadingCommentLineLength(ReadOnlySpan<char> text, string marker)
    {
        var end = text.IndexOf('\n');
        return end >= 0 && text[..end].TrimEnd('\r').SequenceEqual(marker) ? end + 1 : -1;
    }

    private static bool IsCompleteGitHubComment(string text, string sourceMarker, ReadOnlySpan<char> incomingBody)
    {
        var sourceMarkerLength = LeadingCommentLineLength(text, sourceMarker);
        if (sourceMarkerLength < 0)
            return false;

        var body = text.AsSpan(sourceMarkerLength);
        // Legacy comments have no completeness marker. A literal truncation footer in the
        // original source still counts as complete when the saved source matches exactly.
        return LeadingCommentLineLength(body, CompleteGitHubCommentMarker) >= 0 ||
            !body.TrimEnd().EndsWith(LegacyCommentTruncationFooter, StringComparison.Ordinal) ||
            body.SequenceEqual(incomingBody) ||
            GitHubReviewBodiesMatch(body, incomingBody);
    }

    private static bool GitHubReviewBodiesMatch(ReadOnlySpan<char> saved, ReadOnlySpan<char> incoming)
    {
        // Review links and verdicts in the generated headers can change independently of the body.
        var savedHeader = GitHubReviewHeader.EnumerateMatches(saved);
        if (!savedHeader.MoveNext())
            return false;

        var incomingHeader = GitHubReviewHeader.EnumerateMatches(incoming);
        return incomingHeader.MoveNext() &&
            saved[savedHeader.Current.Length..].SequenceEqual(incoming[incomingHeader.Current.Length..]);
    }

    internal static async Task<TaskComment> AddCommentInContextAsync(AppDbContext db, int taskId, string text, string? author, CommentType type, string? actor, CancellationToken ct)
    {
        // Resolve project (and prove the task exists) in one round-trip.
        var projectId = await db.Tasks
            .Where(t => t.Id == taskId)
            .Select(t => (int?)t.Feature.ProjectId)
            .SingleOrDefaultAsync(ct);
        if (projectId is null)
            throw new TaskNotFoundException(taskId);

        if (string.IsNullOrWhiteSpace(text))
            throw new ValidationException("Text cannot be empty or whitespace.");

        // Only user-facing comment types may be authored directly; system types
        // (StatusChange/Created/FeatureChange/…) are emitted by the service itself.
        if (!AllowedUserCommentTypes.Contains(type.ToString()))
            throw new ValidationException(
                $"Invalid comment type '{type}'. Allowed values: {string.Join(", ", AllowedUserCommentTypes)}.");

        var comment = new TaskComment
        {
            TaskItemId = taskId,
            Text = text,
            Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            Type = type,
            CreatedAt = DateTime.UtcNow
        };

        db.TaskComments.Add(comment);
        AddActivityEvent(
            db, projectId.Value, "Task", taskId, actor,
            "TaskCommentAdded", null, new { comment.Text, comment.Author }, "Comment added");

        await db.SaveChangesWithAuditAsync(actor, ct);
        return comment;
    }

    // ── Comment-type policy (single source of truth) ──
    // Canonical set + order of user-authorable CommentTypes. Edge layers (REST, MCP) defer
    // to IsUserCommentType for validation and reference THIS list for their 422 message body,
    // so there is exactly one definition (R3).
    public static readonly string[] AllowedUserCommentTypes =
    [
        nameof(CommentType.Note),
        nameof(CommentType.Decision),
        nameof(CommentType.Question),
        nameof(CommentType.Blocked),
        nameof(CommentType.Handoff),
        nameof(CommentType.Verification),
        nameof(CommentType.Comment)
    ];

    public bool IsUserCommentType(CommentType type) =>
        type switch
        {
            CommentType.Note => true,
            CommentType.Decision => true,
            CommentType.Question => true,
            CommentType.Blocked => true,
            CommentType.Handoff => true,
            CommentType.Verification => true,
            CommentType.Comment => true,
            _ => false
        };

}
