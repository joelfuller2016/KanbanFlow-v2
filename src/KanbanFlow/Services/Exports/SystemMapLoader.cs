using System.Net;
using System.Text;
using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services.ExternalSync;
using Microsoft.Extensions.Configuration;

namespace KanbanFlow.Services.Exports;

/// <summary>
/// Safely locates, fetches, and parses System Map data from System Map Studio, a custom
/// server file/directory or remote HTTP/HTTPS URL, uploaded project doc assets, or a project's
/// linked <c>LocalDocsRootPath</c>, without executing JavaScript.
/// </summary>
public sealed class SystemMapLoader(
    ProjectDocAssetStorage? managedAssetStorage = null,
    IHttpClientFactory? httpClientFactory = null,
    IConfiguration? configuration = null)
{
    private const int MaxRedirects = 3;
    private const string HtmlResponseErrorMessage =
        "Received an HTML page instead of System Map JSON (the URL may require Cloudflare Access or SSO sign-in). "
        + "If System Map Studio runs on the same machine/server, use its local URL such as http://127.0.0.1:5130.";
    private readonly ProjectDocAssetStorage? _managedAssetStorage = managedAssetStorage;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IConfiguration? _configuration = configuration;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly string[] PreferredFileNames =
    [
        "system-map-data.js",
        "map-data.js"
    ];

    public string? DefaultStudioUrl
        => SystemMapSourceHelper.ResolveEffectiveStudioUrl(null, _configuration);

    internal IConfiguration? Configuration => _configuration;

    public string? ResolveMapDataPath(string? localDocsRootPath)
    {
        if (string.IsNullOrWhiteSpace(localDocsRootPath))
            return null;

        var trimmed = localDocsRootPath.Trim();
        var dataDirectories = new List<string>
        {
            Path.Combine(trimmed, "interactive-system-map", "data"),
            Path.Combine(trimmed, "data")
        };

        var parent = Directory.GetParent(trimmed);
        if (parent is not null)
        {
            dataDirectories.Add(Path.Combine(parent.FullName, "interactive-system-map", "data"));
        }

        return FindMapDataFileInDirectories(dataDirectories, includeJson: false);
    }

    public string? ResolveMapDataPath(int projectId, string? localDocsRootPath)
        => ResolveManagedAssetPath(projectId) ?? ResolveMapDataPath(localDocsRootPath);

    public string? ResolveManagedAssetPath(int projectId)
    {
        if (_managedAssetStorage is null || projectId <= 0)
            return null;

        var managedRoot = _managedAssetStorage.GetProjectDocsRoot(projectId);
        if (!Directory.Exists(managedRoot))
            return null;

        var managedDirs = new[]
        {
            Path.Combine(managedRoot, "interactive-system-map", "data"),
            Path.Combine(managedRoot, "data"),
            managedRoot
        };

        return FindMapDataFileInDirectories(managedDirs, includeJson: true);
    }

    public string? ResolveCustomLocalPath(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        var trimmed = sourcePath.Trim();
        if (File.Exists(trimmed))
            return TryValidateLocalCandidate(trimmed, containerRootDir: null, out var realFile) ? realFile : null;

        if (!Directory.Exists(trimmed))
            return null;

        if (!ProjectDocAssetStorage.TryResolveRealPath(trimmed, out var realDir))
            return null;

        var dirs = new[]
        {
            Path.Combine(realDir, "interactive-system-map", "data"),
            Path.Combine(realDir, "data"),
            realDir
        };

        var candidate = FindMapDataFileInDirectories(dirs, includeJson: true);
        if (candidate is null)
            return null;

        return TryValidateLocalCandidate(candidate, containerRootDir: realDir, out var realCandidate)
            ? realCandidate
            : null;
    }

    private bool TryValidateLocalCandidate(string candidatePath, string? containerRootDir, out string resolvedRealPath)
    {
        resolvedRealPath = string.Empty;
        if (!ProjectDocAssetStorage.TryResolveRealPath(candidatePath, out var realPath)
            || !File.Exists(realPath))
        {
            return false;
        }

        var ext = Path.GetExtension(realPath);
        if (!string.Equals(ext, ".js", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(containerRootDir)
            && !ProjectDocAssetStorage.IsWithinDirectory(realPath, containerRootDir, allowEqual: false))
        {
            return false;
        }

        var (hasAllowedRootConfig, allowedRoots) = SystemMapSourceHelper.GetConfiguredAllowedDocsRoots(_configuration);
        if (hasAllowedRootConfig
            && !allowedRoots.Any(r => ProjectDocAssetStorage.IsWithinDirectory(realPath, r, allowEqual: true)))
        {
            return false;
        }

        resolvedRealPath = realPath;
        return true;
    }

    private static string? FindMapDataFileInDirectories(IEnumerable<string> dataDirectories, bool includeJson)
    {
        foreach (var dir in dataDirectories)
        {
            if (!Directory.Exists(dir))
                continue;

            foreach (var preferred in PreferredFileNames)
            {
                var candidate = Path.Combine(dir, preferred);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }

            var discoveredJs = Directory
                .EnumerateFiles(dir, "*-map-data.js", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (discoveredJs is not null)
                return Path.GetFullPath(discoveredJs);

            if (includeJson)
            {
                var discoveredJson = Directory
                    .EnumerateFiles(dir, "*-map-data.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (discoveredJson is not null)
                    return Path.GetFullPath(discoveredJson);
            }
        }

        return null;
    }

    public Task<SystemMapData?> LoadFromProjectRootAsync(string? localDocsRootPath, CancellationToken ct = default)
        => LoadFromProjectRootAsync(projectId: 0, localDocsRootPath, ct);

    public Task<SystemMapData?> LoadFromProjectRootAsync(int projectId, string? localDocsRootPath, CancellationToken ct = default)
        => LoadAsync(new SystemMapSourceConfig(projectId, null, null, null, localDocsRootPath), ct);

    public async Task<SystemMapData?> LoadAsync(SystemMapSourceConfig source, CancellationToken ct = default)
    {
        var (data, _) = await LoadResolvedAsync(source, ct);
        return data;
    }

    public async Task<SystemMapData> LoadAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var raw = await File.ReadAllTextAsync(filePath, ct);
        return ParseContent(raw, filePath);
    }

    public static SystemMapData ParseContent(string rawContent, string? sourceLabel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawContent);
        var json = ExtractJsonObject(rawContent);
        var parsed = JsonSerializer.Deserialize<SystemMapData>(json, JsonOptions)
            ?? throw new InvalidOperationException(
                $"Failed to parse system map data{(string.IsNullOrWhiteSpace(sourceLabel) ? "" : $" from '{sourceLabel}'")}.");

        HydrateExecutiveMetadata(parsed);
        return parsed;
    }

    public Task<SystemMapAvailability> InspectAvailabilityAsync(string? localDocsRootPath, CancellationToken ct = default)
        => InspectAvailabilityAsync(projectId: 0, localDocsRootPath, ct);

    public Task<SystemMapAvailability> InspectAvailabilityAsync(int projectId, string? localDocsRootPath, CancellationToken ct = default)
        => InspectAvailabilityAsync(new SystemMapSourceConfig(projectId, null, null, null, localDocsRootPath), ct);

    public async Task<SystemMapAvailability> InspectAvailabilityAsync(SystemMapSourceConfig source, CancellationToken ct = default)
    {
        var (_, availability) = await LoadResolvedAsync(source, ct);
        return availability;
    }

    public async Task<StudioDiscoveryResult> DiscoverStudioSystemsAsync(string? studioUrlOverride, CancellationToken ct = default)
    {
        string? baseUrl;
        if (!string.IsNullOrWhiteSpace(studioUrlOverride))
        {
            if (!SystemMapSourceHelper.TryNormalizeStudioUrl(studioUrlOverride, out baseUrl, out var urlError))
                return new StudioDiscoveryResult(false, null, [], urlError);
        }
        else
        {
            baseUrl = SystemMapSourceHelper.ResolveEffectiveStudioUrl(null, _configuration);
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
            return new StudioDiscoveryResult(false, null, [], "System Map Studio URL is not configured.");

        try
        {
            var listUri = SystemMapSourceHelper.BuildStudioSystemsListUri(baseUrl);
            var raw = await FetchRemoteTextAsync(listUri, ct);
            var rawList = JsonSerializer.Deserialize<List<StudioSystemOption>>(raw, JsonOptions) ?? [];
            var sorted = rawList
                .Where(s => !string.IsNullOrWhiteSpace(s.Slug))
                .OrderBy(s => string.IsNullOrWhiteSpace(s.Title) ? s.Slug : s.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Slug, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new StudioDiscoveryResult(true, baseUrl, sorted, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new StudioDiscoveryResult(false, baseUrl, [], ex.Message);
        }
    }

    public async Task<StudioCatalogResult> LoadNodeCatalogAsync(Project project, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var slug = string.IsNullOrWhiteSpace(project.SystemMapSlug) ? null : project.SystemMapSlug.Trim();
        var studioBaseUrl = SystemMapSourceHelper.ResolveEffectiveStudioUrl(project.SystemMapStudioUrl, _configuration);
        SystemMapData? data = null;
        string? loadError = null;

        if (!string.IsNullOrWhiteSpace(slug) && !string.IsNullOrWhiteSpace(studioBaseUrl))
        {
            var bundleUri = SystemMapSourceHelper.BuildStudioBundleUri(studioBaseUrl, slug);
            try
            {
                var raw = await FetchRemoteTextAsync(bundleUri, ct);
                data = JsonSerializer.Deserialize<SystemMapData>(raw, JsonOptions);
                if (data is null)
                    loadError = "System Map Studio returned an empty bundle.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                loadError = $"Could not load system '{slug}' from System Map Studio ({studioBaseUrl}): {ex.Message}";
            }
        }

        if (data is null)
        {
            var hasManagedAsset = ResolveManagedAssetPath(project.Id) is not null;
            if (!string.IsNullOrWhiteSpace(project.SystemMapSourcePath)
                || !string.IsNullOrWhiteSpace(project.LocalDocsRootPath)
                || hasManagedAsset)
            {
                var config = new SystemMapSourceConfig(
                    project.Id,
                    null,
                    null,
                    project.SystemMapSourcePath,
                    project.LocalDocsRootPath);
                var (resolvedData, availability) = await LoadResolvedAsync(config, ct);
                if (resolvedData is not null)
                {
                    data = resolvedData;
                    loadError = null;
                }
                else
                {
                    loadError ??= availability.DiagnosticError ?? "System map data is unavailable.";
                }
            }
            else if (string.IsNullOrWhiteSpace(loadError))
            {
                return new StudioCatalogResult(false, slug, null, null, [], "System Map is not configured for this project.");
            }
        }

        if (data is null)
            return new StudioCatalogResult(false, slug, null, null, [], loadError ?? "Unable to load System Map catalog.");

        var orderedViews = new List<(string Slug, SystemMapView View, string? FallbackTitle, string? FallbackTabLabel)>();
        var seenViews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ordered in data.ViewOrder)
        {
            var vKey = string.IsNullOrWhiteSpace(ordered.Id) ? null : ordered.Id.Trim();
            if (string.IsNullOrWhiteSpace(vKey) || !seenViews.Add(vKey))
                continue;

            SystemMapView? canonical = data.Views.TryGetValue(vKey, out var fromDict) && fromDict.Nodes.Count > 0
                ? fromDict
                : ordered;
            orderedViews.Add((vKey, canonical, ordered.Title, ordered.TabLabel));
        }

        foreach (var kv in data.Views.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var vKey = string.IsNullOrWhiteSpace(kv.Key) ? kv.Value.Id?.Trim() : kv.Key.Trim();
            if (string.IsNullOrWhiteSpace(vKey) || !seenViews.Add(vKey))
                continue;
            orderedViews.Add((vKey, kv.Value, kv.Value.Title, kv.Value.TabLabel));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new List<StudioNodeOption>();
        foreach (var (viewSlug, view, fallbackTitle, fallbackTab) in orderedViews)
        {
            var viewTitle = !string.IsNullOrWhiteSpace(view.TabLabel)
                ? view.TabLabel.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackTab)
                    ? fallbackTab.Trim()
                    : (!string.IsNullOrWhiteSpace(view.Title)
                        ? view.Title.Trim()
                        : (!string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle.Trim() : viewSlug)));

            foreach (var node in view.Nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Id))
                    continue;
                var key = $"{viewSlug}\u001f{node.Id}";
                if (!seen.Add(key))
                    continue;

                options.Add(new StudioNodeOption(
                    viewSlug,
                    viewTitle,
                    node.Id,
                    string.IsNullOrWhiteSpace(node.Title) ? node.Id : node.Title,
                    node.Sub ?? string.Empty,
                    node.Zone ?? string.Empty,
                    node.Type ?? string.Empty,
                    node.Status ?? string.Empty));
            }
        }

        var defaultView = !string.IsNullOrWhiteSpace(data.DefaultViewSlug)
            ? data.DefaultViewSlug
            : orderedViews.FirstOrDefault().Slug;

        return new StudioCatalogResult(true, slug, data.Title, defaultView, options, null);
    }

    public async Task<(SystemMapData? Data, SystemMapAvailability Availability)> LoadResolvedAsync(
        SystemMapSourceConfig source,
        CancellationToken ct = default)
    {
        string? studioError = null;
        string? customError = null;

        // 1. Live System Map Studio bundle when a slug (and Studio URL) are configured
        if (!string.IsNullOrWhiteSpace(source.Slug))
        {
            var slug = source.Slug.Trim();
            var studioBaseUrl = SystemMapSourceHelper.ResolveEffectiveStudioUrl(source.StudioUrl, _configuration);
            if (string.IsNullOrWhiteSpace(studioBaseUrl))
            {
                studioError = "System Map Studio URL is not configured for this slug.";
            }
            else
            {
                var bundleUri = SystemMapSourceHelper.BuildStudioBundleUri(studioBaseUrl, slug);
                try
                {
                    var raw = await FetchRemoteTextAsync(bundleUri, ct);
                    var data = ParseContent(raw, bundleUri.ToString());
                    if (TryBuildAvailability(
                        data,
                        bundleUri.ToString(),
                        sourceKind: "studio",
                        sourceDisplay: $"System Map Studio ({slug})",
                        fallbackDiagnostic: null,
                        out var studioAvail))
                    {
                        return (data, studioAvail);
                    }

                    studioError = $"System '{slug}' in System Map Studio ({studioBaseUrl}) does not contain any diagram views with nodes.";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    studioError = $"Could not load system '{slug}' from System Map Studio ({studioBaseUrl}): {ex.Message}";
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(source.StudioUrl))
        {
            studioError = "System Map Studio URL is configured, but no System Slug is selected. Click 'Browse Systems' to choose a system (for example, sbe-public-website).";
        }

        // 2. Custom server path or direct HTTP/HTTPS URL
        if (!string.IsNullOrWhiteSpace(source.SourcePath))
        {
            var configuredSource = source.SourcePath.Trim();
            if (SystemMapSourceHelper.IsHttpUrl(configuredSource))
            {
                if (!Uri.TryCreate(configuredSource, UriKind.Absolute, out var remoteUri)
                    || !SystemMapSourceHelper.IsAllowedRemoteUri(remoteUri))
                {
                    customError = "Custom system map URL must be a valid http or https URL without embedded credentials.";
                }
                else
                {
                    try
                    {
                        var raw = await FetchRemoteTextAsync(remoteUri, ct);
                        var data = ParseContent(raw, remoteUri.ToString());
                        if (TryBuildAvailability(
                            data,
                            remoteUri.ToString(),
                            sourceKind: "url",
                            sourceDisplay: $"Remote URL ({remoteUri.Host})",
                            fallbackDiagnostic: CombineFallbackDiagnostic(studioError),
                            out var urlAvail))
                        {
                            return (data, urlAvail);
                        }

                        customError = $"Remote map URL '{remoteUri}' does not contain any diagram views with nodes.";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        customError = $"Could not load system map from '{remoteUri}': {ex.Message}";
                    }
                }
            }
            else
            {
                var localCustomPath = ResolveCustomLocalPath(configuredSource);
                if (localCustomPath is null)
                {
                    customError = $"No system map data file found at custom path '{configuredSource}'.";
                }
                else
                {
                    var loaded = await TryLoadLocalFileAsync(
                        localCustomPath,
                        sourceKind: "path",
                        sourceDisplay: $"Custom path ({Path.GetFileName(localCustomPath)})",
                        fallbackDiagnostic: CombineFallbackDiagnostic(studioError),
                        ct);
                    if (loaded.Data is not null)
                        return loaded;

                    customError = loaded.Availability.DiagnosticError
                        ?? $"Failed to parse system map data at '{localCustomPath}'.";
                }
            }
        }

        // 3. Uploaded per-project doc asset
        var managedPath = ResolveManagedAssetPath(source.ProjectId);
        if (managedPath is not null)
        {
            var docsRoot = _managedAssetStorage!.GetProjectDocsRoot(source.ProjectId);
            var relative = Path.GetRelativePath(docsRoot, managedPath).Replace('\\', '/');
            var loaded = await TryLoadLocalFileAsync(
                managedPath,
                sourceKind: "upload",
                sourceDisplay: $"Uploaded file ({relative})",
                fallbackDiagnostic: CombineFallbackDiagnostic(studioError, customError),
                ct);
            if (loaded.Data is not null)
                return loaded;
        }

        // 4. Linked project LocalDocsRootPath
        var localDocsPath = ResolveMapDataPath(source.LocalDocsRootPath);
        if (localDocsPath is not null)
        {
            var loaded = await TryLoadLocalFileAsync(
                localDocsPath,
                sourceKind: "docs-root",
                sourceDisplay: $"Linked docs folder ({Path.GetFileName(localDocsPath)})",
                fallbackDiagnostic: CombineFallbackDiagnostic(studioError, customError),
                ct);
            if (loaded.Data is not null)
                return loaded;
        }

        return (null, new SystemMapAvailability(
            false,
            null,
            0,
            0,
            DiagnosticError: studioError ?? customError));
    }

    private async Task<(SystemMapData? Data, SystemMapAvailability Availability)> TryLoadLocalFileAsync(
        string filePath,
        string sourceKind,
        string sourceDisplay,
        string? fallbackDiagnostic,
        CancellationToken ct)
    {
        try
        {
            var data = await LoadAsync(filePath, ct);
            if (TryBuildAvailability(
                data,
                filePath,
                sourceKind: sourceKind,
                sourceDisplay: sourceDisplay,
                fallbackDiagnostic: fallbackDiagnostic,
                out var fileAvail))
            {
                return (data, fileAvail);
            }

            return (null, new SystemMapAvailability(
                false,
                filePath,
                0,
                0,
                DiagnosticError: $"System map file '{Path.GetFileName(filePath)}' does not contain any diagram views with nodes."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, new SystemMapAvailability(
                false,
                filePath,
                0,
                0,
                DiagnosticError: $"Failed to parse system map data from '{Path.GetFileName(filePath)}': {ex.Message}"));
        }
    }

    private async Task<string> FetchRemoteTextAsync(Uri initialUri, CancellationToken ct)
    {
        if (!SystemMapSourceHelper.IsAllowedRemoteUri(initialUri))
            throw new InvalidOperationException("Remote system map URL must use http or https without credentials.");

        var client = _httpClientFactory?.CreateClient(SystemMapSourceHelper.StudioHttpClientName)
            ?? throw new InvalidOperationException("HTTP client is unavailable for remote system map loading.");

        var currentUri = initialUri;
        for (var attempt = 0; attempt <= MaxRedirects; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (IsRedirectStatusCode(response.StatusCode))
            {
                if (attempt == MaxRedirects)
                    throw new InvalidOperationException("Too many HTTP redirects while fetching system map data.");

                var location = response.Headers.Location
                    ?? throw new InvalidOperationException("HTTP redirect response omitted a Location header.");
                if (!Uri.TryCreate(currentUri, location, out var nextUri)
                    || !SystemMapSourceHelper.IsAllowedRemoteUri(nextUri))
                {
                    throw new InvalidOperationException("Redirect target must be a valid http or https URL without credentials.");
                }

                currentUri = nextUri;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(HtmlResponseErrorMessage);
            }

            if (response.Content.Headers.ContentLength is long contentLength
                && contentLength > SystemMapSourceHelper.MaxRemoteBytes)
            {
                throw new InvalidOperationException(
                    $"Remote system map payload exceeds the {SystemMapSourceHelper.MaxRemoteBytes / (1024 * 1024)} MB limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            long totalBytes = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0)
                    break;

                totalBytes += read;
                if (totalBytes > SystemMapSourceHelper.MaxRemoteBytes)
                {
                    throw new InvalidOperationException(
                        $"Remote system map payload exceeds the {SystemMapSourceHelper.MaxRemoteBytes / (1024 * 1024)} MB limit.");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
            }

            buffer.Position = 0;
            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync(ct);
            var trimmedStart = text.AsSpan().TrimStart();
            if (trimmedStart.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
                || trimmedStart.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(HtmlResponseErrorMessage);
            }

            return text;
        }

        throw new InvalidOperationException("Too many HTTP redirects while fetching system map data.");
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// The nodes of a view that can be drawn and linked: those with an id, keeping the first of
    /// any repeated id (compared case-insensitively, like the renderer's lookups).
    /// </summary>
    internal static List<SystemMapNode> UsableNodes(SystemMapView view) =>
        view.Nodes
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .DistinctBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static SystemMapExportViewSelection ResolveExportViews(SystemMapData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var candidates = new List<(string Key, SystemMapView View, string Title, string? Hint, int NodeCount)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string? rawKey, SystemMapView? fallbackView)
        {
            var key = string.IsNullOrWhiteSpace(rawKey) ? fallbackView?.Id?.Trim() : rawKey.Trim();
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                return;

            SystemMapView? canonical = null;
            if (data.Views.TryGetValue(key, out var fromDict))
                canonical = fromDict;

            var resolved = canonical is { Nodes.Count: > 0 }
                ? canonical
                : (fallbackView ?? canonical);
            if (resolved is null)
                return;

            // Count only nodes the renderer can draw, so a view of id-less nodes is not picked.
            var nodeCount = UsableNodes(resolved).Count;
            if (string.Equals(resolved.ViewKind, "directory", StringComparison.OrdinalIgnoreCase)
                || nodeCount == 0)
            {
                return;
            }

            var displayTitle = !string.IsNullOrWhiteSpace(resolved.Title)
                ? resolved.Title.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackView?.Title)
                    ? fallbackView.Title.Trim()
                    : (!string.IsNullOrWhiteSpace(resolved.TabLabel)
                        ? resolved.TabLabel.Trim()
                        : (!string.IsNullOrWhiteSpace(fallbackView?.TabLabel)
                            ? fallbackView.TabLabel.Trim()
                            : key)));
            var hint = !string.IsNullOrWhiteSpace(resolved.HintText)
                ? resolved.HintText.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackView?.HintText) ? fallbackView.HintText.Trim() : null);

            candidates.Add((key, resolved, displayTitle, hint, nodeCount));
        }

        foreach (var ordered in data.ViewOrder)
            TryAddCandidate(ordered.Id, ordered);

        foreach (var kv in data.Views.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            TryAddCandidate(kv.Key, kv.Value);

        if (candidates.Count == 0)
            return new SystemMapExportViewSelection(null, null, null, 0, null, null, null, 0);

        int mainIdx = candidates.FindIndex(c => string.Equals(c.Key, "envsql", StringComparison.OrdinalIgnoreCase));
        if (mainIdx < 0 && !string.IsNullOrWhiteSpace(data.DefaultViewSlug))
        {
            var def = data.DefaultViewSlug.Trim();
            mainIdx = candidates.FindIndex(c => string.Equals(c.Key, def, StringComparison.OrdinalIgnoreCase));
        }
        if (mainIdx < 0)
        {
            // A legacy map keeps 'dbmigration' in the migration slot even without 'envsql'; it takes
            // the main slot only when the map names it as the default view.
            mainIdx = candidates.FindIndex(c => !string.Equals(c.Key, "dbmigration", StringComparison.OrdinalIgnoreCase));
            if (mainIdx < 0)
            {
                var migration = candidates[0];
                return new SystemMapExportViewSelection(null, null, null, 0,
                    migration.Key, migration.Title, migration.Hint, migration.NodeCount);
            }
        }

        var primary = candidates[mainIdx];

        int secIdx = candidates.FindIndex(c =>
            string.Equals(c.Key, "dbmigration", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(c.Key, primary.Key, StringComparison.OrdinalIgnoreCase));
        if (secIdx < 0)
            secIdx = candidates.FindIndex(c => !string.Equals(c.Key, primary.Key, StringComparison.OrdinalIgnoreCase));

        if (secIdx >= 0)
        {
            var secondary = candidates[secIdx];
            return new SystemMapExportViewSelection(
                primary.Key,
                primary.Title,
                primary.Hint,
                primary.NodeCount,
                secondary.Key,
                secondary.Title,
                secondary.Hint,
                secondary.NodeCount);
        }

        return new SystemMapExportViewSelection(
            primary.Key,
            primary.Title,
            primary.Hint,
            primary.NodeCount,
            null,
            null,
            null,
            0);
    }

    private static bool TryBuildAvailability(
        SystemMapData data,
        string resolvedPath,
        string sourceKind,
        string sourceDisplay,
        string? fallbackDiagnostic,
        out SystemMapAvailability availability)
    {
        var selection = ResolveExportViews(data);
        if (selection.MainNodeCount == 0 && selection.SecondaryNodeCount == 0)
        {
            availability = new SystemMapAvailability(false, resolvedPath, 0, 0);
            return false;
        }

        availability = new SystemMapAvailability(
            true,
            resolvedPath,
            selection.MainNodeCount,
            selection.SecondaryNodeCount,
            SourceKind: sourceKind,
            SourceDisplay: sourceDisplay,
            DiagnosticError: fallbackDiagnostic,
            MainDiagramViewKey: selection.MainViewKey,
            MainDiagramTitle: selection.MainViewTitle,
            SecondaryDiagramViewKey: selection.SecondaryViewKey,
            SecondaryDiagramTitle: selection.SecondaryViewTitle);
        return true;
    }

    private static string? CombineFallbackDiagnostic(string? studioError, string? customError = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(studioError))
            parts.Add(studioError);
        if (!string.IsNullOrWhiteSpace(customError))
            parts.Add(customError);
        return parts.Count == 0
            ? null
            : $"{string.Join(" ", parts)} Using fallback source instead.";
    }

    private static void HydrateExecutiveMetadata(SystemMapData data)
    {
        // Exports render views from either collection (a populated viewOrder entry wins over an
        // empty dictionary stub), so lift executive labels in both, once per view object.
        foreach (var view in data.Views.Values.Concat(data.ViewOrder).Distinct(ReferenceEqualityComparer.Instance).Cast<SystemMapView>())
        {
            for (var i = 0; i < view.Zones.Count; i++)
            {
                var z = view.Zones[i];
                if (z.Extra is not { ValueKind: JsonValueKind.Object } extra)
                    continue;

                var execTitle = z.ExecutiveTitle ?? TryGetExtraString(extra, "executiveTitle");
                var execSub = z.ExecutiveSub ?? TryGetExtraString(extra, "executiveSub");
                if (!ReferenceEquals(execTitle, z.ExecutiveTitle) || !ReferenceEquals(execSub, z.ExecutiveSub))
                    view.Zones[i] = z with { ExecutiveTitle = execTitle, ExecutiveSub = execSub };
            }

            for (var i = 0; i < view.Nodes.Count; i++)
            {
                var n = view.Nodes[i];
                if (n.Extra is not { ValueKind: JsonValueKind.Object } extra)
                    continue;

                var execTitle = n.ExecutiveTitle ?? TryGetExtraString(extra, "executiveTitle");
                var execSub = n.ExecutiveSub ?? TryGetExtraString(extra, "executiveSub");
                var execRole = n.ExecutiveRole ?? TryGetExtraString(extra, "executiveRole");
                var execSummary = n.ExecutiveSummary ?? TryGetExtraString(extra, "executiveSummary");
                if (!ReferenceEquals(execTitle, n.ExecutiveTitle)
                    || !ReferenceEquals(execSub, n.ExecutiveSub)
                    || !ReferenceEquals(execRole, n.ExecutiveRole)
                    || !ReferenceEquals(execSummary, n.ExecutiveSummary))
                {
                    view.Nodes[i] = n with
                    {
                        ExecutiveTitle = execTitle,
                        ExecutiveSub = execSub,
                        ExecutiveRole = execRole,
                        ExecutiveSummary = execSummary
                    };
                }
            }
        }
    }

    private static string? TryGetExtraString(JsonElement extra, string propertyName)
    {
        foreach (var prop in extra.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                continue;

            return prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString()
                : null;
        }

        return null;
    }

    internal static string ExtractJsonObject(string scriptContent)
    {
        var start = scriptContent.IndexOf('{');
        var end = scriptContent.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidOperationException("System map data file does not contain a JSON object payload.");

        return scriptContent[start..(end + 1)];
    }
}
