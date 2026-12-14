using System.Text.Json;

namespace KanbanFlow.Services.Exports;

/// <summary>
/// Safely locates and parses <c>interactive-system-map/data/*-map-data.js</c> or
/// <c>data/system-map-data.js</c> as pure JSON without executing JavaScript.
/// </summary>
public sealed class SystemMapLoader
{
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

            var discovered = Directory
                .EnumerateFiles(dir, "*-map-data.js", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (discovered is not null)
                return Path.GetFullPath(discovered);
        }

        return null;
    }

    public async Task<SystemMapData?> LoadFromProjectRootAsync(string? localDocsRootPath, CancellationToken ct = default)
    {
        var path = ResolveMapDataPath(localDocsRootPath);
        return path is null ? null : await LoadAsync(path, ct);
    }

    public async Task<SystemMapData> LoadAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var raw = await File.ReadAllTextAsync(filePath, ct);
        var json = ExtractJsonObject(raw);
        var parsed = JsonSerializer.Deserialize<SystemMapData>(json, JsonOptions);
        return parsed ?? throw new InvalidOperationException($"Failed to parse system map data from '{filePath}'.");
    }

    public async Task<SystemMapAvailability> InspectAvailabilityAsync(string? localDocsRootPath, CancellationToken ct = default)
    {
        var path = ResolveMapDataPath(localDocsRootPath);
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
