using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace KanbanFlow.Tests.Mail;

public sealed class MailEndpointsTests
{
    [Fact]
    public async Task MessageSource_IsTheOriginalUnchanged_AndAnEightBitLatin1EmailIsRefusedRatherThanAltered()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var utf8 = SampleMail.Build("jordan.ellis@example.edu", Me, "Caf\u00e9 plans", "Le caf\u00e9 est pr\u00eat.", messageId: "utf8@example.edu");
        var plain = await kit.ImportAsync(account, utf8);
        var latin1 = System.Text.Encoding.Latin1.GetBytes("From: jordan.ellis@example.edu\r\nTo: " + Me + "\r\nSubject: Cafe\r\nMessage-ID: <latin1@example.edu>\r\n"
            + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=iso-8859-1\r\nContent-Transfer-Encoding: 8bit\r\n\r\nLe caf\u00e9 est pr\u00eat.\r\n");
        var eightBit = await kit.ImportAsync(account, latin1);

        Assert.Equal(utf8, System.Text.Encoding.UTF8.GetBytes(await MailMcpTools.GetMailMessageSource(kit.Queries, plain.MessageId)));
        var refused = await Assert.ThrowsAsync<McpException>(() => MailMcpTools.GetMailMessageSource(kit.Queries, eightBit.MessageId));
        Assert.Contains($"/api/mail/messages/{eightBit.MessageId}/raw", refused.Message);
    }

    private const string Me = "projects@example.com";

    private sealed class Server : IAsyncDisposable
    {
        /// <summary>The scripted model behind the AI endpoints (test double).</summary>
        public static FakeLlmClient Llm { get; } = new();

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

