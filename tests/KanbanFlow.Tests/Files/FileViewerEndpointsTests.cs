using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// KF-42: the file viewer's REST routes and native MCP tools on a real Kestrel app bound to
/// 127.0.0.1:0, over real SQLite and real attachment and docs-asset storage.
/// </summary>
public sealed class FileViewerEndpointsTests
{
    private sealed class Server : IAsyncDisposable
    {
        private Server(SqliteFileTestFactory db, string root, WebApplication app, TaskResourceService resources, ProjectDocAssetStorage assets)
        {
            Db = db;
            Root = root;
            App = app;
            Resources = resources;
            Assets = assets;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        }

        public SqliteFileTestFactory Db { get; }
        public string Root { get; }
        public WebApplication App { get; }
        public TaskResourceService Resources { get; }
        public ProjectDocAssetStorage Assets { get; }
        public HttpClient Client { get; }

        public static async Task<Server> StartAsync(FakeSofficeBehavior? soffice = null)
        {
            var db = new SqliteFileTestFactory();
            var root = Path.Combine(Path.GetTempPath(), "kf-file-viewer-endpoints", Guid.NewGuid().ToString("N"));
            var attachmentsRoot = Path.Combine(root, "attachments");
            var sofficePath = soffice is { } behavior ? FakeSoffice.Write(Path.Combine(root, "soffice"), behavior) : "off";
            var attachments = new TaskAttachmentStorage(attachmentsRoot);
            var assets = new ProjectDocAssetStorage(attachmentsRoot);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(db.ConnectionString));
            builder.Services.AddSingleton(attachments);
            builder.Services.AddSingleton(assets);
            // Email attachments (KF-38) resolve from the mail folder.
            builder.Services.AddSingleton(new KanbanFlow.Services.Mail.MailStorage(attachmentsRoot));
            builder.Services.AddSingleton<IMarkdownRenderer, MarkdownRenderer>();
            builder.Services.AddFileViewer(new FileViewerOptions(Path.Combine(attachmentsRoot, "viewer-cache"), sofficePath, LargeFileWarningBytes: 1000));
            builder.Services.AddMcpServer()
                .WithHttpTransport(options => options.Stateless = true)
                .WithTools([typeof(FileViewerMcpTools)]);
            var app = builder.Build();
            app.MapFileViewerEndpoints();
            app.MapMcp("/mcp");
            await app.StartAsync();
            return new Server(db, root, app, new TaskResourceService(db, attachments), assets);
        }

        public async Task<(int ProjectId, int TaskId)> TaskAsync()
        {
            await using var context = Db.CreateDbContext();
            var project = new Project { Name = "Viewer endpoints" };
            var feature = new Feature { Name = "Phase 1", Project = project };
            var task = new TaskItem { Name = "Files", Feature = feature, Status = WorkStatus.Todo };
            context.AddRange(project, feature, task);
            await context.SaveChangesAsync();
            return (project.Id, task.Id);
        }

        public Task<TaskAttachment> UploadAsync(int taskId, string name, byte[] content) =>
            Resources.UploadAttachmentAsync(taskId, name, null, new MemoryStream(content), actor: "test");

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            Db.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Capabilities_ListTheViewersLibrariesAndConversion()
    {
        await using var server = await Server.StartAsync();

        using var response = await server.Client.GetAsync("/api/file-viewer");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.Equal(8, root.GetProperty("viewers").GetArrayLength());
        Assert.Contains(root.GetProperty("libraries").EnumerateArray(), library =>
            library.GetProperty("name").GetString() == "SheetJS Community Edition"
            && library.GetProperty("version").GetString() == "0.20.3"
            && library.GetProperty("license").GetString() == "Apache-2.0");
        Assert.Equal(1000, root.GetProperty("largeFileWarningBytes").GetInt64());
        Assert.False(root.GetProperty("officeConversion").GetProperty("available").GetBoolean());
        Assert.Equal(["DocAsset", "MailAttachment", "ProjectFile", "TaskAttachment"], root.GetProperty("sources").EnumerateArray().Select(s => s.GetString()));
    }

