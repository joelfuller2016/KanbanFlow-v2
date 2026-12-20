using System.Text.RegularExpressions;
using KanbanFlow.Services.Mail;

namespace KanbanFlow.Services.Files;

/// <summary>One entry of a location's folder listing.</summary>
public sealed record FileLocationItem(string Name, string Reference, bool IsFolder, long? Size, string? MimeType, DateTime? ModifiedAt, string? WebUrl);

/// <summary>
/// Host-folder locations (KF-41): each project's folders live under <c>workspaces/{projectId}</c>
/// beside the task attachments. Every path is resolved inside that folder, never outside it.
/// </summary>
public sealed partial class ProjectFileStorage
{
    public ProjectFileStorage(string attachmentsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentsRoot);
        Root = Path.GetFullPath(Path.Combine(attachmentsRoot, "workspaces"));
    }

    public string Root { get; }

    /// <summary>The longest host folder name; a longer one is refused, never shortened.</summary>
    public const int MaxFolderNameLength = 80;

    /// <summary>A folder name safe to create: letters, digits, spaces, dots, dashes and underscores.</summary>
    public static string SafeFolderName(string? name)
    {
        var cleaned = UnsafeFolder().Replace(name ?? "", "_").Trim(' ', '.');
        if (cleaned.Length == 0) throw new ValidationException("Give the folder a name.");
        if (cleaned.Length > MaxFolderNameLength)
            throw new ValidationException($"A folder name is at most {MaxFolderNameLength} characters; this one has {cleaned.Length}.");
        return cleaned;
    }

    public string LocationFolder(int projectId, string folderName) => Resolve(projectId, folderName, null);

    /// <summary>Resolves a path inside a location's folder, refusing anything that leaves it.</summary>
    public string Resolve(int projectId, string folderName, string? relativePath)
    {
        var folder = Path.GetFullPath(Path.Combine(Root, projectId.ToString(System.Globalization.CultureInfo.InvariantCulture), SafeFolderName(folderName)));
        if (string.IsNullOrWhiteSpace(relativePath)) return folder;
        var full = Path.GetFullPath(Path.Combine(folder, relativePath));
        var withSeparator = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        if (!full.StartsWith(withSeparator, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("That path is outside the location's folder.");
        return full;
    }

    /// <summary>Saves a file in a location's folder (or a subfolder), adding " (2)" and so on when the name is taken.</summary>
    /// <summary>
    /// Saves a file under a free name in the folder: the safe form of <paramref name="fileName"/>, or "name (2)" and on.
    /// A name is taken while a file has it, or while <paramref name="taken"/> says a record still names it (by its path from
    /// the location's root, with forward slashes).
    /// </summary>
    public async Task<string> SaveAsync(int projectId, string folderName, string? subfolder, string fileName, Stream content, CancellationToken ct,
        Func<string, bool>? taken = null)
    {
        var folder = Resolve(projectId, folderName, string.IsNullOrWhiteSpace(subfolder) ? null : subfolder);
        Directory.CreateDirectory(folder);
        var root = Resolve(projectId, folderName, null);
        var safe = MailStorage.SafeFileName(fileName);
        var stem = Path.GetFileNameWithoutExtension(safe);
        var extension = Path.GetExtension(safe);
        var candidate = safe;
        bool InUse(string name) => File.Exists(Path.Combine(folder, name))
            || taken?.Invoke(Path.GetRelativePath(root, Path.Combine(folder, name)).Replace('\\', '/')) == true;
        for (var n = 2; InUse(candidate); n++)
            candidate = $"{stem} ({n}){extension}";
        var full = Path.Combine(folder, candidate);
        await using (var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await content.CopyToAsync(output, ct);
        return Path.GetRelativePath(root, full).Replace('\\', '/');
    }

    public IReadOnlyList<FileLocationItem> List(int projectId, string folderName, string? subfolder)
    {
        var folder = Resolve(projectId, folderName, string.IsNullOrWhiteSpace(subfolder) ? null : subfolder);
        if (!Directory.Exists(folder)) return [];
        var root = Resolve(projectId, folderName, null);
        var directories = Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase)
            .Select(d => new FileLocationItem(Path.GetFileName(d), Path.GetRelativePath(root, d).Replace('\\', '/'), true, null, null,
                Directory.GetLastWriteTimeUtc(d), null));
        var files = Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase).Select(f =>
        {
            var info = new FileInfo(f);
            return new FileLocationItem(info.Name, Path.GetRelativePath(root, f).Replace('\\', '/'), false, info.Length, null, info.LastWriteTimeUtc, null);
        });
        return directories.Concat(files).ToList();
    }

    [GeneratedRegex(@"[^A-Za-z0-9 ._-]")]
    private static partial Regex UnsafeFolder();
}
