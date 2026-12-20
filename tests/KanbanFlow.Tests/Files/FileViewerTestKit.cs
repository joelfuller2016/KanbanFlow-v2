using System.Text;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Files;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// Real SQLite, real attachment and docs-asset storage in a temporary folder, and the real
/// resolvers, for the file viewer tests (KF-42).
/// </summary>
internal sealed class FileViewerTestKit : IDisposable
{
    public FileViewerTestKit()
    {
        Root = Path.Combine(Path.GetTempPath(), "kf-file-viewer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Db = new SqliteTestFactory();
        Attachments = new TaskAttachmentStorage(Path.Combine(Root, "attachments"));
        DocAssets = new ProjectDocAssetStorage(Path.Combine(Root, "attachments"));
        Resources = new TaskResourceService(Db, Attachments);
    }

    public string Root { get; }
    public SqliteTestFactory Db { get; }
    public TaskAttachmentStorage Attachments { get; }
    public ProjectDocAssetStorage DocAssets { get; }
    public TaskResourceService Resources { get; }

    public FileViewerOptions Options(long largeFileWarningBytes = FileViewerOptions.DefaultLargeFileWarningBytes, string? sofficePath = "off") =>
        new(Path.Combine(Root, "attachments", "viewer-cache"), sofficePath, largeFileWarningBytes);

    public FileViewerService Service(IOfficePdfConverter? converter = null, FileViewerOptions? options = null, params IFileSourceResolver[] extraResolvers)
    {
        var resolvers = new List<IFileSourceResolver>
        {
            new TaskAttachmentFileSourceResolver(Db, Attachments),
            new DocAssetFileSourceResolver(DocAssets)
        };
        resolvers.AddRange(extraResolvers);
        return new FileViewerService(resolvers, converter ?? new RecordingOfficePdfConverter(available: false), new MarkdownRenderer(), options ?? Options());
    }

    public async Task<(int ProjectId, int TaskId)> CreateTaskAsync()
    {
        await using var db = await Db.CreateDbContextAsync();
        var project = new Project { Name = "File viewer" };
        var feature = new Feature { Name = "Phase 1", Project = project };
        var task = new TaskItem { Name = "Files", Feature = feature, Status = WorkStatus.Todo };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        return (project.Id, task.Id);
    }

    public Task<TaskAttachment> UploadAsync(int taskId, string fileName, byte[] content, string? contentType = null) =>
        Resources.UploadAttachmentAsync(taskId, fileName, contentType, new MemoryStream(content), actor: "test");

    public Task<TaskAttachment> UploadTextAsync(int taskId, string fileName, string text, string? contentType = null) =>
        UploadAsync(taskId, fileName, Encoding.UTF8.GetBytes(text), contentType);

    public Task<ProjectDocAssetInfo> SaveAssetAsync(int projectId, string relativePath, byte[] content) =>
        DocAssets.SaveAsync(projectId, relativePath, new MemoryStream(content));

    public static byte[] Pdf() => Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    public void Dispose()
    {
        Db.Dispose();
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Test double for the converter: records calls and writes a stand-in PDF.</summary>
internal sealed class RecordingOfficePdfConverter(bool available, string? outputDirectory = null) : IOfficePdfConverter
{
    public List<string> Converted { get; } = [];

    public bool IsAvailable => available;

    public string? ExecutablePath => available ? "/test/soffice" : null;

    public async Task<OfficePdfResult> ConvertAsync(string sourcePath, CancellationToken ct = default)
    {
        if (!available)
            throw new OfficeConversionUnavailableException("LibreOffice was not found.");
        Converted.Add(sourcePath);
        var directory = outputDirectory ?? Path.GetDirectoryName(sourcePath)!;
        var path = Path.Combine(directory, $"converted-{Converted.Count}.pdf");
        await File.WriteAllBytesAsync(path, FileViewerTestKit.Pdf(), ct);
        return new OfficePdfResult(path, new FileInfo(path).Length, FromCache: false);
    }
}

/// <summary>
/// Test double standing in for a KF-41 provider (Google Drive, SharePoint): a file this server does
/// not store, shown through the provider's preview page or a same-origin PDF export.
/// </summary>
internal sealed class ProviderTestResolver(string? previewUrl, string? pdfUrl) : IFileSourceResolver
{
    public const string ProviderKind = "TestProvider";

    public string Kind => ProviderKind;

    public Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default) =>
        source.Key is "missing"
            ? throw new FileViewerSourceNotFoundException($"Provider file {source.Key} not found.")
            : Task.FromResult(new ResolvedFile(
                new FileViewerSource(Kind, Key: source.Key),
                "Quarterly plan",
                "application/vnd.google-apps.document",
                1234,
                $"/api/test-provider/{source.Key}/content",
                $"/api/test-provider/{source.Key}/download",
                OpenUrl: null,
                PdfUrl: null,
                LocalPath: null,
                ProviderPreviewUrl: previewUrl,
                ProviderPdfUrl: pdfUrl));
}

internal enum FakeSofficeBehavior { WritePdf, FailWithoutOutput, Hang, NotAProgram }

/// <summary>
/// Test double for LibreOffice's <c>soffice</c>: a .cmd file on Windows, a shell script elsewhere.
/// Like the real command line it writes <c>input.pdf</c> into its working directory, which the
/// converter also passes as <c>--outdir</c>. It records its arguments in <c>args.txt</c> and one
/// line per run in <c>runs.txt</c>, next to itself.
/// </summary>
internal static class FakeSoffice
{
    public static string Write(string directory, FakeSofficeBehavior behavior)
    {
        Directory.CreateDirectory(directory);
        if (behavior == FakeSofficeBehavior.NotAProgram)
        {
            // A file, so the locator uses it, that the system refuses to run: Process.Start throws Win32Exception.
            var text = Path.Combine(directory, "not-soffice.txt");
            File.WriteAllText(text, "not a program");
            return text;
        }
        var log = Path.Combine(directory, "args.txt");
        var runs = Path.Combine(directory, "runs.txt");
        string path;
        string script;
        if (OperatingSystem.IsWindows())
        {
            path = Path.Combine(directory, "fake-soffice.cmd");
            script = "@echo off\r\n"
                + $">\"{log}\" echo %*\r\n"
                + $">>\"{runs}\" echo run\r\n"
                + behavior switch
                {
                    FakeSofficeBehavior.WritePdf => ">input.pdf echo %%PDF-1.4 stand-in\r\n",
                    FakeSofficeBehavior.FailWithoutOutput => "exit /b 3\r\n",
                    _ => "ping -n 60 127.0.0.1 >nul\r\n"
                };
        }
        else
        {
            path = Path.Combine(directory, "fake-soffice");
            script = "#!/bin/sh\n"
                + $"echo \"$@\" > '{log}'\n"
                + $"echo run >> '{runs}'\n"
                + behavior switch
                {
                    FakeSofficeBehavior.WritePdf => "printf '%%PDF-1.4 stand-in\\n' > input.pdf\n",
                    FakeSofficeBehavior.FailWithoutOutput => "exit 3\n",
                    _ => "sleep 60\n"
                };
        }

        File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
