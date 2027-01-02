using KanbanFlow.Services;

namespace KanbanFlow.Components.Shared;

public sealed record FleetLaneDrawerModel(FleetLiveMachine Machine, FleetMapLane Lane,
    FleetLaneStatus? Status, DateTime Now)
{
    public static readonly string[] Steps = ["Queued", "Claimed", "Building", "PR", "Review", "QA", "Merge", "Deploy", "Done"];

    public static string? Step(string? phase) => phase switch
    {
        "brief-read" or "working" or "tests" => "Building",
        "pr-opened" => "PR",
        "handoff" => "Review",
        null or "stalled" => null,
        _ => FleetPhaseEventStore.Label(phase)
    };

    private FleetStageState? Work => Status?.Work ?? (Lane.Card?.Stage is { } stage
        ? FleetStageState.Resolve(null, stage, "dispatched", Lane.Name, Machine.MachineId, Status?.Phase ?? LastPhase)
        : null);
    private string? LastPhase => Status?.Events.LastOrDefault(e => e.Phase != "stalled")?.Phase;
    public string? Current => Work?.JourneyStep ?? Step(LastPhase);
    public string? SubPhase => Current == "Building" && (Work == null || Work.Phase == "stalled") && LastPhase is { } phase
        ? FleetPhaseEventStore.Label(phase) : Work?.Activity;
    public bool Reported(string step) => step == "Queued" && Status?.Queued == true ||
        (step != "Building" || Work?.Stage is null or "build") &&
        Status?.Events.Any(e => Step(e.Phase) == step) == true;
    public string? Error => Lane.Worker?.State == "error" ? Lane.Problem : Status?.Error;
    public string? Stall => Lane.Worker?.State is "offline" or "error" ? null : Status?.StalledReason ?? (Status?.Error == null ? Lane.Problem : null);
    public string State => Machine.Sample != null && !Machine.Online || Lane.Worker?.Stale == true ? "offline" : Stall != null ? "stalled" : Error != null ? "error" : Lane.Busy ? "working" :
        FleetMapRoom.IsOnline(Machine) ? "ready" : "offline";
    public string? CardUrl => Lane.Card is { ProjectId: > 0 } c ? $"/project/{c.ProjectId}?task={c.Id}" : null;
    public string? PrUrl => Uri.TryCreate(Status?.PrUrl, UriKind.Absolute, out var url)
        && url.Scheme is "https" or "http" ? url.AbsoluteUri : null;
    public string Age(DateTime? at) => at == null ? "unknown" : Duration((long)(Now - at.Value).TotalSeconds) + " ago";
    public string Heartbeat => Age(Machine.Sample?.EffectiveAt.UtcDateTime ?? Lane.Worker?.HeartbeatAt?.UtcDateTime ?? Status?.HeartbeatAt ?? FleetMapRoom.LastSeen(Machine)?.UtcDateTime);
    public static string Progress(FleetLaneStatus? status, DateTime now) =>
        status is { Events.Count: > 0, Phase: { } phase, TimeInPhaseSeconds: long seconds, LastActivityAt: DateTime activity }
            ? $"In {FleetPhaseEventStore.Label(phase)} for {Math.Max(0, seconds) / 60} min · last activity {Duration((long)(now - activity).TotalSeconds)} ago"
            : "No phase updates yet";
    public static string Duration(long seconds) => seconds < 120 ? $"{Math.Max(0, seconds)}s" : $"{seconds / 60} min";
}
