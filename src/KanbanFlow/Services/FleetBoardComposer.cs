using KanbanFlow.Models;

namespace KanbanFlow.Services;

public enum FleetBoardColumn
{
    Ready,
    Building,
    Checking,
    NeedsYou,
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
        "No live preview yet";
}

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
    FleetBoardPreview Preview);

public sealed record FleetBoardColumnView(
    FleetBoardColumn Column,
    string Title,
    IReadOnlyList<FleetBoardTile> Tiles,
    int HiddenCount);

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
    int? TaskId,
    FleetBoardPreview Preview);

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
    IReadOnlyList<FleetBoardBot> Bots);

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

public sealed record FleetBoardModel(
    string Title,
    string Goal,
    IReadOnlyList<string> MemoryLines,
    IReadOnlyList<FleetBoardColumnView> Columns,
    FleetBoardOrg Org,
    IReadOnlyList<FleetBoardSidebarRow> WorkingHere,
    IReadOnlyList<FleetBoardBot> LiveStrip,
    int WorkingCount,
    int NeedsYouCount,
    int AgentCount);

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
    string OwnerName = "Joel");

/// <summary>Maps Fleet leases, card state and work previews onto the Rooms-style board.</summary>
public static class FleetBoardComposer
{
    public const int ReadyCap = 12;
    public const int DoneCap = 12;
    public static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DoneWindow = TimeSpan.FromHours(24);

