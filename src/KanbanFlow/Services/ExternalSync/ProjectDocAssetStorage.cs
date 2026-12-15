using System.Globalization;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Metadata describing a managed project documentation asset stored under
/// <c>projects/{projectId}/docs</c> in KanbanFlow's attachment storage root.
/// </summary>
public sealed record ProjectDocAssetInfo(
    string RelativePath,
    long SizeBytes,
    string ContentType,
    DateTime UpdatedAtUtc);

/// <summary>
/// Stores, lists, resolves, and deletes managed project documentation assets (and uploaded
/// system-map data files) inside KanbanFlow's local storage directory so remote/cloud deployments
/// do not depend on a server-local <c>LocalDocsRootPath</c>.
/// </summary>
public sealed class ProjectDocAssetStorage
{
    public const long MaxUploadBytes = 25L * 1024 * 1024;
    private const int MaxRelativePathLength = 512;

    public ProjectDocAssetStorage(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    public string GetProjectDirectory(int projectId)
    {
        if (projectId <= 0)
            throw new ArgumentOutOfRangeException(nameof(projectId), "Project id must be positive.");

        return Path.GetFullPath(Path.Combine(
            RootDirectory,
            "projects",
            projectId.ToString(CultureInfo.InvariantCulture)));
    }

    public string GetProjectDocsRoot(int projectId) =>
        Path.GetFullPath(Path.Combine(GetProjectDirectory(projectId), "docs"));

    public static string BuildAssetUrl(int projectId, string normalizedRelativePath)
    {
        var encoded = string.Join(
            '/',
            normalizedRelativePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        return $"/api/projects/{projectId}/docs/assets/{encoded}";
    }

    public static bool TryNormalizeRelativePath(
        string? relativePath,
        out string normalized,
        out string error)
    {
        normalized = string.Empty;
        error = "Invalid asset path.";

        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath.Length > MaxRelativePathLength
            || relativePath.Contains('\0')
            || relativePath.Contains(':')
            || relativePath.StartsWith('/')
            || relativePath.StartsWith('\\')
            || relativePath.EndsWith('/')
            || relativePath.EndsWith('\\'))
        {
            return false;
        }

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        if (segments.Length == 0)
            return false;

        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string[segments.Length];

        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (string.IsNullOrWhiteSpace(seg) || seg is "." or "..")
                return false;

            string unescaped;
            try
            {
                unescaped = Uri.UnescapeDataString(seg);
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (unescaped is "." or ".."
                || unescaped.Contains('/')
                || unescaped.Contains('\\')
                || unescaped.Contains('\0')
                || unescaped.Contains(':'))
            {
                return false;
            }

            if (seg.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase)
                || seg.IndexOfAny(invalidChars) >= 0
                || seg.Any(ch => char.IsControl(ch)))
            {
                return false;
            }

            cleaned[i] = seg;
        }

        normalized = string.Join('/', cleaned);
        error = string.Empty;
        return true;
    }

    public async Task<ProjectDocAssetInfo> SaveAsync(
        int projectId,
        string relativePath,
        Stream content,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (projectId <= 0)
            throw new ValidationException("Project id must be positive.");

        if (!TryNormalizeRelativePath(relativePath, out var normalized, out var pathError))
            throw new ValidationException(pathError);

        if (!TryResolveAllowedContentType(normalized, out var contentType, out _))
            throw new ValidationException("Asset file type is not permitted.");

        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await content.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > MaxUploadBytes)
                throw new ValidationException($"File exceeds maximum upload size of {MaxUploadBytes / (1024 * 1024)} MB.");

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        if (total == 0)
            throw new ValidationException("Cannot upload an empty file.");

        var docsRoot = GetProjectDocsRoot(projectId);
        var fullPath = ResolveSafePathWithinRoot(docsRoot, normalized);
        var targetDir = Path.GetDirectoryName(fullPath)!;