        public static async Task<Server> StartAsync(GoogleMailOptions? google = null, MicrosoftMailOptions? microsoft = null,
            Action<IServiceCollection>? replace = null)
        {
            var db = new SqliteFileTestFactory();
            var root = Path.Combine(Path.GetTempPath(), "kf-mail-endpoints", Guid.NewGuid().ToString("N"));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(db.ConnectionString));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddHttpClient();
            // The production registrations, so a missing service fails here as it would in the app.
            builder.Services.AddMailServices(new MailStorage(root), new MailCredentialProtector(new EphemeralDataProtectionProvider()),
                google ?? new GoogleMailOptions(null, null, null), microsoft ?? new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null),
                MailSyncOptions.Default with { BackgroundEnabled = false });
            builder.Services.AddSingleton(Llm);
            builder.Services.AddSingleton<ILlmClient>(Llm);
            replace?.Invoke(builder.Services);
            var app = builder.Build();
            app.MapMailEndpoints();
            await app.StartAsync();
            return new Server(db, root, app);
        }

        public async Task<int> ProjectAsync()
        {
            await using var context = Db.CreateDbContext();
            var project = new Project { Name = "Mail endpoints" };
            context.Projects.Add(project);
            await context.SaveChangesAsync();
            return project.Id;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            Db.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static MultipartFormDataContent Upload(string address, params (string Name, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent { { new StringContent(address), "accountAddress" } };
        foreach (var (name, content) in files)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
            form.Add(part, "files", name);
        }
        return form;
    }

    [Fact]
    public async Task ImportListReadAndDownload_WorkEndToEndOverHttp()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();
        var pdf = "%PDF-1.4"u8.ToArray();
        var first = SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope", "Here is the scope.", messageId: "scope@example.edu",
            attachments: [("scope.pdf", "application/pdf", pdf)]);
        var reply = SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Scope", "Thanks.", inReplyTo: "scope@example.edu",
            date: SampleMail.BaseDate.AddHours(1));

        using var created = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            new { address = Me, provider = "ImportOnly", allMailBelongsToProject = true, actor = "Alex Rivera" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var imported = await server.Client.PostAsync($"/api/projects/{project}/mail/import", Upload(Me, ("a.eml", first), ("b.eml", reply)));
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        var importBody = await imported.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, importBody.GetProperty("imported").GetInt32());

        var page = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages?limit=1");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal("Re: Scope", page.GetProperty("items")[0].GetProperty("subject").GetString());
        Assert.Equal("Outbound", page.GetProperty("items")[0].GetProperty("direction").GetString());
        var cursor = page.GetProperty("nextCursor").GetString();
        var second = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages?limit=1&cursor={Uri.EscapeDataString(cursor!)}");
        var scope = second.GetProperty("items")[0];
        Assert.Equal("Scope", scope.GetProperty("subject").GetString());
        var scopeId = scope.GetProperty("id").GetInt32();

        var detail = await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/messages/{scopeId}");
        Assert.Contains("Here is the scope.", detail.GetProperty("bodyText").GetString());
        var attachmentUrl = detail.GetProperty("attachments")[0].GetProperty("downloadUrl").GetString()!;
        using var attachment = await server.Client.GetAsync(attachmentUrl);
        Assert.Equal("application/octet-stream", attachment.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", attachment.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(pdf, await attachment.Content.ReadAsByteArrayAsync());
        using var raw = await server.Client.GetAsync(detail.GetProperty("rawUrl").GetString());
        Assert.Equal("message/rfc822", raw.Content.Headers.ContentType?.MediaType);
        Assert.Equal(first, await raw.Content.ReadAsByteArrayAsync());

        var conversations = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/conversations");
        var conversationId = conversations.GetProperty("items")[0].GetProperty("id").GetInt32();
        Assert.Equal(2, conversations.GetProperty("items")[0].GetProperty("messageCount").GetInt32());
        var conversation = await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/conversations/{conversationId}?projectId={project}");
        Assert.Equal(2, conversation.GetProperty("messages").GetArrayLength());

        var accounts = await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/accounts");
        Assert.Equal(2, accounts[0].GetProperty("messageCount").GetInt32());
        Assert.False(accounts[0].TryGetProperty("protectedCredential", out _));

        await using var db = server.Db.CreateDbContext();
        var audit = await db.ActivityEvents.SingleAsync(a => a.EventType == "ProjectMailAccountCreated");
        Assert.Equal("Alex Rivera", audit.Actor);
        Assert.Equal(project, audit.ProjectId);
    }

    [Fact]
    public async Task Errors_UseTheApisStatusCodesAndMessages()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync("/api/projects/999/mail/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync("/api/mail/messages/999")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            new { address = "not an address" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            new { address = Me, provider = "ImportOnly" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            new { address = Me })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.GetAsync($"/api/projects/{project}/mail/messages?kind=Fax")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.GetAsync($"/api/projects/{project}/mail/messages?cursor=bad")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsync($"/api/projects/{project}/mail/import",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"))).StatusCode);

        var account = (await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/accounts"))[0].GetProperty("id").GetInt32();
        using var sync = await server.Client.PostAsync($"/api/mail/accounts/{account}/sync", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, sync.StatusCode);
        Assert.Contains("import-only", (await sync.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());

        using var connect = await server.Client.GetAsync($"/api/mail/accounts/{account}/connect/google?returnUrl=/project/{project}");
        Assert.Equal(HttpStatusCode.Conflict, connect.StatusCode);
        Assert.Contains(GoogleMailOptions.ClientIdVariable, await connect.Content.ReadAsStringAsync());

        using var callback = await server.Client.GetAsync("/api/mail/oauth/google/callback?code=x&state=forged");
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);

        var settings = await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/settings");
        Assert.False(settings.GetProperty("googleConfigured").GetBoolean());
    }

    [Fact]
    public async Task Connect_RedirectsToGoogleAndBindingsCanBeChangedAndRemoved()
    {
        await using var server = await Server.StartAsync(new GoogleMailOptions("client-id", "secret", null));
        var project = await server.ProjectAsync();
        using var created = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me });
        var binding = await created.Content.ReadFromJsonAsync<JsonElement>();
        var bindingId = binding.GetProperty("id").GetInt32();
        var accountId = binding.GetProperty("account").GetProperty("id").GetInt32();

        using var connect = await server.Client.GetAsync($"/api/mail/accounts/{accountId}/connect/google?returnUrl=https://evil.example");
        Assert.Equal(HttpStatusCode.Redirect, connect.StatusCode);
        var location = connect.Headers.Location!;
        Assert.Equal("accounts.google.com", location.Host);
        Assert.Contains(Uri.EscapeDataString(server.App.Urls.Single() + "/api/mail/oauth/google/callback"), location.Query);

        using var denied = await server.Client.GetAsync($"/api/mail/oauth/google/callback?error=access_denied&state={Uri.EscapeDataString(
            System.Web.HttpUtility.ParseQueryString(location.Query)["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Equal("/?mailError=access_denied", denied.Headers.Location!.OriginalString);

        using var updated = await server.Client.PutAsJsonAsync($"/api/projects/{project}/mail/accounts/{bindingId}",
            new { participantFilter = "example.edu", startDate = "2026-12-01" });
        var updatedBody = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("@example.edu", updatedBody.GetProperty("participantFilter")[0].GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await server.Client.DeleteAsync($"/api/projects/{project}/mail/accounts/{bindingId}")).StatusCode);
        Assert.Empty(await server.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/mail/accounts") ?? []);
    }

    [Fact]
    public async Task LinksTaskMailTimelineAndInlineImages_WorkOverHttp()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();
        int taskId;
        await using (var db = server.Db.CreateDbContext())
        {
            var feature = new Feature { ProjectId = project, Name = "F" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Review scope" };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }
        await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me, provider = "ImportOnly" });
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2 };
        var mail = SampleMail.Build("jordan.ellis@example.edu", Me, "Scope with logo", html: "<p>Hi <img src=\"cid:logo1\"></p>",
            inlineImages: [("logo1", "image/png", png)]);
        await server.Client.PostAsync($"/api/projects/{project}/mail/import", Upload(Me, ("a.eml", mail)));

        var all = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages?scope=all");
        var item = all.GetProperty("items")[0];
        var messageId = item.GetProperty("id").GetInt32();
        Assert.Equal("None", item.GetProperty("link").GetProperty("state").GetString());
        Assert.Equal(0, (await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages")).GetProperty("total").GetInt32());

        using var linked = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/links", new { messageId, taskId, actor = "Alex Rivera" });
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var link = await linked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Review scope", link.GetProperty("taskName").GetString());
        Assert.Equal(1, (await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages")).GetProperty("total").GetInt32());
        var taskMail = await server.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/mail");
        Assert.Equal(1, taskMail.GetProperty("total").GetInt32());
        Assert.Equal(1, taskMail.GetProperty("items").GetArrayLength());
        Assert.Single(await server.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/mail/links?messageId={messageId}") ?? []);
        var timeline = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/timeline");
        Assert.Equal(1, timeline.GetProperty("rows").GetArrayLength());
        var people = await server.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/mail/participants?scope=all");
        Assert.Equal("jordan.ellis@example.edu", people![0].GetProperty("address").GetString());

        var detail = await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/messages/{messageId}?projectId={project}");
        Assert.Equal("Verified", detail.GetProperty("summary").GetProperty("link").GetProperty("state").GetString());
        var inline = detail.GetProperty("attachments")[0];
        using var image = await server.Client.GetAsync(inline.GetProperty("downloadUrl").GetString() + "/inline");
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", image.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(png, await image.Content.ReadAsByteArrayAsync());

        using var rejected = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/links/reject", new { messageId });
        var rejection = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rejected", rejection.GetProperty("state").GetString());
        Assert.Equal(0, (await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent,
            (await server.Client.DeleteAsync($"/api/projects/{project}/mail/links/{rejection.GetProperty("id").GetInt32()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.DeleteAsync($"/api/projects/{project}/mail/links/9999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync("/api/tasks/9999/mail")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.GetAsync($"/api/projects/{project}/mail/messages?scope=everything")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/links",
            new { messageId, conversationId = 1 })).StatusCode);
    }

    [Fact]
    public async Task AiReadingEndpoints_ReadStoreAndVersionThePrompt()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();
        await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me, provider = "ImportOnly" });
        // ReadPendingAsync re-reads a prompt-stale message only inside the 30-day RereadWindow.
        // SampleMail.BaseDate is 2026-12-01, which is outside that window from 2026-12-31 onward.
        await server.Client.PostAsync($"/api/projects/{project}/mail/import",
            Upload(Me, ("a.eml", SampleMail.Build("jordan.ellis@example.edu", Me, "Question", "Can you check the totals?",
                date: DateTimeOffset.UtcNow))));
        var messageId = (await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages?scope=all"))
            .GetProperty("items")[0].GetProperty("id").GetInt32();
        Server.Llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages)
            ? "{\"summary\":\"A question about totals.\"}"
            : $"{{\"summary\":\"Jordan asks to check the totals.\",\"needsReply\":true,\"projects\":[{{\"projectId\":{project},\"confidence\":0.8,\"evidence\":\"About totals.\"}}]}}", "m");

        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync($"/api/mail/messages/{messageId}/insight")).StatusCode);
        using var read = await server.Client.PostAsync($"/api/mail/messages/{messageId}/insight", null);
        var insight = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Done", insight.GetProperty("status").GetString());
        Assert.True(insight.GetProperty("result").GetProperty("needsReply").GetBoolean());
        Assert.Equal("Jordan asks to check the totals.", (await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/messages/{messageId}/insight"))
            .GetProperty("summary").GetString());
        var listed = (await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/mail/messages")).GetProperty("items")[0];
        Assert.Equal("Ai", listed.GetProperty("link").GetProperty("source").GetString());

        var settings = await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/ai/settings");
        Assert.Equal(1, settings.GetProperty("promptVersion").GetInt32());
        using var saved = await server.Client.PutAsJsonAsync("/api/mail/ai/prompt", new { text = "New instructions.", actor = "Alex Rivera" });
        Assert.Equal(2, (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PutAsJsonAsync("/api/mail/ai/prompt", new { text = "" })).StatusCode);
        var run = await (await server.Client.PostAsJsonAsync("/api/mail/ai/run", new { max = 5 })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, run.GetProperty("attempted").GetInt32()); // read again for the new instructions
        var account = (await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/accounts"))[0];
        Assert.True(account.GetProperty("aiReadingEnabled").GetBoolean());
        using var off = await server.Client.PutAsJsonAsync($"/api/mail/accounts/{account.GetProperty("id").GetInt32()}", new { aiReadingEnabled = false });
        Assert.False((await off.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("aiReadingEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.PostAsync("/api/mail/messages/9999/insight", null)).StatusCode);
    }

    [Fact]
    public async Task McpTools_LinkRejectAndListTaskMail()
    {
        using var kit = new MailTestKit();
        var links = new MailLinkService(kit.Db, TimeProvider.System);
        var project = await kit.CreateProjectAsync();
        int taskId;
        await using (var db = kit.Db.CreateDbContext())
        {
            var feature = new Feature { ProjectId = project, Name = "F" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "T" };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account);
        var imported = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Via MCP"));

        var link = await MailMcpTools.LinkProjectMail(links, project, messageId: imported.MessageId, taskId: taskId);
        Assert.Equal("Verified", link.State);
        Assert.Single((await MailMcpTools.ListTaskMail(kit.Queries, taskId)).Items);
        Assert.Single((await MailMcpTools.ListProjectMail(kit.Queries, project, linkState: "verified", scope: "all")).Items);
        Assert.Single(await MailMcpTools.ListProjectMailLinks(links, project, messageId: imported.MessageId));
        Assert.Single((await MailMcpTools.GetProjectMailTimeline(kit.Queries, project)).Rows);
        Assert.Single(await MailMcpTools.ListProjectMailParticipants(kit.Queries, project, "all"));
        var rejection = await MailMcpTools.RejectProjectMail(links, project, messageId: imported.MessageId);
        Assert.Empty((await MailMcpTools.ListProjectMail(kit.Queries, project)).Items);
        await MailMcpTools.RemoveProjectMailLink(links, project, rejection.Id);
        await Assert.ThrowsAsync<McpException>(() => MailMcpTools.RemoveProjectMailLink(links, project, rejection.Id));
        await Assert.ThrowsAsync<McpException>(() => MailMcpTools.ListTaskMail(kit.Queries, 9999));
    }

    [Fact]
    public async Task MicrosoftConnect_RedirectsToTheIdentityPlatformAndTheCallbackReportsTheResult()
    {
        await using var server = await Server.StartAsync(microsoft: new MicrosoftMailOptions("client-id-ms", "secret", "organizations", null));
        var project = await server.ProjectAsync();
        using var created = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me, provider = "Microsoft365" });
        var accountId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("account").GetProperty("id").GetInt32();

        using var connect = await server.Client.GetAsync($"/api/mail/accounts/{accountId}/connect/microsoft?returnUrl=/project/{project}");

        Assert.Equal(HttpStatusCode.Redirect, connect.StatusCode);
        var location = connect.Headers.Location!;
        Assert.Equal("login.microsoftonline.com", location.Host);
        Assert.Equal("/organizations/oauth2/v2.0/authorize", location.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(location.Query);
        // The test server listens on 127.0.0.1 over HTTP, which Microsoft accepts as a loopback redirect.
        Assert.Equal(server.App.Urls.Single() + MicrosoftConnectionService.CallbackPath, query["redirect_uri"]);
        Assert.Contains(MicrosoftMailOptions.MailReadScope, query["scope"]!.Split(' '));

        using var denied = await server.Client.GetAsync($"{MicrosoftConnectionService.CallbackPath}?error=access_denied"
            + $"&error_description={Uri.EscapeDataString("AADSTS65004: User declined to consent.\r\nTrace ID: 1")}&state={Uri.EscapeDataString(query["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        var back = System.Web.HttpUtility.ParseQueryString(new Uri(new Uri("http://x"), denied.Headers.Location!).Query);
        Assert.Equal("access_denied (AADSTS65004: User declined to consent.)", back["mailError"]);
        Assert.StartsWith($"/project/{project}?", denied.Headers.Location!.OriginalString);

        using var forged = await server.Client.GetAsync($"{MicrosoftConnectionService.CallbackPath}?code=x&state=forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var detail = await MailMcpTools.GetMailAccount(server.App.Services.CreateScope().ServiceProvider.GetRequiredService<IMailAccountService>(),
            new GoogleMailOptions(null, null, null), new MicrosoftMailOptions("client-id-ms", "secret", "organizations", null), accountId);
        Assert.True(detail.MicrosoftConfigured);
        Assert.Equal($"/api/mail/accounts/{accountId}/connect/microsoft", detail.ConnectMicrosoftPath);
    }

    [Fact]
    public async Task MicrosoftConnect_WithoutSettingsOrOverPlainHttpSaysWhatToSet()
    {
        await using (var unconfigured = await Server.StartAsync())
        {
            var project = await unconfigured.ProjectAsync();
            using var created = await unconfigured.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts", new { address = Me, provider = "Microsoft365" });
            var accountId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("account").GetProperty("id").GetInt32();
            using var connect = await unconfigured.Client.GetAsync($"/api/mail/accounts/{accountId}/connect/microsoft");
            Assert.Equal(HttpStatusCode.Conflict, connect.StatusCode);
            Assert.Contains(MicrosoftMailOptions.ClientIdVariable, await connect.Content.ReadAsStringAsync());
            var settings = await unconfigured.Client.GetFromJsonAsync<JsonElement>("/api/mail/settings");
            Assert.False(settings.GetProperty("microsoftConfigured").GetBoolean());
            Assert.Equal("common", settings.GetProperty("microsoftTenant").GetString());
            Assert.Contains(settings.GetProperty("imapPresets").EnumerateArray(), p => p.GetProperty("host").GetString() == "imap.gmail.com");
        }

        await using var plain = await Server.StartAsync(microsoft: new MicrosoftMailOptions("client-id-ms", "secret", "common", "http://kanban.example.test"));
        var plainProject = await plain.ProjectAsync();
        using var plainCreated = await plain.Client.PostAsJsonAsync($"/api/projects/{plainProject}/mail/accounts", new { address = Me, provider = "Microsoft365" });
        var plainAccount = (await plainCreated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("account").GetProperty("id").GetInt32();
        using var refused = await plain.Client.GetAsync($"/api/mail/accounts/{plainAccount}/connect/microsoft");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("HTTPS", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task ImapSettings_AreSavedOverRestWithoutEverReturningThePassword()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();
        using var created = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            // Gmail usernames cannot hold "_" or "-", so this address cannot be anyone's real mailbox.
            new { address = "kf_sample-user@gmail.com", provider = "Imap", allMailBelongsToProject = true });
        var accountId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("account").GetProperty("id").GetInt32();

        using var missing = await server.Client.PutAsJsonAsync($"/api/mail/accounts/{accountId}/imap", new { host = "imap.gmail.com" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        using var saved = await server.Client.PutAsJsonAsync($"/api/mail/accounts/{accountId}/imap",
            new { password = "app-password-1", actor = "Alex Rivera" });
        var body = await saved.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.DoesNotContain("app-password-1", body);
        var view = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("Imap", view.GetProperty("provider").GetString());
        Assert.True(view.GetProperty("connected").GetBoolean());
        Assert.Equal("imap.gmail.com", view.GetProperty("imap").GetProperty("host").GetString());
        Assert.Equal(993, view.GetProperty("imap").GetProperty("port").GetInt32());
        Assert.False(view.GetProperty("imap").TryGetProperty("password", out _));
        Assert.DoesNotContain("app-password-1", await server.Client.GetStringAsync("/api/mail/accounts"));
        Assert.DoesNotContain("app-password-1", await server.Client.GetStringAsync($"/api/projects/{project}/mail/accounts"));
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.PutAsJsonAsync("/api/mail/accounts/999/imap", new { password = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PutAsJsonAsync($"/api/mail/accounts/{accountId}/imap",
            new { host = "imap.example.org", port = 0 })).StatusCode);

        // The server is unreachable from the test, so the sync fails with the reason and keeps nothing half done.
        using var unreachable = await server.Client.PutAsJsonAsync($"/api/mail/accounts/{accountId}/imap", new { host = "127.0.0.1", port = 1, useSsl = false });
        Assert.Equal(HttpStatusCode.OK, unreachable.StatusCode);
        var sync = await (await server.Client.PostAsync($"/api/mail/accounts/{accountId}/sync", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("failed", sync.GetProperty("status").GetString());
        Assert.Contains("127.0.0.1:1", sync.GetProperty("error").GetString());

        var mcp = await MailMcpTools.SetMailAccountImap(server.App.Services.CreateScope().ServiceProvider.GetRequiredService<ImapConnectionService>(),
            accountId, username: "pat", password: "app-password-2");
        Assert.Equal("pat", mcp.Imap!.Username);
        Assert.Equal("127.0.0.1", mcp.Imap.Host);
        await Assert.ThrowsAsync<McpException>(() => MailMcpTools.SetMailAccountImap(
            server.App.Services.CreateScope().ServiceProvider.GetRequiredService<ImapConnectionService>(), accountId + 50, password: "x"));
    }

    [Fact]
    public async Task McpTools_ImportReadAndReportMissingRecords()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var raw = System.Text.Encoding.UTF8.GetString(SampleMail.Build("jordan.ellis@example.edu", Me, "Via MCP", "Body via MCP", messageId: "mcp@example.edu"));

        var imported = await MailMcpTools.ImportProjectMailMessage(kit.Importer, kit.Accounts, project, Me, raw);
        var again = await MailMcpTools.ImportProjectMailMessage(kit.Importer, kit.Accounts, project, Me, raw);
        Assert.True(imported.CreatedMessage);
        Assert.False(again.AddedSource);

        var bindings = await MailMcpTools.ListProjectMailAccounts(kit.Accounts, project);
        Assert.Equal(Me, Assert.Single(bindings).Account.Address);
        var page = await MailMcpTools.ListProjectMail(kit.Queries, project, query: "via mcp");
        var item = Assert.Single(page.Items);
        var detail = await MailMcpTools.GetMailMessage(kit.Queries, item.Id);
        Assert.Contains("Body via MCP", detail.BodyText);
        var source = await MailMcpTools.GetMailMessageSource(kit.Queries, item.Id);
        Assert.Contains("Message-Id: <mcp@example.edu>", source, StringComparison.OrdinalIgnoreCase);
        var conversation = await MailMcpTools.GetMailConversation(kit.Queries, item.ConversationId!.Value, project);
        Assert.Single(conversation.Messages);

        var missing = await Assert.ThrowsAsync<McpException>(() => MailMcpTools.ListProjectMail(kit.Queries, project + 50));
        Assert.Contains("not found", missing.Message);
        await Assert.ThrowsAsync<McpException>(() => MailMcpTools.ImportProjectMailMessage(kit.Importer, kit.Accounts, project, Me, " "));
        await Assert.ThrowsAsync<McpException>(() => MailMcpTools.AddProjectMailAccount(kit.Accounts, project, address: Me));
    }
}