    public static FleetBoardModel Build(FleetBoardInput input)
    {
        var tiles = BuildTiles(input);
        var columns = BuildColumns(tiles);
        var bots = BuildBots(input, tiles);
        var org = BuildOrg(input, bots);
        var workingHere = bots
            .Where(b => b.Online)
            .Select(b => new FleetBoardSidebarRow(
                b.Key, b.Engine, b.EngineColor, $"{b.MachineName} · {b.LaneId}",
                b.StatusLine, b.StartedAt, b.Quiet))
            .ToArray();
        var working = tiles.Count(t => t.Column is FleetBoardColumn.Building or FleetBoardColumn.Checking);
        var needsYou = columns.First(c => c.Column == FleetBoardColumn.NeedsYou).Tiles.Count
            + columns.First(c => c.Column == FleetBoardColumn.NeedsYou).HiddenCount;
        var agents = Math.Max(bots.Count, workingHere.Length);
        var title = $"{input.Project.Name} · Factory · {agents} agent{(agents == 1 ? "" : "s")}";
        return new(
            title,
            GoalOf(input.Project),
            MemoryOf(input.Memory),
            columns,
            org,
            workingHere,
            bots.Where(b => b.Online).ToArray(),
            working,
            needsYou,
            agents);
    }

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
            return new("text", null, null, null,
                taskId is int missingId ? $"Working on #{missingId}" : title, null);
        }

        string? image = null;
        if (preview.HasImage)
        {
            var captured = DateTime.SpecifyKind(preview.CapturedAt, DateTimeKind.Utc);
            image = "/api/fleet/work-preview/" + EncodePreviewKey(preview.Key) + "?v=" +
                    new DateTimeOffset(captured).ToUnixTimeMilliseconds();
        }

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

        return new(kind, image, preview.TerminalTail, preview.DiffSummary,
            preview.SummaryText ?? (taskId is int previewTaskId ? $"Working on #{previewTaskId}" : title),
            preview.CapturedAt);
    }

    public static FleetBoardColumn MapColumn(
        TaskItem task,
        FleetTaskLeaseView? lease,
        IReadOnlyList<FleetBoardLink> links,
        TeamMachine? machine,
        DateTime utcNow,
        IReadOnlyDictionary<int, TaskReadinessResult>? readiness)
    {
        if (task.Status == WorkStatus.Done)
            return FleetBoardColumn.Done;

        var pull = PullOf(links);
        var failed = pull?.Checks == "fail";
        var pending = pull?.Checks == "pending";
        var passed = pull?.Checks == "pass";
        var openPr = pull is { State: "open" or "draft" or "unknown" };
        var quiet = IsQuiet(task, lease, machine, utcNow);
        var reserved = IsReservedWithoutLease(task, lease);

        var needsApproval = readiness != null
            && readiness.TryGetValue(task.Id, out var ready)
            && ready.NeedsApproval;
        if (task.WorkerBlocked || failed || quiet || reserved || needsApproval)
            return FleetBoardColumn.NeedsYou;

        if (task.Status == WorkStatus.Review)
            return passed ? FleetBoardColumn.NeedsYou : FleetBoardColumn.Checking;

        if (openPr || pending)
            return passed ? FleetBoardColumn.NeedsYou : FleetBoardColumn.Checking;

        if (lease != null && task.Status is WorkStatus.Todo or WorkStatus.Backlog or WorkStatus.InProgress)
            return FleetBoardColumn.Building;

        if (task.Status == WorkStatus.InProgress)
            return FleetBoardColumn.NeedsYou;

        if (IsNextUp(task, lease))
            return FleetBoardColumn.Ready;

        return FleetBoardColumn.Ready;
    }

    private static List<FleetBoardTile> BuildTiles(FleetBoardInput input)
    {
        var tiles = new List<FleetBoardTile>();
        var leaseByTask = input.Leases
            .GroupBy(l => l.TaskId)
            .ToDictionary(g => g.Key, g => g.First());
        var machines = input.Machines.Where(m => !m.IsVm).ToArray();

        foreach (var task in input.Tasks)
        {
            leaseByTask.TryGetValue(task.Id, out var lease);
            var links = input.Links.GetValueOrDefault(task.Id) ?? [];
            var machine = MachineFor(task, lease, machines);
            var column = MapColumn(task, lease, links, machine, input.UtcNow, input.Readiness);
            if (column == FleetBoardColumn.Done && !IsRecentDone(task, input.UtcNow))
                continue;
            if (column == FleetBoardColumn.Ready && !IsNextUp(task, lease))
                continue;

            var engine = EngineOf(task, lease);
            var lane = lease?.LaneId ?? LaneFrom(task);
            var machineName = machine?.Name ?? MachineNameFrom(task.Assignee) ?? MachineNameFrom(task.ClaimedBy);
            var preview = FindPreview(input.Previews, lease?.MachineId ?? machine?.Key, lane, task.Id);
            var quiet = IsQuiet(task, lease, machine, input.UtcNow) || IsReservedWithoutLease(task, lease);
            var pull = PullOf(links);
            tiles.Add(new(
                TileKey(task.Id),
                task.Id,
                task.Name,
                StatusLine(task, column, lease, pull, quiet),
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
                PreviewFallback(preview, task.Id, task.Name)));
        }

        return tiles;
    }

    private static IReadOnlyList<FleetBoardColumnView> BuildColumns(IReadOnlyList<FleetBoardTile> tiles)
    {
        FleetBoardColumnView Column(FleetBoardColumn column, string title, int? cap)
        {
            var list = tiles.Where(t => t.Column == column)
                .OrderByDescending(t => t.Quiet)
                .ThenBy(t => t.TaskId)
                .ToList();
            var hidden = 0;
            if (cap is int limit && list.Count > limit)
            {
                hidden = list.Count - limit;
                list = list.Take(limit).ToList();
            }
            return new(column, title, list, hidden);
        }

        return
        [
            Column(FleetBoardColumn.Ready, "Ready", ReadyCap),
            Column(FleetBoardColumn.Building, "Building", null),
            Column(FleetBoardColumn.Checking, "Checking", null),
            Column(FleetBoardColumn.NeedsYou, "Needs you", null),
            Column(FleetBoardColumn.Done, "Done", DoneCap)
        ];
    }

    private static List<FleetBoardBot> BuildBots(FleetBoardInput input, IReadOnlyList<FleetBoardTile> tiles)
    {
        var bots = new List<FleetBoardBot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lease in input.Leases)
        {
            var machine = input.Machines.FirstOrDefault(m =>
                StationLogic.Same(m.Key, lease.MachineId) || StationLogic.Same(m.Name, MachineNameFrom(lease.MachineId)));
            var task = input.Tasks.FirstOrDefault(t => t.Id == lease.TaskId);
            var tile = tiles.FirstOrDefault(t => t.TaskId == lease.TaskId);
            var engine = lease.Provider ?? EngineOf(task, lease) ?? "Codex";
            var key = lease.MachineId + "/" + lease.LaneId;
            seen.Add(key);
            var preview = FindPreview(input.Previews, lease.MachineId, lease.LaneId, lease.TaskId);
            var online = machine != null && StationLogic.Ready(machine);
            var quiet = tile?.Quiet == true || IsQuiet(task, lease, machine, input.UtcNow);
            bots.Add(new(
                key, lease.MachineId, machine?.Name ?? MachineNameFrom(lease.MachineId) ?? lease.MachineId,
                lease.LaneId, engine, EngineColor(engine),
                tile?.StatusLine ?? (task != null ? $"Working on #{task.Id}" : "Working"),
                lease.AcquiredAt, quiet, online, lease.TaskId,
                PreviewFallback(preview, lease.TaskId, task?.Name ?? lease.LaneId)));
        }

        foreach (var machine in input.Machines.Where(m => !m.IsVm && StationLogic.Ready(m)))
        {
            foreach (var lane in machine.Lanes)
            {
                var key = machine.Key + "/" + lane.Name;
                if (!seen.Add(key)) continue;
                var preview = FindPreview(input.Previews, machine.Key, lane.Name, machine.CurrentCardId);
                bots.Add(new(
                    key, machine.Key, machine.Name, lane.Name, "Codex", "codex",
                    string.IsNullOrWhiteSpace(lane.State) ? "Working" : lane.State,
                    machine.SampleAt?.UtcDateTime, false, true, machine.CurrentCardId,
                    PreviewFallback(preview, machine.CurrentCardId, lane.Name)));
            }

            var claude = machine.ClaudeRuns ?? 0;
            var codex = machine.CodexRuns ?? 0;
            var existing = bots.Count(b => StationLogic.Same(b.MachineId, machine.Key));
            for (var i = existing; i < claude + codex; i++)
            {
                var engine = i < claude ? "Claude" : "Codex";
                var lane = $"{engine.ToLowerInvariant()}-{i + 1}";
                var key = machine.Key + "/" + lane;
                if (!seen.Add(key)) continue;
                var preview = FindPreview(input.Previews, machine.Key, lane, machine.CurrentCardId);
                bots.Add(new(
                    key, machine.Key, machine.Name, lane, engine, EngineColor(engine),
                    $"{engine} running", machine.SampleAt?.UtcDateTime, false, true,
                    machine.CurrentCardId,
                    PreviewFallback(preview, machine.CurrentCardId, lane)));
            }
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
                var machineBots = bots.Where(b => StationLogic.Same(b.MachineId, machine.Key)
                    || StationLogic.Same(b.MachineName, machine.Name)).ToArray();
                var working = machineBots.Count(b => b.Online && !b.Quiet);
                var slots = Math.Max(machineBots.Length, (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0));
                return new FleetBoardPc(
                    machine.Key, machine.Name, online, Collapsed: !online,
                    machine.CpuPercent, RamUsed(machine), DiskUsed(machine),
                    working, Math.Max(slots, working),
                    online ? machineBots : []);
            })
            .ToArray();
        return new(input.OwnerName, computers);
    }

    private static bool IsNextUp(TaskItem task, FleetTaskLeaseView? lease) =>
        task.Status is WorkStatus.Todo or WorkStatus.Backlog
        && string.IsNullOrWhiteSpace(task.ClaimedBy)
        && !task.WorkerBlocked
        && lease is null;

    private static bool IsRecentDone(TaskItem task, DateTime utcNow)
    {
        var at = task.CompletedAt ?? task.UpdatedAt;
        return utcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc) <= DoneWindow;
    }

    private static bool IsReservedWithoutLease(TaskItem task, FleetTaskLeaseView? lease) =>
        task.Status is not WorkStatus.Done
        && lease is null
        && (!string.IsNullOrWhiteSpace(task.ClaimedBy) || !string.IsNullOrWhiteSpace(task.Assignee))
        && task.Status is WorkStatus.Todo or WorkStatus.Backlog or WorkStatus.InProgress;

    private static bool IsQuiet(TaskItem? task, FleetTaskLeaseView? lease, TeamMachine? machine, DateTime utcNow)
    {
        if (task?.Status != WorkStatus.InProgress && lease is null) return false;
        if (lease != null)
        {
            if (DateTime.SpecifyKind(lease.ExpiresAt, DateTimeKind.Utc) <= utcNow) return true;
            if (utcNow - DateTime.SpecifyKind(lease.HeartbeatAt, DateTimeKind.Utc) > QuietAfter) return true;
        }
        if (machine?.RateLimited == true) return true;
        return false;
    }

    private static TeamMachine? MachineFor(TaskItem task, FleetTaskLeaseView? lease, IReadOnlyList<TeamMachine> machines)
    {
        if (lease != null)
        {
            var byLease = machines.FirstOrDefault(m =>
                StationLogic.Same(m.Key, lease.MachineId) || StationLogic.Same(m.Name, MachineNameFrom(lease.MachineId)));
            if (byLease != null) return byLease;
        }
        var name = MachineNameFrom(task.Assignee) ?? MachineNameFrom(task.ClaimedBy);
        return name is null ? null : machines.FirstOrDefault(m => StationLogic.Same(m.Name, name) || StationLogic.Same(m.Key, name));
    }

    private static FleetWorkPreviewView? FindPreview(
        IReadOnlyList<FleetWorkPreviewView> previews, string? machineId, string? laneId, int? taskId)
    {
        if (!string.IsNullOrWhiteSpace(machineId) && !string.IsNullOrWhiteSpace(laneId))
        {
            var match = previews.FirstOrDefault(p =>
                string.Equals(p.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.LaneId, laneId, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return taskId is int id ? previews.FirstOrDefault(p => p.TaskId == id) : null;
    }

    private static FleetBoardLink? PullOf(IReadOnlyList<FleetBoardLink> links) =>
        links.FirstOrDefault(l => l.Label.StartsWith("PR #", StringComparison.OrdinalIgnoreCase)
            || l.Url.Contains("/pull/", StringComparison.OrdinalIgnoreCase));

    private static string StatusLine(
        TaskItem task, FleetBoardColumn column, FleetTaskLeaseView? lease, FleetBoardLink? pull, bool quiet)
    {
        if (task.WorkerBlocked) return "Blocked — needs you";
        if (pull?.Checks == "fail") return "Checks failed";
        if (quiet) return "Quiet — check this lane";
        if (column == FleetBoardColumn.NeedsYou && task.Status == WorkStatus.Review)
            return pull is null ? "Waiting for review" : $"{pull.Label} needs you";
        if (column == FleetBoardColumn.Checking)
            return pull is null ? "In review" : pull.Checks == "pending" ? $"{pull.Label} · CI running" : $"{pull.Label} · {pull.State}";
        if (column == FleetBoardColumn.Building)
            return lease is null ? "Building" : $"Building on {lease.LaneId}";
        if (column == FleetBoardColumn.Done) return "Merged or closed";
        if (column == FleetBoardColumn.Ready) return "Next up";
        return task.Status.ToString();
    }

    private static string ChipLabel(string? machine, string? engine, string? lane)
    {
        var pc = string.IsNullOrWhiteSpace(machine) ? "Unassigned" : machine;
        var eng = string.IsNullOrWhiteSpace(engine) ? "Bot" : engine;
        var laneName = string.IsNullOrWhiteSpace(lane) ? "lane" : lane;
        return $"{pc} · {eng} · {laneName}";
    }

    private static string? EngineOf(TaskItem? task, FleetTaskLeaseView? lease)
    {
        if (!string.IsNullOrWhiteSpace(lease?.Provider)) return lease!.Provider;
        foreach (var value in new[] { task?.Assignee, task?.ClaimedBy, task?.PreferredCli })
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.Contains("Claude", StringComparison.OrdinalIgnoreCase)) return "Claude";
            if (value.Contains("Codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
            if (value.Contains("Grok", StringComparison.OrdinalIgnoreCase)) return "Grok";
            if (value.Contains("agy", StringComparison.OrdinalIgnoreCase)) return "agy";
        }
        return lease is null ? null : "Codex";
    }

    private static string EncodePreviewKey(string key) =>
        string.Join("/", key.Split('/').Select(Uri.EscapeDataString));

    public static string? MachineNameFrom(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) && text.Length > 3)
            return text[3..];
        var separator = text.IndexOf(" · ", StringComparison.Ordinal);
        return separator > 0 ? text[..separator] : text;
    }

    private static string LaneFrom(TaskItem task)
    {
        foreach (var value in new[] { task.Assignee, task.ClaimedBy })
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var separator = value.LastIndexOf(" · ", StringComparison.Ordinal);
            if (separator >= 0 && separator + 3 < value.Length)
                return value[(separator + 3)..];
        }
        return "reserved";
    }

    private static string GoalOf(Project project)
    {
        var text = FirstSentence(project.Description) ?? FirstSentence(project.Goals);
        return string.IsNullOrWhiteSpace(text) ? "No project goal written yet." : text;
    }

    private static IReadOnlyList<string> MemoryOf(IReadOnlyList<FleetMemoryNoteView> memory)
    {
        var lines = memory
            .Select(n => FirstSentence(n.Title) ?? FirstSentence(n.Content))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(4)
            .Cast<string>()
            .ToArray();
        return lines.Length == 0 ? ["No shared memory notes yet."] : lines;
    }

    private static string? FirstSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim().Replace('\n', ' ');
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
