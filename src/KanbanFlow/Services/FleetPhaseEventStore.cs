using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetPhaseWrite(string MachineId, string LaneId, string Phase,
    string? Reason = null, string? Detail = null, DateTimeOffset? OccurredAt = null, int? LeaseId = null);

public sealed record FleetLaneStatus(string MachineId, string LaneId, string? Provider, bool Online,
    int? CurrentTaskId, string? Title, string? Phase, DateTime? PhaseSince, long? TimeInPhaseSeconds,
    DateTime? LastActivityAt, string? StalledReason, IReadOnlyList<FleetPhaseEvent> Events,
    int? ProjectId, int? LeaseId, DateTime? AcquiredAt, DateTime? HeartbeatAt, string? Error,
    string? PrUrl, int? LastTaskId = null, string? LastTitle = null)
{
    internal FleetStageState? Work { get; init; }
    public bool Queued { get; init; }
    public int? LastProjectId { get; init; }
    public string? Now { get; init; }
    public string? Next { get; init; }
    public string? Plan { get; init; }
    public DateTime? PlanAt { get; init; }
    public string Url => $"/fleet?lane={Uri.EscapeDataString(LaneId)}&machine={Uri.EscapeDataString(MachineId)}";
}

public sealed class FleetPhaseEventStore(IDbContextFactory<AppDbContext> factory, TimeProvider clock,
    FleetHeartbeatStore? heartbeats = null, FleetWorkerOptions? options = null)
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(5);

    public static string Label(string phase) => phase switch
    {
        "claimed" => "Claimed", "brief-read" => "Brief read", "working" => "Working",
        "tests" => "Tests", "pr-opened" => "PR opened", "handoff" => "Handoff", "review" => "Review",
        "qa" => "QA", "merge" => "Merge", "deploy" => "Deploy", "stalled" => "Stalled",
        _ => throw new ValidationException("Unknown Fleet phase.")
    };

    public async Task<FleetPhaseEvent> RecordAsync(int taskId, FleetPhaseWrite write, CancellationToken ct = default)
    {
        var machine = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var lane = FleetCoordination.NormalizeLaneId(write.LaneId);
        _ = Label(write.Phase);
        if (write.Phase == "stalled" && string.IsNullOrWhiteSpace(write.Reason))
            throw new ValidationException("A stalled phase requires a reason.");
        if (write.Detail?.Length > 500) throw new ValidationException("Detail cannot exceed 500 characters.");

        await using var db = await factory.CreateDbContextAsync(ct);
        // Serialize the ownership check with lease changes and simultaneous report retries.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var at = write.OccurredAt?.UtcDateTime ?? now;
        if (at > now.AddMinutes(1))
            throw new ValidationException("The reported phase is more than one minute in the future.");
        var duplicate = await db.FleetPhaseEvents.SingleOrDefaultAsync(e => e.TaskId == taskId &&
            e.MachineId == machine && e.LaneId == lane && e.Phase == write.Phase && e.OccurredAt == at, ct);
        if (duplicate != null)
        {
            if (write.LeaseId != null && duplicate.LeaseId != write.LeaseId)
                throw new ValidationException("This phase report belongs to another lease.");
            return duplicate;
        }

        var lease = await db.FleetTaskLeases.SingleOrDefaultAsync(l => l.TaskId == taskId, ct);
        bool Holder(string pc, string bot) => machine.Equals(pc, StringComparison.OrdinalIgnoreCase)
            && lane.Equals(bot, StringComparison.OrdinalIgnoreCase);
        int? leaseId = null;
        if (lease != null && (write.LeaseId == null || write.LeaseId == lease.Id)
            && Holder(lease.MachineId, lease.LaneId) && at >= lease.AcquiredAt &&
            (lease.ExpiresAt > now || (write.Phase == "stalled" && now - lease.ExpiresAt <= Quiet)))
            leaseId = lease.Id;
        else if (write.Phase == "stalled")
        {
            var prior = await db.FleetTaskLeaseHistories.Where(h => h.TaskId == taskId)
                .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id).FirstOrDefaultAsync(ct);
            if (prior != null && (write.LeaseId == null || write.LeaseId == prior.LeaseId)
                && Holder(prior.MachineId, prior.LaneId) && at >= prior.AcquiredAt &&
                now - prior.EndedAt <= Quiet && now - prior.ExpiresAt <= Quiet)
                leaseId = prior.LeaseId;
        }
        if (leaseId == null) throw new ValidationException("The lane does not hold this card's lease.");

        var row = new FleetPhaseEvent
        {
            TaskId = taskId, MachineId = machine, LaneId = lane, LeaseId = leaseId.Value,
            Phase = write.Phase, Reason = write.Reason, Detail = write.Detail, OccurredAt = at, ReceivedAt = now
        };
        db.FleetPhaseEvents.Add(row);
        await db.SaveChangesWithAuditAsync($"{machine}/{lane}", ct);
        await tx.CommitAsync(ct);
        return row;
    }

    private FleetLane? Worker(string machine, string lane) =>
        heartbeats?.WorkerLanes(machine, clock.GetUtcNow()).FirstOrDefault(l => l.Name.Equals(lane, StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesClaim(FleetLane? worker, int taskId, int leaseId) =>
        worker == null || worker.Stale || (worker.State != "idle" && (worker.CardId == null || worker.CardId == taskId)
            && (worker.LeaseId == null || worker.LeaseId == leaseId));

    internal static FleetLane? CurrentWorker(FleetLane? worker, bool hasLease) =>
        worker is not { Stale: true } ? worker : hasLease ? null
            : new(worker.Name, "offline", Source: "worker", Stale: true, HeartbeatAt: worker.HeartbeatAt);

    private static string? WorkerStall(FleetLane? worker) =>
        worker?.State == "stalled" ? worker.Error ?? "Worker stalled" : null;

    private static string? WorkerError(FleetLane? worker) =>
        worker?.Error ?? (worker?.State == "error" ? "Worker error" : null);

    // Match GetLaneAsync's latest release across all tasks before checking for stuck cards.
    internal async Task<Dictionary<(string Machine, string Lane), int>> LastTasksAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await (from h in db.FleetTaskLeaseHistories
                          join t in db.Tasks on h.TaskId equals t.Id
                          group h by new { Machine = h.MachineId.ToUpper(), Lane = h.LaneId.ToUpper() } into g
                          select new
                          {
                              g.Key.Machine, g.Key.Lane,
                              TaskId = g.OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id).First().TaskId
                          }).ToListAsync(ct);
        return rows.ToDictionary(r => (r.Machine, r.Lane), r => r.TaskId);
    }

    public async Task<FleetLaneStatus> GetLaneAsync(string machineId, string laneId, CancellationToken ct = default)
    {
        var machine = FleetAssignmentStore.NormalizeMachineId(machineId);
        var lane = FleetCoordination.NormalizeLaneId(laneId);
        var active = await ActiveAsync(machine, lane, ct);
        if (active.Count > 0) return active[0];

        await using var db = await factory.CreateDbContextAsync(ct);
        var last = await (from h in db.FleetTaskLeaseHistories
                          join t in db.Tasks on h.TaskId equals t.Id
                          where EF.Functions.Collate(h.MachineId, "NOCASE") == machine
                             && EF.Functions.Collate(h.LaneId, "NOCASE") == lane
                          orderby h.EndedAt descending, h.Id descending
                          select new { h.TaskId, h.Provider, h.EndedAt, t.Name, t.Feature.ProjectId }).FirstOrDefaultAsync(ct);
        var heartbeat = await db.FleetPcHeartbeats.Where(h => EF.Functions.Collate(h.MachineName, "NOCASE") == machine.Substring(3)
                && machine.StartsWith("pc:")).Select(h => (DateTime?)h.ReceivedAt).FirstOrDefaultAsync(ct);
        var worker = CurrentWorker(Worker(machine, lane), hasLease: false);
        var current = worker?.CardId is int cardId
            ? await db.Tasks.Where(t => t.Id == cardId).Select(t => new { t.Name, t.Feature.ProjectId }).SingleOrDefaultAsync(ct)
            : null;
        return new(machine, lane, worker?.Provider ?? last?.Provider,
            worker != null ? !worker.Stale : clock.GetUtcNow().UtcDateTime - heartbeat <= Quiet,
            worker?.CardId, current?.Name, null, null, null, worker?.LastActivityAt?.UtcDateTime ?? last?.EndedAt,
            WorkerStall(worker), [], current?.ProjectId, worker?.LeaseId, null,
            worker?.HeartbeatAt?.UtcDateTime ?? heartbeat, WorkerError(worker), null, last?.TaskId, last?.Name)
            { LastProjectId = last?.ProjectId };
    }

    public async Task<IReadOnlyList<FleetLaneStatus>> GetStalledLanesAsync(CancellationToken ct = default) =>
        (await ActiveAsync(null, null, ct)).Where(s => s.StalledReason != null || s.Error != null).ToArray();

    internal async Task<IReadOnlyList<FleetLaneStatus>> ActiveAsync(string? machine, string? lane, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var leases = db.FleetTaskLeases.AsNoTracking().Where(l => l.ExpiresAt > now);
        if (machine != null && lane != null)
            leases = leases.Where(l => EF.Functions.Collate(l.MachineId, "NOCASE") == machine
                && EF.Functions.Collate(l.LaneId, "NOCASE") == lane);
        var active = await (from l in leases join t in db.Tasks on l.TaskId equals t.Id
                           orderby l.AcquiredAt descending, l.Id descending
                           select new
                           {
                               Lease = l, t.Name, t.Status, t.Feature.ProjectId, t.WorkerBlocked, t.StallRetryCount,
                               Pipeline = db.FleetCardPipelines.Where(p => p.TaskId == t.Id).Select(p => p.Stage).FirstOrDefault(),
                               Dispatch = db.FleetWorkQueueItems.Where(q => q.TaskId == t.Id && q.DispatchedLeaseId == l.Id)
                                   .OrderByDescending(q => q.Id).Select(q => q.Stage).FirstOrDefault(),
                               Pr = db.FleetTaskHandoffs.Where(h => h.TaskId == t.Id && h.Packet && h.PrUrl != null)
                                   .OrderByDescending(h => h.CreatedAt).Select(h => h.PrUrl).FirstOrDefault()
                           }).ToListAsync(ct);
        if (active.Count == 0) return [];
        // A superseded claim can still heartbeat or report a blocker until it expires.
        var cards = active.GroupBy(c => c.Lease.MachineId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(machineClaims => machineClaims.DistinctBy(c => c.Lease.LaneId, StringComparer.OrdinalIgnoreCase))
            .Select(c => (Card: c, Worker: Worker(c.Lease.MachineId, c.Lease.LaneId)))
            .Where(pair => MatchesClaim(pair.Worker, pair.Card.Lease.TaskId, pair.Card.Lease.Id))
            .ToArray();
        if (cards.Length == 0) return [];
        var ids = cards.Select(pair => pair.Card.Lease.Id).ToArray();
        var events = (await db.FleetPhaseEvents.AsNoTracking().Where(e => ids.Contains(e.LeaseId))
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id).ToListAsync(ct)).ToLookup(e => e.LeaseId);
        var typical = events.Count == 0 ? [] : TypicalSeconds(await db.FleetPhaseEvents.AsNoTracking()
            .OrderByDescending(e => e.Id).Take(500).ToListAsync(ct));
        var taskIds = cards.Select(pair => pair.Card.Lease.TaskId).Distinct().ToArray();
        var statusNotes = await FleetCardEventStore.LatestStatusMessagesAsync(db, taskIds, ct);
        var presence = heartbeats == null ? null : await heartbeats.ListPresenceAsync(clock.GetUtcNow(), ct);
        var retries = (options ?? new FleetWorkerOptions()).MaxStallRetries;
        return cards.Select(pair =>
        {
            var c = pair.Card;
            var worker = CurrentWorker(pair.Worker, hasLease: true);
            var l = c.Lease;
            var rows = events[l.Id].Where(e => e.TaskId == l.TaskId && e.OccurredAt >= l.AcquiredAt).ToArray();
            var heartbeat = DateTime.SpecifyKind(l.HeartbeatAt, DateTimeKind.Utc);
            var latest = rows.LastOrDefault();
            var since = rows.Reverse().TakeWhile(e => e.Phase == latest?.Phase).LastOrDefault()?.OccurredAt;
            long? seconds = since == null ? null : Math.Max(0, (long)(now - since.Value).TotalSeconds);
            var online = now - l.HeartbeatAt <= Quiet;
            var stalled = !online ? "No lease heartbeat for over 5 minutes."
                : latest?.Phase == "stalled" ? latest.Reason
                : latest != null && typical.TryGetValue(latest.Phase, out var median) && seconds > median * 2
                    ? $"{Label(latest.Phase)} has taken over twice its usual duration." : null;
            var activity = worker?.LastActivityAt?.UtcDateTime ?? (worker != null ? latest?.OccurredAt : null) ?? heartbeat;
            heartbeat = worker?.HeartbeatAt?.UtcDateTime ?? heartbeat;
            var stallText = WorkerStall(worker) ?? stalled;
            var role = worker?.Role ?? pair.Worker?.Role;
            var phase = latest?.Phase ?? worker?.Phase;
            var plan = FleetNextStep.Plan(now, l.HeartbeatAt, l.ExpiresAt, l.TaskId,
                FleetNextStep.PcOffline(presence?.GetValueOrDefault(l.MachineId)),
                stallText != null || phase == "stalled" || worker?.State is "stalled" or "error",
                c.StallRetryCount, retries);
            return new FleetLaneStatus(l.MachineId, l.LaneId, worker?.Provider ?? l.Provider,
                worker != null ? !worker.Stale : online, l.TaskId, c.Name,
                latest?.Phase, since, seconds, latest?.OccurredAt > activity ? latest.OccurredAt : activity,
                stallText, rows, c.ProjectId, l.Id, DateTime.SpecifyKind(l.AcquiredAt, DateTimeKind.Utc), heartbeat,
                WorkerError(worker) ?? (c.WorkerBlocked ? "Worker reported a blocker." : null), c.Pr)
            {
                Queued = c.Dispatch != null,
                Work = FleetStageState.Resolve(c.Status == WorkStatus.Done ? FleetPipelineStages.Done : c.Pipeline,
                    c.Dispatch, c.Dispatch == null ? null : "dispatched",
                    l.LaneId, l.MachineId, latest?.Phase),
                Now = FleetBotText.Now(latest?.Detail, statusNotes.GetValueOrDefault(l.TaskId), phase),
                Next = FleetNextStep.Next(role, phase, c.Pipeline ?? c.Dispatch),
                Plan = plan.Text,
                PlanAt = plan.At
            };
        }).ToArray();
    }

    internal static Dictionary<string, double> TypicalSeconds(IEnumerable<FleetPhaseEvent> recent)
    {
        var durations = new List<(string Phase, double Seconds)>();
        foreach (var claim in recent.GroupBy(e => e.LeaseId))
        {
            FleetPhaseEvent? start = null;
            foreach (var e in claim.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id))
            {
                if (start?.Phase == e.Phase) continue;
                if (start != null && e.Phase != "stalled" && e.OccurredAt > start.OccurredAt)
                    durations.Add((start.Phase, (e.OccurredAt - start.OccurredAt).TotalSeconds));
                start = e;
            }
        }
        return durations.GroupBy(d => d.Phase).Where(g => g.Count() >= 5).ToDictionary(g => g.Key, g =>
        {
            var a = g.Select(d => d.Seconds).Order().ToArray();
            return (a[(a.Length - 1) / 2] + a[a.Length / 2]) / 2;
        });
    }

    internal static async Task<Dictionary<int, FleetPhaseEvent>> LatestByLeaseAsync(
        AppDbContext db, int[] leaseIds, CancellationToken ct)
    {
        if (leaseIds.Length == 0) return [];
        var latestIds = db.FleetPhaseEvents.Where(e => leaseIds.Contains(e.LeaseId))
            .GroupBy(e => e.LeaseId).Select(g => g.Max(e => e.Id));
        return await db.FleetPhaseEvents.AsNoTracking().Where(e => latestIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.LeaseId, ct);
    }
}
