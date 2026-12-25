using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace KanbanFlow.Services;

// Use the original request for all three calls. Never round the board's timestamp
// to JavaScript milliseconds. Only release takes an outcome (Todo or Review).
public sealed record DispatchRequest(
    string RunId, string AttemptId, string WorkerId, string Machine,
    DateTime ExpectedUpdatedAt, string ExpectedAssignee, int[] DependencyIds, string? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CancelUnconfirmed = false);

public sealed record DispatchResult(
    int ProjectId, int TaskId, string RunId, string AttemptId, string WorkerId, string Machine,
    string? ClaimedBy, string Status, DateTime UpdatedAt, string State, bool Replay, bool CanStart);

public sealed class DispatchConflictException(string message) : Exception(message) { }

public sealed partial class TaskService
{
    // The task row owns the lease. The durable receipt is an event in the same
    // transaction, never a second queue. It also survives release and restart.
    private sealed record DispatchReceipt(
        DispatchRequest Request, string Station, long PlacementRevision, long TaskTicks, string Outcome, string RecordedStatus);

    private static string DispatchHash(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static bool DispatchActor(string? actor) => actor != null &&
        Regex.IsMatch(actor, @"\AGSD/(?:pc|vm):[A-Za-z0-9_.-]{1,64}/[0-9a-fA-F]{64}\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void GuardOrdinaryClaim(TaskItem task, string? actor)
    {
        // A normal heartbeat, release, or TTL takeover cannot resolve an uncertain run.
        if (DispatchActor(task.ClaimedBy) || DispatchActor(actor))
            throw new TaskClaimConflictException(task.Id, task.ClaimedBy, task.ClaimedAt);
    }

    private static void CheckDispatch(bool condition, string reason)
    {
        if (!condition) throw new DispatchConflictException(reason);
    }

    internal async Task<DispatchResult> DispatchAsync(int projectId, int taskId, string operation,
        DispatchRequest request, CancellationToken ct = default)
    {
        static bool Id(string? value) => value != null &&
            Regex.IsMatch(value, @"\A[A-Za-z0-9_.:-]{1,128}\z");
        if (projectId <= 0 || taskId <= 0 || operation is not ("claim" or "verify" or "release") ||
            !Id(request.RunId) || !Id(request.AttemptId) || !Id(request.WorkerId) ||
            request.Machine is null || !Regex.IsMatch(request.Machine, @"\A(?:(?:pc|vm):)?[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z") ||
            request.ExpectedUpdatedAt == default || request.ExpectedAssignee is null or { Length: > 200 } ||
            request.DependencyIds is null || request.DependencyIds.Any(id => id <= 0 || id == taskId) ||
            request.DependencyIds.Distinct().Count() != request.DependencyIds.Length ||
            (request.CancelUnconfirmed && (operation != "release" || request.Outcome == "Review")) ||
            (operation == "release" ? request.Outcome is not (null or "Todo" or "Review") : request.Outcome != null))
            throw new ValidationException("Use a complete dispatch identity, source version, owner and native prerequisites.");

        var outcome = request.Outcome ?? "Todo";
        var cancelUnconfirmed = request.CancelUnconfirmed;
        request = request with
        {
            ExpectedUpdatedAt = NormalizeCompletedAt(request.ExpectedUpdatedAt),
            DependencyIds = request.DependencyIds.Order().ToArray(), Outcome = null, CancelUnconfirmed = false
        };
        var key = DispatchHash(new { projectId, taskId, request.RunId, request.AttemptId });
        var identity = DispatchHash(new { projectId, taskId, request });
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Same BEGIN IMMEDIATE barrier as ClaimAsync, before any admission reads.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.Include(t => t.Feature).ThenInclude(f => f.Project)
            .Include(t => t.AcceptanceCriteria).Include(t => t.Comments).AsSplitQuery()
            .SingleOrDefaultAsync(t => t.Id == taskId && t.Feature.ProjectId == projectId, ct)
            ?? throw new TaskNotFoundException(taskId);
        var now = _clock();
        var previous = await db.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == "GsdDispatch" && e.EntityKey == key)
            .OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct);
        var binding = previous == null ? null :
            JsonSerializer.Deserialize<DispatchReceipt>(previous.AfterJson!, ActivityJsonOptions)
            ?? throw new DispatchConflictException("Invalid dispatch receipt. Reconcile this attempt.");
        DispatchResult Result(bool released, bool replay, bool canStart) => new(
            projectId, taskId, request.RunId, request.AttemptId, request.WorkerId, request.Machine,
            released ? null : task.ClaimedBy, task.Status.ToString(),
            DateTime.SpecifyKind(task.UpdatedAt, DateTimeKind.Unspecified),
            released ? "released" : "held", replay, canStart);

        if (binding != null)
        {
            CheckDispatch(DispatchHash(new { projectId, taskId, request = binding.Request }) == identity,
                "The attempt is already bound to a different request.");
            if (previous!.EventType is "DispatchCancelled" or "DispatchReleased")
            {
                CheckDispatch(operation == "release" && outcome == binding.Outcome &&
                    (previous.EventType != "DispatchCancelled" || cancelUnconfirmed),
                    "This attempt was already released. Reconcile before proceeding.");
                // A response lost after commit must not leave an unrecoverable
                // outbox entry. Replay only the historical receipt, never the
                // status or version of a new holder and never change the card.
                return Result(true, true, false) with
                {
                    Status = binding.RecordedStatus,
                    UpdatedAt = new DateTime(binding.TaskTicks, DateTimeKind.Unspecified)
                };
            }
            CheckDispatch(previous.EventType == "DispatchHeld" && task.ClaimedBy == previous.Actor &&
                task.ClaimedBy == $"GSD/{binding.Station}/{identity}", "The dispatch holder changed.");
        }
        else if (cancelUnconfirmed)
        {
            // The original POST may still be in flight. If cancellation wins
            // the writer lock, fence that attempt permanently. This is a run
            // event, not a card edit. It must not invalidate another holder.
            db.ActivityEvents.Add(new ActivityEvent
            {
                ProjectId = projectId, EntityType = "GsdDispatch", EntityKey = key, EntityId = taskId,
                Actor = db.DefaultAuditActor, EventType = "DispatchCancelled",
                AfterJson = JsonSerializer.Serialize(new DispatchReceipt(request, request.Machine, 0,
                    task.UpdatedAt.Ticks, outcome, task.Status.ToString()), ActivityJsonOptions),
                Message = $"Cancelled unconfirmed dispatch {request.RunId}/{request.AttemptId} for #{taskId}."
            });
            await db.SaveChangesWithAuditAsync(db.DefaultAuditActor, ct);
            await tx.CommitAsync(ct);
            return Result(true, false, false);
        }
        else
        {
            CheckDispatch(operation == "claim", "No matching dispatch claim exists.");
        }

        var releasing = operation == "release";
        var actor = task.ClaimedBy;
        var station = binding?.Station;
        var placementRevision = binding?.PlacementRevision ?? 0;
        // Completing a task requires the same live, unchanged work as renewal.
        // Plain cancellation must remain possible after edits or expiration.
        if (!releasing || outcome == "Review")
        {
            CheckDispatch((task.Assignee ?? "") == request.ExpectedAssignee &&
                (request.ExpectedAssignee.Length == 0 ||
                 Regex.IsMatch(request.ExpectedAssignee, @"\AGSD · [\w-]{1,60}(?: @ [\w.-]{1,100})?\z")),
                "The board owner changed or is not a GSD assignment.");
            if (binding == null)
            {
                CheckDispatch(task.Status == WorkStatus.Todo && task.ClaimedBy == null && task.ClaimedAt == null &&
                    task.UpdatedAt.Ticks == request.ExpectedUpdatedAt.Ticks, "The ticket is no longer available at the approved version.");
            }
            else
            {
                CheckDispatch(task.Status == WorkStatus.InProgress && task.UpdatedAt.Ticks == binding.TaskTicks &&
                    ClaimPolicy.IsActiveClaim(actor, task.ClaimedAt, now, _claimTtl),
                    "The ticket or lease changed. Reconcile and explicitly release the prior attempt.");
                // A subtask, comment or criterion can change without bumping the parent timestamp.
                var receiptId = previous!.Id;
                CheckDispatch(!await db.ActivityEvents.AsNoTracking().AnyAsync(e => e.Id > receiptId &&
                    ((e.EntityType == "Task" && e.EntityId == taskId) || e.TaskId == taskId || e.RelatedTaskId == taskId) &&
                    !(e.EntityType == "Task" && e.EventType == "TaskClaimHeartbeat" && e.Actor == actor), ct),
                    "The ticket received new activity. Reconcile before continuing.");
            }
            var deps = await db.TaskDependencies.AsNoTracking().Where(d => d.TaskItemId == taskId)
                .OrderBy(d => d.DependsOnTaskItemId).Select(d => new
                {
                    Id = d.DependsOnTaskItemId,
                    Done = d.ProjectId == projectId && db.Tasks.Any(t => t.Id == d.DependsOnTaskItemId &&
                        t.Feature.ProjectId == projectId && t.Status == WorkStatus.Done)
                }).ToListAsync(ct);
            CheckDispatch(deps.All(d => d.Done) && deps.Select(d => d.Id).SequenceEqual(request.DependencyIds),
                "The set of prerequisites changed or a dependency is unfinished.");
            var hierarchy = await LoadReadinessHierarchyAsync(db, projectId, ct);
            CheckDispatch(TaskReadinessEvaluator.Evaluate(task, task.Feature.Project.ReadinessPolicy, hierarchy,
                task.AcceptanceCriteria, task.Comments).IsReady, "The ticket no longer meets readiness checks.");

            // Station edits do not change the task timestamp. Recheck them under
            // this writer lock even if the coordinator just verified the claim.
            var sqlite = (SqliteTransaction)tx.GetDbTransaction();
            var plan = projectId == 51 ? StationStore.ReadForDispatch(sqlite) : StationPlan.Empty;
            station = ResolveStation(plan, request.Machine);
            var pinned = request.ExpectedAssignee.Split(" @ ", StringSplitOptions.None);
            if (pinned.Length == 2)
                CheckDispatch(StationLogic.Same(ResolveStation(plan, pinned[1]), station), "The assignee is pinned to another computer.");
            if (binding != null)
                CheckDispatch(StationLogic.Same(binding.Station, station) && binding.PlacementRevision == plan.Revision(taskId),
                    "The station assignment changed.");
            placementRevision = plan.Revision(taskId);
            CheckStationCapacity(sqlite, taskId, plan, station);
            if (binding != null && operation == "claim") return Result(false, true, false);
            if (binding == null) actor = $"GSD/{station}/{identity}";
        }

        var before = TaskActivitySnapshot(task);
        task.ClaimedBy = releasing ? null : actor;
        task.ClaimedAt = releasing ? null : now;
        var heartbeat = operation == "verify";
        if (!heartbeat)
        {
            // Never reopen a card moved by another person or overwrite another owner's status.
            var target = !releasing ? WorkStatus.InProgress :
                task.Status != WorkStatus.InProgress || (task.Assignee ?? "") != request.ExpectedAssignee
                    ? task.Status : outcome == "Review" ? WorkStatus.Review : WorkStatus.Todo;
            if (target != task.Status)
                await ChangeStatusInContextAsync(db, taskId, target, actor, ct);
            else task.UpdatedAt = now;
        }
        var eventType = releasing ? "TaskReleased" : heartbeat ? "TaskClaimHeartbeat" : "TaskClaimed";
        AddActivityEvent(db, projectId, "Task", taskId, actor, eventType, before, TaskActivitySnapshot(task),
            $"GSD {operation} for task #{taskId} on {station}.");
        await db.SaveChangesWithAuditAsync(actor, ct);
        if (!heartbeat)
        {
            // Save last to make its event ID a reliable boundary for later edits.
            db.ActivityEvents.Add(new ActivityEvent
            {
                ProjectId = projectId, EntityType = "GsdDispatch", EntityKey = key, EntityId = taskId,
                TaskId = taskId, Actor = actor, EventType = releasing ? "DispatchReleased" : "DispatchHeld",
                AfterJson = JsonSerializer.Serialize(new DispatchReceipt(request, station!, placementRevision,
                    task.UpdatedAt.Ticks, outcome, task.Status.ToString()), ActivityJsonOptions),
                Message = $"GSD {operation} for run {request.RunId}, worker {request.WorkerId}, attempt {request.AttemptId}."
            });
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
        await tx.CommitAsync(ct);
        return Result(releasing, false, operation == "claim");
    }

    private static string ResolveStation(StationPlan plan, string raw)
    {
        var explicitKey = raw.Contains(':');
        var key = explicitKey ? raw : "pc:" + raw;
        // GSD sends plain hostnames for VMs too. Do not turn an unaliased VM
        // into a new, unlimited PC or guess between two matching machines.
        var matches = plan.Configs.Values.Where(c =>
            (!explicitKey || StationLogic.Same(c.Key[..3], key[..3])) &&
            (StationLogic.Same(c.Key[3..], key[3..]) || StationLogic.Same(c.Alias, key[3..]))).ToList();
        CheckDispatch(matches.Count <= 1, "The machine identity is ambiguous.");
        return matches.SingleOrDefault()?.Key ?? key;
    }

    private static void CheckStationCapacity(SqliteTransaction tx, int taskId, StationPlan plan, string station)
    {
        var placed = plan.Placements.GetValueOrDefault(taskId);
        CheckDispatch(placed == null || StationLogic.Same(placed, station), "This ticket is reserved for another machine.");
        if (!plan.Configs.TryGetValue(station, out var config))
        {
            CheckDispatch(placed == null, "Configure capacity for the reserved station.");
            return;
        }
        CheckDispatch(config.Limit is int limit && StationStore.FitsCapacity(tx, plan, config.Key, taskId, limit),
            "No dispatch capacity is available on the selected machine.");
    }
}
