using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public interface IGitHubRepoAllowlist
{
    Task EnsureApprovedAsync(string owner, string repo, CancellationToken ct);
}

public sealed class GitHubRepoNotApprovedException(string owner, string repo)
    : Exception($"GitHub reads are limited to repositories configured on KanbanFlow projects.")
{
    public string Owner { get; } = owner;
    public string Repo { get; } = repo;
}

/// <summary>
/// Cached GitHub reads use the server credential, so they may only target repositories
/// already bound to a KanbanFlow project or listed in the configured allowlist.
/// </summary>
public sealed class GitHubRepoAllowlist(
    IDbContextFactory<AppDbContext> factory,
    FleetWorkerOptions options) : IGitHubRepoAllowlist
{
    public static IGitHubRepoAllowlist AllowAll { get; } = new AllowAllGitHubRepos();

    public async Task EnsureApprovedAsync(string owner, string repo, CancellationToken ct)
    {
        if (!await IsApprovedAsync(owner, repo, ct).ConfigureAwait(false))
            throw new GitHubRepoNotApprovedException(owner, repo);
    }

    public async Task<bool> IsApprovedAsync(string owner, string repo, CancellationToken ct)
    {
        var key = Canonical(owner, repo);
        if (key is null)
            return false;

        foreach (var configured in options.GitHubAllowedRepositories)
        {
            if (TryCanonical(configured, out var allowed) && allowed == key)
                return true;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var projects = await db.Projects.AsNoTracking()
            .Select(p => new { p.RepositoryName, p.RepositoryUrl, p.SyncProvider, p.SyncOrganization, p.SyncProject })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var project in projects)
        {
            if (TryCanonical(project.RepositoryName, out var fromName) && fromName == key)
                return true;
            if (TryCanonical(project.RepositoryUrl, out var fromUrl) && fromUrl == key)
                return true;
            if (project.SyncProvider == ProjectSyncProvider.GitHub
                && TryCanonical($"{project.SyncOrganization}/{project.SyncProject}", out var fromSync)
                && fromSync == key)
                return true;
        }

        var links = await db.ExternalWorkItemLinks.AsNoTracking()
            .Where(l => l.Provider == ExternalProvider.GitHub)
            .Select(l => new { l.RepositoryOwner, l.RepositoryName, l.Url })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var link in links)
        {
            if (TryCanonical($"{link.RepositoryOwner}/{link.RepositoryName}", out var fromLink) && fromLink == key)
                return true;
            if (TryCanonical(link.Url, out var fromLinkUrl) && fromLinkUrl == key)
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
