using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

public sealed record TeamMachine(string Name, bool? Reachable);
public sealed record TeamEvent(
    string Id, int? TaskId, DateTimeOffset At, string Kind, string Stage, string? State = null,
    string? Pc = null, string? From = null, string? To = null, string? Model = null,
    string? Revision = null, string? Receipt = null, int? ExitCode = null);
public sealed record TeamTicketInfo(
    int TaskId, string? GsdTask = null, string? Worker = null, string? Reviewer = null, string? Pc = null,
    string? Stage = null, string? State = null, DateTimeOffset? TurnAt = null, bool Recent = false,
    string? Revision = null);
public sealed record TeamSnapshot(
    int ProjectId, DateTimeOffset At, bool BoardOk, bool RunOk, string? PlanId, string? RunStatus,
    int? Attempt, IReadOnlyDictionary<int, TeamTicketInfo> Tickets, IReadOnlyList<TeamMachine> Machines,
    IReadOnlyList<TeamEvent> Events)
{
    // The board, its activity endpoint and the GSD journal can fail independently.
    public bool BoardEventsOk { get; init; }
    // Retain only event identifiers for the brief time they could still pulse.
    internal IReadOnlyDictionary<string, DateTimeOffset>? RecentlySeen { get; init; }

    public static TeamSnapshot Empty(int projectId) => new(projectId, DateTimeOffset.UtcNow,
        false, false, null, null, null, new Dictionary<int, TeamTicketInfo>(), [], []);
}

/// <summary>Read-only adapter for the two private Fleet feeds. No remote URLs or credentials come from tickets.</summary>
public static class TeamMapFeed
{
    private const int FleetProject = 51;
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

    public static async Task<TeamSnapshot> ReadAsync(int projectId, CancellationToken ct)
    {
        if (projectId != FleetProject) return TeamSnapshot.Empty(projectId);
        var board = ReadJsonAsync("api/gsd", BoardLimit, ct);
        var inventory = ReadJsonAsync("fleet.json", InventoryLimit, ct);
        var results = await Task.WhenAll(board, inventory).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Parse(projectId, results[0], results[1], DateTimeOffset.UtcNow);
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
        if (projectId != FleetProject) return empty;
        var machines = Decode(inventoryJson, InventoryLimit, doc => Machines(doc, now), Array.Empty<TeamMachine>());
        empty = empty with { Machines = machines };
        return Decode(boardJson, BoardLimit, doc => Project(doc, empty), empty);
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

    private static TeamMachine[] Machines(JsonElement doc, DateTimeOffset now)
    {
        var stamp = Get(doc, "generated");
        var fresh = stamp.ValueKind == JsonValueKind.String && stamp.TryGetDateTimeOffset(out var at) && Fresh(at, now, 180);
        var machines = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows(doc, "pcs", 512))
        {
            var name = Label(row, "name");
            if (name is null) continue;
            var reach = Get(row, "reachable");
            bool? reachable = fresh && reach.ValueKind is JsonValueKind.True or JsonValueKind.False ? reach.GetBoolean() : null;
            if (!machines.TryAdd(name, reachable)) machines[name] = null;
        }
        return machines.Select(kv => new TeamMachine(kv.Key, kv.Value)).ToArray();
    }

    private static TeamSnapshot Project(JsonElement doc, TeamSnapshot empty)
    {
        var now = empty.At;
        if (Number(doc, "schemaVersion") != 1 || Number(doc, "projectId") != FleetProject ||
            !Yes(doc, "boardOk") || !Fresh(Time(doc, "now"), now, 30) || !Fresh(Time(doc, "boardAt"), now, 30) ||
            !ValidArray(doc, "cards", 100)) return empty;

        var cards = new Dictionary<int, JsonElement>();
        foreach (var card in Rows(doc, "cards", 100))
        {
            if (Number(card, "id") is not int id || id <= 0 || !cards.TryAdd(id, card)) return empty;
        }

        var gsd = Get(doc, "gsd");
        var trace = Get(doc, "telemetry");
        var status = Text(gsd, "runStatus");
        var plan = Pattern(gsd, "id", @"\A[a-f0-9]{8}-[a-f0-9]{3}\z");
        var run = plan != null && Text(gsd, "status") == "fresh" && Fresh(Time(gsd, "at"), now, 90)
            && status is "draft" or "ready" or "running" or "paused" or "interrupted" or "blocked" or "complete"
            && Text(trace, "status") == status && ValidArray(trace, "members", 50) && ValidArray(trace, "events", 200);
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
            foreach (var (id, card) in cards)
            {
                var observation = Get(card, "observation");
                var task = Pattern(observation, "gsdTaskId", @"\AT[1-9][0-9]{0,8}\z");
                if (task == null || members[id].Skip(1).Any()) continue;
                var member = members[id].FirstOrDefault();
                var worker = attempt != null ? Get(observation, "worker") : default;
                var pc = Label(worker, "pc");
                var at = Time(worker, "at");
                if (pc == null || at == null || at > now) { worker = default; pc = null; at = null; }
                var state = JournalState(worker);
                bool recent = status == "running" && (state is "working" or "running") && Fresh(at, now, 30);
                tickets[id] = new(id, task, Label(member, "worker"), Label(member, "reviewer"), pc,
                    JournalStage(worker), state, at, recent, attempt == null ? null : Hex(observation, "checkedRef", 12));
            }
            if (attempt != null)
            {
                foreach (var row in Rows(trace, "events", 200))
                {
                    if (JournalEvent(row, tickets, now) is { } e) events.TryAdd(e.Id, e);
                }
            }
        }
        return empty with
        {
            BoardOk = true, BoardEventsOk = boardEventsOk, RunOk = run,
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
            "passed" or "expired" or "cancelled" or "unverified" ? state : null;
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
