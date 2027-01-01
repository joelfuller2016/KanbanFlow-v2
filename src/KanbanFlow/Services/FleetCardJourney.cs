using KanbanFlow.Models;

namespace KanbanFlow.Services;

public sealed record FleetJourneyInput(
    WorkStatus Status, string? Kind = null, bool HasQueueHistory = false,
    bool Claimed = false, bool HasPr = false, bool Blocked = false, bool LeaseLost = false,
    string? ReviewVerdict = null, bool? QaPassed = null, bool Merged = false,
    bool DeployApproved = false, bool Deployed = false, bool Reviewing = false);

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

    public static FleetCardJourney Map(FleetJourneyInput input)
    {
        // The board also emits a "done" view for ordinary, manually completed tasks.
        var done = input.Status == WorkStatus.Done || input.Deployed || input.Kind == "done";
        if (!input.HasQueueHistory && input.Kind is not ("queued" or "dispatched" or "building" or "review" or "qa" or "deploy")
            && !input.Merged && !input.Deployed && !input.LeaseLost)
            return done ? new("done", "Done", "Done", []) : new("idle", "Idle", "Not in Fleet", []);

        var stage = input switch
        {
            _ when done => Stage.Done,
            { Kind: "deploy" } or { DeployApproved: true } => Stage.Deploy,
            { Merged: true } => Stage.Merged,
            { Kind: "qa" } or { QaPassed: not null } => Stage.Qa,
            { Kind: "queued", Claimed: false } => Stage.Queued,
            { Kind: "review" } or { Status: WorkStatus.Review } => Stage.Review,
            { HasPr: true } => Stage.Pr,
            { Kind: "building" } or { Status: WorkStatus.InProgress } => Stage.Building,
            { Claimed: true } or { Kind: "dispatched" } => Stage.Claimed,
            _ => Stage.Queued
        };
        var (status, text) = stage switch
        {
            Stage.Done => ("done", "Done"),
            Stage.Qa when input.QaPassed == false => ("stuck", "Stuck: QA failed"),
            Stage.Review when input.ReviewVerdict == FleetReviewVerdicts.Changes => ("stuck", "Stuck: changes requested"),
            _ when input.LeaseLost => ("stuck", "Stuck: lease lost"),
            _ when input.Blocked => ("stuck", "Stuck: blocked"),
            Stage.Deploy when !input.DeployApproved => ("you", "Your turn: deploy"),
            Stage.Review when !input.Reviewing && input.ReviewVerdict != FleetReviewVerdicts.Approved
                => ("you", "Your turn: review"),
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
            segments[i] = new(Names[i], step == stage ? state : step < stage && known ? "done" : "todo");
        }
        return new(status, text, $"Stage {(int)stage + 1} of {segments.Length}: {segments[(int)stage].Title}", segments);
    }
}
