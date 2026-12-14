using System.Diagnostics;

namespace KanbanFlow.Services.Exports;

public interface IHeadlessPdfRenderer
{
    (bool Available, string? EngineName) DetectBrowserEngine();

    Task<byte[]> RenderHtmlToPdfAsync(string htmlContent, CancellationToken ct = default);
}

/// <summary>
/// Converts a self-contained HTML report into PDF bytes using locally installed Microsoft Edge
/// or Google Chrome in headless mode, using argument lists without shell invocation.
/// </summary>
public sealed class HeadlessBrowserPdfRenderer : IHeadlessPdfRenderer
{
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(45);

    public (bool Available, string? EngineName) DetectBrowserEngine()
    {
        var path = ResolveBrowserExecutable();
        if (path is null)
            return (false, null);

        var fileName = Path.GetFileName(path);
        var engineName = fileName.Contains("msedge", StringComparison.OrdinalIgnoreCase)
            ? "Microsoft Edge (Headless)"
            : fileName.Contains("chrome", StringComparison.OrdinalIgnoreCase)
                ? "Google Chrome (Headless)"
                : fileName;
        return (true, engineName);
    }

    public async Task<byte[]> RenderHtmlToPdfAsync(string htmlContent, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(htmlContent);

        var browserPath = ResolveBrowserExecutable()
            ?? throw new InvalidOperationException(
                "No headless Edge or Chrome executable was found on this machine. Use Open Print Preview -> Save as PDF instead.");

        var tempDir = Path.Combine(Path.GetTempPath(), $"kanbanflow-pdf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var htmlPath = Path.Combine(tempDir, "report.html");
        var pdfPath = Path.Combine(tempDir, "report.pdf");
        var profileDir = Path.Combine(tempDir, "profile");
        Directory.CreateDirectory(profileDir);

        try
        {
            await File.WriteAllTextAsync(htmlPath, htmlContent, ct);
            var targetUri = new Uri(htmlPath).AbsoluteUri;

            var error = await RunBrowserAsync(browserPath, "--headless=new", profileDir, pdfPath, targetUri, ct);
            if (!File.Exists(pdfPath) || new FileInfo(pdfPath).Length == 0)
            {
                var fallbackError = await RunBrowserAsync(browserPath, "--headless", profileDir, pdfPath, targetUri, ct);
                if (!File.Exists(pdfPath) || new FileInfo(pdfPath).Length == 0)
                {
                    throw new InvalidOperationException(
                        $"Headless PDF generation did not produce a PDF file. Details: {fallbackError ?? error ?? "unknown error"}");
                }
            }

            return await File.ReadAllBytesAsync(pdfPath, ct);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }

    private static async Task<string?> RunBrowserAsync(
        string browserPath,
        string headlessFlag,
        string userDataDir,
        string pdfPath,
        string targetUri,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = browserPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add(headlessFlag);
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--disable-extensions");
        psi.ArgumentList.Add("--disable-background-networking");
        psi.ArgumentList.Add("--no-pdf-header-footer");
        psi.ArgumentList.Add($"--user-data-dir={userDataDir}");
        psi.ArgumentList.Add($"--print-to-pdf={pdfPath}");
        psi.ArgumentList.Add(targetUri);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch '{browserPath}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RenderTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return process.ExitCode == 0 ? null : $"exit={process.ExitCode} {stderr} {stdout}".Trim();
    }

    internal static string? ResolveBrowserExecutable()
    {
        var overridePath = Environment.GetEnvironmentVariable("KANBANFLOW_PDF_BROWSER");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath.Trim()))
            return overridePath.Trim();

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe")
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
