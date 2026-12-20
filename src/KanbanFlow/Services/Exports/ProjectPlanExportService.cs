using System.Text;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Exports;

/// <summary>
/// Orchestrates loading project data + optional system maps and producing print-ready HTML or PDF exports.
/// </summary>
public sealed class ProjectPlanExportService(
    IDbContextFactory<AppDbContext> dbFactory,
    SystemMapLoader mapLoader,
    ProjectPlanReportBuilder reportBuilder,
    IHeadlessPdfRenderer pdfRenderer)
{
    public async Task<ProjectPlanExportCapabilities?> GetCapabilitiesAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.LocalDocsRootPath,
                p.SystemMapStudioUrl,
                p.SystemMapSlug,
                p.SystemMapSourcePath
            })
            .FirstOrDefaultAsync(ct);

        if (project is null)
            return null;

        var sourceConfig = new SystemMapSourceConfig(
            project.Id,
            project.SystemMapStudioUrl,
            project.SystemMapSlug,
            project.SystemMapSourcePath,
            project.LocalDocsRootPath);
        var mapInfo = await mapLoader.InspectAvailabilityAsync(sourceConfig, ct);
        var (pdfAvailable, pdfEngine) = pdfRenderer.DetectBrowserEngine();

        return new ProjectPlanExportCapabilities(
            ProjectId: project.Id,
            ProjectName: project.Name,
            HasSystemMap: mapInfo.Available,
            MainDiagramNodes: mapInfo.MainDiagramNodes,
            DbMigrationNodes: mapInfo.DbMigrationNodes,
            PdfAvailable: pdfAvailable,
            PdfEngine: pdfEngine,
            SystemMapSourceKind: mapInfo.SourceKind,
            SystemMapSourceDisplay: mapInfo.SourceDisplay,
            SystemMapError: mapInfo.DiagnosticError,
            ConfiguredStudioUrl: project.SystemMapStudioUrl,
            ConfiguredSlug: project.SystemMapSlug,
            ConfiguredSourcePath: project.SystemMapSourcePath,
            DefaultStudioUrl: mapLoader.DefaultStudioUrl,
            MainDiagramTitle: mapInfo.MainDiagramTitle,
            SecondaryDiagramTitle: mapInfo.SecondaryDiagramTitle);
    }

    public async Task<ProjectPlanExportResult?> ExportAsync(
        int projectId,
        ProjectPlanExportOptions options,
        bool generatePdf,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.Subtasks)
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.AcceptanceCriteria)
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.Dependencies)
                        .ThenInclude(d => d.DependsOnTaskItem)
            .Include(p => p.TimeOffEntries)
            .AsSplitQuery()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);

        if (project is null)
            return null;

        SystemMapData? mapData = null;
        if (options.IncludeSystemMapping)
        {
            var sourceConfig = new SystemMapSourceConfig(
                project.Id,
                project.SystemMapStudioUrl,
                project.SystemMapSlug,
                project.SystemMapSourcePath,
                project.LocalDocsRootPath);
            mapData = await mapLoader.LoadAsync(sourceConfig, ct);
        }

        var htmlOptions = generatePdf ? options with { PrintMode = true } : options;
        var html = reportBuilder.BuildHtml(project, htmlOptions, mapData);
        var slug = Slugify(project.Name);
        var fileNameBase = $"{slug}-project-plan-{DateTime.UtcNow:yyyy-MM-dd}";

        byte[]? pdfBytes = null;
        if (generatePdf)
        {
            pdfBytes = await pdfRenderer.RenderHtmlToPdfAsync(html, ct);
        }

        return new ProjectPlanExportResult(fileNameBase, html, pdfBytes);
    }

    private static string Slugify(string value)
    {
        var sb = new StringBuilder(value.Length);
        var prevDash = false;
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        var result = sb.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(result) ? "project" : result;
    }
}