    [Fact]
    public async Task AttachmentViewer_DescribesFiles_AndMapsErrorsToStatusCodes()
    {
        await using var server = await Server.StartAsync();
        var (_, taskId) = await server.TaskAsync();
        var docx = await server.UploadAsync(taskId, "plan.docx", [0x50, 0x4b, 0x03, 0x04]);
        var big = await server.UploadAsync(taskId, "big.csv", Encoding.UTF8.GetBytes(new string('a', 1001)));
        var link = await server.Resources.AddLinkAsync(taskId, "https://example.com/spec", "Spec", null, "test");

        using var json = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/attachments/{docx.Id}/viewer"));
        var view = json.RootElement;
        Assert.Equal("Word", view.GetProperty("viewer").GetString());
        Assert.Equal("plan.docx", view.GetProperty("fileName").GetString());
        Assert.Equal($"/api/attachments/{docx.Id}", view.GetProperty("contentUrl").GetString());
        Assert.Equal($"/api/attachments/{docx.Id}?download=true", view.GetProperty("downloadUrl").GetString());
        Assert.Equal("TaskAttachment", view.GetProperty("source").GetProperty("kind").GetString());
        Assert.False(view.TryGetProperty("kind", out _), "the descriptor carries the viewer name only, not an enum number");

        using var bigJson = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/attachments/{big.Id}/viewer"));
        Assert.True(bigJson.RootElement.GetProperty("largeFile").GetBoolean());

        await AssertError(server.Client, "/api/attachments/999/viewer", HttpStatusCode.NotFound, "Attachment 999 not found.");
        await AssertError(server.Client, $"/api/attachments/{link.Id}/viewer", HttpStatusCode.UnprocessableEntity, "web link");
    }

    [Fact]
    public async Task EmailAttachments_OpenInTheViewerWithoutRenderingOnThisOrigin()
    {
        await using var server = await Server.StartAsync();
        var storage = new KanbanFlow.Services.Mail.MailStorage(Path.Combine(server.Root, "attachments"));
        int notesId, logoId, messageId;
        await using (var db = server.Db.CreateDbContext())
        {
            var message = new KanbanFlow.Models.Mail.MailMessage { ContentHash = "hash-1", RawPath = "raw/ha/hash-1.eml", Subject = "Notes" };
            db.MailMessages.Add(message);
            await db.SaveChangesAsync();
            messageId = message.Id;
            KanbanFlow.Models.Mail.MailAttachment Stored(string name, string type, byte[] content)
            {
                var relative = $"files/hash-1/{name}";
                Directory.CreateDirectory(Path.GetDirectoryName(storage.Resolve(relative))!);
                File.WriteAllBytes(storage.Resolve(relative), content);
                return new KanbanFlow.Models.Mail.MailAttachment
                {
                    MailMessageId = message.Id, FileName = name, ContentType = type, Size = content.Length, StoredPath = relative, Sha256 = name
                };
            }
            var notes = Stored("notes.md", "text/markdown", Encoding.UTF8.GetBytes("# Notes\n\nFrom the email."));
            var logo = Stored("logo.png", "image/png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            db.MailAttachments.AddRange(notes, logo);
            await db.SaveChangesAsync();
            (notesId, logoId) = (notes.Id, logo.Id);
        }

        using var json = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/mail/attachments/{notesId}/viewer"));
        var view = json.RootElement;
        Assert.Equal("Markdown", view.GetProperty("viewer").GetString());
        Assert.Equal("MailAttachment", view.GetProperty("source").GetProperty("kind").GetString());
        Assert.Equal($"/api/mail/messages/{messageId}/attachments/{notesId}", view.GetProperty("contentUrl").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("openUrl").ValueKind); // outside content never opens as a page here
        using var image = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/mail/attachments/{logoId}/viewer"));
        Assert.Equal($"/api/mail/messages/{messageId}/attachments/{logoId}/inline", image.RootElement.GetProperty("contentUrl").GetString());
        await AssertError(server.Client, "/api/mail/attachments/999/viewer", HttpStatusCode.NotFound, "Email attachment 999 not found.");

        var mcp = await FileViewerMcpTools.GetFileViewer(server.App.Services.GetRequiredService<IFileViewerService>(), mailAttachmentId: notesId);
        Assert.Equal("Markdown", mcp.Viewer);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            FileViewerMcpTools.GetFileViewer(server.App.Services.GetRequiredService<IFileViewerService>(), attachmentId: 1, mailAttachmentId: notesId));
    }

