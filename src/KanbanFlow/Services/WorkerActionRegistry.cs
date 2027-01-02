namespace KanbanFlow.Services;

public sealed record WorkerAction(string Id, string Label, string Icon, string[] AllowedStates,
    string Consequence, bool Primary = false, bool Sheet = false, bool Undo = false, bool Gold = false,
    string? DisabledReason = null, string? Link = null)
{
    public string Api { get; init; } = $"/api/fleet/cards/{{taskId}}/actions/{Id}";
}

public sealed record WorkerControls(int TaskId, int ProjectId, string State, string Version,
    string Environment, string? PrUrl, string Checks, DateTime? LastCommit, WorkerAction[] Actions)
{
    internal FleetStageState? Work { get; init; }
    internal string RequiredRole { get; init; } = Models.FleetWorkQueueRoles.Dev;
    public WorkerAction? Primary => Actions.SingleOrDefault(a => a.Primary);
    public bool YourTurn => WorkerActionRegistry.IsOwnerTurn(State);
}

internal static class WorkerActionRegistry
{
    private static readonly WorkerAction[] Actions =
    [
        new("send", "Send to fleet", "↗", ["Ready"], "Queue this card for a bot.", Primary: true),
        new("top", "Move to top", "⇈", ["Queued"], "Put this card first in the queue.", Primary: true, Undo: true),
        new("up", "Move up", "↑", ["Queued"], "Move one place earlier.", Undo: true),
        new("down", "Move down", "↓", ["Queued"], "Move one place later.", Undo: true),
        new("retry", "Retry", "↻", ["Stalled", "Error"], "Release the current run and retry this stage.", Primary: true, Gold: true),
        new("reassign", "Reassign to lane…", "⇄", ["Queued", "Claimed", "Building", "Tests", "Stalled", "Error"],
            "Send this stage to a specific lane.", Sheet: true),
        new("stop", "Stop & requeue", "■", ["Claimed", "Building", "Tests", "Stalled", "Error", "Awaiting deploy"],
            "Revoke the lease and queue this stage again.", Primary: true, Sheet: true),
        new("remove", "Remove from queue", "−", ["Queued"], "Remove this card from Fleet pickup.", Undo: true),
        new("log", "Open log", "≡", ["Stalled", "Error"], "Read the last worker log."),
        new("review", "Review PR", "↗", ["Review"], "Open the linked pull request.", Primary: true),
        new("approve", "Approve deploy", "✓", ["Awaiting deploy"], "Allow the deploy stage to proceed.", Primary: true, Sheet: true, Gold: true),
        new("evidence", "View evidence", "≡", ["Awaiting deploy"], "Inspect the review and QA results."),
        new("reopen", "Reopen", "↶", ["Done"], "Return this card to To Do."),
        new("take", "Take it myself", "♙", ["Ready", "Queued"], "Stops bot pickup, doesn't start an agent."),
        new("release", "Release to queue", "↪", ["Mine"], "Release your claim and allow bot pickup.")
    ];

    internal static bool IsOwnerTurn(string state) => state is "Review" or "Awaiting deploy";

    internal static bool CanUndo(string kind) => Actions.Any(a => a.Undo && kind == $"owner-{a.Id}");

    internal static string State(FleetStageState? work, bool approved, bool blocked = false,
        FleetLaneStatus? lane = null, string? holder = null) => work switch
    {
        { Stage: "done" } => "Done",
        { Stage: "deploy" } when !approved => "Awaiting deploy",
        { Phase: "stalled" } => "Stalled",
        _ when lane?.StalledReason != null => "Stalled",
        _ when lane?.Error != null || blocked && work != null => "Error",
        { Held: true } or { Status: "dispatched" } => work?.Phase switch
        {
            "tests" or "qa" => "Tests",
            null or "claimed" => "Claimed",
            _ => "Building"
        },
        _ when !string.IsNullOrWhiteSpace(holder) => ClaimPolicy.IsSameActor(holder, "owner") ? "Mine" : "Taken",
        { Stage: "review" } => "Review",
        { Status: "queued" } => "Queued",
        _ => "Ready"
    };

    internal static WorkerAction[] For(string state, int index, int count, bool brief, string? pr, string environment,
        bool dispatchPending = false, bool held = false) =>
        Actions.Where(a => a.AllowedStates.Contains(state))
        .Where(a => a.Id != "stop" || state != "Awaiting deploy" || held)
        .Select(a => a.Id == "stop" && state is "Stalled" or "Error" or "Awaiting deploy" ? a with { Primary = false } : a)
        .Select(a => a.Id switch
        {
            "stop" or "retry" or "reassign" when dispatchPending =>
                a with { DisabledReason = "Fleet is acquiring the lease. Refresh shortly." },
            "top" or "up" when index <= 0 => a with { DisabledReason = "Already first in the queue." },
            "down" when index >= count - 1 => a with { DisabledReason = "Already last in the queue." },
            "send" when !brief => a with { DisabledReason = "Complete the Fleet brief first." },
            "review" => a with { Link = pr, DisabledReason = pr == null ? "No linked PR yet." : null },
            "approve" => a with { Label = $"Approve deploy to {environment}" },
            _ => a
        }).ToArray();
}
