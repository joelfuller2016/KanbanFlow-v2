using System.Text;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Stores and safely resolves task attachment binaries inside a configured root directory
/// (typically next to the SQLite database file).
/// </summary>
public sealed class TaskAttachmentStorage
{
    public TaskAttachmentStorage(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string BuildRelativePath(int taskItemId, string externalAttachmentId, string fileName)
    {
        var safeId = SanitizeSegment(externalAttachmentId, fallback: "att");
        var safeName = SanitizeFileName(fileName);
        if (safeId.Length > 36)
            safeId = safeId[..36];

        return Path.Combine("tasks", taskItemId.ToString(), $"{safeId}-{safeName}");
    }

    public string GetFullPath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(RootDirectory, normalized));
        var rootWithSep = RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Attachment path escapes storage root: {relativePath}");
        return full;
    }

    public bool TryResolveExistingFile(string relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;
        try
        {
            var candidate = GetFullPath(relativePath);
            if (!File.Exists(candidate))
                return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<(string RelativePath, long SizeBytes)> SaveAsync(
        int taskItemId,
        string externalAttachmentId,
        string fileName,
        Stream content,
        CancellationToken ct = default)
    {
        var rel = BuildRelativePath(taskItemId, externalAttachmentId, fileName);
        var full = GetFullPath(rel);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);

        var tempFile = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");
        long written = 0;
        try
        {
            await using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(fs, ct).ConfigureAwait(false);
                written = fs.Length;
            }

            File.Move(tempFile, full, overwrite: true);
            return (rel.Replace('\\', '/'), written);
        }
        catch
        {
            try
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
            throw;
        }
    }

    public void DeleteFileIfExists(string relativePath)
    {
        if (!TryResolveExistingFile(relativePath, out var full))
            return;
        try
        {
            File.Delete(full);
        }
        catch
        {
            // Ignore best-effort delete failures.
        }
    }

    public void DeleteTaskDirectoryIfExists(int taskItemId)
    {
        var relDir = Path.Combine("tasks", taskItemId.ToString());
        try
        {
            var fullDir = GetFullPath(relDir);
            if (Directory.Exists(fullDir))
                Directory.Delete(fullDir, recursive: true);
        }
        catch
        {
            // Ignore best-effort delete failures.
        }
    }

    public static string GuessContentType(string fileName, string? reportedContentType = null)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        if (ext is ".svg" or ".html" or ".htm" or ".xhtml" or ".xml")
            return "application/octet-stream";

        var mapped = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".pdf" => "application/pdf",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".txt" or ".log" or ".md" => "text/plain",
            ".json" => "application/json",
            ".csv" => "text/csv",
            _ => null
        };
        if (mapped is not null)
            return mapped;

        if (!string.IsNullOrWhiteSpace(reportedContentType))
        {
            var clean = reportedContentType.Split(';')[0].Trim().ToLowerInvariant();
            if (clean.Contains("svg", StringComparison.Ordinal)
                || clean.Contains("html", StringComparison.Ordinal)
                || clean.Contains("xml", StringComparison.Ordinal)
                || clean.Contains("javascript", StringComparison.Ordinal))
            {
                return "application/octet-stream";
            }
            if (clean.Contains('/'))
                return clean;
        }

        return "application/octet-stream";
    }

    public static bool IsSafeInlineContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        var clean = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return clean is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp"
            or "video/mp4" or "video/webm" or "video/quicktime"
            or "application/pdf" or "text/plain" or "application/json" or "text/csv";
    }

    private static string SanitizeFileName(string? fileName)
    {
        var raw = string.IsNullOrWhiteSpace(fileName) ? "attachment" : Path.GetFileName(fileName.Trim());
        var ext = SanitizeSegment(Path.GetExtension(raw), "");
        if (ext.Length > 16)
            ext = ext[..16];
        var baseName = Path.GetFileNameWithoutExtension(raw);
        var cleanBase = SanitizeSegment(baseName, "attachment");
        if (cleanBase.Length > 90)
            cleanBase = cleanBase[..90].TrimEnd('.', ' ', '-', '_');
        if (string.IsNullOrWhiteSpace(cleanBase))
            cleanBase = "attachment";
        return string.IsNullOrEmpty(ext) ? cleanBase : $"{cleanBase}.{ext.TrimStart('.')}";
    }

    private static string SanitizeSegment(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsControl(ch) || ch == '\u200B' || ch == '\uFEFF' || invalid.Contains(ch) || ch is '/' or '\\')
                continue;
            sb.Append(ch);
        }
        var result = sb.ToString().Trim().Trim('.');
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }
}
