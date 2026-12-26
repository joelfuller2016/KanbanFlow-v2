using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetVerifierRound(
    int Id, string? Author, string Text, DateTime CreatedAt);

public sealed record FleetCardActivity(
    int TaskId, int ProjectId, FleetCardRouting Routing,
    FleetTaskLeaseView? ActiveLease,
    IReadOnlyList<FleetTaskLeaseHistoryView> PastLeases,
    IReadOnlyList<FleetHandoffView> Handoffs,
    IReadOnlyList<FleetVerifierRound> VerifierRounds,
    IReadOnlyList<FleetMemoryNoteView> MemoryNotes,
    IReadOnlyList<FleetMachineEligibility> EligibleMachines);

/// <summary>
/// One card-scoped Fleet activity bundle: leases, handoffs, verifier comments and
/// referenced memory notes, loaded without per-row follow-up queries.
/// </summary>
public sealed class FleetCardActivityStore(
    IDbContextFactory<AppDbContext> factory,
    FleetLeaseStore leases,
    FleetHandoffStore handoffs,
    FleetRoutingService routing)
{
    public async Task<FleetCardActivity> GetAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);

        var routingSnapshot = await routing.EvaluateCardAsync(taskId, ct);
        var active = await leases.GetAsync(taskId, ct);
        var past = await leases.ListHistoryAsync(taskId, ct);
        var handoffRows = await handoffs.ListAsync(taskId, ct);

        var verifierRounds = await db.TaskComments.AsNoTracking()
            .Where(c => c.TaskItemId == taskId && c.Type == CommentType.Verification)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => new FleetVerifierRound(c.Id, c.Author, c.Text, c.CreatedAt))
            .ToListAsync(ct);

        var notes = await db.FleetProjectMemoryNotes.AsNoTracking()
            .Where(n => n.ProjectId == projectId && n.SupersededById == null
                && (n.TaskId == taskId || n.Tags != null))
            .OrderByDescending(n => n.UpdatedAt).ThenByDescending(n => n.Id)
            .ToListAsync(ct);
        var referenced = notes
            .Where(n => n.TaskId == taskId || FleetRouting.TagsReferenceTask(n.Tags, taskId))
            .Select(n => new FleetMemoryNoteView(
                n.Id, n.ProjectId, n.Title, n.Content, n.Author, n.Provider,
                n.Tags, n.CreatedAt, n.UpdatedAt, n.SupersededById, n.TaskId))
            .ToArray();

        return new(taskId, projectId, routingSnapshot.Card, active, past, handoffRows,
            verifierRounds, referenced, routingSnapshot.Machines);
    }
}
