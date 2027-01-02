using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Resolves the GitHub <c>owner/name</c> and default branch a Fleet runner should use
/// for a queued card. Card override wins, then a <c>repo:owner/name</c> token, then the
/// card's GitHub link, then the project's default repository.
/// </summary>
public static partial class FleetRepoResolver
{
    public const string DefaultBranchFallback = "master";
    public const int MaxOwnerNameLength = 200;
    public const int MaxBranchLength = 200;

    // Trailing hyphen is a valid GitHub name character, so the token cannot end at a word boundary.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])repo:([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)(?![A-Za-z0-9_.-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepoToken();

    public static string? NormalizeOwnerName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith("repo:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..].Trim();
        if (trimmed.Length is 0 or > MaxOwnerNameLength)
            throw new ValidationException($"repository must be owner/name and at most {MaxOwnerNameLength} characters.");
        var parts = trimmed.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0
            || parts[0].Contains(' ') || parts[1].Contains(' ')
            || parts.Any(p => p.Any(ch => char.IsControl(ch) || ch is '\\' or '?' or '#')))
            throw new ValidationException("repository must be owner/name.");
        return $"{parts[0]}/{parts[1]}";
    }

    public static string? TryNormalizeOwnerName(string? value)
    {
        try { return NormalizeOwnerName(value); }
        catch (ValidationException) { return null; }
    }

    public static string? FromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return null;
        var match = RepoToken().Match(description);
        return match.Success ? TryNormalizeOwnerName(match.Groups[1].Value) : null;
    }

    public static string NormalizeBranch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DefaultBranchFallback;
        var trimmed = value.Trim();
        if (trimmed.Length > MaxBranchLength || trimmed.Any(char.IsControl))
            throw new ValidationException($"defaultBranch must be at most {MaxBranchLength} characters.");
        return trimmed;
    }

    public static string? ResolveRepository(
        string? cardOverride,
        string? description,
        string? linkOwner,
        string? linkName,
        Project project)
    {
        if (TryNormalizeOwnerName(cardOverride) is { } fromCard)
            return fromCard;
        if (FromDescription(description) is { } fromToken)
            return fromToken;
        if (!string.IsNullOrWhiteSpace(linkOwner) && !string.IsNullOrWhiteSpace(linkName)
            && TryNormalizeOwnerName($"{linkOwner.Trim()}/{linkName.Trim()}") is { } fromLink)
            return fromLink;
        return ResolveProjectDefault(project);
    }

    /// <summary>Resolve the GitHub <c>owner/name</c> for a card, or null when none is known.</summary>
    public static async Task<string?> ResolveForTaskAsync(AppDbContext db, int taskId, CancellationToken ct = default)
    {
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
            .Include(t => t.ExternalLinks)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task?.Feature is null)
            return null;
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == task.Feature.ProjectId, ct);
        if (project is null)
            return null;
        var link = task.ExternalLinks
            .Where(l => l.Provider == ExternalProvider.GitHub && l.Kind == ExternalLinkKind.Issue && l.State == ExternalLinkState.Active)
            .OrderBy(l => l.Id)
            .FirstOrDefault();
        return ResolveRepository(task.RepositoryOverride, task.Description, link?.RepositoryOwner, link?.RepositoryName, project);
    }

    /// <summary>
    /// Project default <c>owner/name</c>. A short display label such as <c>service</c> is
    /// ignored so a GitHub repository URL or sync identity can still be used.
    /// </summary>
    public static string? ResolveProjectDefault(Project project)
    {
        if (TryNormalizeOwnerName(project.RepositoryName) is { } named)
            return named;
        var display = ProjectRepositoryHelper.ResolveDisplay(
            repositoryName: null,
            project.RepositoryUrl,
            project.SyncProvider,
            project.SyncOrganization,
            project.SyncProject);
        return TryNormalizeOwnerName(display?.Name);
    }
}
