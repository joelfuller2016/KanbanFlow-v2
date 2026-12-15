using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>Resolved project repository display label, validated URL, and origin metadata.</summary>
public sealed record ProjectRepositoryDisplay(string? Name, string? Url, bool IsDerivedFromSync);

/// <summary>Validates and resolves project source repository metadata and clickable URLs.</summary>
public static class ProjectRepositoryHelper
{
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// Validates and normalizes an optional short repository name (trims whitespace; blanks become <c>null</c>).
    /// </summary>
    public static bool TryNormalizeName(string? value, out string? normalized, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = null;
            error = null;
            return true;
        }

        var trimmed = value.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            normalized = null;
            error = "RepositoryName cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxNameLength)
        {
            normalized = null;
            error = $"RepositoryName must be at most {MaxNameLength} characters.";
            return false;
        }

        normalized = trimmed;
        error = null;
        return true;
    }

    /// <summary>
    /// Validates and normalizes an optional repository URL (accepts absolute <c>http</c>/<c>https</c> URLs only).
    /// </summary>
    public static bool TryNormalizeUrl(string? value, out string? normalized, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = null;
            error = null;
            return true;
        }

        var trimmed = value.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            normalized = null;
            error = "RepositoryUrl cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxUrlLength)
        {
            normalized = null;
            error = $"RepositoryUrl must be at most {MaxUrlLength} characters.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            normalized = null;
            error = "RepositoryUrl must be a valid http or https URL.";
            return false;
        }

        normalized = trimmed;
        error = null;
        return true;
    }

    /// <summary>
    /// Resolves repository display metadata from explicit project fields, falling back cleanly to sync settings when present.
    /// </summary>
    public static ProjectRepositoryDisplay? ResolveDisplay(
        string? repositoryName,
        string? repositoryUrl,
        ProjectSyncProvider syncProvider = ProjectSyncProvider.None,
        string? syncOrganization = null,
        string? syncProject = null)
    {
        var name = TryNormalizeName(repositoryName, out var normalizedName, out _) ? normalizedName : null;
        var url = TryNormalizeUrl(repositoryUrl, out var normalizedUrl, out _) ? normalizedUrl : null;
        var isDerived = false;

        if (url is null && !string.IsNullOrWhiteSpace(syncOrganization) && !string.IsNullOrWhiteSpace(syncProject))
        {
            var org = syncOrganization.Trim().Trim('/');
            var proj = syncProject.Trim().Trim('/');

            if (syncProvider == ProjectSyncProvider.GitHub && org.Length > 0 && proj.Length > 0)
            {
                var candidateUrl = $"https://github.com/{org}/{proj}";
                if (TryNormalizeUrl(candidateUrl, out var validUrl, out _))
                {
                    url = validUrl;
                    name ??= $"{org}/{proj}";
                    isDerived = true;
                }
            }
            else if (syncProvider == ProjectSyncProvider.AzureDevOps && org.Length > 0 && proj.Length > 0)
            {
                var baseUrl = org.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || org.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    ? syncOrganization.Trim().TrimEnd('/')
                    : $"https://dev.azure.com/{Uri.EscapeDataString(org)}";
                var candidateUrl = $"{baseUrl}/{Uri.EscapeDataString(proj)}";
                if (TryNormalizeUrl(candidateUrl, out var validUrl, out _))
                {
                    url = validUrl;
                    name ??= syncProject.Trim();
                    isDerived = true;
                }
            }
        }

        if (url is not null && name is null)
        {
            name = DeriveNameFromUrl(url);
        }

        return name is null && url is null
            ? null
            : new ProjectRepositoryDisplay(name, url, isDerived);
    }

    private static string? DeriveNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return null;

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments.Length >= 2 && IsStandardGitHost(uri.Host))
        {
            var repoSegment = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                ? segments[1][..^4]
                : segments[1];
            return $"{segments[0]}/{repoSegment}";
        }

        return segments.Length > 0
            ? $"{uri.Host}/{string.Join('/', segments)}"
            : uri.Host;
    }

    private static bool IsStandardGitHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("bitbucket.org", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsControlCharacter(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }
}
