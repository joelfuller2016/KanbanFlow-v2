using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

public interface IGitHubRepoAllowlist
{
    Task EnsureApprovedAsync(string owner, string repo, CancellationToken ct);
}

public sealed class GitHubRepoNotApprovedException(string owner, string repo)
    : Exception("GitHub reads are limited to repositories on the server allowlist.")
{
    public string Owner { get; } = owner;
    public string Repo { get; } = repo;
}

/// <summary>
/// Cached GitHub reads use the server credential, so they may only target repositories
/// listed in admin-controlled configuration. Caller-editable project fields are not approval.
/// </summary>
public sealed class GitHubRepoAllowlist(FleetWorkerOptions options) : IGitHubRepoAllowlist
{
    public static IGitHubRepoAllowlist AllowAll { get; } = new AllowAllGitHubRepos();

    public Task EnsureApprovedAsync(string owner, string repo, CancellationToken ct)
    {
        if (!IsApproved(owner, repo))
            throw new GitHubRepoNotApprovedException(owner, repo);
        return Task.CompletedTask;
    }

    public Task<bool> IsApprovedAsync(string owner, string repo, CancellationToken ct) =>
        Task.FromResult(IsApproved(owner, repo));

    public bool IsApproved(string owner, string repo)
    {
        var key = Canonical(owner, repo);
        if (key is null)
            return false;

        foreach (var configured in options.GitHubAllowedRepositories)
        {
            if (TryCanonical(configured, out var allowed) && allowed == key)
                return true;
        }

        return false;
    }

    internal static bool TryCanonical(string? value, out string key)
    {
        key = "";
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().Trim('/');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
                return false;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length < 2)
                return false;
            trimmed = $"{segments[0]}/{segments[1]}";
            if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^4];
        }

        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            return false;
        var canonical = Canonical(parts[0], parts[1]);
        if (canonical is null)
            return false;
        key = canonical;
        return true;
    }

    private static string? Canonical(string owner, string repo)
    {
        var key = $"{owner.Trim()}/{repo.Trim()}";
        return Regex.IsMatch(key, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")
            ? key.ToLowerInvariant()
            : null;
    }

    private sealed class AllowAllGitHubRepos : IGitHubRepoAllowlist
    {
        public Task EnsureApprovedAsync(string owner, string repo, CancellationToken ct) => Task.CompletedTask;
    }
}
