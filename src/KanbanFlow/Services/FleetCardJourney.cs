using KanbanFlow.Models;

namespace KanbanFlow.Services;

public sealed record FleetJourneyInput(
    WorkStatus Status, string? Kind = null, bool HasQueueHistory = false,
    bool Rework = false, bool HasPr = false, bool Blocked = false, bool LeaseLost = false,
    string? ReviewVerdict = null, bool? QaPassed = null, bool Merged = false,
    bool DeployApproved = false, bool Deployed = false, bool ReviewQueued = false,
    bool DeployApprovalPending = false, string? StuckReason = null, bool OwnerReview = false);

public sealed record FleetJourneySegment(string Name, string State)
{
    public string Title => $"{Name} - {State.Replace('-', ' ')}";
}

public sealed record FleetCardJourney(string Status, string Text, string Label, IReadOnlyList<FleetJourneySegment> Segments)
{
    private enum Stage { Queued, Claimed, Building, Pr, Review, Qa, Merged, Deploy, Done }
    private static readonly string[] Names =
        ["Queued", "Claimed", "Building", "PR opened", "Review", "QA", "Merged", "Deploy approval", "Done"];

    public bool Visible => Segments.Count > 0;
    internal bool ReworkingQaFailure { get; init; }

    internal static FleetCardJourney ForCard(WorkStatus status, FleetCardStatusView? fleet,
        FleetJourneyEvidence? evidence, bool queued, bool hasBadge = false,
        bool linkedPr = false, bool blocked = false) =>
        Map(new(status, fleet?.Kind,
            HasQueueHistory: fleet?.QueuePosition != null || fleet?.LaneId != null || hasBadge
                || evidence?.HasFleetHistory == true,
            Rework: evidence?.Rework == true, HasPr: linkedPr || evidence?.HasPr == true, Blocked: blocked,
            LeaseLost: fleet != null && evidence?.LeaseLost(DateTime.UtcNow) == true,
            ReviewVerdict: evidence?.ReviewVerdict,
            QaPassed: evidence?.QaPassed == false || fleet?.Kind is "qa" or "deploy" or "done" ? evidence?.QaPassed : null,
            DeployApproved: fleet?.Kind is "deploy" or "done" && evidence?.DeployApproved == true,
            ReviewQueued: queued && fleet is { Kind: "review", LaneId: null },
            DeployApprovalPending: fleet?.Work?.Decision is { } decision ? decision.Primary == "approve"
                : evidence is { PipelineStage: FleetWorkQueueStages.Deploy, DeployApproved: false },
            StuckReason: fleet?.Work?.Decision?.StuckReason, OwnerReview: fleet?.Work?.Decision?.Primary == "review"));

    public static FleetCardJourney Map(FleetJourneyInput input)
    {
        // The board also emits a "done" view for ordinary, manually completed tasks.
        var done = input.Status == WorkStatus.Done || input.Deployed || input.Kind == "done";
        if (!input.HasQueueHistory && input.Kind is not ("queued" or "dispatched" or "building" or "review" or "qa" or "deploy")
            && !input.Merged && !input.Deployed && !input.LeaseLost)
            return done ? new("done", "Done", "Done", []) : new("idle", "Idle", "Not in Fleet", []);

        var rework = input.Rework || input.QaPassed == false;
        var stage = input switch
        {
            _ when done => Stage.Done,
            { Kind: "deploy" } or { DeployApproved: true } => Stage.Deploy,
            { Merged: true } => Stage.Merged,
            { Kind: "qa" } or { QaPassed: true } => Stage.Qa,
            { Kind: "queued" } => Stage.Queued,
            { Kind: "dispatched" } when rework => Stage.Claimed,
            { Kind: "building" } when rework => Stage.Building,
            { Kind: "review" } => Stage.Review,
            { Status: WorkStatus.Review, Kind: null } => Stage.Review,
            { HasPr: true } => Stage.Pr,
            { Kind: "building" } => Stage.Building,
            { Kind: "dispatched" } => Stage.Claimed,
            _ => Stage.Queued
        };
        var (status, text) = stage switch
        {
            Stage.Done => ("done", "Done"),
            _ when input.StuckReason != null => ("stuck", $"Stuck: {input.StuckReason}"),
            Stage.Review when input.OwnerReview => ("you", "Your turn: review"),
            Stage.Qa when input.QaPassed == false => ("stuck", "Stuck: QA failed"),
            Stage.Review when input.ReviewVerdict == FleetReviewVerdicts.Changes => ("stuck", "Stuck: changes requested"),
            _ when input.LeaseLost => ("stuck", "Stuck: lease lost"),
            _ when input.Blocked => ("stuck", "Stuck: blocked"),
            _ when input.QaPassed == false => ("fleet", "Fleet reworking: QA failed"),
            Stage.Deploy when input.DeployApprovalPending && !input.DeployApproved => ("you", "Your turn: deploy"),
            Stage.Review when input.ReviewQueued => ("fleet", "Waiting for reviewer bot"),
            Stage.Queued => ("fleet", "Fleet queued"),
            Stage.Claimed => ("fleet", "Fleet claimed"),
            Stage.Building => ("fleet", "Fleet building"),
            Stage.Pr => ("fleet", "PR opened"),
            Stage.Review => ("fleet", "Fleet review"),
            Stage.Qa => ("fleet", "Fleet QA"),
            Stage.Merged => ("fleet", "Merged"),
            _ => ("fleet", "Fleet deploying")
        };
        var state = status switch { "you" => "your-turn", "stuck" => "stuck", "done" => "done", _ => "current" };
        var segments = new FleetJourneySegment[Names.Length];
        for (var i = 0; i < Names.Length; i++)
        {
            var step = (Stage)i;
            var known = step switch
            {
                Stage.Pr => input.HasPr || input.Merged,
                Stage.Merged => input.Merged,
                Stage.Deploy => input.DeployApproved || input.Deployed,
                Stage.Qa => input.QaPassed == true || input.Kind == "deploy",
                Stage.Review => input.ReviewVerdict == FleetReviewVerdicts.Approved || input.Kind is "qa" or "deploy",
                _ => true
            };
            segments[i] = new(Names[i], step == Stage.Qa && input.QaPassed == false ? "stuck"
                : step == stage ? state
                : known && (step < stage || step == Stage.Pr && rework) ? "done" : "todo");
        }
        var label = $"Stage {(int)stage + 1} of {segments.Length}. " + string.Join(", ", segments.Select(s => s.Title));
        return new(status, text, label, segments) { ReworkingQaFailure = input.QaPassed == false };
    }
}
