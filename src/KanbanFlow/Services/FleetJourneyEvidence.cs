using System.Runtime.CompilerServices;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

// Share a short-lived read across cards, even when the board keeps the same project graph.
internal sealed record FleetJourneyEvidence(
    string? ReviewVerdict, bool? QaPassed, bool DeployApproved, bool HasPr, DateTime? LeaseExpiry,
    DateTime ReadAt, string? PipelineStage, bool HasFleetHistory = false)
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
        var rows = from task in db.Tasks.AsNoTracking()
                   where task.Feature.ProjectId == projectId
                   join pipeline in db.FleetCardPipelines on task.Id equals pipeline.TaskId into pipelines
                   from pipeline in pipelines.DefaultIfEmpty()
                   join lease in db.FleetTaskLeases on task.Id equals lease.TaskId into leases
                   from lease in leases.DefaultIfEmpty()
                   let pr = db.FleetTaskHandoffs.Where(h => h.TaskId == task.Id && h.Packet)
                       .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
                       .Select(h => h.PrUrl).FirstOrDefault()
                   select new
                   {
                       task.Id, pipeline.Stage, pipeline.ReviewVerdict, pipeline.QaPassed,
                       HasFleetHistory = pipeline != null || db.FleetTaskHandoffs.Any(h => h.TaskId == task.Id),
                       Approved = (bool?)pipeline.DeployApproved, Pr = pr, Expiry = (DateTime?)lease.ExpiresAt
                   };
        return await rows.ToDictionaryAsync(r => r.Id, r => new FleetJourneyEvidence(
            r.ReviewVerdict, r.QaPassed, r.Approved == true, !string.IsNullOrWhiteSpace(r.Pr), r.Expiry,
            readAt, r.Stage, r.HasFleetHistory));
    }
}
