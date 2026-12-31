using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

public sealed record FleetLane(string Name, string State, string? Reference = null);
/// <summary>The card one lane had when it last sent a heartbeat under this name. A lane that has only stopped gives no card.</summary>
public sealed record FleetSlotBeat(string LaneName, int? CardId, DateTime At)
{
    /// <summary>When it reached the hub, when the store knows. It tells the order of what has the same time.</summary>
    public FleetSlotArrival? Arrival { get; init; }

    /// <summary>
    /// True when the heartbeat itself named no lane, or only a Git branch. <see cref="LaneName"/> is then the slot that the
    /// store found it to be about, or empty.
    /// </summary>
    public bool IsUnnamed { get; init; }

    /// <summary>The stored event identifies its physical slot directly.</summary>
    public bool HasPhysicalSlot { get; init; }

    /// <summary>The lane's heartbeats before this one, oldest first. They show that a card came back after other work.</summary>
    public IReadOnlyList<FleetSlotBeat> Earlier { get; init; } = [];

    /// <summary>Every time that the lane said it stopped, oldest first. Work after one of these is another run.</summary>
    public IReadOnlyList<FleetSlotStop> Stops { get; init; } = [];

    /// <summary>The lane's last stop, when that came after this heartbeat. It still had the card at its time, but it is no worker now.</summary>
    public FleetSlotStop? LastStop => Stops.Count > 0 && Stops[^1] is var stop && stop.At >= At
        && !FleetSlotArrival.IsAfter(At, Arrival, stop.At, stop.Arrival) ? stop : null;
    public bool Stopped => LastStop is not null;
}

/// <summary>One time that a lane said it stopped.</summary>
public readonly record struct FleetSlotStop(DateTime At, FleetSlotArrival? Arrival = null);

public sealed record TeamMachine(string Name, bool? Reachable)
{
    public bool IsVm { get; init; }
    public string Key => (IsVm ? "vm:" : "pc:") + Name;
    public string? Power { get; init; }
    public int? Cores { get; init; }
    public int? Threads { get; init; }
    public double? RamGb { get; init; }
    public double? FreeGb { get; init; }
    public double? DiskGb { get; init; }
    public double? ProbeSeconds { get; init; }
    public int? CodexRuns { get; init; }
    public int? ClaudeRuns { get; init; }
    public int? Roster { get; init; }
    public DateTimeOffset? SampleAt { get; init; }

    /// <summary>When <see cref="Lanes"/> were observed. A later heartbeat moves <see cref="SampleAt"/> but not this.</summary>
    [JsonIgnore]
    public DateTimeOffset? InventoryAt { get => field ?? SampleAt; init; }

    /// <summary>The last heartbeat of each lane on this PC. Its other heartbeat fields hold only the newest of these.</summary>
    [JsonIgnore]
    public IReadOnlyList<FleetSlotBeat> SlotBeats { get; init; } = [];

    /// <summary>True when the PC has gone quiet. <see cref="SlotBeats"/> then only tell what its slots worked on, and show no worker.</summary>
    [JsonIgnore]
    public bool SlotBeatsExpired { get; init; }

    /// <summary>The slot that the heartbeat fields are about, as settled from all of the PC's lanes. Set only on a board's input.</summary>
    [JsonIgnore]
    public string? HeartbeatSlot { get; init; }

    /// <summary>
    /// The slot that the heartbeat's sender gave as such. Where it is set, <see cref="FleetLaneReportSet.Named"/> puts it in
    /// <see cref="WorktreeBranch"/> for the views, which read a lane there, and keeps the branch in <see cref="GitBranch"/>.
    /// </summary>
    [JsonIgnore]
    public string? LaneSent { get; init; }
    [JsonIgnore]
    public string? GitBranch { get; init; }

