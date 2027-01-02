using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetNextRequest(
    string? MachineId, string? LaneId, string? Engine, int? ProjectId, string? Actor,
    string? Role = null, string? Stage = null);

public sealed record FleetNextCard(
    int TaskId, int? LeaseId, string? MachineId, string? Engine, string? LaneId,
    string? Assignee, string Status, DateTime? ExpiresAt,
    string Title, string? Description, object? Brief,
    string Stage, string Role, int? HandoffId,
    string? Repository, string DefaultBranch);

public sealed record FleetNextOutcome(FleetNextCard? Result, string? Reason);

/// <summary>
/// Runner entry point: take the next matching queued card and claim it through
/// <see cref="FleetAssignService"/>.
/// </summary>
public sealed class FleetWorkQueueService(
    FleetWorkQueueStore queue,
    FleetAssignService assign,
    IDbContextFactory<AppDbContext> factory)
{
    public const string BuildCappedReason = FleetQueueReasons.BuildCapped;
    public const string DiskLowReason = FleetQueueReasons.DiskLow;

    public async Task<FleetNextOutcome> NextAsync(FleetNextRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.MachineId))
            throw new ValidationException("machineId is required.");
        if (string.IsNullOrWhiteSpace(request.LaneId))
            throw new ValidationException("laneId is required.");
        var engine = string.IsNullOrWhiteSpace(request.Engine) ? "codex" : request.Engine.Trim().ToLowerInvariant();
        if (engine is not ("claude" or "codex" or "agy" or "gsd"))
            throw new ValidationException("engine must be claude, codex, agy, or gsd.");

        var machineId = FleetAssignmentStore.NormalizeMachineId(request.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(request.LaneId);
        var actor = string.IsNullOrWhiteSpace(request.Actor) ? $"{machineId}/{laneId}" : request.Actor.Trim();
        string role;
        string? stage;
        try
        {
            role = FleetWorkQueueRoles.Normalize(request.Role);
            stage = string.IsNullOrWhiteSpace(request.Stage) ? null : FleetWorkQueueStages.Normalize(request.Stage);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ValidationException(ex.Message);
        }

        var taken = await queue.TryTakeMatchingAsync(machineId, laneId, engine, request.ProjectId, role, stage, ct);
        if (taken.Item is null)
        {
            var reason = taken.DiskLow
                ? DiskLowReason
                : taken.BuildCapped
                    ? BuildCappedReason
                    : await queue.ExplainMissAsync(machineId, laneId, engine, request.ProjectId, role, stage, ct);
            return new(null, reason);
        }

        try
        {
            var result = await assign.ExecuteAsync(new(
                taken.Item.TaskId, machineId, engine, laneId, actor, "claim", null, null,
                Transfer: false, OwnerAssigned: false, FromQueue: true), ct);
            await queue.MarkDispatchedAsync(taken.Item.TaskId, machineId, laneId, result.LeaseId, ct);
            return new(await BuildCardAsync(taken.Item, result, ct), null);
        }
        catch
        {
            await queue.RevertDispatchAsync(taken.Item.Id, machineId, laneId, ct);
            throw;
        }
    }

    private async Task<FleetNextCard> BuildCardAsync(
        FleetWorkQueueItem item, FleetAssignResult claim, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
            .Include(t => t.ExternalLinks)
            .FirstAsync(t => t.Id == item.TaskId, ct);
        var project = await db.Projects.AsNoTracking().FirstAsync(p => p.Id == item.ProjectId, ct);
        var link = task.ExternalLinks
            .Where(l => l.Provider == ExternalProvider.GitHub && l.Kind == ExternalLinkKind.Issue && l.State == ExternalLinkState.Active)
            .OrderBy(l => l.Id)
            .FirstOrDefault();
        var repository = FleetRepoResolver.ResolveRepository(
            task.RepositoryOverride, task.Description, link?.RepositoryOwner, link?.RepositoryName, project);
        var briefRow = await db.FleetCardBriefs.AsNoTracking()
            .FirstOrDefaultAsync(b => b.TaskId == item.TaskId, ct);
        object? brief = briefRow is null
            ? null
            : new FleetCardBriefView(
                briefRow.TaskId, briefRow.Goal, briefRow.FilesToTouch, briefRow.TestPlan, briefRow.DoneWhen,
                briefRow.UpdatedBy, briefRow.UpdatedAt);
        return new(
            claim.TaskId, claim.LeaseId, claim.MachineId, claim.Engine, claim.LaneId,
            claim.Assignee, claim.Status, claim.ExpiresAt,
            task.Name, task.Description, brief,
            item.Stage, item.Role, item.HandoffId,
            repository, FleetRepoResolver.NormalizeBranch(project.FleetDefaultBranch));
    }
}
