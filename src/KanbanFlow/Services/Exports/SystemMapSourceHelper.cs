using System.Text.RegularExpressions;
using KanbanFlow.Services.ExternalSync;
using Microsoft.Extensions.Configuration;

namespace KanbanFlow.Services.Exports;

public sealed record SystemMapSourceConfig(
    int ProjectId,
    string? StudioUrl,
    string? Slug,
    string? SourcePath,
    string? LocalDocsRootPath);

public sealed record StudioSystemOption(
    string Slug,
    string Title,
    string? Subtitle,
    int ViewCount,
    int NodeCount,
    int Revision);

public sealed record StudioDiscoveryResult(
    bool Available,
    string? StudioUrl,
    IReadOnlyList<StudioSystemOption> Systems,
    string? Error);

public sealed record StudioNodeOption(
    string ViewSlug,
    string ViewTitle,
    string NodeId,
    string Title,
    string Sub,
    string Zone,
    string Type,
    string Status);

public sealed record StudioCatalogResult(
    bool Success,
    string? SystemSlug,
    string? SystemTitle,
    string? DefaultViewSlug,
    List<StudioNodeOption> Nodes,
    string? Error);

/// <summary>
/// Validates, normalizes, and resolves project-level System Map Studio URLs, system slugs,
/// and custom file/folder/HTTP map sources.
/// </summary>
public static partial class SystemMapSourceHelper
{
    public const int MaxUrlLength = 2048;
    public const int MaxSlugLength = 120;
    public const int MaxPathLength = 1024;
    public const long MaxRemoteBytes = 25L * 1024 * 1024;
    public const string StudioHttpClientName = "SystemMapStudio";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSlugRegex();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*://", RegexOptions.CultureInvariant)]
    private static partial Regex AnyUriSchemeRegex();

    public static bool IsHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasUriScheme(string value)
        => !string.IsNullOrWhiteSpace(value) && AnyUriSchemeRegex().IsMatch(value.Trim());

    public static bool IsAllowedRemoteUri(Uri? uri)
        => uri is not null
           && uri.IsAbsoluteUri
           && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
               || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
           && !string.IsNullOrWhiteSpace(uri.Host)
           && string.IsNullOrEmpty(uri.UserInfo);

    public static bool TryNormalizeStudioUrl(string? value, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            error = "SystemMapStudioUrl cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxUrlLength)
        {
            error = $"SystemMapStudioUrl must be at most {MaxUrlLength} characters.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !IsAllowedRemoteUri(uri))
        {
            error = "SystemMapStudioUrl must be a valid http or https URL without embedded credentials.";
            return false;
        }

        normalized = trimmed.TrimEnd('/');
        return true;
    }

    public static bool TryNormalizeSlug(string? value, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            error = "SystemMapSlug cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxSlugLength)
        {
            error = $"SystemMapSlug must be at most {MaxSlugLength} characters.";
            return false;
        }

        if (!ValidSlugRegex().IsMatch(trimmed))
        {
            error = "SystemMapSlug may only contain letters, digits, dots, hyphens, and underscores (starting with a letter or digit).";
            return false;
        }

        normalized = trimmed;
        return true;
    }

    public static bool TryNormalizeSourcePath(
        string? value,
        IConfiguration? config,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var trimmed = value.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            error = "SystemMapSourcePath cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxPathLength)
        {
            error = $"SystemMapSourcePath must be at most {MaxPathLength} characters.";
            return false;
        }

        if (IsHttpUrl(trimmed))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !IsAllowedRemoteUri(uri))
            {
                error = "SystemMapSourcePath URL must be a valid http or https URL without embedded credentials.";
                return false;
            }

            normalized = trimmed;
            return true;
        }