        Directory.CreateDirectory(docsRoot);
        Directory.CreateDirectory(targetDir);

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!TryResolveRealPath(docsRoot, out var realRoot)
            || !TryResolveRealPath(targetDir, out var realTargetDir)
            || (!string.Equals(realTargetDir, realRoot, cmp) && !IsWithinDirectory(realTargetDir, realRoot)))
        {
            throw new ValidationException("Target directory resolves outside managed project asset storage.");
        }

        var tempFile = Path.Combine(targetDir, $".tmp-{Guid.NewGuid():N}");
        try
        {
            buffer.Position = 0;
            await using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await buffer.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            File.Move(tempFile, fullPath, overwrite: true);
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
                // Ignore best-effort temp cleanup failures.
            }
            throw;
        }

        var updatedAtUtc = File.GetLastWriteTimeUtc(fullPath);
        return new ProjectDocAssetInfo(normalized, total, contentType, updatedAtUtc);
    }

    public bool TryResolveExistingFile(
        int projectId,
        string? relativePath,
        out string fullPath,
        out string contentType,
        out bool downloadOnly)
    {
        fullPath = string.Empty;
        contentType = string.Empty;
        downloadOnly = false;

        if (projectId <= 0 || !TryNormalizeRelativePath(relativePath, out var normalized, out _))
            return false;

        var docsRoot = GetProjectDocsRoot(projectId);
        if (!Directory.Exists(docsRoot) || !TryResolveRealPath(docsRoot, out var realRoot))
            return false;

        string candidate;
        try
        {
            candidate = ResolveSafePathWithinRoot(docsRoot, normalized);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            return false;
        }

        if (!File.Exists(candidate))
            return false;

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!TryResolveRealPath(candidate, out var realFilePath)
            || string.Equals(realFilePath, realRoot, cmp)
            || !IsWithinDirectory(realFilePath, realRoot)
            || !File.Exists(realFilePath))
        {
            return false;
        }

        if (!TryResolveAllowedContentType(realFilePath, out contentType, out downloadOnly))
            return false;

        fullPath = realFilePath;
        return true;
    }

    public IReadOnlyList<ProjectDocAssetInfo> ListAssets(int projectId)
    {
        if (projectId <= 0)
            return [];

        var docsRoot = GetProjectDocsRoot(projectId);
        if (!Directory.Exists(docsRoot))
            return [];

        var results = new List<ProjectDocAssetInfo>();
        foreach (var filePath in Directory.EnumerateFiles(docsRoot, "*", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = Path.GetRelativePath(docsRoot, filePath).Replace('\\', '/');
            if (!TryResolveExistingFile(projectId, rel, out var realPath, out var contentType, out _))
                continue;

            var info = new FileInfo(realPath);
            results.Add(new ProjectDocAssetInfo(rel, info.Length, contentType, info.LastWriteTimeUtc));
        }

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        return results;
    }

    public bool DeleteAsset(int projectId, string relativePath)
    {
        if (!TryResolveExistingFile(projectId, relativePath, out var realPath, out _, out _))
            return false;

        File.Delete(realPath);

        // Prune empty subdirectories cleanly up to (but not including) projects/{id}/docs.
        var docsRoot = Path.GetFullPath(GetProjectDocsRoot(projectId))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var currentDir = Path.GetDirectoryName(realPath);
        while (!string.IsNullOrEmpty(currentDir)
            && !string.Equals(currentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), docsRoot, cmp)
            && IsWithinDirectory(currentDir, docsRoot))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(currentDir).Any())
                    break;
                Directory.Delete(currentDir, recursive: false);
                currentDir = Path.GetDirectoryName(currentDir);
            }
            catch
            {
                break;
            }
        }

        return true;
    }

    public void DeleteProjectDirectoryIfExists(int projectId)
    {
        if (projectId <= 0)
            return;

        try
        {
            var projectDir = GetProjectDirectory(projectId);
            if (IsWithinDirectory(projectDir, RootDirectory) && Directory.Exists(projectDir))
                Directory.Delete(projectDir, recursive: true);
        }
        catch
        {
            // Ignore best-effort cleanup failures on OS file locks.
        }
    }

    public static bool TryResolveAllowedContentType(string pathOrFileName, out string contentType, out bool downloadOnly)
    {
        downloadOnly = false;
        var extension = Path.GetExtension(pathOrFileName);
        if (string.IsNullOrEmpty(extension))
        {
            var fileName = Path.GetFileName(pathOrFileName);
            if (string.Equals(fileName, "SHA256SUMS", StringComparison.OrdinalIgnoreCase))
            {
                contentType = "text/plain; charset=utf-8";
                return true;
            }
            contentType = string.Empty;
            return false;
        }

        switch (extension.ToLowerInvariant())
        {
            case ".png":
                contentType = "image/png";
                return true;
            case ".jpg":
            case ".jpeg":
                contentType = "image/jpeg";
                return true;
            case ".gif":
                contentType = "image/gif";
                return true;
            case ".webp":
                contentType = "image/webp";
                return true;
            case ".pdf":
                contentType = "application/pdf";
                return true;
            case ".html":
            case ".htm":
                contentType = "text/html; charset=utf-8";
                return true;
            case ".json":
                contentType = "application/json; charset=utf-8";
                return true;
            case ".txt":
            case ".md":
            case ".tsv":
            case ".csv":
            case ".jsonl":
            case ".log":
            case ".ps1":
            case ".cs":
            case ".cshtml":
            case ".sql":
            case ".yml":
            case ".yaml":
            case ".xml":
            case ".js":
            case ".css":
            case ".rpt":
            case ".rdl":
                contentType = "text/plain; charset=utf-8";
                return true;
            case ".eml":
                contentType = "message/rfc822";
                downloadOnly = true;
                return true;
            case ".docx":
                contentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                downloadOnly = true;
                return true;
            case ".xlsx":
                contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                downloadOnly = true;
                return true;
            case ".pptx":
                contentType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                downloadOnly = true;
                return true;
            case ".svg":
                contentType = "application/octet-stream";
                downloadOnly = true;
                return true;
            default:
                contentType = string.Empty;
                return false;
        }
    }

    public static bool IsWithinDirectory(string candidatePath, string rootPath, bool allowEqual = false)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedCandidate = Path.GetFullPath(candidatePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
            return allowEqual;

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, comparison);
    }

    public static bool TryResolveRealPath(string path, out string realPath)
    {
        realPath = string.Empty;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return false;

            var remainder = fullPath[root.Length..];
            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            var current = root;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                if (Directory.Exists(current))
                {
                    var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                        current = Path.GetFullPath(target.FullName);
                }
                else if (File.Exists(current))
                {
                    var target = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                        current = Path.GetFullPath(target.FullName);
                }
            }

            var currentRoot = Path.GetPathRoot(current);
            if (!string.IsNullOrEmpty(currentRoot)
                && !string.Equals(current, currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                current = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            realPath = current;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ResolveSafePathWithinRoot(string docsRoot, string normalizedRelativePath)
    {
        var rootWithSep = Path.GetFullPath(docsRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var osRelative = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(rootWithSep, osRelative));
        if (!IsWithinDirectory(fullPath, docsRoot))
            throw new InvalidOperationException($"Doc asset path escapes storage root: {normalizedRelativePath}");

        return fullPath;
    }
}
