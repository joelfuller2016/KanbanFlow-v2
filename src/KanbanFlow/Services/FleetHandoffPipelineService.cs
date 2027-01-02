using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetCardBriefWrite(
    string? Goal, string? FilesToTouch, string? TestPlan, string? DoneWhen, string? Actor);

public sealed record FleetCardBriefView(
    int TaskId, string Goal, string FilesToTouch, string TestPlan, string DoneWhen,
    string UpdatedBy, DateTime UpdatedAt);

public sealed record FleetCardPipelineView(
    int TaskId, int ProjectId, string Stage, string? PreferredMachineId, string? WorktreePath,
    string? Branch, int? LastHandoffId, bool ReviewRecorded, string? ReviewVerdict, string? ReviewNotes,
    string? Reviewer, string? QaEnvironment, bool? QaPassed, string? QaFindings, bool DeployApproved,
    string? DeployApprovedBy, DateTime? DeployApprovedAt, string? GitHubPrUrl = null, string? GitHubPrState = null,
    string? GitHubHeadSha = null, string? GitHubReview = null, string? GitHubChecks = null, string? MergeSha = null);

public sealed record FleetCardBriefBundle(
    int TaskId, string TaskName, FleetCardBriefView? Brief, FleetHandoffView? Packet, FleetCardPipelineView? Pipeline,
    IReadOnlyList<FleetDeployment>? Deployments = null);

public sealed record FleetReviewWrite(string? Reviewer, string? Verdict, string? Notes, string? Actor);

public sealed record FleetQaWrite(string? Environment, bool? Passed, string? Findings, string? Actor);

public sealed record FleetDeployApproveWrite(string? Actor, bool OwnerApproved = false);

public sealed record FleetAdvanceWrite(string? Actor, string? Outcome = null, string? Notes = null, string? Environment = null);

public sealed record FleetCleanupView(string MachineId, IReadOnlyList<FleetCleanupItemView> Items);

public sealed record FleetCleanupItemView(int Id, int TaskId, string? WorktreePath, string? Branch, DateTime CreatedAt);

public sealed record FleetProjectPipelineView(int ProjectId, IReadOnlyList<FleetProjectPipelineCardView> Cards);

public sealed record FleetProjectPipelineCardView(
    int TaskId, string TaskName, string Stage, string Status, string? Role, string? Lane,
    string? MachineId, string? PrUrl, string CardStatus, bool NeedsOwner, string? NeedsOwnerReason,
    string? LastStatus, DateTime? LastStatusAt, string? LastStatusActor);