        if (HasUriScheme(trimmed))
        {
            error = "SystemMapSourcePath URL must use http or https.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "SystemMapSourcePath must be an absolute file/directory path or an http/https URL.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "SystemMapSourcePath is not a valid file or directory path.";
            return false;
        }

        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(fullPath) || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            error = "SystemMapSourcePath cannot be a bare drive or filesystem root.";
            return false;
        }

        var isDir = Directory.Exists(fullPath);
        var isFile = !isDir && File.Exists(fullPath);
        if (!isDir && !isFile)
        {
            error = $"SystemMapSourcePath '{fullPath}' does not exist.";
            return false;
        }

        if (isFile)
        {
            var ext = Path.GetExtension(fullPath);
            if (!string.Equals(ext, ".js", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
            {
                error = "SystemMapSourcePath file must be a .js or .json system map data file.";
                return false;
            }
        }

        if (!ProjectDocAssetStorage.TryResolveRealPath(fullPath, out var realPath))
        {
            error = "SystemMapSourcePath could not be resolved.";
            return false;
        }

        var realRoot = Path.GetPathRoot(realPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(realPath) || string.Equals(realPath, realRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = "SystemMapSourcePath cannot be a bare drive or filesystem root.";
            return false;
        }

        var (hasAllowedRootConfig, allowedRoots) = GetConfiguredAllowedDocsRoots(config);
        if (hasAllowedRootConfig && !allowedRoots.Any(r => ProjectDocAssetStorage.IsWithinDirectory(realPath, r, allowEqual: true)))
        {
            error = "SystemMapSourcePath must be inside a configured allowed root directory.";
            return false;
        }

        normalized = realPath;
        return true;
    }

    public static (bool HasConfiguredRoots, List<string> ResolvedRoots) GetConfiguredAllowedDocsRoots(IConfiguration? config)
    {
        var rawEntries = new List<string>();

        void AddDelimitedEntries(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            foreach (var part in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part))
                    rawEntries.Add(part);
            }
        }

        AddDelimitedEntries(config?["Workflow:ProjectsRoot"]);
        AddDelimitedEntries(config?["KANBANFLOW_ALLOWED_DOCS_ROOTS"]);

        if (rawEntries.Count == 0)
            return (false, []);

        var resolved = new List<string>();
        foreach (var entry in rawEntries)
        {
            if (Directory.Exists(entry) && ProjectDocAssetStorage.TryResolveRealPath(entry, out var realEntry))
                resolved.Add(realEntry);
        }

        return (true, resolved);
    }

    public const int MaxNodeIdentifierLength = 120;

    public static bool TryNormalizeMapIdentifier(
        string? raw,
        string fieldName,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim();
        if (ContainsControlCharacter(trimmed))
        {
            error = $"{fieldName} cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxNodeIdentifierLength)
        {
            error = $"{fieldName} must be {MaxNodeIdentifierLength} characters or fewer.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            var isValid = (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch is '.' or '_' or ':' or '-';
            if (!isValid)
            {
                error = $"{fieldName} may only contain letters, digits, '.', '_', ':', and '-'.";
                return false;
            }
        }

        normalized = trimmed;
        return true;
    }

    public static string? ResolveEffectiveStudioUrl(string? projectStudioUrl, IConfiguration? config)
    {
        if (TryNormalizeStudioUrl(projectStudioUrl, out var normalizedProjectUrl, out _)
            && !string.IsNullOrWhiteSpace(normalizedProjectUrl))
        {
            return normalizedProjectUrl;
        }

        var configuredDefault = config?["KANBANFLOW_SYSTEM_MAP_STUDIO_URL"]
            ?? config?["SYSTEM_MAP_STUDIO_URL"]
            ?? config?["SystemMapStudio:BaseUrl"];
        if (TryNormalizeStudioUrl(configuredDefault, out var normalizedDefault, out _)
            && !string.IsNullOrWhiteSpace(normalizedDefault))
        {
            return normalizedDefault;
        }

        return null;
    }

    public static string? ResolveBrowserStudioUrl(string? projectStudioUrl, IConfiguration? config)
    {
        var configuredPublic = ConfiguredPublicStudioUrl(config);
        if (TryNormalizeStudioUrl(projectStudioUrl, out var normalizedProjectUrl, out _)
            && !string.IsNullOrWhiteSpace(normalizedProjectUrl))
        {
            // A project URL that only repeats the server's configured Studio URL names the address
            // the server uses; the browser reaches that same Studio through the public URL.
            if (configuredPublic is not null
                && SameStudioUrl(normalizedProjectUrl, ResolveEffectiveStudioUrl(null, config)))
            {
                return configuredPublic;
            }
            return normalizedProjectUrl;
        }

        return configuredPublic ?? ResolveEffectiveStudioUrl(projectStudioUrl, config);
    }

    /// <summary>
    /// The Studio URL to store on a project linked to a system found at <paramref name="normalizedUrl"/>.
    /// A URL that matches the configured server URL or the configured public URL is stored as null,
    /// so the configured pair keeps applying. Storing it would make that one URL serve both the
    /// server's fetches and the browser's frame, which breaks a deployment that needs two addresses.
    /// </summary>
    public static string? ProjectStudioUrlForLink(string? normalizedUrl, IConfiguration? config) =>
        SameStudioUrl(normalizedUrl, ResolveEffectiveStudioUrl(null, config))
            || SameStudioUrl(normalizedUrl, ConfiguredPublicStudioUrl(config))
            ? null
            : normalizedUrl;

    private static string? ConfiguredPublicStudioUrl(IConfiguration? config) =>
        TryNormalizeStudioUrl(config?["KANBANFLOW_SYSTEM_MAP_PUBLIC_URL"], out var normalized, out _)
            && !string.IsNullOrWhiteSpace(normalized)
            ? normalized
            : null;

    private static bool SameStudioUrl(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public static Uri BuildStudioBundleUri(string studioBaseUrl, string slug)
        => new($"{studioBaseUrl.TrimEnd('/')}/api/systems/{Uri.EscapeDataString(slug.Trim())}/bundle", UriKind.Absolute);

    public static Uri BuildStudioSystemsListUri(string studioBaseUrl)
        => new($"{studioBaseUrl.TrimEnd('/')}/api/systems", UriKind.Absolute);

    private static string BuildStudioHashFragment(string slug, string? viewSlug, string? nodeId)
    {
        var hash = $"/{Uri.EscapeDataString(slug.Trim())}";
        if (!string.IsNullOrWhiteSpace(viewSlug))
            hash += $"/{Uri.EscapeDataString(viewSlug.Trim())}";
        if (!string.IsNullOrWhiteSpace(nodeId))
            hash += $"?node={Uri.EscapeDataString(nodeId.Trim())}";
        return hash;
    }

    public static Uri BuildStudioOpenUri(string studioBaseUrl, string slug, string? viewSlug = null, string? nodeId = null)
    {
        var hash = BuildStudioHashFragment(slug, viewSlug, nodeId);
        return new Uri($"{studioBaseUrl.TrimEnd('/')}/#{hash}", UriKind.Absolute);
    }

    public static Uri BuildStudioEmbedUri(
        string studioBaseUrl,
        string slug,
        string? viewSlug = null,
        string? nodeId = null,
        int? kanbanProjectId = null,
        string? kanbanOrigin = null)
    {
        var queryParams = new List<string> { "embed=1" };
        if (kanbanProjectId is > 0)
            queryParams.Add($"kfProject={kanbanProjectId.Value}");
        if (!string.IsNullOrWhiteSpace(kanbanOrigin))
            queryParams.Add($"kfOrigin={Uri.EscapeDataString(kanbanOrigin.Trim())}");

        var hash = BuildStudioHashFragment(slug, viewSlug, nodeId);
        return new Uri($"{studioBaseUrl.TrimEnd('/')}/?{string.Join("&", queryParams)}#{hash}", UriKind.Absolute);
    }

    public static bool TryValidateProjectMapConfig(
        string? studioUrl,
        string? slug,
        string? sourcePath,
        IConfiguration? config,
        out string? normalizedStudioUrl,
        out string? normalizedSlug,
        out string? normalizedSourcePath,
        out string? error)
    {
        normalizedStudioUrl = null;
        normalizedSlug = null;
        normalizedSourcePath = null;

        if (!TryNormalizeStudioUrl(studioUrl, out normalizedStudioUrl, out error))
            return false;
        if (!TryNormalizeSlug(slug, out normalizedSlug, out error))
            return false;
        if (!TryNormalizeSourcePath(sourcePath, config, out normalizedSourcePath, out error))
            return false;

        return true;
    }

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
