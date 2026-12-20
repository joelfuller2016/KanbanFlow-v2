using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class ProjectPlanExportTests
{
    private sealed class TempMapFixture : IDisposable
    {
        public string RootPath { get; }
        public string MapFilePath { get; }

        public TempMapFixture()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"kanbanflow-map-test-{Guid.NewGuid():N}");
            var dataDir = Path.Combine(RootPath, "interactive-system-map", "data");
            Directory.CreateDirectory(dataDir);
            MapFilePath = Path.Combine(dataDir, "sample-map-data.js");
            File.WriteAllText(MapFilePath, BuildSyntheticMapScript());
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootPath))
                    Directory.Delete(RootPath, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup races on Windows file handles.
            }
        }

        private static string BuildSyntheticMapScript()
        {
            return """
                window.SYSTEM_MAP_DATA = {
                  "statusMeta": {
                    "Live": { "bg": "#10b98122", "fg": "#10b981" },
                    "Planned": { "bg": "#94a3b822", "fg": "#94a3b8" },
                    "Sandbox VM": { "bg": "#0ea5e922", "fg": "#0ea5e9" }
                  },
                  "edgeStyle": {
                    "deploy": { "color": "#2563eb", "dash": "", "label": "Repo / Deploy" },
                    "planned": { "color": "#64748b", "dash": "5,5", "label": "Planned Path" }
                  },
                  "nodeW": 244,
                  "nodeH": 66,
                  "views": {
                    "envsql": {
                      "id": "envsql",
                      "edgeFlow": "layered",
                      "showEdgeLabels": true,
                      "worldW": 1100,
                      "worldH": 620,
                      "zones": [
                        {
                          "id": "zone-dev",
                          "x": 20, "y": 20, "w": 500, "h": 260,
                          "accent": "#059669",
                          "title": "DEV TIER (BUILT)",
                          "sub": "webapp-dev · 10.0.1.10",
                          "executiveTitle": "Development Tier (Built)",
                          "executiveSub": "Active cloud workspace"
                        },
                        {
                          "id": "zone-prod",
                          "x": 560, "y": 20, "w": 500, "h": 260,
                          "accent": "#2563eb",
                          "title": "PROD TIER (PLANNED)",
                          "sub": "webapp-prod · 10.0.2.10",
                          "executiveTitle": "Production Tier (Planned)",
                          "executiveSub": "Dedicated live hosting"
                        }
                      ],
                      "highlights": [
                        {
                          "id": "hl-new",
                          "x": 552, "y": 14, "w": 516, "h": 274,
                          "color": "#ea580c",
                          "fillOpacity": 0.06,
                          "label": "YET TO BE BUILT — Prod Host",
                          "executiveLabel": "YET TO BE BUILT — Production Hosting"
                        }
                      ],
                      "nodes": [
                        {
                          "id": "env-dev-web",
                          "zone": "zone-dev",
                          "x": 40, "y": 80,
                          "title": "webapp-app-dev",
                          "sub": "kv-app-test · 10.0.1.50",
                          "type": "Web App",
                          "status": "Live",
                          "summary": "Runs the development application against kv-app-test and 10.0.1.50.",
                          "executiveTitle": "Development Website",
                          "executiveSub": "Active test environment",
                          "executiveRole": "Web Hosting — Development",
                          "executiveSummary": "Runs the development website so teams can verify updates safely."
                        },
                        {
                          "id": "env-dev-aux",
                          "zone": "zone-dev",
                          "x": 40, "y": 175,
                          "title": "sandbox-vm-host",
                          "sub": "Auxiliary VM",
                          "type": "VM",
                          "status": "Sandbox VM",
                          "summary": "Auxiliary VM outside normal release flow.",
                          "executiveTitle": "Separate Workspace",
                          "executiveSub": "Outside release path",
                          "executiveRole": "Auxiliary Cloud Workspace",
                          "executiveSummary": "Separate cloud workspace used outside normal release promotion."
                        },
                        {
                          "id": "env-prod-web",
                          "zone": "zone-prod",
                          "x": 580, "y": 80,
                          "title": "webapp-app-prod",
                          "sub": "Dedicated HA Slot",
                          "type": "Web App",
                          "status": "Planned",
                          "summary": "Target high-availability production slot backed by kv-app-prod.",
                          "executiveTitle": "Live Public Website",
                          "executiveSub": "Warm-up preview slot",
                          "executiveRole": "Web Hosting — Production",
                          "executiveSummary": "Dedicated live hosting with warm-up verification slots before cutover."
                        }
                      ],
                      "edges": [
                        { "from": "env-dev-web", "to": "env-prod-web", "type": "planned", "label": "Promote" }
                      ]
                    },
                    "dbmigration": {
                      "id": "dbmigration",
                      "edgeFlow": "layered",
                      "showEdgeLabels": true,
                      "worldW": 1100,
                      "worldH": 480,
                      "zones": [
                        {
                          "id": "mig-dev",
                          "x": 20, "y": 20, "w": 500, "h": 220,
                          "accent": "#059669",
                          "title": "DEV SOURCE",
                          "sub": "PackagingMode=Source",
                          "executiveTitle": "Development Source",
                          "executiveSub": "Where updates begin"
                        },
                        {
                          "id": "mig-prod",
                          "x": 560, "y": 20, "w": 500, "h": 220,
                          "accent": "#2563eb",
                          "title": "PROD TARGET",
                          "sub": "PackagingMode=Target",
                          "executiveTitle": "Live Production Target",
                          "executiveSub": "Locked live tier"
                        }
                      ],
                      "highlights": [
                        {
                          "id": "hl-target",
                          "x": 552, "y": 14, "w": 516, "h": 234,
                          "color": "#2563eb",
                          "fillOpacity": 0.05,
                          "label": "TARGET MODE (Locked)",
                          "executiveLabel": "TARGET MODE — Locked Configuration"
                        }
                      ],
                      "nodes": [
                        {
                          "id": "mig-src-db",
                          "zone": "mig-dev",
                          "x": 40, "y": 80,
                          "title": "db-cms-dev",
                          "sub": "Partition=0",
                          "type": "SQL DB",
                          "status": "Live",
                          "summary": "Primary development CMS database (Partition=0).",
                          "executiveTitle": "Dev Content Database",
                          "executiveSub": "Authoring dataset",
                          "executiveRole": "Content Database — Development",
                          "executiveSummary": "Stores website pages and layouts during early development."
                        },
                        {
                          "id": "mig-tgt-db",
                          "zone": "mig-prod",
                          "x": 580, "y": 80,
                          "title": "db-cms-prod",
                          "sub": "Partition=1",
                          "type": "SQL DB",
                          "status": "Planned",
                          "summary": "Production database updated via one-way Data-Only sync.",
                          "executiveTitle": "Live Content Database",
                          "executiveSub": "One-way published data",
                          "executiveRole": "Content Database — Production",
                          "executiveSummary": "Receives verified content strictly in one forward direction."
                        }
                      ],
                      "edges": [
                        { "from": "mig-src-db", "to": "mig-tgt-db", "type": "deploy", "label": "Forward Sync" }
                      ]
                    }
                  }
                };
                """;
        }
    }

    [Fact]
    public async Task SystemMapLoader_And_SvgRenderer_ProduceValidXmlAndCompleteLegends()
    {
        using var fixture = new TempMapFixture();

        var loader = new SystemMapLoader();
        var avail = await loader.InspectAvailabilityAsync(fixture.RootPath);
        Assert.True(avail.Available);
        Assert.Equal(fixture.MapFilePath, avail.ResolvedPath);
        Assert.Equal(3, avail.MainDiagramNodes);
        Assert.Equal(2, avail.DbMigrationNodes);

        var missing = await loader.InspectAvailabilityAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.False(missing.Available);
        Assert.Null(missing.ResolvedPath);

        var data = await loader.LoadAsync(fixture.MapFilePath);

        var mainDiagram = SystemMapSvgRenderer.RenderView(data, "envsql", "Main Diagram", "Architecture", executiveMode: true);
        Assert.NotNull(mainDiagram);
        Assert.Equal(3, mainDiagram!.NodeCount);
        Assert.Equal(3, mainDiagram.LegendZones.Sum(z => z.Entries.Count));
        var mainXml = XDocument.Parse(mainDiagram.SvgMarkup);
        Assert.Equal("svg", mainXml.Root?.Name.LocalName);
        Assert.Contains("YET TO BE BUILT", mainDiagram.SvgMarkup, StringComparison.Ordinal);
        Assert.Contains("Separate Cloud", mainDiagram.SvgMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain("kv-app-test", mainDiagram.LegendZones.SelectMany(z => z.Entries).Select(e => e.Summary).Aggregate((a, b) => a + b), StringComparison.Ordinal);

        var migDiagram = SystemMapSvgRenderer.RenderView(data, "dbmigration", "DB Migration", "Tracks", executiveMode: true);
        Assert.NotNull(migDiagram);
        Assert.Equal(2, migDiagram!.NodeCount);
        Assert.Equal(2, migDiagram.LegendZones.Sum(z => z.Entries.Count));
        var migXml = XDocument.Parse(migDiagram.SvgMarkup);
        Assert.Equal("svg", migXml.Root?.Name.LocalName);
        Assert.Contains("TARGET MODE", migDiagram.SvgMarkup, StringComparison.Ordinal);

        var fullTechMig = SystemMapSvgRenderer.RenderView(data, "dbmigration", "DB Migration", "Tracks", executiveMode: false);
        Assert.NotNull(fullTechMig);
        Assert.Contains(fullTechMig!.LegendZones.SelectMany(z => z.Entries), e => !string.IsNullOrWhiteSpace(e.TechnicalSummary));

        Assert.Equal([1, 2, 3], mainDiagram.LegendZones.SelectMany(z => z.Entries).Select(e => e.Number));
        Assert.Equal([1, 2], migDiagram.LegendZones.SelectMany(z => z.Entries).Select(e => e.Number));
    }

    [Fact]
    public void ReportDescriptionParser_SplitsOverviewAndTechnicalSectionsCleanly()
    {
        var structured = """
            ### Overview
            Plain business explanation for leadership.

            ### Technical Details & Workflow
            - Run `dotnet publish` against `10.0.1.50`.
            """;
        var parsed = ReportDescriptionParser.Split(structured);
        Assert.Equal("Plain business explanation for leadership.", parsed.OverviewMarkdown);
        Assert.Contains("dotnet publish", parsed.TechnicalDetailsMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("### Technical Details & Workflow", parsed.TechnicalDetailsMarkdown, StringComparison.Ordinal);

        var legacy = """
            - **Summary Metadata**
              - **Environment:** QA
            - **Why This Step Matters**
              - Keeps the site online during `10.0.1.50` rollout.
            - **Target Servers**
              - Server A
            """;
        var parsedLegacy = ReportDescriptionParser.Split(legacy);
        Assert.Contains("Keeps the site online during 10.0.1.50 rollout.", parsedLegacy.OverviewMarkdown, StringComparison.Ordinal);
        Assert.Contains("Summary Metadata", parsedLegacy.TechnicalDetailsMarkdown, StringComparison.Ordinal);

        var plainOnly = ReportDescriptionParser.Split("Short human summary without sections.");
        Assert.Equal("Short human summary without sections.", plainOnly.OverviewMarkdown);
        Assert.Null(plainOnly.TechnicalDetailsMarkdown);
    }

    [Fact]
    public async Task ReportBuilder_RespectsOptions_Ordering_And_Sanitization()
    {
        using var fixture = new TempMapFixture();
        var project = new Project
        {
            Id = 9,
            Name = "Modernization <script>alert(1)</script>",
            Description = "Zero-disruption plan",
            Goals = "- Zero Dev impact\n- Launch cleanly"
        };
        var f1 = new Feature { Id = 1, ProjectId = 9, Name = "Phase 1", Description = "Foundation", SortOrder = 1 };
        var t1 = new TaskItem
        {
            Id = 10,
            FeatureId = 1,
            Feature = f1,
            Name = "T-01: First task",
            Description = """
                ### Overview
                Plain-English business reason for step one.

                ### Technical Details & Workflow
                Detailed tech note **bold** with secret flag `SlotSetting=True`.
                """,
            Status = WorkStatus.Done,
            Priority = TaskPriority.High,
            Assignee = "Engineering Lead",
            SortOrder = 2,
            CompletionOrder = 1
        };
        var t2 = new TaskItem
        {
            Id = 11,
            FeatureId = 1,
            Feature = f1,
            Name = "T-02: Blocked task",
            Description = """
                ### Overview
                Plain-English summary for step two.

                ### Technical Details & Workflow
                Depends on T-01 technical command.
                """,
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Critical,
            Assignee = "Platform Team",
            SortOrder = 1,
            CompletionOrder = 2
        };
        t2.Subtasks.Add(new Subtask { Id = 100, TaskItemId = 11, Text = "Run check", Completed = false, SortOrder = 1 });
        t2.AcceptanceCriteria.Add(new AcceptanceCriterion { Id = 200, TaskItemId = 11, Text = "Returns HTTP 200", Completed = false, SortOrder = 1 });
        t2.Dependencies.Add(new TaskDependency { TaskItemId = 11, DependsOnTaskItemId = 10, DependsOnTaskItem = t1 });
        f1.Tasks.Add(t2);
        f1.Tasks.Add(t1);
        project.Features.Add(f1);

        var mapData = await new SystemMapLoader().LoadAsync(fixture.MapFilePath);
        var builder = new ProjectPlanReportBuilder(new MarkdownRenderer());

        // Executive mode in Completion Order with Maps + Legends (NO progress bars, NO technical details)
        var execHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            OrderMode = "completion",
            IncludeSystemMapping = true,
            IncludeMainDiagram = true,
            IncludeDbMigrationDiagram = true,
            IncludeDiagramLegends = true,
            Audience = "Leadership <img src=x onerror=alert(1)>"
        }, mapData);

        Assert.DoesNotContain("<script>alert(1)</script>", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("kpi-bar", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("mini-bar", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<progress", execHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("50%", execHtml, StringComparison.Ordinal);
        Assert.Contains("1. Executive Summary", execHtml, StringComparison.Ordinal);
        Assert.Contains("2. Project Plan by Phase", execHtml, StringComparison.Ordinal);
        Assert.Contains("3A. System Overview: Website Environments &amp; Databases", execHtml, StringComparison.Ordinal);
        Assert.Contains("3B. Content, Code &amp; Data Migration Overview", execHtml, StringComparison.Ordinal);
        Assert.Contains("Plain-English business reason for step one.", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("SlotSetting=True", execHtml, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"legend-envsql-3\"", execHtml, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"legend-dbmigration-2\"", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Run check", execHtml, StringComparison.Ordinal);

        // Completion order places T-01 (id 10) before T-02 (id 11) even though T-02 SortOrder=1 < T-01 SortOrder=2
        Assert.True(
            execHtml.IndexOf("report-task-row-10", StringComparison.Ordinal) <
            execHtml.IndexOf("report-task-row-11", StringComparison.Ordinal));

        // Full detail in Board Order without Maps: Plain overview appears BEFORE technical details
        var fullBoardHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            OrderMode = "board",
            DetailLevel = "full",
            IncludePlainSummaries = true,
            IncludeDescriptions = true,
            IncludeSubtasks = true,
            IncludeAcceptanceCriteria = true,
            IncludeSystemMapping = false
        }, mapData);

        Assert.Contains("Plain-English business reason for step one.", fullBoardHtml, StringComparison.Ordinal);
        Assert.Contains("Detailed tech note", fullBoardHtml, StringComparison.Ordinal);
        Assert.Contains("SlotSetting=True", fullBoardHtml, StringComparison.Ordinal);
        Assert.True(
            fullBoardHtml.IndexOf("Plain-English business reason for step one.", StringComparison.Ordinal) <
            fullBoardHtml.IndexOf("Detailed tech note", StringComparison.Ordinal));
        Assert.Contains("Run check", fullBoardHtml, StringComparison.Ordinal);
        Assert.Contains("Returns HTTP 200", fullBoardHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"report-diagram-envsql\"", fullBoardHtml, StringComparison.Ordinal);
        Assert.True(
            fullBoardHtml.IndexOf("report-task-row-11", StringComparison.Ordinal) <
            fullBoardHtml.IndexOf("report-task-row-10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProjectPlanExportService_LoadsSqliteProjectAndBuildsReport()
    {
        using var factory = new SqliteTestFactory();
        int projectId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project
            {
                Name = "Export Service Test",
                Description = "Verify full SQLite graph load",
                Goals = "- Ship safely"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;

            var feature = new Feature { ProjectId = projectId, Name = "Phase 1", SortOrder = 1 };
            db.Features.Add(feature);
            await db.SaveChangesAsync();

            db.Tasks.Add(new TaskItem
            {
                FeatureId = feature.Id,
                Name = "Task Alpha",
                Status = WorkStatus.InProgress,
                Priority = TaskPriority.High,
                SortOrder = 1,
                CompletionOrder = 1
            });
            await db.SaveChangesAsync();
        }

        var stubPdf = new StubPdfRenderer();
        var svc = new ProjectPlanExportService(
            factory,
            new SystemMapLoader(),
            new ProjectPlanReportBuilder(new MarkdownRenderer()),
            stubPdf);

        Assert.Null(await svc.GetCapabilitiesAsync(99999));
        Assert.Null(await svc.ExportAsync(99999, new ProjectPlanExportOptions(), generatePdf: false));

        var caps = await svc.GetCapabilitiesAsync(projectId);
        Assert.NotNull(caps);
        Assert.False(caps!.HasSystemMap);
        Assert.True(caps.PdfAvailable);

        var htmlResult = await svc.ExportAsync(projectId, new ProjectPlanExportOptions(), generatePdf: false);
        Assert.NotNull(htmlResult);
        Assert.Contains("Task Alpha", htmlResult!.HtmlContent, StringComparison.Ordinal);
        Assert.Null(htmlResult.PdfBytes);

        var pdfResult = await svc.ExportAsync(projectId, new ProjectPlanExportOptions(), generatePdf: true);
        Assert.NotNull(pdfResult?.PdfBytes);
        Assert.True(stubPdf.CalledWithPrintMode);
    }

    [Fact]
    public async Task SystemMapLoader_And_ExportService_LoadFromManagedDocAssets_WhenLocalDocsRootIsNull()
    {
        using var factory = new SqliteTestFactory();
        using var fixture = new TempMapFixture();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-export-managed-{Guid.NewGuid():N}");
        var storage = new ProjectDocAssetStorage(storageRoot);
        int projectId;

        try
        {
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project
                {
                    Name = "Managed Map Export Test",
                    Description = "No LocalDocsRootPath configured",
                    LocalDocsRootPath = null
                };
                db.Projects.Add(project);
                await db.SaveChangesAsync();
                projectId = project.Id;

                var feature = new Feature { ProjectId = projectId, Name = "Phase 1", SortOrder = 1 };
                db.Features.Add(feature);
                await db.SaveChangesAsync();

                db.Tasks.Add(new TaskItem
                {
                    FeatureId = feature.Id,
                    Name = "Task One",
                    Status = WorkStatus.Todo,
                    Priority = TaskPriority.High,
                    SortOrder = 1
                });
                await db.SaveChangesAsync();
            }

            var svc = new ProjectPlanExportService(
                factory,
                new SystemMapLoader(storage),
                new ProjectPlanReportBuilder(new MarkdownRenderer()),
                new StubPdfRenderer());

            var beforeCaps = await svc.GetCapabilitiesAsync(projectId);
            Assert.NotNull(beforeCaps);
            Assert.False(beforeCaps!.HasSystemMap);
            Assert.Equal(0, beforeCaps.MainDiagramNodes);
            Assert.Equal(0, beforeCaps.DbMigrationNodes);

            await using (var mapStream = File.OpenRead(fixture.MapFilePath))
            {
                await storage.SaveAsync(projectId, "data/sample-map-data.js", mapStream);
            }

            var afterCaps = await svc.GetCapabilitiesAsync(projectId);
            Assert.NotNull(afterCaps);
            Assert.True(afterCaps!.HasSystemMap);
            Assert.True(afterCaps.MainDiagramNodes > 0);
            Assert.True(afterCaps.DbMigrationNodes > 0);

            var export = await svc.ExportAsync(
                projectId,
                new ProjectPlanExportOptions
                {
                    DetailLevel = "full",
                    IncludeSystemMapping = true,
                    IncludeMainDiagram = true,
                    IncludeDbMigrationDiagram = true,
                    IncludeDiagramLegends = true
                },
                generatePdf: false);
            Assert.NotNull(export);
            Assert.Contains("<svg", export!.HtmlContent, StringComparison.Ordinal);
            Assert.Contains("webapp-app-dev", export.HtmlContent, StringComparison.Ordinal);
            Assert.Contains("db-cms-dev", export.HtmlContent, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public void SystemMapSourceHelper_ValidatesUrlsSlugsAndLocalPaths()
    {
        using var fixture = new TempMapFixture();
        var allowedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KANBANFLOW_ALLOWED_DOCS_ROOTS"] = fixture.RootPath,
                ["KANBANFLOW_SYSTEM_MAP_STUDIO_URL"] = "https://systemmap.heystack.studio/"
            })
            .Build();

        // Studio URL normalization & guards
        Assert.True(SystemMapSourceHelper.TryNormalizeStudioUrl("  http://127.0.0.1:5130/  ", out var studioUrl, out var err));
        Assert.Equal("http://127.0.0.1:5130", studioUrl);
        Assert.Null(err);
        Assert.True(SystemMapSourceHelper.TryNormalizeStudioUrl("   ", out var emptyStudio, out _));
        Assert.Null(emptyStudio);
        Assert.False(SystemMapSourceHelper.TryNormalizeStudioUrl("ftp://127.0.0.1:5130", out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeStudioUrl("https://user:pass@systemmap.example.com", out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeStudioUrl("https://example.com/" + new string('a', 2048), out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeStudioUrl("http://127.0.0.1:5130\nbad", out _, out _));

        // Slug validation
        Assert.True(SystemMapSourceHelper.TryNormalizeSlug("  sbe-v2.prod_1  ", out var slug, out _));
        Assert.Equal("sbe-v2.prod_1", slug);
        Assert.True(SystemMapSourceHelper.TryNormalizeSlug("", out var emptySlug, out _));
        Assert.Null(emptySlug);
        Assert.False(SystemMapSourceHelper.TryNormalizeSlug("../secret", out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSlug("has space", out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSlug(new string('x', 121), out _, out _));

        // Custom source path / URL validation
        Assert.True(SystemMapSourceHelper.TryNormalizeSourcePath(fixture.MapFilePath, allowedConfig, out var fileSource, out _));
        Assert.Equal(Path.GetFullPath(fixture.MapFilePath), fileSource);
        Assert.True(SystemMapSourceHelper.TryNormalizeSourcePath(fixture.RootPath, allowedConfig, out var dirSource, out _));
        Assert.Equal(Path.GetFullPath(fixture.RootPath), dirSource);
        Assert.True(SystemMapSourceHelper.TryNormalizeSourcePath("https://cdn.example.com/maps/sbe-map-data.js", allowedConfig, out var remoteSource, out _));
        Assert.Equal("https://cdn.example.com/maps/sbe-map-data.js", remoteSource);

        var badTxt = Path.Combine(fixture.RootPath, "notes.txt");
        File.WriteAllText(badTxt, "hi");
        Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath(badTxt, allowedConfig, out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath("relative/path.js", allowedConfig, out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath("file:///C:/temp/sbe-map-data.js", allowedConfig, out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath("https://user:secret@cdn.example.com/sbe.js", allowedConfig, out _, out _));
        Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath(Path.GetPathRoot(fixture.RootPath), allowedConfig, out _, out _));

        var outsideDir = Path.Combine(Path.GetTempPath(), $"kanbanflow-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        try
        {
            Assert.False(SystemMapSourceHelper.TryNormalizeSourcePath(outsideDir, allowedConfig, out _, out _));
        }
        finally
        {
            if (Directory.Exists(outsideDir))
                Directory.Delete(outsideDir, recursive: true);
        }

        // Default Studio URL fallback
        Assert.Equal("http://127.0.0.1:5130", SystemMapSourceHelper.ResolveEffectiveStudioUrl("http://127.0.0.1:5130/", allowedConfig));
        Assert.Equal("https://systemmap.heystack.studio", SystemMapSourceHelper.ResolveEffectiveStudioUrl(null, allowedConfig));
    }

    [Fact]
    public async Task SystemMapLoader_LoadsStudioBundle_HydratesExtraMetadata_AndHandlesPriorityAndRedirects()
    {
        using var fixture = new TempMapFixture();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-studio-test-{Guid.NewGuid():N}");
        var storage = new ProjectDocAssetStorage(storageRoot);
        var studioBundleJson = """
            {
              "slug": "sbe",
              "title": "SBE Live",
              "nodeW": 244,
              "nodeH": 66,
              "statusMeta": { "Live": { "bg": "#10b98122", "fg": "#10b981" } },
              "edgeStyle": { "deploy": { "color": "#2563eb", "dash": "", "label": "Deploy" } },
              "views": {
                "envsql": {
                  "id": "envsql",
                  "worldW": 1000,
                  "worldH": 500,
                  "highlights": null,
                  "zones": [
                    {
                      "id": "z1",
                      "title": "STUDIO ZONE",
                      "sub": "studio",
                      "x": 10, "y": 10, "w": 420, "h": 220,
                      "accent": "#2563eb",
                      "extra": {
                        "executiveTitle": "Studio Exec Zone",
                        "executiveSub": "Hydrated from extra"
                      }
                    }
                  ],
                  "nodes": [
                    {
                      "id": "studio-node-1",
                      "zone": "z1",
                      "x": 30, "y": 50,
                      "title": "studio-webapp-prod",
                      "sub": "App Service",
                      "type": "Web App",
                      "status": "Live",
                      "summary": "Tech summary.",
                      "extra": {
                        "executiveTitle": "Production Web Portal",
                        "executiveRole": "Primary Citizen Portal",
                        "executiveSummary": "Hydrated Studio executive summary from Extra."
                      }
                    }
                  ],
                  "edges": []
                },
                "dbmigration": {
                  "id": "dbmigration",
                  "worldW": 900,
                  "worldH": 400,
                  "zones": [
                    { "id": "zm", "title": "MIGRATION", "sub": "db", "x": 10, "y": 10, "w": 360, "h": 180, "accent": "#059669" }
                  ],
                  "highlights": [],
                  "nodes": [
                    { "id": "studio-mig-1", "zone": "zm", "x": 30, "y": 50, "title": "studio-sql-mi", "sub": "SQL", "type": "SQL", "status": "Live", "summary": "DB node." }
                  ],
                  "edges": []
                }
              }
            }
            """;
        var studioListJson = """
            [
              { "slug": "zeta", "title": "Zeta System", "subtitle": "Z", "viewCount": 1, "nodeCount": 2, "revision": 1 },
              { "slug": "sbe", "title": "Alpha SBE", "subtitle": "SBE", "viewCount": 7, "nodeCount": 88, "revision": 5 }
            ]
            """;

        var studioShouldFail = false;
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://studio.test/api/systems")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(studioListJson, Encoding.UTF8, "application/json") };
            if (url == "https://studio.test/api/systems/sbe/bundle")
            {
                if (studioShouldFail)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(studioBundleJson, Encoding.UTF8, "application/json") };
            }
            if (url == "https://redirect.test/hop1")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("/hop2", UriKind.Relative);
                return r;
            }
            if (url == "https://redirect.test/hop2")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(File.ReadAllText(fixture.MapFilePath), Encoding.UTF8, "application/javascript")
                };
            }
            if (url.StartsWith("https://loop.test/hop", StringComparison.Ordinal))
            {
                var hop = int.Parse(url["https://loop.test/hop".Length..], System.Globalization.CultureInfo.InvariantCulture);
                var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                r.Headers.Location = new Uri($"https://loop.test/hop{hop + 1}", UriKind.Absolute);
                return r;
            }
            if (url == "https://redirect-file.test/bad")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                r.Headers.Location = new Uri("file:///C:/Windows/win.ini", UriKind.Absolute);
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            using var factory = new SqliteTestFactory();
            var loader = new SystemMapLoader(storage, new StubHttpClientFactory(handler));

            // 1. Discover systems sorted alphabetically
            var discovery = await loader.DiscoverStudioSystemsAsync("https://studio.test/");
            Assert.True(discovery.Available);
            Assert.Equal("https://studio.test", discovery.StudioUrl);
            Assert.Equal(["sbe", "zeta"], discovery.Systems.Select(s => s.Slug).ToArray());

            // Seed uploaded fallback asset too (priority below Studio and custom URL)
            await using (var s = File.OpenRead(fixture.MapFilePath))
            {
                await storage.SaveAsync(1, "data/uploaded-map-data.js", s);
            }

            // 2. Studio wins over upload and HydrateExecutiveMetadata extracts Extra fields
            await using (var db = factory.CreateDbContext())
            {
                var proj = new Project
                {
                    Name = "Studio Project",
                    SystemMapStudioUrl = "https://studio.test",
                    SystemMapSlug = "sbe",
                    LocalDocsRootPath = fixture.RootPath
                };
                db.Projects.Add(proj);
                await db.SaveChangesAsync();

                var feature = new Feature { ProjectId = proj.Id, Name = "Phase 1", SortOrder = 1 };
                db.Features.Add(feature);
                await db.SaveChangesAsync();
                db.Tasks.Add(new TaskItem { FeatureId = feature.Id, Name = "Task 1", SortOrder = 1 });
                await db.SaveChangesAsync();
            }

            var exportSvc = new ProjectPlanExportService(
                factory,
                loader,
                new ProjectPlanReportBuilder(new MarkdownRenderer()),
                new StubPdfRenderer());

            var caps = await exportSvc.GetCapabilitiesAsync(1);
            Assert.NotNull(caps);
            Assert.True(caps!.HasSystemMap);
            Assert.Equal("studio", caps.SystemMapSourceKind);
            Assert.Equal("System Map Studio (sbe)", caps.SystemMapSourceDisplay);
            Assert.Null(caps.SystemMapError);
            Assert.Equal(1, caps.MainDiagramNodes);
            Assert.Equal(1, caps.DbMigrationNodes);

            var execExport = await exportSvc.ExportAsync(1, new ProjectPlanExportOptions
            {
                DetailLevel = "executive",
                IncludeSystemMapping = true,
                IncludeMainDiagram = true,
                IncludeDbMigrationDiagram = true,
                IncludeDiagramLegends = true
            }, generatePdf: false);
            Assert.NotNull(execExport);
            Assert.Contains("<svg", execExport!.HtmlContent, StringComparison.Ordinal);
            Assert.Contains("Production Web Portal", execExport.HtmlContent, StringComparison.Ordinal);
            Assert.Contains("Hydrated Studio executive summary from Extra.", execExport.HtmlContent, StringComparison.Ordinal);
            Assert.Contains("Studio Exec Zone", execExport.HtmlContent, StringComparison.Ordinal);

            // 3. When Studio returns 500, gracefully falls back to uploaded asset and records DiagnosticError
            studioShouldFail = true;
            var fallbackCaps = await exportSvc.GetCapabilitiesAsync(1);
            Assert.NotNull(fallbackCaps);
            Assert.True(fallbackCaps!.HasSystemMap);
            Assert.Equal("upload", fallbackCaps.SystemMapSourceKind);
            Assert.Contains("500", fallbackCaps.SystemMapError!, StringComparison.Ordinal);
            Assert.Contains("fallback", fallbackCaps.SystemMapError!, StringComparison.OrdinalIgnoreCase);

            // 4. Custom path/URL wins when Studio is unset & handles safe redirects / rejects >3 redirects & file:// redirects
            var redirectInfo = await loader.InspectAvailabilityAsync(
                new SystemMapSourceConfig(0, null, null, "https://redirect.test/hop1", null));
            Assert.True(redirectInfo.Available);
            Assert.Equal("url", redirectInfo.SourceKind);

            var tooManyInfo = await loader.InspectAvailabilityAsync(
                new SystemMapSourceConfig(0, null, null, "https://loop.test/hop0", null));
            Assert.False(tooManyInfo.Available);
            Assert.Contains("redirect", tooManyInfo.DiagnosticError!, StringComparison.OrdinalIgnoreCase);

            var badRedirectInfo = await loader.InspectAvailabilityAsync(
                new SystemMapSourceConfig(0, null, null, "https://redirect-file.test/bad", null));
            Assert.False(badRedirectInfo.Available);
            Assert.Contains("http or https", badRedirectInfo.DiagnosticError!, StringComparison.OrdinalIgnoreCase);

            // 5. Studio failure with no fallback surfaces clear DiagnosticError and Available=false
            var noFallback = await loader.InspectAvailabilityAsync(
                new SystemMapSourceConfig(999, "https://studio.test", "sbe", null, null));
            Assert.False(noFallback.Available);
            Assert.Contains("500", noFallback.DiagnosticError!, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SystemMapLoader_RejectsHtmlWall_SurfacesMissingSlug_AndEnforcesReadTimeAllowedRoots()
    {
        using var allowedFixture = new TempMapFixture();
        using var outsideFixture = new TempMapFixture();
        var allowedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KANBANFLOW_ALLOWED_DOCS_ROOTS"] = allowedFixture.RootPath
            })
            .Build();

        const string accessHtml = "<!DOCTYPE html><html><head><title>Sign in</title><style>:root{--a:1;}</style></head><body>Cloudflare Access</body></html>";
        var handler = new StubHttpHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(accessHtml, Encoding.UTF8, "text/html")
            };
            return resp;
        });

        var loader = new SystemMapLoader(null, new StubHttpClientFactory(handler), allowedConfig);

        // 1. HTML / SSO login wall produces actionable hint during discovery and bundle fetch
        var discovery = await loader.DiscoverStudioSystemsAsync("https://systemmap.heystack.studio");
        Assert.False(discovery.Available);
        Assert.Contains("HTML page", discovery.Error!, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:5130", discovery.Error!, StringComparison.Ordinal);

        var wallBundle = await loader.InspectAvailabilityAsync(
            new SystemMapSourceConfig(0, "https://systemmap.heystack.studio", "sbe-public-website", null, null));
        Assert.False(wallBundle.Available);
        Assert.Contains("HTML page", wallBundle.DiagnosticError!, StringComparison.Ordinal);

        // 2. Studio URL set without slug explains that a System Slug is needed
        var missingSlug = await loader.InspectAvailabilityAsync(
            new SystemMapSourceConfig(0, "http://127.0.0.1:5130", null, null, null));
        Assert.False(missingSlug.Available);
        Assert.Contains("System Slug", missingSlug.DiagnosticError!, StringComparison.Ordinal);

        // 3. Read-time path resolution enforces KANBANFLOW_ALLOWED_DOCS_ROOTS
        Assert.Equal(Path.GetFullPath(allowedFixture.MapFilePath), loader.ResolveCustomLocalPath(allowedFixture.MapFilePath));
        Assert.Null(loader.ResolveCustomLocalPath(outsideFixture.MapFilePath));
        Assert.Null(loader.ResolveCustomLocalPath(outsideFixture.RootPath));
    }

    [Fact]
    public async Task ProjectSystemMapMetadata_SchemaPatcher_RestApi_AndMcp_RoundTripAndPartiallyUpdate()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    Description TEXT NULL,
                    Goals TEXT NULL,
                    Readme TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Name, CreatedAt, UpdatedAt)
                VALUES ('Legacy Project', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                """;
            cmd.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectSyncColumns(conn);
        SchemaPatcher.EnsureProjectSyncColumns(conn);
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('Projects')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                cols.Add(reader.GetString(1));
        }
        Assert.Contains("SystemMapStudioUrl", cols);
        Assert.Contains("SystemMapSlug", cols);
        Assert.Contains("SystemMapSourcePath", cols);

        using var factory = new SqliteFileTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-api-sysmap-{Guid.NewGuid():N}");
        var storage = new ProjectDocAssetStorage(storageRoot);
        var studioBundleJson = """
            {
              "nodeW": 244, "nodeH": 66,
              "statusMeta": { "Live": { "bg": "#10b98122", "fg": "#10b981" } },
              "edgeStyle": { "deploy": { "color": "#2563eb", "dash": "", "label": "Deploy" } },
              "views": {
                "envsql": {
                  "id": "envsql", "worldW": 900, "worldH": 400, "highlights": [], "edges": [],
                  "zones": [{ "id": "z1", "title": "Z", "sub": "s", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#2563eb" }],
                  "nodes": [{ "id": "n1", "zone": "z1", "x": 20, "y": 30, "title": "api-node", "sub": "sub", "type": "App", "status": "Live", "summary": "sum" }]
                },
                "dbmigration": {
                  "id": "dbmigration", "worldW": 900, "worldH": 400, "highlights": [], "edges": [],
                  "zones": [{ "id": "z2", "title": "Z2", "sub": "s2", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#059669" }],
                  "nodes": [{ "id": "n2", "zone": "z2", "x": 20, "y": 30, "title": "db-node", "sub": "sub", "type": "DB", "status": "Live", "summary": "sum" }]
                }
              }
            }
            """;
        var httpHandler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://studio.local/api/systems")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"slug":"sbe","title":"SBE","subtitle":"Map","viewCount":2,"nodeCount":2,"revision":1}]""", Encoding.UTF8, "application/json") };
            if (url == "https://studio.local/api/systems/sbe/bundle")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(studioBundleJson, Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(storage);
        builder.Services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(httpHandler));
        builder.Services.AddSingleton<SystemMapLoader>();
        builder.Services.AddSingleton<ProjectPlanReportBuilder>();
        builder.Services.AddSingleton<IHeadlessPdfRenderer, StubPdfRenderer>();
        builder.Services.AddSingleton<IMarkdownRenderer, MarkdownRenderer>();
        builder.Services.AddScoped<ProjectPlanExportService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        await using var app = builder.Build();
        app.MapApiEndpoints();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            // Validation rejects bad Studio URL, bad slug, and invalid local/file path
            using (var badUrl = await client.PostAsJsonAsync("/api/projects", new { name = "Bad1", systemMapStudioUrl = "ftp://bad.local" }))
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badUrl.StatusCode);
            using (var badSlug = await client.PostAsJsonAsync("/api/projects", new { name = "Bad2", systemMapSlug = "../bad" }))
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badSlug.StatusCode);
            using (var badPath = await client.PostAsJsonAsync("/api/projects", new { name = "Bad3", systemMapSourcePath = "file:///c:/bad.js" }))
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badPath.StatusCode);
            using (var badDiscovery = await client.GetAsync("/api/system-map-studio/systems?url=javascript:alert(1)"))
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badDiscovery.StatusCode);

            // Discovery endpoint succeeds
            using (var discResp = await client.GetAsync("/api/system-map-studio/systems?url=https://studio.local/"))
            {
                Assert.Equal(HttpStatusCode.OK, discResp.StatusCode);
                var discJson = await discResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(discJson.GetProperty("available").GetBoolean());
                Assert.Equal("sbe", discJson.GetProperty("systems")[0].GetProperty("slug").GetString());
            }

            // POST creates project with System Map settings
            int projectId;
            using (var postResp = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Mapped Board",
                systemMapStudioUrl = "https://studio.local/",
                systemMapSlug = "  sbe  ",
                systemMapSourcePath = "https://cdn.example.org/fallback.js"
            }))
            {
                Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
                var created = await postResp.Content.ReadFromJsonAsync<JsonElement>();
                projectId = created.GetProperty("id").GetInt32();
                Assert.Equal("https://studio.local", created.GetProperty("systemMapStudioUrl").GetString());
                Assert.Equal("sbe", created.GetProperty("systemMapSlug").GetString());
                Assert.Equal("https://cdn.example.org/fallback.js", created.GetProperty("systemMapSourcePath").GetString());
            }

            // Export capabilities read live Studio bundle
            using (var capsResp = await client.GetAsync($"/api/projects/{projectId}/export-plan/capabilities"))
            {
                Assert.Equal(HttpStatusCode.OK, capsResp.StatusCode);
                var capsJson = await capsResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(capsJson.GetProperty("hasSystemMap").GetBoolean());
                Assert.Equal("studio", capsJson.GetProperty("systemMapSourceKind").GetString());
                Assert.Equal("System Map Studio (sbe)", capsJson.GetProperty("systemMapSourceDisplay").GetString());
            }

            // GET /api/projects, /api/projects/{id}, /context, and MCP tools expose settings
            using (var getResp = await client.GetAsync($"/api/projects/{projectId}/context"))
            {
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                var ctxProj = (await getResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project");
                Assert.Equal("https://studio.local", ctxProj.GetProperty("systemMapStudioUrl").GetString());
                Assert.Equal("sbe", ctxProj.GetProperty("systemMapSlug").GetString());
            }

            var mcpSummary = Assert.Single(await KanbanMcpTools.ListProjects(factory), p => p.Id == projectId);
            Assert.Equal("https://studio.local", mcpSummary.SystemMapStudioUrl);
            Assert.Equal("sbe", mcpSummary.SystemMapSlug);
            Assert.Equal("https://cdn.example.org/fallback.js", mcpSummary.SystemMapSourcePath);

            var mcpCtx = await KanbanMcpTools.GetProjectContext(factory, projectId);
            Assert.Equal("https://studio.local", mcpCtx.SystemMapStudioUrl);
            Assert.Equal("sbe", mcpCtx.SystemMapSlug);

            // Partial PUT preserves omitted System Map settings (#203)
            using (var renameResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new { name = "Mapped Board v2" }))
            {
                Assert.Equal(HttpStatusCode.OK, renameResp.StatusCode);
                var updated = await renameResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("https://studio.local", updated.GetProperty("systemMapStudioUrl").GetString());
                Assert.Equal("sbe", updated.GetProperty("systemMapSlug").GetString());
                Assert.Equal("https://cdn.example.org/fallback.js", updated.GetProperty("systemMapSourcePath").GetString());
            }

            // Whitespace clears System Map settings back to null
            using (var clearResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
            {
                name = "Mapped Board v2",
                systemMapStudioUrl = " ",
                systemMapSlug = "",
                systemMapSourcePath = "   "
            }))
            {
                Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
                var cleared = await clearResp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(JsonValueKind.Null, cleared.GetProperty("systemMapStudioUrl").ValueKind);
                Assert.Equal(JsonValueKind.Null, cleared.GetProperty("systemMapSlug").ValueKind);
                Assert.Equal(JsonValueKind.Null, cleared.GetProperty("systemMapSourcePath").ValueKind);
            }
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubPdfRenderer : IHeadlessPdfRenderer
    {
        public bool CalledWithPrintMode { get; private set; }
        public (bool Available, string? EngineName) DetectBrowserEngine() => (true, "Stub Edge");

        public Task<byte[]> RenderHtmlToPdfAsync(string htmlContent, CancellationToken ct = default)
        {
            CalledWithPrintMode = !htmlContent.Contains("<div class=\"report-toolbar", StringComparison.Ordinal);
            return Task.FromResult("%PDF-1.4\n"u8.ToArray());
        }
    }

    [Fact]
    public void ReportBuilder_PrefersExecutiveSummaryOverTechnicalOverview_InParentChildAndCallouts()
    {
        var project = new Project
        {
            Id = 42,
            Name = "Executive Summary Precedence Project",
            Description = "Deliver upgrades cleanly"
        };
        var feature = new Feature { Id = 1, ProjectId = 42, Name = "Phase 1", SortOrder = 1 };

        var blocker = new TaskItem
        {
            Id = 100,
            FeatureId = 1,
            Feature = feature,
            Name = "T-01: Approve hosting access",
            ExecutiveSummary = "Confirm leadership sign-off for staff accounts before rollout begins.",
            Description = """
                ### Overview
                Technical `entra-app-secret` setup on `192.0.2.43` that should NOT win when ExecutiveSummary is set.

                ### Technical Details & Workflow
                Run `az ad app update --id 0000`
                """,
            Status = WorkStatus.InProgress,
            Priority = TaskPriority.High,
            Assignee = "IT Director",
            SortOrder = 1,
            CompletionOrder = 1
        };

        var childStep = new TaskItem
        {
            Id = 101,
            FeatureId = 1,
            ParentTaskId = 100,
            Feature = feature,
            Name = "Step 1: Enable staff login",
            ExecutiveSummary = "Connects staff single sign-on so editors can test safely.",
            Description = "Register callback https://internal.example/oidc on webapp-test",
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium,
            SortOrder = 1
        };

        var downstream = new TaskItem
        {
            Id = 102,
            FeatureId = 1,
            Feature = feature,
            Name = "T-02: Fallback Overview Only",
            ExecutiveSummary = null,
            Description = """
                ### Overview
                Fallback plain summary when ExecutiveSummary is left empty.

                ### Technical Details & Workflow
                SecretFlag=Alpha
                """,
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium,
            Assignee = "Platform Team",
            SortOrder = 2,
            CompletionOrder = 2
        };
        downstream.Dependencies.Add(new TaskDependency { TaskItemId = 102, DependsOnTaskItemId = 100, DependsOnTaskItem = blocker });

        feature.Tasks.Add(blocker);
        feature.Tasks.Add(childStep);
        feature.Tasks.Add(downstream);
        project.Features.Add(feature);

        var builder = new ProjectPlanReportBuilder(new MarkdownRenderer());

        // Executive mode: prefers ExecutiveSummary, hides technical Description & technical ### Overview override
        var execHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            OrderMode = "completion",
            DetailLevel = "executive",
            IncludeExecutiveSummary = true,
            IncludeBlockersAndNext = true,
            IncludeTaskTable = true,
            IncludePlainSummaries = true,
            IncludeDescriptions = false,
            IncludeSubtasks = true
        }, systemMap: null);

        Assert.Contains("Confirm leadership sign-off for staff accounts before rollout begins.", execHtml, StringComparison.Ordinal);
        Assert.Contains("Connects staff single sign-on so editors can test safely.", execHtml, StringComparison.Ordinal);
        Assert.Contains("Fallback plain summary when ExecutiveSummary is left empty.", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("entra-app-secret", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.43", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("az ad app update", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("webapp-test", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretFlag=Alpha", execHtml, StringComparison.Ordinal);

        // Full detail mode: shows ExecutiveSummary AND full technical Description even when Description has no ### Overview heading
        var noHeadingsTask = new TaskItem
        {
            Id = 103,
            FeatureId = 1,
            Feature = feature,
            Name = "T-03: Unstructured Description",
            ExecutiveSummary = "Short executive takeaway for managers.",
            Description = "Raw technical deployment command `az webapp config appsettings set`",
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Low,
            SortOrder = 3,
            CompletionOrder = 3
        };
        feature.Tasks.Add(noHeadingsTask);

        var fullHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            DetailLevel = "full",
            IncludePlainSummaries = true,
            IncludeDescriptions = true,
            IncludeSubtasks = true
        }, systemMap: null);

        Assert.Contains("Short executive takeaway for managers.", fullHtml, StringComparison.Ordinal);
        Assert.Contains("az webapp config appsettings set", fullHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportBuilder_RendersImpactInExecutiveAndFull_PlansInFullOnly_AndReadinessAndCodeSanitized()
    {
        var now = new DateTime(2026, 12, 17, 14, 0, 0, DateTimeKind.Utc);
        var project = new Project
        {
            Id = 55,
            Name = "Readiness Export Project",
            ReadinessPolicy = ReadinessPolicy.EnforceWithApproval
        };
        var feature = new Feature { Id = 1, ProjectId = 55, Name = "Phase 1", SortOrder = 1 };
        var task = new TaskItem
        {
            Id = 500,
            FeatureId = 1,
            Feature = feature,
            Name = "R-01: Implement Readiness",
            Impact = "Prevents unestimated work <script>alert(1)</script> from entering active sprint.",
            Plan = "1. Add `GateStartTransitionAsync` for AC-1.\n2. Verify <img src=x onerror=alert(2)>.",
            PlanUpdatedAt = now.AddMinutes(-5),
            PlanApprovedBy = "Joel <script>x</script>",
            PlanApprovedAt = now,
            StoryPoints = 8,
            Status = WorkStatus.Todo,
            SortOrder = 1
        };
        task.AcceptanceCriteria.Add(new AcceptanceCriterion
        {
            Id = 700,
            TaskItemId = 500,
            Text = "Gate blocks unready starts",
            PlanReference = "Step 1 <bad>",
            SortOrder = 0
        });
        feature.Tasks.Add(task);
        project.Features.Add(feature);

        var builder = new ProjectPlanReportBuilder(new MarkdownRenderer());

        // Executive mode: Impact + Readiness summary shown; Implementation Plan hidden when IncludeImplementationPlans = false.
        var execHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            DetailLevel = "executive",
            IncludeImpact = true,
            IncludeImplementationPlans = false,
            IncludeReadinessSummary = true
        });
        Assert.Contains("data-testid=\"report-readiness-summary\"", execHtml, StringComparison.Ordinal);
        Assert.Contains("EnforceWithApproval", execHtml, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"report-task-impact-500\"", execHtml, StringComparison.Ordinal);
        Assert.Contains("Prevents unestimated work", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert(1)</script>", execHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"report-task-plan-500\"", execHtml, StringComparison.Ordinal);
        Assert.Contains("Plan approved by Joel &lt;script&gt;x&lt;/script&gt;", execHtml, StringComparison.Ordinal);

        // Full detail mode with plans & criteria: shows Plan + AC-1 + PlanReference (HTML-encoded).
        var fullHtml = builder.BuildHtml(project, new ProjectPlanExportOptions
        {
            DetailLevel = "full",
            IncludeImpact = true,
            IncludeImplementationPlans = true,
            IncludeAcceptanceCriteria = true,
            IncludeReadinessSummary = true
        });
        Assert.Contains("data-testid=\"report-task-plan-500\"", fullHtml, StringComparison.Ordinal);
        Assert.Contains("GateStartTransitionAsync", fullHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("onerror=alert(2)", fullHtml, StringComparison.Ordinal);
        Assert.Contains("<strong>AC-1</strong>", fullHtml, StringComparison.Ordinal);
        Assert.Contains("[Step 1 &lt;bad&gt;]", fullHtml, StringComparison.Ordinal);
        Assert.Contains("Gate blocks unready starts", fullHtml, StringComparison.Ordinal);
    }
}
