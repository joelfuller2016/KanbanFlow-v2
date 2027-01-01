namespace KanbanFlow.Models;

public class Project
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>
    /// Copy of the organization's name (KF-44), kept in step by <see cref="Services.OrganizationService"/>
    /// so older builds and clients that read <c>company</c> still group the project. Writers set the
    /// organization; they do not write this field on its own.
    /// </summary>
    public string? Company { get; set; }
    /// <summary>The organization this project belongs to (KF-44), or null when it has none.</summary>
    public int? OrganizationId { get; set; }
    /// <summary>
    /// For queries only. Kept out of JSON so a serialized project, and the MCP tool schemas built
    /// from these types, stay as they were: no Project → Organization → Projects cycle.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Organization? Organization { get; set; }
    public string? Description { get; set; }
    public string? Goals { get; set; }
    public string? Readme { get; set; }
    public string? LocalDocsRootPath { get; set; }
    /// <summary>Optional base URL of a System Map Studio instance (e.g., <c>http://127.0.0.1:5130</c>).</summary>
    public string? SystemMapStudioUrl { get; set; }
    /// <summary>Optional System Map Studio system slug (e.g., <c>sbe</c>) for live bundle export.</summary>
    public string? SystemMapSlug { get; set; }
    /// <summary>Optional custom server file/folder path or direct HTTP/HTTPS URL to a system map data file.</summary>
    public string? SystemMapSourcePath { get; set; }
    /// <summary>Optional short display name of the project's source repository (e.g., <c>owner/repo</c>).</summary>
    public string? RepositoryName { get; set; }
    /// <summary>Optional clickable HTTP/HTTPS URL of the project's source repository.</summary>
    public string? RepositoryUrl { get; set; }
    public ProjectSyncProvider SyncProvider { get; set; } = ProjectSyncProvider.None;
    public ProjectSyncDirection SyncDirection { get; set; } = ProjectSyncDirection.LocalOnly;
    public bool SyncEnabled { get; set; }
    public int SyncIntervalHours { get; set; } = 24;
    public string? SyncOrganization { get; set; }
    public string? SyncProject { get; set; }
    public string? SyncAssigneeFilter { get; set; }
    public DateTime? LastSyncedAtUtc { get; set; }
    public string? LastSyncSummary { get; set; }
    public string? LastSyncError { get; set; }
    /// <summary>
    /// Optional planned team velocity in Story Points completed per workday. Null uses dynamically measured velocity (or baseline when 0 tasks are completed).
    /// </summary>
    public double? TargetVelocityPointsPerDay { get; set; }
    /// <summary>
    /// When true, timeline forecasts count weekends (7-day weeks); otherwise Mon-Fri workdays (5-day weeks).
    /// </summary>
    public bool IncludeWeekendsInForecast { get; set; }
    /// <summary>
    /// Daily working hours capacity used to scale velocity and task duration across the calendar (default 8.0).
    /// </summary>
    public double WorkingHoursPerDay { get; set; } = 8.0;
    /// <summary>
    /// Local workday start time in HH:mm (default 08:00).
    /// </summary>
    public string WorkdayStartTime { get; set; } = "08:00";
    /// <summary>
    /// When true, observed US Federal Holidays are blocked out with zero capacity on forecasts and calendar views.
    /// </summary>
    public bool ExcludeUsHolidaysInForecast { get; set; } = true;
    /// <summary>
    /// Governs Definition-of-Ready evaluation and enforcement when tasks enter <see cref="WorkStatus.InProgress"/>.
    /// Existing SQLite databases default to <see cref="ReadinessPolicy.Off"/> via <c>SchemaPatcher</c>;
    /// newly created projects default to <see cref="ReadinessPolicy.Warn"/>.
    /// </summary>
    public ReadinessPolicy ReadinessPolicy { get; set; } = ReadinessPolicy.Warn;
    /// <summary>
    /// The project's own card types, one name per line; null uses the built-in defaults. Read it
    /// through <see cref="Services.CardTypeCatalog.Resolve"/>.
    /// </summary>
    public string? CardTypes { get; set; }
    /// <summary>
    /// When true (the default), Fleet bots may claim only cards the owner queued or explicitly assigned.
    /// </summary>
    public bool FleetQueueOnly { get; set; } = true;
    /// <summary>Projects without a deployment can complete after review, QA and a confirmed merge.</summary>
    public bool FleetMergedIsEnough { get; set; }
    /// <summary>
    /// Review-backlog cap. When the project's pipeline review/QA queue count is at or
    /// above this value, <c>POST /api/fleet/next</c> withholds build-stage queue items.
    /// Board cards sitting in Review outside the Fleet pipeline do not count.
    /// </summary>
    public int FleetMaxInReview { get; set; } = 20;
    /// <summary>
    /// Default git branch Fleet runners should check out for this project's cards.
    /// Null uses <c>master</c>.
    /// </summary>
    public string? FleetDefaultBranch { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<Feature> Features { get; set; } = [];
    public List<Requirement> Requirements { get; set; } = [];
    public List<TaskDependency> TaskDependencies { get; set; } = [];
    public List<ProjectDocument> Documents { get; set; } = [];
    public List<ProjectTimeOff> TimeOffEntries { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int. Append only; never reorder/remove.
/// <summary>Governs Definition-of-Ready evaluation and enforcement when tasks enter InProgress.</summary>
public enum ReadinessPolicy
{
    Off = 0,
    Warn = 1,
    Enforce = 2,
    EnforceWithApproval = 3
}

// ON-DISK CONTRACT: persisted as a raw ordinal int. Append only; never reorder/remove.
/// <summary>External work tracker configured for pulling work items into a KanbanFlow project.</summary>
public enum ProjectSyncProvider
{
    None = 0,
    GitHub = 1,
    AzureDevOps = 2
}

// ON-DISK CONTRACT: persisted as a raw ordinal int. Append only; never reorder/remove.
/// <summary>Direction policy governing whether a configured project sync only pulls locally or permits future push.</summary>
public enum ProjectSyncDirection
{
    LocalOnly = 0,
    TwoWay = 1
}
