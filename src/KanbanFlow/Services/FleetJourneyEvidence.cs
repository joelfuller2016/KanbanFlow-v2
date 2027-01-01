using System.Runtime.CompilerServices;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

// Share a short-lived read across cards, even when the board keeps the same project graph.
internal sealed record FleetJourneyEvidence(
    string? ReviewVerdict, bool? QaPassed, bool DeployApproved, bool HasPr, DateTime? LeaseExpiry,
    DateTime ReadAt, string? PipelineStage, bool HasFleetHistory = false, bool Rework = false)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private static readonly ConditionalWeakTable<Project, Snapshot> Snapshots = new();

    // A lease that expired after the read may already have been renewed.
    public bool LeaseLost(DateTime now) => LeaseExpiry <= ReadAt && now - ReadAt < Lifetime;

    private sealed class Snapshot
    {
        public DateTime ReadAt;
        public Task<Dictionary<int, FleetJourneyEvidence>>? Read;
    }

    public static Task<Dictionary<int, FleetJourneyEvidence>> ForProjectAsync(
        Project project, IDbContextFactory<AppDbContext> factory, DateTime? utcNow = null)
    {
        var snapshot = Snapshots.GetValue(project, _ => new());
        lock (snapshot)
        {
            var now = utcNow ?? DateTime.UtcNow;
            if (snapshot.Read is null || snapshot.Read.IsFaulted || snapshot.Read.IsCanceled
                || (snapshot.Read.IsCompleted && now - snapshot.ReadAt >= Lifetime))
            {
                snapshot.ReadAt = now;
                snapshot.Read = LoadAsync(project.Id, factory, now);
            }
            return snapshot.Read;
        }
    }

    private static async Task<Dictionary<int, FleetJourneyEvidence>> LoadAsync(
        int projectId, IDbContextFactory<AppDbContext> factory, DateTime readAt)
    {
        await using var db = await factory.CreateDbContextAsync();
        var active = db.FleetWorkQueueItems.Where(i => i.ProjectId == projectId &&
            (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched));
        var rows = from task in db.Tasks.AsNoTracking()
                   where task.Feature.ProjectId == projectId
                   join pipeline in db.FleetCardPipelines on task.Id equals pipeline.TaskId into pipelines
                   from pipeline in pipelines.DefaultIfEmpty()
                   join lease in db.FleetTaskLeases on task.Id equals lease.TaskId into leases
                   from lease in leases.DefaultIfEmpty()
                   join item in active on task.Id equals item.TaskId into items
                   from item in items.DefaultIfEmpty()
                   let packetPr = db.FleetTaskHandoffs.Where(h => h.TaskId == task.Id && h.Packet
                           && !string.IsNullOrWhiteSpace(h.PrUrl))
                       .Max(h => (DateTime?)h.CreatedAt)
                   let eventPr = db.FleetCardEvents.Where(e => e.TaskId == task.Id
                           && e.Kind == FleetCardEventKinds.PrOpened && !string.IsNullOrWhiteSpace(e.Detail))
                       .Max(e => (DateTime?)e.CreatedAt)
                   // Expiry requeues the same row. A later dispatch or a fresh queue entry supersedes it.
                   let archived = db.FleetTaskLeaseHistories.Where(h => h.TaskId == task.Id)
                       .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id)
                       .Select(h => h.EndReason == "expired" ? (DateTime?)h.EndedAt : null).FirstOrDefault()
                   select new
                   {
                       task.Id, pipeline.Stage, pipeline.ReviewVerdict, pipeline.QaPassed,
                       HasFleetHistory = pipeline != null || db.FleetTaskHandoffs.Any(h => h.TaskId == task.Id),
                       Approved = (bool?)pipeline.DeployApproved, PacketPr = packetPr, EventPr = eventPr,
                       BuildStart = item.Stage == FleetWorkQueueStages.Build ? (DateTime?)item.QueuedAt : null,
                       AttemptStart = item.DispatchedAt ?? (DateTime?)item.QueuedAt,
                       Archived = archived, Expiry = (DateTime?)lease.ExpiresAt
                   };
        return await rows.ToDictionaryAsync(r => r.Id, r =>
        {
            var lastPr = r.EventPr > r.PacketPr ? r.EventPr : r.PacketPr ?? r.EventPr;
            return new FleetJourneyEvidence(
                r.ReviewVerdict, r.QaPassed, r.Approved == true, lastPr != null,
                r.Expiry ?? (r.Archived >= r.AttemptStart ? r.Archived : null),
                readAt, r.Stage, r.HasFleetHistory, Rework: lastPr < r.BuildStart);
        });
    }
}
