using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

internal enum FleetActor { Nobody, Bot, Owner }

internal sealed record FleetDecision(string Stage, FleetActor Actor, string? Primary, string? StuckReason,
    string? PrUrl, string? PrLabel)
{
    public bool DeployBlocked => Stage == "deploy" && StuckReason != null;
    public string? Attention => StuckReason ?? Primary switch
    {
        "approve" => $"{PrLabel} · awaiting deploy approval.",
        "review" => $"Review {PrLabel}.",
        _ => null
    };

    public static FleetDecision Decide(string stage, bool botAssigned, bool approved, bool? qaPassed,
        string? environment, string? url, string? state, bool reviewed = false)
    {
        FleetPullLink.TryParse(url, out var link);
        var label = link == null ? null : $"PR #{link.Number} · {state ?? "state unknown"}";
        string? reason = stage switch
        {
            "done" => null,
            "deploy" when link == null => "No pull request is linked to this card. Link a PR before deploying.",
            "deploy" when state == "closed" => $"PR #{link!.Number} was closed without merging. Reopen it or link a replacement PR.",
            _ when qaPassed == false => $"QA failed on {environment ?? "TEST"}.",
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
            _ when primary != null => FleetActor.Owner,
            "done" => FleetActor.Nobody,
            _ when reason != null && (!botAssigned || stage == "deploy") => FleetActor.Nobody,
            _ => FleetActor.Bot
        };
        return new(stage, actor, primary, reason, link?.CanonicalUrl, label);
    }

    // Use the same packet precedence as GitHub sync. Batch the reads for board and inbox.
    internal static async Task<Dictionary<int, FleetDecision>> ReadAsync(AppDbContext db, GitHubReadCache? cache,
        CancellationToken ct, int? taskId = null, int? projectId = null)
    {
        var links = await FleetPullLink.Links(db, taskId, projectId).ToDictionaryAsync(l => l.TaskId, l => l.Url, ct);
        var rows = await (from p in db.FleetCardPipelines.AsNoTracking()
            join t in db.Tasks on p.TaskId equals t.Id
            where (taskId == null || p.TaskId == taskId) && (projectId == null || p.ProjectId == projectId)
                && p.Stage != "done" && t.Status != WorkStatus.Done
            select new
            {
                p.TaskId, p.Stage, p.GitHubPrUrl, p.GitHubPrState, p.QaPassed, p.QaEnvironment,
                p.ReviewRecorded, p.ReviewVerdict, p.Reviewer, p.UpdatedAt, p.LastHandoffId,
                ReviewAt = db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Kind == FleetCardEventKinds.Review)
                    .Max(e => (DateTime?)e.CreatedAt),
                Handoffs = db.FleetTaskHandoffs.Where(h => h.TaskId == p.TaskId && h.PrUrl != null)
                    .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
                    .Select(h => new { h.Id, h.PrUrl, h.CreatedAt, h.Packet }).ToList(),
                AttachmentAt = db.TaskAttachments.Where(a => a.TaskItemId == p.TaskId && a.SourceUrl.Contains("/pull/"))
                    .Max(a => (DateTime?)a.CreatedAt),
                ExternalAt = db.ExternalWorkItemLinks.Where(a => a.TaskId == p.TaskId && a.State == ExternalLinkState.Active
                    && a.Url != null && a.Url.Contains("/pull/")).Max(a => (DateTime?)a.UpdatedAt),
                Approved = p.DeployApproved || t.Feature.Project.FleetMergedIsEnough,
                Mirror = (t.Description ?? "").Contains("**Open PR") ? t.Description : null,
                Bot = db.FleetWorkQueueItems.Any(i => i.TaskId == p.TaskId && (i.Status == "queued" || i.Status == "dispatched"))
                    || db.FleetTaskLeases.Any(l => l.TaskId == p.TaskId)
            }).ToListAsync(ct);
        return rows.ToDictionary(r => r.TaskId, r =>
        {
            var url = links.GetValueOrDefault(r.TaskId);
            if (r.Handoffs.FirstOrDefault() is { } latest && !r.Handoffs.Any(h => h.Packet)
                && !(r.AttachmentAt >= latest.CreatedAt || r.ExternalAt >= latest.CreatedAt))
                url = latest.PrUrl;
            url ??= MirroredDescription.PullRequestUrls(r.Mirror).FirstOrDefault() ?? r.GitHubPrUrl;
            // A later packet can replace the reviewed pull without clearing the verdict.
            var reviewedUrl = r.Handoffs.Where(h => h.CreatedAt <= (r.ReviewAt ?? r.UpdatedAt))
                .OrderByDescending(h => r.ReviewAt == null && h.Id == r.LastHandoffId)
                .Select(h => h.PrUrl).FirstOrDefault();
            var reviewed = r.ReviewRecorded && r.ReviewVerdict == FleetReviewVerdicts.Approved
                && !string.IsNullOrWhiteSpace(r.Reviewer) && !FleetHandoffPipelineService.IsBotActor(r.Reviewer)
                && FleetPullLink.Same(url, reviewedUrl);
            var state = r.GitHubPrUrl == null || FleetPullLink.Same(url, r.GitHubPrUrl)
                ? r.GitHubPrState?.ToLowerInvariant() : null;
            if (FleetPullLink.TryParse(url, out var link) && cache != null &&
                cache.TryGetFreshPull(link.Owner, link.Repo, link.Number, out var hit) && hit != null)
            {
                // A cached open response may predate the sync that recorded closure.
                if (state != "merged" && (state != "closed" || hit.State == "merged"))
                    state = hit.State;
            }
            return Decide(r.Stage, r.Bot, r.Approved, r.QaPassed, r.QaEnvironment, url, state, reviewed);
        });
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
    public string Chip => Decision?.DeployBlocked == true ? "Deploy blocked"
        : Held ? $"{(Stage is "qa" or "review" ? "In " : "")}{Summary} · {Lane}"
        : Stage == "deploy" ? "Awaiting deploy" : Summary;
    public string? Observation => Held && Machine != null
        ? $"{(Machine.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) ? Machine[3..] : Machine)} · {Lane}" : null;
    public string ChipText(FleetCardJourney journey) => journey.Status switch
    {
        // The adjacent worker bar shows the full reason and PR link.
        "stuck" when Decision?.DeployBlocked == true => Chip,
        "you" when !Held => journey.Text,
        "stuck" => $"{Chip} · {journey.Text}",
        _ when journey.ReworkingQaFailure => $"{Chip} · {journey.Text}",
        _ => Chip
    };

    public string Next => Decision switch
    {
        { StuckReason: { } reason } => reason + (Decision.Actor == FleetActor.Bot ? " " + BotNext : ""),
        { Primary: "approve" } => $"Review deployment for {Decision.PrLabel}.",
        { Primary: "review" } => $"Review {Decision.PrLabel}.",
        _ => BotNext
    };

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
