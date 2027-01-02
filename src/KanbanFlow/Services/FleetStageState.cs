namespace KanbanFlow.Services;

/// <summary>Current Fleet work. A board column, preferred machine or old dispatch is not a live assignment.</summary>
internal sealed record FleetStageState(string Stage, string? Status, string? Lane, string? Machine, string? Phase)
{
    public static FleetStageState? Resolve(string? pipeline, string? queueStage, string? status,
        string? lane, string? machine, string? phase)
    {
        // Removal leaves pipeline history in place. It must not block a future send.
        if (status == "removed" && lane == null) return null;
        var stage = pipeline ?? queueStage;
        if (stage == null && (lane != null || status is "queued" or "dispatched")) stage = "build";
        return stage is "build" or "review" or "qa" or "deploy" or "done"
            ? new(stage, status, lane, machine, phase) : null;
    }

    public bool Held => Lane != null && Stage != "done";
    public string Name => Stage switch
    {
        "qa" => "QA", "review" => "Review", "deploy" => "Deploy", "done" => "Done", _ => "Build"
    };
    public string DrawerStep => Stage == "build" ? "Building" : Name;

    public string JourneyStep => Stage == "build" ? (Status, Phase, Held) switch
    {
        ("queued", _, false) => "Queued",
        ("dispatched", null or "claimed", true) => "Claimed",
        (_, "pr-opened", _) => "PR",
        _ => DrawerStep
    } : DrawerStep;

    public string? Activity => Held ? Phase switch
    {
        "tests" => "running tests",
        "working" or "review" when Stage == "review" => "reviewing",
        "working" or "qa" when Stage == "qa" => "testing",
        "working" or "deploy" when Stage == "deploy" => "deploying",
        null => Status == "dispatched" ? "dispatched" : "claimed",
        _ => FleetPhaseEventStore.Label(Phase).ToLowerInvariant()
    } : Status == "queued" ? "queued" : null;

    public string Summary => Activity == null ? Name : $"{Name} · {Activity}";
    public string Chip => Held ? $"{(Stage is "qa" or "review" ? "In " : "")}{Summary} · {Lane}"
        : Stage == "deploy" ? "Awaiting deploy" : Summary;
    public string? Observation => Held && Machine != null
        ? $"{(Machine.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) ? Machine[3..] : Machine)} · {Lane}" : null;
    public string ChipText(FleetCardJourney journey) => journey.Status switch
    {
        "you" when !Held => journey.Text,
        "stuck" => $"{Chip} · {journey.Text}",
        _ when journey.ReworkingQaFailure => $"{Chip} · {journey.Text}",
        _ => Chip
    };

    public string Next => Stage switch
    {
        "done" => "Fleet work is complete.",
        "deploy" when !Held => "Waiting for deployment.",
        _ when !Held => $"Waiting for a bot to pick up the {Name} stage.",
        _ when Phase == "stalled" => $"{Name} bot {Lane} has stalled. Check Fleet activity.",
        "qa" => $"QA bot {Lane} is testing this card. No action needed until QA records a result.",
        "review" => $"Reviewer bot {Lane} is reviewing the PR.",
        "deploy" => $"Deploy bot {Lane} is handling deployment.",
        _ => $"Build bot {Lane} is working on this card."
    };
}
