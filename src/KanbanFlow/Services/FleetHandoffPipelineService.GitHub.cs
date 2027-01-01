using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed partial class FleetHandoffPipelineService
{
    internal const string GitHubActor = FleetPullLink.SyncActor;

    internal async Task ReconcileGitHubAsync(int taskId, FleetPullLink link, GitHubFleetPull facts,
        FleetDeploymentStore deployments, CancellationToken ct)
    {
        // The final state of a PR can first arrive while the card is still in Review.
        // Apply it to every eligible stage, including when a prior poll stopped at a gate.
        for (var i = 0; i < 3; i++)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            FleetCardPipeline row;
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                if (!FleetPullLink.Same(await FleetPullLink.GetLinkedPrUrlAsync(db, taskId, ct), link.CanonicalUrl))
                    return; // The runner replaced the packet while GitHub was being read.
                row = await RequirePipelineAsync(db, taskId, ct);
                if (row.Stage == FleetPipelineStages.Done) return;
                await RecordGitHubObservationsAsync(db, row, link, facts, ct);
                await transaction.CommitAsync(ct);
            }
            if (row.Stage == FleetWorkQueueStages.Build || facts.State is "closed" or "draft") return;

            if (facts.Review?.Verdict == FleetReviewVerdicts.Changes || facts.Checks == "fail" && row.Stage != FleetWorkQueueStages.Review)
            {
                var reason = facts.Review?.Verdict == FleetReviewVerdicts.Changes
                    ? $"GitHub review requested changes on {link.CanonicalUrl}." : $"Required checks failed on {link.CanonicalUrl}.";
                await ReturnToBuildAsync(taskId, reason, GitHubActor, ct, comment: false);
                return;
            }
            if (!row.ReviewRecorded || row.ReviewVerdict is not (FleetReviewVerdicts.Approved or FleetReviewVerdicts.Automated))
            {
                if (row.Stage != FleetWorkQueueStages.Review)
                {
                    await ReleaseCurrentLeaseAsync(taskId, ct);
                    await FinishStageAndEnqueueNextAsync(db, row, FleetWorkQueueStages.Review, GitHubActor, ct);
                }
                return;
            }
            if (row.Stage == FleetWorkQueueStages.Deploy && row.QaPassed != true)
            {
                await ReleaseCurrentLeaseAsync(taskId, ct);
                await FinishStageAndEnqueueNextAsync(db, row, FleetWorkQueueStages.Qa, GitHubActor, ct);
                return;
            }
            if (row.Stage == FleetWorkQueueStages.Qa && row.QaPassed != true) return;
            if (row.Stage == FleetWorkQueueStages.Deploy)
            {
                if (facts.State != "merged" || facts.MergeSha == null) return;
                await deployments.VerifyPendingAsync(taskId, ct);
            }
            try
            {
                await AdvanceAsync(taskId, new(GitHubActor, Environment: "TEST"), link.CanonicalUrl, ct);
            }
            catch (Exception ex) when (ex is ValidationException or DefinitionOfDoneNotMetException)
            {
                return; // Missing packet, deployment, approval or acceptance checks. Retry next poll.
            }
        }
    }

    private async Task RecordGitHubObservationsAsync(AppDbContext db, FleetCardPipeline row,
        FleetPullLink link, GitHubFleetPull facts, CancellationToken ct)
    {
        var newLink = !FleetPullLink.Same(row.GitHubPrUrl, link.CanonicalUrl);
        var newHead = newLink || row.GitHubHeadSha != facts.HeadSha;
        var reference = $"PR #{link.Number}";
        var notes = new List<(string Kind, string Message)>();
        if (newLink)
            notes.Add((FleetCardEventKinds.PrOpened, $"{reference} opened. {link.CanonicalUrl}"));
        if (newLink || row.GitHubPrState != facts.State || row.MergeSha != facts.MergeSha)
        {
            if (facts.State == "merged") notes.Add((FleetCardEventKinds.Merged, $"{reference} merged" + (facts.MergeSha == null ? "." : $" at {facts.MergeSha}.")));
            if (facts.State == "closed") notes.Add((FleetCardEventKinds.PrClosed, $"{reference} closed without merging."));
            if (!newLink && facts.State == "open" && row.GitHubPrState == "closed") notes.Add((FleetCardEventKinds.Status, $"{reference} reopened."));
        }
        var review = facts.Review;
        if (review != null && (newHead || row.GitHubReviewId != review.Id || row.GitHubReview != review.Verdict))
        {
            var label = review.Automated ? "automated review" : "review";
            var verdict = review.Verdict switch
            {
                FleetReviewVerdicts.Approved => "approved",
                FleetReviewVerdicts.Changes => "requested changes",
                _ => "commented"
            };
            notes.Add((FleetCardEventKinds.Review, $"{reference} {label} by {review.Login} {verdict}." +
                (string.IsNullOrWhiteSpace(review.Comment) ? "" : $"\n\n{review.Comment}")));
        }
        if (review == null && !newLink && row.GitHubReview != null)
            notes.Add((FleetCardEventKinds.Review, $"{reference} has no current review verdict for {facts.HeadSha}."));
        if (newHead || row.GitHubChecks != facts.Checks)
        {
            var summary = facts.Checks switch
            {
                "pass" => "passed", "fail" => "failed", "pending" => "pending",
                "none" => "none configured", _ => "unavailable"
            };
            notes.Add((FleetCardEventKinds.Checks, $"{reference} required checks for {facts.HeadSha}: {summary}."));
        }

        // A replacement PR or head cannot inherit approval, QA, or deployment consent.
        if (newHead && row.GitHubPrUrl != null)
        {
            ApplyReview(row, null, null, null);
            ApplyQa(row, null, null);
            row.DeployApproved = false;
            row.DeployApprovedAt = null;
            row.DeployApprovedBy = null;
        }
        // While rework is queued the stored GitHub observations are still visible,
        // but the build dispatch owns the next handoff to Review.
        if (row.Stage != FleetWorkQueueStages.Build)
        {
            if (review?.Verdict is FleetReviewVerdicts.Approved or FleetReviewVerdicts.Changes)
                ApplyReview(row, review.Verdict, review.Comment, review.Login);
            else if (review?.Verdict == FleetReviewVerdicts.Automated)
            {
                // A bot comment records the automated review. A human can still supply
                // the formal approval before Done, even after this moves into QA.
                if (row.ReviewVerdict != FleetReviewVerdicts.Approved || row.GitHubReview == FleetReviewVerdicts.Approved)
                    ApplyReview(row, review.Verdict, review.Comment, review.Login);
            }
            else if (row.GitHubReview != null && row.ReviewVerdict == row.GitHubReview)
                ApplyReview(row, null, null, null);
            if (row.Stage is FleetWorkQueueStages.Qa or FleetWorkQueueStages.Deploy)
            {
                if (facts.Checks is "pass" or "fail")
                    ApplyQa(row, facts.Checks == "pass", $"{reference} required checks {facts.Checks} on {facts.HeadSha}.");
                else if (row.GitHubChecks is "pass" or "fail" || facts.Checks == "pending")
                    ApplyQa(row, null, null);
            }
        }
        row.GitHubPrUrl = link.CanonicalUrl;
        row.GitHubHeadSha = facts.HeadSha;
        row.GitHubPrState = facts.State;
        row.GitHubChecks = facts.Checks;
        row.GitHubReview = review?.Verdict;
        row.GitHubReviewId = review?.Id;
        row.MergeSha = facts.MergeSha;
        if (db.ChangeTracker.HasChanges()) row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        foreach (var (kind, message) in notes)
        {
            // Runners already record the opening in the Fleet timeline when they post
            // the handoff. The ordinary card still needs its readable milestone comment.
            var alreadyOpened = kind == FleetCardEventKinds.PrOpened && (await db.FleetCardEvents
                .Where(e => e.TaskId == row.TaskId && e.Kind == FleetCardEventKinds.PrOpened)
                .Select(e => e.Detail).ToListAsync(ct)).Any(url => FleetPullLink.Same(link.CanonicalUrl, url));
            if (!alreadyOpened)
                db.FleetCardEvents.Add(new FleetCardEvent { TaskId = row.TaskId, Actor = GitHubActor, Kind = kind,
                    Message = message, Detail = link.CanonicalUrl, CreatedAt = clock.GetUtcNow().UtcDateTime });
            await TaskService.AddCommentInContextAsync(db, row.TaskId, message, GitHubActor, CommentType.Verification, GitHubActor, ct);
        }
        await db.SaveChangesWithAuditAsync(GitHubActor, ct);
    }
}
