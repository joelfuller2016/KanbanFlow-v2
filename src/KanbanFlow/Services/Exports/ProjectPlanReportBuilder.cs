using System.Globalization;
using System.Net;
using System.Text;
using KanbanFlow.Models;

namespace KanbanFlow.Services.Exports;

/// <summary>
/// Renders a standalone, print-ready management report in HTML5 designed for vice presidents
/// and leadership: editorial document typography, percent-complete summary tables (zero static
/// progress bars), plain-English milestone summaries ahead of optional technical details, and
/// optional non-technical System Overview diagrams with component legends.
/// </summary>
public sealed class ProjectPlanReportBuilder(IMarkdownRenderer markdownRenderer)
{
    public string BuildHtml(
        Project project,
        ProjectPlanExportOptions options,
        SystemMapData? systemMap = null,
        DateTime? generatedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        var timestamp = generatedUtc ?? DateTime.UtcNow;
        var features = project.Features.OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToList();
        var allTasks = features.SelectMany(f => f.Tasks).ToList();
        var completionRanks = TaskCompletionOrdering.ComputeRanks(allTasks);

        var statusById = allTasks.ToDictionary(t => t.Id, t => t.Status);
        var blockedTaskIds = new HashSet<int>();
        foreach (var t in allTasks)
        {
            if (t.Status == WorkStatus.Done)
                continue;
            if (t.Dependencies.Any(d => !statusById.TryGetValue(d.DependsOnTaskItemId, out var s) || s != WorkStatus.Done))
                blockedTaskIds.Add(t.Id);
        }

        var progressReport = ProjectProgressCalculator.Calculate(
            features.Select(f => new ProgressFeature(f.Id, f.ParentFeatureId)),
            allTasks.Select(t => new ProgressTask(t.Id, t.FeatureId, t.Status)),
            blockedTaskIds);

        var overall = progressReport.Project;
        var velocity = ProjectVelocityCalculator.Calculate(project, features, allTasks, DateOnly.FromDateTime(timestamp));
        var readinessByTaskId = TaskReadinessEvaluator.EvaluateProject(project.ReadinessPolicy, allTasks);
        var remainingCount = Math.Max(0, overall.Total - overall.Completed);
        var audience = string.IsNullOrWhiteSpace(options.Audience) ? "Executive Leadership" : options.Audience.Trim();
        var isExec = options.IsExecutiveMode;
        var orderLabel = options.IsCompletionOrder
            ? "Planned completion sequence"
            : "Kanban board sequence";

        RenderedMapDiagram? mainDiagram = null;
        RenderedMapDiagram? dbMigrationDiagram = null;
        if (options.IncludeSystemMapping && systemMap is not null)
        {
            var exportViews = SystemMapLoader.ResolveExportViews(systemMap);

            if (options.IncludeMainDiagram && !string.IsNullOrWhiteSpace(exportViews.MainViewKey))
            {
                var isLegacyEnvSql = string.Equals(exportViews.MainViewKey, "envsql", StringComparison.OrdinalIgnoreCase);
                var mainTitle = isLegacyEnvSql
                    ? (isExec ? "System Overview: Website Environments & Databases" : "Main System Architecture: Environments, CI/CD Pipelines & SQL Databases")
                    : (exportViews.MainViewTitle ?? exportViews.MainViewKey!);
                var mainSubtitle = isLegacyEnvSql
                    ? (isExec ? "How updates move from development through testing to the new public website" : "End-to-end promotion flow across Policies, Pipelines, App Services, Functions, APIM, Key Vault & SQL Managed Instances")
                    : (exportViews.MainViewHint ?? $"Primary system diagram ({exportViews.MainNodeCount} components)");

                mainDiagram = SystemMapSvgRenderer.RenderView(
                    systemMap,
                    exportViews.MainViewKey!,
                    mainTitle,
                    mainSubtitle,
                    executiveMode: isExec);
            }

            if (options.IncludeDbMigrationDiagram && !string.IsNullOrWhiteSpace(exportViews.SecondaryViewKey))
            {
                var isLegacyMig = string.Equals(exportViews.SecondaryViewKey, "dbmigration", StringComparison.OrdinalIgnoreCase);
                var secTitle = isLegacyMig
                    ? (isExec ? "Content, Code & Data Migration Overview" : "Database & Multi-Environment Migration Flow")
                    : (exportViews.SecondaryViewTitle ?? exportViews.SecondaryViewKey!);
                var secSubtitle = isLegacyMig
                    ? (isExec ? "How website design, page content, documents, and application data stay separated and safe" : "Separated migration tracks across databases, schemas, application code, and content")
                    : (exportViews.SecondaryViewHint ?? $"Secondary system diagram ({exportViews.SecondaryNodeCount} components)");

                dbMigrationDiagram = SystemMapSvgRenderer.RenderView(
                    systemMap,
                    exportViews.SecondaryViewKey!,
                    secTitle,
                    secSubtitle,
                    executiveMode: isExec);
            }
        }

        var docSubtitle = isExec ? "Project Status &amp; Delivery Report" : "Technical Project Plan &amp; Architecture Report";
        var sb = new StringBuilder(65536);
        sb.Append("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            """);
        sb.Append($"<title>{Esc(project.Name)} — Project Status Report</title>\n");
        sb.Append("""
            <style>
            :root {
                --ink: #1f2937;
                --ink-strong: #111827;
                --muted: #4b5563;
                --subtle: #6b7280;
                --line: #d1d5db;
                --line-dark: #374151;
                --paper: #ffffff;
                --tint: #f8fafc;
                --header-bg: #f3f4f6;
                --done: #065f46;
                --active: #1e40af;
                --blocked: #991b1b;
                --planned: #4b5563;
            }
            @page {
                size: letter portrait;
                margin: 0.6in 0.55in;
            }
            * { box-sizing: border-box; }
            html, body {
                margin: 0;
                padding: 0;
                background: #f1f5f9;
                color: var(--ink);
                font-family: "Segoe UI", Calibri, Arial, sans-serif;
                font-size: 9.8pt;
                line-height: 1.48;
                print-color-adjust: exact;
                -webkit-print-color-adjust: exact;
            }
            .report-toolbar {
                position: sticky;
                top: 0;
                z-index: 100;
                display: flex;
                align-items: center;
                justify-content: space-between;
                gap: 12px;
                padding: 9px 24px;
                background: #1f2937;
                color: #f9fafb;
                border-bottom: 1px solid #374151;
            }
            .toolbar-actions { display: flex; gap: 8px; flex-wrap: wrap; }
            .toolbar-btn {
                display: inline-flex;
                align-items: center;
                gap: 6px;
                padding: 5px 13px;
                border-radius: 4px;
                font-size: 12.5px;
                font-weight: 600;
                text-decoration: none;
                border: 1px solid #6b7280;
                background: #374151;
                color: #ffffff;
                cursor: pointer;
            }
            .toolbar-btn.primary { background: #ffffff; color: #111827; border-color: #ffffff; }
            .report-sheet {
                max-width: 960px;
                margin: 22px auto;
                background: var(--paper);
                padding: 36px 42px;
                border: 1px solid #e2e8f0;
                box-shadow: 0 2px 14px rgba(15, 23, 42, 0.07);
            }
            .report-header {
                border-top: 3px solid var(--ink-strong);
                border-bottom: 1px solid var(--line);
                padding: 16px 0 14px 0;
                margin-bottom: 16px;
            }
            .report-label {
                font-size: 8.5pt;
                font-weight: 600;
                letter-spacing: 0.08em;
                text-transform: uppercase;
                color: var(--muted);
                margin-bottom: 4px;
            }
            .report-header h1 {
                margin: 0 0 8px 0;
                font-family: Georgia, Cambria, "Times New Roman", serif;
                font-size: 19pt;
                font-weight: 700;
                color: var(--ink-strong);
                line-height: 1.2;
            }
            .report-intro {
                margin: 0 0 12px 0;
                font-size: 9.8pt;
                color: var(--ink);
            }
            .meta-grid {
                display: grid;
                grid-template-columns: repeat(4, minmax(0, 1fr));
                gap: 8px 16px;
                padding-top: 10px;
                border-top: 1px solid #e5e7eb;
                font-size: 8.6pt;
                color: var(--muted);
            }
            .meta-grid div strong {
                display: block;
                font-size: 7.5pt;
                text-transform: uppercase;
                letter-spacing: 0.04em;
                color: var(--subtle);
                margin-bottom: 1px;
            }
            .status-ledger {
                width: 100%;
                border-collapse: collapse;
                margin-bottom: 20px;
                border-top: 1.5px solid var(--line-dark);
                border-bottom: 1.5px solid var(--line-dark);
                background: #ffffff;
            }
            .status-ledger td {
                width: 14.285%;
                padding: 8px 9px;
                border-right: 1px solid #e5e7eb;
                vertical-align: top;
            }
            .status-ledger td:last-child { border-right: 0; }
            .ledger-label {
                font-size: 7.4pt;
                font-weight: 600;
                text-transform: uppercase;
                letter-spacing: 0.04em;
                color: var(--subtle);
                margin-bottom: 2px;
            }
            .ledger-val {
                font-family: Georgia, Cambria, "Times New Roman", serif;
                font-size: 13pt;
                font-weight: 700;
                color: var(--ink-strong);
                line-height: 1.15;
            }
            .ledger-sub {
                font-size: 7.8pt;
                color: var(--subtle);
                margin-top: 2px;
            }
            .section-heading {
                margin: 22px 0 10px 0;
                padding-bottom: 5px;
                border-bottom: 1.5px solid var(--ink-strong);
                break-after: avoid;
            }
            .section-heading h2 {
                margin: 0;
                font-family: Georgia, Cambria, "Times New Roman", serif;
                font-size: 13pt;
                font-weight: 700;
                color: var(--ink-strong);
            }
            .section-note {
                margin: 3px 0 0 0;
                font-size: 8.6pt;
                color: var(--muted);
            }
            .exec-brief {
                background: #fafafa;
                border-left: 3px solid var(--line-dark);
                padding: 10px 14px;
                margin-bottom: 14px;
                font-size: 9.3pt;
                break-inside: avoid;
            }
            .exec-brief h3, .exec-brief h4 { margin: 6px 0 4px 0; font-size: 9.8pt; color: var(--ink-strong); }
            .exec-brief ul, .exec-brief ol { margin: 4px 0 6px 0; padding-left: 18px; }
            .exec-brief li { margin-bottom: 3px; }
            .exec-brief p { margin: 4px 0; }
            .two-col {
                display: grid;
                grid-template-columns: 1fr 1fr;
                gap: 18px;
                margin: 14px 0 18px 0;
            }
            .brief-panel {
                border-top: 1px solid var(--line-dark);
                border-bottom: 1px solid var(--line);
                padding: 10px 0;
                background: #ffffff;
                break-inside: avoid;
            }
            .brief-panel h3 {
                margin: 0 0 8px 0;
                font-family: Georgia, Cambria, "Times New Roman", serif;
                font-size: 10.2pt;
                font-weight: 700;
                color: var(--ink-strong);
            }
            .brief-list {
                margin: 0;
                padding: 0;
                list-style: none;
            }
            .brief-list li {
                padding: 5px 0;
                border-bottom: 1px solid #f1f5f9;
                font-size: 8.8pt;
            }
            .brief-list li:last-child { border-bottom: 0; }
            table.plan-table {
                width: 100%;
                border-collapse: collapse;
                margin-bottom: 14px;
                font-size: 8.7pt;
            }
            table.plan-table thead { display: table-header-group; }
            table.plan-table tr { break-inside: avoid; }
            table.plan-table th {
                background: var(--header-bg);
                color: var(--ink-strong);
                text-align: left;
                padding: 7px 8px;
                font-weight: 700;
                font-size: 8pt;
                border-top: 1.5px solid var(--line-dark);
                border-bottom: 1px solid #9ca3af;
            }
            table.plan-table td {
                padding: 7px 8px;
                border-bottom: 1px solid #e5e7eb;
                vertical-align: top;
            }
            table.plan-table tbody tr:nth-child(even) { background: #fafafa; }
            .phase-header {
                padding: 8px 0 6px 0;
                margin: 16px 0 6px 0;
                border-bottom: 1px solid #9ca3af;
                break-after: avoid;
                break-inside: avoid;
            }
            .phase-top {
                display: flex;
                align-items: baseline;
                justify-content: space-between;
                gap: 12px;
            }
            .phase-title {
                font-family: Georgia, Cambria, "Times New Roman", serif;
                font-weight: 700;
                font-size: 10.8pt;
                color: var(--ink-strong);
            }
            .phase-stat {
                font-size: 8.5pt;
                font-weight: 600;
                color: var(--muted);
                white-space: nowrap;
            }
            .phase-desc {
                font-size: 8.6pt;
                color: var(--muted);
                margin-top: 3px;
            }
            .status-text { font-weight: 600; font-size: 8.3pt; white-space: nowrap; }
            .status-done { color: var(--done); }
            .status-active { color: var(--active); }
            .status-blocked { color: var(--blocked); }
            .status-planned { color: var(--planned); }
            .step-cell { font-weight: 600; color: var(--muted); font-variant-numeric: tabular-nums; }
            .milestone-title { font-weight: 700; color: var(--ink-strong); }
            .task-overview {
                margin-top: 4px;
                font-size: 8.5pt;
                color: #374151;
                line-height: 1.44;
            }
            .task-overview p { margin: 2px 0; }
            .task-overview ul { margin: 3px 0; padding-left: 16px; }
            .task-tech-details {
                margin-top: 6px;
                padding: 7px 10px;
                background: #f8fafc;
                border: 1px solid #e5e7eb;
                border-left: 2.5px solid #94a3b8;
                font-size: 8.1pt;
                color: #334155;
            }
            .task-tech-details p { margin: 2px 0; }
            .task-tech-details ul { margin: 2px 0 4px 0; padding-left: 16px; }
            .detail-subhead {
                font-size: 7.7pt;
                font-weight: 700;
                text-transform: uppercase;
                letter-spacing: 0.04em;
                color: var(--muted);
                margin-bottom: 3px;
            }
            .table-footnote {
                font-size: 7.9pt;
                color: var(--subtle);
                margin: -6px 0 14px 0;
            }
            .diagram-section { page-break-before: always; break-before: page; }
            .diagram-frame {
                border: 1px solid var(--line);
                padding: 8px;
                background: #ffffff;
                margin-bottom: 10px;
                break-inside: avoid;
            }
            .map-svg {
                display: block;
                width: 100%;
                height: auto;
                max-height: 8.3in;
            }
            .edge-legend {
                display: flex;
                flex-wrap: wrap;
                gap: 6px 14px;
                font-size: 8pt;
                color: var(--muted);
                margin-bottom: 8px;
            }
            .edge-legend-item { display: inline-flex; align-items: center; gap: 5px; }
            .edge-swatch {
                display: inline-block;
                width: 16px;
                height: 0;
                border-top: 2px solid currentColor;
            }
            .legend-zone-header {
                font-size: 9pt;
                font-weight: 700;
                padding: 5px 9px;
                margin-top: 10px;
                background: #f8fafc;
                border-left: 3px solid var(--line-dark);
                color: var(--ink-strong);
                break-after: avoid;
            }
            .legend-num {
                display: inline-block;
                min-width: 22px;
                height: 20px;
                line-height: 20px;
                text-align: center;
                border-radius: 999px;
                background: #1f2937;
                color: #ffffff;
                font-size: 7.8pt;
                font-weight: 700;
            }
            .legend-tech {
                margin-top: 4px;
                padding-top: 4px;
                border-top: 1px dashed #e5e7eb;
                font-size: 7.9pt;
                color: var(--muted);
            }
            .status-tag {
                display: inline-block;
                padding: 1px 7px;
                border-radius: 3px;
                font-size: 7.6pt;
                font-weight: 600;
                white-space: nowrap;
            }
            .report-footer {
                margin-top: 22px;
                padding-top: 8px;
                border-top: 1px solid var(--line);
                font-size: 8pt;
                color: var(--subtle);
                display: flex;
                justify-content: space-between;
            }
            @media print {
                html, body { background: #ffffff; }
                .no-print { display: none !important; }
                .report-sheet {
                    max-width: none;
                    margin: 0;
                    padding: 0;
                    border: 0;
                    box-shadow: none;
                }
            }
            </style>
            </head>
            <body>
            """);

        if (!options.PrintMode)
        {
            var pdfHref = string.IsNullOrWhiteSpace(options.PdfUrl) ? $"/api/projects/{project.Id}/export-plan?format=pdf" : options.PdfUrl;
            var dlHtmlHref = string.IsNullOrWhiteSpace(options.DownloadHtmlUrl) ? $"/api/projects/{project.Id}/export-plan?format=download-html" : options.DownloadHtmlUrl;
            sb.Append($"""
                <div class="report-toolbar no-print">
                    <div>
                        <strong>{Esc(project.Name)}</strong> · Leadership Report Preview
                    </div>
                    <div class="toolbar-actions">
                        <a class="toolbar-btn primary" href="{Esc(pdfHref)}" download data-testid="preview-download-pdf">Download PDF</a>
                        <button type="button" class="toolbar-btn" onclick="window.print()" data-testid="preview-print">Print / Save as PDF</button>
                        <a class="toolbar-btn" href="{Esc(dlHtmlHref)}" download data-testid="preview-download-html">Download HTML</a>
                    </div>
                </div>
                """);
        }

        sb.Append("<main class=\"report-sheet\">\n");

        // Document Header
        var dateDisplay = timestamp.ToLocalTime().ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        sb.Append($"""
            <header class="report-header" data-testid="report-masthead">
                <div class="report-label">{docSubtitle}</div>
                <h1>{Esc(project.Name)}</h1>
                {(string.IsNullOrWhiteSpace(project.Description) ? string.Empty : $"<p class=\"report-intro\">{Esc(project.Description)}</p>")}
                <div class="meta-grid">
                    <div><strong>Prepared For</strong>{Esc(audience)}</div>
                    <div><strong>Report Date</strong>{Esc(dateDisplay)}</div>
                    <div><strong>Overall Completion</strong>{overall.PercentComplete:0.#}% ({overall.Completed} of {overall.Total} complete)</div>
                    <div><strong>Plan Order</strong>{Esc(orderLabel)}</div>
                </div>
            </header>
            """);

        var projectedFinishDisplay = velocity.RemainingPoints == 0
            ? "Complete"
            : velocity.ProjectedCompletionDate?.ToString("MMM d, yyyy", CultureInfo.InvariantCulture) ?? "TBD";
        var projectedFinishSub = velocity.RemainingPoints == 0
            ? "All scope delivered"
            : $"{velocity.EstimatedWorkdaysRemaining} {(velocity.IncludeWeekendsInForecast ? "calendar days" : "workdays")} left";
        var scheduleModeLabel = $"{velocity.WorkingHoursPerDay:0.#}h/d · {(velocity.IncludeWeekendsInForecast ? "7-day" : "Mon–Fri")}";
        var calendarBlocksNote = (velocity.ExcludeUsHolidaysInForecast, velocity.BlockedHolidaysInForecast.Count, velocity.TimeOffDaysInForecast) switch
        {
            (true, > 0 and var hc, > 0 and var tc) => $" · {hc} US holiday(s) & {tc} time-off day(s) blocked",
            (true, > 0 and var hc, 0) => $" · {hc} US holiday(s) blocked",
            (true, 0, > 0 and var tc) => $" · {tc} time-off day(s) blocked",
            (false, _, > 0 and var tc) => $" · {tc} time-off day(s) blocked",
            _ => string.Empty
        };
        var measuredPaceNote = velocity.MeasuredPointsPerDay is > 0 and var mp
            ? $" · Measured pace: {mp:0.##} pts/day"
            : string.Empty;
        var forecastSvg = VelocitySvgRenderer.RenderForecastChartSvg(velocity, 860, 230);

        // At-a-Glance Status Summary Ledger (percent complete + story points + velocity, NO static bars)
        sb.Append($"""
            <table class="status-ledger" aria-label="Project Status Summary" data-testid="report-kpi-grid">
                <tbody>
                    <tr>
                        <td>
                            <div class="ledger-label">Percent Complete</div>
                            <div class="ledger-val">{overall.PercentComplete:0.#}%</div>
                            <div class="ledger-sub">{overall.Completed} of {overall.Total} milestones</div>
                        </td>
                        <td>
                            <div class="ledger-label">Completed</div>
                            <div class="ledger-val" style="color: var(--done);">{overall.Completed}</div>
                            <div class="ledger-sub">Finished deliverables</div>
                        </td>
                        <td>
                            <div class="ledger-label">In Progress</div>
                            <div class="ledger-val" style="color: var(--active);">{overall.InProgress}</div>
                            <div class="ledger-sub">Active work underway</div>
                        </td>
                        <td>
                            <div class="ledger-label">Waiting on Prerequisites</div>
                            <div class="ledger-val" style="color: var(--blocked);">{overall.Blocked}</div>
                            <div class="ledger-sub">Pending earlier steps</div>
                        </td>
                        <td>
                            <div class="ledger-label">Story Points</div>
                            <div class="ledger-val">{velocity.CompletedPoints} / {velocity.TotalPoints}</div>
                            <div class="ledger-sub">{velocity.RemainingPoints} pts remaining · {velocity.PercentPointsComplete:0.#}%</div>
                        </td>
                        <td>
                            <div class="ledger-label">Delivery Velocity</div>
                            <div class="ledger-val" style="color: var(--active);">{velocity.EffectivePointsPerDay:0.##} pts/d</div>
                            <div class="ledger-sub">{Esc(velocity.VelocitySource)} · {scheduleModeLabel}</div>
                        </td>
                        <td>
                            <div class="ledger-label">Projected Finish</div>
                            <div class="ledger-val" style="color: var(--done);">{Esc(projectedFinishDisplay)}</div>
                            <div class="ledger-sub">{Esc(projectedFinishSub)}</div>
                        </td>
                    </tr>
                </tbody>
            </table>
            <section data-testid="report-velocity-forecast" style="margin-bottom: 18px; border: 1px solid var(--line); border-radius: 6px; padding: 12px 14px; background: #ffffff; page-break-inside: avoid;">
                <div style="display: flex; flex-wrap: wrap; justify-content: space-between; align-items: baseline; gap: 8px; margin-bottom: 8px;">
                    <h2 style="margin: 0; font-size: 11.5pt; color: var(--ink-strong);">Delivery Pace &amp; Projected Timeline</h2>
                    <span style="font-size: 8.5pt; color: var(--subtle);">
                        {velocity.CompletedPoints} of {velocity.TotalPoints} story points done ({velocity.RemainingPoints} remaining) · Planning pace: {velocity.EffectivePointsPerDay:0.##} pts/day ({Esc(velocity.VelocitySource)}, {scheduleModeLabel}{calendarBlocksNote}){measuredPaceNote} · {remainingCount} open milestone(s)
                    </span>
                </div>
                {forecastSvg}
            </section>
            """);

        // Section 1: Executive Summary
        if (options.IncludeExecutiveSummary)
        {
            AppendExecutiveSummary(sb, project, features, allTasks, completionRanks, statusById, progressReport, velocity, readinessByTaskId, options);
        }

        // Section 2: Project Plan by Phase
        if (options.IncludeTaskTable)
        {
            AppendProjectPlanSection(sb, project, features, allTasks, completionRanks, statusById, readinessByTaskId, options);
        }

        // Section 3: System Overview Maps & Component Legends
        if (mainDiagram is not null)
        {
            AppendDiagramSection(sb, mainDiagram, "3A", options.IncludeDiagramLegends, isExec);
        }

        if (dbMigrationDiagram is not null)
        {
            AppendDiagramSection(sb, dbMigrationDiagram, mainDiagram is not null ? "3B" : "3A", options.IncludeDiagramLegends, isExec);
        }

        sb.Append($"""
            <footer class="report-footer">
                <span>Project Status &amp; Delivery Report — {Esc(project.Name)}</span>
                <span>Prepared {Esc(dateDisplay)} · {Esc(orderLabel)}</span>
            </footer>
            </main>
            </body>
            </html>
            """);

        return sb.ToString();
    }

