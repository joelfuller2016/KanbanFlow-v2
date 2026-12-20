using System.Diagnostics;
using System.Security.Cryptography;

namespace KanbanFlow.Services.Files;

/// <summary>Turns office files into PDFs for the viewer.</summary>
public interface IOfficePdfConverter
{
    /// <summary>True when a converter executable was found on this server.</summary>
    bool IsAvailable { get; }

    /// <summary>The executable in use, or null.</summary>
    string? ExecutablePath { get; }

    /// <summary>Converts the file, or returns the cached PDF of identical content.</summary>
    Task<OfficePdfResult> ConvertAsync(string sourcePath, CancellationToken ct = default);
}

/// <summary>A converted PDF in the viewer cache.</summary>
public sealed record OfficePdfResult(string PdfPath, long SizeBytes, bool FromCache);

/// <summary>Finds LibreOffice's <c>soffice</c> executable.</summary>
public static class SofficeLocator
{
    /// <summary>
    /// A configured path wins: it is used when it exists, and any other configured value turns
    /// conversion off. Otherwise PATH is searched, then the usual install folders.
    /// </summary>
    public static string? Find(string? configuredPath, Func<string, string?> getEnvironmentVariable, Func<string, bool> fileExists, bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(fileExists);

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var configured = configuredPath.Trim().Trim('"');
            return fileExists(configured) ? configured : null;
        }

        string[] names = isWindows ? ["soffice.exe", "soffice.com"] : ["soffice", "libreoffice"];
        var pathValue = getEnvironmentVariable("PATH") ?? string.Empty;
        var separator = isWindows ? ';' : ':';
        foreach (var directory in pathValue.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(directory.Trim('"'), name);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (fileExists(candidate))
                    return candidate;
            }
        }

        foreach (var candidate in WellKnownLocations(getEnvironmentVariable, isWindows))
        {
            if (fileExists(candidate))
                return candidate;
        }

        return null;
    }

    private static IEnumerable<string> WellKnownLocations(Func<string, string?> getEnvironmentVariable, bool isWindows)
    {
        if (isWindows)
        {
            foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" })
            {
                var root = getEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(root))
                    yield return Path.Combine(root, "LibreOffice", "program", "soffice.exe");
            }
            yield break;
        }

        yield return "/usr/bin/soffice";
        yield return "/usr/local/bin/soffice";
        yield return "/usr/lib/libreoffice/program/soffice";
        yield return "/opt/libreoffice/program/soffice";
        yield return "/snap/bin/libreoffice";
        yield return "/Applications/LibreOffice.app/Contents/MacOS/soffice";
    }
}

/// <summary>
/// Converts presentations to PDF with LibreOffice in headless mode (KF-42). Each run uses a fresh
/// profile and a copy of the input named <c>input.ext</c> in a private temporary folder, passes
/// arguments as a list without a shell, and is stopped after <see cref="FileViewerOptions.ConversionTimeout"/>.
/// One conversion runs at a time. Results are cached by the SHA-256 of the input, so an unchanged
/// file converts once. A file or process error is reported as <see cref="OfficeConversionFailedException"/>,
/// or <see cref="FileViewerSourceNotFoundException"/> when the file went away, never as a raw exception.
/// </summary>
public sealed class LibreOfficePdfConverter : IOfficePdfConverter, IDisposable
{
    private readonly FileViewerOptions options;
    private readonly ILogger<LibreOfficePdfConverter> logger;
    private readonly string cacheDirectory;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>A PDF is copied into the cache under this prefix, then moved into place.</summary>
    internal const string TempFilePrefix = ".tmp-";

    /// <summary>A copy older than this was left by a conversion that stopped before its move; pruning removes it.</summary>
    internal static readonly TimeSpan StaleTempFileAge = TimeSpan.FromMinutes(10);

    private const string MissingSourceMessage = "The file to convert is missing from storage.";

    public LibreOfficePdfConverter(FileViewerOptions options, ILogger<LibreOfficePdfConverter> logger)
    {
        this.options = options;
        this.logger = logger;
        cacheDirectory = Path.Combine(options.CacheDirectory, "pdf");
        ExecutablePath = SofficeLocator.Find(options.SofficePath, Environment.GetEnvironmentVariable, File.Exists, OperatingSystem.IsWindows());
        if (ExecutablePath is null && options.SofficePath is not null)
        {
            logger.LogInformation("[file-viewer] FileViewer:SofficePath '{Path}' is not a file; PowerPoint files download instead of converting.",
                options.SofficePath);
        }
    }

    public bool IsAvailable => ExecutablePath is not null;

    public string? ExecutablePath { get; }

