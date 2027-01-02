using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>Status-transition gates that read Fleet pipeline tables on the caller's DbContext.</summary>
public static class FleetHandoffPipelineGates
{
    public static async Task EnsureReviewMoveAllowedAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        if (!await TableReadyAsync(db, "FleetCardPipelines", ct)) return;
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null) return;
        var packet = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => h.TaskId == taskId && h.Packet)
            .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        if (packet is null || string.IsNullOrWhiteSpace(packet.PrUrl))
            throw new ValidationException("A handoff packet and a PR link are required before this card can move to Review.");
    }

    internal static bool HasReviewApproval(bool recorded, string? verdict) =>
        recorded && string.Equals(verdict, FleetReviewVerdicts.Approved, StringComparison.OrdinalIgnoreCase);

    public static async Task EnsureDoneAllowedAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        if (!await TableReadyAsync(db, "FleetCardPipelines", ct)) return;
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null) return;
        if (!HasReviewApproval(pipeline.ReviewRecorded, pipeline.ReviewVerdict))
            throw new ValidationException("A recorded review approval is required before this pipeline card can be marked Done.");
        if (pipeline.QaPassed != true
            || !string.Equals(pipeline.QaEnvironment, "TEST", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("QA must pass on TEST before this pipeline card can be marked Done.");
        if (pipeline.GitHubChecks is "pending" or "fail")
            throw new ValidationException("The linked PR has outstanding required checks.");
        var mergedIsEnough = await db.Projects.Where(p => p.Id == pipeline.ProjectId)
            .Select(p => p.FleetMergedIsEnough).SingleAsync(ct);
        if (!mergedIsEnough && !pipeline.DeployApproved)
            throw new ValidationException("Deploy requires the owner's Approve deploy action before this card can be marked Done.");
        if (pipeline.GitHubPrState != "merged" || string.IsNullOrWhiteSpace(pipeline.MergeSha)
            || !FleetPullLink.Same(pipeline.GitHubPrUrl, await FleetPullLink.GetLinkedPrUrlAsync(db, taskId, ct)))
            throw new ValidationException("The linked PR must be merged with a confirmed merge SHA before this card can be marked Done.");
        if (mergedIsEnough) return;
        var merge = pipeline.MergeSha;
        if (!await db.FleetDeployments.AnyAsync(d => d.TaskId == taskId && d.Status == "succeeded"
            && (d.Sha == merge || (d.ComparedMergeSha == merge && d.ContainsMerge)), ct))
            throw new ValidationException("A successful deployment containing the linked PR's merge commit is required before Done.");
    }

    internal static async Task ReopenAsync(AppDbContext db, int taskId, WorkStatus status, string? actor, CancellationToken ct)
    {
        if (!await TableReadyAsync(db, "FleetCardPipelines", ct)) return;
        var row = await db.FleetCardPipelines.SingleOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (row?.Stage != FleetPipelineStages.Done) return;

        row.Stage = status == WorkStatus.Review ? FleetWorkQueueStages.Review : FleetWorkQueueStages.Build;
        row.ReviewRecorded = row.DeployApproved = false;
        row.Reviewer = row.ReviewVerdict = row.ReviewNotes = null;
        row.QaPassed = null;
        row.QaEnvironment = row.QaFindings = row.DeployApprovedBy = null;
        row.DeployApprovedAt = null;
        row.MergeSha = row.GitHubPrState = null;
        row.UpdatedAt = DateTime.UtcNow;
        await FleetWorkQueueStore.TrackEnqueueAtTopAsync(db, row.ProjectId, taskId, row.Stage,
            FleetPipelineStages.RoleFor(row.Stage), row.LastHandoffId, row.PreferredMachineId, actor, ct,
            row.UpdatedAt, true, status);
    }

    public static async Task EmitCleanupIfDoneAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        if (!await TableReadyAsync(db, "FleetCardPipelines", ct)) return;
        await EnsureDoneAllowedAsync(db, taskId, ct);
        var pipeline = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline is null) return;
        var now = DateTime.UtcNow;
        pipeline.Stage = FleetPipelineStages.Done;
        pipeline.UpdatedAt = now;
        if (!string.IsNullOrWhiteSpace(pipeline.PreferredMachineId)
            && (!string.IsNullOrWhiteSpace(pipeline.WorktreePath) || !string.IsNullOrWhiteSpace(pipeline.Branch)))
        {
            var already = await db.FleetCleanupItems.AnyAsync(c =>
                c.TaskId == taskId && c.ConsumedAt == null, ct);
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
    }

    private static async Task<bool> TableReadyAsync(AppDbContext db, string table, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return false;
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != System.Data.ConnectionState.Open;
        if (shouldClose)
            await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$name";
            parameter.Value = table;
            command.Parameters.Add(parameter);
            return await command.ExecuteScalarAsync(ct) is not null;
        }
        finally
        {
            if (shouldClose)
                await db.Database.CloseConnectionAsync();
        }
    }
}
