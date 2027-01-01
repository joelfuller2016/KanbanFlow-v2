using System.Runtime.CompilerServices;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

// ProjectView reloads the tracked project graph for board updates. Share one narrow read
// across its cards and let it expire with that graph, including on circuit disposal.
internal sealed record FleetJourneyEvidence(
    string? ReviewVerdict, bool? QaPassed, bool DeployApproved, bool HasPr, DateTime? LeaseExpiry)
{
    private static readonly ConditionalWeakTable<Project, Task<Dictionary<int, FleetJourneyEvidence>>> Snapshots = new();

    public static Task<Dictionary<int, FleetJourneyEvidence>> ForProjectAsync(
        Project project, IDbContextFactory<AppDbContext> factory) =>
        Snapshots.GetValue(project, p => LoadAsync(p.Id, factory));

    private static async Task<Dictionary<int, FleetJourneyEvidence>> LoadAsync(
        int projectId, IDbContextFactory<AppDbContext> factory)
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
                       task.Id, pipeline.ReviewVerdict, pipeline.QaPassed,
                       Approved = (bool?)pipeline.DeployApproved, Pr = pr, Expiry = (DateTime?)lease.ExpiresAt
                   };
        return await rows.ToDictionaryAsync(r => r.Id, r => new FleetJourneyEvidence(
            r.ReviewVerdict, r.QaPassed, r.Approved == true, !string.IsNullOrWhiteSpace(r.Pr), r.Expiry));
    }
}
