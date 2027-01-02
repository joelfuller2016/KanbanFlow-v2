using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Reads stored Fleet PR evidence so Done cards can say <c>PR #N merged</c> without a live GitHub call.
/// </summary>
public sealed class CardFinishLabels(IDbContextFactory<AppDbContext> factory, GitHubReadCache? github = null)
{
    public async Task<string?> MergedLabelAsync(int taskId, WorkStatus status, CancellationToken ct = default)
    {
        if (status != WorkStatus.Done) return null;
        var labels = await MergedLabelsAsync([taskId], ct);
        return labels.GetValueOrDefault(taskId);
    }

    public async Task<IReadOnlyDictionary<int, string>> MergedLabelsAsync(
        IReadOnlyCollection<int> doneTaskIds, CancellationToken ct = default)
    {
        if (doneTaskIds.Count == 0) return new Dictionary<int, string>();

        await using var db = await factory.CreateDbContextAsync(ct);
        var ids = doneTaskIds as int[] ?? doneTaskIds.ToArray();

        var pipelines = await db.FleetCardPipelines.AsNoTracking()
            .Where(p => ids.Contains(p.TaskId))
            .Select(p => new { p.TaskId, p.GitHubPrUrl, p.GitHubPrState })
            .ToDictionaryAsync(p => p.TaskId, ct);

        var packets = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => ids.Contains(h.TaskId) && h.Packet && h.PrUrl != null)
            .Select(h => new { h.TaskId, h.PrUrl, h.CreatedAt, h.Id })
            .ToListAsync(ct);
        var packetByTask = packets
            .GroupBy(h => h.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id).First().PrUrl);

        var events = await db.FleetCardEvents.AsNoTracking()
            .Where(e => ids.Contains(e.TaskId) &&
                (e.Kind == FleetCardEventKinds.PrOpened || e.Kind == FleetCardEventKinds.PrClosed ||
                 e.Kind == FleetCardEventKinds.Merged ||
                 e.Kind == FleetCardEventKinds.Status && e.Message.EndsWith(" reopened.")))
            .Select(e => new { e.TaskId, e.Kind, e.Actor, e.Detail, e.Message, e.CreatedAt, e.Id })
            .ToListAsync(ct);

        var attachments = await db.TaskAttachments.AsNoTracking()
            .Where(a => ids.Contains(a.TaskItemId) && a.SourceUrl.Contains("github.com/") && a.SourceUrl.Contains("/pull/"))
            .Select(a => new { a.TaskItemId, a.SourceUrl, a.Id })
            .ToListAsync(ct);
        var attachmentByTask = attachments
            .GroupBy(a => a.TaskItemId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Id).First().SourceUrl);

        var links = await db.ExternalWorkItemLinks.AsNoTracking()
            .Where(l => ids.Contains(l.TaskId) && l.Provider == ExternalProvider.GitHub
                && l.State == ExternalLinkState.Active && l.Url != null && l.Url.Contains("/pull/"))
            .Select(l => new { l.TaskId, l.Url, l.UpdatedAt, l.Id })
            .ToListAsync(ct);
        var linkByTask = links
            .GroupBy(l => l.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.UpdatedAt).ThenByDescending(l => l.Id).First().Url);

        var descriptions = await db.Tasks.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Description, t.Status })
            .ToDictionaryAsync(t => t.Id, ct);

        var labels = new Dictionary<int, string>();
        foreach (var taskId in ids)
        {
            if (!descriptions.TryGetValue(taskId, out var task) || task.Status != WorkStatus.Done)
                continue;

            pipelines.TryGetValue(taskId, out var pipeline);
            var runnerOpened = events
                .Where(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.PrOpened
                    && e.Actor != FleetPullLink.SyncActor && e.Detail != null)
                .OrderByDescending(e => e.Id)
                .Select(e => e.Detail)
                .FirstOrDefault();
            var url = packetByTask.GetValueOrDefault(taskId)
                ?? runnerOpened
                ?? attachmentByTask.GetValueOrDefault(taskId)
                ?? linkByTask.GetValueOrDefault(taskId)
                ?? pipeline?.GitHubPrUrl
                ?? MirroredDescription.PullRequestUrls(task.Description).FirstOrDefault();

            if (!FleetPullLink.TryParse(url, out var link))
            {
                var mergedEvent = events
                    .Where(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.Merged)
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .FirstOrDefault();
                if (mergedEvent is null || !TryPullNumber(mergedEvent.Detail, mergedEvent.Message, out var eventNumber))
                    continue;
                labels[taskId] = ProjectFinishPresentation.MergedPullLabel(eventNumber);
                continue;
            }

            var state = pipeline?.GitHubPrUrl == null || FleetPullLink.Same(url, pipeline.GitHubPrUrl)
                ? pipeline?.GitHubPrState?.ToLowerInvariant()
                : null;
            if (github != null && github.TryGetFreshPull(link.Owner, link.Repo, link.Number, out var hit) && hit != null
                && state != "merged" && (state != "closed" || hit.State == "merged"))
            {
                state = hit.State;
            }
            if (state == null)
            {
                var observation = events
                    .Where(e => e.TaskId == taskId && FleetPullLink.Same(url, e.Detail)
                        && (e.Kind == FleetCardEventKinds.Merged || e.Kind == FleetCardEventKinds.PrClosed
                            || e.Kind == FleetCardEventKinds.Status && e.Message.EndsWith(" reopened.", StringComparison.Ordinal)))
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .FirstOrDefault();
                state = observation?.Kind switch
                {
                    FleetCardEventKinds.Merged => "merged",
                    FleetCardEventKinds.PrClosed => "closed",
                    FleetCardEventKinds.Status => "open",
                    _ => github?.LastKnownPullState(link)
                };
            }

            if (string.Equals(state, "merged", StringComparison.OrdinalIgnoreCase))
                labels[taskId] = ProjectFinishPresentation.MergedPullLabel(link.Number);
        }

        return labels;
    }

    private static bool TryPullNumber(string? detail, string message, out int number)
    {
        number = 0;
        if (FleetPullLink.TryParse(detail, out var link))
        {
            number = link.Number;
            return true;
        }

        const string prefix = "PR #";
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return false;
        start += prefix.Length;
        var end = start;
        while (end < message.Length && char.IsAsciiDigit(message[end])) end++;
        return end > start && int.TryParse(message[start..end], out number) && number > 0;
    }
}
