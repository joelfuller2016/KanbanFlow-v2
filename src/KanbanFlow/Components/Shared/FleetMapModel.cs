using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Components.Shared;

public sealed record FleetMapCard(int Id, int ProjectId, string Name, string? Stage,
    DateTime? Started, bool Blocked, bool Done = false);

public sealed record FleetMapLane(string Name, string? Provider, FleetMapCard? Card,
    string? Reference, bool Busy, string? Problem, string? Elapsed)
{
    public string? Next { get; init; }
    public NeedsYouItem? StuckCard { get; init; }
    public FleetLaneStatus? Status { get; init; }
    public FleetLane? Worker { get; init; }
    public string Phase => Worker?.Phase ?? Status?.Phase ?? Card?.Stage ?? State;
    public string Bucket => State is "Error" or "Stalled" or "Offline" or "Stuck" ? State.ToLowerInvariant()
        : !Busy ? "idle" : Phase.ToLowerInvariant() switch
        {
            "build" or "building" or "brief-read" or "working" or "tests" => "building",
            "review" or "reviewing" or "handoff" => "review",
            "qa" or "testing" => "QA",
            "merge" => "merge",
            "deploy" => "deploy",
            "pr-opened" => "PR",
            _ => "working"
        };
    public string State => Worker?.State == "offline" ? "Offline"
        : Worker?.State == "error" ? "Error" : Worker?.State == "stalled" ? "Stalled"
        : Status?.StalledReason != null ? "Stalled" : Status?.Error != null ? "Error"
        : Problem != null ? "Stuck" : Status?.LeaseId != null || Busy ? "Working" : "Idle";
}

public sealed record FleetMapRoom(FleetLiveMachine Machine, IReadOnlyList<FleetMapLane> Lanes,
    string? Heartbeat, string? Warning)
{
    public FleetPcSample[] History { get; init; } = [];
    public PcMeter[] Meters { get; init; } = [];
    public string? Alert => Meters.FirstOrDefault(m => m.High)?.Label ?? Warning
        ?? Lanes.FirstOrDefault(l => l.Problem != null)?.Problem;
    public bool Silent => Machine.WorkerStatus == "not-reporting";
    public bool AssignedOffline => !Online && !Silent && !Inactive;
    public int Priority => AssignedOffline ? 0 : Silent || Alert != null || Lanes.Any(l => l.Problem != null || l.StuckCard != null)
        ? 1 : Busy > 0 ? 2 : Inactive ? 4 : 3;
    public string Condition => Silent ? "Not reporting" : Online ? "Up" : AssignedOffline ? "Assigned but offline" : "Offline";
    public IEnumerable<IGrouping<string, FleetMapLane>> Counts => Lanes.GroupBy(l => l.Bucket).OrderBy(g => g.Key == "idle");
    public int Busy => Lanes.Count(l => l.Busy);
    public bool Online => IsOnline(Machine);

    internal static bool IsOnline(FleetLiveMachine machine) => machine.Online;

    internal static DateTimeOffset? LastSeen(FleetLiveMachine machine)
    {
        if (machine.Kind != "vm") return machine.WorkerHeartbeatAt;
        // Inventory is sampled even while a VM is stopped.
        return IsOnline(machine) ? machine.HeartbeatAt : null;
    }

    public bool Inactive => !Silent && !Online && Busy == 0 && Machine.ActiveClaims.Count == 0
        && !Machine.Assignments.Any(a => a.Enabled && a.MaxLanes > 0) && !Lanes.Any(l => l.StuckCard != null);
}

