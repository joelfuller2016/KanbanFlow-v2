namespace KanbanFlow.Services;

/// <summary>Turns a failed GitHub read into one board-level reason and an unknown PR badge.</summary>
public static class FleetBoardGitHubStatus
{
    public const string AllowlistReason = "GitHub reads are limited to repositories on the server allowlist.";

    public static string TokenFix(string owner, string repo) =>
        $"GitHub returned 404 for this private repository. Set GITHUB_TOKEN, or sign in with gh auth login, to a token that has repo read access to {owner}/{repo}. Token values are never shown.";

    public static string Reason(string owner, string repo, Exception ex)
    {
        var detail = ex switch
        {
            GitHubRepoNotApprovedException => AllowlistReason,
            GitHubReadException gh when gh.StatusCode == 404 => TokenFix(owner, repo),
            GitHubReadException gh => Explain(owner, repo, gh.Message),
            _ => string.IsNullOrWhiteSpace(ex.Message) ? "GitHub read failed." : Explain(owner, repo, ex.Message)
        };
        return $"{owner}/{repo}: {detail}";
    }

    public static string? SnapshotReason(GitHubReadSnapshot snapshot)
    {
        var complete = !snapshot.Cache.Stale && string.IsNullOrEmpty(snapshot.Cache.Error);
        if (complete) return null;
        if (!string.IsNullOrWhiteSpace(snapshot.Cache.Error))
            return $"{snapshot.Owner}/{snapshot.Repo}: {Explain(snapshot.Owner, snapshot.Repo, snapshot.Cache.Error)}";
        return $"{snapshot.Owner}/{snapshot.Repo}: GitHub snapshot is stale.";
    }

    private static string Explain(string owner, string repo, string detail) =>
        detail.Contains("404", StringComparison.Ordinal) ? TokenFix(owner, repo) : detail;

    public static FleetBoardLink MarkUnknown(FleetBoardLink badge) =>
        badge with { State = "unknown", Checks = null };

    public static bool IsPull(FleetBoardLink badge) =>
        badge.Label.StartsWith("PR #", StringComparison.OrdinalIgnoreCase)
        || badge.Url.Contains("/pull/", StringComparison.OrdinalIgnoreCase);
}