/// <summary>
/// Enforces the Fleet handoff pipeline: briefs, packets, stage gates, deploy approval,
/// same-machine preference data, and worktree cleanup instructions.
/// </summary>
public sealed partial class FleetHandoffPipelineService(
    IDbContextFactory<AppDbContext> factory,
    FleetHandoffStore handoffs,
    FleetWorkQueueStore queue,
    FleetLeaseStore leases,
    ITaskService tasks,
    TimeProvider clock,
    FleetCardEventStore events, GitHubReadCache? github = null)
{
    public const double DiskLowFreeGiB = 5;

    public async Task<FleetCardBriefBundle> GetBriefBundleAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        var brief = await db.FleetCardBriefs.AsNoTracking().FirstOrDefaultAsync(b => b.TaskId == taskId, ct);
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        var packet = await LatestPacketAsync(db, taskId, ct);
        var deployments = await db.FleetDeployments.AsNoTracking().Where(d => d.TaskId == taskId)
            .OrderByDescending(d => d.ReceivedAt).ThenByDescending(d => d.Id).ToListAsync(ct);
        return new(task.Id, task.Name, brief is null ? null : ToBrief(brief), packet, pipeline is null ? null : ToPipeline(pipeline), deployments);
    }

    public async Task<FleetProjectPipelineView> ListProjectPipelineAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var mergedIsEnough = await db.Projects.Where(p => p.Id == projectId)
            .Select(p => (bool?)p.FleetMergedIsEnough).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Project {projectId} was not found.");

        var pipelines = await db.FleetCardPipelines.AsNoTracking()
            .Where(p => p.ProjectId == projectId)
            .OrderBy(p => p.TaskId)
            .ToListAsync(ct);
        if (pipelines.Count == 0)
            return new(projectId, []);

        var taskIds = pipelines.Select(p => p.TaskId).ToArray();
        var tasksById = await db.Tasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, ct);
        var queueItems = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(i => i.ProjectId == projectId && taskIds.Contains(i.TaskId)
                && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched))
            .ToListAsync(ct);
        var queueByTask = queueItems
            .GroupBy(i => i.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.UpdatedAt).ThenByDescending(i => i.Id).First());
        var leases = await db.FleetTaskLeases.AsNoTracking()
            .Where(l => taskIds.Contains(l.TaskId))
            .ToDictionaryAsync(l => l.TaskId, ct);
        var packets = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => taskIds.Contains(h.TaskId) && h.Packet)
            .ToListAsync(ct);
        var packetByTask = packets
            .GroupBy(h => h.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id).First());
        var lastStatus = await events.LatestStatusByTaskAsync(taskIds, ct);

        var cards = new List<FleetProjectPipelineCardView>(pipelines.Count);
        foreach (var pipeline in pipelines)
        {
            tasksById.TryGetValue(pipeline.TaskId, out var task);
            queueByTask.TryGetValue(pipeline.TaskId, out var item);
            leases.TryGetValue(pipeline.TaskId, out var lease);
            packetByTask.TryGetValue(pipeline.TaskId, out var packet);
            lastStatus.TryGetValue(pipeline.TaskId, out var latest);
            var stage = NormalizePipelineStage(pipeline.Stage);
            var status = item?.Status
                ?? (string.Equals(stage, FleetPipelineStages.Done, StringComparison.Ordinal) ? FleetWorkQueueStatuses.Done : FleetWorkQueueStatuses.Queued);
            var (needsOwner, reason) = NeedsOwner(task, pipeline, stage, mergedIsEnough);
            cards.Add(new(
                pipeline.TaskId,
                task?.Name ?? $"#{pipeline.TaskId}",
                stage,
                status,
                item?.Role ?? (string.Equals(stage, FleetPipelineStages.Done, StringComparison.Ordinal) ? null : FleetPipelineStages.RoleFor(stage)),
                lease?.LaneId ?? item?.DispatchedLaneId ?? item?.TargetLaneId,
                lease?.MachineId ?? item?.DispatchedMachineId ?? pipeline.PreferredMachineId,
                packet?.PrUrl,
                task?.Status.ToString() ?? "",
                needsOwner,
                reason,
                latest?.Message,
                latest?.CreatedAt,
                latest?.Actor));
        }

        return new(projectId, cards);
    }

    public async Task<FleetCardBriefView> SaveBriefAsync(int taskId, FleetCardBriefWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var goal = FleetCoordination.RequireAuthoredText(write.Goal, "Goal", 8_000);
        var files = FleetCoordination.RequireAuthoredText(write.FilesToTouch, "Files to touch", 8_000);
        var test = FleetCoordination.RequireAuthoredText(write.TestPlan, "Test", 8_000);
        var doneWhen = FleetCoordination.RequireAuthoredText(write.DoneWhen, "Done when", 8_000);
        var actor = Actor(write.Actor);

        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        var row = await db.FleetCardBriefs.FirstOrDefaultAsync(b => b.TaskId == taskId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (row is null)
        {
            row = new FleetCardBrief
            {
                TaskId = taskId,
                Goal = goal,
                FilesToTouch = files,
                TestPlan = test,
                DoneWhen = doneWhen,
                UpdatedBy = actor,
                UpdatedAt = now
            };
            db.FleetCardBriefs.Add(row);
        }
        else
        {
            row.Goal = goal;
            row.FilesToTouch = files;
            row.TestPlan = test;
            row.DoneWhen = doneWhen;
            row.UpdatedBy = actor;
            row.UpdatedAt = now;
        }
        await db.SaveChangesWithAuditAsync(actor, ct);
        await events.SyncChecklistFromBriefAsync(taskId, doneWhen, ct);
        return ToBrief(row);
    }

    public async Task EnsureBuildBriefAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await HasCompleteBriefAsync(db, taskId, ct))
            throw new ValidationException(
                $"Card {taskId} needs a brief before it can be queued for build: goal, files to touch, test, and done-when.");
    }

    public async Task EnsurePipelineAsync(int taskId, int projectId, string stage, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (row is null)
        {
            db.FleetCardPipelines.Add(new FleetCardPipeline
            {
                TaskId = taskId,
                ProjectId = projectId,
                Stage = stage,
                UpdatedAt = now
            });
            await db.SaveChangesWithAuditAsync("fleet-pipeline", ct);
            return;
        }

        if (!string.Equals(row.Stage, stage, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(row.Stage, FleetPipelineStages.Done, StringComparison.OrdinalIgnoreCase))
        {
            row.Stage = stage;
            row.UpdatedAt = now;
            await db.SaveChangesWithAuditAsync("fleet-pipeline", ct);
        }
    }

    public async Task<bool> IsPipelineCardAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.FleetCardPipelines.AsNoTracking().AnyAsync(p => p.TaskId == taskId, ct);
    }

    public async Task<FleetHandoffView> SavePacketAsync(int taskId, FleetHandoffWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var saved = await handoffs.CreateAsync(taskId, write with { Packet = true }, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline != null)
        {
            pipeline.LastHandoffId = saved.Id;
            pipeline.PreferredMachineId = saved.MachineId ?? pipeline.PreferredMachineId;
            pipeline.WorktreePath = saved.WorktreePath ?? pipeline.WorktreePath;
            pipeline.Branch = saved.Branch ?? pipeline.Branch;
            pipeline.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesWithAuditAsync(saved.AgentName, ct);
        }
        await events.TryRecordAsync(
            taskId, FleetCardEventKinds.Packet, saved.AgentName,
            $"Handoff packet posted for {saved.Stage ?? "pipeline"}: {saved.Summary}",
            saved.MachineId, saved.AgentName, saved.PrUrl, ct);
        await events.RecordPrOpenedAsync(taskId, saved.PrUrl, saved.AgentName, saved.MachineId, ct);
        return saved;
    }

    public async Task<bool> HasCompletedPacketAsync(int taskId, CancellationToken ct = default)
    {
        if (!await IsPipelineCardAsync(taskId, ct)) return false;
        try
        {
            await EnsureReleaseAllowedAsync(taskId, ct);
            return true;
        }
        catch (ValidationException)
        {
            return false;
        }
    }

    public async Task EnsureReleaseAllowedAsync(int taskId, CancellationToken ct = default)
    {
        if (!await IsPipelineCardAsync(taskId, ct)) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstAsync(p => p.TaskId == taskId, ct);
        if (string.Equals(pipeline.Stage, FleetPipelineStages.Done, StringComparison.OrdinalIgnoreCase))
            return;
        var packet = await LatestPacketAsync(db, taskId, ct);
        if (packet is null || string.IsNullOrWhiteSpace(packet.PrUrl))
            throw new ValidationException("A handoff packet with a PR link is required before this stage can advance.");
        if (!string.IsNullOrWhiteSpace(packet.Stage)
            && !string.Equals(packet.Stage, pipeline.Stage, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException($"The latest handoff packet is for stage {packet.Stage}, not {pipeline.Stage}.");
    }

    public async Task EnsureReviewMoveAllowedAsync(AppDbContext db, int taskId, CancellationToken ct = default)
    {
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null) return;
        var packet = await LatestPacketAsync(db, taskId, ct);
        if (packet is null || string.IsNullOrWhiteSpace(packet.PrUrl))
            throw new ValidationException("A handoff packet and a PR link are required before this card can move to Review.");
        var hasPrLink = await db.TaskAttachments.AsNoTracking()
            .AnyAsync(a => a.TaskItemId == taskId && a.SourceUrl != null && a.SourceUrl.Contains("/pull/"), ct);
        if (!hasPrLink && string.IsNullOrWhiteSpace(packet.PrUrl))
            throw new ValidationException("A PR link is required before this card can move to Review.");
    }

    public async Task<FleetCardPipelineView> RecordReviewAsync(int taskId, FleetReviewWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var reviewer = FleetCoordination.RequireText(write.Reviewer ?? write.Actor, "Reviewer", 200);
        var verdict = (write.Verdict ?? "").Trim().ToLowerInvariant();
        if (verdict is not (FleetReviewVerdicts.Approved or FleetReviewVerdicts.Changes or "approve" or "changes-requested" or "changes_requested"))
            throw new ValidationException("verdict must be approved or changes.");
        if (verdict is "approve") verdict = FleetReviewVerdicts.Approved;
        if (verdict is "changes-requested" or "changes_requested") verdict = FleetReviewVerdicts.Changes;
        var notes = FleetCoordination.OptionalAuthoredText(write.Notes, "Review notes", 20_000);
        if (verdict == FleetReviewVerdicts.Changes && string.IsNullOrWhiteSpace(notes))
            throw new ValidationException("Review changes require notes.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await RequirePipelineAsync(db, taskId, ct);
        var followingAutomatedReview = pipeline.GitHubReview == FleetReviewVerdicts.Automated
            && pipeline.Stage is FleetWorkQueueStages.Qa or FleetWorkQueueStages.Deploy;
        if (!followingAutomatedReview && !string.Equals(pipeline.Stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("A review can be recorded only while the card is in the review stage.");
        ApplyReview(pipeline, verdict, notes, reviewer);
        pipeline.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesWithAuditAsync(Actor(write.Actor ?? reviewer), ct);

        if (verdict == FleetReviewVerdicts.Changes)
            await ReturnToBuildAsync(taskId, notes ?? "Review requested changes.", Actor(write.Actor ?? reviewer), ct);

        await events.TryRecordAsync(
            taskId, FleetCardEventKinds.Review, Actor(write.Actor ?? reviewer),
            string.IsNullOrWhiteSpace(notes) ? $"Review {verdict}." : $"Review {verdict}: {notes}",
            null, null, verdict, ct);
        return ToPipeline(await ReloadPipelineAsync(taskId, ct));
    }

    public async Task<FleetCardPipelineView> RecordQaAsync(int taskId, FleetQaWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var environment = FleetCoordination.RequireText(write.Environment, "QA environment", 40);
        if (!IsTestEnvironment(environment))
            throw new ValidationException("QA runs on TEST only.");
        if (write.Passed is null)
            throw new ValidationException("passed is required.");
        var findings = FleetCoordination.OptionalAuthoredText(write.Findings, "QA findings", 20_000);
        if (write.Passed == false && string.IsNullOrWhiteSpace(findings))
            throw new ValidationException("A QA failure requires findings.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await RequirePipelineAsync(db, taskId, ct);
        if (!string.Equals(pipeline.Stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("QA can be recorded only while the card is in the QA stage.");
        ApplyQa(pipeline, write.Passed, findings);
        pipeline.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesWithAuditAsync(Actor(write.Actor), ct);

        var repo = write.Passed == false
            ? await FleetRepoResolver.ResolveForTaskAsync(db, taskId, ct)
            : null;
        if (write.Passed == false)
            await ReturnToBuildAsync(taskId, FleetQaResult.WithRepo(findings ?? "QA failed.", repo), Actor(write.Actor), ct);

        var qaMessage = write.Passed switch
        {
            false => FleetQaResult.FailureMessage(findings!, repo),
            true when string.IsNullOrWhiteSpace(findings) => "QA passed on TEST.",
            true when findings.StartsWith("QA not applicable", StringComparison.OrdinalIgnoreCase) => findings,
            _ => $"QA passed on TEST: {findings}"
        };
        await events.TryRecordAsync(taskId, FleetCardEventKinds.Qa, Actor(write.Actor), qaMessage, null, null, write.Passed == true ? "pass" : "fail", ct);
        return ToPipeline(await ReloadPipelineAsync(taskId, ct));
    }

    public async Task<FleetCardPipelineView> ApproveDeployAsync(int taskId, FleetDeployApproveWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct);
        // Serialize the decision with GitHub sync so closure cannot race the approval write.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var pipeline = await ApproveDeployInContextAsync(db, taskId, write, ct);
        await db.SaveChangesWithAuditAsync(pipeline.DeployApprovedBy!, ct);
        await transaction.CommitAsync(ct);
        return ToPipeline(pipeline);
    }

    internal async Task<FleetCardPipeline> ApproveDeployInContextAsync(AppDbContext db, int taskId,
        FleetDeployApproveWrite write, CancellationToken ct)
    {
        if (!write.OwnerApproved)
            throw new ValidationException("Deploy approval requires the owner's Approve deploy action.");
        var actor = Actor(write.Actor);
        if (IsBotActor(actor))
            throw new ValidationException("Bots can never self-approve deploy.");
        var pipeline = await RequirePipelineAsync(db, taskId, ct);
        if (!string.Equals(pipeline.Stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Deploy can be approved only while the card is in the deploy stage.");
        var decision = (await FleetDecision.ReadAsync(db, github, ct, taskId)).GetValueOrDefault(taskId);
        if (decision == null || decision.StuckReason != null)
            throw new ValidationException(decision?.StuckReason ?? "This card is no longer awaiting deployment.");
        pipeline.DeployApproved = true;
        pipeline.DeployApprovedBy = actor;
        pipeline.DeployApprovedAt = clock.GetUtcNow().UtcDateTime;
        pipeline.UpdatedAt = pipeline.DeployApprovedAt.Value;
        db.FleetCardEvents.Add(new FleetCardEvent
        {
            TaskId = taskId, Kind = FleetCardEventKinds.DeployApproved, Actor = actor,
            Message = $"Deploy approved by {actor}.", CreatedAt = pipeline.UpdatedAt
        });
        return pipeline;
    }

    public Task<FleetCardPipelineView> AdvanceAsync(int taskId, FleetAdvanceWrite write, CancellationToken ct = default) =>
        AdvanceAsync(taskId, write, null, ct);

    private async Task<FleetCardPipelineView> AdvanceAsync(int taskId, FleetAdvanceWrite write, string? observedPr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var actor = Actor(write.Actor);
        if (observedPr is null)
            await EnsureReleaseAllowedAsync(taskId, ct);

        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await RequirePipelineAsync(db, taskId, ct);
        var stage = pipeline.Stage;
        var packet = await LatestPacketAsync(db, taskId, ct)
            ?? throw new ValidationException("A handoff packet is required before advancing the stage.");
        // GitHub evidence is the handoff for the later stages. Keep the original completed
        // packet and require its PR to match before using it across those stages.
        if (observedPr is not null && (stage == FleetWorkQueueStages.Build
            || !FleetPullLink.Same(packet.PrUrl, observedPr) || !FleetPullLink.Same(pipeline.GitHubPrUrl, observedPr)))
            throw new ValidationException("The GitHub evidence does not match this stage's handoff PR.");

        if (string.Equals(stage, FleetWorkQueueStages.Build, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureReviewMoveAllowedAsync(db, taskId, ct);
            await FinishStageAndEnqueueNextAsync(db, pipeline, FleetWorkQueueStages.Review, actor, ct);
        }
        else if (string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
        {
            if (!pipeline.ReviewRecorded)
                throw new ValidationException("A Codex or other review must be recorded before leaving Review.");
            if (string.Equals(pipeline.ReviewVerdict, FleetReviewVerdicts.Changes, StringComparison.OrdinalIgnoreCase))
            {
                await ReturnToBuildAsync(taskId, pipeline.ReviewNotes ?? "Review requested changes.", actor, ct);
                return ToPipeline(await ReloadPipelineAsync(taskId, ct));
            }
            await FinishStageAndEnqueueNextAsync(db, pipeline, FleetWorkQueueStages.Qa, actor, ct);
        }
        else if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
        {
            var environment = write.Environment ?? packet.Environment ?? pipeline.QaEnvironment;
            if (!IsTestEnvironment(environment))
                throw new ValidationException("QA runs on TEST only.");
            if (pipeline.QaPassed is null)
                throw new ValidationException("QA must be recorded before leaving the QA stage.");
            if (pipeline.QaPassed == false)
            {
                var repo = await FleetRepoResolver.ResolveForTaskAsync(db, taskId, ct);
                await ReturnToBuildAsync(taskId, FleetQaResult.WithRepo(pipeline.QaFindings ?? "QA failed.", repo), actor, ct);
                return ToPipeline(await ReloadPipelineAsync(taskId, ct));
            }
            await FinishStageAndEnqueueNextAsync(db, pipeline, FleetWorkQueueStages.Deploy, actor, ct);
        }
        else if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
        {
            if (IsBotActor(actor) && string.Equals(actor, pipeline.DeployApprovedBy, StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("Bots can never self-approve deploy.");
            // Check Done gates before releasing the lease. Release with Advance marks the
            // queue item Done, so a later rejection would leave the deploy dispatch gone.
            await EnsureAdvanceToDoneAllowedAsync(db, taskId, ct);
            await tasks.ChangeStatusAsync(taskId, WorkStatus.Done, actor, ct);
            await ReleaseCurrentLeaseAsync(taskId, ct);
            await CompleteAsync(taskId, actor, ct);
        }
        else
        {
            throw new ValidationException($"Card {taskId} is not in an advanceable Fleet stage.");
        }

        return ToPipeline(await ReloadPipelineAsync(taskId, ct));
    }

    internal async Task<bool> TryAdvanceReleasedPacketAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var row = await db.FleetCardPipelines.SingleOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (row is null || row.Stage is not (FleetWorkQueueStages.Build or FleetWorkQueueStages.Review))
            return false;
        var packet = await LatestPacketAsync(db, taskId, ct);
        if (string.IsNullOrWhiteSpace(packet?.PrUrl) ||
            (!string.IsNullOrWhiteSpace(packet.Stage) && !string.Equals(packet.Stage, row.Stage, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (row.Stage == FleetWorkQueueStages.Review &&
            (!row.ReviewRecorded || row.ReviewVerdict == FleetReviewVerdicts.Changes))
            return false;
        var next = row.Stage == FleetWorkQueueStages.Build ? FleetWorkQueueStages.Review : FleetWorkQueueStages.Qa;
        await FinishStageAndEnqueueNextAsync(db, row, next, "fleet-release", ct);
        return true;
    }

    public async Task OnReleasedAsync(int taskId, CancellationToken ct = default)
    {
        if (!await IsPipelineCardAsync(taskId, ct)) return;
        try
        {
            await AdvanceAsync(taskId, new("fleet-release"), ct);
        }
        catch (Exception ex) when (ex is ValidationException or DefinitionOfDoneNotMetException)
        {
            // Packet is present, but a later gate is not yet satisfied. Requeue the same stage.
            await RequeueCurrentStageAsync(taskId, ct);
            await queue.RestoreStatusAfterIncompleteReleaseAsync(taskId, ct);
        }
    }

    public async Task CompleteAsync(int taskId, string? actor, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null) return;
        var now = clock.GetUtcNow().UtcDateTime;
        pipeline.Stage = FleetPipelineStages.Done;
        pipeline.UpdatedAt = now;
        if (!string.IsNullOrWhiteSpace(pipeline.PreferredMachineId)
            && (!string.IsNullOrWhiteSpace(pipeline.WorktreePath) || !string.IsNullOrWhiteSpace(pipeline.Branch)))
        {
            var already = await db.FleetCleanupItems.AnyAsync(c => c.TaskId == taskId && c.ConsumedAt == null, ct);
            if (!already)
            {
                db.FleetCleanupItems.Add(new FleetCleanupItem
                {
                    MachineId = pipeline.PreferredMachineId,
                    TaskId = taskId,
                    WorktreePath = pipeline.WorktreePath,
                    Branch = pipeline.Branch,
                    CreatedAt = now
                });
            }
        }
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        await queue.OnCardFinishedAsync(taskId, ct);
        await events.TryRecordAsync(taskId, FleetCardEventKinds.Status, Actor(actor), "Fleet pipeline completed. Card marked Done.", pipeline.PreferredMachineId, null, null, ct);
    }

    public async Task<FleetCleanupView> ListCleanupAsync(string machineId, CancellationToken ct = default)
    {
        var id = FleetAssignmentStore.NormalizeMachineId(machineId);
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.FleetCleanupItems.AsNoTracking()
            .Where(c => c.MachineId == id && c.ConsumedAt == null)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .ToListAsync(ct);
        return new(id, rows.Select(c => new FleetCleanupItemView(c.Id, c.TaskId, c.WorktreePath, c.Branch, c.CreatedAt)).ToArray());
    }

    public async Task<FleetCleanupView> ConsumeCleanupAsync(string machineId, CancellationToken ct = default)
    {
        var view = await ListCleanupAsync(machineId, ct);
        if (view.Items.Count == 0) return view;
        await using var db = await factory.CreateDbContextAsync(ct);
        var ids = view.Items.Select(i => i.Id).ToArray();
        var rows = await db.FleetCleanupItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var row in rows)
            row.ConsumedAt = now;
        await db.SaveChangesWithAuditAsync(view.MachineId, ct);
        foreach (var item in view.Items)
            await events.TryRecordAsync(item.TaskId, FleetCardEventKinds.Cleanup, view.MachineId, "Cleanup done: worktree and branch removed.", view.MachineId, null, item.WorktreePath, ct);
        return view;
    }

    public static bool IsBotActor(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor)) return false;
        var value = actor.Trim();
        if (value.Contains('/', StringComparison.Ordinal)) return true;
        if (value.StartsWith("pc:", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.StartsWith("bot", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Contains("codex", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Contains("claude", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value, "fleet-assign", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value, "fleet-release", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsDiskLow(double? freeDiskGiB, bool? reported = null) =>
        reported == true || (freeDiskGiB is double free && free < DiskLowFreeGiB);

    private async Task FinishStageAndEnqueueNextAsync(
        AppDbContext db, FleetCardPipeline pipeline, string nextStage, string actor, CancellationToken ct)
    {
        pipeline.Stage = nextStage;
        pipeline.ReviewRecorded = nextStage != FleetWorkQueueStages.Review && pipeline.ReviewRecorded;
        if (nextStage == FleetWorkQueueStages.Qa)
        {
            pipeline.QaPassed = null;
            pipeline.QaFindings = null;
            pipeline.QaEnvironment = null;
        }
        if (nextStage == FleetWorkQueueStages.Deploy)
        {
            pipeline.DeployApproved = false;
            pipeline.DeployApprovedBy = null;
            pipeline.DeployApprovedAt = null;
        }
        if (nextStage == FleetWorkQueueStages.Review)
        {
            pipeline.ReviewRecorded = false;
            pipeline.ReviewVerdict = null;
            pipeline.ReviewNotes = null;
            pipeline.Reviewer = null;
        }
        pipeline.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await queue.SaveStageAndEnqueueAsync(db, pipeline, actor, ct);
    }

    private async Task ReturnToBuildAsync(int taskId, string notes, string actor, CancellationToken ct, bool comment = true)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await RequirePipelineAsync(db, taskId, ct);
        pipeline.Stage = FleetWorkQueueStages.Build;
        pipeline.ReviewRecorded = false;
        pipeline.ReviewVerdict = null;
        pipeline.DeployApproved = false;
        pipeline.DeployApprovedBy = null;
        pipeline.DeployApprovedAt = null;
        pipeline.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await queue.SaveStageAndEnqueueAsync(db, pipeline, actor, ct);
        if (comment)
            await tasks.AddCommentAsync(taskId, notes, actor, CommentType.Handoff, actor, ct);
        await events.TryRecordAsync(taskId, FleetCardEventKinds.Requeued, actor, $"Requeued for build: {notes}", pipeline.PreferredMachineId, null, null, ct);
    }

    private static async Task EnsureAdvanceToDoneAllowedAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        await FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, ct);
        var unmet = await db.AcceptanceCriteria
            .Where(c => c.TaskItemId == taskId && !c.Completed)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .Select(c => c.Text)
            .ToListAsync(ct);
        if (unmet.Count > 0)
            throw new DefinitionOfDoneNotMetException(taskId, unmet);
    }

    private async Task ReleaseCurrentLeaseAsync(int taskId, CancellationToken ct)
    {
        var lease = await leases.GetAsync(taskId, ct);
        if (lease is null) return;
        await leases.ReleaseAsync(taskId, new(lease.MachineId, lease.LaneId, Advance: true), ct);
    }

    private async Task RequeueCurrentStageAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null || string.Equals(pipeline.Stage, FleetPipelineStages.Done, StringComparison.OrdinalIgnoreCase))
            return;
        await queue.OnCardFinishedAsync(taskId, ct);
        await queue.EnqueueAtTopAsync(
            pipeline.ProjectId, taskId, pipeline.Stage, FleetPipelineStages.RoleFor(pipeline.Stage),
            pipeline.LastHandoffId, pipeline.PreferredMachineId, "fleet-pipeline", ct);
        await queue.RestoreStatusAfterIncompleteReleaseAsync(taskId, ct);
    }

    private static async Task<bool> HasCompleteBriefAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var brief = await db.FleetCardBriefs.AsNoTracking().FirstOrDefaultAsync(b => b.TaskId == taskId, ct);
        return brief != null
            && !string.IsNullOrWhiteSpace(brief.Goal)
            && !string.IsNullOrWhiteSpace(brief.FilesToTouch)
            && !string.IsNullOrWhiteSpace(brief.TestPlan)
            && !string.IsNullOrWhiteSpace(brief.DoneWhen);
    }

    private static async Task<FleetHandoffView?> LatestPacketAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var row = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => h.TaskId == taskId && h.Packet)
            .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new FleetHandoffView(
            row.Id, row.TaskId, row.MachineId, row.AgentName, row.Provider, row.Summary,
            row.NextStep, row.Branch, row.PrUrl, row.IssueUrl, row.Status, row.CreatedAt,
            row.WorktreePath, row.TestsRun, row.WhatsLeft, row.Risks, row.HowToVerify,
            row.DriveNotesUrl, row.Stage, row.Outcome, row.Environment, row.Packet);
    }

    private static async Task<FleetCardPipeline> RequirePipelineAsync(AppDbContext db, int taskId, CancellationToken ct) =>
        await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct)
        ?? throw new ValidationException($"Card {taskId} is not in the Fleet handoff pipeline.");

    private async Task<FleetCardPipeline> ReloadPipelineAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await RequirePipelineAsync(db, taskId, ct);
    }

    private static FleetCardBriefView ToBrief(FleetCardBrief brief) =>
        new(brief.TaskId, brief.Goal, brief.FilesToTouch, brief.TestPlan, brief.DoneWhen, brief.UpdatedBy, brief.UpdatedAt);

    private static FleetCardPipelineView ToPipeline(FleetCardPipeline pipeline) =>
        new(pipeline.TaskId, pipeline.ProjectId, pipeline.Stage, pipeline.PreferredMachineId, pipeline.WorktreePath,
            pipeline.Branch, pipeline.LastHandoffId, pipeline.ReviewRecorded, pipeline.ReviewVerdict, pipeline.ReviewNotes,
            pipeline.Reviewer, pipeline.QaEnvironment, pipeline.QaPassed, pipeline.QaFindings, pipeline.DeployApproved,
            pipeline.DeployApprovedBy, pipeline.DeployApprovedAt, pipeline.GitHubPrUrl, pipeline.GitHubPrState,
            pipeline.GitHubHeadSha, pipeline.GitHubReview, pipeline.GitHubChecks, pipeline.MergeSha);

    private static void ApplyReview(FleetCardPipeline pipeline, string? verdict, string? notes, string? reviewer)
    {
        pipeline.ReviewRecorded = verdict is FleetReviewVerdicts.Approved or FleetReviewVerdicts.Changes or FleetReviewVerdicts.Automated;
        pipeline.ReviewVerdict = verdict;
        pipeline.ReviewNotes = notes;
        pipeline.Reviewer = reviewer;
    }

    private static void ApplyQa(FleetCardPipeline pipeline, bool? passed, string? findings)
    {
        pipeline.QaEnvironment = passed.HasValue ? "TEST" : null;
        pipeline.QaPassed = passed;
        pipeline.QaFindings = findings;
    }

    private static bool IsTestEnvironment(string? environment) =>
        string.Equals(environment?.Trim(), "TEST", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environment?.Trim(), "test", StringComparison.OrdinalIgnoreCase);

    private static string Actor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? "owner" : actor.Trim();

    private static string NormalizePipelineStage(string? stage)
    {
        var value = string.IsNullOrWhiteSpace(stage) ? FleetWorkQueueStages.Build : stage.Trim().ToLowerInvariant();
        return value switch
        {
            FleetWorkQueueStages.Build or FleetWorkQueueStages.Review or FleetWorkQueueStages.Qa
                or FleetWorkQueueStages.Deploy or FleetPipelineStages.Done => value,
            _ => FleetWorkQueueStages.Build
        };
    }

    private static (bool NeedsOwner, string? Reason) NeedsOwner(TaskItem? task, FleetCardPipeline pipeline, string stage, bool mergedIsEnough)
    {
        if (task?.WorkerBlocked == true)
            return (true, "blocked");
        if (pipeline.QaPassed == false)
            return (true, "qa-failed");
        if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.Ordinal) && !mergedIsEnough && !pipeline.DeployApproved)
            return (true, "deploy-approval-pending");
        return (false, null);
    }
}