    private void AppendExecutiveSummary(
        StringBuilder sb,
        Project project,
        List<Feature> features,
        List<TaskItem> allTasks,
        Dictionary<int, int> completionRanks,
        Dictionary<int, WorkStatus> statusById,
        ProjectProgressReport progressReport,
        ProjectVelocitySnapshot velocity,
        IReadOnlyDictionary<int, TaskReadinessResult> readinessByTaskId,
        ProjectPlanExportOptions options)
    {
        sb.Append("""
            <section data-testid="report-executive-summary">
                <div class="section-heading">
                    <h2>1. Executive Summary</h2>
                    <p class="section-note">Program overview, phase status, and near-term priorities for leadership</p>
                </div>
            """);

        if (!string.IsNullOrWhiteSpace(project.Goals))
        {
            var safeGoalsHtml = markdownRenderer.RenderToSafeHtml(project.Goals);
            sb.Append($"<div class=\"exec-brief\">{safeGoalsHtml}</div>\n");
        }

        if (options.IncludePhaseRollup && features.Count > 0)
        {
            var topFeatures = features.Where(f => f.ParentFeatureId == null).OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToList();
            if (topFeatures.Count == 0)
                topFeatures = features;

            sb.Append("""
                <table class="plan-table" data-testid="report-phase-rollup">
                    <thead>
                        <tr>
                            <th style="width: 22%;">Phase</th>
                            <th style="width: 32%;">Summary of Work</th>
                            <th style="width: 14%;">Story Points</th>
                            <th style="width: 12%;">Percent Complete</th>
                            <th style="width: 11%;">Target Window</th>
                            <th style="width: 9%;">Status</th>
                        </tr>
                    </thead>
                    <tbody>
                """);

            foreach (var f in topFeatures)
            {
                var p = progressReport.ByFeatureId.TryGetValue(f.Id, out var fp) ? fp : ProjectProgress.Empty;
                var pv = velocity.PhaseTimelines.FirstOrDefault(pt => pt.FeatureId == f.Id);
                var ptsDisplay = pv is not null
                    ? $"<strong>{pv.CompletedPoints}/{pv.TotalPoints}</strong> <span style=\"color: var(--muted);\">pts</span>"
                    : "—";
                var windowDisplay = pv switch
                {
                    null => "—",
                    { RemainingPoints: 0 } => "Complete",
                    { ProjectedStartDate: DateOnly ps, ProjectedEndDate: DateOnly pe } =>
                        $"{ps.ToString("MMM d", CultureInfo.InvariantCulture)}–{pe.ToString("MMM d", CultureInfo.InvariantCulture)}",
                    _ => $"{Math.Ceiling(pv.EstimatedWorkdays):0}d"
                };
                var health = p.Total > 0 && p.Completed == p.Total ? ("Complete", "status-done")
                    : p.InProgress > 0 ? ("Active", "status-active")
                    : p.Blocked > 0 && p.Blocked == (p.Total - p.Completed) ? ("Waiting on Prerequisites", "status-blocked")
                    : ("Planned", "status-planned");

                sb.Append($"""
                        <tr>
                            <td><strong>{Esc(f.Name)}</strong></td>
                            <td>{Esc(string.IsNullOrWhiteSpace(f.Description) ? "—" : f.Description)}</td>
                            <td>{ptsDisplay}</td>
                            <td><strong>{p.PercentComplete:0.#}%</strong> <span style="color: var(--muted);">({p.Completed} of {p.Total})</span>{(p.Blocked > 0 ? $"<br /><small style=\"color: var(--blocked);\">{p.Blocked} waiting on prerequisites</small>" : "")}</td>
                            <td>{Esc(windowDisplay)}</td>
                            <td><span class="status-text {health.Item2}">{health.Item1}</span></td>
                        </tr>
                    """);
            }

            sb.Append("</tbody></table>\n");
        }

        if (options.IncludeBlockersAndNext)
        {
            var flattenedDeps = allTasks
                .SelectMany(t => t.Dependencies.Select(d => (TaskId: t.Id, BlockerId: d.DependsOnTaskItemId)))
                .ToList();

            var lookup = flattenedDeps.ToLookup(x => x.TaskId, x => x.BlockerId);
            var nextReady = TaskRanking.RankNextTasks(
                allTasks.Where(t => t.Status != WorkStatus.Done).ToList(),
                statusById,
                lookup,
                actor: null,
                limit: 5);

            var byId = allTasks.ToDictionary(t => t.Id);
            var downstreamBlockCounts = flattenedDeps
                .Where(x => statusById.TryGetValue(x.BlockerId, out var bs) && bs != WorkStatus.Done
                         && statusById.TryGetValue(x.TaskId, out var ts) && ts != WorkStatus.Done)
                .GroupBy(x => x.BlockerId)
                .Select(g => (Blocker: byId[g.Key], UnlocksCount: g.Select(x => x.TaskId).Distinct().Count()))
                .OrderByDescending(x => x.UnlocksCount)
                .ThenBy(x => completionRanks.GetValueOrDefault(x.Blocker.Id, int.MaxValue))
                .Take(5)
                .ToList();

            sb.Append("<div class=\"two-col\">\n");

            sb.Append("<div class=\"brief-panel\"><h3>Key Items Holding Up Later Work</h3><ul class=\"brief-list\">");
            if (downstreamBlockCounts.Count == 0)
            {
                sb.Append("<li>No incomplete items are currently holding up later deliverables.</li>");
            }
            else
            {
                foreach (var item in downstreamBlockCounts)
                {
                    var step = completionRanks.GetValueOrDefault(item.Blocker.Id, 0);
                    var stepPrefix = step > 0 ? $"<strong>Step {step}</strong> — " : "";
                    var blockerSummary = options.IncludePlainSummaries && !string.IsNullOrWhiteSpace(item.Blocker.ExecutiveSummary)
                        ? $"<div style=\"color: #374151; font-size: 8.2pt; margin-top: 2px;\">{Esc(item.Blocker.ExecutiveSummary.Trim())}</div>"
                        : string.Empty;
                    sb.Append($"<li>{stepPrefix}{Esc(item.Blocker.Name)}{blockerSummary}<br /><small style=\"color: var(--muted);\">{item.UnlocksCount} downstream item{(item.UnlocksCount == 1 ? "" : "s")} depend on this step · Owner: {Esc(item.Blocker.Assignee ?? "Unassigned")} · {FormatHumanStatus(item.Blocker.Status)}</small></li>");
                }
            }
            sb.Append("</ul></div>\n");

            sb.Append("<div class=\"brief-panel\"><h3>Immediate Priority Actions</h3><ul class=\"brief-list\">");
            if (nextReady.Count == 0)
            {
                sb.Append("<li>All open work is awaiting completion of earlier prerequisites.</li>");
            }
            else
            {
                foreach (var rec in nextReady)
                {
                    var step = completionRanks.GetValueOrDefault(rec.Task.Id, 0);
                    var stepPrefix = step > 0 ? $"<strong>Step {step}</strong> — " : "";
                    var readiness = rec.Task.Status == WorkStatus.InProgress ? "Currently underway" : "Ready to proceed";
                    var actionSummary = options.IncludePlainSummaries && !string.IsNullOrWhiteSpace(rec.Task.ExecutiveSummary)
                        ? $"<div style=\"color: #374151; font-size: 8.2pt; margin-top: 2px;\">{Esc(rec.Task.ExecutiveSummary.Trim())}</div>"
                        : string.Empty;
                    sb.Append($"<li>{stepPrefix}{Esc(rec.Task.Name)}{actionSummary}<br /><small style=\"color: var(--muted);\">{readiness} · Owner: {Esc(rec.Task.Assignee ?? "Unassigned")}</small></li>");
                }
            }
            sb.Append("</ul></div>\n");

            sb.Append("</div>\n");
        }

        if (options.IncludeReadinessSummary && allTasks.Count > 0
            && (project.ReadinessPolicy != ReadinessPolicy.Off
                || allTasks.Any(t => !string.IsNullOrWhiteSpace(t.Impact) || !string.IsNullOrWhiteSpace(t.Plan) || t.PlanApprovedAt.HasValue)))
        {
            var openTasks = allTasks.Where(t => t.Status != WorkStatus.Done).ToList();
            var readyOpenCount = openTasks.Count(t => readinessByTaskId.TryGetValue(t.Id, out var r) && r.IsReady);
            var estimatedCount = allTasks.Count(t => t.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints);
            var approvedCount = allTasks.Count(t => readinessByTaskId.TryGetValue(t.Id, out var r) && r.IsApproved);
            sb.Append($"""
                <div class="brief-panel" data-testid="report-readiness-summary" style="margin-bottom: 14px;">
                    <h3>Readiness &amp; Planning Coverage</h3>
                    <div style="font-size: 8.8pt; color: var(--ink);">
                        Policy: <strong>{Esc(project.ReadinessPolicy.ToString())}</strong> ·
                        Open items ready: <strong>{readyOpenCount} of {openTasks.Count}</strong> ·
                        Estimated effort: <strong>{estimatedCount} of {allTasks.Count}</strong> ·
                        Approved plans: <strong>{approvedCount}</strong>
                    </div>
                </div>
                """);
        }

        sb.Append("</section>\n");
    }