    /// <summary>The Git branches that this PC's lanes report. A heartbeat that names one of these names no lane.</summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> ReportedBranches { get; init; } = [];
    public IReadOnlyList<FleetLane> Lanes { get; init; } = [];
    public IReadOnlyList<FleetLane> Scheduled { get; init; } = [];
    public double? CpuPercent { get; init; }
    public int? CurrentCardId { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? EngineStatus { get; init; }
    public bool FromHeartbeat { get; init; }
    public bool RateLimited { get; init; }
    public bool DiskLow { get; init; }
}
public sealed record TeamEvent(
    string Id, int? TaskId, DateTimeOffset At, string Kind, string Stage, string? State = null,
    string? Pc = null, string? From = null, string? To = null, string? Model = null,
    string? Revision = null, string? Receipt = null, int? ExitCode = null);
public sealed record TeamTicketInfo(
    int TaskId, string? GsdTask = null, string? Worker = null, string? Reviewer = null, string? Pc = null,
    string? Stage = null, string? State = null, DateTimeOffset? TurnAt = null, bool Recent = false,
    string? Revision = null)
{
    public bool Held { get; init; }
    public string? ObservedModel { get; init; }
}
public sealed record FleetInventory(DateTimeOffset At, bool Ok, IReadOnlyList<TeamMachine> Machines);

public sealed record TeamSnapshot(
    int ProjectId, DateTimeOffset At, bool BoardOk, bool RunOk, string? PlanId, string? RunStatus,
    int? Attempt, IReadOnlyDictionary<int, TeamTicketInfo> Tickets, IReadOnlyList<TeamMachine> Machines,
    IReadOnlyList<TeamEvent> Events)
{
    // The board, its activity endpoint and the GSD journal can fail independently.
    public bool BoardEventsOk { get; init; }
    public string? PlanIssue { get; init; }
    public DateTimeOffset? ProjectedAt { get; init; }
    public DateTimeOffset? BoardAt { get; init; }
    public bool? Staged { get; init; }
    public int? Pending { get; init; }
    public bool PartialBoard { get; init; }
    public DateTimeOffset? ManualCheckAt { get; init; }
    public bool VmReadFailed { get; init; }
    public string? VmWarning { get; init; }
    public IReadOnlyList<string> Attention { get; init; } = [];
    // Retain only event identifiers for the brief time they could still pulse.
    internal IReadOnlyDictionary<string, DateTimeOffset>? RecentlySeen { get; init; }

    public static TeamSnapshot Empty(int projectId) => new(projectId, DateTimeOffset.UtcNow,
        false, false, null, null, null, new Dictionary<int, TeamTicketInfo>(), [], []);
}

/// <summary>Reads two private Fleet feeds and can request a new collector cycle. All destinations are fixed.</summary>
public static class TeamMapFeed
{
    private const int MaxCards = 500;
    private const int BoardLimit = 2 * 1024 * 1024;
    private const int InventoryLimit = 16 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    })
    {
        BaseAddress = new Uri("http://127.0.0.1:8787/"),
        Timeout = TimeSpan.FromSeconds(4),
        MaxResponseContentBufferSize = InventoryLimit
    };

    // This endpoint queues an inventory sweep. Only a changed manualCheckAt confirms a new result.
    public static async Task<int> RequestCheckAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "refresh");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            return response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.TooManyRequests
                ? (int)response.StatusCode : 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return 0; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { return 0; }
    }

    public static async Task<TeamSnapshot> ReadAsync(int projectId, CancellationToken ct)
    {
        if (projectId <= 0) return TeamSnapshot.Empty(projectId);
        var board = ReadJsonAsync($"api/gsd?project={projectId}", BoardLimit, ct);
        var inventory = ReadJsonAsync("fleet.json", InventoryLimit, ct);
        var results = await Task.WhenAll(board, inventory).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Parse(projectId, results[0], results[1], DateTimeOffset.UtcNow);
    }

    public static async Task<FleetInventory> ReadInventoryAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var json = await ReadJsonAsync("fleet.json", InventoryLimit, ct).ConfigureAwait(false);
        return ParseInventory(json, now);
    }

    public static FleetInventory ParseInventory(string? json, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > InventoryLimit)
            return new(now, false, []);
        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new(now, false, []);
            var empty = TeamSnapshot.Empty(1) with { At = now };
            var parsed = Inventory(doc.RootElement, empty);
            return new(parsed.At, true, parsed.Machines);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new(now, false, []);
        }
    }

    private static async Task<string?> ReadJsonAsync(string path, int limit, CancellationToken ct)
    {
        try
        {
            using var response = await Client.GetAsync(path, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return null;
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { return null; }
    }

    // Isolate collector failures from board failures. No raw document leaves this class.
    public static TeamSnapshot Parse(int projectId, string? boardJson, string? inventoryJson, DateTimeOffset now)
    {
        var empty = TeamSnapshot.Empty(projectId) with { At = now };
        if (projectId <= 0) return empty;
        var snapshot = Decode(inventoryJson, InventoryLimit, doc => Inventory(doc, empty), empty);
        return Decode(boardJson, BoardLimit, doc => Project(doc, snapshot), snapshot);
    }

    private static T Decode<T>(string? json, int limit, Func<JsonElement, T> parse, T fallback)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > limit) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions { AllowDuplicateProperties = false });
            return parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return fallback; }
    }

    private static DateTimeOffset? Stamp(JsonElement row, string key) =>
        Get(row, key) is { ValueKind: JsonValueKind.String } value &&
        value.TryGetDateTimeOffset(out var at) ? at : null;

    private static TeamSnapshot Inventory(JsonElement doc, TeamSnapshot empty)
    {
        var at = Stamp(doc, "generated");
        var fresh = Fresh(at, empty.At, 180);
        var manual = Stamp(Get(doc, "summary"), "manualCheckAt");
        var machines = new Dictionary<string, TeamMachine>(StringComparer.OrdinalIgnoreCase);
        foreach (var vm in new[] { false, true })
        foreach (var row in Rows(doc, vm ? "vms" : "pcs", 512))
        {
            var name = Label(row, "name");
            if (name is null) continue;
            var unknown = new TeamMachine(name, null) { IsVm = vm };
            if (machines.TryGetValue(unknown.Key, out var existing))
            {
                // An ambiguous identity has no trusted hardware or activity, even if one row is healthy.
                machines[unknown.Key] = unknown with { Name = existing.Name };
                continue;
            }
            machines[unknown.Key] = !fresh ? unknown : vm ? Vm(unknown, row, at) : Pc(unknown, row, at);
        }
        return empty with
        {
            Machines = machines.Values.ToArray(),
            VmReadFailed = fresh && Rows(doc, "errors", 128).Any(e =>
                e.ValueKind == JsonValueKind.String && e.GetString()!.StartsWith("VMs:", StringComparison.Ordinal)),
            ManualCheckAt = fresh && manual <= at ? manual : null
        };
    }

    private static int? Count(JsonElement row, string key, int min = 0) =>
        Number(row, key) is int n && n >= min && n <= 65536 ? n : null;

    private static double? Measure(JsonElement row, string key, double max = 1048576) =>
        Get(row, key) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var n)
            && n >= 0 && n <= max ? n : null;

    private static TeamMachine Pc(TeamMachine machine, JsonElement row, DateTimeOffset? at)
    {
        var reach = Get(row, "reachable");
        if (reach.ValueKind == JsonValueKind.False) return machine with { Reachable = false, SampleAt = at };
        if (reach.ValueKind != JsonValueKind.True) return machine;

        var specs = Get(row, "specs");
        var ram = Measure(specs, "ramGB");
        var free = Measure(row, "freeMemGB");
        return machine with
        {
            Reachable = true, SampleAt = at,
            Cores = Count(specs, "cores", 1), Threads = Count(specs, "threads", 1),
            RamGb = ram > 0 ? ram : null, FreeGb = free > ram ? null : free,
            DiskGb = Measure(row, "diskFreeGB"), ProbeSeconds = Measure(row, "probeSec", 300),
            CodexRuns = Count(row, "codexRuns"), ClaudeRuns = Count(row, "claudeRuns"),
            Roster = Count(row, "rosterCount"),
            Lanes = Lanes(row, false), Scheduled = ScheduledTasks(row)
        };
    }

    private static IReadOnlyList<FleetLane> ScheduledTasks(JsonElement row)
    {
        var tasks = new List<FleetLane>();
        foreach (var task in Rows(row, "tasks", 128))
        {
            if (Label(task, "name") is not string name ||
                Text(task, "state") is not ("Disabled" or "Ready" or "Running" or "Queued")) continue;
            // Match Fleet's taskFailed() without copying scheduler paths, command lines or errors.
            var code = Text(task, "result");
            var status = Text(task, "state") switch
            {
                "Disabled" => "disabled",
                _ when Yes(task, "late") => "late",
                _ when !string.IsNullOrEmpty(code) && code is not ("0x0" or "0x41301" or "0x41303" or "0x41325") => "failed",
                "Running" => "running",
                "Queued" => "queued",
                _ => "ready"
            };
            tasks.Add(new(name, status));
        }
        return tasks;
    }

    private static TeamMachine Vm(TeamMachine machine, JsonElement row, DateTimeOffset? at)
    {
        var power = Text(row, "power")?.ToLowerInvariant();
        if (power is not ("running" or "starting" or "stopping" or "stopped" or "deallocating"
            or "deallocated" or "hibernated" or "hibernating")) power = null;
        var ram = Measure(row, "memGB");
        return machine with
        {
            // Azure reports power and allocated resources, not a worker connection or free RAM.
            Power = power, SampleAt = at, Threads = Count(row, "vcpus", 1),
            RamGb = ram > 0 ? ram : null,
            Lanes = power == "running" ? Lanes(row, true) : []
        };
    }

    private static string? Digits(JsonElement row, string key) =>
        Number(row, key) is > 0 and int n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : Pattern(row, key, @"\A[1-9][0-9]{0,8}\z");

    private static IReadOnlyList<FleetLane> Lanes(JsonElement row, bool vm)
    {
        // Match Fleet's tree. Never carry log text, process arguments or private card titles.
        var result = new Dictionary<string, FleetLane>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Rows(row, vm ? "slots" : "lanes", 128))
        {
            string? name;
            string state;
            if (vm)
            {
                var slot = Digits(item, "slot") ?? Label(item, "slot");
                if (slot is null) continue;
                name = $"Slot {slot}";
                var age = Measure(item, "refreshedMin");
                var stale = Get(item, "stale").ValueKind;
                state = stale == JsonValueKind.True || age > 10 ? "stale"
                    : stale == JsonValueKind.False && Digits(item, "pr") != null ? "working" : "unknown";
            }
            else
            {
                name = Label(item, "name");
                if (name is null) continue;
                state = Text(item, "state") switch
                {
                    "working" => "working", "finishing" => "finishing",
                    "idle" => "idle", "stopped" => "stopped", _ => "unknown"
                };
                if (Get(item, "inRoster").ValueKind == JsonValueKind.False && state is not ("working" or "finishing"))
                    continue;
                if (Yes(item, "staleCard")) state = "stale";
            }
            string? reference = null;
            if (state is "working" or "finishing" or "stale")
                reference = Digits(item, "pr") is string pr ? $"PR #{pr}"
                    : !vm && Digits(item, "issue") is string issue ? $"Issue #{issue}" : null;
            if (!result.TryAdd(name, new(name, state, reference)))
                result[name] = new(result[name].Name, "unknown");
        }
        return result.Values.ToArray();
    }

    private static TeamSnapshot Project(JsonElement doc, TeamSnapshot empty)
    {
        var now = empty.At;
        if (Number(doc, "schemaVersion") != 1 || Number(doc, "projectId") != empty.ProjectId)
            return TeamSnapshot.Empty(empty.ProjectId) with { At = now };
        if (!Yes(doc, "boardOk") || !Fresh(Time(doc, "now"), now, 30) || !Fresh(Time(doc, "boardAt"), now, 30) ||
            !ValidArray(doc, "cards", MaxCards)) return empty;

        var cards = new Dictionary<int, JsonElement>();
        foreach (var card in Rows(doc, "cards", MaxCards))
        {
            if (Number(card, "id") is not int id || id <= 0 || !cards.TryAdd(id, card)) return empty;
        }

        var gsd = Get(doc, "gsd");
        var trace = Get(doc, "telemetry");
        var status = Text(gsd, "runStatus");
        // On restart the plan is blocked while its last attempt is interrupted.
        // Fleet preserves that history, but it cannot establish current activity.
        var traceStatus = Text(trace, "status");
        var interrupted = status == "blocked" && traceStatus == "interrupted";
        var plan = Pattern(gsd, "id", @"\A[a-f0-9]{8}-[a-f0-9]{3}\z");
        var run = !Yes(gsd, "conflict") && plan != null && Text(gsd, "status") == "fresh" && Fresh(Time(gsd, "at"), now, 90)
            && status is "draft" or "ready" or "running" or "paused" or "interrupted" or "blocked" or "complete"
            && (traceStatus == status || interrupted) && ValidArray(trace, "members", 50) && ValidArray(trace, "events", 200);
        var attempt = Number(trace, "attempt");
        if (!run || attempt is not > 0 || status == "draft") attempt = null;
        if (status == "running" && (attempt == null || !Fresh(Time(trace, "heartbeat"), now, 150))) run = false;

        var tickets = new Dictionary<int, TeamTicketInfo>();
        var events = new Dictionary<string, TeamEvent>();
        var boardEventsOk = Yes(doc, "boardEventsOk") && ValidArray(doc, "boardEvents", 100);
        if (boardEventsOk)
        {
            foreach (var row in Rows(doc, "boardEvents", 100))
            {
                if (BoardEvent(row, cards, now) is { } e) events.TryAdd(e.Id, e);
            }
        }
        if (run)
        {
            var members = Rows(trace, "members", 50).ToLookup(m => Number(m, "taskId"));
            var reports = new Dictionary<int, string>();
            foreach (var (id, card) in cards)
            {
                var observation = Get(card, "observation");
                var task = Pattern(observation, "gsdTaskId", @"\AT[1-9][0-9]{0,8}\z");
                if (task == null || members[id].Skip(1).Any()) continue;
                var member = members[id].FirstOrDefault();
                var worker = attempt != null ? Get(observation, "worker") : default;
                var report = Label(worker, "pc");
                var at = Time(worker, "at");
                // A label identifies the reporter, not a physical PC. Fleet resolves
                // the private plan/device binding and supplies its station separately.
                if (report == null || at == null || at > now || Hex(worker, "pairing", 16) == null ||
                    Number(worker, "attemptId") != attempt)
                {
                    worker = default;
                    at = null;
                }
                // An unlinked worker may have a recent turn. Never credit that work
                // to an absent, duplicate, or stale machine, or to a same-named VM.
                var station = Label(worker, "station");
                var pc = empty.Machines.FirstOrDefault(m => !m.IsVm && m.SampleAt != null &&
                    string.Equals(m.Name, station, StringComparison.OrdinalIgnoreCase))?.Name;
                if (pc != null && report != null) reports.Add(id, report);
                var stage = JournalStage(worker);
                var state = JournalState(worker);
                var implementer = Label(member, "worker");
                var reviewer = Label(member, "reviewer");
                // The latest turn may belong to a reviewer on a different PC. Only show
                // the reported profile when it matches the approved route for this stage.
                var expected = stage switch
                {
                    "review" => reviewer,
                    "propose" or "research" or "implement" => implementer,
                    _ => null
                };
                var observed = Label(worker, "modelId");
                bool recent = status == "running" && (state is "working" or "running") && at > now.AddSeconds(-30);
                tickets[id] = new(id, task, implementer, reviewer, pc,
                    stage, state, at, recent, attempt == null ? null : Hex(observation, "checkedRef", 12))
                {
                    Held = Yes(observation, "blocked"), ObservedModel = observed == expected ? observed : null
                };
            }
            if (attempt != null)
            {
                foreach (var row in Rows(trace, "events", 200))
                {
                    if (JournalEvent(row, tickets, now) is not { } e) continue;
                    var pc = !interrupted && e.TaskId is int id && reports.TryGetValue(id, out var report) &&
                        string.Equals(report, e.Pc, StringComparison.OrdinalIgnoreCase) ? tickets[id].Pc : null;
                    events.TryAdd(e.Id, e with { Pc = pc });
                }
            }
        }
        return empty with
        {
            BoardOk = true, BoardEventsOk = boardEventsOk, RunOk = run,
            BoardAt = Time(doc, "boardAt"),
            Staged = run && status == "ready" && Get(gsd, "staged").ValueKind is JsonValueKind.True or JsonValueKind.False
                ? Yes(gsd, "staged") : null,
            Pending = run ? Number(gsd, "pendingCount") : null, ProjectedAt = Time(gsd, "at"), PartialBoard = Number(doc, "total") > cards.Count,
            PlanIssue = run ? null : Yes(gsd, "conflict") ? "Competing plans" : Text(gsd, "status") switch
            {
                "stale" or "fresh" => "Stale or unverified signals",
                "failed" => "GSD read failed",
                _ => "No verified plan"
            },
            PlanId = run ? plan : null, Attempt = run ? attempt : null,
            RunStatus = run ? status : "stale", Tickets = tickets,
            Events = events.Values.OrderByDescending(e => e.At).ToArray()
        };
    }

    private static TeamEvent? BoardEvent(JsonElement row, Dictionary<int, JsonElement> cards, DateTimeOffset now)
    {
        if (Text(row, "kind") != "board" || Number(row, "taskId") is not int task || !cards.ContainsKey(task) ||
            Pattern(row, "id", @"\Aboard:[1-9][0-9]{0,9}\z") is not string id ||
            Time(row, "at") is not { } at || at > now) return null;
        var stage = Text(row, "stage");
        if (stage is not ("Created" or "Updated" or "StatusChanged" or "FeatureChanged" or "Claimed" or
            "ClaimRenewed" or "ClaimHeartbeat" or "ClaimStolen" or "Released" or "PlanApproved" or "StartOverridden" or
            "DoneOverridden" or "CommentAdded" or "DependencyAdded" or "DependencyRemoved" or "Handoff")) return null;
        if (stage == "Handoff")
        {
            const string code = @"\AGSD-[0-9]{2,4}\z";
            var from = Pattern(row, "from", code);
            var to = Pattern(row, "to", code);
            if (from == null || to == null || from == to) return null;
            bool Matches(JsonElement card, string tag) =>
                Text(card, "name") is { } title && title.StartsWith(tag, StringComparison.Ordinal) &&
                (title.Length == tag.Length || char.IsWhiteSpace(title[tag.Length]));
            if (!Matches(cards[task], to) || cards.Values.Count(c => Matches(c, to)) != 1 ||
                cards.Values.Count(c => Matches(c, from)) != 1) return null;
            return new(id, task, at, "board", stage, From: from, To: to);
        }
        var state = Text(row, "state");
        if (state is not ("Backlog" or "Todo" or "InProgress" or "Review" or "Done")) state = null;
        return new(id, task, at, "board", stage, state);
    }

    private static bool IsKind(string? kind) => kind is
        "claim" or "job" or "seat" or "scope" or "route" or "message" or "check" or "proof" or "integration" or
        "review" or "audit" or "complete" or "blocked" or "pause" or "withdraw" or "revoke" or "interrupted";

    private static string? JournalStage(JsonElement row)
    {
        var stage = Text(row, "stage");
        return IsKind(stage) || stage is "manage" or "propose" or "research" or "implement" or "expired" or
            "candidate" or "baseline" ? stage : null;
    }

    private static string? JournalState(JsonElement row)
    {
        var state = Text(row, "state");
        return state is "draft" or "ready" or "running" or "stale" or "paused" or "interrupted" or "blocked" or
            "complete" or "assigned" or "queued" or "working" or "returned" or "failed" or "sent" or "expected-failure" or
            "passed" or "expired" or "cancelled" or "stopped" or "unverified" ? state : null;
    }

    private static TeamEvent? JournalEvent(JsonElement row, Dictionary<int, TeamTicketInfo> tickets, DateTimeOffset now)
    {
        var task = Number(row, "taskId");
        if (Get(row, "taskId").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
            (task == null || !tickets.ContainsKey(task.Value))) return null;
        if (Hex(row, "id", 24) is not string id || Time(row, "at") is not { } at || at > now) return null;
        var kind = Text(row, "kind");
        if (kind == null || !IsKind(kind)) return null;
        var stage = JournalStage(row) ?? kind;
        var state = JournalState(row);
        var from = kind == "message" ? Label(row, "from") : null;
        var to = kind == "message" ? Label(row, "to") : null;
        if (kind == "message" && (from == null || to == null)) return null;
        var revision = Hex(row, "ref", 12);
        var receipt = Hex(row, "checkId", 16);
        var exit = Number(row, "exitCode");
        if (kind == "check")
        {
            var passed = (stage is "candidate" or "integration") && state == "passed" && exit == 0;
            var failed = (stage is "candidate" or "integration") && state == "failed" && exit is not null and not 0;
            var baseline = stage == "baseline" && state == "expected-failure" && exit is not null and not 0;
            if (revision == null || receipt == null || !(passed || baseline || failed)) return null;
        }
        return new(id, task, at, kind, stage, state, Label(row, "pc"), from, to, Label(row, "modelId"),
            revision, receipt, exit);
    }

    private static JsonElement Get(JsonElement node, string field) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(field, out var item) ? item : default;
    private static bool ValidArray(JsonElement node, string field, int max) =>
        Get(node, field) is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() <= max;
    private static IEnumerable<JsonElement> Rows(JsonElement node, string field, int max) =>
        ValidArray(node, field, max) ? Get(node, field).EnumerateArray() : Array.Empty<JsonElement>();
    private static string? Text(JsonElement node, string field) =>
        Get(node, field) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static int? Number(JsonElement node, string field) =>
        Get(node, field) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;
    private static bool Yes(JsonElement node, string field) => Get(node, field).ValueKind == JsonValueKind.True;
    private static DateTimeOffset? Time(JsonElement node, string field) =>
        Get(node, field) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var ms) &&
        ms is > 0 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    private static bool Fresh(DateTimeOffset? at, DateTimeOffset now, int seconds) =>
        at.HasValue && (now - at.Value).TotalSeconds >= -5 && (now - at.Value).TotalSeconds <= seconds;
    private static string? Hex(JsonElement node, string field, int length) =>
        Text(node, field) is { } s && s.Length == length && s.All(char.IsAsciiHexDigitLower) ? s : null;
    private static string? Pattern(JsonElement node, string field, string pattern) =>
        Text(node, field) is { Length: <= 64 } s && Regex.IsMatch(s, pattern, RegexOptions.CultureInvariant) ? s : null;
    private static string? Label(JsonElement node, string field)
    {
        var s = Pattern(node, field, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z");
        return s == null || IPAddress.TryParse(s, out _) || Regex.IsMatch(s,
            @"\A(?:gsd_(?:station|device|runner|mcp)_|gh[pousr]_|github_pat_|(?:AKIA|ASIA)[A-Z0-9]{16}\z|sk-|xox[abprs]-|eyJ[^.]+\.)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? null : s;
    }
}
