using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Builds and displays Fleet QA result text. The fleet worker names the command
/// and folder; the board adds the card's <c>owner/repo</c> when it is known.
/// Older events that were stored without a repository still render as recorded.
/// </summary>
public static class FleetQaResult
{
    public const string FailurePrefix = "QA failed on TEST: ";
    public const string RequeuePrefix = "Requeued for build: ";

    /// <summary>Prefix <paramref name="text"/> with <paramref name="repo"/> unless it is already named.</summary>
    public static string WithRepo(string text, string? repo)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(repo) || NamesRepo(text, repo))
            return text;
        return repo.Trim() + ": " + text;
    }

    public static string FailureMessage(string findings, string? repo) =>
        FailurePrefix + WithRepo(findings, repo);

    /// <summary>
    /// Show a stored QA failure (or the matching requeue note) with the card's
    /// repository when the recorded text omitted it. Messages that already name
    /// the repo, or cards with no resolvable repo, stay unchanged.
    /// </summary>
    public static string Display(string kind, string message, string? repo)
    {
        if (string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(repo) || NamesRepo(message, repo))
            return message;
        if (kind == FleetCardEventKinds.Qa && message.StartsWith(FailurePrefix, StringComparison.Ordinal))
            return FailurePrefix + WithRepo(message[FailurePrefix.Length..], repo);
        if (kind == FleetCardEventKinds.Requeued
            && message.StartsWith(RequeuePrefix, StringComparison.Ordinal)
            && LooksLikeTestResult(message[RequeuePrefix.Length..]))
            return RequeuePrefix + WithRepo(message[RequeuePrefix.Length..], repo);
        return message;
    }

    private static bool NamesRepo(string text, string repo) =>
        text.Contains(repo.Trim(), StringComparison.OrdinalIgnoreCase);

    // Worker findings look like "npm test in apps\\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4".
    private static bool LooksLikeTestResult(string notes) =>
        notes.Contains(", exit ", StringComparison.Ordinal);
}