    private void AppendProjectPlanSection(
        StringBuilder sb,
        Project project,
        List<Feature> allFeatures,
        List<TaskItem> allTasks,
        Dictionary<int, int> completionRanks,
        Dictionary<int, WorkStatus> statusById,
        IReadOnlyDictionary<int, TaskReadinessResult> readinessByTaskId,
        ProjectPlanExportOptions options)
    {
        var taskById = allTasks.ToDictionary(t => t.Id);
        var modeSubtitle = options.IsCompletionOrder
            ? "Listed in the order phases and milestones should be completed"
            : "Listed in board column order";

        sb.Append($"""
            <section data-testid="report-project-plan">
                <div class="section-heading">
                    <h2>2. Project Plan by Phase</h2>
                    <p class="section-note">{Esc(modeSubtitle)}</p>
                </div>
            """);

        var roots = allFeatures.Where(f => f.ParentFeatureId == null).OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToList();
        if (roots.Count == 0)
            roots = allFeatures;

        var anyOpenDeps = false;
        foreach (var feature in roots)
        {
            if (AppendFeaturePlanRecursive(sb, project, feature, allFeatures, taskById, completionRanks, statusById, readinessByTaskId, options, depth: 0))
                anyOpenDeps = true;
        }

        if (anyOpenDeps)
        {
            sb.Append("<p class=\"table-footnote\">* Indicates an earlier prerequisite step that is not yet complete.</p>\n");
        }

        sb.Append("</section>\n");
    }

