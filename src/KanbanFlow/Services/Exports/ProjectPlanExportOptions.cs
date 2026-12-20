namespace KanbanFlow.Services.Exports;

public sealed record ProjectPlanExportOptions
{
    public string OrderMode { get; init; } = "completion";
    public string DetailLevel { get; init; } = "executive";
    public bool IncludeExecutiveSummary { get; init; } = true;
    public bool IncludePhaseRollup { get; init; } = true;
    public bool IncludeBlockersAndNext { get; init; } = true;
    public bool IncludeTaskTable { get; init; } = true;
    public bool IncludePlainSummaries { get; init; } = true;
    public bool IncludeImpact { get; init; } = true;
    public bool IncludeDescriptions { get; init; }
    public bool IncludeImplementationPlans { get; init; }
    public bool IncludeSubtasks { get; init; }
    public bool IncludeAcceptanceCriteria { get; init; }
    public bool IncludeReadinessSummary { get; init; } = true;
    public bool IncludeSystemMapping { get; init; }
    public bool IncludeMainDiagram { get; init; } = true;
    public bool IncludeDbMigrationDiagram { get; init; } = true;
    public bool IncludeDiagramLegends { get; init; } = true;
    public string Audience { get; init; } = "Executive Leadership";
    public bool PrintMode { get; init; }
    public string? PdfUrl { get; init; }
    public string? DownloadHtmlUrl { get; init; }

    public bool IsCompletionOrder => !string.Equals(OrderMode, "board", StringComparison.OrdinalIgnoreCase);

    public bool IsExecutiveMode => !string.Equals(DetailLevel, "full", StringComparison.OrdinalIgnoreCase);

    public bool ShowTaskDetailsRow =>
        IncludePlainSummaries
        || IncludeImpact
        || IncludeDescriptions
        || IncludeImplementationPlans
        || IncludeSubtasks
        || IncludeAcceptanceCriteria
        || IncludeReadinessSummary;
}

public sealed record ProjectPlanExportCapabilities(
    int ProjectId,
    string ProjectName,
    bool HasSystemMap,
    int MainDiagramNodes,
    int DbMigrationNodes,
    bool PdfAvailable,
    string? PdfEngine,
    string? SystemMapSourceKind = null,
    string? SystemMapSourceDisplay = null,
    string? SystemMapError = null,
    string? ConfiguredStudioUrl = null,
    string? ConfiguredSlug = null,
    string? ConfiguredSourcePath = null,
    string? DefaultStudioUrl = null,
    string? MainDiagramTitle = null,
    string? SecondaryDiagramTitle = null);

public sealed record ProjectPlanExportResult(
    string FileNameBase,
    string HtmlContent,
    byte[]? PdfBytes);