    [Fact]
    public async Task Pdf_IsServedInlineUnderItsName_AndPresentationsNeedLibreOffice()
    {
        await using var server = await Server.StartAsync();
        var (_, taskId) = await server.TaskAsync();
        var pdf = await server.UploadAsync(taskId, "brief.pdf", FileViewerTestKit.Pdf());
        var deck = await server.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);
        var sheet = await server.UploadAsync(taskId, "budget.xlsx", [1, 2, 3]);

        using var response = await server.Client.GetAsync($"/api/attachments/{pdf.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("brief.pdf", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(FileViewerTestKit.Pdf(), await response.Content.ReadAsByteArrayAsync());

        await AssertError(server.Client, $"/api/attachments/{deck.Id}/pdf", HttpStatusCode.ServiceUnavailable, "LibreOffice");
        await AssertError(server.Client, $"/api/attachments/{sheet.Id}/pdf", HttpStatusCode.UnprocessableEntity, "no PDF form");
    }

    [Fact]
    public async Task Presentation_IsConvertedByLibreOffice_WhenItIsInstalled()
    {
        await using var server = await Server.StartAsync(FakeSofficeBehavior.WritePdf);
        var (_, taskId) = await server.TaskAsync();
        var deck = await server.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);

        using var view = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/attachments/{deck.Id}/viewer"));
        Assert.True(view.RootElement.GetProperty("conversionAvailable").GetBoolean());
        Assert.Equal($"/api/attachments/{deck.Id}/pdf", view.RootElement.GetProperty("pdfUrl").GetString());

        using var response = await server.Client.GetAsync($"/api/attachments/{deck.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("deck.pdf", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(await response.Content.ReadAsByteArrayAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Presentation_ConversionFailure_Returns502()
    {
        await using var server = await Server.StartAsync(FakeSofficeBehavior.FailWithoutOutput);
        var (_, taskId) = await server.TaskAsync();
        var deck = await server.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);

        await AssertError(server.Client, $"/api/attachments/{deck.Id}/pdf", HttpStatusCode.BadGateway, "did not produce a PDF");
    }