    private bool AppendFeaturePlanRecursive(
        StringBuilder sb,
        Project project,
        Feature feature,
        List<Feature> allFeatures,
        Dictionary<int, TaskItem> taskById,
        Dictionary<int, int> completionRanks,
        Dictionary<int, WorkStatus> statusById,
        IReadOnlyDictionary<int, TaskReadinessResult> readinessByTaskId,
        ProjectPlanExportOptions options,
        int depth)
    {
        var featureTaskIds = feature.Tasks.Select(t => t.Id).ToHashSet();
        var topLevelFeatureTasks = feature.Tasks
            .Where(t => t.ParentTaskId is null || !featureTaskIds.Contains(t.ParentTaskId.Value));
        var childTasksByParent = feature.Tasks
            .Where(t => t.ParentTaskId is int pid && pid != t.Id && featureTaskIds.Contains(pid))
            .GroupBy(t => t.ParentTaskId!.Value)
            .ToDictionary(g => g.Key, g => TaskOrdering.Order(g).ToList());

        var orderedTasks = options.IsCompletionOrder
            ? TaskCompletionOrdering.OrderTasks(topLevelFeatureTasks, completionRanks).ToList()
            : TaskOrdering.Order(topLevelFeatureTasks).ToList();

        var doneCount = orderedTasks.Count(t => t.Status == WorkStatus.Done);
        var pct = orderedTasks.Count > 0 ? Math.Round(doneCount * 100.0 / orderedTasks.Count, 1) : 0.0;
        var marginLeft = Math.Min(depth * 14, 42);

        sb.Append($"""
            <div class="phase-header" style="margin-left: {marginLeft}px;">
                <div class="phase-top">
                    <div class="phase-title">{Esc(feature.Name)}</div>
                    <div class="phase-stat">{pct:0.#}% complete ({doneCount} of {orderedTasks.Count})</div>
                </div>
                {(string.IsNullOrWhiteSpace(feature.Description) ? "" : $"<div class=\"phase-desc\">{Esc(feature.Description)}</div>")}
            </div>
            """);

        var sawOpenDep = false;
        if (orderedTasks.Count > 0)
        {
            if (options.IsExecutiveMode)
            {
                sb.Append("""
                    <table class="plan-table">
                        <thead>
                            <tr>
                                <th style="width: 6%;">Step</th>
                                <th style="width: 52%;">Milestone &amp; Plain-English Description</th>
                                <th style="width: 17%;">Owner</th>
                                <th style="width: 13%;">Status</th>
                                <th style="width: 12%;">Prerequisite</th>
                            </tr>
                        </thead>
                        <tbody>
                    """);
            }
            else
            {
                sb.Append("""
                    <table class="plan-table">
                        <thead>
                            <tr>
                                <th style="width: 6%;">Step</th>
                                <th style="width: 44%;">Milestone &amp; Details</th>
                                <th style="width: 14%;">Owner</th>
                                <th style="width: 8%;">Priority</th>
                                <th style="width: 11%;">Status</th>
                                <th style="width: 10%;">Depends On</th>
                                <th style="width: 7%;">Checks</th>
                            </tr>
                        </thead>
                        <tbody>
                    """);
            }

            var colIndex = 0;
            foreach (var task in orderedTasks)
            {
                colIndex++;
                var stepNumber = options.IsCompletionOrder
                    ? completionRanks.GetValueOrDefault(task.Id, colIndex)
                    : colIndex;

                var depLabels = task.Dependencies
                    .Select(d =>
                    {
                        var blocker = d.DependsOnTaskItem ?? (taskById.TryGetValue(d.DependsOnTaskItemId, out var bt) ? bt : null);
                        if (blocker is null) return $"#{d.DependsOnTaskItemId}";
                        var code = ExtractShortCode(blocker.Name);
                        var isOpen = blocker.Status != WorkStatus.Done;
                        if (isOpen) sawOpenDep = true;
                        return isOpen ? $"{code}*" : code;
                    })
                    .Distinct()
                    .ToList();
                var depsText = depLabels.Count == 0 ? "None" : string.Join(", ", depLabels);

                var isBlocked = task.Status != WorkStatus.Done && task.Dependencies.Any(d =>
                    !statusById.TryGetValue(d.DependsOnTaskItemId, out var s) || s != WorkStatus.Done);

                var statusLabel = FormatHumanStatus(task.Status);
                var statusClass = StatusTextClass(task.Status);

                if (options.IsExecutiveMode)
                {
                    sb.Append($"""
                            <tr data-testid="report-task-row-{task.Id}">
                                <td class="step-cell">{stepNumber}</td>
                                <td>
                                    <div class="milestone-title">{Esc(task.Name)}</div>
                                    {BuildTaskDetailsHtml(project, task, childTasksByParent, readinessByTaskId, options)}
                                </td>
                                <td>{Esc(string.IsNullOrWhiteSpace(task.Assignee) ? "Unassigned" : task.Assignee)}</td>
                                <td>
                                    <span class="status-text {statusClass}">{statusLabel}</span>
                                    {(isBlocked ? "<br /><small style=\"color: var(--blocked);\">Waiting on prerequisite</small>" : "")}
                                </td>
                                <td><small>{Esc(depsText)}</small></td>
                            </tr>
                        """);
                }
                else
                {
                    var (childDone, childTotal) = CountChildTaskTree(task.Id, childTasksByParent);
                    var totalChecks = childTotal + task.Subtasks.Count + task.AcceptanceCriteria.Count;
                    var doneChecks = childDone + task.Subtasks.Count(s => s.Completed) + task.AcceptanceCriteria.Count(c => c.Completed);
                    var checklistText = totalChecks > 0 ? $"{doneChecks}/{totalChecks}" : "—";

                    sb.Append($"""
                            <tr data-testid="report-task-row-{task.Id}">
                                <td class="step-cell">{stepNumber}</td>
                                <td>
                                    <div class="milestone-title">{Esc(task.Name)}</div>
                                    {BuildTaskDetailsHtml(project, task, childTasksByParent, readinessByTaskId, options)}
                                </td>
                                <td>{Esc(string.IsNullOrWhiteSpace(task.Assignee) ? "Unassigned" : task.Assignee)}</td>
                                <td><small>{task.Priority}</small></td>
                                <td>
                                    <span class="status-text {statusClass}">{statusLabel}</span>
                                    {(isBlocked ? "<br /><small style=\"color: var(--blocked);\">Waiting on prerequisite</small>" : "")}
                                </td>
                                <td><small>{Esc(depsText)}</small></td>
                                <td>{checklistText}</td>
                            </tr>
                        """);
                }
            }

            sb.Append("</tbody></table>\n");
        }

        var children = allFeatures.Where(f => f.ParentFeatureId == feature.Id).OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToList();
        foreach (var child in children)
        {
            if (AppendFeaturePlanRecursive(sb, project, child, allFeatures, taskById, completionRanks, statusById, readinessByTaskId, options, depth + 1))
                sawOpenDep = true;
        }

        return sawOpenDep;
    }

