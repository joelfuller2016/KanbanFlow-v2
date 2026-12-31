using System.Text.RegularExpressions;
using KanbanFlow.Models;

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

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubOwnerName();

    /// <summary>
    /// Validates a repository typed into the project settings. Stricter than
    /// <see cref="NormalizeOwnerName"/>, which must keep reading values stored earlier.
    /// </summary>
    public static string? ValidateRepositorySetting(string? value)
    {
        var name = NormalizeOwnerName(value);
        if (name is null) return null;
        if (!GitHubOwnerName().IsMatch(name) || name.Split('/').Any(part => part is "." or ".."))
            throw new ValidationException(
                "repository must be owner/name using only letters, numbers, hyphens, underscores, and periods.");
        return name;
    }

    /// <summary>
    /// Validates a branch typed into the project settings against git's ref name rules, so a
    /// runner is never handed a branch it cannot check out. Blank clears the setting.
    /// </summary>
    public static string? ValidateBranchSetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var branch = NormalizeBranch(value);
        var invalid = branch is "@"
            || branch.StartsWith('-')
            || branch.EndsWith('.')
            || branch.Contains("..", StringComparison.Ordinal)
            || branch.Contains("@{", StringComparison.Ordinal)
            || branch.Any(ch => char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            || branch.Split('/').Any(part => part.Length == 0 || part.StartsWith('.')
                || part.EndsWith(".lock", StringComparison.Ordinal));
        if (invalid)
            throw new ValidationException("defaultBranch is not a valid git branch name.");
        return branch;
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
