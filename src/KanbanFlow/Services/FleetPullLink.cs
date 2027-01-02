using System.Diagnostics.CodeAnalysis;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

internal sealed record FleetPullLink(string Owner, string Repo, int Number)
{
    internal const string SyncActor = "github-sync";
    public string CanonicalUrl => $"https://github.com/{Owner}/{Repo}/pull/{Number}";

    public static bool TryParse(string? url, [NotNullWhen(true)] out FleetPullLink? link)
    {
        link = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "github.com")
            return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length < 4 || !parts[2].Equals("pull", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(parts[3], out var number) || number <= 0
            || !GitHubRepoAllowlist.TryCanonical($"{parts[0]}/{parts[1]}", out var repository))
            return false;
        var names = repository.Split('/');
        link = new(names[0], names[1], number);
        return true;
    }

    public static bool Same(string? left, string? right) =>
        TryParse(left, out var a) && TryParse(right, out var b) && a == b;

    // A completed packet identifies the PR being handed downstream. Earlier cards can
    // already have a runner PR milestone or a PR attachment before their first packet.
    internal static IQueryable<CardLink> Links(AppDbContext db, int? taskId = null, int? projectId = null, int[]? taskIds = null) =>
        db.FleetCardPipelines.Where(p => taskId.HasValue || taskIds != null || p.Stage != FleetPipelineStages.Done
                || (p.GitHubPrState != "merged" && p.GitHubPrState != "closed"))
            .Where(p => taskIds == null || taskIds.Contains(p.TaskId))
            .Where(p => projectId == null || p.ProjectId == projectId)
            .Select(p => new CardLink(p.TaskId,
                db.FleetTaskHandoffs.Where(h => h.TaskId == p.TaskId && h.Packet && h.PrUrl != null)
                    .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id).Select(h => h.PrUrl).FirstOrDefault()
                ?? db.FleetCardEvents.Where(e => e.TaskId == p.TaskId && e.Kind == FleetCardEventKinds.PrOpened
                    && e.Actor != SyncActor && e.Detail != null)
                    .OrderByDescending(e => e.Id).Select(e => e.Detail).FirstOrDefault()
                ?? db.TaskAttachments.Where(a => a.TaskItemId == p.TaskId && a.SourceUrl.Contains("github.com/") && a.SourceUrl.Contains("/pull/"))
                    .OrderByDescending(a => a.Id).Select(a => a.SourceUrl).FirstOrDefault()
                ?? db.ExternalWorkItemLinks.Where(l => l.TaskId == p.TaskId && l.Provider == ExternalProvider.GitHub
                    && l.Kind == ExternalLinkKind.PullRequest
                    && l.State == ExternalLinkState.Active && l.Url != null && l.Url.Contains("/pull/"))
                    .OrderByDescending(l => l.UpdatedAt).ThenByDescending(l => l.Id).Select(l => l.Url).FirstOrDefault()
                ?? p.GitHubPrUrl));

    internal static async Task<string?> GetLinkedPrUrlAsync(AppDbContext db, int taskId, CancellationToken ct) =>
        (await Links(db, taskId).FirstOrDefaultAsync(ct))?.Url;

    internal sealed record CardLink(int TaskId, string? Url);
}