    private string BuildTaskDetailsHtml(
        Project project,
        TaskItem task,
        IReadOnlyDictionary<int, List<TaskItem>> childTasksByParent,
        IReadOnlyDictionary<int, TaskReadinessResult> readinessByTaskId,
        ProjectPlanExportOptions options)
    {
        if (!options.ShowTaskDetailsRow)
            return string.Empty;

        var hasExecutiveSummary = !string.IsNullOrWhiteSpace(task.ExecutiveSummary);
        var parsed = ReportDescriptionParser.Split(task.Description);
        var plainSummaryMarkdown = hasExecutiveSummary
            ? task.ExecutiveSummary!.Trim()
            : parsed.OverviewMarkdown;
        var parts = new StringBuilder();

        if (options.IncludePlainSummaries && !string.IsNullOrWhiteSpace(plainSummaryMarkdown))
        {
            parts.Append($"<div class=\"task-overview\" data-testid=\"report-task-summary-{task.Id}\">");
            parts.Append(markdownRenderer.RenderToSafeHtml(plainSummaryMarkdown));
            parts.Append("</div>");
        }

        if (options.IncludeImpact && !string.IsNullOrWhiteSpace(task.Impact))
        {
            parts.Append($"<div class=\"task-overview\" data-testid=\"report-task-impact-{task.Id}\"><div class=\"detail-subhead\">Impact &amp; Value</div>");
            parts.Append(markdownRenderer.RenderToSafeHtml(task.Impact.Trim()));
            parts.Append("</div>");
        }

        if (options.IncludeDescriptions)
        {
            var techMarkdown = parsed.TechnicalDetailsMarkdown;
            if (string.IsNullOrWhiteSpace(techMarkdown) && (hasExecutiveSummary || !options.IncludePlainSummaries))
                techMarkdown = task.Description;

            if (!string.IsNullOrWhiteSpace(techMarkdown))
            {
                parts.Append("<div class=\"task-tech-details\"><div class=\"detail-subhead\">Technical Details &amp; Workflow</div>");
                parts.Append(markdownRenderer.RenderToSafeHtml(techMarkdown));
                parts.Append("</div>");
            }
        }

        if (options.IncludeImplementationPlans && !string.IsNullOrWhiteSpace(task.Plan))
        {
            parts.Append($"<div class=\"task-tech-details\" data-testid=\"report-task-plan-{task.Id}\"><div class=\"detail-subhead\">Implementation Plan</div>");
            parts.Append(markdownRenderer.RenderToSafeHtml(task.Plan));
            parts.Append("</div>");
        }

        var hasChildTasks = childTasksByParent.TryGetValue(task.Id, out var directChildTasks) && directChildTasks.Count > 0;
        if (options.IncludeSubtasks && (hasChildTasks || task.Subtasks.Count > 0))
        {
            parts.Append("<div class=\"task-tech-details\"><div class=\"detail-subhead\">Checklist Steps</div><ul>");
            if (hasChildTasks)
            {
                var visited = new HashSet<int> { task.Id };
                AppendChildTaskBullets(parts, directChildTasks!, childTasksByParent, visited, options.IsExecutiveMode, options.IncludePlainSummaries);
            }
            foreach (var sub in task.Subtasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id))
            {
                parts.Append($"<li>[{(sub.Completed ? "x" : " ")}] {Esc(sub.Text)}</li>");
            }
            parts.Append("</ul></div>");
        }

