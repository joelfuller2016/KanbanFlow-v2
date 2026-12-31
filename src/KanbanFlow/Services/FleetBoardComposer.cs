using System.Text.RegularExpressions;
using KanbanFlow.Models;

namespace KanbanFlow.Services;

public enum FleetBoardColumn
{
    Queued,
    Building,
    Review,
    Qa,
    Deploy,
    Done
}

public sealed record FleetBoardLink(string Url, string Label, string State, string? Checks);

public sealed record FleetBoardPreview(
    string Kind,
    string? ImageSrc,
    string? TerminalTail,
    string? DiffSummary,
    string? SummaryText,
    DateTime? CapturedAt)
{
    public string FallbackText =>
        !string.IsNullOrWhiteSpace(TerminalTail) ? TerminalTail! :
        !string.IsNullOrWhiteSpace(DiffSummary) ? DiffSummary! :
        !string.IsNullOrWhiteSpace(SummaryText) ? SummaryText! :
        "No terminal output or heartbeat status yet";
}

/// <param name="Slot">The physical slot, which tells apart chips of one label on two machines.</param>
public sealed record FleetBoardChip(string Label, string EngineColor, string? Slot = null, string? MachineName = null, string? LaneId = null);

public sealed record FleetBoardTile(
    string Key,
    int? TaskId,
    string Title,
    string StatusLine,
    FleetBoardColumn Column,
    string? MachineName,
    string? MachineId,
    string? LaneId,
    string? Engine,
    string EngineColor,
    string ChipLabel,
    DateTime? StartedAt,
    FleetBoardLink? PullRequest,
    bool Quiet,
    bool CanReassign,
    FleetBoardPreview Preview,
    IReadOnlyList<FleetBoardChip>? Chips = null,
    IReadOnlyList<FleetBoardPreview>? Previews = null,
    bool CanLink = false,
    IReadOnlyList<string>? MachineIds = null,
    bool NeedsYou = false,
    string? NeedsYouReason = null,
    int? QueuePosition = null,
    string? QueueStage = null,
    bool QueueQueued = false);

public sealed record FleetBoardColumnView(
    FleetBoardColumn Column,
    string Title,
    IReadOnlyList<FleetBoardTile> Tiles,
    int HiddenCount,
    int TotalCount);

public sealed record FleetBoardBot(
    string Key,
    string MachineId,
    string MachineName,
    string LaneId,
    string Engine,
    string EngineColor,
    string StatusLine,
    DateTime? StartedAt,
    bool Quiet,
    bool Online,
    bool Active,
    int? TaskId,
    FleetBoardPreview Preview,
    bool FromProcessCount = false);

public sealed record FleetBoardPc(
    string Key,
    string Name,
    bool Online,
    bool Collapsed,
    double? CpuPercent,
    double? RamUsedPercent,
    double? DiskUsedPercent,
    int Working,
    int Slots,
    IReadOnlyList<FleetBoardBot> Bots,
    double ActivityPercent = 0,
    bool ActivityMuted = true,
    bool DiskLow = false,
    double? FreeDiskGiB = null);

public sealed record FleetBoardOrg(
    string OwnerName,
    IReadOnlyList<FleetBoardPc> Computers);

public sealed record FleetBoardSidebarRow(
    string Key,
    string Engine,
    string EngineColor,
    string Label,
    string StatusLine,
    DateTime? StartedAt,
    bool Quiet);

public sealed record FleetBoardMemoryNote(
    int Id,
    string Title,
    string Content,
    string Summary);

public sealed record FleetBoardModel(
    string Title,
    string Goal,
    IReadOnlyList<FleetBoardMemoryNote> MemoryNotes,
    IReadOnlyList<FleetBoardColumnView> Columns,
    FleetBoardOrg Org,
    IReadOnlyList<FleetBoardSidebarRow> WorkingHere,
    IReadOnlyList<FleetBoardBot> LiveStrip,
    int WorkingCount,
    int NeedsYouCount,
    int AgentCount,
    int StaleReservationCount,
    IReadOnlyList<FleetLanePc> LanePcs,
    int IdleCount = 0);

public sealed record FleetBoardInput(
    Project Project,
    IReadOnlyList<TaskItem> Tasks,
    IReadOnlyList<TeamMachine> Machines,
    IReadOnlyList<FleetTaskLeaseView> Leases,
    IReadOnlyList<FleetWorkPreviewView> Previews,
    IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>> Links,
    IReadOnlyList<FleetMemoryNoteView> Memory,
    IReadOnlyDictionary<int, TaskReadinessResult>? Readiness,
    DateTime UtcNow,
    string OwnerName = "Joel",
    IReadOnlyList<FleetWorkQueueItemView>? Dispatches = null)
{
    /// <summary>Project of each card named by a preview, lease or heartbeat, including cards on other boards.</summary>
    public IReadOnlyDictionary<int, int> CardProjects { get; init; } = new Dictionary<int, int>();

    /// <summary>Project of each PC assigned to only one. See <see cref="FleetLaneReportSet.SingleProjectMachines"/>.</summary>
    public IReadOnlyDictionary<string, int> MachineProjects { get; init; } = new Dictionary<string, int>();

    /// <summary>Enabled projects of each assigned PC. See <see cref="FleetLaneReportSet.ProjectsByMachine"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<int>> EnabledProjects { get; init; } = new Dictionary<string, IReadOnlySet<int>>();

    /// <summary>Cards of every project that are assigned to a PC slot, so a slot shows only its newest assignment.</summary>
    public IReadOnlyList<FleetSlotAssignment> SlotAssignments { get; init; } = [];

    /// <summary>
    /// Machines known from the registry and the assignments, whether or not one was observed. A PC and a VM can have one
    /// name, and then a claim that gives only the name means neither for certain.
    /// </summary>
    public IReadOnlyCollection<string> KnownMachines { get; init; } = [];

    /// <summary>Leases on a slot that a newer lease holds. Their cards stay reserved there, but only the newest one runs.</summary>
    public IReadOnlyList<FleetTaskLeaseView> Reservations { get; init; } = [];

    /// <summary>Set by <see cref="FleetBoardComposer.Build"/> from the previews.</summary>
    public FleetLaneReportSet LaneReports { get; init; } = FleetLaneReportSet.Empty;
}

/// <summary>A card assigned to one PC slot.</summary>
public sealed record FleetSlotAssignment(int TaskId, int ProjectId, string MachineName, string LaneId, DateTime AssignedAt)
{
    /// <summary>False when the card has no claim time, so <see cref="AssignedAt"/> is only its last edit.</summary>
    public bool StartKnown { get; init; } = true;

    /// <summary>True when this is the last heartbeat of the lane rather than a claim. A heartbeat does not say when the work began.</summary>
    public bool FromHeartbeat { get; init; }

    /// <summary>The lane as the claim named it, once <see cref="LaneId"/> is the slot that this means.</summary>
    public string? StatedLane { get; init; }

    /// <summary>
    /// The machine and lane that a card was assigned to in the form "machine · engine · lane". Both come from one value,
    /// since the assignee and the claimant can be different workers.
    /// </summary>
    public static (string Machine, string Lane)? SlotFrom(TaskItem task)
    {
        foreach (var value in new[] { task.Assignee, task.ClaimedBy })
        {
            var parts = (value ?? "").Split(" · ", StringSplitOptions.TrimEntries);
            if (parts.Length > 1 && parts[0].Length > 0 && parts[^1].Length > 0) return (parts[0], parts[^1]);
        }
        return null;
    }

    /// <summary>The assignment of a card, or null when it names no slot, is done, or is too old to be current.</summary>
    public static FleetSlotAssignment? From(TaskItem task, int projectId, DateTime utcNow)
    {
        var (machine, lane) = SlotFrom(task) ?? (null, "")!;
        var at = FleetBoardComposer.AssignedAt(task);
        return task.Status == WorkStatus.Done || lane.Length == 0 || machine is null || utcNow - at > FleetBoardComposer.ReservationWindow
            ? null : new(task.Id, projectId, machine, lane, at) { StartKnown = task.ClaimedAt is not null };
    }
}

/// <summary>Maps Fleet leases, card state and work previews onto the Rooms-style board.</summary>
public static class FleetBoardComposer
{
    public const int ReadyCap = 12;
    public const int DoneCap = 12;
    public const int ColumnCap = 12;
    public const int MemoryPreviewCap = 4;
    private const string UnknownEngine = "Unknown";
    public static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DoneWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan CheckingWindow = TimeSpan.FromDays(7);
    public const string QaHint = "QA waits for the handoff pipeline.";
    public const string DeployHint = "Deploy waits for owner approval.";
    public static readonly TimeSpan ReservationWindow = TimeSpan.FromHours(24);
    private static readonly Regex CardNumber = new(@"card\s*#\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static FleetBoardModel Build(FleetBoardInput input)
    {
        input = FleetLaneReportSet.Apply(input);
        var tiles = BuildTiles(input);
        var bots = BuildBots(input, tiles);
        tiles = PromoteRunningWork(input, tiles, bots);
        bots = AttachBotCards(input, bots, tiles);
        var columns = BuildColumns(tiles);
        var org = BuildOrg(input, bots);
        var running = bots.Where(IsRunningBot).ToArray();
        var workingHere = running
            .Select(b => new FleetBoardSidebarRow(
                b.Key, b.Engine, b.EngineColor, $"{b.MachineName} · {b.LaneId}",
                b.StatusLine, b.StartedAt, b.Quiet))
            .ToArray();
        // Busy and idle count the same physical slots, so two cards leased to one lane are still one lane.
        var lanes = org.Computers.SelectMany(pc => pc.Bots).ToArray();
        var working = CountLanes(input, lanes.Where(bot => LaneHasLeaseOrDispatch(bot, input)));
        var idle = CountLanes(input, lanes) - working;
        var needsYou = tiles.Count(t => t.NeedsYou);
        var agents = working;
        var stale = tiles.Count(t => t.StatusLine == "Stale reservation");
        var title = $"{input.Project.Name} · Factory · {agents} agent{(agents == 1 ? "" : "s")}";
        return new(
            title,
            GoalOf(input.Project),
            MemoryOf(input.Memory),
            columns,
            org,
            workingHere,
            running,
            working,
            needsYou,
            agents,
            stale,
            FleetLaneRows.Build(input, bots, tiles),
            idle);
    }

    private static int CountLanes(FleetBoardInput input, IEnumerable<FleetBoardBot> bots) =>
        bots.Where(b => !input.LaneReports.IsAmbiguous(b.MachineId, b.LaneId)).Select(b => input.LaneReports.SlotOf(b.MachineId, b.LaneId))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public static string TileKey(int taskId) => "task-" + taskId;

    public static string EngineColor(string? engine)
    {
        var value = (engine ?? "").Trim().ToLowerInvariant();
        if (value.Contains("claude")) return "claude";
        if (value.Contains("codex")) return "codex";
        return "other";
    }

    public static FleetBoardPreview PreviewFallback(
        FleetWorkPreviewView? preview, int? taskId, string title)
    {
        if (preview is null)
        {
            return new("text", null, null, null, ReadablePreviewText(title, taskId), null);
        }

        var image = preview.HasImage ? preview.ImageSrc : null;

        var kind = preview.Kind;
        if (image is null)
        {
            if (!string.IsNullOrWhiteSpace(preview.TerminalTail) || kind == "terminal")
                kind = "terminal";
            else if (!string.IsNullOrWhiteSpace(preview.DiffSummary) || kind == "diff")
                kind = "diff";
            else
                kind = "text";
        }

        var summary = !string.IsNullOrWhiteSpace(preview.TerminalTail) ? preview.TerminalTail
            : !string.IsNullOrWhiteSpace(preview.SummaryText) ? preview.SummaryText
            : ReadablePreviewText(title, taskId);
        return new(kind, image, preview.TerminalTail, preview.DiffSummary, summary, preview.CapturedAt);
    }

    public static string ReadablePreviewText(string? heartbeatActivity, int? taskId, string engine, bool running, DateTime? startedAt, DateTime utcNow)
    {
        if (!string.IsNullOrWhiteSpace(heartbeatActivity))
            return FleetText.Repair(heartbeatActivity)!.Trim();
        if (!running)
            return "Idle";
        var age = CompactElapsed(startedAt, utcNow);
        return taskId is int id
            ? $"{engine} running · card #{id} · {age}"
            : $"{engine} running · no card reported · {age}";
    }

    public static string CompactElapsed(DateTime? started, DateTime utcNow)
    {
        if (started is not DateTime at) return "now";
        var span = utcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc);
        if (span.TotalSeconds < 0) span = TimeSpan.Zero;
        if (span.TotalMinutes < 1) return $"{Math.Max(0, (int)span.TotalSeconds)}s";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return span.Hours == 0 ? $"{(int)span.TotalDays}d" : $"{(int)span.TotalDays}d {span.Hours}h";
    }