    public async Task<OfficePdfResult> ConvertAsync(string sourcePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var executable = ExecutablePath ?? throw new OfficeConversionUnavailableException(
            "PowerPoint files show as PDF when LibreOffice is installed on the server, and it was not found. Download the file instead.");
        if (!File.Exists(sourcePath))
            throw new FileViewerSourceNotFoundException(MissingSourceMessage);

        try
        {
            return await ConvertExistingAsync(executable, sourcePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file went away during the conversion, or a file step failed: a full disk, a locked file, no permission.
            if (!File.Exists(sourcePath))
                throw new FileViewerSourceNotFoundException(MissingSourceMessage);
            logger.LogWarning(ex, "[file-viewer] A PDF conversion could not read or write its files.");
            throw new OfficeConversionFailedException(
                "The server could not read or write the files this conversion needs. Download the file instead.", ex);
        }
    }

    public void Dispose() => gate.Dispose();

    private async Task<OfficePdfResult> ConvertExistingAsync(string executable, string sourcePath, CancellationToken ct)
    {
        var cachedPath = Path.Combine(cacheDirectory, await HashFileAsync(sourcePath, ct).ConfigureAwait(false) + ".pdf");
        if (TryUseCached(cachedPath) is { } hit)
            return hit;

        await gate.WaitAsync(ct).ConfigureAwait(false);
        var workDirectory = Path.Combine(Path.GetTempPath(), $"kanbanflow-soffice-{Guid.NewGuid():N}");
        string? tempPath = null;
        try
        {
            // A request for the same file that waited behind this one finds the finished PDF here.
            if (TryUseCached(cachedPath) is { } waitedHit)
                return waitedHit;

            var outDirectory = Path.Combine(workDirectory, "out");
            var profileDirectory = Path.Combine(workDirectory, "profile");
            Directory.CreateDirectory(outDirectory);
            Directory.CreateDirectory(profileDirectory);
            var inputPath = Path.Combine(workDirectory, "input" + Path.GetExtension(sourcePath).ToLowerInvariant());
            File.Copy(sourcePath, inputPath);

            var (exitCode, output) = await RunAsync(executable, inputPath, outDirectory, profileDirectory, ct).ConfigureAwait(false);
            var producedPath = Path.Combine(outDirectory, "input.pdf");
            if (!IsPdf(producedPath))
            {
                throw new OfficeConversionFailedException(
                    $"LibreOffice did not produce a PDF (exit code {exitCode}). {Summarize(output)}".Trim());
            }

            Directory.CreateDirectory(cacheDirectory);
            tempPath = Path.Combine(cacheDirectory, TempFilePrefix + Guid.NewGuid().ToString("N"));
            File.Copy(producedPath, tempPath);
            File.Move(tempPath, cachedPath, overwrite: true);
            tempPath = null;
            PruneCache(cachedPath);
            return new OfficePdfResult(cachedPath, new FileInfo(cachedPath).Length, FromCache: false);
        }
        finally
        {
            // A copy that did not reach its place (a full disk, a failed move) is removed, not left in the cache.
            if (tempPath is not null)
                TryDeleteFile(tempPath);
            gate.Release();
            TryDeleteDirectory(workDirectory);
        }
    }

    private async Task<(int ExitCode, string Output)> RunAsync(
        string executable, string inputPath, string outDirectory, string profileDirectory, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = outDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--headless");
        start.ArgumentList.Add("--nologo");
        start.ArgumentList.Add("--nodefault");
        start.ArgumentList.Add("--nolockcheck");
        start.ArgumentList.Add("--norestore");
        start.ArgumentList.Add($"-env:UserInstallation={new Uri(profileDirectory).AbsoluteUri}");
        start.ArgumentList.Add("--convert-to");
        start.ArgumentList.Add("pdf");
        start.ArgumentList.Add("--outdir");
        start.ArgumentList.Add(outDirectory);
        start.ArgumentList.Add(inputPath);

        Process? started;
        try
        {
            started = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // For example a configured path that is not a program, or that this account may not run.
            logger.LogWarning(ex, "[file-viewer] LibreOffice at '{Path}' could not be started.", executable);
            throw new OfficeConversionFailedException($"Could not start LibreOffice at '{executable}'. Download the file instead.", ex);
        }
        using var process = started
            ?? throw new OfficeConversionFailedException($"Could not start LibreOffice at '{executable}'. Download the file instead.");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.EffectiveConversionTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            if (ct.IsCancellationRequested)
                throw;
            logger.LogWarning("[file-viewer] LibreOffice conversion stopped after {Seconds}s.", options.EffectiveConversionTimeout.TotalSeconds);
            throw new OfficeConversionFailedException(
                $"LibreOffice did not finish converting within {options.EffectiveConversionTimeout.TotalSeconds:0} seconds. Download the file instead.");
        }

        var output = $"{await stdout.ConfigureAwait(false)} {await stderr.ConfigureAwait(false)}";
        return (process.ExitCode, output);
    }

    private OfficePdfResult? TryUseCached(string cachedPath)
    {
        if (!IsPdf(cachedPath))
            return null;
        try
        {
            // The cache is pruned oldest-first, so a hit counts as a fresh use.
            File.SetLastWriteTimeUtc(cachedPath, DateTime.UtcNow);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try
        {
            return new OfficePdfResult(cachedPath, new FileInfo(cachedPath).Length, FromCache: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruned since it was checked: convert again.
            return null;
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="FileViewerOptions.MaxCachedPdfs"/> PDFs, and removes copies older than
    /// <see cref="StaleTempFileAge"/> that a stopped conversion left behind. A file that cannot be removed now
    /// is skipped, and the next conversion tries again.
    /// </summary>
    private void PruneCache(string keep)
    {
        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(cacheDirectory).EnumerateFiles().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "[file-viewer] Could not list the PDF cache.");
            return;
        }

        var keepPath = Path.GetFullPath(keep);
        var oldPdfs = files
            .Where(file => file.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(file.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Skip(FileViewerOptions.MaxCachedPdfs - 1);
        var cutoff = DateTime.UtcNow - StaleTempFileAge;
        var leftovers = files.Where(file => file.Name.StartsWith(TempFilePrefix, StringComparison.Ordinal) && file.LastWriteTimeUtc < cutoff);
        foreach (var file in oldPdfs.Concat(leftovers).ToList())
        {
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "[file-viewer] Could not remove {File} from the PDF cache.", file.Name);
            }
        }
    }

    internal static bool IsPdf(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            Span<byte> header = stackalloc byte[5];
            using var stream = File.OpenRead(path);
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                && header.SequenceEqual("%PDF-"u8);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static string Summarize(string output)
    {
        var text = string.Join(' ', output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return text.Length <= 400 ? text : text[..400] + "...";
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "[file-viewer] Could not remove a partial copy from the PDF cache; the next conversion prunes it.");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
