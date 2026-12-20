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
using KanbanFlow.Services.Mail;
using KanbanFlow.Tests.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests.Files;

/// <summary>The Files workspace's REST, native MCP and viewer surfaces on one Kestrel app with the production registrations.</summary>
public sealed class ProjectFileEndpointsTests
{
    [Fact]
    public async Task ACloudCallThatTimesOut_IsA504WithAMessage_AndDriveCallsHaveTimeForALargeCopy()
    {
        var result = await FileEndpoints.Run(() => throw new TaskCanceledException("The request timed out.", new TimeoutException()));

        Assert.Equal(504, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result).StatusCode);
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddProjectFileServices(new ProjectFileStorage(Path.Combine(Path.GetTempPath(), "kf-files-client-check"))).BuildServiceProvider();
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(ProjectFileService.HttpClientName);
        Assert.Equal(TimeSpan.FromMinutes(10), client.Timeout);
    }

    private const string Me = "projects@example.com";

    private sealed class Server : IAsyncDisposable
    {
        private Server(SqliteFileTestFactory db, string root, WebApplication app)
        {
            Db = db;
            Root = root;
            App = app;
            Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        }

        public SqliteFileTestFactory Db { get; }
        public string Root { get; }
        public WebApplication App { get; }
        public HttpClient Client { get; }

        public static async Task<Server> StartAsync()
        {
            var db = new SqliteFileTestFactory();
            var root = Path.Combine(Path.GetTempPath(), "kf-file-endpoints", Guid.NewGuid().ToString("N"));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(db.ConnectionString));
            builder.Services.AddSingleton(TimeProvider.System);
            var tasks = new TaskAttachmentStorage(Path.Combine(root, "tasks"));
            builder.Services.AddSingleton(tasks);
            builder.Services.AddSingleton(new ProjectDocAssetStorage(root));
            builder.Services.AddSingleton<IMarkdownRenderer, MarkdownRenderer>();
            builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
            builder.Services.AddMailServices(new MailStorage(root), new MailCredentialProtector(new EphemeralDataProtectionProvider()),
                new GoogleMailOptions("google-client", "google-secret", null), new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null),
                MailSyncOptions.Default with { BackgroundEnabled = false });
            builder.Services.AddSingleton<ILlmClient>(new FakeLlmClient());
            builder.Services.AddProjectFileServices(new ProjectFileStorage(root));
            builder.Services.AddFileViewer(new FileViewerOptions(Path.Combine(root, "viewer-cache"), "off"));
            builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools([typeof(ProjectFileMcpTools)]);
            var app = builder.Build();
            app.MapMailEndpoints();
            app.MapFileEndpoints();
            app.MapFileViewerEndpoints();
            app.MapMcp("/mcp");
            await app.StartAsync();
            return new Server(db, root, app);
        }

        public async Task<(int Project, int Task)> ProjectAsync()
        {
            await using var context = Db.CreateDbContext();
            var project = new Project { Name = "Files endpoints" };
            context.Projects.Add(project);
            await context.SaveChangesAsync();
            var feature = new Feature { ProjectId = project.Id, Name = "Delivery" };
            context.Features.Add(feature);
            await context.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Review" };
            context.Tasks.Add(task);
            await context.SaveChangesAsync();
            return (project.Id, task.Id);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            Db.Dispose();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    [Fact]
    public async Task Rest_LocationsGatherCopyUploadViewAndTaskLinks()
    {
        await using var server = await Server.StartAsync();
        var (project, task) = await server.ProjectAsync();
        await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me, provider = "ImportOnly", allMailBelongsToProject = true });
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent(Me), "accountAddress");
            form.Add(new ByteArrayContent(SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Notes", "Attached.",
                attachments: [("notes.md", "text/markdown", Encoding.UTF8.GetBytes("# Notes\n\nFrom Jordan."))])), "files", "notes.eml");
            Assert.Equal(HttpStatusCode.OK, (await server.Client.PostAsync($"/api/projects/{project}/mail/import", form)).StatusCode);
        }

        using var created = await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/locations", new { kind = "HostFolder", name = "Project files" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var location = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(location.GetProperty("isDefault").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/locations", new { kind = "Ftp", name = "x" })).StatusCode);
        using var google = await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/locations", new { kind = "GoogleDrive", name = "Drive" });
        var googleId = (await google.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        using var connect = await server.Client.GetAsync($"/api/projects/{project}/files/locations/{googleId}/connect/google");
        Assert.Equal(HttpStatusCode.Redirect, connect.StatusCode);
        Assert.Equal("accounts.google.com", connect.Headers.Location!.Host);
        Assert.Contains(Uri.EscapeDataString(GoogleDriveClient.Scope), connect.Headers.Location.Query);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Client.GetAsync($"{ProjectFileService.GoogleCallbackPath}?code=x&state=forged")).StatusCode);
        using var microsoft = await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/locations", new { kind = "OneDrive", name = "OneDrive" });
        var microsoftId = (await microsoft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict,
            (await server.Client.GetAsync($"/api/projects/{project}/files/locations/{microsoftId}/connect/microsoft")).StatusCode);

        var gathered = await (await server.Client.PostAsync($"/api/projects/{project}/files/gather", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, gathered.GetProperty("added").GetInt32());
        var file = (await server.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/files"))!.Single();
        var fileId = file.GetProperty("id").GetInt32();
        Assert.Equal("MailAttachment", file.GetProperty("sourceKind").GetString());

        using var content = await server.Client.GetAsync($"/api/projects/{project}/files/{fileId}/content");
        Assert.Equal("application/octet-stream", content.Content.Headers.ContentType!.MediaType); // never rendered on this origin
        Assert.Equal("attachment", content.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", content.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.GetAsync($"/api/projects/{project}/files/{fileId}/content?format=pdf")).StatusCode);

        var viewer = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/files/{fileId}/viewer");
        Assert.Equal("Markdown", viewer.GetProperty("viewer").GetString());
        Assert.Equal(JsonValueKind.Null, viewer.GetProperty("openUrl").ValueKind);

        using var copy = await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/{fileId}/copy", new { });
        Assert.Equal("Project files", (await copy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileLocationName").GetString());
        using var linked = await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/{fileId}/tasks", new { taskId = task, actor = "Alex Rivera" });
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal(task, (await linked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetInt32());

        using (var upload = new MultipartFormDataContent())
        {
            var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes("plain text"));
            bytes.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            upload.Add(bytes, "file", "readme.txt");
            using var uploaded = await server.Client.PostAsync($"/api/projects/{project}/files/upload", upload);
            Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        }
        var browse = await server.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/files/locations/{location.GetProperty("id").GetInt32()}/browse");
        Assert.Equal(["notes.md", "readme.txt"], browse!.Select(i => i.GetProperty("name").GetString()));

        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync($"/api/projects/{project}/files/9999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync("/api/projects/9999/files")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/links", new { url = "not a link" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await server.Client.PostAsJsonAsync($"/api/projects/{project}/files/{fileId}/tasks", new { taskId = 9999 })).StatusCode);
    }

    [Fact]
    public async Task NativeMcp_ListsTheFileToolsAndAnswersLikeRest()
    {
        await using var server = await Server.StartAsync();
        var (project, task) = await server.ProjectAsync();

        var list = await PostMcpAsync(server.Client, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
        var names = list.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order().ToList();
        Assert.Equal(["add_file_location", "add_project_file_link", "browse_file_location", "gather_project_files", "get_project_file",
            "link_project_file_to_task", "list_file_locations", "list_project_files", "refresh_project_files", "remove_file_location",
            "save_project_file_copy", "update_file_location", "upload_project_file"], names);

        var location = await CallToolAsync(server.Client, "add_file_location", new { projectId = project, kind = "HostFolder", name = "Files" });
        var uploaded = await CallToolAsync(server.Client, "upload_project_file", new
        {
            projectId = project, fileName = "plan.txt", contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("plan")), contentType = "text/plain"
        });
        Assert.Equal("Upload", uploaded.GetProperty("sourceKind").GetString());
        var link = await CallToolAsync(server.Client, "add_project_file_link", new { projectId = project, url = "https://example.edu/handbook" });
        Assert.Equal("WebLink", link.GetProperty("sourceKind").GetString());
        var onTask = await CallToolAsync(server.Client, "link_project_file_to_task", new { projectId = project, fileId = uploaded.GetProperty("id").GetInt32(), taskId = task });
        Assert.Equal("plan.txt", onTask.GetProperty("fileName").GetString());
        Assert.Equal(2, (await CallToolAsync(server.Client, "list_project_files", new { projectId = project })).GetArrayLength());
        Assert.Single((await CallToolAsync(server.Client, "browse_file_location", new { projectId = project, locationId = location.GetProperty("id").GetInt32() }))
            .EnumerateArray());
        var refreshed = await CallToolAsync(server.Client, "refresh_project_files", new { projectId = project });
        Assert.Equal(2, refreshed.GetProperty("checked").GetInt32());

        Assert.Contains("not valid base64", await CallToolErrorAsync(server.Client, "upload_project_file",
            new { projectId = project, fileName = "x.txt", contentBase64 = "%%%" }), StringComparison.Ordinal);
        Assert.Contains("not found", await CallToolErrorAsync(server.Client, "get_project_file", new { projectId = project, fileId = 9999 }), StringComparison.Ordinal);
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
