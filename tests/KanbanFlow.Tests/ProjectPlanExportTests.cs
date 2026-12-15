using System.Xml.Linq;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;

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
}