    [Fact]
    public async Task DocAssets_HaveTheirOwnViewerAndPdfRoutes()
    {
        await using var server = await Server.StartAsync();
        var (projectId, _) = await server.TaskAsync();
        await server.Assets.SaveAsync(projectId, "Documentation/plan.docx", new MemoryStream([0x50, 0x4b, 0x03, 0x04]));
        await server.Assets.SaveAsync(projectId, "Documentation/brief.pdf", new MemoryStream(FileViewerTestKit.Pdf()));

        using var view = JsonDocument.Parse(await server.Client.GetStringAsync($"/api/projects/{projectId}/docs/asset-viewer/Documentation/plan.docx"));
        Assert.Equal("Word", view.RootElement.GetProperty("viewer").GetString());
        Assert.Equal($"/api/projects/{projectId}/docs/assets/Documentation/plan.docx", view.RootElement.GetProperty("contentUrl").GetString());
        Assert.Equal("Documentation/plan.docx", view.RootElement.GetProperty("source").GetProperty("path").GetString());

        using var pdf = await server.Client.GetAsync($"/api/projects/{projectId}/docs/asset-pdf/Documentation/brief.pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);

        await AssertError(server.Client, $"/api/projects/{projectId}/docs/asset-viewer/Documentation/missing.docx", HttpStatusCode.NotFound, "missing.docx");
    }

    [Fact]
    public async Task EmailAttachmentPdf_OpensFromTheInlinePdfRoute_AndUnusableStoredPathsAreMissing()
    {
        await using var server = await Server.StartAsync();
        var storage = new KanbanFlow.Services.Mail.MailStorage(Path.Combine(server.Root, "attachments"));
        int briefId, outsideId, blankId;
        await using (var db = server.Db.CreateDbContext())
        {
            var message = new KanbanFlow.Models.Mail.MailMessage { ContentHash = "hash-pdf", RawPath = "raw/ha/hash-pdf.eml", Subject = "Brief" };
            db.MailMessages.Add(message);
            await db.SaveChangesAsync();
            const string stored = "files/hash-pdf/brief.pdf";
            Directory.CreateDirectory(Path.GetDirectoryName(storage.Resolve(stored))!);
            await File.WriteAllBytesAsync(storage.Resolve(stored), FileViewerTestKit.Pdf());
            KanbanFlow.Models.Mail.MailAttachment Attachment(string name, string storedPath) => new()
            {
                MailMessageId = message.Id, FileName = name, ContentType = "application/pdf", Size = 10, StoredPath = storedPath, Sha256 = name
            };
            var brief = Attachment("brief.pdf", stored);
            var outside = Attachment("outside.pdf", "../../outside.pdf");
            var blank = Attachment("blank.pdf", "");
            db.MailAttachments.AddRange(brief, outside, blank);
            await db.SaveChangesAsync();
            (briefId, outsideId, blankId) = (brief.Id, outside.Id, blank.Id);
        }

        // An email attachment's content route downloads it; its PDF form is the inline /pdf route.
        var converted = await CallToolAsync(server.Client, "convert_file_to_pdf", new { mailAttachmentId = briefId });
        Assert.Equal($"/api/mail/attachments/{briefId}/pdf", converted.GetProperty("pdfUrl").GetString());
        using var inline = await server.Client.GetAsync(converted.GetProperty("pdfUrl").GetString());
        Assert.Equal(HttpStatusCode.OK, inline.StatusCode);
        Assert.Equal("inline", inline.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(FileViewerTestKit.Pdf(), await inline.Content.ReadAsByteArrayAsync());

        // A stored path outside the mail folder, or a blank one, names no file: 404, and a tool error that says so.
        await AssertError(server.Client, $"/api/mail/attachments/{outsideId}/viewer", HttpStatusCode.NotFound, "missing from the mail folder");
        await AssertError(server.Client, $"/api/mail/attachments/{blankId}/pdf", HttpStatusCode.NotFound, "missing from the mail folder");
        Assert.Contains("missing from the mail folder",
            await CallToolErrorAsync(server.Client, "get_file_viewer", new { mailAttachmentId = outsideId }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Presentation_WhenLibreOfficeCannotStart_Returns502_AndTheToolSaysWhy()
    {
        await using var server = await Server.StartAsync(FakeSofficeBehavior.NotAProgram);
        var (_, taskId) = await server.TaskAsync();
        var deck = await server.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);

        await AssertError(server.Client, $"/api/attachments/{deck.Id}/pdf", HttpStatusCode.BadGateway, "Could not start LibreOffice");
        Assert.Contains("Could not start LibreOffice",
            await CallToolErrorAsync(server.Client, "convert_file_to_pdf", new { attachmentId = deck.Id }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StorageErrors_GetAStatusAndAReason_AndAPdfRemovedAfterItWasFoundIs404()
    {
        var gone = await FileViewerEndpoints.Run(() => throw new FileNotFoundException("gone"));
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<IStatusCodeHttpResult>(gone).StatusCode);
        var locked = await FileViewerEndpoints.Run(() => throw new IOException("locked"));
        Assert.Equal(StatusCodes.Status500InternalServerError, Assert.IsAssignableFrom<IStatusCodeHttpResult>(locked).StatusCode);

        // The PDF is opened while the error mapping still applies, so a pruned cache entry is not a failed response.
        var pruned = new FileViewerPdf(Path.Combine(Path.GetTempPath(), $"kf-pruned-{Guid.NewGuid():N}.pdf"), "deck.pdf", 10, true, true, "/api/attachments/1/pdf");
        var missing = await FileViewerEndpoints.Run(() => Task.FromResult(FileViewerEndpoints.PdfFile(new DefaultHttpContext(), pruned)));
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<IStatusCodeHttpResult>(missing).StatusCode);

        var toolGone = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => FileViewerMcpTools.Run<int>(() => throw new FileNotFoundException("gone")));
        Assert.Equal("The file is missing from storage.", toolGone.Message);
        var toolDenied = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => FileViewerMcpTools.Run<int>(() => throw new UnauthorizedAccessException("denied")));
        Assert.Equal("The server could not read the file from storage.", toolDenied.Message);
    }

    [Fact]
    public async Task NativeMcp_ListsTheToolsWithoutServiceParameters_AndCallsThem()
    {
        await using var server = await Server.StartAsync();
        var (projectId, taskId) = await server.TaskAsync();
        var docx = await server.UploadAsync(taskId, "plan.docx", [0x50, 0x4b, 0x03, 0x04]);
        var deck = await server.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);
        var pdf = await server.UploadAsync(taskId, "brief.pdf", FileViewerTestKit.Pdf());
        await server.Assets.SaveAsync(projectId, "Documentation/notes.md", new MemoryStream(Encoding.UTF8.GetBytes("# Notes")));

        var list = await PostMcpAsync(server.Client, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
        var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Assert.Equal(["convert_file_to_pdf", "get_file_viewer", "get_file_viewer_capabilities"], tools.Keys.Order(StringComparer.Ordinal));
        var properties = tools["get_file_viewer"].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["attachmentId", "projectId", "assetPath", "mailAttachmentId"], properties);

        var word = await CallToolAsync(server.Client, "get_file_viewer", new { attachmentId = docx.Id });
        Assert.Equal("Word", word.GetProperty("viewer").GetString());

        var asset = await CallToolAsync(server.Client, "get_file_viewer", new { projectId, assetPath = "Documentation/notes.md" });
        Assert.Equal("Markdown", asset.GetProperty("viewer").GetString());

        var converted = await CallToolAsync(server.Client, "convert_file_to_pdf", new { attachmentId = pdf.Id });
        Assert.Equal($"/api/attachments/{pdf.Id}/pdf", converted.GetProperty("pdfUrl").GetString());
        Assert.False(converted.GetProperty("converted").GetBoolean());
        Assert.False(converted.TryGetProperty("localPath", out _), "MCP does not expose the server's file paths");

        var capabilities = await CallToolAsync(server.Client, "get_file_viewer_capabilities", new { });
        Assert.Equal(8, capabilities.GetProperty("libraries").GetArrayLength());

        Assert.Contains("Give attachmentId", await CallToolErrorAsync(server.Client, "get_file_viewer", new { }), StringComparison.Ordinal);
        Assert.Contains("Give one of", await CallToolErrorAsync(server.Client, "get_file_viewer", new { attachmentId = docx.Id, projectId, assetPath = "x.md" }), StringComparison.Ordinal);
        Assert.Contains("not found", await CallToolErrorAsync(server.Client, "get_file_viewer", new { attachmentId = 999 }), StringComparison.Ordinal);
        Assert.Contains("LibreOffice", await CallToolErrorAsync(server.Client, "convert_file_to_pdf", new { attachmentId = deck.Id }), StringComparison.Ordinal);
    }

    private static async Task AssertError(HttpClient client, string path, HttpStatusCode status, string messagePart)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(messagePart, body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string name, object arguments)
    {
        var response = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments } });
        var result = response.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        using var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return payload.RootElement.Clone();
    }

    private static async Task<string> CallToolErrorAsync(HttpClient client, string name, object arguments)
    {
        var response = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name, arguments } });
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static async Task<JsonElement> PostMcpAsync(HttpClient client, object rpcRequest)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(JsonSerializer.Serialize(rpcRequest), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var data = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(data is null ? raw : data["data:".Length..].TrimStart());
        return document.RootElement.Clone();
    }
}