    private static string ReadablePreviewText(string title, int? taskId) =>
        string.IsNullOrWhiteSpace(title)
            ? (taskId is int id ? $"Working · card #{id}" : "No terminal output or heartbeat status yet")
            : title;

    private static string PreviewSummary(FleetWorkPreviewView? preview, string fallback) =>
        !string.IsNullOrWhiteSpace(preview?.TerminalTail) ? FleetText.Repair(preview!.TerminalTail)!
        : !string.IsNullOrWhiteSpace(preview?.SummaryText) ? FleetText.Repair(preview!.SummaryText)!
        : fallback;

    public static FleetBoardColumn MapColumn(
        TaskItem task,
        FleetTaskLeaseView? lease,
        IReadOnlyList<FleetBoardLink> links,
        TeamMachine? machine,
        DateTime utcNow,
        IReadOnlyDictionary<int, TaskReadinessResult>? readiness,
        FleetWorkQueueItemView? queue = null)
    {
        if (task.Status == WorkStatus.Done)
            return FleetBoardColumn.Done;

        var stage = string.IsNullOrWhiteSpace(queue?.Stage) ? FleetWorkQueueStages.Build : queue!.Stage;
        var queued = string.Equals(queue?.Status, FleetWorkQueueStatuses.Queued, StringComparison.OrdinalIgnoreCase);
        var dispatched = string.Equals(queue?.Status, FleetWorkQueueStatuses.Dispatched, StringComparison.OrdinalIgnoreCase);
        var leased = IsActiveLease(lease, utcNow) || HasFreshHeartbeatWork(task, lease, machine, utcNow);
        var pull = PullOf(links);
        var statusUnavailable = pull is { State: "unknown" };
        var openPr = !statusUnavailable && IsOpenPull(pull);
        var inReview = task.Status == WorkStatus.Review;

        if (queued && string.Equals(stage, FleetWorkQueueStages.Build, StringComparison.OrdinalIgnoreCase))
            return FleetBoardColumn.Queued;
        if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
            return FleetBoardColumn.Qa;
        if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
            return FleetBoardColumn.Deploy;
        if (string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase)
            || ((leased || dispatched) && (openPr || inReview)))
            return FleetBoardColumn.Review;
        if (leased || dispatched || queued)
            return FleetBoardColumn.Building;
        if (inReview || openPr)
            return FleetBoardColumn.Review;
        return FleetBoardColumn.Building;
    }

    public static bool InPipeline(
        TaskItem task,
        FleetTaskLeaseView? lease,
        TeamMachine? machine,
        DateTime utcNow,
        FleetWorkQueueItemView? queue)
    {
        if (queue is not null
            && (FleetWorkQueueStatuses.IsActive(queue.Status)
                || (string.Equals(queue.Status, FleetWorkQueueStatuses.Done, StringComparison.OrdinalIgnoreCase)
                    && task.Status == WorkStatus.Done
                    && IsRecentDone(task, utcNow))))
            return true;
        if (IsActiveLease(lease, utcNow) || HasFreshHeartbeatWork(task, lease, machine, utcNow))
            return true;
        if (task.Status == WorkStatus.Done
            && IsRecentDone(task, utcNow)
            && machine?.CurrentCardId == task.Id
            && HasFreshHeartbeatSample(machine, utcNow))
            return true;
        return false;
    }

    public static int[] GitHubFetchTaskIds(
        IReadOnlyList<TaskItem> tasks,
        IReadOnlyList<FleetWorkQueueItemView> pipeline,
        IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines,
        int projectId,
        DateTime utcNow)
    {
        var ids = new HashSet<int>();
        foreach (var item in pipeline)
            ids.Add(item.TaskId);
        foreach (var lease in leases)
        {
            if (lease.ProjectId == projectId)
                ids.Add(lease.TaskId);
        }
        var heartbeatCards = machines.Select(m => m.CurrentCardId).OfType<int>().ToHashSet();
        foreach (var task in tasks)
        {
            if (heartbeatCards.Contains(task.Id))
            {
                ids.Add(task.Id);
                continue;
            }
            foreach (var machine in machines)
            {
                if (AssignedToRunningLane(task, machine, utcNow))
                {
                    ids.Add(task.Id);
                    break;
                }
            }
        }
        return ids.ToArray();
    }

    /// <summary>The cards of the lane rows. A row links its pull request through its card, also when only a report names that card.</summary>
    public static IEnumerable<int> LaneCardIds(FleetBoardInput input) => LaneCardIds(Build(input));

    private static IEnumerable<int> LaneCardIds(FleetBoardModel model) =>
        model.LanePcs.SelectMany(pc => pc.Rows).Select(row => row.TaskId).OfType<int>();

    /// <summary>
    /// The cards whose links a layout needs, and those of them whose pull request status it may ask GitHub for: the pipeline
    /// and the running lanes. The row of a late lane has its link from what is stored here.
    /// </summary>
    public static (int[] Linked, HashSet<int> Refreshed) LinkCardIds(FleetBoardInput input, IEnumerable<int> pipeline)
    {
        var model = Build(input);
        var refreshed = pipeline.Concat(model.LiveStrip.Select(bot => bot.TaskId).OfType<int>()).ToHashSet();
        return ([.. refreshed.Union(LaneCardIds(model))], refreshed);
    }

    public static (bool NeedsYou, string? Reason) NeedsYouOf(
        TaskItem task,
        IReadOnlyList<FleetBoardLink> links,
        IReadOnlyDictionary<int, TaskReadinessResult>? readiness,
        bool quiet)
    {
        if (task.WorkerBlocked) return (true, "Blocked");
        var pull = PullOf(links);
        if (IsOpenPull(pull) && pull?.Checks == "fail") return (true, "QA failed");
        if (readiness != null && readiness.TryGetValue(task.Id, out var ready) && ready.NeedsApproval)
            return (true, "Decision needed");
        if (quiet) return (true, "Quiet — check this lane");
        return (false, null);
    }

    private static List<FleetBoardTile> BuildTiles(FleetBoardInput input)
    {
        var tiles = new List<FleetBoardTile>();
        var leaseByTask = input.Leases
            .GroupBy(l => l.TaskId)
            .ToDictionary(g => g.Key, g => g.First());
        var queueByTask = (input.Dispatches ?? [])
            .GroupBy(i => i.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.QueuedAt).First());
        var machines = input.Machines.Where(m => !m.IsVm).ToArray();

        foreach (var task in input.Tasks)
        {
            leaseByTask.TryGetValue(task.Id, out var lease);
            queueByTask.TryGetValue(task.Id, out var queue);
            var links = input.Links.GetValueOrDefault(task.Id) ?? [];
            var machine = HeartbeatMachineFor(task, lease, machines) ?? MachineFor(input, task, lease, machines);
            // A reservation is a lease that still holds, so its card stays on the board.
            var reserved = lease is null ? input.Reservations.FirstOrDefault(l => l.TaskId == task.Id) : null;
            if (reserved is null && !InPipeline(task, lease, machine, input.UtcNow, queue))
                continue;
            if (reserved is null && lease is null && queue is null && machine != null
                && AssignedToRunningLane(task, machine, input.UtcNow)
                && !IsNewestRunningLaneCard(input, task, machine))
                continue;
            var column = MapColumn(task, lease, links, machine, input.UtcNow, input.Readiness, queue);
            var pull = PullOf(links);
            if (column == FleetBoardColumn.Done && task.Status == WorkStatus.Done && !IsRecentDone(task, input.UtcNow))
                continue;

            if (reserved is not null)
            {
                tiles.Add(ReservedTile(input, task, reserved, column, pull, queue, links));
                continue;
            }

            var lane = lease?.LaneId ?? queue?.DispatchedLaneId ?? input.LaneReports.ClaimedSlot(task);
            var engine = EngineForLane(input, lease?.MachineId ?? machine?.Key, lane, machine, lease, task);
            var machineName = machine?.Name ?? MachineNameFrom(lease?.MachineId) ?? ClaimedMachine(input, task);
            var preview = FindPreview(input, lease?.MachineId ?? machine?.Key ?? ClaimedMachine(input, task), lane, task.Id);
            var quiet = IsQuiet(task, lease, machine, input.UtcNow);
            tiles.Add(TileFrom(task, column, lease, machine, machineName, lane, engine, pull, quiet, preview, queue, links, input.Readiness));
        }

        return tiles;
    }

    /// <summary>A card whose lease a newer one on the same slot replaced. It can be moved, and shows nothing of the other work.</summary>
    private static FleetBoardTile ReservedTile(
        FleetBoardInput input, TaskItem task, FleetTaskLeaseView lease, FleetBoardColumn column, FleetBoardLink? pull,
        FleetWorkQueueItemView? queue, IReadOnlyList<FleetBoardLink> links)
    {
        var name = MachineOf(input.Machines, lease.MachineId)?.Name ?? MachineNameFrom(lease.MachineId);
        var engine = ResolveEngine(lease.LaneId, null, lease, task);
        var tile = TileFrom(task, column, null, null, name, lease.LaneId, engine, pull, false,
            FindPreview(input, lease.MachineId, lease.LaneId, task.Id), queue, links, input.Readiness) with
        {
            MachineId = lease.MachineId, CanReassign = true, StartedAt = lease.AcquiredAt, MachineIds = MachineIdSet(lease.MachineId, name)
        };
        if (column == FleetBoardColumn.Done || tile.NeedsYou) return tile;
        // In a later stage the line keeps saying what the card waits for. The flag gives the reason in every stage.
        var reason = lease.ReservedText();
        return tile with { NeedsYou = true, NeedsYouReason = reason, StatusLine = column == FleetBoardColumn.Building ? reason : tile.StatusLine };
    }

    private static FleetBoardTile TileFrom(
        TaskItem task,
        FleetBoardColumn column,
        FleetTaskLeaseView? lease,
        TeamMachine? machine,
        string? machineName,
        string? lane,
        string? engine,
        FleetBoardLink? pull,
        bool quiet,
        FleetWorkPreviewView? preview,
        FleetWorkQueueItemView? queue = null,
        IReadOnlyList<FleetBoardLink>? links = null,
        IReadOnlyDictionary<int, TaskReadinessResult>? readiness = null)
    {
        var attention = NeedsYouOf(task, links ?? (pull is null ? [] : [pull]), readiness, quiet);
        return new(
            TileKey(task.Id),
            task.Id,
            task.Name,
            StatusLine(task, column, lease, pull, quiet, queue, attention.Reason),
            column,
            machineName,
            lease?.MachineId ?? machine?.Key,
            lane,
            engine,
            EngineColor(engine),
            ChipLabel(machineName, engine, lane),
            lease?.AcquiredAt ?? task.ClaimedAt ?? task.UpdatedAt,
            pull,
            quiet,
            lease != null || !string.IsNullOrWhiteSpace(task.ClaimedBy) || !string.IsNullOrWhiteSpace(task.Assignee),
            PreviewFallback(preview, task.Id, task.Name),
            MachineIds: MachineIdSet(lease?.MachineId ?? machine?.Key, machineName),
            NeedsYou: attention.NeedsYou,
            NeedsYouReason: attention.Reason,
            QueuePosition: queue?.Position,
            QueueStage: queue?.Stage,
            QueueQueued: string.Equals(queue?.Status, FleetWorkQueueStatuses.Queued, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<FleetBoardColumnView> BuildColumns(IReadOnlyList<FleetBoardTile> tiles)
    {
        FleetBoardColumnView Column(FleetBoardColumn column, string title, int? cap)
        {
            var list = tiles.Where(t => t.Column == column)
                .OrderBy(t => column == FleetBoardColumn.Queued ? t.QueuePosition ?? int.MaxValue : 0)
                .ThenByDescending(t => t.NeedsYou)
                .ThenByDescending(t => t.Quiet)
                .ThenBy(t => t.TaskId ?? int.MaxValue)
                .ToList();
            var hidden = 0;
            if (cap is int limit && list.Count > limit)
                hidden = list.Count - limit;
            return new(column, title, list, hidden, list.Count);
        }

        return
        [
            Column(FleetBoardColumn.Queued, "Queued", ColumnCap),
            Column(FleetBoardColumn.Building, "Building", ColumnCap),
            Column(FleetBoardColumn.Review, "Review", ColumnCap),
            Column(FleetBoardColumn.Qa, "QA", ColumnCap),
            Column(FleetBoardColumn.Deploy, "Deploy", ColumnCap),
            Column(FleetBoardColumn.Done, "Done", ColumnCap)
        ];
    }

    public static IReadOnlyList<FleetBoardTile> DisplayTiles(
        FleetBoardColumnView column, bool expanded, bool searching)
    {
        if (searching || expanded || column.HiddenCount <= 0)
            return column.Tiles;
        return column.Tiles.Take(ColumnCap).ToArray();
    }

    public static bool ClearShownPreviewIfNoImage(
        IDictionary<string, string> shownImages, string key, string? imageSrc)
    {
        if (!string.IsNullOrWhiteSpace(imageSrc)) return false;
        return shownImages.Remove(key);
    }

    public static bool LaneIsRunning(string? state) =>
        state is "working" or "finishing";

    public static bool IsRunningBot(FleetBoardBot bot) =>
        bot.Online && bot.Active;

    /// <summary>A lane is busy only when it holds a lease or a dispatched queue card.</summary>
    public static bool LaneHasLeaseOrDispatch(FleetBoardBot bot, FleetBoardInput input)
    {
        var slot = input.LaneReports.SlotOf(bot.MachineId, bot.LaneId);
        // One lease or dispatch is one worker, also when another lane shows the same card. A name that fits several lanes
        // means one of them, so the first of those on the card counts.
        bool OnLane(string? machineId, string? laneId, int task) => machineId is not null && laneId is not null
            && (FleetSlotId.Same(machineId, laneId, bot.MachineId, bot.LaneId)
                || StationLogic.Same(input.LaneReports.SlotOf(machineId, laneId), slot)
                || input.LaneReports.IsAmbiguous(machineId, laneId) && StationLogic.Same(input.LaneReports.SharedNameSlot(machineId, laneId, task), slot));
        if (input.Leases.Any(lease => OnLane(lease.MachineId, lease.LaneId, lease.TaskId)))
            return true;
        var dispatches = input.Dispatches ?? [];
        return dispatches.Any(item =>
            string.Equals(item.Status, FleetWorkQueueStatuses.Dispatched, StringComparison.OrdinalIgnoreCase)
            && OnLane(item.DispatchedMachineId, item.DispatchedLaneId, item.TaskId));
    }

    private static List<FleetBoardBot> BuildBots(FleetBoardInput input, IReadOnlyList<FleetBoardTile> tiles)
    {
        var bots = new List<FleetBoardBot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lease in input.Leases)
        {
            var machine = MachineOf(input.Machines, lease.MachineId);
            var task = input.Tasks.FirstOrDefault(t => t.Id == lease.TaskId);
            var tile = tiles.FirstOrDefault(t => t.TaskId == lease.TaskId);
            var report = input.LaneReports.Find(lease.MachineId, lease.LaneId);
            var engine = EngineForLane(input, lease.MachineId, lease.LaneId, machine, lease, task);
            var laneKey = lease.MachineId + "/" + lease.LaneId;
            var key = laneKey;
            if (!seen.Add(laneKey))
                key = laneKey + "/" + lease.TaskId;
            seen.Add(key);
            // The report or inventory can know the same lane by its slot, its name or a longer machine id.
            if (machine != null)
            {
                seen.Add(machine.Key + "/" + lease.LaneId);
                seen.Add(machine.Key + "/" + input.LaneReports.SlotIdOf(lease.MachineId, lease.LaneId));
            }
            var preview = FindPreview(input, lease.MachineId, report?.SlotId ?? lease.LaneId, lease.TaskId);
            var online = machine != null && StationLogic.Ready(machine);
            var quiet = tile?.Quiet == true || IsQuiet(task, lease, machine, input.UtcNow);
            var leasePreview = ReadablePreviewText(
                HeartbeatActivity(machine, lease.LaneId), lease.TaskId, engine, true, lease.AcquiredAt, input.UtcNow);
            bots.Add(new(
                key, lease.MachineId, machine?.Name ?? MachineNameFrom(lease.MachineId) ?? lease.MachineId,
                lease.LaneId, engine, EngineColor(engine),
                tile?.StatusLine ?? (task != null ? $"Working on #{task.Id}" : "Working"),
                lease.AcquiredAt, quiet, online, true, lease.TaskId,
                PreviewFallback(preview, lease.TaskId, leasePreview)));
        }

        foreach (var machine in input.Machines.Where(m => !m.IsVm && StationLogic.Ready(m)))
        {
            foreach (var report in input.LaneReports.For(machine).Where(r => FleetLaneReportSet.IsFresh(r, input.UtcNow)))
            {
                var key = machine.Key + "/" + report.SlotId;
                if (!seen.Add(key)) continue;
                var cardId = ChooseLaneCard(input, machine, report.SlotId, false);
                var engine = EngineForLane(input, machine.Key, report.SlotId, machine, null);
                var preview = FindLanePreview(input.Previews, report.MachineId, report.SlotId);
                bots.Add(new(
                    key, machine.Key, machine.Name, report.SlotId, engine, EngineColor(engine),
                    $"{RunningText(engine)} · {ReportedCard(report)}",
                    report.StartedAt ?? report.CapturedAt, false, true, true, cardId,
                    PreviewFallback(preview, cardId, report.LaneName)));
            }

            var separateLane = input.LaneReports.HeartbeatLane(machine)
                ?? FleetLaneReportSet.HeartbeatBesideLease(machine, input.Leases, input.UtcNow);
            var heartbeatLane = separateLane ?? MatchHeartbeatLane(machine, tiles, bots);
            foreach (var lane in machine.Lanes)
            {
                // Inventories list a lane by name; its report may come from a numbered slot.
                var slot = input.LaneReports.Find(machine.Key, lane.Name)?.SlotId ?? lane.Name;
                var key = machine.Key + "/" + slot;
                if (!seen.Add(key)) continue;
                var matched = heartbeatLane != null
                    && string.Equals(heartbeatLane, lane.Name, StringComparison.OrdinalIgnoreCase);
                var cardId = ChooseLaneCard(input, machine, slot, matched);
                var preview = FindPreview(input, machine.Key, slot, cardId);
                var running = LaneIsRunning(lane.State) || matched;
                var engine = EngineForLane(input, machine.Key, lane.Name, machine, LeaseForLane(input, machine, lane.Name), matched: matched);
                var status = string.IsNullOrWhiteSpace(lane.State) ? (running ? "Working" : "Idle") : lane.State;
                if (running && cardId is int knownCard)
                    status = $"{RunningText(engine)} · card #{knownCard}";
                else if (running)
                    status = $"{RunningText(engine)} · {CardlessText(input, machine.Key, slot)}";
                var lanePreviewText = ReadablePreviewText(
                    HeartbeatActivity(machine, lane.Name, matched), cardId, engine, running, machine.SampleAt?.UtcDateTime, input.UtcNow);
                bots.Add(new(
                    key, machine.Key, machine.Name, slot, engine, EngineColor(engine),
                    status, machine.SampleAt?.UtcDateTime, lane.State == "stale", true, running,
                    cardId,
                    PreviewFallback(preview, cardId, lanePreviewText) with
                    {
                        SummaryText = PreviewSummary(preview, lanePreviewText)
                    }));
            }

            // Lanes whose heartbeat a sibling's has replaced, and beside reports the processes with a card of their own.
            foreach (var (engine, lane, at, process) in input.LaneReports.BeatLanes(machine)
                         .Select(b => (ResolveEngine(b.LaneId, machine), b.LaneId, (DateTime?)b.AssignedAt, false))
                         .Concat(input.LaneReports.AssignedProcesses(machine).Select(l => (l.Engine, l.Lane, machine.SampleAt?.UtcDateTime, true))))
            {
                var key = machine.Key + "/" + lane;
                if (!seen.Add(key)) continue;
                var cardId = ChooseLaneCard(input, machine, lane, false);
                var preview = FindPreview(input, machine.Key, lane, cardId);
                bots.Add(new(
                    key, machine.Key, machine.Name, lane, engine, EngineColor(engine), RunningText(engine), at, false, true, true, cardId,
                    PreviewFallback(preview, cardId, ReadablePreviewText(null, cardId, engine, true, at, input.UtcNow)), FromProcessCount: process));
            }

            // The heartbeat's own lane is drawn below, so one of the processes is already accounted for.
            var beatLaneIsDrawn = machine.CurrentCardId is not null && heartbeatLane is not null && !seen.Contains(machine.Key + "/" + heartbeatLane)
                && !ProcessReportHasLane(machine, heartbeatLane);
            var known = bots.Where(b => FleetSlotId.SameMachine(b.MachineId, machine.Key) && b.Active).Select(b => (b.LaneId, (string?)b.Engine))
                .Concat(beatLaneIsDrawn ? [(heartbeatLane!, null)] : [])
                .Concat(input.LaneReports.WorkersElsewhere(machine)).ToArray();
            // Lanes that report for themselves replace the slots guessed from process counts. Neither another project's lane
            // nor one that is drawn already can stand for a process that is still to be counted.
            var guessed = input.LaneReports.Reports(machine) ? []
                : UnmatchedProcesses(machine, known, null, lane => input.LaneReports.BelongsElsewhere(machine, lane) || seen.Contains(machine.Key + "/" + lane)).ToArray();
            foreach (var (counted, lane) in guessed)
            {
                var key = machine.Key + "/" + lane;
                if (!seen.Add(key)) continue;
                var matched = heartbeatLane != null
                    && string.Equals(heartbeatLane, lane, StringComparison.OrdinalIgnoreCase);
                var engine = EngineForLane(input, machine.Key, lane, machine, LeaseForLane(input, machine, lane), matched: matched);
                var cardId = ChooseLaneCard(input, machine, lane, matched);
                var preview = FindPreview(input, machine.Key, lane, cardId);
                var runPreview = ReadablePreviewText(
                    HeartbeatActivity(machine, lane, matched), cardId, engine, true, machine.SampleAt?.UtcDateTime, input.UtcNow);
                bots.Add(new(
                    key, machine.Key, machine.Name, lane, engine, EngineColor(engine),
                    $"{counted} running", machine.SampleAt?.UtcDateTime, false, true, true,
                    cardId,
                    PreviewFallback(preview, cardId, runPreview),
                    FromProcessCount: true));
            }

            if (machine.CurrentCardId is int heartbeatCardId
                // A card that is on no board adds nothing to a lane that is drawn already.
                && (CardOnProject(input, heartbeatCardId) is not null || heartbeatLane is null || !seen.Contains(machine.Key + "/" + heartbeatLane))
                && bots.All(b => b.TaskId != heartbeatCardId && separateLane is null
                    || separateLane is not null && !StationLogic.Same(b.LaneId, separateLane)
                    || !FleetSlotId.SameMachine(b.MachineId, machine.Key)))
            {
                var lane = !string.IsNullOrWhiteSpace(heartbeatLane)
                    ? heartbeatLane!
                    : (string.IsNullOrWhiteSpace(machine.WorktreeBranch) ? "heartbeat" : machine.WorktreeBranch);
                var key = machine.Key + "/" + lane;
                if (!seen.Add(key))
                {
                    lane = "heartbeat";
                    key = machine.Key + "/heartbeat/" + heartbeatCardId;
                    seen.Add(key);
                }
                var task = input.Tasks.FirstOrDefault(t => t.Id == heartbeatCardId);
                var tile = tiles.FirstOrDefault(t => t.TaskId == heartbeatCardId);
                var preview = FindPreview(input, machine.Key, lane, heartbeatCardId);
                var fresh = HasFreshHeartbeatSample(machine, input.UtcNow);
                var heartbeatEngine = ResolveEngine(lane, machine, LeaseForLane(input, machine, lane), task, heartbeatMatched: true);
                if (heartbeatEngine == "Bot" && tile?.Engine is string tileEngine && tileEngine != "Bot")
                    heartbeatEngine = tileEngine;
                var heartbeatPreview = ReadablePreviewText(
                    machine.EngineStatus, heartbeatCardId, heartbeatEngine, fresh,
                    machine.SampleAt?.UtcDateTime, input.UtcNow);
                bots.Add(new(
                    key, machine.Key, machine.Name, lane, heartbeatEngine,
                    EngineColor(heartbeatEngine),
                    tile?.StatusLine ?? (task != null ? $"Working on #{task.Id}" : "Working"),
                    machine.SampleAt?.UtcDateTime, !fresh, true, fresh, heartbeatCardId,
                    PreviewFallback(preview, heartbeatCardId, heartbeatPreview)));
            }
        }

        foreach (var preview in input.Previews)
        {
            // A lane report was handled above while fresh. An old one belongs to a finished lane.
            if (FleetLaneReportSet.Parse(preview) is not null || input.LaneReports.Find(preview.MachineId, preview.LaneId) is not null) continue;
            var machine = input.Machines.FirstOrDefault(m =>
                !m.IsVm && StationLogic.Ready(m)
                && FleetSlotId.SameMachine(m.Key, preview.MachineId));
            if (machine is null || string.IsNullOrWhiteSpace(preview.LaneId)) continue;
            if (!PreviewLaneIsCurrent(machine, preview, input.UtcNow)
                || input.LaneReports.BelongsElsewhere(machine, preview.LaneId)) continue;
            var key = machine.Key + "/" + preview.LaneId;
            if (!seen.Add(key)) continue;
            var matched = string.Equals(machine.WorktreeBranch, preview.LaneId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(MatchHeartbeatLane(machine, [], []), preview.LaneId, StringComparison.OrdinalIgnoreCase);
            var cardId = ChooseLaneCard(input, machine, preview.LaneId, matched);
            var engine = ResolveEngine(preview.LaneId, machine, LeaseForLane(input, machine, preview.LaneId), heartbeatMatched: matched);
            bots.Add(new(
                key, machine.Key, machine.Name, preview.LaneId, engine, EngineColor(engine),
                $"{engine} running · {(cardId is int known ? $"card #{known}" : CardlessText(input, machine.Key, preview.LaneId))}",
                preview.CapturedAt, false, true, true, cardId,
                PreviewFallback(preview, cardId, preview.SummaryText ?? preview.TerminalTail ?? engine)));
        }

        return bots;
    }

    private static FleetBoardOrg BuildOrg(FleetBoardInput input, IReadOnlyList<FleetBoardBot> bots)
    {
        var computers = input.Machines.Where(m => !m.IsVm)
            .OrderByDescending(StationLogic.Ready)
            .ThenBy(m => m.Name)
            .Select(machine =>
            {
                var online = StationLogic.Ready(machine);
                var machineBots = bots.Where(b => FleetSlotId.SameMachine(b.MachineId, machine.Key)).ToArray();
                var working = CountLanes(input, machineBots.Where(b => IsRunningBot(b) && !b.Quiet));
                var slots = Math.Max(machineBots.Length, ResidualProcesses(machine, input.LaneReports.WorkersElsewhere(machine)));
                var recent = HasFreshHeartbeatSample(machine, input.UtcNow);
                var muted = !online || working == 0 || !recent;
                var capacity = Math.Max(slots, working);
                var activity = muted || capacity <= 0 ? 0 : Math.Clamp(100d * working / capacity, 0, 100);
                return new FleetBoardPc(
                    machine.Key, machine.Name, online, Collapsed: !online,
                    machine.CpuPercent, RamUsed(machine), DiskUsed(machine),
                    working, Math.Max(slots, working),
                    online ? machineBots : [],
                    activity, muted, machine.DiskLow, machine.DiskGb);
            })
            .ToArray();
        return new(input.OwnerName, computers);
    }

    private static List<FleetBoardTile> PromoteRunningWork(
        FleetBoardInput input, List<FleetBoardTile> tiles, List<FleetBoardBot> bots)
    {
        var running = bots.Where(IsRunningBot).ToArray();
        var claimed = new HashSet<int>();
        foreach (var bot in running)
        {
            var taskId = CardForBot(input, bot, tiles);
            if (taskId is not int id) continue;
            claimed.Add(id);
            RememberBotCard(bots, bot.Key, id);
            var task = input.Tasks.FirstOrDefault(t => t.Id == id);
            if (task is null || task.Status == WorkStatus.Done) continue;
            var index = tiles.FindIndex(t => t.TaskId == id);
            var lease = input.Leases.FirstOrDefault(l => l.TaskId == id);
            var links = input.Links.GetValueOrDefault(id) ?? [];
            var preview = FindPreview(input, bot.MachineId, bot.LaneId, id);
            if (index < 0)
            {
                if (KeepsHumanAttention(input, task, lease, links, quiet: false))
                {
                    var machine = HeartbeatMachineFor(task, lease, input.Machines) ?? MachineFor(input, task, lease, input.Machines);
                    var queue = (input.Dispatches ?? []).FirstOrDefault(i => i.TaskId == id);
                    var column = MapColumn(task, lease, links, machine, input.UtcNow, input.Readiness, queue);
                    var quiet = IsQuiet(task, lease, machine, input.UtcNow);
                    tiles.Add(WithLane(TileFrom(task, column, lease, machine, bot.MachineName, bot.LaneId,
                        bot.Engine, PullOf(links), quiet, preview, queue, links, input.Readiness), bot));
                    continue;
                }

                var runningQueue = (input.Dispatches ?? []).FirstOrDefault(i => i.TaskId == id);
                var runningColumn = MapColumn(task, lease, links, null, input.UtcNow, input.Readiness, runningQueue);
                if (runningColumn == FleetBoardColumn.Queued) runningColumn = FleetBoardColumn.Building;
                tiles.Add(WithLane(TileFrom(task, runningColumn, lease, null, bot.MachineName, bot.LaneId,
                    bot.Engine, PullOf(links), false, preview, runningQueue, links, input.Readiness)
                    with { StatusLine = runningColumn == FleetBoardColumn.Building ? $"Building on {bot.LaneId}" : StatusLine(task, runningColumn, lease, PullOf(links), false, runningQueue, null), Column = runningColumn }, bot));
                continue;
            }

            var tile = tiles[index];
            if (tile.Column is FleetBoardColumn.Done)
                continue;
            if (tile.Chips is { Count: > 0 })
            {
                tiles[index] = MergeLane(tile, bot);
                continue;
            }
            // This covers every reason for the flag except a reservation, which ends once another lane runs the card.
            if (KeepsHumanAttention(input, task, lease, links, tile.Quiet))
            {
                tiles[index] = MergeLane(tile, bot);
                continue;
            }
            var nextColumn = tile.Column is FleetBoardColumn.Review or FleetBoardColumn.Qa or FleetBoardColumn.Deploy
                ? tile.Column
                : FleetBoardColumn.Building;
            tiles[index] = MergeLane(tile with
            {
                Column = nextColumn,
                NeedsYou = false,
                NeedsYouReason = null,
                StatusLine = $"Building on {bot.LaneId}",
                MachineName = bot.MachineName,
                MachineId = bot.MachineId,
                LaneId = bot.LaneId,
                Engine = bot.Engine,
                EngineColor = bot.EngineColor,
                ChipLabel = ChipLabel(bot.MachineName, bot.Engine, bot.LaneId),
                Quiet = tile.Quiet,
                Preview = PreviewFallback(preview, id, task.Name)
            }, bot);
        }

        foreach (var bot in running)
        {
            var current = bots.FirstOrDefault(b => b.Key == bot.Key) ?? bot;
            if (current.TaskId is int known && claimed.Contains(known)
                && tiles.Any(t => t.TaskId == known && LaneOnTile(t, current)))
                continue;
            var report = input.LaneReports.Find(current.MachineId, current.LaneId);
            if (tiles.Any(t => LaneOnTile(t, current)
                && (report is null || t.TaskId is null)
                && t.Column is FleetBoardColumn.Building or FleetBoardColumn.Review or FleetBoardColumn.Qa or FleetBoardColumn.Deploy))
                continue;

            var lanePreview = FindLanePreview(input.Previews, current.MachineId, current.LaneId);
            var identity = report is null
                ? LaneIdentity(input, current, bots, tiles)
                : ReportedIdentity(report);
            var preview = current.Preview with
            {
                SummaryText = PreviewSummary(lanePreview, current.Preview.FallbackText),
                Kind = string.IsNullOrWhiteSpace(current.Preview.ImageSrc) ? current.Preview.Kind : current.Preview.Kind
            };
            var cardText = report?.TaskId is int stated ? $"card #{stated}"
                : report is null ? CardlessText(input, current.MachineId, current.LaneId) : report.CardKnown ? "no card linked" : "card unknown";
            if (!string.IsNullOrWhiteSpace(identity.Title))
            {
                tiles.Add(WithLane(new(
                    "lane-" + current.Key,
                    null,
                    identity.Title!,
                    $"{RunningText(current.Engine)} · {cardText}",
                    FleetBoardColumn.Building,
                    current.MachineName,
                    current.MachineId,
                    current.LaneId,
                    current.Engine,
                    current.EngineColor,
                    ChipLabel(current.MachineName, current.Engine, current.LaneId),
                    current.StartedAt,
                    identity.PullNumber is int pr
                        ? new FleetBoardLink(identity.PullUrl ?? "", $"PR #{pr}", "unknown", null)
                        : null,
                    false,
                    false,
                    preview,
                    CanLink: true), current));
                continue;
            }

            tiles.Add(WithLane(new(
                "bot-" + current.Key,
                null,
                $"Working · {cardText}",
                $"{RunningText(current.Engine)} · {cardText}",
                FleetBoardColumn.Building,
                current.MachineName,
                current.MachineId,
                current.LaneId,
                current.Engine,
                current.EngineColor,
                ChipLabel(current.MachineName, current.Engine, current.LaneId),
                current.StartedAt,
                null,
                false,
                false,
                preview), current));
        }

        return tiles;
    }

    private static string ReportedCard(FleetLaneReport report) =>
        report.TaskId is int id ? $"card #{id}" : report.CardKnown ? "no card" : "card unknown";

    /// <summary>What to say of a lane without a card: only the lane itself can say that it has none.</summary>
    private static string CardlessText(FleetBoardInput input, string machineId, string laneId) =>
        SaysNoCard(input, machineId, laneId) ? "no card linked" : "card unknown";

    private static string RunningText(string engine) =>
        engine == UnknownEngine ? "Running" : engine + " running";

    /// <summary>The PR and branch tied to one lane: its fresh preview, its inventory entry, a heartbeat that is its own, then a late preview.</summary>
    internal static FleetBoardWorkIdentity LaneIdentity(
        FleetBoardInput input, FleetBoardBot bot, IReadOnlyList<FleetBoardBot> bots, IReadOnlyList<FleetBoardTile> tiles)
    {
        var preview = FindLanePreview(input.Previews, bot.MachineId, bot.LaneId);
        var latePreview = false;
        var machine = MachineOf(input.Machines, bot.MachineId);
        if (preview is not null && input.UtcNow - DateTime.SpecifyKind(preview.CapturedAt, DateTimeKind.Utc) is var age)
        {
            // Past the reporting window only a lease held since then shows that this is still the same run.
            var holds = input.Leases.Where(l => l.TaskId == bot.TaskId
                && FleetSlotId.Same(l.MachineId, l.LaneId, bot.MachineId, bot.LaneId) && IsActiveLease(l, input.UtcNow)).ToArray();
            if (holds.Length == 0 ? age > FleetLaneReportSet.KeepFor : holds.All(l => l.AcquiredAt > preview.CapturedAt)) preview = null;
            else latePreview = age > QuietAfter;
        }
        if (machine is null) return IdentityOf(bot, null, preview, useHeartbeatBranch: false);
        // A heartbeat from before the lane got this card describes the slot's earlier work. FleetLaneReportSet has already
        // taken such references out of the inventory.
        var oldHeartbeat = input.Leases.Any(l => l.TaskId == bot.TaskId
            && FleetSlotId.Same(l.MachineId, l.LaneId, bot.MachineId, bot.LaneId)
            && DateTime.SpecifyKind(l.AcquiredAt, DateTimeKind.Utc) > machine.SampleAt?.UtcDateTime);

        var others = bots.Where(b => b.Key != bot.Key && FleetSlotId.SameMachine(b.MachineId, machine.Key)).ToArray();
        var heartbeatLane = MatchHeartbeatLane(machine, tiles, others);
        var otherCard = bot.TaskId is int card && machine.CurrentCardId is int beat && beat != card;
        var ownsHeartbeat = !oldHeartbeat && !otherCard && !HeartbeatNamesAnotherLane(machine, bot.LaneId)
            && (StationLogic.Same(machine.WorktreeBranch, bot.LaneId) || StationLogic.Same(machine.HeartbeatSlot, bot.LaneId)
                || StationLogic.Same(heartbeatLane, bot.LaneId)
                || !input.LaneReports.Reports(machine) && !others.Any(IsRunningBot));
        var slot = input.LaneReports.SlotOf(machine.Key, bot.LaneId);
        var inventory = machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, bot.LaneId))
            ?? machine.Lanes.FirstOrDefault(l => StationLogic.Same(input.LaneReports.SlotOf(machine.Key, l.Name), slot));
        var reference = inventory is not null && LaneIsRunning(inventory.State) ? inventory.Reference : null;
        return IdentityOf(bot, machine, preview, ownsHeartbeat, reference, latePreview);
    }

    private static FleetBoardWorkIdentity ReportedIdentity(FleetLaneReport report)
    {
        var pull = report.PullNumber is int number ? $"PR #{number}" : null;
        var branch = Plain(report.Branch);
        var title = pull is null ? branch ?? Plain(report.LaneName)
            : branch is null ? pull : $"{pull} · {branch}";
        return new(report.PullNumber, report.PullUrl, branch, title) { PullUrls = report.PullUrls };

        static string? Plain(string? text) => FleetText.StripTags(FleetText.Repair(text)) is { Length: > 0 } plain ? plain : null;
    }

    /// <summary>A lane that reports for itself is never named after its slot. Other lanes use the best evidence there is.</summary>
    private static string EngineForLane(
        FleetBoardInput input, string? machineId, string? laneId, TeamMachine? machine,
        FleetTaskLeaseView? lease, TaskItem? task = null, bool matched = false) =>
        input.LaneReports.Find(machineId, laneId) is { IsPlain: false } report
            ? report.Engine ?? (string.IsNullOrWhiteSpace(lease?.Provider) ? UnknownEngine : lease.Provider)
            : ResolveEngine(laneId, machine, lease, task, matched);

    /// <summary>Senders put the lane id in the heartbeat's branch field. A value with a slash is a real branch.</summary>
    private static bool HeartbeatNamesAnotherLane(TeamMachine machine, string laneId) =>
        machine.WorktreeBranch is { } name && !string.IsNullOrWhiteSpace(name) && !StationLogic.Same(name, laneId)
        && !FleetLaneReportSet.IsBranchName(machine, name);

    private static string? HeartbeatActivity(
        TeamMachine? machine, string laneId, bool? matched = null)
    {
        if (machine is null || string.IsNullOrWhiteSpace(machine.EngineStatus)) return null;
        if (matched == true) return machine.EngineStatus;
        if (!string.IsNullOrWhiteSpace(machine.WorktreeBranch)
            && string.Equals(machine.WorktreeBranch, laneId, StringComparison.OrdinalIgnoreCase))
            return machine.EngineStatus;
        if (HeartbeatNamesAnotherLane(machine, laneId)) return null;
        if (matched == false)
        {
            // The status is about work in progress, so an idle lane never takes it.
            var idle = machine.Lanes.Any(l => StationLogic.Same(l.Name, laneId) && !LaneIsRunning(l.State));
            return !idle && machine.Lanes.Count(l => LaneIsRunning(l.State)) <= 1 ? machine.EngineStatus : null;
        }
        var heartbeatLane = MatchHeartbeatLane(machine, [], []);
        if (heartbeatLane != null && string.Equals(heartbeatLane, laneId, StringComparison.OrdinalIgnoreCase))
            return machine.EngineStatus;
        var runningLanes = machine.Lanes.Count(l => LaneIsRunning(l.State));
        if (runningLanes <= 1 && (machine.Lanes.Count == 0 || machine.Lanes.Any(l =>
                string.Equals(l.Name, laneId, StringComparison.OrdinalIgnoreCase) && LaneIsRunning(l.State))))
            return machine.EngineStatus;
        return null;
    }

    private static int? CardOnProject(FleetBoardInput input, int? cardId) =>
        cardId is int id && input.Tasks.Any(t => t.Id == id) ? id : null;

    /// <summary>True when this tile already shows this physical slot. Two machines can have lanes of one name.</summary>
    private static bool LaneOnTile(FleetBoardTile tile, FleetBoardBot bot) => tile.Chips is { Count: > 0 } chips
        ? chips.Any(c => c.Slot == FleetSlotId.Of(bot.MachineId, bot.LaneId))
        : TileHasMachine(tile, bot) && StationLogic.Same(tile.LaneId, bot.LaneId);

    private static bool TileHasMachine(FleetBoardTile tile, FleetBoardBot bot)
    {
        var typed = (tile.MachineIds ?? []).Append(tile.MachineId).Where(FleetSlotId.IsTyped).ToArray();
        return typed.Length > 0 ? typed.Any(id => FleetSlotId.SameMachine(id, bot.MachineId))
            : StationLogic.Same(tile.MachineId ?? tile.MachineName, bot.MachineId) || StationLogic.Same(tile.MachineName, bot.MachineName);
    }

    private static IReadOnlyList<string> MachineIdSet(params object?[] values)
    {
        var ids = new List<string>();
        foreach (var value in values)
        {
            switch (value)
            {
                case string text when !string.IsNullOrWhiteSpace(text):
                    if (!ids.Contains(text, StringComparer.OrdinalIgnoreCase)) ids.Add(text);
                    break;
                case IEnumerable<string> many:
                    foreach (var item in many)
                    {
                        if (!string.IsNullOrWhiteSpace(item) && !ids.Contains(item, StringComparer.OrdinalIgnoreCase))
                            ids.Add(item);
                    }
                    break;
            }
        }
        return ids;
    }

    private static FleetBoardTile WithLane(FleetBoardTile tile, FleetBoardBot bot) =>
        tile with
        {
            Chips = [ChipOf(bot)],
            Previews = [bot.Preview],
            MachineIds = MachineIdSet(tile.MachineId, tile.MachineName, bot.MachineId, bot.MachineName, tile.MachineIds)
        };

    private static FleetBoardChip ChipOf(FleetBoardBot bot) =>
        new(bot.LaneId, bot.EngineColor, FleetSlotId.Of(bot.MachineId, bot.LaneId), bot.MachineName, bot.LaneId);

    private static FleetBoardTile MergeLane(FleetBoardTile tile, FleetBoardBot bot)
    {
        if (LaneOnTile(tile, bot) && tile.Chips is { Count: > 0 })
            return tile;
        var chips = tile.Chips is { Count: > 0 }
            ? tile.Chips.ToList()
            : [];
        chips.Add(ChipOf(bot));
        // A lane name that two machines use says which machine it is on.
        chips = chips.Select(c => c with
        {
            Label = chips.Count(o => StationLogic.Same(o.LaneId, c.LaneId)) > 1 ? $"{c.MachineName} · {c.LaneId}" : c.LaneId ?? c.Label
        }).ToList();
        // Each chip and its preview are added together, so they stay in step.
        List<FleetBoardPreview> previews = [.. tile.Chips is { Count: > 0 } ? tile.Previews ?? [] : [], bot.Preview];
        var labels = string.Join(" + ", chips.Select(c => c.Label));
        var machineIds = MachineIdSet(tile.MachineId, tile.MachineName, bot.MachineId, bot.MachineName, tile.MachineIds);
        var machineNames = MachineIdSet(tile.MachineName, bot.MachineName);
        var machinesLabel = string.Join(" + ", machineNames);
        return tile with
        {
            Chips = chips,
            Previews = previews,
            ChipLabel = chips.Count > 1 ? labels : tile.ChipLabel,
            StatusLine = chips.Count > 1 && tile.Column == FleetBoardColumn.Building
                ? (machineNames.Count > 1 ? $"Building on {machinesLabel} · {labels}" : $"Building on {labels}")
                : tile.StatusLine,
            MachineName = machineNames.Count > 1 ? machinesLabel : tile.MachineName ?? bot.MachineName,
            MachineId = tile.MachineId ?? bot.MachineId,
            MachineIds = machineIds
        };
    }

    public static FleetBoardTile? TileForBot(IEnumerable<FleetBoardTile> tiles, FleetBoardBot bot)
    {
        if (bot.TaskId is int id)
        {
            var byCard = tiles.FirstOrDefault(t => t.TaskId == id);
            if (byCard != null) return byCard;
        }
        return tiles.FirstOrDefault(t => t.TaskId is null && LaneOnTile(t, bot));
    }

    private static void RememberBotCard(List<FleetBoardBot> bots, string key, int taskId)
    {
        var index = bots.FindIndex(b => b.Key == key);
        if (index < 0 || bots[index].TaskId == taskId) return;
        bots[index] = bots[index] with { TaskId = taskId };
    }

    private static int? CardForBot(
        FleetBoardInput input, FleetBoardBot bot, IReadOnlyList<FleetBoardTile> tiles)
    {
        var machine = MachineOf(input.Machines, bot.MachineId);
        if (bot.TaskId is int leased
            && input.Leases.Any(l => l.TaskId == leased
                && FleetSlotId.Same(l.MachineId, l.LaneId, bot.MachineId, bot.LaneId)
                && IsActiveLease(l, input.UtcNow)))
            return leased;
        var matched = machine != null
            && (string.Equals(bot.LaneId, machine.WorktreeBranch, StringComparison.OrdinalIgnoreCase)
                || string.Equals(MatchHeartbeatLane(machine, tiles, []), bot.LaneId, StringComparison.OrdinalIgnoreCase)
                || bot.TaskId is int knownHeartbeat && machine.CurrentCardId == knownHeartbeat);
        if (ChooseLaneCard(input, machine, bot.LaneId, matched, bot) is int chosen)
            return chosen;
        if (input.LaneReports.Find(bot.MachineId, bot.LaneId) is not null || SaysNoCard(input, bot.MachineId, bot.LaneId))
            return null;

        if (CardOnProject(input, bot.TaskId) is int known
            && !PreviewCardIsStale(input, machine, bot.LaneId, bot.TaskId))
            return known;

        return tiles
            .Where(t => t.TaskId is int id
                && LaneOnTile(t, bot)
                && input.Tasks.FirstOrDefault(task => task.Id == id) is TaskItem task
                && IsCurrentLaneAssignment(input, task, bot))
            .OrderByDescending(t => AssignedAt(input.Tasks.First(task => task.Id == t.TaskId))).ThenByDescending(t => t.TaskId)
            .Select(t => t.TaskId)
            .FirstOrDefault();
    }

    private static int? ChooseLaneCard(
        FleetBoardInput input,
        TeamMachine? machine,
        string laneId,
        bool heartbeatMatched,
        FleetBoardBot? bot = null)
    {
        var machineId = machine?.Key ?? bot?.MachineId;
        // Reports were already settled against leases and heartbeats, so a remaining one is the latest word.
        if (input.LaneReports.Find(machineId, laneId) is { } report)
            return CardOnProject(input, report.TaskId);

        if (HolderOf(input, machineId, laneId) is { } lease && CardOnProject(input, lease.TaskId) is int leaseCard)
            return leaseCard;
        if (SaysNoCard(input, machineId, laneId)) return null;

        if (heartbeatMatched
            && machine?.CurrentCardId is int heartbeatId
            && CardOnProject(input, heartbeatId) is int)
            return heartbeatId;

        var probe = bot ?? (machine is null ? null : new FleetBoardBot(
            machine.Key + "/" + laneId, machine.Key, machine.Name, laneId, ResolveEngine(laneId, machine),
            EngineColor(ResolveEngine(laneId, machine)), "", machine.SampleAt?.UtcDateTime, false, true, true, null,
            new FleetBoardPreview("terminal", null, null, null, laneId, input.UtcNow)));
        if (probe != null)
        {
            var best = input.Tasks.Where(t => IsCurrentLaneAssignment(input, t, probe))
                .Select(t => (t.Id, At: AssignedAt(t)))
                .Concat(input.LaneReports.ClaimsOn(probe.MachineId, laneId).Where(c => c.FromHeartbeat && CardOnProject(input, c.TaskId) is not null)
                    .Select(c => (Id: c.TaskId, At: c.AssignedAt)))
                .OrderByDescending(c => c.At).ThenByDescending(c => c.Id).ToArray();
            if (best.Length > 0 && !(SentCard(input, machineId, laneId) is { } sent && sent.TaskIdAt > best[0].At
                    && CardOnProject(input, sent.TaskId) is not null)) return best[0].Id;
        }

        var preview = CurrentPreview(input, machineId, laneId);
        if (CardOnProject(input, preview?.TaskId) is int previewCard && preview is not null
            && !PreviewCardIsStale(input, machine, laneId, previewCard, preview.CapturedAt))
            return previewCard;

        // The text of the preview was read when its card was settled, so only the heartbeat's is left.
        return heartbeatMatched || HeartbeatActivity(machine, laneId, heartbeatMatched) != null
            ? ParseProjectCard(input, machine?.EngineStatus) : null;
    }

    /// <summary>The newest lease on this slot that is still renewed.</summary>
    private static FleetTaskLeaseView? HolderOf(FleetBoardInput input, string? machineId, string? laneId) => input.Leases
        .Where(l => FleetSlotId.Same(l.MachineId, l.LaneId, machineId, laneId) && IsActiveLease(l, input.UtcNow))
        .OrderByDescending(l => l.AcquiredAt).ThenByDescending(l => l.TaskId).FirstOrDefault();

    /// <summary>The slot's preview. Past the reporting window it shows an earlier run, so it does not say what the lane does now.</summary>
    private static FleetWorkPreviewView? CurrentPreview(FleetBoardInput input, string? machineId, string? laneId) =>
        FindLanePreview(input.Previews, machineId, laneId) is { } preview && FleetLaneReportSet.InWindow(preview.CapturedAt, input.UtcNow) ? preview : null;

    /// <summary>The slot's preview, with the time its card or the lack of one was sent, when the sender said that at all.</summary>
    private static FleetWorkPreviewView? SentCard(FleetBoardInput input, string? machineId, string? laneId) =>
        CurrentPreview(input, machineId, laneId) is { CardFromText: false } preview && (preview.TaskIdSent || preview.TaskIdAt is not null)
            ? preview with { TaskIdAt = DateTime.SpecifyKind(preview.TaskIdAt ?? preview.CapturedAt, DateTimeKind.Utc) } : null;

    /// <summary>True when the lane said that it has no card and no claim is newer, so nothing older may give it one.</summary>
    internal static bool SaysNoCard(FleetBoardInput input, string? machineId, string laneId) =>
        machineId is not null && SentCard(input, machineId, laneId) is { CardCleared: true } sent
        && !input.LaneReports.ClaimsOn(machineId, laneId).Any(c => c.AssignedAt > sent.TaskIdAt);

    /// <summary>The observed machine with this id. An id without a kind is a PC.</summary>
    internal static TeamMachine? MachineOf(IEnumerable<TeamMachine> machines, string? machineId) =>
        machines.FirstOrDefault(m => FleetSlotId.SameMachine(m.Key, machineId));

    /// <summary>
    /// The machine a card was assigned to, as a typed id where that is known. A bare name that both a PC and a VM have does
    /// not tell which is meant, so it gives neither.
    /// </summary>
    internal static string? ClaimedMachine(FleetBoardInput input, TaskItem task)
    {
        if (input.LaneReports.ClaimOf(task.Id) is { } claim) return claim.MachineName;
        var name = FleetSlotAssignment.SlotFrom(task)?.Machine ?? MachineNameFrom(task.Assignee) ?? MachineNameFrom(task.ClaimedBy);
        if (name is null || FleetSlotId.IsTyped(name)) return name;
        var named = input.Machines.Where(m => StationLogic.Same(m.Name, name)).Select(m => m.Key).ToArray();
        return named.Length switch { 0 => name, 1 => named[0], _ => null };
    }

    /// <summary>The card a preview mentions in its text, for senders that do not set the card id.</summary>
    internal static int? CardInText(FleetWorkPreviewView preview, Func<int, bool> exists) =>
        CardInText(preview.OwnTail, preview.SummaryText, preview.DiffSummary, exists);

    internal static int? CardInText(string? terminal, string? summary, string? diff, Func<int, bool> exists) =>
        LastCard(terminal, exists) ?? LastCard(summary, exists) ?? LastCard(diff, exists);

    /// <summary>Every card number in the text, in order, whether or not the card exists.</summary>
    internal static IEnumerable<int> CardNumbers(string? text) => string.IsNullOrWhiteSpace(text) ? []
        : CardNumber.Matches(text).Select(m => int.TryParse(m.Groups[1].Value, out var id) ? id : 0).Where(id => id > 0);

    /// <summary>The last card in the text that exists. A runner line can mention earlier cards before its own.</summary>
    internal static int? LastCard(string? text, Func<int, bool> exists) =>
        CardNumbers(text).Where(exists).Select(id => (int?)id).LastOrDefault();

    internal static int? ParseCardNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = CardNumber.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    private static int? ParseProjectCard(FleetBoardInput input, string? text) =>
        LastCard(text, id => CardOnProject(input, id) is not null);

    private static bool PreviewCardIsStale(
        FleetBoardInput input,
        TeamMachine? machine,
        string laneId,
        int? previewCard,
        DateTime? capturedAt = null)
    {
        var preview = capturedAt is null
            ? FindLanePreview(input.Previews, machine?.Key, laneId)
            : null;
        var at = capturedAt ?? preview?.CapturedAt;
        if (at is null) return false;
        if (previewCard is int id && preview?.TaskId is int previewId && previewId != id)
            return false;

        DateTime? latest = null;
        var ownsHeartbeat = machine != null
            && string.Equals(machine.WorktreeBranch, laneId, StringComparison.OrdinalIgnoreCase);
        if (ownsHeartbeat
            && machine?.CurrentCardId is int heartbeatCard
            && previewCard is int reported
            && heartbeatCard != reported
            && machine.SampleAt is DateTimeOffset sample)
            latest = sample.UtcDateTime;
        var probe = machine is null ? null : new FleetBoardBot(
            machine.Key + "/" + laneId, machine.Key, machine.Name, laneId, ResolveEngine(laneId, machine),
            EngineColor(ResolveEngine(laneId, machine)), "", machine.SampleAt?.UtcDateTime, false, true, true, null,
            new FleetBoardPreview("terminal", null, null, null, laneId, input.UtcNow));
        foreach (var task in input.Tasks)
        {
            if (!string.Equals(input.LaneReports.ClaimedSlot(task), laneId, StringComparison.OrdinalIgnoreCase)) continue;
            if (machine != null && !FleetSlotId.SameMachine(ClaimedMachine(input, task), machine.Key)) continue;
            if (previewCard is int named && task.Id == named) continue;
            if (probe != null && !IsCurrentLaneAssignment(input, task, probe)) continue;
            var updated = AssignedAt(task);
            if (latest is null || updated > latest) latest = updated;
        }
        return latest is DateTime stamp && at < stamp;
    }

    private static bool KeepsHumanAttention(
        FleetBoardInput input,
        TaskItem task,
        FleetTaskLeaseView? lease,
        IReadOnlyList<FleetBoardLink> links,
        bool quiet)
    {
        if (task.WorkerBlocked) return true;
        var pull = PullOf(links);
        if (IsOpenPull(pull) && pull?.Checks == "fail") return true;
        if (input.Readiness != null
            && input.Readiness.TryGetValue(task.Id, out var ready)
            && ready.NeedsApproval)
            return true;
        if (quiet) return true;
        if (lease is null) return false;
        var heartbeat = DateTime.SpecifyKind(lease.HeartbeatAt, DateTimeKind.Utc);
        var expires = DateTime.SpecifyKind(lease.ExpiresAt, DateTimeKind.Utc);
        return expires > input.UtcNow && input.UtcNow - heartbeat > QuietAfter;
    }

    private static bool IsCurrentLaneAssignment(FleetBoardInput input, TaskItem task, FleetBoardBot bot)
    {
        if (task.Status == WorkStatus.Done) return false;
        var lane = input.LaneReports.ClaimedSlot(task);
        if (!FleetSlotId.Same(ClaimedMachine(input, task), lane, bot.MachineId, bot.LaneId)) return false;

        var lease = input.Leases.FirstOrDefault(l => l.TaskId == task.Id);
        var links = input.Links.GetValueOrDefault(task.Id) ?? [];
        var machines = input.Machines.Where(m => !m.IsVm).ToArray();
        var machine = HeartbeatMachineFor(task, lease, machines) ?? MachineFor(input, task, lease, machines);
        if (IsStaleReservation(task, lease, machine, input.UtcNow)) return false;

        var queue = (input.Dispatches ?? []).FirstOrDefault(i => i.TaskId == task.Id);
        // Not limited to InPipeline: that knows only inventory lanes, while a slot can also run from a report, a preview,
        // a sibling's heartbeat or a process count. The caller draws a tile only when the lane is running.
        var column = MapColumn(task, lease, links, machine, input.UtcNow, input.Readiness, queue);
        if (column == FleetBoardColumn.Done) return false;
        if (lease is null
            && IsClaimed(task)
            && !IsRecentActivity(task, lease, machine, input.UtcNow, ReservationWindow)
            && !HasFreshHeartbeatWork(task, lease, machine, input.UtcNow))
            return false;
        return true;
    }

    /// <summary>When a card was assigned. An edit does not assign it again, so its time counts only for a card without a claim time.</summary>
    internal static DateTime AssignedAt(TaskItem task) =>
        DateTime.SpecifyKind(task.ClaimedAt ?? (task.UpdatedAt == default ? task.CreatedAt : task.UpdatedAt), DateTimeKind.Utc);

    private static List<FleetBoardBot> AttachBotCards(
        FleetBoardInput input, IReadOnlyList<FleetBoardBot> bots, IReadOnlyList<FleetBoardTile> tiles)
    {
        return bots.Select(bot =>
        {
            var reported = input.LaneReports.Find(bot.MachineId, bot.LaneId) is not null || SaysNoCard(input, bot.MachineId, bot.LaneId);
            var tile = TileForBot(tiles, bot)
                ?? tiles.FirstOrDefault(t => !reported && t.TaskId is int
                    && string.Equals(t.LaneId, bot.LaneId, StringComparison.OrdinalIgnoreCase)
                    && TileHasMachine(t, bot)
                    && input.Tasks.Any(task => task.Id == t.TaskId && IsCurrentLaneAssignment(input, task, bot))
                    && t.Column is FleetBoardColumn.Building or FleetBoardColumn.Review or FleetBoardColumn.Qa or FleetBoardColumn.Deploy);
            if (tile is null) return bot;
            if (tile.TaskId is not int id)
            {
                return bot with { StatusLine = tile.Title };
            }
            return bot with
            {
                TaskId = id,
                StatusLine = $"#{id} · {tile.Title}"
            };
        }).ToList();
    }

    private static bool IsNextUp(TaskItem task, FleetTaskLeaseView? lease) =>
        task.Status is WorkStatus.Todo or WorkStatus.Backlog
        && string.IsNullOrWhiteSpace(task.ClaimedBy)
        && string.IsNullOrWhiteSpace(task.Assignee)
        && !task.WorkerBlocked
        && lease is null;

    private static bool IsClaimed(TaskItem task) =>
        !string.IsNullOrWhiteSpace(task.ClaimedBy) || !string.IsNullOrWhiteSpace(task.Assignee);

    private static bool IsOpenPull(FleetBoardLink? pull) =>
        pull is { State: "open" or "draft" };

    private static bool IsClosedPull(FleetBoardLink? pull) =>
        pull is { State: "closed" or "merged" };

    private static bool IsRecent(TaskItem task, DateTime utcNow, TimeSpan window)
    {
        var at = task.UpdatedAt == default ? task.CreatedAt : task.UpdatedAt;
        return utcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc) <= window;
    }

    private static bool IsRecentActivity(
        TaskItem task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow, TimeSpan window)
    {
        DateTime? at = null;
        if (lease != null) at = DateTime.SpecifyKind(lease.HeartbeatAt, DateTimeKind.Utc);
        else if (machine?.SampleAt is DateTimeOffset sample && machine.CurrentCardId == task.Id)
            at = sample.UtcDateTime;
        else if (task.ClaimedAt is DateTime claimed) at = DateTime.SpecifyKind(claimed, DateTimeKind.Utc);
        else at = DateTime.SpecifyKind(task.UpdatedAt, DateTimeKind.Utc);
        return at is DateTime when && utcNow - when <= window;
    }

    internal static bool IsActiveLease(FleetTaskLeaseView? lease, DateTime utcNow) =>
        lease != null
        && DateTime.SpecifyKind(lease.ExpiresAt, DateTimeKind.Utc) > utcNow
        && utcNow - DateTime.SpecifyKind(lease.HeartbeatAt, DateTimeKind.Utc) <= QuietAfter;

    private static bool IsStaleReservation(
        TaskItem task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow) =>
        task.Status is not WorkStatus.Done
        && lease is null
        && IsClaimed(task)
        && !HasFreshHeartbeatWork(task, lease, machine, utcNow)
        && !IsRecentActivity(task, lease, machine, utcNow, ReservationWindow);

    private static bool IsRecentDone(TaskItem task, DateTime utcNow)
    {
        var at = task.CompletedAt ?? task.UpdatedAt;
        return utcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc) <= DoneWindow;
    }

    private static bool IsReservedWithoutLease(
        TaskItem task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow) =>
        task.Status is not WorkStatus.Done
        && lease is null
        && (!string.IsNullOrWhiteSpace(task.ClaimedBy) || !string.IsNullOrWhiteSpace(task.Assignee))
        && task.Status is WorkStatus.Todo or WorkStatus.Backlog or WorkStatus.InProgress
        && !HasFreshHeartbeatWork(task, lease, machine, utcNow);

    private static bool HasFreshHeartbeatWork(
        TaskItem task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow) =>
        lease is null
        && machine != null
        && StationLogic.Ready(machine)
        && HasFreshHeartbeatSample(machine, utcNow)
        && (machine.CurrentCardId == task.Id
            || AssignedToRunningLane(task, machine, utcNow));

    private static bool AssignedToRunningLane(TaskItem task, TeamMachine machine, DateTime utcNow)
    {
        if (task.Status is not (WorkStatus.InProgress or WorkStatus.Review)) return false;
        if (!IsRecentActivity(task, null, machine, utcNow, ReservationWindow)) return false;
        if (FleetSlotAssignment.SlotFrom(task) is not { } slot || !FleetSlotId.SameMachine(slot.Machine, machine.Key)) return false;
        return machine.Lanes.Any(item =>
            string.Equals(item.Name, slot.Lane, StringComparison.OrdinalIgnoreCase)
            && LaneIsRunning(item.State));
    }

    private static bool IsNewestRunningLaneCard(FleetBoardInput input, TaskItem task, TeamMachine machine)
    {
        var lane = LaneFrom(task);
        TaskItem? best = null;
        foreach (var candidate in input.Tasks)
        {
            if (!AssignedToRunningLane(candidate, machine, input.UtcNow)) continue;
            if (!string.Equals(LaneFrom(candidate), lane, StringComparison.OrdinalIgnoreCase)) continue;
            if (best is null || AssignedAt(candidate) > AssignedAt(best)
                || (AssignedAt(candidate) == AssignedAt(best) && candidate.Id > best.Id))
                best = candidate;
        }
        return best?.Id == task.Id;
    }

    private static bool HasFreshHeartbeatSample(TeamMachine machine, DateTime utcNow) =>
        machine.SampleAt is DateTimeOffset at
        && utcNow - at.UtcDateTime <= QuietAfter;

    /// <summary>
    /// True when a lane without a report still runs: the PC shows it, or it just sent this preview and no inventory taken
    /// since leaves it out. A lane that the inventory leaves out and whose card the PC shows in a listed lane is that lane.
    /// </summary>
    internal static bool PreviewLaneIsCurrent(TeamMachine machine, FleetWorkPreviewView preview, DateTime utcNow)
    {
        var laneId = preview.LaneId;
        var captured = DateTime.SpecifyKind(preview.CapturedAt, DateTimeKind.Utc);
        // The lane said since then that it stopped.
        if (machine.SlotBeats.Any(b => b.LastStop is { } stop && FleetSlotArrival.IsAfter(stop.At, stop.Arrival, captured, preview.Arrival)
            && StationLogic.Same(b.LaneName, laneId))) return false;
        var shownElsewhere = preview.TaskId is int card && card == machine.CurrentCardId
            && !StationLogic.Same(machine.WorktreeBranch, laneId) && machine.Lanes.Any(l => StationLogic.Same(l.Name, machine.WorktreeBranch));
        if (utcNow - captured <= QuietAfter && !shownElsewhere && (machine.Lanes.Count == 0 || captured >= machine.InventoryAt?.UtcDateTime))
            return true;
        // An inventory that lists the lane as idle does not show that it runs.
        if (machine.Lanes.Any(l => StationLogic.Same(l.Name, laneId) && LaneIsRunning(l.State)))
            return true;
        if (ProcessReportHasLane(machine, laneId))
            return true;
        if (!HasFreshHeartbeatSample(machine, utcNow))
            return false;
        if (string.Equals(machine.WorktreeBranch, laneId, StringComparison.OrdinalIgnoreCase))
            return true;
        var heartbeatLane = MatchHeartbeatLane(machine, [], []);
        return heartbeatLane != null
            && string.Equals(heartbeatLane, laneId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProcessReportHasLane(TeamMachine machine, string laneId) =>
        ProcessLanes(machine).Any(l => StationLogic.Same(l.Lane, laneId));

    /// <summary>The lane ids guessed for a PC that only reports how many agent processes it runs.</summary>
    internal static IEnumerable<(string Engine, string Lane)> ProcessLanes(TeamMachine machine)
    {
        var claude = machine.ClaudeRuns ?? 0;
        for (var i = 0; i < claude + (machine.CodexRuns ?? 0); i++)
            yield return i < claude ? ("Claude", $"claude-{i + 1}") : ("Codex", $"codex-{i + 1}");
    }

    /// <summary>The engine of a slot id of the kind that stands for a counted process, or null for any other id.</summary>
    internal static string? ProcessEngine(string laneId) =>
        laneId.LastIndexOf('-') is > 0 and var at && int.TryParse(laneId.AsSpan(at + 1), out _)
            ? laneId[..at].ToLowerInvariant() switch { "claude" => "Claude", "codex" => "Codex", _ => null } : null;

    /// <summary>
    /// The engine whose process a worker is, as far as it is known. What was seen or stated about the worker comes before the
    /// name of its slot, which can stem from earlier work.
    /// </summary>
    private static string? CountedEngine(string slot, string? stated) =>
        string.IsNullOrWhiteSpace(stated) || stated is "Bot" or "GSD" or UnknownEngine ? ProcessEngine(slot) ?? EngineFromLane(slot)
            : EngineFromLane(stated) ?? stated;

    /// <summary>
    /// How many counted processes of each engine no known worker stands for. A worker takes a process of its own engine, and
    /// none when that engine is not counted or has none left. One of an unknown engine takes any, so it is in the total only.
    /// </summary>
    private static (Dictionary<string, int> Free, int Left) Residual(TeamMachine machine, IEnumerable<(string Slot, string? Engine)> known)
    {
        var free = ProcessLanes(machine).GroupBy(l => l.Engine, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var unknown = 0;
        foreach (var (slot, stated) in known)
            if (CountedEngine(slot, stated) is not { } engine) unknown++;
            else if (free.TryGetValue(engine, out var count)) free[engine] = Math.Max(0, count - 1);
        return (free, Math.Max(0, free.Values.Sum() - unknown));
    }

    /// <summary>The number of counted processes that no known worker stands for. Every heading and slot count uses this.</summary>
    internal static int ResidualProcesses(TeamMachine machine, IEnumerable<(string Slot, string? Engine)> known) => Residual(machine, known).Left;

    /// <summary>The counted processes that no known worker stands for, each in a slot of its own.</summary>
    /// <param name="known">The slots that run, here or for other projects, each once, with the engine where it is known.</param>
    /// <param name="slots">The slots that can stand for them, best first. Without any they are numbered after the known ones.</param>
    internal static IEnumerable<(string Engine, string Lane)> UnmatchedProcesses(
        TeamMachine machine, IReadOnlyCollection<(string Slot, string? Engine)> known,
        IEnumerable<(string Engine, string Lane)>? slots = null, Func<string, bool>? taken = null)
    {
        var counted = ProcessLanes(machine).ToArray();
        var (free, left) = Residual(machine, known);
        var skip = counted.Length - left;
        foreach (var (engine, lane) in slots ?? counted.Skip(skip).Concat(counted.Take(skip)))
        {
            if (left == 0) yield break;
            if (free.GetValueOrDefault(engine) == 0 || taken?.Invoke(lane) == true || known.Any(k => StationLogic.Same(k.Slot, lane))) continue;
            free[engine]--;
            left--;
            yield return (engine, lane);
        }
    }

    private static bool IsQuiet(TaskItem? task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow)
    {
        if (task?.Status != WorkStatus.InProgress && lease is null) return false;
        if (lease != null)
        {
            if (DateTime.SpecifyKind(lease.ExpiresAt, DateTimeKind.Utc) <= utcNow) return true;
            if (utcNow - DateTime.SpecifyKind(lease.HeartbeatAt, DateTimeKind.Utc) > QuietAfter) return true;
        }
        if (lease is null && task?.Status == WorkStatus.InProgress && machine?.CurrentCardId == task.Id)
        {
            if (!HasFreshHeartbeatSample(machine, utcNow)) return true;
        }
        if (machine?.RateLimited == true) return true;
        return false;
    }

    private static TeamMachine? HeartbeatMachineFor(
        TaskItem task, FleetTaskLeaseView? lease, IReadOnlyList<TeamMachine> machines)
    {
        if (lease != null) return null;
        return machines.FirstOrDefault(m => m.CurrentCardId == task.Id);
    }

    private static TeamMachine? MachineFor(FleetBoardInput input, TaskItem task, FleetTaskLeaseView? lease, IReadOnlyList<TeamMachine> machines) =>
        MachineOf(machines, lease?.MachineId ?? ClaimedMachine(input, task));

    /// <summary>
    /// The preview that shows this card's work in this slot. The slot's preview can belong to its next card, and then the
    /// card has none. A preview without a known card belongs to the card that holds the slot.
    /// </summary>
    internal static FleetWorkPreviewView? FindPreview(FleetBoardInput input, string? machineId, string? laneId, int? taskId)
    {
        if (!string.IsNullOrWhiteSpace(machineId) && !string.IsNullOrWhiteSpace(laneId))
        {
            var match = FindLanePreview(input.Previews, machineId, laneId)
                ?? FindLanePreview(input.Previews, machineId, input.LaneReports.SlotIdOf(machineId, laneId));
            return match is null || taskId is not int card || (match.TaskId ?? HoldingCard(match)) == card ? match : null;

            int? HoldingCard(FleetWorkPreviewView shown) => shown.CardCleared ? null
                : HolderOf(input, machineId, laneId)?.TaskId ?? input.LaneReports.ClaimsOn(machineId, laneId).FirstOrDefault()?.TaskId
                    ?? (MachineOf(input.Machines, machineId) is { } pc && StationLogic.Same(pc.HeartbeatSlot, match.LaneId) ? pc.CurrentCardId : null);
        }
        if (taskId is not int id) return null;
        // Slot ids repeat on every PC, so a worker only gets a preview from its own machine.
        var ofCard = input.Previews.Where(p => p.TaskId == id).ToArray();
        return string.IsNullOrWhiteSpace(laneId)
            ? ofCard.FirstOrDefault(p => string.IsNullOrWhiteSpace(machineId) || FleetSlotId.SameMachine(p.MachineId, machineId)) ?? ofCard.FirstOrDefault()
            : ofCard.FirstOrDefault(p => StationLogic.Same(p.LaneId, laneId));
    }

    private static FleetWorkPreviewView? FindLanePreview(
        IReadOnlyList<FleetWorkPreviewView> previews, string? machineId, string? laneId) =>
        previews.FirstOrDefault(p => FleetSlotId.Same(p.MachineId, p.LaneId, machineId, laneId));

    public static FleetBoardWorkIdentity IdentityOf(
        FleetBoardBot bot, TeamMachine? machine, FleetWorkPreviewView? preview, bool useHeartbeatBranch = true,
        string? reference = null, bool latePreview = false) =>
        ObservedIdentity(bot.LaneId, machine, preview, useHeartbeatBranch, reference, latePreview);

    internal static FleetBoardWorkIdentity ObservedIdentity(string laneId, TeamMachine? machine, FleetWorkPreviewView? preview,
        bool useHeartbeatBranch, string? reference, bool latePreview)
    {
        var heartbeatBranch = useHeartbeatBranch ? BranchHint(machine, laneId) : null;
        (string Source, string? Text)[] reported =
            [("preview", preview?.SummaryText), ("preview", preview?.OwnTail), ("preview", preview?.DiffSummary)];
        (string Source, string? Text)[] inventory = [("inventory", reference)];
        (string Source, string? Text)[] heartbeat = [("heartbeat", useHeartbeatBranch ? machine?.EngineStatus : null), ("heartbeat", heartbeatBranch)];
        // Keep a fresh terminal first. After that, compare the source observations, including
        // delivery order when a heartbeat and the terminal were sampled in the same tick.
        var sources = new[] { reported, inventory, heartbeat }.AsEnumerable();
        if (latePreview && preview is not null && machine is not null)
        {
            var beatAt = machine.SampleAt?.UtcDateTime;
            var beatAfterTie = beatAt == preview.CapturedAt && FleetSlotArrival.IsAfter(beatAt.Value,
                FleetLaneReportSet.SampleArrival(machine), preview.CapturedAt, preview.Arrival);
            sources = new[]
            {
                (Text: reported, At: (DateTime?)preview.CapturedAt, Tie: 1),
                (Text: inventory, At: machine.InventoryAt?.UtcDateTime, Tie: 0),
                (Text: heartbeat, At: beatAt, Tie: beatAfterTie ? 2 : 0)
            }.OrderByDescending(s => s.At).ThenByDescending(s => s.Tie).Select(s => s.Text);
        }
        (string Source, string? Text)[] texts = [.. sources.SelectMany(s => s)
            // Line by line, since the lines tell where a branch name starts.
            .Select(t => (t.Source, t.Text is null ? null : string.Join('\n', FleetText.Repair(t.Text)!.Split('\n').Select(FleetText.StripTags))))];
        int? pull = null;
        string? pullSource = null;
        string? url = null;
        string? branch = null;
        foreach (var (source, text) in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (TryPull(text, out var number, out var foundUrl))
            {
                // Text about another pull request is about other work, so its branch does not belong here either.
                if (pull is int chosen && (chosen != number || url is not null && foundUrl is not null && !StationLogic.Same(url, foundUrl))) continue;
                pull = number;
                pullSource ??= source;
                // Numbers repeat across repositories, so an address counts only from the source that gave the number.
                if (source == pullSource) url ??= foundUrl;
            }
            branch ??= source == "heartbeat" && text == heartbeatBranch ? heartbeatBranch : BranchFrom(text, laneId);
        }
        branch = FleetText.Repair(branch);
        // Several addresses in the source that gave the number do not tell which repository it is in.
        var urls = FleetLaneReportSet.PullUrlsIn(texts.Where(t => t.Source == pullSource).Select(t => t.Text), pull);
        // The inventory lists this very slot, so for a number alone it knows the repository better than a link of the card.
        if (url is null && urls.Length == 0 && (urls = FleetLaneReportSet.PullUrlsIn([reference], pull)) is [var listed]) url = listed;
        if (urls.Length > 1) url = null;

        var title = pull is int pr && !string.IsNullOrWhiteSpace(branch) ? $"PR #{pr} · {branch}"
            : pull is int onlyPr ? $"PR #{onlyPr}"
            : branch;
        return new(pull, url, branch, title) { PullUrls = urls };
    }

    private static string? BranchHint(TeamMachine? machine, string laneId)
    {
        var branch = (machine?.GitBranch ?? machine?.WorktreeBranch)?.Trim();
        if (string.IsNullOrWhiteSpace(branch)) return null;
        if (string.Equals(branch, laneId, StringComparison.OrdinalIgnoreCase)) return null;
        if (machine!.Lanes.Any(l => string.Equals(l.Name, branch, StringComparison.OrdinalIgnoreCase)))
            return null;
        var cleaned = FleetText.StripTags(FleetText.Repair(branch));
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    internal static bool TryPull(string text, out int number, out string? url)
    {
        number = 0;
        url = null;
        var marker = text.IndexOf("/pull/", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            var digits = new string(text[(marker + 6)..].TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out number) && number > 0)
            {
                var start = text.LastIndexOf("http", marker, StringComparison.OrdinalIgnoreCase);
                // Only an address on GitHub is a pull request that a page may link to.
                url = start >= 0 ? FleetLaneReportSet.PullAddressOf(text[start..(marker + 6 + digits.Length)]) : null;
                return true;
            }
        }

        foreach (var token in new[] { "PR #", "PR#", "pr #" })
        {
            var at = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var digits = new string(text[(at + token.Length)..].TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out number) && number > 0)
                return true;
        }

        return false;
    }

    private static string? BranchFrom(string text, string laneId)
    {
        foreach (var raw in text.Split('\n', '\r'))
        {
            var line = raw.Trim();
            if (line.StartsWith("branch ", StringComparison.OrdinalIgnoreCase))
                line = line[7..].Trim();
            else if (line.Contains(" · ", StringComparison.Ordinal))
            {
                var tail = line[(line.IndexOf(" · ", StringComparison.Ordinal) + 3)..].Trim();
                if (LooksLikeBranch(tail, laneId)) return tail;
            }
            if (LooksLikeBranch(line, laneId)) return line;
        }
        return null;
    }

    private static bool LooksLikeBranch(string value, string laneId) =>
        value.Length is > 0 and <= 200
        && !string.Equals(value, laneId, StringComparison.OrdinalIgnoreCase)
        && !value.Contains(' ')
        && value.Contains('/')
        && !value.Contains("://", StringComparison.Ordinal)
        && !value.Contains('<')
        && !value.Contains('>');

    private static FleetBoardLink? PullOf(IReadOnlyList<FleetBoardLink> links)
    {
        var pulls = links.Where(IsPullRequest).ToArray();
        if (pulls.Length == 0) return null;
        var open = pulls.Where(IsOpenPull).ToArray();
        var known = pulls.Where(p => p.State is not "unknown").ToArray();
        var pool = open.Length > 0 ? open : known.Length > 0 ? known : pulls;
        return pool
            .Select((link, index) => (link, index, number: PullNumber(link)))
            .OrderByDescending(p => p.number)
            .ThenByDescending(p => p.index)
            .First().link;
    }

    private static bool IsPullRequest(FleetBoardLink link) =>
        link.Label.StartsWith("PR #", StringComparison.OrdinalIgnoreCase)
        || link.Url.Contains("/pull/", StringComparison.OrdinalIgnoreCase);

    private static int PullNumber(FleetBoardLink link)
    {
        if (link.Label.StartsWith("PR #", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(link.Label[4..], out var labeled))
            return labeled;
        var marker = link.Url.LastIndexOf("/pull/", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return 0;
        var tail = link.Url[(marker + 6)..];
        var digits = new string(tail.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var number) ? number : 0;
    }

    private static string StatusLine(
        TaskItem task, FleetBoardColumn column, FleetTaskLeaseView? lease, FleetBoardLink? pull, bool quiet,
        FleetWorkQueueItemView? queue = null, string? needsYouReason = null)
    {
        if (!string.IsNullOrWhiteSpace(needsYouReason)) return needsYouReason;
        if (task.WorkerBlocked) return "Blocked";
        if (IsOpenPull(pull) && pull?.Checks == "fail") return "QA failed";
        if (quiet) return "Quiet — check this lane";
        if (column == FleetBoardColumn.Queued)
            return queue is null ? "Queued" : $"Queued #{queue.Position}";
        if (column == FleetBoardColumn.Review)
            return pull is null || pull.State == "unknown"
                ? "In review"
                : pull.Checks == "pending" ? $"{pull.Label} · CI running" : $"{pull.Label} · {pull.State}";
        if (column == FleetBoardColumn.Qa) return "QA";
        if (column == FleetBoardColumn.Deploy) return "Awaiting deploy";
        if (column == FleetBoardColumn.Building)
            return lease is null ? "Building" : $"Building on {lease.LaneId}";
        if (column == FleetBoardColumn.Done) return "Done";
        return task.Status.ToString();
    }

    private static string ChipLabel(string? machine, string? engine, string? lane)
    {
        var pc = string.IsNullOrWhiteSpace(machine) ? "Unassigned" : machine;
        var eng = string.IsNullOrWhiteSpace(engine) ? "Bot" : engine;
        if (string.IsNullOrWhiteSpace(lane))
            return string.IsNullOrWhiteSpace(machine) ? "Unassigned" : $"{pc} · {eng}";
        return $"{pc} · {eng} · {lane}";
    }

    private static FleetTaskLeaseView? LeaseForLane(FleetBoardInput input, TeamMachine machine, string laneId) =>
        input.Leases.FirstOrDefault(l =>
            FleetSlotId.Same(l.MachineId, l.LaneId, machine.Key, laneId) && IsActiveLease(l, input.UtcNow));

    private static string ResolveEngine(
        string? laneId,
        TeamMachine? machine,
        FleetTaskLeaseView? lease = null,
        TaskItem? task = null,
        bool heartbeatMatched = false)
    {
        if (EngineFromLane(laneId) is string fromLane) return fromLane;
        if (EngineFromText(lease?.Provider) is string fromLease) return fromLease;
        if (EngineFromText(HeartbeatActivity(machine, laneId ?? "", heartbeatMatched)) is string fromBeat) return fromBeat;
        if (EngineFromProcess(machine, laneId) is string fromProcess) return fromProcess;
        if (EngineOf(task, null) is string fromTask) return fromTask;
        return "Bot";
    }

    private static string? EngineOf(TaskItem? task, FleetTaskLeaseView? lease)
    {
        if (EngineFromText(lease?.Provider) is string provider) return provider;
        foreach (var value in new[] { task?.Assignee, task?.ClaimedBy, task?.PreferredCli })
        {
            if (EngineFromText(value) is string engine) return engine;
        }
        return null;
    }

    private static string? EngineFromProcess(TeamMachine? machine, string? laneId)
    {
        if (machine is null || string.IsNullOrWhiteSpace(laneId)) return null;
        var claude = machine.ClaudeRuns ?? 0;
        var codex = machine.CodexRuns ?? 0;
        for (var i = 0; i < claude + codex; i++)
        {
            var engine = i < claude ? "Claude" : "Codex";
            if (string.Equals($"{engine.ToLowerInvariant()}-{i + 1}", laneId, StringComparison.OrdinalIgnoreCase))
                return engine;
        }
        if (claude > 0 && codex == 0) return "Claude";
        if (codex > 0 && claude == 0) return "Codex";
        return null;
    }

    private static string? EngineFromText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Contains("Claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (value.Contains("Codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
        if (value.Contains("Grok", StringComparison.OrdinalIgnoreCase)) return "Grok";
        if (value.Contains("agy", StringComparison.OrdinalIgnoreCase)) return "agy";
        return null;
    }

    public static string? MachineNameFrom(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var separator = text.IndexOf(" · ", StringComparison.Ordinal);
        if (separator > 0) text = text[..separator].Trim();
        return text.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) && text.Length > 3 ? text[3..] : text;
    }

    internal static string LaneFrom(TaskItem task) => FleetSlotAssignment.SlotFrom(task)?.Lane ?? "";

    private static string? EngineFromLane(string? laneName)
    {
        if (string.IsNullOrWhiteSpace(laneName)) return null;
        if (laneName.Contains("claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (laneName.Contains("codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
        if (laneName.Contains("grok", StringComparison.OrdinalIgnoreCase)) return "Grok";
        if (laneName.Contains("agy", StringComparison.OrdinalIgnoreCase)) return "agy";
        return null;
    }

    private static string GoalOf(Project project)
    {
        var text = FirstSentence(PlainGoal(project.Description)) ?? FirstSentence(PlainGoal(project.Goals));
        return string.IsNullOrWhiteSpace(text) ? "No project goal written yet." : text;
    }

    private static string? PlainGoal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var withoutComments = Regex.Replace(text, @"<!--[\s\S]*?(?:-->|$)", " ");
        var plain = FleetBotText.ToPlain(withoutComments);
        return string.IsNullOrWhiteSpace(plain) ? null : plain;
    }

    private static IReadOnlyList<FleetBoardMemoryNote> MemoryOf(IReadOnlyList<FleetMemoryNoteView> memory) =>
        memory
            .Select(n => new FleetBoardMemoryNote(
                n.Id,
                n.Title ?? "",
                n.Content ?? "",
                FirstSentence(n.Title) ?? FirstSentence(n.Content) ?? "Memory note"))
            .ToArray();

    private static string? MatchHeartbeatLane(
        TeamMachine machine, IReadOnlyList<FleetBoardTile> tiles, IReadOnlyList<FleetBoardBot> bots)
    {
        if (machine.CurrentCardId is not int cardId) return null;
        if (bots.Any(b => b.TaskId == cardId && FleetSlotId.SameMachine(b.MachineId, machine.Key)))
            return null;

        if (!string.IsNullOrWhiteSpace(machine.WorktreeBranch))
        {
            var branch = machine.WorktreeBranch;
            if (machine.Lanes.Any(l => string.Equals(l.Name, branch, StringComparison.OrdinalIgnoreCase)))
                return machine.Lanes.First(l => string.Equals(l.Name, branch, StringComparison.OrdinalIgnoreCase)).Name;
            if (!FleetLaneReportSet.IsBranchName(machine, branch))
                return branch;
        }

        var tile = tiles.FirstOrDefault(t => t.TaskId == cardId);
        if (!string.IsNullOrWhiteSpace(tile?.LaneId)
            && machine.Lanes.Any(l => string.Equals(l.Name, tile!.LaneId, StringComparison.OrdinalIgnoreCase)))
            return machine.Lanes.First(l => string.Equals(l.Name, tile!.LaneId, StringComparison.OrdinalIgnoreCase)).Name;

        if (!string.IsNullOrWhiteSpace(tile?.Engine))
        {
            var engineLanes = machine.Lanes
                .Where(l => LaneMatchesEngine(l.Name, tile!.Engine!))
                .ToArray();
            var engineLane = engineLanes.FirstOrDefault(l => LaneIsRunning(l.State))
                ?? engineLanes.FirstOrDefault();
            if (engineLane != null) return engineLane.Name;
        }

        // A heartbeat that names no lane is about the only one there is.
        return bots.Any(b => FleetSlotId.SameMachine(b.MachineId, machine.Key)) ? null : FleetLaneReportSet.BeatLane(machine);
    }

    private static bool LaneMatchesEngine(string laneName, string engine)
    {
        if (string.Equals(laneName, engine, StringComparison.OrdinalIgnoreCase)) return true;
        return laneName.Contains(engine, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim().Replace('\n', ' ').Replace('\r', ' ');
        var stop = trimmed.IndexOfAny(['.', '!', '?']);
        var sentence = stop >= 0 ? trimmed[..(stop + 1)] : trimmed;
        return sentence.Length > 180 ? sentence[..180].TrimEnd() + "…" : sentence;
    }

    private static double? RamUsed(TeamMachine machine)
    {
        if (machine.RamGb is not > 0 || machine.FreeGb is null) return null;
        var used = (machine.RamGb.Value - machine.FreeGb.Value) / machine.RamGb.Value * 100d;
        return Math.Clamp(used, 0, 100);
    }

    private static double? DiskUsed(TeamMachine machine)
    {
        if (machine.DiskGb is null) return null;
        // Heartbeats report free disk; without a total we show remaining headroom inverted against 100 GiB.
        var free = Math.Max(0, machine.DiskGb.Value);
        return Math.Clamp(100d - Math.Min(free, 100d), 0, 100);
    }
}

public sealed record FleetBoardWorkIdentity(int? PullNumber, string? PullUrl, string? Branch, string? Title)
{
    /// <summary>Every address given for the number. Several leave <see cref="PullUrl"/> empty.</summary>
    public IReadOnlyList<string> PullUrls { get; init; } = [];
}
