using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

/// <summary>KF-44: organizations, the project link, the startup patch, REST and native MCP.</summary>
public sealed class OrganizationTests
{
    // ── Startup patch ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Schema_PatchesADatabaseFromBeforeOrganizations_AdditivelyAndIdempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Exec(connection, """
            CREATE TABLE Projects (
                Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                Description TEXT NULL,
                Company TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            INSERT INTO Projects (Name, Description, Company, CreatedAt, UpdatedAt) VALUES
                ('Payroll', 'Core payroll', 'BrewTopia', '2026-01-01 00:00:00', '2026-01-02 00:00:00'),
                ('Fleet', NULL, 'brewtopia', '2026-01-01 00:00:00', '2026-01-03 00:00:00'),
                ('Queue', NULL, '  BrewTopia ', '2026-01-01 00:00:00', '2026-01-04 00:00:00'),
                ('Website', 'Public site', '  SBE  ', '2026-01-01 00:00:00', '2026-01-05 00:00:00'),
                ('Scratch', NULL, NULL, '2026-01-01 00:00:00', '2026-01-06 00:00:00'),
                ('Blank', NULL, '   ', '2026-01-01 00:00:00', '2026-01-07 00:00:00');
            """);
        var before = ReadRows(connection, "SELECT Id, Name, Description, CreatedAt, UpdatedAt FROM Projects ORDER BY Id");

        OrganizationSchema.EnsureSchema(connection);
        OrganizationSchema.EnsureSchema(connection);

        var organizations = ReadRows(connection, "SELECT Id, Name, NameKey FROM Organizations ORDER BY NameKey");
        Assert.Equal(2, organizations.Count);
        Assert.Equal(("BrewTopia", "brewtopia"), ((string)organizations[0][1]!, (string)organizations[0][2]!));
        Assert.Equal(("SBE", "sbe"), ((string)organizations[1][1]!, (string)organizations[1][2]!));
        var brewTopiaId = (long)organizations[0][0]!;
        var sbeId = (long)organizations[1][0]!;

        var links = ReadRows(connection, "SELECT Name, OrganizationId, Company FROM Projects ORDER BY Id");
        Assert.Equal(6, links.Count);
        Assert.Equal(new object?[] { "Payroll", brewTopiaId, "BrewTopia" }, links[0]);
        Assert.Equal(new object?[] { "Fleet", brewTopiaId, "BrewTopia" }, links[1]);
        Assert.Equal(new object?[] { "Queue", brewTopiaId, "BrewTopia" }, links[2]);
        Assert.Equal(new object?[] { "Website", sbeId, "SBE" }, links[3]);
        Assert.Equal(new object?[] { "Scratch", null, null }, links[4]);
        Assert.Equal(new object?[] { "Blank", null, "   " }, links[5]);

        // Nothing else a project holds changed, including UpdatedAt: linking is not an edit.
        Assert.Equal(before, ReadRows(connection, "SELECT Id, Name, Description, CreatedAt, UpdatedAt FROM Projects ORDER BY Id"));
        Assert.Contains("IX_Organizations_NameKey", IndexNames(connection, "Organizations"));
        Assert.Contains("IX_Projects_OrganizationId", IndexNames(connection, "Projects"));
    }

    [Fact]
    public void Schema_FollowsCompanyChangesFromAnOlderBuild_AndNeverDropsALink()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Exec(connection, """
            CREATE TABLE Projects (
                Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                Company TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            INSERT INTO Projects (Name, Company, CreatedAt, UpdatedAt) VALUES
                ('Moved', 'Heystack', '2026-01-01 00:00:00', '2026-01-01 00:00:00'),
                ('Cleared', 'Heystack', '2026-01-01 00:00:00', '2026-01-01 00:00:00');
            """);
        OrganizationSchema.EnsureSchema(connection);
        var heystackId = Scalar<long>(connection, "SELECT Id FROM Organizations WHERE NameKey = 'heystack'");

        // A build from before KF-44 writes only Company: one project moves, one is cleared.
        Exec(connection, "UPDATE Projects SET Company = 'SBE' WHERE Name = 'Moved'");
        Exec(connection, "UPDATE Projects SET Company = NULL WHERE Name = 'Cleared'");
        OrganizationSchema.EnsureSchema(connection);

        var sbeId = Scalar<long>(connection, "SELECT Id FROM Organizations WHERE NameKey = 'sbe'");
        Assert.Equal(sbeId, Scalar<long>(connection, "SELECT OrganizationId FROM Projects WHERE Name = 'Moved'"));
        Assert.Equal("SBE", Scalar<string>(connection, "SELECT Company FROM Projects WHERE Name = 'Moved'"));
        // The cleared copy is restored rather than the link dropped.
        Assert.Equal(heystackId, Scalar<long>(connection, "SELECT OrganizationId FROM Projects WHERE Name = 'Cleared'"));
        Assert.Equal("Heystack", Scalar<string>(connection, "SELECT Company FROM Projects WHERE Name = 'Cleared'"));
    }

    [Fact]
    public void Schema_PatchedForeignKey_LeavesProjectsInPlaceWhenAnOrganizationRowIsDeleted()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Exec(connection, """
            CREATE TABLE Projects (
                Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                Company TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            INSERT INTO Projects (Name, Company, CreatedAt, UpdatedAt) VALUES ('Kept', 'Acme', '2026-01-01 00:00:00', '2026-01-01 00:00:00');
            """);
        OrganizationSchema.EnsureSchema(connection);

        Exec(connection, "PRAGMA foreign_keys = ON; DELETE FROM Organizations;");

        Assert.Equal(1L, Scalar<long>(connection, "SELECT COUNT(*) FROM Projects"));
        Assert.Equal(1L, Scalar<long>(connection, "SELECT COUNT(*) FROM Projects WHERE OrganizationId IS NULL"));
    }

    [Fact]
    public async Task Schema_AuditsEveryOrganizationItCreatesAndEveryProjectItLinks_Once()
    {
        using var factory = new SqliteTestFactory();
        await using (var db = await factory.CreateDbContextAsync())
        {
            // Company without an organization: what a build from before KF-44 leaves behind.
            db.Projects.AddRange(
                new Project { Name = "Payroll", Company = "Acme" },
                new Project { Name = "Fleet", Company = "acme" },
                new Project { Name = "Scratch" });
            await db.SaveChangesAsync();
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Database.OpenConnection();
            OrganizationSchema.EnsureSchema(db.Database.GetDbConnection());
            OrganizationSchema.EnsureSchema(db.Database.GetDbConnection());
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            var organization = await db.Organizations.AsNoTracking().SingleAsync();
            Assert.Equal("Acme", organization.Name);
            var events = await db.ActivityEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync();

            var created = Assert.Single(events, e => e.EventType == "OrganizationCreated");
            Assert.Equal(("Organization", organization.Id, "System", 0), (created.EntityType, created.EntityId, created.Actor, created.ProjectId));
            Assert.Null(created.BeforeJson);
            Assert.Contains("\"name\":\"Acme\"", created.AfterJson);

            var linked = events.Where(e => e.EventType == OrganizationSchema.ProjectLinkedEventType).ToList();
            Assert.Equal(2, linked.Count);
            Assert.All(linked, e =>
            {
                Assert.Equal(("Project", "System"), (e.EntityType, e.Actor));
                Assert.Equal(e.EntityId, e.ProjectId);
                Assert.Equal(e.EntityId.ToString(System.Globalization.CultureInfo.InvariantCulture), e.EntityKey);
                Assert.Contains("\"organizationId\":null", e.BeforeJson);
                Assert.Contains($"\"organizationId\":{organization.Id}", e.AfterJson);
                Assert.Contains("KF-44 startup link", e.Message);
            });
            Assert.Contains(linked, e => e.BeforeJson!.Contains("\"company\":\"acme\"") && e.AfterJson!.Contains("\"company\":\"Acme\""));
            Assert.Equal(3, events.Count);
        }
    }

    [Fact]
    public async Task Schema_StartupLink_IsHistory_NotProjectActivity()
    {
        using var factory = new SqliteTestFactory();
        var earlier = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        int activeId, quietId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            // Companies without organizations, as a build from before KF-44 leaves them: one
            // project has older activity, the other has none.
            var active = new Project { Name = "Active", Company = "Acme" };
            var quiet = new Project { Name = "Quiet", Company = "Acme" };
            db.Projects.AddRange(active, quiet);
            await db.SaveChangesAsync();
            db.ActivityEvents.Add(new ActivityEvent
            {
                ProjectId = active.Id,
                EntityType = "Project",
                EntityId = active.Id,
                Actor = "Joel Fuller",
                EventType = "ProjectUpdated",
                CreatedAt = earlier
            });
            await db.SaveChangesAsync();
            (activeId, quietId) = (active.Id, quiet.Id);
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Database.OpenConnection();
            OrganizationSchema.EnsureSchema(db.Database.GetDbConnection());
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            // The link is in each project's history...
            Assert.Equal(2, await db.ActivityEvents.CountAsync(e => e.EventType == OrganizationSchema.ProjectLinkedEventType));

            // ...but Home's last activity is what it was before the upgrade.
            var summaries = await ProjectSummaryService.LoadAsync(db);
            Assert.Equal((DateTime?)earlier, summaries.Single(s => s.Id == activeId).LastActivityAt);
            Assert.Null(summaries.Single(s => s.Id == quietId).LastActivityAt);
        }
    }

    [Fact]
    public void Schema_IsANoOpOnAFreshDatabase()
    {
        using var factory = new SqliteTestFactory();
        using (var db = factory.CreateDbContext())
        {
            db.Database.OpenConnection();
            OrganizationSchema.EnsureSchema(db.Database.GetDbConnection());
            OrganizationSchema.EnsureSchema(db.Database.GetDbConnection());
            Assert.Equal(0, db.Organizations.Count());
            Assert.Contains("IX_Organizations_NameKey", IndexNames((SqliteConnection)db.Database.GetDbConnection(), "Organizations"));
            Assert.Contains("IX_Projects_OrganizationId", IndexNames((SqliteConnection)db.Database.GetDbConnection(), "Projects"));
        }
    }

    // ── Requests from project writes ──────────────────────────────────────────────────────────

    [Fact]
    public void TryCreateRequest_MapsEveryWayAWriterCanChooseAnOrganization()
    {
        Assert.True(OrganizationService.TryCreateRequest(null, null, null, false, out var keep, out _));
        Assert.Equal(OrganizationRequestKind.Keep, keep.Kind);

        Assert.True(OrganizationService.TryCreateRequest(7, null, null, false, out var byId, out _));
        Assert.Equal((OrganizationRequestKind.ById, (int?)7), (byId.Kind, byId.OrganizationId));

        Assert.True(OrganizationService.TryCreateRequest(null, "  Acme Corp ", null, false, out var byName, out _));
        Assert.Equal((OrganizationRequestKind.ByName, "Acme Corp"), (byName.Kind, byName.Name));

        Assert.True(OrganizationService.TryCreateRequest(null, null, "  Acme ", false, out var byCompany, out _));
        Assert.Equal((OrganizationRequestKind.ByName, "Acme"), (byCompany.Kind, byCompany.Name));

        Assert.True(OrganizationService.TryCreateRequest(null, null, "   ", false, out var blankCompany, out _));
        Assert.Equal(OrganizationRequestKind.Clear, blankCompany.Kind);

        Assert.True(OrganizationService.TryCreateRequest(null, "", null, false, out var blankName, out _));
        Assert.Equal(OrganizationRequestKind.Clear, blankName.Kind);

        Assert.True(OrganizationService.TryCreateRequest(null, null, null, true, out var clear, out _));
        Assert.Equal(OrganizationRequestKind.Clear, clear.Kind);

        Assert.True(OrganizationService.TryCreateRequest(null, "ACME", "acme", false, out var same, out _));
        Assert.Equal(OrganizationRequestKind.ByName, same.Kind);

        Assert.False(OrganizationService.TryCreateRequest(null, "Acme", "Other", false, out _, out var mismatch));
        Assert.Contains("different organizations", mismatch);
        Assert.False(OrganizationService.TryCreateRequest(3, null, null, true, out _, out var clearAndId));
        Assert.Contains("clearOrganization", clearAndId);
        Assert.False(OrganizationService.TryCreateRequest(0, null, null, false, out _, out var zeroId));
        Assert.Contains("positive", zeroId);
        Assert.False(OrganizationService.TryCreateRequest(3, " ", null, false, out _, out var idAndBlank));
        Assert.Contains("blank organizationName", idAndBlank);
        Assert.False(OrganizationService.TryCreateRequest(null, new string('x', OrganizationService.MaxNameLength + 1), null, false, out _, out var tooLong));
        Assert.Contains("120", tooLong);
        Assert.False(OrganizationService.TryCreateRequest(null, "Bad\nName", null, false, out _, out var control));
        Assert.Contains("control characters", control);
        // The company alias keeps the messages it always had.
        Assert.False(OrganizationService.TryCreateRequest(null, null, "Bad\tCompany", false, out _, out var companyControl));
        Assert.Equal("Company cannot contain control characters.", companyControl);
    }

    [Fact]
    public void NameKey_FoldsCaseAndSpacing()
    {
        Assert.Equal("state of illinois (sbe)", OrganizationService.NameKey("  State   of\tIllinois (SBE) "));
        Assert.Equal(OrganizationService.NameKey("BrewTopia"), OrganizationService.NameKey("brewtopia"));
    }

    // ── Service rules and audit ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Service_DuplicateName_NamesTheOrganizationThatHasIt()
    {
        using var factory = new SqliteTestFactory();
        OrganizationSummary other;
        await using (var db = await factory.CreateDbContextAsync())
        {
            await OrganizationService.CreateAsync(db, "Acme", null, "Joel Fuller");
            other = await OrganizationService.CreateAsync(db, "Other", null, "Joel Fuller");
        }

        // KF-45: the Organizations page shows this name instead of the message, which carries the id.
        await using (var db = await factory.CreateDbContextAsync())
        {
            var created = await Assert.ThrowsAsync<OrganizationConflictException>(
                () => OrganizationService.CreateAsync(db, "  acme ", null, "Joel Fuller"));
            Assert.Equal("Acme", created.ExistingName);
        }
        await using (var db = await factory.CreateDbContextAsync())
        {
            var renamed = await Assert.ThrowsAsync<OrganizationConflictException>(
                () => OrganizationService.UpdateAsync(db, other.Id, "ACME", null, "Joel Fuller"));
            Assert.Equal("Acme", renamed.ExistingName);
        }
    }

    [Fact]
    public async Task Service_CreatesRenamesAndDeletesWithAudit_AndKeepsTheCompanyCopyInStep()
    {
        using var factory = new SqliteTestFactory();
        OrganizationSummary acme;
        await using (var db = await factory.CreateDbContextAsync())
            acme = await OrganizationService.CreateAsync(db, "  Acme  ", "Our *client*", "Joel Fuller");
        Assert.Equal("Acme", acme.Name);
        Assert.Equal("Our *client*", acme.Description);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var duplicate = await Assert.ThrowsAsync<OrganizationConflictException>(
                () => OrganizationService.CreateAsync(db, " ACME ", null, "Joel Fuller"));
            Assert.Contains("'Acme'", duplicate.Message);
            await Assert.ThrowsAsync<ValidationException>(() => OrganizationService.CreateAsync(db, "  ", null, "Joel Fuller"));
        }

        int projectId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var target = await OrganizationService.ResolveAsync(db, new OrganizationRequest(OrganizationRequestKind.ById, acme.Id), "Joel Fuller");
            var project = new Project { Name = "Website" };
            Assert.True(OrganizationService.Apply(project, target));
            Assert.False(OrganizationService.Apply(project, target));
            db.Projects.Add(project);
            await db.SaveChangesWithAuditAsync("Joel Fuller");
            projectId = project.Id;
            Assert.Equal((acme.Id, "Acme"), (project.OrganizationId!.Value, project.Company));
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            var renamed = await OrganizationService.UpdateAsync(db, acme.Id, "Acme Corp", null, "Joel Fuller");
            Assert.Equal("Acme Corp", renamed.Name);
            Assert.Equal("Our *client*", renamed.Description);
            Assert.Equal(new[] { new OrganizationProjectRef(projectId, "Website") }, renamed.Projects);
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal("Acme Corp", (await db.Projects.SingleAsync(p => p.Id == projectId)).Company);
            var refused = await Assert.ThrowsAsync<OrganizationConflictException>(() => OrganizationService.DeleteAsync(db, acme.Id, "Joel Fuller"));
            Assert.Contains("1 project", refused.Message);
            await Assert.ThrowsAsync<OrganizationNotFoundException>(() => OrganizationService.DeleteAsync(db, 999, "Joel Fuller"));
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            Assert.True(OrganizationService.Apply(project, await OrganizationService.ResolveAsync(db, OrganizationRequest.Clear, "Joel Fuller")));
            Assert.Null(project.OrganizationId);
            Assert.Null(project.Company);
            await db.SaveChangesWithAuditAsync("Joel Fuller");
            await OrganizationService.DeleteAsync(db, acme.Id, "Joel Fuller");
            Assert.Empty(await OrganizationService.ListAsync(db));
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            var organizationEvents = await db.ActivityEvents.AsNoTracking()
                .Where(e => e.EntityType == "Organization" && e.EntityId == acme.Id)
                .OrderBy(e => e.Id)
                .Select(e => new { e.EventType, e.Actor })
                .ToListAsync();
            Assert.Equal(new[] { "OrganizationCreated", "OrganizationUpdated", "OrganizationDeleted" }, organizationEvents.Select(e => e.EventType));
            Assert.All(organizationEvents, e => Assert.Equal("Joel Fuller", e.Actor));

            // The rename's copy change on the project is its own audited project update.
            var projectUpdates = await db.ActivityEvents.AsNoTracking()
                .Where(e => e.EntityType == "Project" && e.EntityId == projectId && e.EventType == "ProjectUpdated")
                .Select(e => e.AfterJson)
                .ToListAsync();
            Assert.Contains(projectUpdates, json => json!.Contains("\"company\":\"Acme Corp\""));
        }
    }

    [Fact]
    public async Task Service_ResolveByName_CreatesOnceAndReusesTheOrganization()
    {
        using var factory = new SqliteTestFactory();
        await using var db = await factory.CreateDbContextAsync();

        var first = await OrganizationService.ResolveAsync(db, new OrganizationRequest(OrganizationRequestKind.ByName, Name: "Heystack"), "agent-a");
        var second = await OrganizationService.ResolveAsync(db, new OrganizationRequest(OrganizationRequestKind.ByName, Name: "  heystack "), "agent-b");

        Assert.Equal(first.OrganizationId, second.OrganizationId);
        Assert.Equal("Heystack", second.Name);
        Assert.Single(await db.Organizations.AsNoTracking().ToListAsync());

        await Assert.ThrowsAsync<OrganizationNotFoundException>(
            () => OrganizationService.ResolveAsync(db, new OrganizationRequest(OrganizationRequestKind.ById, 999), "agent-a"));
        var mismatch = await Assert.ThrowsAsync<ValidationException>(
            () => OrganizationService.ResolveAsync(db, new OrganizationRequest(OrganizationRequestKind.ById, first.OrganizationId, "Other"), "agent-a"));
        Assert.Contains("does not match", mismatch.Message);
    }

    // ── REST ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rest_OrganizationsAndProjects_RoundTripEveryWayToSetTheOrganization()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using (var blank = await client.PostAsJsonAsync("/api/organizations", new { name = " " }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blank.StatusCode);

        var sbe = await ReadJson(await client.PostAsJsonAsync("/api/organizations", new { name = "SBE", description = "State client", actor = "Joel Fuller" }), HttpStatusCode.Created);
        var sbeId = sbe.GetProperty("id").GetInt32();
        using (var duplicate = await client.PostAsJsonAsync("/api/organizations", new { name = "sbe" }))
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // By id, by a new name, by the older company field, and with none.
        var website = await ReadJson(await client.PostAsJsonAsync("/api/projects", new { name = "Website", organizationId = sbeId }), HttpStatusCode.Created);
        Assert.Equal(sbeId, website.GetProperty("organizationId").GetInt32());
        Assert.Equal("SBE", website.GetProperty("organizationName").GetString());
        Assert.Equal("SBE", website.GetProperty("company").GetString());

        var payroll = await ReadJson(await client.PostAsJsonAsync("/api/projects", new { name = "Payroll", organizationName = "BrewTopia" }), HttpStatusCode.Created);
        var brewTopiaId = payroll.GetProperty("organizationId").GetInt32();
        var fleet = await ReadJson(await client.PostAsJsonAsync("/api/projects", new { name = "Fleet", company = " brewtopia " }), HttpStatusCode.Created);
        Assert.Equal(brewTopiaId, fleet.GetProperty("organizationId").GetInt32());
        Assert.Equal("BrewTopia", fleet.GetProperty("company").GetString());

        var scratch = await ReadJson(await client.PostAsJsonAsync("/api/projects", new { name = "Scratch" }), HttpStatusCode.Created);
        Assert.Equal(JsonValueKind.Null, scratch.GetProperty("organizationId").ValueKind);

        // An unknown organization fails the create and leaves no project behind.
        using (var unknown = await client.PostAsJsonAsync("/api/projects", new { name = "Orphan", organizationId = 999 }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        using (var conflicting = await client.PostAsJsonAsync("/api/projects", new { name = "Orphan", organizationName = "SBE", company = "Other" }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, conflicting.StatusCode);
        await using (var db = await factory.CreateDbContextAsync())
            Assert.False(await db.Projects.AnyAsync(p => p.Name == "Orphan"));

        // Filter by organization, and the organization list shows its projects.
        var sbeProjects = await ReadJson(await client.GetAsync($"/api/projects?organizationId={sbeId}"), HttpStatusCode.OK);
        Assert.Equal(new string?[] { "Website" }, sbeProjects.EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        var organizations = await ReadJson(await client.GetAsync("/api/organizations"), HttpStatusCode.OK);
        Assert.Equal(new string?[] { "BrewTopia", "SBE" }, organizations.EnumerateArray().Select(o => o.GetProperty("name").GetString()));
        Assert.Equal(new string?[] { "Fleet", "Payroll" }, organizations[0].GetProperty("projects").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal(2, organizations[0].GetProperty("projectCount").GetInt32());

        // Moving, keeping and clearing through PUT.
        var websiteId = website.GetProperty("id").GetInt32();
        var moved = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{websiteId}", new { organizationId = brewTopiaId }), HttpStatusCode.OK);
        Assert.Equal("BrewTopia", moved.GetProperty("organizationName").GetString());
        var kept = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{websiteId}", new { name = "Website v2" }), HttpStatusCode.OK);
        Assert.Equal(brewTopiaId, kept.GetProperty("organizationId").GetInt32());
        var cleared = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{websiteId}", new { clearOrganization = true }), HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("organizationId").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("company").ValueKind);
        using (var unknownMove = await client.PutAsJsonAsync($"/api/projects/{websiteId}", new { organizationId = 999 }))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownMove.StatusCode);

        // Detail and context carry the organization.
        var payrollId = payroll.GetProperty("id").GetInt32();
        var detail = await ReadJson(await client.GetAsync($"/api/projects/{payrollId}"), HttpStatusCode.OK);
        Assert.Equal("BrewTopia", detail.GetProperty("organizationName").GetString());
        var context = await ReadJson(await client.GetAsync($"/api/projects/{payrollId}/context"), HttpStatusCode.OK);
        Assert.Equal(brewTopiaId, context.GetProperty("project").GetProperty("organizationId").GetInt32());

        // Rename reaches every project; delete is refused while projects remain.
        var renamed = await ReadJson(await client.PutAsJsonAsync($"/api/organizations/{brewTopiaId}", new { name = "BrewTopia LLC" }), HttpStatusCode.OK);
        Assert.Equal("BrewTopia LLC", renamed.GetProperty("name").GetString());
        var afterRename = await ReadJson(await client.GetAsync($"/api/projects/{payrollId}"), HttpStatusCode.OK);
        Assert.Equal("BrewTopia LLC", afterRename.GetProperty("company").GetString());
        using (var clash = await client.PutAsJsonAsync($"/api/organizations/{brewTopiaId}", new { name = "SBE" }))
            Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
        using (var refused = await client.DeleteAsync($"/api/organizations/{brewTopiaId}"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using (var missing = await client.GetAsync("/api/organizations/999"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using (var deleted = await client.DeleteAsync($"/api/organizations/{sbeId}?actor=Joel%20Fuller"))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(4, await db.Projects.CountAsync());
            var deleteEvent = await db.ActivityEvents.AsNoTracking().SingleAsync(e => e.EventType == "OrganizationDeleted");
            Assert.Equal("Joel Fuller", deleteEvent.Actor);
        }
    }

    // ── Native MCP ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NativeMcp_ManagesOrganizationsAndProjectMembership()
    {
        using var factory = new SqliteTestFactory();

        var heystack = await OrganizationMcpTools.CreateOrganization(factory, "Heystack", "Our apps", actor: "agent");
        await Assert.ThrowsAsync<McpException>(() => OrganizationMcpTools.CreateOrganization(factory, "HEYSTACK"));
        await Assert.ThrowsAsync<McpException>(() => OrganizationMcpTools.CreateOrganization(factory, ""));

        var hub = await KanbanMcpTools.CreateProject(factory, "Hub", organizationId: heystack.Id, actor: "agent");
        Assert.Equal((heystack.Id, "Heystack", "Heystack"), (hub.OrganizationId!.Value, hub.OrganizationName, hub.Company));
        var kanban = await KanbanMcpTools.CreateProject(factory, "KanbanFlow", organizationName: "heystack", actor: "agent");
        Assert.Equal(heystack.Id, kanban.OrganizationId);
        var legacy = await KanbanMcpTools.CreateProject(factory, "Payroll", company: "BrewTopia", actor: "agent");
        Assert.Equal("BrewTopia", legacy.OrganizationName);
        await Assert.ThrowsAsync<McpException>(() => KanbanMcpTools.CreateProject(factory, "Orphan", organizationId: 999));

        var listed = await OrganizationMcpTools.ListOrganizations(factory);
        Assert.Equal(new[] { "BrewTopia", "Heystack" }, listed.Select(o => o.Name));
        Assert.Equal(new[] { "Hub", "KanbanFlow" }, listed[1].Projects.Select(p => p.Name));

        var onlyHeystack = await KanbanMcpTools.ListProjects(factory, organizationId: heystack.Id);
        Assert.Equal(new[] { hub.Id, kanban.Id }, onlyHeystack.Select(p => p.Id));

        var moved = await KanbanMcpTools.UpdateProject(factory, hub.Id, organizationId: legacy.OrganizationId, actor: "agent");
        Assert.Equal(("BrewTopia", legacy.OrganizationId), (moved.OrganizationName, moved.OrganizationId));
        var kept = await KanbanMcpTools.UpdateProject(factory, hub.Id, name: "Heystack Hub", actor: "agent");
        Assert.Equal(legacy.OrganizationId, kept.OrganizationId);
        var cleared = await KanbanMcpTools.UpdateProject(factory, hub.Id, clearOrganization: true, actor: "agent");
        Assert.Null(cleared.OrganizationId);
        Assert.Null(cleared.Company);
        await Assert.ThrowsAsync<McpException>(() => KanbanMcpTools.UpdateProject(factory, hub.Id, organizationId: 5, clearOrganization: true));

        var context = await KanbanMcpTools.GetProjectContext(factory, kanban.Id);
        Assert.Equal((heystack.Id, "Heystack"), (context.OrganizationId!.Value, context.OrganizationName));

        var renamed = await OrganizationMcpTools.UpdateOrganization(factory, heystack.Id, name: "Heystack Studio", actor: "agent");
        Assert.Equal("Heystack Studio", renamed.Name);
        Assert.Equal("Heystack Studio", (await KanbanMcpTools.ListProjects(factory, organizationId: heystack.Id)).Single().Company);

        await Assert.ThrowsAsync<McpException>(() => OrganizationMcpTools.DeleteOrganization(factory, heystack.Id));
        await KanbanMcpTools.UpdateProject(factory, kanban.Id, organizationName: " ", actor: "agent");
        var deleted = await OrganizationMcpTools.DeleteOrganization(factory, heystack.Id, actor: "agent");
        Assert.Equal(heystack.Id, deleted.Id);
        await Assert.ThrowsAsync<McpException>(() => OrganizationMcpTools.UpdateOrganization(factory, heystack.Id, name: "Gone"));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private static async Task<WebApplication> StartApiAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        var app = builder.Build();
        app.MapApiEndpoints();
        app.MapOrganizationEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response, HttpStatusCode expected)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static T Scalar<T>(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)command.ExecuteScalar()!;
    }

    private static List<object?[]> ReadRows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static List<string> IndexNames(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list('{table}')";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(1));
        return names;
    }
}
