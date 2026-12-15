using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

public sealed class ProjectDocumentTests
{
    [Fact]
    public void SchemaPatcher_EnsureProjectDocumentsTable_CreatesTableAndEnforcesForeignKey_Idempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL
                );
                INSERT INTO Projects (Id, Name) VALUES (1, 'Seeded Project');
                """;
            create.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectDocumentsTable(connection);
        SchemaPatcher.EnsureProjectDocumentsTable(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('ProjectDocuments')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("Id", columns);
        Assert.Contains("ProjectId", columns);
        Assert.Contains("ParentDocumentId", columns);
        Assert.Contains("IsFolder", columns);
        Assert.Contains("Title", columns);
        Assert.Contains("Category", columns);
        Assert.Contains("Content", columns);
        Assert.Contains("IsPinned", columns);
        Assert.Contains("SortOrder", columns);
        Assert.Contains("UpdatedBy", columns);
        Assert.Contains("CreatedAt", columns);
        Assert.Contains("UpdatedAt", columns);

        var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var idx = connection.CreateCommand())
        {
            idx.CommandText = "PRAGMA index_list('ProjectDocuments')";
            using var reader = idx.ExecuteReader();
            while (reader.Read())
                indexes.Add(reader.GetString(1));
        }

        Assert.Contains("IX_ProjectDocuments_ProjectId_ParentDocumentId_SortOrder_Id", indexes);

        long folderId;
        using (var insertFolder = connection.CreateCommand())
        {
            insertFolder.CommandText = """
                INSERT INTO ProjectDocuments
                    (ProjectId, ParentDocumentId, IsFolder, Title, Category, Content, IsPinned, SortOrder, UpdatedBy, CreatedAt, UpdatedAt)
                VALUES
                    (1, NULL, 1, 'Links Folder', 'Links', '', 0, 1, 'Alex Rivera', '2026-12-11T19:00:00Z', '2026-12-11T19:00:00Z');
                SELECT last_insert_rowid();
                """;
            folderId = (long)insertFolder.ExecuteScalar()!;
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO ProjectDocuments
                (ProjectId, ParentDocumentId, IsFolder, Title, Category, Content, IsPinned, SortOrder, UpdatedBy, CreatedAt, UpdatedAt)
            VALUES
                (1, @parentId, 0, 'Useful Links', 'Links', '- [ADO](https://dev.azure.com/example-org)', 1, 1, 'Alex Rivera', '2026-12-11T19:00:00Z', '2026-12-11T19:00:00Z');
            """;
        insert.Parameters.AddWithValue("@parentId", folderId);
        Assert.Equal(1, insert.ExecuteNonQuery());
    }

    [Fact]
    public void SchemaPatcher_EnsureProjectDocumentsTable_UpgradesLegacyTable_WithParentDocumentIdAndIsFolder()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var legacy = connection.CreateCommand())
        {
            legacy.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL
                );
                INSERT INTO Projects (Id, Name) VALUES (1, 'Legacy Project');

                CREATE TABLE ProjectDocuments (
                    Id INTEGER NOT NULL CONSTRAINT PK_ProjectDocuments PRIMARY KEY AUTOINCREMENT,
                    ProjectId INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    Category TEXT NULL,
                    Content TEXT NOT NULL DEFAULT '',
                    IsPinned INTEGER NOT NULL DEFAULT 0,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    UpdatedBy TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    CONSTRAINT FK_ProjectDocuments_Projects_ProjectId FOREIGN KEY (ProjectId) REFERENCES Projects (Id) ON DELETE CASCADE
                );
                CREATE INDEX IX_ProjectDocuments_ProjectId_SortOrder_Id ON ProjectDocuments (ProjectId, SortOrder, Id);

                INSERT INTO ProjectDocuments
                    (ProjectId, Title, Category, Content, IsPinned, SortOrder, UpdatedBy, CreatedAt, UpdatedAt)
                VALUES
                    (1, 'Existing Legacy Page', 'Guides', '# Legacy', 0, 1, 'Alex Rivera', '2026-12-11T18:00:00Z', '2026-12-11T18:00:00Z');
                """;
            legacy.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectDocumentsTable(connection);
        SchemaPatcher.EnsureProjectDocumentsTable(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('ProjectDocuments')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("ParentDocumentId", columns);
        Assert.Contains("IsFolder", columns);

        var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var idx = connection.CreateCommand())
        {
            idx.CommandText = "PRAGMA index_list('ProjectDocuments')";
            using var reader = idx.ExecuteReader();
            while (reader.Read())
                indexes.Add(reader.GetString(1));
        }

        Assert.Contains("IX_ProjectDocuments_ProjectId_ParentDocumentId_SortOrder_Id", indexes);

        using var checkRow = connection.CreateCommand();
        checkRow.CommandText = "SELECT ParentDocumentId, IsFolder FROM ProjectDocuments WHERE Title = 'Existing Legacy Page'";
        using var rowReader = checkRow.ExecuteReader();
        Assert.True(rowReader.Read());
        Assert.True(rowReader.IsDBNull(0));
        Assert.Equal(0L, rowReader.GetInt64(1));
    }

    [Fact]
    public async Task ProjectDocuments_ApiAndGraphDelete_CrudAndCascade()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Sample Docs Test", Description = "Test project" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-KanbanFlow-Actor", "Alex Rivera");

        // Reject blank title
        using var invalid = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "   ", category = "Links", content = "test" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        // Create pinned page
        using var createdResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new
            {
                title = "Environment Links",
                category = "Links",
                content = "## Links\n\n- [Azure Portal](https://portal.azure.com)",
                isPinned = true
            });
        Assert.Equal(HttpStatusCode.Created, createdResp.StatusCode);
        var created = await createdResp.Content.ReadFromJsonAsync<JsonElement>();
        var docId = created.GetProperty("id").GetInt32();
        Assert.Equal("Environment Links", created.GetProperty("title").GetString());
        Assert.Equal("Links", created.GetProperty("category").GetString());
        Assert.True(created.GetProperty("isPinned").GetBoolean());
        Assert.Equal("Alex Rivera", created.GetProperty("updatedBy").GetString());

        // List & single GET
        var list = await client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{projectId}/docs");
        Assert.NotNull(list);
        Assert.Single(list);
        Assert.Equal(docId, list[0].GetProperty("id").GetInt32());

        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/docs/{docId}");
        Assert.Contains("portal.azure.com", fetched.GetProperty("content").GetString(), StringComparison.Ordinal);

        // Partial PUT update
        using var updatedResp = await client.PutAsJsonAsync($"/api/projects/{projectId}/docs/{docId}",
            new { title = "Updated Environment Links", isPinned = false });
        Assert.Equal(HttpStatusCode.OK, updatedResp.StatusCode);
        var updated = await updatedResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Updated Environment Links", updated.GetProperty("title").GetString());
        Assert.False(updated.GetProperty("isPinned").GetBoolean());
        Assert.Contains("portal.azure.com", updated.GetProperty("content").GetString(), StringComparison.Ordinal);

        // Context endpoint includes documents
        var context = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/context");
        var docs = context.GetProperty("documents").EnumerateArray().ToList();
        Assert.Single(docs);
        Assert.Equal("Updated Environment Links", docs[0].GetProperty("title").GetString());

        // Delete doc
        using var deleteDocResp = await client.DeleteAsync($"/api/projects/{projectId}/docs/{docId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteDocResp.StatusCode);

        var afterDeleteList = await client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{projectId}/docs");
        Assert.NotNull(afterDeleteList);
        Assert.Empty(afterDeleteList);

        // Create another doc and delete the entire project via ProjectGraphDeleter to verify FK-safe cleanup
        using var secondCreated = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "Cascade Test Doc", category = "Runbooks", content = "Cleanup check" });
        Assert.Equal(HttpStatusCode.Created, secondCreated.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            await ProjectGraphDeleter.DeleteProjectChildrenAsync(db, projectId);
            var proj = await db.Projects.SingleAsync(p => p.Id == projectId);
            db.Projects.Remove(proj);
            await db.SaveChangesAsync();
            Assert.Equal(0, await db.ProjectDocuments.CountAsync());
        }
    }

    [Fact]
    public async Task ProjectDocuments_McpTools_CrudAndContext()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "MCP Docs Project", Readme = "# Readme" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        var created = await KanbanMcpTools.CreateProjectDoc(
            factory,
            projectId,
            title: "Architecture & Endpoints",
            category: "Architecture",
            content: "## Service Map\n\n- [Health](/api/admin/health)",
            isPinned: true,
            actor: "Alex Rivera");

        Assert.Equal("Architecture & Endpoints", created.Title);
        Assert.Equal("Architecture", created.Category);
        Assert.True(created.IsPinned);
        Assert.Equal("Alex Rivera", created.UpdatedBy);

        var listed = await KanbanMcpTools.ListProjectDocs(factory, projectId);
        var summary = Assert.Single(listed);
        Assert.Equal(created.Id, summary.Id);

        var fetched = await KanbanMcpTools.GetProjectDoc(factory, projectId, created.Id);
        Assert.Contains("Service Map", fetched.Content, StringComparison.Ordinal);

        var updated = await KanbanMcpTools.UpdateProjectDoc(
            factory,
            projectId,
            created.Id,
            content: "## Updated Map\n\n- [Azure DevOps](https://dev.azure.com/example-org)",
            actor: "Alex Rivera");
        Assert.Contains("example-org", updated.Content, StringComparison.Ordinal);

        var ctx = await KanbanMcpTools.GetProjectContext(factory, projectId);
        var ctxDoc = Assert.Single(ctx.Documents);
        Assert.Equal("Architecture & Endpoints", ctxDoc.Title);

        var deleted = await KanbanMcpTools.DeleteProjectDoc(factory, projectId, created.Id, actor: "Alex Rivera");
        Assert.True(deleted.Deleted);
        Assert.Empty(await KanbanMcpTools.ListProjectDocs(factory, projectId));
    }

    [Fact]
    public async Task EditableMarkdown_SideBySidePreview_UpdatesLivePreview_AndCommitsOnlyExplicitly()
    {
        var editor = new EditableMarkdown();
        typeof(EditableMarkdown).GetProperty("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(editor, NullLogger<EditableMarkdown>.Instance);

        var currentValue = "# Initial";
        var commitCount = 0;

        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(EditableMarkdown.ElementId)] = "wiki-doc-body",
            [nameof(EditableMarkdown.TestId)] = "wiki-doc-body",
            [nameof(EditableMarkdown.Value)] = currentValue,
            [nameof(EditableMarkdown.ValueChanged)] = EventCallback.Factory.Create<string?>(
                this, v => { currentValue = v ?? string.Empty; }),
            [nameof(EditableMarkdown.OnCommit)] = EventCallback.Factory.Create(
                this, () => { commitCount++; }),
            [nameof(EditableMarkdown.EnableSideBySidePreview)] = true,
            [nameof(EditableMarkdown.ResetToken)] = 1
        }).SetParameterProperties(editor);

        Assert.False(GetField<bool>(editor, "editing"));
        Assert.False(new EditableMarkdown().EnableSideBySidePreview);

        // Entering edit mode defaults to side-by-side split view with seeded live preview.
        InvokeMethod(editor, "BeginEdit");
        Assert.True(GetField<bool>(editor, "editing"));
        Assert.Equal("mode-split", GetProp<string>(editor, "SplitModeClass"));
        Assert.Equal("# Initial", GetField<string?>(editor, "livePreviewValue"));

        // Typing updates both bound value and livePreviewValue without auto-committing.
        await Assert.IsAssignableFrom<Task>(
            InvokeMethod(editor, "HandleInputAsync", new ChangeEventArgs { Value = "## Updated Heading" }));
        Assert.Equal("## Updated Heading", currentValue);
        Assert.Equal("## Updated Heading", GetField<string?>(editor, "livePreviewValue"));
        Assert.Equal(0, commitCount);

        // Escape cancels edits back to initial content without saving.
        await Assert.IsAssignableFrom<Task>(
            InvokeMethod(editor, "HandleEditKeyDownAsync", new KeyboardEventArgs { Key = "Escape" }));
        Assert.False(GetField<bool>(editor, "editing"));
        Assert.Equal("# Initial", currentValue);
        Assert.Equal(0, commitCount);

        // Re-enter edit mode, type again, and save with Ctrl+Enter.
        InvokeMethod(editor, "BeginEdit");
        await Assert.IsAssignableFrom<Task>(
            InvokeMethod(editor, "HandleInputAsync", new ChangeEventArgs { Value = "## Saved Heading" }));
        await Assert.IsAssignableFrom<Task>(
            InvokeMethod(editor, "HandleEditKeyDownAsync", new KeyboardEventArgs { Key = "Enter", CtrlKey = true }));

        Assert.False(GetField<bool>(editor, "editing"));
        Assert.Equal("## Saved Heading", currentValue);
        Assert.Equal(1, commitCount);
    }

    [Fact]
    public void MarkdownRenderer_RenderToSafeHtmlWithSourceLines_TagsBlocksAndStripsUnsafeValues()
    {
        var renderer = new MarkdownRenderer();
        var markdown = string.Join('\n',
            "# Document Heading",
            "",
            "First paragraph line",
            "second line of same paragraph.",
            "",
            "- Item one",
            "- Item two",
            "",
            "| Col A | Col B |",
            "| --- | --- |",
            "| Val 1 | Val 2 |",
            "",
            "> Quoted line",
            "",
            "---",
            "",
            "```csharp",
            "var x = 1;",
            "```",
            "",
            "<div data-kf-line=\"javascript:1\" onclick=\"evil()\">raw</div>",
            "<script>alert(1)</script>");

        var standardHtml = renderer.RenderToSafeHtml(markdown);
        Assert.DoesNotContain("data-kf-line", standardHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", standardHtml, StringComparison.OrdinalIgnoreCase);

        var previewHtml = renderer.RenderToSafeHtmlWithSourceLines(markdown);
        Assert.Contains("<h1", previewHtml, StringComparison.Ordinal);
        Assert.Contains("data-kf-line=\"1\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("data-kf-line=\"3\" data-kf-line-end=\"4\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<li data-kf-line=\"6\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<li data-kf-line=\"7\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<tr data-kf-line=\"9\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<tr data-kf-line=\"11\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<blockquote data-kf-line=\"13\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<hr data-kf-line=\"15\"", previewHtml, StringComparison.Ordinal);
        Assert.Contains("<pre><code data-kf-line=\"17\" data-kf-line-end=\"19\"", previewHtml, StringComparison.Ordinal);

        Assert.DoesNotContain("javascript:1", previewHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=", previewHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", previewHtml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProjectDocuments_Hierarchy_FoldersSubfoldersSubpages_CycleGuard_AndSubtreeDelete()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        int otherProjectId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Wiki Tree Project", Description = "Tree test" };
            var otherProject = new Project { Name = "Other Project", Description = "Isolation test" };
            db.Projects.AddRange(project, otherProject);
            await db.SaveChangesAsync();
            projectId = project.Id;
            otherProjectId = otherProject.Id;
        }

        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-KanbanFlow-Actor", "Alex Rivera");

        // Create root folder -> nested sub-folder -> page inside sub-folder -> sub-page under that page.
        using var rootResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "Architecture", isFolder = true, category = "Architecture" });
        Assert.Equal(HttpStatusCode.Created, rootResp.StatusCode);
        var rootFolder = await rootResp.Content.ReadFromJsonAsync<JsonElement>();
        var rootFolderId = rootFolder.GetProperty("id").GetInt32();
        Assert.True(rootFolder.GetProperty("isFolder").GetBoolean());
        Assert.Equal(JsonValueKind.Null, rootFolder.GetProperty("parentDocumentId").ValueKind);

        using var subFolderResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "Environments", isFolder = true, parentDocumentId = rootFolderId });
        Assert.Equal(HttpStatusCode.Created, subFolderResp.StatusCode);
        var subFolder = await subFolderResp.Content.ReadFromJsonAsync<JsonElement>();
        var subFolderId = subFolder.GetProperty("id").GetInt32();
        Assert.True(subFolder.GetProperty("isFolder").GetBoolean());
        Assert.Equal(rootFolderId, subFolder.GetProperty("parentDocumentId").GetInt32());

        using var pageResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "Production Servers", isFolder = false, parentDocumentId = subFolderId, content = "# Prod" });
        Assert.Equal(HttpStatusCode.Created, pageResp.StatusCode);
        var page = await pageResp.Content.ReadFromJsonAsync<JsonElement>();
        var pageId = page.GetProperty("id").GetInt32();
        Assert.False(page.GetProperty("isFolder").GetBoolean());
        Assert.Equal(subFolderId, page.GetProperty("parentDocumentId").GetInt32());

        using var subPageResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "DNS Cutover Notes", isFolder = false, parentDocumentId = pageId, content = "# DNS" });
        Assert.Equal(HttpStatusCode.Created, subPageResp.StatusCode);
        var subPage = await subPageResp.Content.ReadFromJsonAsync<JsonElement>();
        var subPageId = subPage.GetProperty("id").GetInt32();
        Assert.Equal(pageId, subPage.GetProperty("parentDocumentId").GetInt32());

        // Cross-project / missing parentDocumentId rejected with 422.
        using var otherProjDocResp = await client.PostAsJsonAsync($"/api/projects/{otherProjectId}/docs",
            new { title = "Foreign Doc", isFolder = true });
        Assert.Equal(HttpStatusCode.Created, otherProjDocResp.StatusCode);
        var foreignId = (await otherProjDocResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        using var crossProjectReject = await client.PostAsJsonAsync($"/api/projects/{projectId}/docs",
            new { title = "Bad Parent", parentDocumentId = foreignId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, crossProjectReject.StatusCode);

        // Self-parent and descendant-parent cycles rejected with 422.
        using var selfCycle = await client.PutAsJsonAsync($"/api/projects/{projectId}/docs/{rootFolderId}",
            new { parentDocumentId = rootFolderId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, selfCycle.StatusCode);

        using var descendantCycle = await client.PutAsJsonAsync($"/api/projects/{projectId}/docs/{rootFolderId}",
            new { parentDocumentId = subPageId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, descendantCycle.StatusCode);

        // Move sub-page to root via clearParent = true, then back under rootFolder.
        using var clearParentResp = await client.PutAsJsonAsync($"/api/projects/{projectId}/docs/{subPageId}",
            new { clearParent = true });
        Assert.Equal(HttpStatusCode.OK, clearParentResp.StatusCode);
        var movedRoot = await clearParentResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, movedRoot.GetProperty("parentDocumentId").ValueKind);

        using var reparentResp = await client.PutAsJsonAsync($"/api/projects/{projectId}/docs/{subPageId}",
            new { parentDocumentId = rootFolderId });
        Assert.Equal(HttpStatusCode.OK, reparentResp.StatusCode);

        // Deleting rootFolder deletes the whole 4-node subtree leaf-first cleanly.
        using var deleteSubtree = await client.DeleteAsync($"/api/projects/{projectId}/docs/{rootFolderId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteSubtree.StatusCode);

        var remaining = await client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{projectId}/docs");
        Assert.NotNull(remaining);
        Assert.Empty(remaining);

        // Mirror hierarchy, cycle guard, clearParent, and subtree delete through MCP tools.
        var mcpFolder = await KanbanMcpTools.CreateProjectDoc(
            factory, projectId, title: "MCP Root", isFolder: true, actor: "Alex Rivera");
        var mcpSubfolder = await KanbanMcpTools.CreateProjectDoc(
            factory, projectId, title: "MCP Child Folder", parentDocumentId: mcpFolder.Id, isFolder: true, actor: "Alex Rivera");
        var mcpPage = await KanbanMcpTools.CreateProjectDoc(
            factory, projectId, title: "MCP Child Page", content: "Details", parentDocumentId: mcpSubfolder.Id, actor: "Alex Rivera");

        Assert.True(mcpFolder.IsFolder);
        Assert.Equal(mcpFolder.Id, mcpSubfolder.ParentDocumentId);
        Assert.Equal(mcpSubfolder.Id, mcpPage.ParentDocumentId);

        await Assert.ThrowsAsync<McpException>(() => KanbanMcpTools.UpdateProjectDoc(
            factory, projectId, mcpFolder.Id, parentDocumentId: mcpPage.Id, actor: "Alex Rivera"));

        var movedMcpPage = await KanbanMcpTools.UpdateProjectDoc(
            factory, projectId, mcpPage.Id, clearParent: true, actor: "Alex Rivera");
        Assert.Null(movedMcpPage.ParentDocumentId);

        var reAttached = await KanbanMcpTools.UpdateProjectDoc(
            factory, projectId, mcpPage.Id, parentDocumentId: mcpSubfolder.Id, actor: "Alex Rivera");
        Assert.Equal(mcpSubfolder.Id, reAttached.ParentDocumentId);

        var deleteResult = await KanbanMcpTools.DeleteProjectDoc(factory, projectId, mcpFolder.Id, actor: "Alex Rivera");
        Assert.True(deleteResult.Deleted);
        Assert.Empty(await KanbanMcpTools.ListProjectDocs(factory, projectId));
    }

    [Fact]
    public void MarkdownRenderer_RenderToSafeHtmlForWiki_EmitsSafeHeadingIds_AndPreservesStandardContract()
    {
        var renderer = new MarkdownRenderer();
        const string markdown = """
            ## 1. Scope

            ## Window

            <p id="bad">hi</p>
            """;

        var standardHtml = renderer.RenderToSafeHtml(markdown);
        Assert.Contains("<h2>1. Scope</h2>", standardHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"", standardHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-kf-line", standardHtml, StringComparison.OrdinalIgnoreCase);

        var wikiHtml = renderer.RenderToSafeHtmlForWiki(markdown);
        Assert.Contains("<h2 id=\"1-scope\">1. Scope</h2>", wikiHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"window\"", wikiHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("id=\"bad\"", wikiHtml, StringComparison.OrdinalIgnoreCase);

        var wikiSplitHtml = renderer.RenderToSafeHtmlForWiki(markdown, includeSourceLines: true);
        Assert.Contains("<h2 id=\"1-scope\" data-kf-line=\"1\"", wikiSplitHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"window\"", wikiSplitHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("id=\"bad\"", wikiSplitHtml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProjectDocuments_LocalDocsAssetEndpoint_ServesAllowedFiles_AndBlocksTraversalAndDisallowedTypes()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "kf-wiki-assets-" + Guid.NewGuid().ToString("N"));
        var docsRoot = Path.Combine(baseDir, "root");
        var subDir = Path.Combine(docsRoot, "sub");
        Directory.CreateDirectory(subDir);

        var outsideFile = Path.Combine(baseDir, "outside.txt");
        var pngFile = Path.Combine(subDir, "sample.png");
        var htmlFile = Path.Combine(docsRoot, "map.html");
        var docxFile = Path.Combine(docsRoot, "guide.docx");
        var emlFile = Path.Combine(docsRoot, "blocked.eml");
        var cshtmlFile = Path.Combine(docsRoot, "Layout.cshtml");
        var jsonlFile = Path.Combine(docsRoot, "events.jsonl");
        var sumsFile = Path.Combine(docsRoot, "SHA256SUMS");
        var dbFile = Path.Combine(docsRoot, "secret.db");

        await File.WriteAllTextAsync(outsideFile, "outside secret");
        await File.WriteAllBytesAsync(pngFile, [0x89, 0x50, 0x4E, 0x47]);
        await File.WriteAllTextAsync(htmlFile, "<html><body>Map</body></html>");
        await File.WriteAllBytesAsync(docxFile, [0x50, 0x4B, 0x03, 0x04]);
        await File.WriteAllTextAsync(emlFile, "Subject: Blocked items\r\n");
        await File.WriteAllTextAsync(cshtmlFile, "@Model.Title");
        await File.WriteAllTextAsync(jsonlFile, "{\"line\":1}\n");
        await File.WriteAllTextAsync(sumsFile, "deadbeef  guide.docx\n");
        await File.WriteAllTextAsync(dbFile, "sqlite-secret");

        try
        {
            using var factory = new SqliteFileTestFactory();
            int projectId;
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project { Name = "Assets Wiki Project", Description = "Assets test" };
                db.Projects.Add(project);
                await db.SaveChangesAsync();
                projectId = project.Id;
            }

            await using var app = await StartMinimalApiAsync(factory);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var missingDirResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Assets Wiki Project",
                localDocsRootPath = Path.Combine(baseDir, "does-not-exist")
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missingDirResp.StatusCode);

            using var driveRootResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Assets Wiki Project",
                localDocsRootPath = Path.GetPathRoot(docsRoot)
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, driveRootResp.StatusCode);

            using var setRootResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Assets Wiki Project",
                localDocsRootPath = docsRoot
            });
            Assert.Equal(HttpStatusCode.OK, setRootResp.StatusCode);
            var updatedProj = await setRootResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(docsRoot, updatedProj.GetProperty("localDocsRootPath").GetString());

            using var pngResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/sub/sample.png");
            Assert.Equal(HttpStatusCode.OK, pngResp.StatusCode);
            Assert.Equal("image/png", pngResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("nosniff", Assert.Single(pngResp.Headers.GetValues("X-Content-Type-Options")));

            using var htmlResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/map.html");
            Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
            Assert.Equal("text/html", htmlResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("nosniff", Assert.Single(htmlResp.Headers.GetValues("X-Content-Type-Options")));
            var htmlCsp = Assert.Single(htmlResp.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("sandbox", htmlCsp, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Map", await htmlResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using var docxResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/guide.docx");
            Assert.Equal(HttpStatusCode.OK, docxResp.StatusCode);
            Assert.Equal("attachment", docxResp.Content.Headers.ContentDisposition?.DispositionType);

            using var emlResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/blocked.eml");
            Assert.Equal(HttpStatusCode.OK, emlResp.StatusCode);
            Assert.Equal("attachment", emlResp.Content.Headers.ContentDisposition?.DispositionType);

            using var cshtmlResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/Layout.cshtml");
            Assert.Equal(HttpStatusCode.OK, cshtmlResp.StatusCode);

            using var jsonlResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/events.jsonl");
            Assert.Equal(HttpStatusCode.OK, jsonlResp.StatusCode);

            using var sumsResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/SHA256SUMS");
            Assert.Equal(HttpStatusCode.OK, sumsResp.StatusCode);

            using var encodedTraversal = await client.GetAsync($"/api/projects/{projectId}/docs/assets/%2e%2e/outside.txt");
            Assert.True(encodedTraversal.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);

            using var backslashTraversal = await client.GetAsync($"/api/projects/{projectId}/docs/assets/sub%5c%2e%2e%5c%2e%2e%5coutside.txt");
            Assert.True(backslashTraversal.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);

            using var forbiddenType = await client.GetAsync($"/api/projects/{projectId}/docs/assets/secret.db");
            Assert.Equal(HttpStatusCode.NotFound, forbiddenType.StatusCode);
        }
        finally
        {
            if (Directory.Exists(baseDir))
                Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task DocsAssets_EnforcesAllowedRootsConfig_AndBlocksSymlinkOrJunctionEscape()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"kanbanflow-docs-sec-{Guid.NewGuid():N}");
        var allowedRoot = Path.Combine(baseDir, "allowed");
        var docsRoot = Path.Combine(allowedRoot, "project-docs");
        var outsideDir = Path.Combine(baseDir, "outside");
        var escapeLinkPath = Path.Combine(docsRoot, "escape-link");
        Directory.CreateDirectory(docsRoot);
        Directory.CreateDirectory(outsideDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(docsRoot, "inside.txt"), "safe doc");
            await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "secret outside");

            var linkCreated = TryCreateDirectoryLink(escapeLinkPath, outsideDir);

            using var factory = new SqliteFileTestFactory();
            int projectId;
            await using (var db = factory.CreateDbContext())
            {
                var p = new Project { Name = "Allowed Root Security" };
                db.Projects.Add(p);
                await db.SaveChangesAsync();
                projectId = p.Id;
            }

            await using var app = await StartMinimalApiAsync(
                factory,
                configOverrides: new Dictionary<string, string?>
                {
                    ["Workflow:ProjectsRoot"] = allowedRoot
                });
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var outsideResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Allowed Root Security",
                localDocsRootPath = outsideDir
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, outsideResp.StatusCode);

            using var insideRootResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Allowed Root Security",
                localDocsRootPath = docsRoot
            });
            Assert.Equal(HttpStatusCode.OK, insideRootResp.StatusCode);

            using var insideAssetResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/inside.txt");
            Assert.Equal(HttpStatusCode.OK, insideAssetResp.StatusCode);

            Assert.True(linkCreated, "Expected directory junction/symlink creation to succeed on test host.");
            using var escapeResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/escape-link/secret.txt");
            Assert.Equal(HttpStatusCode.NotFound, escapeResp.StatusCode);
        }
        finally
        {
            try
            {
                if (Directory.Exists(escapeLinkPath))
                    Directory.Delete(escapeLinkPath, recursive: false);
            }
            catch
            {
                // Ignore if junction already removed.
            }
            if (Directory.Exists(baseDir))
                Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task Attachments_RejectUnsafeLinkRedirect_AndMalformedMultipartUpload()
    {
        using var factory = new SqliteFileTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-att-sec-{Guid.NewGuid():N}");
        try
        {
            int taskId;
            int badAttachmentId;
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project { Name = "Attachment Security" };
                var feature = new Feature { Name = "Phase 1", Project = project };
                var task = new TaskItem { Name = "Task 1", Feature = feature };
                db.AddRange(project, feature, task);
                await db.SaveChangesAsync();
                taskId = task.Id;

                var badLink = new TaskAttachment
                {
                    TaskItemId = taskId,
                    ExternalAttachmentId = "link:bad",
                    SourceUrl = "javascript:alert(1)",
                    FileName = "evil",
                    ContentType = TaskResourceService.LinkContentType,
                    SizeBytes = 0,
                    RelativePath = "link:bad",
                    IsInline = false,
                    CreatedAt = DateTime.UtcNow
                };
                db.TaskAttachments.Add(badLink);
                await db.SaveChangesAsync();
                badAttachmentId = badLink.Id;
            }

            await using var app = await StartMinimalApiAsync(factory, attachmentStorageRoot: storageRoot);
            using var noRedirectHandler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(noRedirectHandler) { BaseAddress = new Uri(app.Urls.Single()) };

            using var redirectResp = await client.GetAsync($"/api/attachments/{badAttachmentId}");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, redirectResp.StatusCode);

            using var malformedContent = new StringContent("not-a-valid-multipart-body", Encoding.UTF8);
            malformedContent.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=missing-boundary");
            using var malformedResp = await client.PostAsync($"/api/tasks/{taskId}/attachments", malformedContent);
            Assert.Equal(HttpStatusCode.BadRequest, malformedResp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedDocsAssets_UploadListServeDelete_AndProjectDeleteCleanup_WorkWithoutLocalRoot()
    {
        using var factory = new SqliteFileTestFactory();
        var baseDir = Path.Combine(Path.GetTempPath(), $"kanbanflow-managed-docs-{Guid.NewGuid():N}");
        var storageRoot = Path.Combine(baseDir, "storage");
        var localFallbackRoot = Path.Combine(baseDir, "local-fallback");
        Directory.CreateDirectory(localFallbackRoot);

        try
        {
            int projectId;
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project { Name = "Remote Docs Project", LocalDocsRootPath = null };
                db.Projects.Add(project);
                await db.SaveChangesAsync();
                projectId = project.Id;
            }

            await using var app = await StartMinimalApiAsync(factory, attachmentStorageRoot: storageRoot);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            // Empty list before any uploads
            using (var initialListResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets"))
            {
                Assert.Equal(HttpStatusCode.OK, initialListResp.StatusCode);
                var listJson = await initialListResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(projectId, listJson.GetProperty("projectId").GetInt32());
                Assert.Equal(0, listJson.GetProperty("items").GetArrayLength());
            }

            // POST multipart upload with nested relativePath works even when LocalDocsRootPath == null
            var htmlBytes = "<html><body><h1>Network Diagram</h1></body></html>"u8.ToArray();
            using (var form = new MultipartFormDataContent())
            {
                var fileContent = new ByteArrayContent(htmlBytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("text/html");
                form.Add(fileContent, "file", "diagram.html");
                form.Add(new StringContent("Documentation/architecture/diagram.html"), "relativePath");
                form.Add(new StringContent("Joel Fuller"), "actor");

                using var postResp = await client.PostAsync($"/api/projects/{projectId}/docs/assets", form);
                Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
                var createdJson = await postResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("Documentation/architecture/diagram.html", createdJson.GetProperty("relativePath").GetString());
                Assert.Equal(htmlBytes.Length, createdJson.GetProperty("sizeBytes").GetInt64());
                Assert.Equal($"/api/projects/{projectId}/docs/assets/Documentation/architecture/diagram.html", createdJson.GetProperty("url").GetString());
            }

            // PUT raw body upload at fixed relative path + downloadOnly extension (.svg)
            var svgBytes = "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray();
            using (var rawBody = new ByteArrayContent(svgBytes))
            {
                rawBody.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
                using var putResp = await client.PutAsync($"/api/projects/{projectId}/docs/assets/diagrams/map.svg", rawBody);
                Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
            }

            // Verify GET serves HTML with sandbox CSP header and SVG as attachment download
            using (var getHtmlResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/Documentation/architecture/diagram.html"))
            {
                Assert.Equal(HttpStatusCode.OK, getHtmlResp.StatusCode);
                Assert.Equal("nosniff", getHtmlResp.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.Contains("sandbox", getHtmlResp.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(htmlBytes, await getHtmlResp.Content.ReadAsByteArrayAsync());
            }
            using (var getSvgResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets/diagrams/map.svg"))
            {
                Assert.Equal(HttpStatusCode.OK, getSvgResp.StatusCode);
                Assert.NotNull(getSvgResp.Content.Headers.ContentDisposition);
                Assert.Equal("attachment", getSvgResp.Content.Headers.ContentDisposition!.DispositionType);
            }

            // Managed storage takes precedence over LocalDocsRootPath if both exist
            await File.WriteAllTextAsync(Path.Combine(localFallbackRoot, "override.txt"), "local-fallback-version");
            using (var setRoot = await client.PutAsJsonAsync($"/api/projects/{projectId}", new { name = "Remote Docs Project", localDocsRootPath = localFallbackRoot }))
            {
                Assert.Equal(HttpStatusCode.OK, setRoot.StatusCode);
            }
            using (var putManaged = await client.PutAsync(
                $"/api/projects/{projectId}/docs/assets/override.txt",
                new ByteArrayContent("managed-version"u8.ToArray())))
            {
                Assert.Equal(HttpStatusCode.OK, putManaged.StatusCode);
            }
            using (var servedOverride = await client.GetAsync($"/api/projects/{projectId}/docs/assets/override.txt"))
            {
                Assert.Equal(HttpStatusCode.OK, servedOverride.StatusCode);
                Assert.Equal("managed-version", await servedOverride.Content.ReadAsStringAsync());
            }

            // Reject disallowed extension (.exe), empty upload, and traversal paths
            using (var exeForm = new MultipartFormDataContent())
            {
                exeForm.Add(new ByteArrayContent("MZ"u8.ToArray()), "file", "bad.exe");
                using var exeResp = await client.PostAsync($"/api/projects/{projectId}/docs/assets", exeForm);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, exeResp.StatusCode);
            }
            using (var emptyForm = new MultipartFormDataContent())
            {
                emptyForm.Add(new ByteArrayContent([]), "file", "empty.txt");
                using var emptyResp = await client.PostAsync($"/api/projects/{projectId}/docs/assets", emptyForm);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, emptyResp.StatusCode);
            }
            using (var traversalPut = await client.PutAsync(
                $"/api/projects/{projectId}/docs/assets/%2e%2e/escape.txt",
                new ByteArrayContent("bad"u8.ToArray())))
            {
                Assert.True(traversalPut.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
            }

            // Reject > 25 MB upload in ProjectDocAssetStorage cleanly
            var storage = new ProjectDocAssetStorage(storageRoot);
            await using (var oversized = new MemoryStream(new byte[ProjectDocAssetStorage.MaxUploadBytes + 1]))
            {
                await Assert.ThrowsAsync<ValidationException>(() =>
                    storage.SaveAsync(projectId, "too-large.bin.txt", oversized));
            }

            // List returns all 3 managed assets in alphabetical order
            using (var listResp = await client.GetAsync($"/api/projects/{projectId}/docs/assets"))
            {
                Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
                var items = (await listResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items");
                Assert.Equal(3, items.GetArrayLength());
            }

            // Delete removes file + empty subdirectory, and second delete returns 404
            using (var delResp = await client.DeleteAsync($"/api/projects/{projectId}/docs/assets/diagrams/map.svg"))
            {
                Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
            }
            Assert.False(Directory.Exists(Path.Combine(storage.GetProjectDocsRoot(projectId), "diagrams")));
            using (var delAgain = await client.DeleteAsync($"/api/projects/{projectId}/docs/assets/diagrams/map.svg"))
            {
                Assert.Equal(HttpStatusCode.NotFound, delAgain.StatusCode);
            }

            // Deleting the project deletes the entire managed project directory
            var managedProjDir = storage.GetProjectDirectory(projectId);
            Assert.True(Directory.Exists(managedProjDir));
            using (var delProj = await client.DeleteAsync($"/api/projects/{projectId}"))
            {
                Assert.Equal(HttpStatusCode.NoContent, delProj.StatusCode);
            }
            Assert.False(Directory.Exists(managedProjDir));
        }
        finally
        {
            if (Directory.Exists(baseDir))
                Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task TaskAttachments_SupportIsInlineOnUpload_AndPatchMetadata()
    {
        using var factory = new SqliteFileTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-att-inline-{Guid.NewGuid():N}");
        try
        {
            int taskId;
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project { Name = "Inline Attachments Project" };
                var feature = new Feature { Name = "Phase 1", Project = project };
                var task = new TaskItem { Name = "Task 1", Feature = feature };
                db.AddRange(project, feature, task);
                await db.SaveChangesAsync();
                taskId = task.Id;
            }

            await using var app = await StartMinimalApiAsync(factory, attachmentStorageRoot: storageRoot);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            int inlineId;
            using (var form = new MultipartFormDataContent())
            {
                var img = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
                img.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
                form.Add(img, "file", "screenshot.png");
                form.Add(new StringContent("true"), "isInline");
                form.Add(new StringContent("Inline diagram"), "comment");
                form.Add(new StringContent("Joel Fuller"), "actor");

                using var postResp = await client.PostAsync($"/api/tasks/{taskId}/attachments", form);
                Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
                var json = await postResp.Content.ReadFromJsonAsync<JsonElement>();
                inlineId = json.GetProperty("id").GetInt32();
                Assert.True(json.GetProperty("isInline").GetBoolean());
                Assert.Equal("Inline diagram", json.GetProperty("comment").GetString());
            }

            // Invalid isInline rejected with 422
            using (var badForm = new MultipartFormDataContent())
            {
                badForm.Add(new ByteArrayContent([1, 2, 3]), "file", "other.png");
                badForm.Add(new StringContent("not-a-bool"), "isInline");
                using var badResp = await client.PostAsync($"/api/tasks/{taskId}/attachments", badForm);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badResp.StatusCode);
            }

            // PATCH toggles isInline to false and updates/clears comment
            using (var patchResp = await client.PatchAsJsonAsync($"/api/attachments/{inlineId}", new
            {
                isInline = false,
                comment = "Moved to attachment list",
                actor = "Joel Fuller"
            }))
            {
                Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
                var patched = await patchResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(patched.GetProperty("isInline").GetBoolean());
                Assert.Equal("Moved to attachment list", patched.GetProperty("comment").GetString());
            }

            using (var missingPatch = await client.PatchAsJsonAsync("/api/attachments/999999", new { isInline = true }))
            {
                Assert.Equal(HttpStatusCode.NotFound, missingPatch.StatusCode);
            }
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(5000);
            return proc is { ExitCode: 0 };
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static T GetProp<T>(object target, string name) =>
        (T)target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static object? InvokeMethod(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static async Task<WebApplication> StartMinimalApiAsync(
        SqliteFileTestFactory factory,
        IDictionary<string, string?>? configOverrides = null,
        string? attachmentStorageRoot = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        var mergedConfig = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Workflow:ProjectsRoot"] = string.Empty,
            ["KANBANFLOW_ALLOWED_DOCS_ROOTS"] = string.Empty
        };
        if (configOverrides is not null)
        {
            foreach (var (key, value) in configOverrides)
                mergedConfig[key] = value;
        }
        builder.Configuration.AddInMemoryCollection(mergedConfig);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        if (attachmentStorageRoot is not null)
        {
            builder.Services.AddSingleton(new TaskAttachmentStorage(attachmentStorageRoot));
            builder.Services.AddSingleton(new ProjectDocAssetStorage(attachmentStorageRoot));
            builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        }
        builder.Services.AddSingleton<KanbanFlow.Services.Exports.SystemMapLoader>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        var app = builder.Build();
        app.MapApiEndpoints();
        await app.StartAsync();
        return app;
    }
}
