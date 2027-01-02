using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Batch read of a Done card's linked PR, using the same URL and state helpers as the card panel.
/// </summary>
internal static class FleetCardPull
{
    internal static async Task<IReadOnlyDictionary<int, string>> MergedLabelsAsync(
        IDbContextFactory<AppDbContext> factory, GitHubReadCache? cache,
        IReadOnlyCollection<int> doneTaskIds, CancellationToken ct = default)
    {
        if (doneTaskIds.Count == 0) return new Dictionary<int, string>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var taskIds = doneTaskIds as int[] ?? doneTaskIds.ToArray();
        var links = await FleetPullLink.Links(db, taskIds: taskIds)
            .ToDictionaryAsync(l => l.TaskId, l => l.Url, ct);
        var rows = await (from p in db.FleetCardPipelines.AsNoTracking()
            join t in db.Tasks on p.TaskId equals t.Id
            where taskIds.Contains(p.TaskId) && t.Status == WorkStatus.Done
            select new
            {
                p.TaskId, p.GitHubPrUrl, p.GitHubPrState,
                Mirror = (t.Description ?? "").Contains("**Open PR") ? t.Description : null,
                LatestHandoffPr = db.FleetTaskHandoffs.Where(h => h.TaskId == p.TaskId && h.PrUrl != null)
                    .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
                    .Select(h => h.PrUrl).FirstOrDefault(),
                Observations = db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Detail != null &&
                        (e.Kind == FleetCardEventKinds.PrOpened || e.Kind == FleetCardEventKinds.PrClosed ||
                         e.Kind == FleetCardEventKinds.Merged ||
                         e.Kind == FleetCardEventKinds.Status && e.Message.EndsWith(" reopened.")))
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => new { e.Kind, e.Detail }).ToList()
            }).AsSplitQuery().ToListAsync(ct);

        var labels = new Dictionary<int, string>();
        foreach (var row in rows)
        {
            var url = FleetDecision.LinkedPullUrl(
                links.GetValueOrDefault(row.TaskId), row.LatestHandoffPr, row.Mirror, row.GitHubPrUrl);
            var state = FleetDecision.LinkedPullState(
                url, row.GitHubPrUrl, row.GitHubPrState, cache,
                row.Observations.Select(e => (e.Kind, Detail: (string?)e.Detail)));
            if (string.Equals(state, "merged", StringComparison.OrdinalIgnoreCase)
                && FleetPullLink.TryParse(url, out var link))
            {
                labels[row.TaskId] = ProjectFinishPresentation.MergedPullLabel(link.Number);
            }
        }
        return labels;
    }

    internal static async Task<string?> MergedLabelAsync(
        IDbContextFactory<AppDbContext> factory, GitHubReadCache? cache,
        int taskId, WorkStatus status, CancellationToken ct = default)
    {
        if (status != WorkStatus.Done) return null;
        var labels = await MergedLabelsAsync(factory, cache, [taskId], ct);
        return labels.GetValueOrDefault(taskId);
    }
}