        if (options.IncludeAcceptanceCriteria && task.AcceptanceCriteria.Count > 0)
        {
            parts.Append("<div class=\"task-tech-details\"><div class=\"detail-subhead\">Acceptance Criteria</div><ul>");
            foreach (var numbered in TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria))
            {
                var ac = numbered.Criterion;
                var planRefHtml = string.IsNullOrWhiteSpace(ac.PlanReference)
                    ? string.Empty
                    : $" <small style=\"color: var(--muted);\">[{Esc(ac.PlanReference)}]</small>";
                parts.Append($"<li>[{(ac.Completed ? "x" : " ")}] <strong>{Esc(numbered.Code)}</strong>{planRefHtml}: {Esc(ac.Text)}</li>");
            }
            parts.Append("</ul></div>");
        }

        if (options.IncludeReadinessSummary
            && readinessByTaskId.TryGetValue(task.Id, out var readiness)
            && (project.ReadinessPolicy != ReadinessPolicy.Off
                || readiness.IsApproved
                || !string.IsNullOrWhiteSpace(task.Impact)
                || !string.IsNullOrWhiteSpace(task.Plan)
                || task.StoryPoints.HasValue))
        {
            var readinessLabel = readiness.IsReady
                ? "Ready"
                : $"Not Ready (missing: {Esc(string.Join(", ", readiness.Missing))})";
            var effortLabel = task.StoryPoints is int sp ? $"{sp} pts" : "Unestimated";
            var approvalHtml = readiness.IsApproved
                ? $" · Plan approved by {Esc(task.PlanApprovedBy ?? "Reviewer")}"
                : string.Empty;
            parts.Append($"<div class=\"task-tech-details\" data-testid=\"report-task-readiness-{task.Id}\"><strong>Readiness:</strong> {readinessLabel} · Effort: {Esc(effortLabel)}{approvalHtml}</div>");
        }

        return parts.ToString();
    }

    private static void AppendChildTaskBullets(
        StringBuilder parts,
        List<TaskItem> children,
        IReadOnlyDictionary<int, List<TaskItem>> childTasksByParent,
        HashSet<int> visited,
        bool executiveMode,
        bool includePlainSummaries)
    {
        foreach (var child in children)
        {
            if (!visited.Add(child.Id))
                continue;

            var mark = child.Status == WorkStatus.Done ? "x" : " ";
            var suffix = executiveMode ? "" : $" <small style=\"color: var(--muted);\">({FormatHumanStatus(child.Status)})</small>";
            var childSummaryHtml = includePlainSummaries && !string.IsNullOrWhiteSpace(child.ExecutiveSummary)
                ? $"<div style=\"color: var(--muted); font-size: 8pt; margin-top: 1px;\">{Esc(child.ExecutiveSummary.Trim())}</div>"
                : string.Empty;
            parts.Append($"<li>[{mark}] {Esc(child.Name)}{suffix}{childSummaryHtml}");
            if (childTasksByParent.TryGetValue(child.Id, out var grandChildren) && grandChildren.Count > 0)
            {
                parts.Append("<ul>");
                AppendChildTaskBullets(parts, grandChildren, childTasksByParent, visited, executiveMode, includePlainSummaries);
                parts.Append("</ul>");
            }
            parts.Append("</li>");
        }
    }

    private static (int done, int total) CountChildTaskTree(
        int rootTaskId,
        IReadOnlyDictionary<int, List<TaskItem>> childTasksByParent)
    {
        var done = 0;
        var total = 0;
        var visited = new HashSet<int> { rootTaskId };
        var stack = new Stack<int>();
        stack.Push(rootTaskId);

        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!childTasksByParent.TryGetValue(id, out var children))
                continue;

            foreach (var child in children)
            {
                if (!visited.Add(child.Id))
                    continue;
                total++;
                if (child.Status == WorkStatus.Done)
                    done++;
                stack.Push(child.Id);
            }
        }

        return (done, total);
    }

    private static void AppendDiagramSection(StringBuilder sb, RenderedMapDiagram diagram, string sectionNum, bool includeLegends, bool isExec)
    {
        sb.Append($"""
            <section class="diagram-section" data-testid="report-diagram-{Esc(diagram.ViewKey)}">
                <div class="section-heading">
                    <h2>{sectionNum}. {Esc(diagram.Title)}</h2>
                    <p class="section-note">{Esc(diagram.Subtitle)} ({diagram.NodeCount} items, {diagram.EdgeCount} connections)</p>
                </div>
            """);

        if (diagram.EdgeTypeLegend.Count > 0)
        {
            sb.Append("<div class=\"edge-legend\">");
            foreach (var item in diagram.EdgeTypeLegend)
            {
                var dashStyle = string.IsNullOrEmpty(item.Dash) ? "solid" : "dashed";
                sb.Append($"<span class=\"edge-legend-item\" style=\"color: {Esc(item.Color)};\"><span class=\"edge-swatch\" style=\"border-top-style: {dashStyle}; border-top-color: {Esc(item.Color)};\"></span>{Esc(item.Label)}</span>");
            }
            sb.Append("</div>");
        }

        sb.Append($"<div class=\"diagram-frame\">{diagram.SvgMarkup}</div>\n");

        if (includeLegends && diagram.LegendZones.Count > 0)
        {
            sb.Append($"""
                <div class="section-heading" style="margin-top: 16px;">
                    <h2 style="font-size: 11.2pt;">{sectionNum} Component Guide ({diagram.NodeCount} Items)</h2>
                    <p class="section-note">Match the numbered circle on the diagram above to its plain-English description below</p>
                </div>
                """);

            foreach (var zone in diagram.LegendZones)
            {
                sb.Append($"<div class=\"legend-zone-header\" style=\"border-left-color: {Esc(zone.Accent)};\">{Esc(zone.Title)}{(string.IsNullOrWhiteSpace(zone.Subtitle) ? "" : $" <span style=\"font-weight: 400; color: var(--muted);\">— {Esc(zone.Subtitle)}</span>")}</div>");
                sb.Append("""
                    <table class="plan-table" style="margin-top: 4px; margin-bottom: 10px;">
                        <thead>
                            <tr>
                                <th style="width: 5%;">#</th>
                                <th style="width: 24%;">Component &amp; Role</th>
                                <th style="width: 12%;">Status</th>
                                <th style="width: 59%;">What It Does</th>
                            </tr>
                        </thead>
                        <tbody>
                    """);

                foreach (var entry in zone.Entries)
                {
                    var techHtml = !isExec && !string.IsNullOrWhiteSpace(entry.TechnicalSummary)
                        ? $"<div class=\"legend-tech\"><strong>Technical detail:</strong> {Esc(entry.TechnicalSummary)}</div>"
                        : string.Empty;

                    sb.Append($"""
                            <tr data-testid="legend-{Esc(diagram.ViewKey)}-{entry.Number}">
                                <td><span class="legend-num">{entry.Number}</span></td>
                                <td>
                                    <strong>{Esc(entry.Title)}</strong>
                                    {(string.IsNullOrWhiteSpace(entry.Subtitle) ? "" : $"<br /><small style=\"color: var(--muted);\">{Esc(entry.Subtitle)}</small>")}
                                </td>
                                <td><span class="status-tag" style="background: {Esc(entry.StatusBg)}; color: {Esc(entry.StatusFg)};">{Esc(entry.Status)}</span></td>
                                <td>{Esc(string.IsNullOrWhiteSpace(entry.Summary) ? entry.Type : entry.Summary)}{techHtml}</td>
                            </tr>
                        """);
                }

                sb.Append("</tbody></table>\n");
            }
        }

        sb.Append("</section>\n");
    }

    private static string ExtractShortCode(string name)
    {
        var colon = name.IndexOf(':');
        if (colon is > 0 and <= 12)
            return name[..colon].Trim();
        var dash = name.IndexOf('—');
        if (dash is > 0 and <= 12)
            return name[..dash].Trim();
        return name.Length <= 18 ? name : string.Concat(name.AsSpan(0, 16), "…");
    }

    private static string FormatHumanStatus(WorkStatus status) => status switch
    {
        WorkStatus.Done => "Complete",
        WorkStatus.InProgress => "In Progress",
        WorkStatus.Review => "In Review",
        WorkStatus.Todo => "Planned",
        _ => "Planned"
    };

    private static string StatusTextClass(WorkStatus status) => status switch
    {
        WorkStatus.Done => "status-done",
        WorkStatus.InProgress => "status-active",
        WorkStatus.Review => "status-active",
        _ => "status-planned"
    };

    private static string Esc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
}
