namespace KanbanFlow.Services;

/// <summary>Turns a failed GitHub read into one board-level reason and an unknown PR badge.</summary>
public static class FleetBoardGitHubStatus
{
    public const string AllowlistReason = "GitHub reads are limited to repositories on the server allowlist.";

    public static string Reason(string owner, string repo, Exception ex)
    {
        var detail = ex switch
        {
            GitHubRepoNotApprovedException => AllowlistReason,
            GitHubReadException gh => gh.Message,
            _ => string.IsNullOrWhiteSpace(ex.Message) ? "GitHub read failed." : ex.Message
        };
        return $"{owner}/{repo}: {detail}";
    }

    public static string? SnapshotReason(GitHubReadSnapshot snapshot)
    {
        var complete = !snapshot.Cache.Stale && string.IsNullOrEmpty(snapshot.Cache.Error);
        if (complete) return null;
        if (!string.IsNullOrWhiteSpace(snapshot.Cache.Error))
            return $"{snapshot.Owner}/{snapshot.Repo}: {snapshot.Cache.Error}";
        return $"{snapshot.Owner}/{snapshot.Repo}: GitHub snapshot is stale.";
    }

    public static FleetBoardLink MarkUnknown(FleetBoardLink badge) =>
        badge with { State = "unknown", Checks = null };

    public static bool IsPull(FleetBoardLink badge) =>
        badge.Label.StartsWith("PR #", StringComparison.OrdinalIgnoreCase)
        || badge.Url.Contains("/pull/", StringComparison.OrdinalIgnoreCase);
}
