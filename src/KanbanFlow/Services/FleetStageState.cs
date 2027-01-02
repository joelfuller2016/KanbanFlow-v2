using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

internal enum FleetActor { Nobody, Bot, Owner }

internal sealed record FleetDecision(string Stage, FleetActor Actor, string? Primary, string? StuckReason,
    string? PrUrl, string? PrLabel)
{
    public bool DeployBlocked => Stage == "deploy" && StuckReason != null;
    public string Name => FleetStageState.StageName(Stage);
    public string? ClosedPull { get; init; }
    public bool QaFailure { get; init; }
    public string StageLabel => ClosedPull == null ? Name : $"{Name} · {ClosedPull}";
    public bool FormalReviewPending { get; init; }
    public string? BotActivity { get; init; }
    public string? QueueWarning { get; init; }
    public string? Next => (QueueWarning, StageNext) switch
    {
        (null, var next) => next,
        (var warning, null) => warning,
        (var warning, var next) => $"{warning} · {next}"
    };

    private string? StageNext => Primary switch
    {
        "approve" => $"{PrLabel} · awaiting deploy approval." + (FormalReviewPending ? " Formal review is also required." : ""),
        "review" => $"Review {PrLabel}.",
        _ when StuckReason == null && Actor == FleetActor.Owner && FormalReviewPending =>
            PrUrl == null ? "Formal review approval is required." : NeedsYouService.PullReview,
        _ when StuckReason == null => BotActivity,
        _ when Actor == FleetActor.Bot => $"{StuckReason} A bot will rework this card in {Name}.",
        _ when !QaFailure => StuckReason,
        _ => $"{StuckReason} A human must QA this card."
    };
    public string? Attention => Actor == FleetActor.Owner ? Next : null;

    public static FleetDecision Decide(string stage, bool botAssigned, bool approved, bool? qaPassed,
        string? environment, string? url, string? state, bool reviewed = false, bool humanQa = false, bool formalReviewPending = false)
    {
        FleetPullLink.TryParse(url, out var link);
        var label = link == null ? null : $"PR #{link.Number} · {state ?? "state not synced yet"}";
        var closed = stage == "deploy" && link != null && state == "closed" ? $"PR #{link.Number} was closed without merging" : null;
        var qaFailure = qaPassed == false && stage != "done" && !(stage == "deploy" && (link == null || closed != null));
        string? reason = stage switch
        {
            "done" => null,
            "deploy" when link == null => "No pull request is linked to this card. Link a PR before deploying.",
            _ when closed != null => $"{closed}. Reopen it or link a replacement PR.",
            _ when qaPassed == false => $"QA failed on {environment ?? "TEST"}.",
            _ when humanQa => "A human must QA this card.",
            _ => null
        };
        var primary = reason != null ? null : stage switch
        {
            "deploy" when !approved => "approve",
            "review" when !botAssigned && !reviewed && link != null && state is not ("closed" or "merged") => "review",
            _ => null
        };
        var actor = stage switch
        {
            _ when primary != null || reason == null && formalReviewPending => FleetActor.Owner,
            "done" => FleetActor.Nobody,
            _ when reason != null && (!botAssigned || stage == "deploy" || humanQa) => FleetActor.Owner,
            _ => FleetActor.Bot
        };
        return new(stage, actor, primary, reason, link?.CanonicalUrl, label)
        {
            FormalReviewPending = formalReviewPending, ClosedPull = closed, QaFailure = qaFailure
        };
    }

    // Same packet, handoff, mirrored-description and pipeline order the card panel uses.
    internal static string? LinkedPullUrl(string? linked, string? latestHandoffPrUrl, string? description, string? pipelineUrl) =>
        linked ?? latestHandoffPrUrl
        ?? MirroredDescription.PullRequestUrls(description).FirstOrDefault()
        ?? pipelineUrl;

    // Same stored state, fresh cache and observation order the card panel uses.
    internal static string? LinkedPullState(string? url, string? pipelineUrl, string? pipelineState,
        GitHubReadCache? cache, IEnumerable<(string Kind, string? Detail)> observationsNewestFirst)
    {
        var state = pipelineUrl == null || FleetPullLink.Same(url, pipelineUrl)
            ? pipelineState?.ToLowerInvariant() : null;
        if (FleetPullLink.TryParse(url, out var link) && cache != null &&
            cache.TryGetFreshPull(link.Owner, link.Repo, link.Number, out var hit) && hit != null)
        {
            // A cached open response may predate the sync that recorded closure.
            if (state != "merged" && (state != "closed" || hit.State == "merged"))
                state = hit.State;
        }
        if (state == null && link != null)
        {
            var kind = observationsNewestFirst.FirstOrDefault(e => FleetPullLink.Same(url, e.Detail)).Kind;
            state = kind switch
            {
                FleetCardEventKinds.Merged => "merged",
                FleetCardEventKinds.PrClosed => "closed",
                FleetCardEventKinds.Status => "open",
                _ => cache?.LastKnownPullState(link) ?? (kind == FleetCardEventKinds.PrOpened ? "open" : null)
            };
        }
        return state;
    }

    private static bool RequestsHumanQa(string? text) =>
        text?.Contains("human must QA", StringComparison.OrdinalIgnoreCase) == true
        || text?.Contains("gave up", StringComparison.OrdinalIgnoreCase) == true;

    // Use the same packet precedence as GitHub sync. Batch the reads for board and inbox.
    internal static async Task<Dictionary<int, FleetDecision>> ReadAsync(AppDbContext db, GitHubReadCache? cache,
        CancellationToken ct, int? taskId = null, int? projectId = null, int[]? taskIds = null, DateTime? utcNow = null,
        FleetHeartbeatStore? heartbeats = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var links = await FleetPullLink.Links(db, taskId, projectId, taskIds).ToDictionaryAsync(l => l.TaskId, l => l.Url, ct);
        var rows = await (from p in db.FleetCardPipelines.AsNoTracking()
            join t in db.Tasks on p.TaskId equals t.Id
            where (taskId == null || p.TaskId == taskId) && (projectId == null || p.ProjectId == projectId)
                && (taskIds == null || taskIds.Contains(p.TaskId)) && p.Stage != "done" && t.Status != WorkStatus.Done
            select new
            {
                p.TaskId, p.Stage, p.GitHubPrUrl, p.GitHubPrState, p.QaPassed, p.QaEnvironment, p.QaFindings, t.WorkerBlocked,
                // Only a QA result or an explicit owner intervention supersedes a request.
                // WorkerActionService records these actions when clearing a worker block.
                QaDecision = db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Actor != FleetPullLink.SyncActor &&
                        (e.Kind == FleetCardEventKinds.Qa ||
                         e.Kind == FleetCardEventKinds.Status &&
                            (e.Message.ToLower().Contains("human must qa") || e.Message.ToLower().Contains("gave up")) ||
                         e.Actor == "owner" && (e.Kind == "owner-retry" || e.Kind == "owner-reassign" || e.Kind == "owner-stop")))
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => e.Message).FirstOrDefault(),
                Observations = db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Detail != null &&
                    (e.Kind == FleetCardEventKinds.PrOpened || e.Kind == FleetCardEventKinds.PrClosed ||
                     e.Kind == FleetCardEventKinds.Merged || e.Kind == FleetCardEventKinds.Status && e.Message.EndsWith(" reopened.")))
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => new { e.Kind, e.Detail }).ToList(),
                p.ReviewRecorded, p.ReviewVerdict, p.Reviewer, p.UpdatedAt, p.LastHandoffId,
                ReviewAt = db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Kind == FleetCardEventKinds.Review)
                    .Max(e => (DateTime?)e.CreatedAt),
                Handoffs = db.FleetTaskHandoffs.Where(h => h.TaskId == p.TaskId && h.PrUrl != null)
                    .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
                    .Select(h => new { h.Id, h.PrUrl, h.CreatedAt }).ToList(),
                Approved = p.DeployApproved || t.Feature.Project.FleetMergedIsEnough,
                Mirror = (t.Description ?? "").Contains("**Open PR") ? t.Description : null,
                Queued = db.FleetWorkQueueItems.Any(i => i.TaskId == p.TaskId &&
                    (i.Status == "queued" || i.Status == "dispatched" && i.DispatchedLeaseId == null)),
                Lease = db.FleetTaskLeases.Where(l => l.TaskId == p.TaskId && l.ExpiresAt > now)
                    .Select(l => new
                    {
                        l.LaneId,
                        Phase = db.FleetPhaseEvents.Where(e => e.LeaseId == l.Id && e.TaskId == l.TaskId && e.OccurredAt >= l.AcquiredAt)
                            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Select(e => e.Phase).FirstOrDefault()
                    }).FirstOrDefault()
            }).AsSplitQuery().ToListAsync(ct);
        var decisions = rows.ToDictionary(r => r.TaskId, r =>
        {
            var url = LinkedPullUrl(links.GetValueOrDefault(r.TaskId), r.Handoffs.FirstOrDefault()?.PrUrl,
                r.Mirror, r.GitHubPrUrl);
            // A later packet can replace the reviewed pull without clearing the verdict.
            var reviewedUrl = r.Handoffs.Where(h => h.CreatedAt <= (r.ReviewAt ?? r.UpdatedAt))
                .OrderByDescending(h => r.ReviewAt == null && h.Id == r.LastHandoffId)
                .Select(h => h.PrUrl).FirstOrDefault();
            var reviewed = r.ReviewRecorded && r.ReviewVerdict == FleetReviewVerdicts.Approved
                && !string.IsNullOrWhiteSpace(r.Reviewer) && !FleetHandoffPipelineService.IsBotActor(r.Reviewer)
                && FleetPullLink.Same(url, reviewedUrl);
            var state = LinkedPullState(url, r.GitHubPrUrl, r.GitHubPrState, cache,
                r.Observations.Select(e => (e.Kind, Detail: (string?)e.Detail)));
            var humanQa = r.WorkerBlocked && r.QaPassed == false || RequestsHumanQa(r.QaDecision ?? r.QaFindings);
            var formal = (r.Stage == "deploy" || r.Stage == "qa" && r.ReviewRecorded)
                && !FleetHandoffPipelineGates.HasReviewApproval(r.ReviewRecorded, r.ReviewVerdict);
            var decision = Decide(r.Stage, r.Queued || r.Lease != null, r.Approved, r.QaPassed, r.QaEnvironment,
                url, state, reviewed, humanQa, formal);
            if (decision.Actor == FleetActor.Bot && decision.StuckReason == null && r.Stage is ("review" or "qa" or "deploy"))
            {
                var activity = new FleetStageState(r.Stage, null, r.Lease?.LaneId, null, r.Lease?.Phase);
                return decision with { BotActivity = activity.Next };
            }
            return decision;
        });

        if (heartbeats == null) return decisions;

        // Queue rows can precede the first pipeline record. Read only candidates, once per batch.
        var waiting = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(q => q.Status == "queued" && (q.TargetLaneId != null || q.Stage == "deploy" && q.Role == "deployer")
                && (taskId == null || q.TaskId == taskId) && (projectId == null || q.ProjectId == projectId)
                && (taskIds == null || taskIds.Contains(q.TaskId))
                && db.Tasks.Any(t => t.Id == q.TaskId && t.Status != WorkStatus.Done))
            .Select(q => new { q.TaskId, q.Stage, q.Role, q.TargetMachineId, q.TargetLaneId }).ToListAsync(ct);
        if (waiting.Count == 0) return decisions;
        var (lanes, deployWarning) = await heartbeats.LiveLanesAsync(db, now,
            waiting.Any(q => q.Stage == "deploy" && q.Role == "deployer"), ct);
        foreach (var item in waiting)
        {
            List<string> warnings = [];
            // PC heartbeats cannot establish whether a VM lane exists.
            if (!string.IsNullOrWhiteSpace(item.TargetLaneId)
                && item.TargetMachineId?.StartsWith("vm:", StringComparison.OrdinalIgnoreCase) != true
                && !lanes.Any(l =>
                (string.IsNullOrWhiteSpace(item.TargetMachineId) || l.MachineId.Equals(item.TargetMachineId, StringComparison.OrdinalIgnoreCase))
                && l.Name.Equals(item.TargetLaneId, StringComparison.OrdinalIgnoreCase)))
                warnings.Add($"Pinned to lane {item.TargetLaneId}, which no longer exists. Unpin or reassign.");
            if (deployWarning != null && item.Stage == "deploy" && item.Role == "deployer")
                warnings.Add(deployWarning);
            if (warnings.Count == 0) continue;
            var decision = decisions.GetValueOrDefault(item.TaskId)
                ?? new FleetDecision(item.Stage, FleetActor.Owner, null, null, null, null);
            decisions[item.TaskId] = decision with { Actor = FleetActor.Owner, BotActivity = null, QueueWarning = string.Join(" ", warnings) };
        }
        return decisions;
    }
}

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

    public FleetDecision? Decision { get; init; }
    public bool Held => Lane != null && Stage != "done";
    public string Name => StageName(Stage);
    internal static string StageName(string stage) => stage switch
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
    public string Chip => Decision?.DeployBlocked == true ? Decision.StageLabel
        : Held ? $"{(Stage is "qa" or "review" ? "In " : "")}{Summary} · {Lane}" : Summary;
    public string? Observation => Held && Machine != null
        ? $"{(Machine.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) ? Machine[3..] : Machine)} · {Lane}" : null;
    public string ChipText(FleetCardJourney journey) => Decision?.Next is { } next
        ? $"{(Held && Decision.BotActivity != null ? Chip : Name)} · {next}" : journey.Status switch
    {
        "you" when !Held => journey.Text,
        "stuck" => $"{Chip} · {journey.Text}",
        _ when journey.ReworkingQaFailure => $"{Chip} · {journey.Text}",
        _ => Chip
    };

    public string Next => Decision?.Next ?? BotNext;

    private string BotNext => Stage switch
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
