using System.Text.Json;
using KanbanFlow.Services.ExternalSync;

namespace KanbanFlow.Services.Exports;

/// <summary>
/// Safely locates and parses <c>interactive-system-map/data/*-map-data.js</c> or
/// <c>data/system-map-data.js</c> (from managed uploaded doc assets first, falling back to
/// <c>LocalDocsRootPath</c>) as pure JSON without executing JavaScript.
/// </summary>
public sealed class SystemMapLoader(ProjectDocAssetStorage? managedAssetStorage = null)
{
    private readonly ProjectDocAssetStorage? _managedAssetStorage = managedAssetStorage;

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
    {
        if (_managedAssetStorage is not null && projectId > 0)
        {
            var managedRoot = _managedAssetStorage.GetProjectDocsRoot(projectId);
            if (Directory.Exists(managedRoot))
            {
                var managedDirs = new[]
                {
                    Path.Combine(managedRoot, "interactive-system-map", "data"),
                    Path.Combine(managedRoot, "data"),
                    managedRoot
                };

                var found = FindMapDataFileInDirectories(managedDirs, includeJson: true);
                if (found is not null)
                    return found;
            }
        }

        return ResolveMapDataPath(localDocsRootPath);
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

    public Task<SystemMapData?> LoadFromProjectRootAsync(string? localDocsRootPath, CancellationToken ct = default) =>
        LoadFromProjectRootAsync(projectId: 0, localDocsRootPath, ct);

    public async Task<SystemMapData?> LoadFromProjectRootAsync(int projectId, string? localDocsRootPath, CancellationToken ct = default)
    {
        var path = ResolveMapDataPath(projectId, localDocsRootPath);
        return path is null ? null : await LoadAsync(path, ct);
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
        var parsed = JsonSerializer.Deserialize<SystemMapData>(json, JsonOptions);
        return parsed ?? throw new InvalidOperationException(
            $"Failed to parse system map data{(string.IsNullOrWhiteSpace(sourceLabel) ? "" : $" from '{sourceLabel}'")}.");
    }

    public Task<SystemMapAvailability> InspectAvailabilityAsync(string? localDocsRootPath, CancellationToken ct = default) =>
        InspectAvailabilityAsync(projectId: 0, localDocsRootPath, ct);

    public async Task<SystemMapAvailability> InspectAvailabilityAsync(int projectId, string? localDocsRootPath, CancellationToken ct = default)
    {
        var path = ResolveMapDataPath(projectId, localDocsRootPath);
        if (path is null)
            return new SystemMapAvailability(false, null, 0, 0);

        try
        {
            var data = await LoadAsync(path, ct);
            var mainCount = data.Views.TryGetValue("envsql", out var mainView) ? mainView.Nodes.Count : 0;
            var migCount = data.Views.TryGetValue("dbmigration", out var migView) ? migView.Nodes.Count : 0;
            return new SystemMapAvailability(mainCount > 0 || migCount > 0, path, mainCount, migCount);
        }
        catch
        {
            return new SystemMapAvailability(false, path, 0, 0);
        }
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