public sealed record FleetMapModel(IReadOnlyList<FleetMapRoom> Rooms,
    IReadOnlyList<FleetWorkQueueItemView> Waiting, string? Reason)
{
    public FleetMapRoom[] Retired { get; init; } = [];
    public IReadOnlyDictionary<int, string?>? NextByTask { get; init; }
    public int StuckCount { get; init; }
    public int Idle => Rooms.Where(r => r.Online).Sum(r => r.Lanes.Count(l => l.State == "Idle"));
    public int Working => Rooms.Where(r => r.Online).Sum(r => r.Busy);
    public DateTime AsOf { get; init; }

    // Age the displayed sample independently of network reads and inventory refreshes.
    public FleetMapModel At(DateTimeOffset now, TimeSpan offlineAfter)
    {
        var rooms = Rooms.Select(room =>
        {
            if (room.Machine.Sample is not { } sample) return room;
            var status = sample.StatusAt(now, offlineAfter);
            return status == room.Machine.WorkerStatus ? room :
                room with { Machine = room.Machine with { WorkerStatus = status } };
        }).OrderBy(r => r.Priority).ThenBy(r => r.Machine.MachineId, StringComparer.OrdinalIgnoreCase).ToArray();
        return this with { Rooms = rooms, AsOf = now.UtcDateTime };
    }

    public string? UniqueMachineForLane(string lane)
    {
        var matches = Rooms.Where(r => r.Lanes.Any(l => Same(l.Name, lane))).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Machine.MachineId : null;
    }

    public static bool IsAssigned(FleetLiveMachine machine, int projectId) =>
        machine.Assignments.Any(a => AssignmentTakesWork(a.ProjectId, a.Enabled, a.MaxLanes, projectId));

    /// <summary>
    /// The Fleet UI treats a project as on the fleet when at least one PC assignment
    /// can take work: enabled, with at least one lane. Same rule as
    /// <see cref="IsAssigned"/> and the Fleet lane drawer.
    /// A linked repository alone is GitHub sync, not fleet membership.
    /// </summary>
    public static bool ProjectUsesFleet(IEnumerable<FleetAssignment> assignments, int projectId) =>
        assignments.Any(a => AssignmentTakesWork(a.ProjectId, a.Enabled, a.MaxLanes, projectId));

    // FleetLiveAssignment and FleetAssignment share these fields; the two public
    // predicates take different collections, so the check itself lives here.
    internal static bool AssignmentTakesWork(int assignmentProjectId, bool enabled, int maxLanes, int projectId) =>
        assignmentProjectId == projectId && enabled && maxLanes > 0;

    public static FleetMapModel Build(FleetLiveSnapshot live, TeamSnapshot feed, FleetWorkQueueView queue,
        IReadOnlyList<TaskItem> tasks, IReadOnlyList<FleetMapCard> otherCards, DateTimeOffset now, IReadOnlyDictionary<int, FleetLaneStatus>? statuses = null,
        IReadOnlyDictionary<int, NeedsYouItem>? stuck = null,
        IReadOnlyDictionary<(string Machine, string Lane), int>? lastTasks = null,
        FleetPcSample[]? history = null, FleetWorkerOptions? options = null,
        IReadOnlyDictionary<int, string?>? nextByTask = null)
    {
        var samples = (history ?? []).ToLookup(s => s.MachineName, StringComparer.OrdinalIgnoreCase);
        options ??= new();
        var items = queue.Items.ToDictionary(i => i.TaskId);
        var cards = otherCards.ToDictionary(c => c.Id);
        var byId = tasks.ToDictionary(t => t.Id);
        FleetMapCard ResolveCard(int id, int? projectId)
        {
            if (cards.TryGetValue(id, out var external)) return external;
            items.TryGetValue(id, out var item);
            if (!byId.TryGetValue(id, out var task))
                return new(id, projectId ?? queue.ProjectId, item?.TaskName ?? "Card details unavailable",
                    item?.Stage, item?.DispatchedAt, false);
            feed.Tickets.TryGetValue(id, out var ticket);
            return new(id, queue.ProjectId, task.Name,
                item?.Stage,
                item?.DispatchedAt ?? task.ClaimedAt ?? ticket?.TurnAt?.UtcDateTime, task.WorkerBlocked,
                task.Status == WorkStatus.Done);
        }

        var rooms = live.Machines.Select(machine =>
        {
            var source = feed.Machines.FirstOrDefault(m => Same(m.Key, machine.MachineId));
            var warning = source?.RateLimited == true ? "Provider rate limited"
                : source?.DiskLow == true ? "Low disk space" : null;
            var leases = machine.ActiveLeases.OrderByDescending(l => l.AcquiredAt).ThenByDescending(l => l.Id)
                .DistinctBy(l => l.LaneId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(l => l.LaneId, StringComparer.OrdinalIgnoreCase);
            var lanes = machine.Lanes.Where(l => !l.Stale || l.Source == "worker")
                .OrderBy(l => l.Stale).DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(l => l.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var lease in leases.Values)
                lanes.TryAdd(lease.LaneId, new(lease.LaneId, "working"));

            if (machine.Sample is { } report)
            {
                foreach (var slot in report.Snapshot.Lanes)
                {
                    if (!lanes.TryGetValue(slot.LaneId, out var existing) ||
                        (machine.Online && existing.Stale && !leases.ContainsKey(slot.LaneId)))
                        lanes[slot.LaneId] = new(slot.LaneId, slot.AgentProcesses > 0 ? "working" : "idle");
                }
            }

            // A heartbeat may be the only report from a worker without an inventory lane.
            string? heartbeatLane = null;
            if (!lanes.Values.Any(l => l.Source == "worker" && !l.Stale)
                && source?.CurrentCardId is int id && !machine.ActiveLeases.Any(l => l.TaskId == id)
                && !ResolveCard(id, null).Done)
            {
                var available = lanes.Values.Where(l => !leases.ContainsKey(l.Name)).ToArray();
                var running = available.Where(l => l.State is "working" or "finishing").ToArray();
                heartbeatLane = available.FirstOrDefault(l => Same(l.Name, source.WorktreeBranch))?.Name
                    ?? (running.Length == 1 ? running[0].Name : available.Length == 1 ? available[0].Name : "Worker");
                if (leases.ContainsKey(heartbeatLane)) heartbeatLane = $"Worker #{id}";
                lanes.TryAdd(heartbeatLane, new(heartbeatLane, "working"));
            }

            var tiles = lanes.Values.Select(lane =>
            {
                leases.TryGetValue(lane.Name, out var lease);
                var worker = lane.Source == "worker" ? lane : null;
                if (lease != null && !FleetPhaseEventStore.MatchesClaim(worker, lease.TaskId, lease.Id)) lease = null;
                if (worker is { Stale: true } && (lease != null || machine.Sample == null || machine.Online))
                {
                    worker = FleetPhaseEventStore.CurrentWorker(worker, lease != null);
                    lane = worker ?? new(lane.Name, "working");
                }
                var taskId = lease?.TaskId ?? lane.CardId ?? (Same(lane.Name, heartbeatLane) ? source?.CurrentCardId : null);
                var card = taskId is int key ? ResolveCard(key, lease?.ProjectId) : null;
                var busy = card != null || lease != null || lane.State is "working" or "finishing";
                var problem = worker?.Stale == true && machine.Sample == null ? "Worker offline"
                    : lane.State == "stalled" ? lane.Error ?? "Worker stalled"
                    : lane.State == "error" ? lane.Error ?? "Worker error"
                    : worker == null && busy && !FleetMapRoom.IsOnline(machine) && machine.Sample == null
                        ? (machine.Kind == "vm" ? "VM offline" : "PC offline")
                    : lane.State == "unknown" && !busy ? "Lane status unknown"
                    : lane.State == "stuck" ? lane.Reference ?? "Worker is stuck"
                    : lane.State == "stale" ? "Lane report is stale"
                    : lane.State == "stopped" ? "Worker stopped"
                    : card?.Blocked == true ? "Worker reported a blocker"
                    : lease != null && now.UtcDateTime - lease.HeartbeatAt > TimeSpan.FromMinutes(5)
                        ? "No recent lease heartbeat"
                    : busy ? warning : null;
                var status = lease == null ? null : statuses?.GetValueOrDefault(lease.Id);
                var lastId = status?.LastTaskId ?? lastTasks?.GetValueOrDefault(
                    (machine.MachineId.ToUpperInvariant(), lane.Name.ToUpperInvariant()));
                var stuckCard = stuck?.GetValueOrDefault(taskId ?? (busy ? 0 : lastId ?? 0));
                var start = lease?.AcquiredAt ?? card?.Started;
                return new FleetMapLane(lane.Name, worker?.Provider ?? lease?.Provider, card, lane.Reference, busy, problem,
                    start.HasValue ? Age(now.UtcDateTime - start.Value) : null)
                {
                    Status = status, Worker = worker, StuckCard = stuckCard,
                    Next = card == null ? null : nextByTask?.GetValueOrDefault(card.Id)
                };
            }).OrderByDescending(l => l.Worker is { Stale: false })
                .ThenByDescending(l => l.Busy).ThenByDescending(l => l.Problem != null).ToArray();
            // Prefer a current holder to lane history, regardless of inventory order.
            var shown = new HashSet<int>();
            foreach (var index in Enumerable.Range(0, tiles.Length).OrderByDescending(i => tiles[i].Card != null))
                if (tiles[index].StuckCard is { } stuckItem && !shown.Add(stuckItem.TaskId))
                    tiles[index] = tiles[index] with { StuckCard = null };

            var heartbeat = FleetMapRoom.LastSeen(machine) is { } at ? $"Last seen {Age(now - at)} ago"
                : machine.Kind == "vm" ? null : "Never seen";
            var points = machine.Sample == null ? [] : samples[machine.MachineId[3..]].ToArray();
            return new FleetMapRoom(machine, tiles, heartbeat, warning)
            {
                History = points,
                Meters = machine.Sample is { } sample ? PcMeter.Build(sample, points, options) : []
            };
        }).OrderBy(r => r.Priority).ThenBy(r => r.Machine.MachineId, StringComparer.OrdinalIgnoreCase).ToArray();
        var retired = rooms.Where(r => r.Machine.Retired).ToArray();
        rooms = rooms.Where(r => !r.Machine.Retired).ToArray();

        var waiting = queue.Items.Where(i => i.Status == FleetWorkQueueStatuses.Queued)
            .OrderBy(i => i.Position).ToArray();
        var hidden = retired.SelectMany(r => r.Lanes).Select(l => l.StuckCard?.TaskId).OfType<int>()
            .Except(rooms.SelectMany(r => r.Lanes).Select(l => l.StuckCard?.TaskId).OfType<int>()).ToHashSet();
        return new(rooms, waiting, Explain(rooms, waiting, queue, byId))
        {
            Retired = retired, AsOf = now.UtcDateTime, NextByTask = nextByTask,
            StuckCount = stuck?.Keys.Count(id => !hidden.Contains(id)) ?? 0
        };
    }

    private static string? Explain(FleetMapRoom[] rooms, FleetWorkQueueItemView[] waiting,
        FleetWorkQueueView queue, Dictionary<int, TaskItem> tasks)
    {
        if (waiting.Length == 0) return null;
        var online = rooms.Where(r => r.Online)
            .SelectMany(r => r.Machine.Assignments
                .Where(a => a.Enabled && a.ProjectId == queue.ProjectId && a.MaxLanes > 0)
                .Select(a => (Room: r, Assignment: a))).ToArray();
        if (online.Length == 0) return "No online PC has a lane for this project.";
        if (queue.BuildCapped && waiting.All(i => i.Stage == FleetWorkQueueStages.Build))
            return $"Review is full ({queue.InReviewCount}/{queue.MaxInReview}). Finish a review to start another build.";

        var reasons = new HashSet<string>();
        foreach (var (room, assignment) in online)
        {
            var pc = room.Machine;
            if (room.Warning != null) { reasons.Add(room.Warning); continue; }
            if (pc.ActiveLeases.Count(l => l.ProjectId == queue.ProjectId) >= assignment.MaxLanes
                || pc.ActiveLeases.Count >= FleetAssignmentStore.MaxLaneCap)
            {
                reasons.Add("All assigned lanes are busy.");
                continue;
            }
            foreach (var item in waiting)
            {
                if (queue.BuildCapped && item.Stage == FleetWorkQueueStages.Build) continue;
                if (item.TargetMachineId != null && !Same(item.TargetMachineId, pc.MachineId)) continue;
                if (item.TargetEngine is { } engine &&
                    (pc.Capabilities.Any(c => Same(c.Name, engine) && !c.Available)
                    || assignment.Providers.Count > 0 && !assignment.Providers.Any(p => Same(p, engine)))) continue;
                if (tasks.TryGetValue(item.TaskId, out var task) && !FleetRouting.Evaluate(pc.MachineId,
                    pc.Capabilities, pc.Roles, assignment.Roles, pc.PreferredCli,
                    new(task.Id, queue.ProjectId, task.AssignedRole ?? FleetRouting.DefaultRole,
                        FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities), task.PreferredCli)).Eligible)
                    continue;
                if (room.Lanes.Count == 0)
                {
                    reasons.Add("Waiting for a runner to report a lane.");
                    continue;
                }
                var matches = room.Lanes.Where(l => item.TargetLaneId == null || Same(item.TargetLaneId, l.Name)).ToArray();
                if (matches.Any(l => !l.Busy && l.Problem == null)) return null;
                if (matches.Length > 0)
                    reasons.Add(matches.All(l => l.Busy) ? "All matching lanes are busy." : "Matching lanes are stopped or stuck.");
            }
        }
        return reasons.Count == 1 ? reasons.First() : "No available lane matches the queued cards’ targets or requirements.";
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Age(TimeSpan age) => age.TotalDays >= 1 ? $"{age.Days}d {age.Hours}h"
        : age.TotalHours >= 1 ? $"{age.Hours}h {age.Minutes}m"
        : age.TotalMinutes >= 1 ? $"{age.Minutes}m" : $"{Math.Max(0, age.Seconds)}s";
}
