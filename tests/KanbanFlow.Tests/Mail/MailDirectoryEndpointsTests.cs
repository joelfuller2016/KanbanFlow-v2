using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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

/// <summary>KF-39 over real HTTP: the REST surface and the native MCP tools on one server, with the production service registration.</summary>
public sealed class MailDirectoryEndpointsTests
{
    private const string Me = "projects@example.com";

    private sealed class Server : IAsyncDisposable
    {
        private Server(SqliteFileTestFactory db, string root, WebApplication app)
        {
            Db = db;
            Root = root;
            App = app;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        }

        public SqliteFileTestFactory Db { get; }
        public string Root { get; }
        public WebApplication App { get; }
        public HttpClient Client { get; }

        public static async Task<Server> StartAsync()
        {
            var db = new SqliteFileTestFactory();
            var root = Path.Combine(Path.GetTempPath(), "kf-directory-endpoints", Guid.NewGuid().ToString("N"));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(db.ConnectionString));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddMailServices(new MailStorage(root), new MailCredentialProtector(new EphemeralDataProtectionProvider()),
                new GoogleMailOptions(null, null, null), new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null),
                MailSyncOptions.Default with { BackgroundEnabled = false });
            // AI reading (KF-40) is registered with the mail services; these tests never call the model.
            builder.Services.AddSingleton<ILlmClient>(new FakeLlmClient());
            builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools([typeof(MailDirectoryMcpTools)]);
            var app = builder.Build();
            app.MapMailEndpoints();
            app.MapMailDirectoryEndpoints();
            app.MapMcp("/mcp");
            await app.StartAsync();
            return new Server(db, root, app);
        }

        public async Task<int> ProjectAsync(string? company = null)
        {
            await using var context = Db.CreateDbContext();
            var project = new Project { Name = "Directory endpoints", Company = company };
            context.Projects.Add(project);
            await context.SaveChangesAsync();
            return project.Id;
        }

        public async Task<JsonElement> McpAsync(string tool, object arguments)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            object payload = tool == "tools/list"
                ? new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } }
                : new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } };
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            var data = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(data is null ? raw : data["data:".Length..].TrimStart());
            return document.RootElement.GetProperty("result").Clone();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            Db.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static MultipartFormDataContent Upload(params (string Name, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent { { new StringContent(Me), "accountAddress" } };
        foreach (var (name, content) in files)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
            form.Add(part, "files", name);
        }
        return form;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task ImportSampleAsync(Server server, int project)
    {
        using var bound = await server.Client.PostAsJsonAsync($"/api/projects/{project}/mail/accounts",
            new { address = Me, provider = "ImportOnly", allMailBelongsToProject = true });
        Assert.Equal(HttpStatusCode.Created, bound.StatusCode);
        using var imported = await server.Client.PostAsync($"/api/projects/{project}/mail/import", Upload(
            ("kickoff.eml", SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff", cc: "Sam Patel <sam.patel@example.edu>",
                messageId: "kickoff@example.edu")),
            ("phone.eml", SampleMail.Build("Jordan <jordan.e@gmail.com>", Me, "From my phone", messageId: "phone@example.edu",
                date: SampleMail.BaseDate.AddHours(1))),
            ("share.eml", SampleMail.Build("\"Jordan Ellis (via Google Drive)\" <drive-shares-dm-noreply@google.com>", Me,
                "Document shared with you: \"Scope\"", "Jordan Ellis shared a document.\nhttps://docs.google.com/document/d/abc/edit",
                messageId: "share@example.edu", date: SampleMail.BaseDate.AddHours(2)))));
        Assert.Equal(3, (await JsonAsync(imported, HttpStatusCode.OK)).GetProperty("imported").GetInt32());
    }

    [Fact]
    public async Task Rest_ImportedMailBecomesPeopleAndCompaniesThatCanBeMergedSplitAndTied()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync(company: "Example");
        await ImportSampleAsync(server, project);

        var people = await server.Client.GetFromJsonAsync<JsonElement>("/api/people");
        Assert.Equal(4, people.GetProperty("total").GetInt32());
        var byName = people.GetProperty("items").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!, p => p);
        var work = byName["Jordan Ellis"].GetProperty("id").GetInt32();
        var personal = byName["Jordan"].GetProperty("id").GetInt32();
        Assert.Equal("Suggested", byName["Jordan Ellis"].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, byName["Jordan"].GetProperty("company").ValueKind);
        var companies = await server.Client.GetFromJsonAsync<JsonElement>("/api/companies?q=example.edu");
        var company = companies.GetProperty("items")[0];
        Assert.Equal("Example", company.GetProperty("name").GetString());
        var companyId = company.GetProperty("id").GetInt32();

        // The share notice is from the person behind it, not the notification address.
        var share = await server.Client.GetFromJsonAsync<JsonElement>("/api/people/" + work + "/timeline?limit=1");
        var shareId = share.GetProperty("items")[0].GetProperty("message").GetProperty("id").GetInt32();
        var participants = await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/messages/{shareId}/participants");
        var from = participants.GetProperty("participants")[0];
        Assert.Equal("drive-shares-dm-noreply@google.com", from.GetProperty("address").GetString());
        Assert.Equal("Google Drive", from.GetProperty("via").GetString());
        Assert.Equal(work, from.GetProperty("person").GetProperty("id").GetInt32());

        using var merged = await server.Client.PostAsJsonAsync($"/api/people/{work}/merge", new { personIds = new[] { personal }, actor = "Alex Rivera" });
        var mergedBody = await JsonAsync(merged, HttpStatusCode.OK);
        Assert.Equal(2, mergedBody.GetProperty("addresses").GetArrayLength());
        Assert.Equal(3, mergedBody.GetProperty("messageCount").GetInt32());
        Assert.Equal(project, mergedBody.GetProperty("projects")[0].GetProperty("projectId").GetInt32());
        using var match = await server.Client.PostAsync("/api/mail/directory/match", null);
        var matchBody = await JsonAsync(match, HttpStatusCode.OK);
        Assert.Equal(3, matchBody.GetProperty("messagesScanned").GetInt32());
        Assert.Equal(0, matchBody.GetProperty("participantsAdded").GetInt32());

        var page = await server.Client.GetFromJsonAsync<JsonElement>($"/api/people/{work}/timeline?limit=2");
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        var cursor = Uri.EscapeDataString(page.GetProperty("nextCursor").GetString()!);
        var rest = await server.Client.GetFromJsonAsync<JsonElement>($"/api/people/{work}/timeline?limit=2&cursor={cursor}");
        Assert.Equal("Kickoff", rest.GetProperty("items")[0].GetProperty("message").GetProperty("subject").GetString());
        Assert.Equal(project, rest.GetProperty("items")[0].GetProperty("projectIds")[0].GetInt32());
        var batch = await server.Client.GetFromJsonAsync<JsonElement>($"/api/mail/participants?messageIds={shareId},{shareId - 1}");
        Assert.Equal(2, batch.GetArrayLength());

        using var split = await server.Client.PostAsJsonAsync($"/api/people/{work}/split",
            new { addresses = new[] { "jordan.e@gmail.com" }, name = "Jordan (personal)", actor = "Alex Rivera" });
        var splitBody = await JsonAsync(split, HttpStatusCode.OK);
        Assert.Equal("Jordan (personal)", splitBody.GetProperty("created").GetProperty("name").GetString());
        Assert.Equal(1, splitBody.GetProperty("created").GetProperty("messageCount").GetInt32());

        using var confirmed = await server.Client.PutAsJsonAsync($"/api/people/{work}", new { status = "Confirmed" });
        Assert.Equal("Confirmed", (await JsonAsync(confirmed, HttpStatusCode.OK)).GetProperty("status").GetString());
        using var renamed = await server.Client.PutAsJsonAsync($"/api/companies/{companyId}", new { name = "Example University", aliases = new[] { "Example" } });
        Assert.True((await JsonAsync(renamed, HttpStatusCode.OK)).GetProperty("nameSetByUser").GetBoolean());

        using var tie = await server.Client.PostAsJsonAsync($"/api/projects/{project}/ties", new { companyId, actor = "Alex Rivera" });
        var tieId = (await JsonAsync(tie, HttpStatusCode.Created)).GetProperty("id").GetInt32();
        var directory = await server.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/directory");
        Assert.Equal("Matched", directory.GetProperty("company").GetProperty("state").GetString());
        Assert.Equal(companyId, directory.GetProperty("company").GetProperty("company").GetProperty("id").GetInt32());
        Assert.Equal(tieId, directory.GetProperty("ties")[0].GetProperty("id").GetInt32());
        Assert.True(directory.GetProperty("companies").EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == companyId).GetProperty("tied").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await server.Client.DeleteAsync($"/api/projects/{project}/ties/{tieId}?actor=Alex%20Rivera")).StatusCode);

        var suggestions = await server.Client.GetFromJsonAsync<JsonElement>("/api/mail/directory/suggestions");
        Assert.Equal(JsonValueKind.Array, suggestions.GetProperty("notices").ValueKind);
        using var created = await server.Client.PostAsJsonAsync("/api/people", new { name = "Quinn Hale", addresses = new[] { "quinn@example.net" } });
        Assert.Equal($"/api/people/{(await JsonAsync(created, HttpStatusCode.Created)).GetProperty("id").GetInt32()}",
            created.Headers.Location!.OriginalString);

        await using var db = server.Db.CreateDbContext();
        var audit = await db.ActivityEvents.Where(a => a.Actor == "Alex Rivera").Select(a => new { a.EventType, a.ProjectId }).ToListAsync();
        Assert.Contains(audit, a => a.EventType == "PersonDeleted");
        Assert.Contains(audit, a => a.EventType == "ProjectTieCreated" && a.ProjectId == project);
        Assert.Contains(audit, a => a.EventType == "ProjectTieDeleted" && a.ProjectId == project);
        Assert.Equal("Example", (await db.Projects.SingleAsync()).Company);
    }

    [Fact]
    public async Task Rest_ErrorsUseTheApisStatusCodesAndMessages()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();

        foreach (var path in new[] { "/api/people/999", "/api/companies/999", "/api/people/999/timeline", "/api/companies/999/timeline",
                     "/api/mail/messages/999/participants", "/api/projects/999/directory", "/api/people?projectId=999" })
        {
            using var response = await server.Client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, path);
            Assert.Contains("not found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        }
        foreach (var path in new[] { "/api/people?status=Maybe", "/api/people?cursor=bad", "/api/mail/participants?messageIds=abc",
                     "/api/mail/participants?messageIds=", "/api/companies?status=Gone" })
            Assert.True((await server.Client.GetAsync(path)).StatusCode == HttpStatusCode.UnprocessableEntity, path);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync("/api/people", new { name = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync("/api/companies", new { name = "Mail", domains = new[] { "gmail.com" } })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync("/api/people/1/merge", new { personIds = Array.Empty<int>() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.PostAsJsonAsync("/api/people/999/merge", new { personIds = new[] { 998 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.PostAsync("/api/mail/directory/match?messageId=999", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.PostAsJsonAsync("/api/projects/999/ties", new { personId = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await server.Client.PostAsJsonAsync($"/api/projects/{project}/ties", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.DeleteAsync($"/api/projects/{project}/ties/999")).StatusCode);
    }

    [Fact]
    public async Task NativeMcp_ListsTheToolsAndAnswersLikeRest()
    {
        await using var server = await Server.StartAsync();
        var project = await server.ProjectAsync();
        await ImportSampleAsync(server, project);

        var listing = await server.McpAsync("tools/list", new { });
        var names = listing.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToHashSet();
        Assert.Equal(20, names.Count);
        Assert.Contains("get_company_timeline", names);

        var rest = await server.Client.GetFromJsonAsync<JsonElement>($"/api/people?projectId={project}");
        var native = await server.McpAsync("list_people", new { projectId = project });
        var page = JsonDocument.Parse(native.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal(rest.GetProperty("total").GetInt32(), page.GetProperty("total").GetInt32());
        Assert.Equal(rest.GetProperty("items")[0].GetProperty("id").GetInt32(), page.GetProperty("items")[0].GetProperty("id").GetInt32());

        var ids = rest.GetProperty("items").EnumerateArray().Where(p => p.GetProperty("name").GetString()!.StartsWith("Jordan", StringComparison.Ordinal))
            .Select(p => p.GetProperty("id").GetInt32()).Order().ToArray();
        var merged = await server.McpAsync("merge_people", new { personId = ids[0], mergePersonIds = new[] { ids[1] }, actor = "Alex Rivera" });
        Assert.False(merged.TryGetProperty("isError", out var mergeError) && mergeError.GetBoolean());
        var person = await server.Client.GetFromJsonAsync<JsonElement>($"/api/people/{ids[0]}");
        Assert.Equal(2, person.GetProperty("addresses").GetArrayLength());

        var missing = await server.McpAsync("get_person", new { personId = 999 });
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.Contains("not found", missing.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task McpTools_CallTheSameServicesAndReportMissingRecords()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var project = await kit.CreateProjectAsync();
        await kit.AddBindingAsync(project, account, allMail: true);
        var stored = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));

        var people = await MailDirectoryMcpTools.ListPeople(kit.Directory, query: "jordan");
        var jordan = Assert.Single(people.Items);
        Assert.Equal("Jordan Ellis", (await MailDirectoryMcpTools.GetPerson(kit.Directory, jordan.Id)).Name);
        var quinn = await MailDirectoryMcpTools.CreatePerson(kit.Directory, "Quinn Hale", addresses: ["quinn@example.edu"]);
        Assert.Equal("Registrar", (await MailDirectoryMcpTools.UpdatePerson(kit.Directory, quinn.Id, title: "Registrar")).Title);
        var merged = await MailDirectoryMcpTools.MergePeople(kit.Directory, jordan.Id, [quinn.Id]);
        Assert.Equal(2, merged.Addresses.Count);
        var split = await MailDirectoryMcpTools.SplitPerson(kit.Directory, jordan.Id, ["quinn@example.edu"], name: "Quinn Hale");
        Assert.Equal("Quinn Hale", split.Created.Name);
        Assert.Equal(1, (await MailDirectoryMcpTools.GetPersonTimeline(kit.Directory, jordan.Id)).Total);

        var company = Assert.Single((await MailDirectoryMcpTools.ListCompanies(kit.Directory, query: "example.edu")).Items);
        Assert.Equal(2, (await MailDirectoryMcpTools.GetCompany(kit.Directory, company.Id)).PeopleCount);
        var other = await MailDirectoryMcpTools.CreateCompany(kit.Directory, "Example Foundation", domains: ["example.org"]);
        Assert.Equal(["EF"], (await MailDirectoryMcpTools.UpdateCompany(kit.Directory, other.Id, aliases: ["EF"])).Aliases);
        var combined = await MailDirectoryMcpTools.MergeCompanies(kit.Directory, company.Id, [other.Id]);
        Assert.Equal(["example.edu", "example.org"], combined.Domains);
        Assert.Equal("Example Foundation", (await MailDirectoryMcpTools.SplitCompany(kit.Directory, company.Id, ["example.org"], "Example Foundation")).Created.Name);
        Assert.Equal(1, (await MailDirectoryMcpTools.GetCompanyTimeline(kit.Directory, company.Id)).Total);

        var tie = await MailDirectoryMcpTools.TieToProject(kit.Directory, project, personId: jordan.Id);
        Assert.Single((await MailDirectoryMcpTools.GetProjectDirectory(kit.Directory, project)).Ties);
        Assert.Contains("removed", await MailDirectoryMcpTools.UntieFromProject(kit.Directory, project, tie.Id));
        Assert.Equal(2, Assert.Single(await MailDirectoryMcpTools.ListMailParticipants(kit.Directory, [stored.MessageId])).Participants.Count);
        Assert.Equal(0, (await MailDirectoryMcpTools.MatchMailDirectory(kit.Matcher)).ParticipantsAdded);
        // Only the mailbox owner's company (example.com) is still waiting for review.
        Assert.Equal(1, (await MailDirectoryMcpTools.GetDirectorySuggestions(kit.Directory)).SuggestedCompanies);

        Assert.Contains("not found", (await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.GetPerson(kit.Directory, 999))).Message);
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.GetCompany(kit.Directory, 999));
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.MergePeople(kit.Directory, jordan.Id, []));
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.TieToProject(kit.Directory, project));
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.UntieFromProject(kit.Directory, project, tie.Id));
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.ListMailParticipants(kit.Directory, [999]));
        await Assert.ThrowsAsync<McpException>(() => MailDirectoryMcpTools.MatchMailDirectory(kit.Matcher, 999));
    }
}
