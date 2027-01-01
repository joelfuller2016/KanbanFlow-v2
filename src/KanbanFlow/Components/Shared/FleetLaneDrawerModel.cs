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
        null or "stalled" => null,
        _ => FleetPhaseEventStore.Label(phase)
    };

    public string? Current => Step(Status?.Events.LastOrDefault(e => e.Phase != "stalled")?.Phase)
        ?? (Status?.LeaseId != null ? "Claimed" : null);
    public string? SubPhase => Current == "Building"
        ? FleetPhaseEventStore.Label(Status!.Events.Last(e => e.Phase != "stalled").Phase) : null;
    public bool Reported(string step) => step == "Queued" && Status?.Queued == true ||
        step == "Claimed" && Status?.LeaseId != null ||
        Status?.Events.Any(e => Step(e.Phase) == step) == true;
    public string? Stall => Status?.StalledReason ?? (Status?.LeaseId == null ? Lane.Problem : null);
    public string State => Stall != null ? "stalled" : Status?.Error != null ? "error" : Lane.Busy ? "working" :
        Machine.Status == "online" ? "ready" : "offline";
    public string? CardUrl => Lane.Card is { } c ? $"/project/{c.ProjectId}?task={c.Id}" : null;
    public string? PrUrl => Uri.TryCreate(Status?.PrUrl, UriKind.Absolute, out var url)
        && url.Scheme is "https" or "http" ? url.AbsoluteUri : null;
    public string Age(DateTime? at) => at == null ? "unknown" : Duration((long)(Now - at.Value).TotalSeconds) + " ago";
    public static string Duration(long seconds) => seconds < 60 ? $"{Math.Max(0, seconds)}s" : $"{seconds / 60} min";
}
