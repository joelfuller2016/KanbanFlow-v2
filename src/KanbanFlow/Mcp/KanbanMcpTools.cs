using System.ComponentModel;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Prototype native (in-process) MCP tool surface for KanbanFlow v2.
///
/// These tools run inside the same ASP.NET Core process as the REST API and the
/// Blazor UI. Unlike the Node wrapper (<c>scripts/mcp-server.mjs</c>), which forwards
/// JSON-RPC to the REST API over HTTP, these methods call the EF Core data layer and
/// the audit-aware <see cref="ITaskService"/> DIRECTLY via DI — no extra network hop.
///
/// This is a curated slice (28 tools: 7 read + 8 audit-aware write + 4 acceptance-criteria (#438)
/// + the 9-tool knowledge-graph
/// memory surface, #224) proving parity with the Node wrapper, not yet the full 41-tool surface.
/// See <c>docs/native-mcp-notes.md</c> for the rationale, the path to full coverage, and the
/// Kebechet.Api.ToMcp evaluation.
///
/// Tool-design conventions follow Anthropic's mcp-builder skill: snake_case names,
/// concise descriptions that say what the tool does and what to do next, and
/// actionable error messages.
/// </summary>
[McpServerToolType]
public static class KanbanMcpTools
{
    private const string DefaultActor = "mcp-agent";

    /// <summary>Upper bound on acceptance-criterion text (#438).</summary>
    /// <remarks>
    /// An MCP-side guard, NOT a REST parity: REST validates only <c>IsNullOrWhiteSpace</c>, the
    /// model has no <c>[MaxLength]</c>, and the DbContext no <c>HasMaxLength</c>. So a criterion
    /// created through REST or the Blazor panel CAN exceed this, and
    /// <see cref="UpdateAcceptanceCriterion"/> would then refuse to save a corrected version of
    /// text the system already holds. <see cref="MarkAcceptanceCriterionDone"/> does no text
    /// validation, so such a criterion always remains completable and the Definition-of-Done gate
    /// stays satisfiable. Pushing the cap into REST and the model would make all three write
    /// surfaces agree; that is a separate change.
    /// </remarks>
    private const int MaxCriterionTextLength = 1000;

    [McpServerTool(Name = "update_task")]
    [Description("Edit an existing board task's fields (including impact, plan, storyPoints, status, priority, assignee, cardType) through the same audited service as the human task editor. Omitted fields stay unchanged. Moving into InProgress from any other status under an enforced ReadinessPolicy requires Impact, Plan, Effort, and >= 1 Acceptance Criterion (plus plan approval under EnforceWithApproval) or overrideReason; Done still requires completed acceptance criteria. Read get_task_workflow afterward to see whether earlier evidence became historical.")]
    public static async Task<TaskDetailResult> UpdateTask(ITaskService service, int taskId, TaskUpdate update,
        string? actor = null, CancellationToken cancellationToken = default)
    {
        if (update is null) throw new McpException("An update payload is required.");
        try
        {
            var task = await service.UpdateAsync(taskId, update, NormalizeActor(actor), cancellationToken);
            return new(task.Id, task.FeatureId, task.Name, task.Description, task.Status.ToString(), task.Priority.ToString(), task.Assignee, task.SortOrder, "Task updated", task.CompletionOrder, task.ParentTaskId, task.StoryPoints, task.ExecutiveSummary, task.Impact, task.Plan, task.PlanUpdatedAt, task.PlanApprovedBy, task.PlanApprovedAt, task.SystemMapViewSlug, task.SystemMapNodeId, task.CardType, task.AssignedRole, task.RequiredCapabilities, task.PreferredCli);
        }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (Exception ex) when (ex is FleetLeaseConflictException or FleetLeaseRequiredException) { throw new McpException(ex.Message); }
        catch (DefinitionOfReadyNotMetException ex) { throw new McpException(FormatReadinessRefusal(ex)); }
        catch (DefinitionOfDoneNotMetException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "list_projects")]
    [Description("List all projects with id, name, organization (organizationId, organizationName; company is the same name), description, goals, and counts of features and tasks. Optionally filter by organizationId or by company/organization name (case-insensitive). Start here to discover which project to work in; list_organizations shows every organization with its projects.")]
    public static async Task<IReadOnlyList<ProjectSummary>> ListProjects(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("Optional company or organization name filter (case-insensitive).")] string? company = null,
        [Description("Optional organization id filter (from list_organizations).")] int? organizationId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var query = db.Projects.AsNoTracking().Include(p => p.Organization).AsQueryable();
        if (organizationId is int orgId)
            query = query.Where(p => p.OrganizationId == orgId);
        var projects = await query
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(company))
        {
            var targetCompany = company.Trim();
            projects = projects
                .Where(p => string.Equals(p.Company?.Trim(), targetCompany, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var projectIds = projects.Select(p => p.Id).ToList();

        // Scope the count aggregations to the projects we just loaded rather than
        // aggregating across the whole DB (cheap now, avoids a scan as projects grow).
        var featureCounts = (await db.Features.AsNoTracking()
                .Where(f => projectIds.Contains(f.ProjectId))
                .GroupBy(f => f.ProjectId)
                .Select(g => new { ProjectId = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.ProjectId, x => x.Count);

        var taskCounts = (await db.Tasks.AsNoTracking()
                .Where(t => projectIds.Contains(t.Feature.ProjectId))
                .GroupBy(t => t.Feature.ProjectId)
                .Select(g => new { ProjectId = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.ProjectId, x => x.Count);

        return projects
            .Select(p => new ProjectSummary(
                p.Id, p.Name, p.Description, p.Goals,
                featureCounts.GetValueOrDefault(p.Id),
                taskCounts.GetValueOrDefault(p.Id),
                p.RepositoryName,
                p.RepositoryUrl,
                p.SystemMapStudioUrl,
                p.SystemMapSlug,
                p.SystemMapSourcePath,
                p.Company,
                p.ReadinessPolicy.ToString(),
                p.OrganizationId,
                p.Organization?.Name,
                CardTypeCatalog.Resolve(p.CardTypes)))
            .ToList();
    }

    [McpServerTool(Name = "create_project")]
    [Description("Create a new project in an organization (organizationId from list_organizations, or organizationName, which matches an organization by name or creates it), with living documentation (description, goals, readme), repository metadata and Definition-of-Ready readinessPolicy. company is the older name for organizationName.")]
    public static async Task<ProjectSummary> CreateProject(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("Project name (required, non-blank).")] string name,
        [Description("Older name for organizationName: the company or organization name (<= 120 chars).")] string? company = null,
        [Description("Optional markdown description.")] string? description = null,
        [Description("Optional markdown goals.")] string? goals = null,
        [Description("Optional living markdown README.")] string? readme = null,
        [Description("Optional repository display name (e.g., owner/repo).")] string? repositoryName = null,
        [Description("Optional repository URL (http/https).")] string? repositoryUrl = null,
        [Description("Optional organization id (from list_organizations) the project belongs to.")] int? organizationId = null,
        [Description("Optional organization name (<= 120 chars): an existing organization with this name (case-insensitive), or a new one.")] string? organizationName = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("Optional Definition-of-Ready policy: Off | Warn | Enforce | EnforceWithApproval (defaults to Warn).")] string? readinessPolicy = null,
        [Description("Optional card types offered in the Card type dropdown, in order (<= 30 names of <= 40 chars). Defaults to Task, Bug, Enhancement, Chore.")] string[]? cardTypes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new McpException("Project name is required.");

        if (!OrganizationService.TryCreateRequest(organizationId, organizationName, company, clearOrganization: false,
                out var organizationRequest, out var organizationErr))
            throw new McpException(organizationErr!);

        if (!ProjectRepositoryHelper.TryNormalizeName(repositoryName, out var normalizedRepoName, out var repoNameErr))
            throw new McpException(repoNameErr!);

        if (!ProjectRepositoryHelper.TryNormalizeUrl(repositoryUrl, out var normalizedRepoUrl, out var repoUrlErr))
            throw new McpException(repoUrlErr!);

        var parsedPolicy = ParseReadinessPolicy(readinessPolicy) ?? ReadinessPolicy.Warn;
        var normalizedCardTypes = NormalizeCardTypes(cardTypes);

        var normalizedActor = NormalizeActor(actor);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var organizationTarget = await ResolveOrganizationAsync(db, organizationRequest, normalizedActor, cancellationToken);
        var project = new Project
        {
            Name = name.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description,
            Goals = string.IsNullOrWhiteSpace(goals) ? null : goals,
            Readme = string.IsNullOrWhiteSpace(readme) ? null : readme,
            RepositoryName = normalizedRepoName,
            RepositoryUrl = normalizedRepoUrl,
            ReadinessPolicy = parsedPolicy,
            CardTypes = normalizedCardTypes
        };
        OrganizationService.Apply(project, organizationTarget);

        db.Projects.Add(project);
        await db.SaveChangesWithAuditAsync(normalizedActor, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new ProjectSummary(
            project.Id,
            project.Name,
            project.Description,
            project.Goals,
            FeatureCount: 0,
            TaskCount: 0,
            project.RepositoryName,
            project.RepositoryUrl,
            project.SystemMapStudioUrl,
            project.SystemMapSlug,
            project.SystemMapSourcePath,
            project.Company,
            project.ReadinessPolicy.ToString(),
            project.OrganizationId,
            project.OrganizationId is null ? null : project.Company,
            CardTypeCatalog.Resolve(project.CardTypes));
    }

    [McpServerTool(Name = "update_project")]
    [Description("Update project metadata (name, organization, description, goals, repository, forecast velocity/schedule settings, and readinessPolicy). Move a project to an organization with organizationId (from list_organizations) or organizationName (an existing organization by name, or a new one); clearOrganization removes it from its organization. company is the older name for organizationName. Omit or pass null to preserve existing values; pass empty/whitespace to clear optional text fields.")]
    public static async Task<ProjectUpdateResult> UpdateProject(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id (from list_projects).")] int projectId,
        [Description("Optional new project name (must be non-blank if provided).")] string? name = null,
        [Description("Older name for organizationName (<= 120 chars): omit or null to preserve, empty/whitespace to clear.")] string? company = null,
        [Description("Optional markdown description: omit or null to preserve, empty/whitespace to clear.")] string? description = null,
        [Description("Optional markdown goals: omit or null to preserve, empty/whitespace to clear.")] string? goals = null,
        [Description("Optional repository display name (e.g., owner/repo): omit or null to preserve, empty/whitespace to clear.")] string? repositoryName = null,
        [Description("Optional repository URL (http/https): omit or null to preserve, empty/whitespace to clear.")] string? repositoryUrl = null,
        [Description("Optional planned velocity in Story Points per workday (> 0 and <= 500).")] double? targetVelocityPointsPerDay = null,
        [Description("Set true to clear targetVelocityPointsPerDay back to automatic measured velocity.")] bool clearTargetVelocity = false,
        [Description("Optional flag to count weekends (7-day weeks) in timeline forecasts.")] bool? includeWeekendsInForecast = null,
        [Description("Optional flag to exclude US Federal Holidays from timeline forecasts.")] bool? excludeUsHolidaysInForecast = null,
        [Description("Optional organization id (from list_organizations) to move the project to.")] int? organizationId = null,
        [Description("Optional organization name (<= 120 chars) to move the project to: an existing organization (case-insensitive) or a new one. Empty/whitespace clears.")] string? organizationName = null,
        [Description("Set true to remove the project from its organization.")] bool clearOrganization = false,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("Optional Definition-of-Ready policy: Off | Warn | Enforce | EnforceWithApproval.")] string? readinessPolicy = null,
        [Description("Optional full list of card types for the Card type dropdown, in order (<= 30 names of <= 40 chars): omit or null to preserve, an empty list restores the defaults. Cards keep a type that is taken off the list.")] string[]? cardTypes = null,
        CancellationToken cancellationToken = default)
    {
        if (name is not null && string.IsNullOrWhiteSpace(name))
            throw new McpException("Project name cannot be blank.");

        if (!OrganizationService.TryCreateRequest(organizationId, organizationName, company, clearOrganization,
                out var organizationRequest, out var organizationErr))
            throw new McpException(organizationErr!);

        if (!ProjectRepositoryHelper.TryNormalizeName(repositoryName, out var normalizedRepoName, out var repoNameErr))
            throw new McpException(repoNameErr!);

        if (!ProjectRepositoryHelper.TryNormalizeUrl(repositoryUrl, out var normalizedRepoUrl, out var repoUrlErr))
            throw new McpException(repoUrlErr!);

        var parsedPolicy = ParseReadinessPolicy(readinessPolicy);
        var normalizedCardTypes = NormalizeCardTypes(cardTypes);

        double? validatedTargetVelocity = null;
        if (!clearTargetVelocity && targetVelocityPointsPerDay is { } tv)
        {
            if (!double.IsFinite(tv) || tv <= 0 || tv > 500)
                throw new McpException("targetVelocityPointsPerDay must be a finite positive number <= 500.");
            validatedTargetVelocity = Math.Round(tv, 2, MidpointRounding.AwayFromZero);
            if (validatedTargetVelocity <= 0)
                throw new McpException("targetVelocityPointsPerDay must round to at least 0.01.");
        }

        var normalizedActor = NormalizeActor(actor);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.FindAsync([projectId], cancellationToken)
            ?? throw new McpException($"Project {projectId} not found. Call list_projects to see valid ids.");

        // The organization resolves before any field changes, so a new organization saves on its
        // own; the transaction commits it with the project or not at all.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var organizationTarget = await ResolveOrganizationAsync(db, organizationRequest, normalizedActor, cancellationToken);

        var changed = false;
        if (name is not null)
        {
            var trimmedName = name.Trim();
            if (!string.Equals(project.Name, trimmedName, StringComparison.Ordinal))
            {
                project.Name = trimmedName;
                changed = true;
            }
        }
        if (OrganizationService.Apply(project, organizationTarget))
            changed = true;
        if (description is not null)
        {
            var nextDesc = string.IsNullOrWhiteSpace(description) ? null : description;
            if (!string.Equals(project.Description, nextDesc, StringComparison.Ordinal))
            {
                project.Description = nextDesc;
                changed = true;
            }
        }
        if (goals is not null)
        {
            var nextGoals = string.IsNullOrWhiteSpace(goals) ? null : goals;
            if (!string.Equals(project.Goals, nextGoals, StringComparison.Ordinal))
            {
                project.Goals = nextGoals;
                changed = true;
            }
        }
        if (repositoryName is not null && !string.Equals(project.RepositoryName, normalizedRepoName, StringComparison.Ordinal))
        {
            project.RepositoryName = normalizedRepoName;
            changed = true;
        }
        if (repositoryUrl is not null && !string.Equals(project.RepositoryUrl, normalizedRepoUrl, StringComparison.Ordinal))
        {
            project.RepositoryUrl = normalizedRepoUrl;
            changed = true;
        }
        if (clearTargetVelocity)
        {
            if (project.TargetVelocityPointsPerDay is not null)
            {
                project.TargetVelocityPointsPerDay = null;
                changed = true;
            }
        }
        else if (validatedTargetVelocity is { } rounded && project.TargetVelocityPointsPerDay != rounded)
        {
            project.TargetVelocityPointsPerDay = rounded;
            changed = true;
        }
        if (includeWeekendsInForecast is bool nextWk && project.IncludeWeekendsInForecast != nextWk)
        {
            project.IncludeWeekendsInForecast = nextWk;
            changed = true;
        }
        if (excludeUsHolidaysInForecast is bool nextHol && project.ExcludeUsHolidaysInForecast != nextHol)
        {
            project.ExcludeUsHolidaysInForecast = nextHol;
            changed = true;
        }
        if (parsedPolicy.HasValue && project.ReadinessPolicy != parsedPolicy.Value)
        {
            project.ReadinessPolicy = parsedPolicy.Value;
            changed = true;
        }
        if (cardTypes is not null && !string.Equals(project.CardTypes, normalizedCardTypes, StringComparison.Ordinal))
        {
            project.CardTypes = normalizedCardTypes;
            changed = true;
        }

        if (changed)
        {
            project.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesWithAuditAsync(normalizedActor, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        return new ProjectUpdateResult(
            project.Id,
            project.Name,
            project.Company,
            project.Description,
            project.Goals,
            project.RepositoryName,
            project.RepositoryUrl,
            project.TargetVelocityPointsPerDay,
            project.IncludeWeekendsInForecast,
            project.ExcludeUsHolidaysInForecast,
            "Project updated",
            project.ReadinessPolicy.ToString(),
            project.OrganizationId,
            project.OrganizationId is null ? null : project.Company,
            CardTypeCatalog.Resolve(project.CardTypes));
    }

    /// <summary>Resolves a project write's organization choice, turning service errors into tool errors.</summary>
    private static async Task<OrganizationTarget> ResolveOrganizationAsync(
        AppDbContext db, OrganizationRequest request, string actor, CancellationToken cancellationToken)
    {
        try
        {
            return await OrganizationService.ResolveAsync(db, request, actor, cancellationToken);
        }
        catch (OrganizationNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "sync_project")]
    [Description("Synchronize external work items (Azure DevOps or GitHub) into the project's local Kanban board according to its Project Settings. Locally created tasks without an external link are never touched or pushed.")]
    public static async Task<ProjectSyncResult> SyncProject(
        IProjectSyncService syncService,
        [Description("The project id (from list_projects).")] int projectId,
        string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await syncService.SyncProjectAsync(projectId, NormalizeActor(actor), cancellationToken);
        }
        catch (ProjectNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    /// <summary>Loads authoritative project context and a chronological page of current project memory.</summary>
    [McpServerTool(Name = "get_project_context")]
    [Description("Load authoritative KanbanFlow project docs, features, tasks and current project memory before planning. Memory is ordered newest first by creation time, then id, with up to 200 nodes per page. While memoryTruncated is true, pass memoryNextCursor as memoryCursor on the next call for the same project. The final page has memoryTruncated=false and no memoryNextCursor. Keep the configured server identity with returned references; do not copy project decisions into another memory store.")]
    public static async Task<ProjectContext> GetProjectContext(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id (from list_projects).")] int projectId,
        [Description("memoryNextCursor from the previous response for this project; omit for the newest page.")] string? memoryCursor = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken)
            ?? throw new McpException($"Project {projectId} not found. Call list_projects to see valid ids.");

        // Materialise, then map: EF Core cannot reliably translate enum.ToString() inside
        // a projection, so we pull the entities first and shape them in memory.
        var features = (await db.Features.AsNoTracking()
                .Where(f => f.ProjectId == projectId)
                .OrderBy(f => f.SortOrder).ThenBy(f => f.Id)
                .ToListAsync(cancellationToken))
            .Select(f => new FeatureNode(f.Id, f.ParentFeatureId, f.Name, f.Description))
            .ToList();

        var documents = (await db.ProjectDocuments.AsNoTracking()
                .Where(d => d.ProjectId == projectId)
                .OrderByDescending(d => d.IsPinned)
                .ThenBy(d => d.SortOrder)
                .ThenBy(d => d.Title)
                .ThenBy(d => d.Id)
                .ToListAsync(cancellationToken))
            .Select(d => new ProjectDocSummary(d.Id, d.Title, d.Category, d.IsPinned, d.SortOrder, d.UpdatedBy, d.UpdatedAt, d.ParentDocumentId, d.IsFolder))
            .ToList();

        var tasks = (await db.Tasks.AsNoTracking()
                .Where(t => t.Feature.ProjectId == projectId)
                .Include(t => t.Feature)
                .ToListAsync(cancellationToken))
            .OrderBy(t => t.Feature.SortOrder)
            .ThenBy(t => t.FeatureId)
            .ThenBy(TaskOrdering.EffectiveRank)
            .ThenBy(t => t.SortOrder)
            .ThenBy(t => t.Id)
            .Select(t => new TaskNode(
                t.Id, t.FeatureId, t.Name, t.Status.ToString(), t.Priority.ToString(),
                t.Assignee, t.ClaimedBy, t.ExecutiveSummary, t.ClaimedAt, t.CardType))
            .ToList();

        var scopeKey = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var memoryQuery = db.MemoryNodes.AsNoTracking()
            .Where(m => m.Scope == MemoryScope.Project && m.ScopeKey == scopeKey &&
                        m.ValidTo == null && m.SupersededById == null);
        if (memoryCursor is not null)
        {
            // Carry the sort values themselves so deleting or retiring the boundary node
            // does not invalidate continuation. Bind the cursor to its project as well.
            var parts = memoryCursor.Split(':');
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var style = System.Globalization.NumberStyles.None;
            if (parts.Length != 3 ||
                !int.TryParse(parts[0], style, culture, out var cursorProjectId) || cursorProjectId != projectId ||
                !long.TryParse(parts[1], style, culture, out var ticks) || ticks > DateTime.MaxValue.Ticks ||
                !int.TryParse(parts[2], style, culture, out var cursorId) || cursorId <= 0)
                throw new McpException("Invalid memoryCursor. Use memoryNextCursor from a previous get_project_context response for this project, or omit it to restart.");

            var createdAt = new DateTime(ticks, DateTimeKind.Utc);
            memoryQuery = memoryQuery.Where(m => m.CreatedAt < createdAt ||
                (m.CreatedAt == createdAt && m.Id < cursorId));
        }

        var memory = await memoryQuery
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Select(m => new { m.Id, m.Type, m.Content, m.Source, m.ValidFrom, m.CreatedAt })
            .Take(201)
            .ToListAsync(cancellationToken);

        return new ProjectContext(
            project.Id, project.Name, project.Description, project.Goals, project.Readme,
            features, tasks)
        {
            Company = project.Company,
            OrganizationId = project.OrganizationId,
            OrganizationName = project.OrganizationId is null ? null : project.Company,
            RepositoryName = project.RepositoryName,
            RepositoryUrl = project.RepositoryUrl,
            SystemMapStudioUrl = project.SystemMapStudioUrl,
            SystemMapSlug = project.SystemMapSlug,
            SystemMapSourcePath = project.SystemMapSourcePath,
            ReadinessPolicy = project.ReadinessPolicy.ToString(),
            CardTypes = CardTypeCatalog.Resolve(project.CardTypes),
            Documents = documents,
            Memory = memory.Take(200).Select(m => new ProjectMemoryContext(
                m.Id, $"MemoryNode:{m.Id}", m.Type.ToString(), m.Content, m.Source, m.ValidFrom)).ToList(),
            MemoryTruncated = memory.Count > 200,
            MemoryNextCursor = memory.Count > 200
                ? FormattableString.Invariant($"{projectId}:{memory[199].CreatedAt.Ticks}:{memory[199].Id}")
                : null
        };
    }

    [McpServerTool(Name = "list_project_docs")]
    [Description("List all wiki documentation pages in a project ordered by pinned status and sort order.")]
    public static async Task<IReadOnlyList<ProjectDocSummary>> ListProjectDocs(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id (from list_projects).")] int projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var exists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, cancellationToken);
        if (!exists)
            throw new McpException($"Project {projectId} not found. Call list_projects to see valid ids.");

        return (await db.ProjectDocuments.AsNoTracking()
                .Where(d => d.ProjectId == projectId)
                .OrderByDescending(d => d.IsPinned)
                .ThenBy(d => d.SortOrder)
                .ThenBy(d => d.Title)
                .ThenBy(d => d.Id)
                .ToListAsync(cancellationToken))
            .Select(d => new ProjectDocSummary(d.Id, d.Title, d.Category, d.IsPinned, d.SortOrder, d.UpdatedBy, d.UpdatedAt, d.ParentDocumentId, d.IsFolder))
            .ToList();
    }

    [McpServerTool(Name = "get_project_doc")]
    [Description("Read the full Markdown content and metadata of one project wiki documentation page or folder.")]
    public static async Task<ProjectDocDetail> GetProjectDoc(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id.")] int projectId,
        [Description("The documentation page id (from list_project_docs or get_project_context).")] int docId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var doc = await db.ProjectDocuments.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == docId && d.ProjectId == projectId, cancellationToken)
            ?? throw new McpException($"Document {docId} not found in project {projectId}.");

        return new ProjectDocDetail(
            doc.Id, doc.ProjectId, doc.Title, doc.Category, doc.Content,
            doc.IsPinned, doc.SortOrder, doc.UpdatedBy, doc.CreatedAt, doc.UpdatedAt, doc.ParentDocumentId, doc.IsFolder);
    }

    [McpServerTool(Name = "create_project_doc")]
    [Description("Create a new Markdown wiki documentation page or folder (optionally nested under parentDocumentId).")]
    public static async Task<ProjectDocDetail> CreateProjectDoc(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id.")] int projectId,
        [Description("Title of the documentation page or folder.")] string title,
        [Description("Optional category (e.g., Links, Architecture, Environments, Runbooks).")] string? category = null,
        [Description("Markdown body content.")] string? content = null,
        [Description("Whether to pin this page near the top of the project wiki.")] bool isPinned = false,
        string? actor = null,
        [Description("Optional parent folder/page id for nesting sub-folders and sub-pages.")] int? parentDocumentId = null,
        [Description("True to create a wiki folder; false to create a page.")] bool isFolder = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new McpException("Document title is required.");

        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length > 200)
            throw new McpException("Document title must be at most 200 characters.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var exists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, cancellationToken);
        if (!exists)
            throw new McpException($"Project {projectId} not found. Call list_projects to see valid ids.");

        var normalizedParentId = parentDocumentId is > 0 ? parentDocumentId : null;
        var parentError = await ProjectGraphDeleter.ValidateParentDocumentAsync(
            db, projectId, docId: null, normalizedParentId, cancellationToken);
        if (parentError is not null)
            throw new McpException(parentError);

        var maxSort = (await db.ProjectDocuments
            .Where(d => d.ProjectId == projectId)
            .Select(d => (int?)d.SortOrder)
            .MaxAsync(cancellationToken)) ?? 0;

        var normalizedActor = NormalizeActor(actor);
        var now = DateTime.UtcNow;
        var doc = new ProjectDocument
        {
            ProjectId = projectId,
            ParentDocumentId = normalizedParentId,
            IsFolder = isFolder,
            Title = trimmedTitle,
            Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            Content = content ?? string.Empty,
            IsPinned = isPinned,
            SortOrder = maxSort + 1,
            UpdatedBy = normalizedActor,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.ProjectDocuments.Add(doc);
        await db.SaveChangesWithAuditAsync(normalizedActor, cancellationToken);

        return new ProjectDocDetail(
            doc.Id, doc.ProjectId, doc.Title, doc.Category, doc.Content,
            doc.IsPinned, doc.SortOrder, doc.UpdatedBy, doc.CreatedAt, doc.UpdatedAt, doc.ParentDocumentId, doc.IsFolder);
    }

    [McpServerTool(Name = "update_project_doc")]
    [Description("Update an existing project wiki page/folder (title, category, markdown content, pinned state, parent folder/page, or folder flag). Omitted fields stay unchanged.")]
    public static async Task<ProjectDocDetail> UpdateProjectDoc(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id.")] int projectId,
        [Description("The documentation page/folder id.")] int docId,
        string? title = null,
        string? category = null,
        string? content = null,
        bool? isPinned = null,
        string? actor = null,
        int? parentDocumentId = null,
        bool clearParent = false,
        bool? isFolder = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var doc = await db.ProjectDocuments
            .FirstOrDefaultAsync(d => d.Id == docId && d.ProjectId == projectId, cancellationToken)
            ?? throw new McpException($"Document {docId} not found in project {projectId}.");

        if (title is not null)
        {
            if (string.IsNullOrWhiteSpace(title))
                throw new McpException("Document title cannot be empty.");
            var trimmedTitle = title.Trim();
            if (trimmedTitle.Length > 200)
                throw new McpException("Document title must be at most 200 characters.");
            doc.Title = trimmedTitle;
        }

        if (clearParent || parentDocumentId == 0)
        {
            doc.ParentDocumentId = null;
        }
        else if (parentDocumentId.HasValue)
        {
            var parentError = await ProjectGraphDeleter.ValidateParentDocumentAsync(
                db, projectId, doc.Id, parentDocumentId, cancellationToken);
            if (parentError is not null)
                throw new McpException(parentError);
            doc.ParentDocumentId = parentDocumentId.Value;
        }

        if (isFolder.HasValue)
            doc.IsFolder = isFolder.Value;

        if (category is not null)
            doc.Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();

        if (content is not null)
            doc.Content = content;

        if (isPinned.HasValue)
            doc.IsPinned = isPinned.Value;

        var normalizedActor = NormalizeActor(actor);
        doc.UpdatedBy = normalizedActor;
        doc.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesWithAuditAsync(normalizedActor, cancellationToken);

        return new ProjectDocDetail(
            doc.Id, doc.ProjectId, doc.Title, doc.Category, doc.Content,
            doc.IsPinned, doc.SortOrder, doc.UpdatedBy, doc.CreatedAt, doc.UpdatedAt, doc.ParentDocumentId, doc.IsFolder);
    }

    [McpServerTool(Name = "delete_project_doc")]
    [Description("Delete a project wiki documentation page or folder (and any nested sub-folders/sub-pages inside it).")]
    public static async Task<ProjectDocDeleteResult> DeleteProjectDoc(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The project id.")] int projectId,
        [Description("The documentation page/folder id.")] int docId,
        string? actor = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var doc = await db.ProjectDocuments.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == docId && d.ProjectId == projectId, cancellationToken)
            ?? throw new McpException($"Document {docId} not found in project {projectId}.");

        var title = doc.Title;
        var count = await ProjectGraphDeleter.DeleteProjectDocumentSubtreeAsync(db, projectId, docId, cancellationToken);
        await db.SaveChangesWithAuditAsync(NormalizeActor(actor), cancellationToken);

        var suffix = count > 1 ? $" ({count} items including nested pages/folders)" : "";
        return new ProjectDocDeleteResult(docId, true, $"Deleted '{title}'{suffix}.");
    }

    [McpServerTool(Name = "get_task")]
    [Description("Return one task in detail: description, impact, plan, approval, readiness evaluation, status, priority, claim, acceptance criteria (with AC-N codes and planReference), subtasks, and the ids of tasks it depends on. Call before working a task.")]
    public static async Task<TaskDetail> GetTask(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The task id.")] int taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // AsSplitQuery: collection Includes would otherwise produce a cartesian
        // JOIN that explodes row counts for tasks with many children.
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
                .ThenInclude(f => f.Project)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Subtasks)
            .Include(t => t.Dependencies)
            .Include(t => t.Comments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            ?? throw new McpException($"Task {taskId} not found.");

        var projectTasks = await LoadProjectHierarchyTasksAsync(db, task.Feature.ProjectId, cancellationToken);
        var readiness = TaskReadinessEvaluator.Evaluate(
            task,
            task.Feature.Project.ReadinessPolicy,
            projectTasks,
            task.AcceptanceCriteria,
            task.Comments);
        var numberedCriteria = TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria);

        // Stable, deterministic ordering for agent payloads: SortOrder, then Id as a tie-break.
        return new TaskDetail(
            task.Id, task.FeatureId, task.Name, task.Description,
            task.Status.ToString(), task.Priority.ToString(), task.Assignee, task.ClaimedBy,
            numberedCriteria
                .Select(n => new ChecklistItem(n.Criterion.Id, n.Criterion.Text, n.Criterion.Completed, n.Code, n.Criterion.PlanReference))
                .ToList(),
            task.Subtasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id)
                .Select(s => new ChecklistItem(s.Id, s.Text, s.Completed)).ToList(),
            task.Dependencies.Select(d => d.DependsOnTaskItemId).OrderBy(id => id).ToList(),
            task.Comments.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
                .Select(c => new TaskCommentDetail(c.Id, c.Text, c.Author, c.Type.ToString(), c.CreatedAt)).ToList(),
            task.CompletionOrder,
            task.ParentTaskId,
            task.StoryPoints,
            task.ExecutiveSummary,
            task.ClaimedAt,
            task.Impact,
            task.Plan,
            task.PlanUpdatedAt,
            task.PlanApprovedBy,
            task.PlanApprovedAt,
            readiness,
            task.SystemMapViewSlug,
            task.SystemMapNodeId,
            task.CardType, task.AssignedRole, task.RequiredCapabilities, task.PreferredCli);
    }

    [McpServerTool(Name = "get_step_context")]
    [Description("AI agent's primary entry point: returns one task (including impact, plan, approval, readiness evaluation, storyPoints) plus feature breadcrumb, numbered acceptance criteria (AC-N + planReference), recursive subtasks, resolved dependencies, recent comments, related requirements, and recent activity events in one call.")]
    public static async Task<StepContextResult> GetStepContext(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("Task id to bundle context for.")] int taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var task = await db.Tasks
            .Include(t => t.Feature).ThenInclude(f => f.Project)
            .Include(t => t.AcceptanceCriteria.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
            .Include(t => t.Subtasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id))
            .Include(t => t.Comments)
            .Include(t => t.ExternalLinks)
            .AsSplitQuery()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            ?? throw new McpException($"Task {taskId} not found. Call get_project_context to see valid task ids.");

        var projectId = task.Feature.ProjectId;
        var projectTasks = await LoadProjectHierarchyTasksAsync(db, projectId, cancellationToken);
        var readiness = TaskReadinessEvaluator.Evaluate(
            task,
            task.Feature.Project.ReadinessPolicy,
            projectTasks,
            task.AcceptanceCriteria,
            task.Comments);
        var numberedCriteria = TaskReadinessEvaluator.NumberCriteria(task.AcceptanceCriteria);

        var subtasksFlat = task.Subtasks.ToList();
        var subtasksByParent = subtasksFlat
            .Where(s => s.ParentSubtaskId.HasValue)
            .GroupBy(s => s.ParentSubtaskId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToList());

        StepSubtaskNode MapSubtask(Subtask s) => new(
            s.Id, s.ParentSubtaskId, s.Text, s.Completed, s.SortOrder, s.CreatedAt,
            subtasksByParent.TryGetValue(s.Id, out var kids) ? kids.Select(MapSubtask).ToList() : []);

        var subtaskTree = subtasksFlat
            .Where(s => s.ParentSubtaskId == null)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Id)
            .Select(MapSubtask)
            .ToList();

        var deps = await db.TaskDependencies
            .Where(d => d.TaskItemId == taskId || d.DependsOnTaskItemId == taskId)
            .Include(d => d.TaskItem)
            .Include(d => d.DependsOnTaskItem)
            .OrderBy(d => d.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var dependencies = deps.Select(d =>
        {
            var other = d.TaskItemId == taskId ? d.DependsOnTaskItem! : d.TaskItem!;
            return new StepDependencyItem(
                d.Id,
                d.TaskItemId == taskId ? "DependsOn" : "Blocks",
                d.Type.ToString(),
                new StepDependencyOther(other.Id, other.Name, other.Status.ToString(), other.ClaimedBy, other.Status == WorkStatus.Done),
                d.CreatedAt);
        }).ToList();
        var openBlockerCount = dependencies.Count(x => x.Direction == "DependsOn" && !x.Other.IsComplete);

        var recentComments = await db.TaskComments
            .Where(c => c.TaskItemId == taskId)
            .OrderByDescending(c => c.CreatedAt)
            .Take(20)
            .AsNoTracking()
            .Select(c => new TaskCommentDetail(c.Id, c.Text, c.Author, c.Type.ToString(), c.CreatedAt))
            .ToListAsync(cancellationToken);

        var relatedRequirements = await db.Requirements
            .Where(r => r.ProjectId == projectId && (r.TaskItemId == taskId || r.FeatureId == task.FeatureId))
            .OrderBy(r => r.Priority).ThenBy(r => r.SortOrder).ThenBy(r => r.Id)
            .AsNoTracking()
            .Select(r => new StepRequirementItem(
                r.Id, r.Text, r.Description, r.Priority.ToString(), r.Status.ToString(),
                r.TaskItemId == taskId ? "Task" : "Feature"))
            .ToListAsync(cancellationToken);

        var recentActivity = await db.ActivityEvents
            .Where(e => (e.EntityType == "Task" && e.EntityId == taskId) || e.TaskId == taskId || e.RelatedTaskId == taskId)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Take(20)
            .AsNoTracking()
            .Select(e => new StepActivityItem(e.Id, e.EventType, e.Actor, e.Message, e.BeforeJson, e.AfterJson, e.CreatedAt))
            .ToListAsync(cancellationToken);

        return new StepContextResult(
            new StepTaskInfo(
                task.Id, task.FeatureId, task.Name, task.ExecutiveSummary, task.Description,
                task.Impact, task.Plan, task.PlanUpdatedAt, task.PlanApprovedBy, task.PlanApprovedAt,
                task.Status.ToString(), task.Priority.ToString(), task.Assignee, task.ClaimedBy, task.ClaimedAt,
                task.SortOrder, task.CompletionOrder, task.StoryPoints, task.CreatedAt, task.UpdatedAt, task.CompletedAt,
                ApiEndpoints.MapExternalWorkItemLinks(task.ExternalLinks),
                task.CardType, task.AssignedRole, task.RequiredCapabilities, task.PreferredCli),
            new StepFeatureBreadcrumb(task.Feature.Id, task.Feature.Name, projectId, task.Feature.Project.Name),
            readiness,
            numberedCriteria.Select(n => new StepAcceptanceCriterionItem(
                n.Criterion.Id, n.Code, n.Criterion.Text, n.Criterion.Completed, n.Criterion.SortOrder,
                n.Criterion.PlanReference, n.Criterion.CreatedAt, n.Criterion.UpdatedAt)).ToList(),
            subtaskTree,
            dependencies,
            openBlockerCount,
            openBlockerCount > 0,
            recentComments,
            relatedRequirements,
            recentActivity);
    }

    [McpServerTool(Name = "query_tasks")]
    [Description("Query and filter tasks across ALL projects or scoped project(s)/feature(s). Filter by assignee, claimedBy, worker (matches assignee OR active claim), status(es), priority(ies), blocked state, unassigned/claimed/activeWork flags, externalNumber/provider/repo (for Fleet), or free-text q. Returns matching items plus status/priority/worker summary counts.")]
    public static async Task<TaskQueryResult> QueryTasks(
        ITaskQueryService queryService,
        [Description("Optional single project id to scope the query. Omit to query across all projects.")] int? projectId = null,
        [Description("Optional comma-separated project ids (e.g. '7,11') to scope across multiple projects.")] string? projectIds = null,
        [Description("Optional feature id filter (includes nested sub-features by default).")] int? featureId = null,
        [Description("Include nested child features when featureId is set (default true).")] bool includeSubfeatures = true,
        [Description("Optional parent task id to list nested child subtasks under that task.")] int? parentTaskId = null,
        [Description("Include nested subtasks (default true). Set false for top-level board tasks only.")] bool includeSubtasks = true,
        [Description("Optional filter over Assignee (case-insensitive substring unless exactMatch=true; pass 'unassigned' for unassigned tasks).")] string? assignee = null,
        [Description("Optional filter over active ClaimedBy holder (case-insensitive).")] string? claimedBy = null,
        [Description("Optional filter matching EITHER Assignee OR active ClaimedBy (case-insensitive). Ideal for finding everything assigned to or worked by one person/AI session.")] string? worker = null,
        [Description("Set true for case-insensitive exact match on assignee/claimedBy/worker instead of substring match.")] bool exactMatch = false,
        [Description("True to return only unassigned tasks; false to return only assigned tasks.")] bool? unassignedOnly = null,
        [Description("True to return only tasks with an active claim (or any claim when includeStaleClaims=true); false for unclaimed.")] bool? claimedOnly = null,
        [Description("True to return only tasks being actively worked (fresh claim OR InProgress status).")] bool? activeWorkOnly = null,
        [Description("Include expired/stale claims when evaluating claimedBy/worker/claimedOnly (default false).")] bool includeStaleClaims = false,
        [Description("Optional status or comma-separated statuses: Backlog, Todo, InProgress, Review, Done.")] string? status = null,
        [Description("Set true to exclude Done tasks.")] bool excludeDone = false,
        [Description("Optional priority or comma-separated priorities: Low, Medium, High, Critical.")] string? priority = null,
        [Description("True for dependency-blocked tasks only; false for ready/unblocked tasks only.")] bool? isBlocked = null,
        [Description("True for tasks linked to an external GitHub/Azure work item; false for unlinked local tasks.")] bool? hasExternalLink = null,
        [Description("Optional external provider filter (e.g. 'GitHub', 'AzureDevOps').")] string? externalProvider = null,
        [Description("Optional external GitHub/Azure issue or PR number to match (for Fleet card joins).")] int? externalNumber = null,
        [Description("Optional external repo filter ('owner/repo' or 'repo').")] string? externalRepo = null,
        [Description("Optional free-text search across task name, executiveSummary, description, feature, project, assignee, and claimedBy.")] string? q = null,
        [Description("Set true to include full markdown description on each result (default false to keep payloads compact).")] bool includeDescription = false,
        [Description("Optional sort field: updatedAt (default), createdAt, priority, status, completionOrder, sortOrder, name, id, claimedAt.")] string? sortBy = null,
        [Description("Optional sort direction: asc or desc.")] string? sortDir = null,
        [Description("Maximum tasks to return (default 100, clamped 1-500).")] int limit = 100,
        [Description("Offset for paging (default 0).")] int offset = 0,
        [Description("True for Definition-of-Ready tasks only; false for unready tasks only.")] bool? ready = null,
        [Description("True for tasks with explicit StoryPoints (>= 3); false for unestimated tasks.")] bool? estimated = null,
        [Description("True for tasks whose current plan revision is approved; false otherwise.")] bool? planApproved = null,
        CancellationToken cancellationToken = default)
    {
        List<int>? parsedProjectIds = null;
        if (!string.IsNullOrWhiteSpace(projectIds))
        {
            parsedProjectIds = [];
            foreach (var token in projectIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                    throw new McpException($"Invalid projectIds entry '{token}'. Expected positive integers.");
                if (!parsedProjectIds.Contains(parsed))
                    parsedProjectIds.Add(parsed);
            }
        }

        List<WorkStatus>? parsedStatuses = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            parsedStatuses = [];
            foreach (var token in status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<WorkStatus>(token, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    throw new McpException($"Invalid status '{token}'. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}.");
                if (!parsedStatuses.Contains(parsed))
                    parsedStatuses.Add(parsed);
            }
        }

        List<TaskPriority>? parsedPriorities = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            parsedPriorities = [];
            foreach (var token in priority.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<TaskPriority>(token, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    throw new McpException($"Invalid priority '{token}'. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}.");
                if (!parsedPriorities.Contains(parsed))
                    parsedPriorities.Add(parsed);
            }
        }

        try
        {
            var filter = new TaskQueryFilter(
                ProjectId: projectId,
                ProjectIds: parsedProjectIds,
                FeatureId: featureId,
                IncludeSubfeatures: includeSubfeatures,
                ParentTaskId: parentTaskId,
                IncludeSubtasks: includeSubtasks,
                Assignee: string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim(),
                ClaimedBy: string.IsNullOrWhiteSpace(claimedBy) ? null : claimedBy.Trim(),
                Worker: string.IsNullOrWhiteSpace(worker) ? null : worker.Trim(),
                ExactMatch: exactMatch,
                UnassignedOnly: unassignedOnly,
                ClaimedOnly: claimedOnly,
                ActiveWorkOnly: activeWorkOnly,
                IncludeStaleClaims: includeStaleClaims,
                Statuses: parsedStatuses,
                ExcludeDone: excludeDone,
                Priorities: parsedPriorities,
                IsBlocked: isBlocked,
                HasExternalLink: hasExternalLink,
                ExternalProvider: string.IsNullOrWhiteSpace(externalProvider) ? null : externalProvider.Trim(),
                ExternalNumber: externalNumber,
                ExternalRepo: string.IsNullOrWhiteSpace(externalRepo) ? null : externalRepo.Trim(),
                Query: string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
                IncludeDescription: includeDescription,
                SortBy: sortBy,
                SortDir: sortDir,
                Limit: limit,
                Offset: offset,
                Ready: ready,
                Estimated: estimated,
                PlanApproved: planApproved);

            return await queryService.QueryTasksAsync(filter, cancellationToken);
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "get_active_work")]
    [Description("Get a Fleet-ready snapshot of who (person or AI session) is actively working on or assigned to tasks across all projects or one project, grouped by worker with status counts, unclaimed InProgress tasks, and stale claims.")]
    public static async Task<ActiveWorkSnapshot> GetActiveWork(
        ITaskQueryService queryService,
        [Description("Optional project id to scope to one project; omit for all projects.")] int? projectId = null,
        [Description("Optional worker/assignee filter.")] string? worker = null,
        [Description("Set true for case-insensitive exact worker match (default false = substring).")] bool exactMatch = false,
        [Description("Set true to include Done tasks in worker status counts and assigned lists (default false).")] bool includeDone = false,
        CancellationToken cancellationToken = default)
    {
        if (projectId is <= 0)
            throw new McpException("projectId must be a positive integer.");

        return await queryService.GetActiveWorkAsync(
            new ActiveWorkFilter(projectId, string.IsNullOrWhiteSpace(worker) ? null : worker.Trim(), exactMatch, includeDone),
            cancellationToken);
    }

    /// <summary>
    /// Recommends ranked open tasks for a project; stale claims are treated as available (#429)
    /// so a crashed agent cannot park work permanently.
    /// </summary>
    [McpServerTool(Name = "get_next_tasks")]
    [Description("Recommend unfinished, unblocked project tasks by priority (Critical first), de-prioritising only tasks with fresh claims held by other actors. Claims past their TTL rank as available, and each result includes the reason, storyPoints, and readiness evaluation.")]
    public static async Task<IReadOnlyList<NextTask>> GetNextTasks(
        IDbContextFactory<AppDbContext> dbFactory,
        ClaimTtlSetting claimTtlSetting,
        [Description("The project id.")] int projectId,
        [Description("Optional actor label. Only fresh claims held by a different actor are de-prioritised.")] string? actor = null,
        [Description("Maximum results (default 5, clamped to 1-50).")] int limit = 5,
        [Description("Optional filter: true for Definition-of-Ready tasks only; false for unready tasks only.")] bool? ready = null,
        [Description("Optional filter: true for tasks with explicit StoryPoints (>= 3); false for unestimated tasks.")] bool? estimated = null,
        [Description("Optional filter: true for tasks whose current plan revision is approved; false otherwise.")] bool? planApproved = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken)
            ?? throw new McpException($"Project {projectId} not found.");

        var allProjectTasks = await db.Tasks.AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Include(t => t.Feature)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .Include(t => t.Dependencies)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        var statusById = allProjectTasks.ToDictionary(x => x.Id, x => x.Status);
        var openTasks = allProjectTasks.Where(t => t.Status != WorkStatus.Done).ToList();

        if (ready.HasValue || estimated.HasValue || planApproved.HasValue)
        {
            var readinessById = TaskReadinessEvaluator.EvaluateProject(project.ReadinessPolicy, allProjectTasks);
            openTasks = openTasks.Where(t =>
            {
                var r = readinessById.GetValueOrDefault(t.Id);
                if (ready.HasValue && (r?.IsReady ?? false) != ready.Value)
                    return false;
                if (estimated.HasValue && (t.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints) != estimated.Value)
                    return false;
                if (planApproved.HasValue && (r?.IsApproved ?? false) != planApproved.Value)
                    return false;
                return true;
            }).ToList();
        }

        // Shared ranker (#151/#188): identical canonical order, actor de-prioritisation, reason
        // strings, and 1–50 limit clamp as the REST GET /api/projects/{id}/next-tasks endpoint.
        var dependsOnByTask = openTasks
            .SelectMany(t => t.Dependencies)
            .ToLookup(d => d.TaskItemId, d => d.DependsOnTaskItemId);

        return TaskRanking.RankNextTasks(
                openTasks, statusById, dependsOnByTask, actor, limit,
                claimTtl: claimTtlSetting.Value,
                readinessPolicy: project.ReadinessPolicy,
                allProjectTasks: allProjectTasks)
            .Select(r => new NextTask(
                r.Task.Id, r.Task.Name, r.Task.Status.ToString(), r.Task.Priority.ToString(),
                r.Task.ClaimedBy, r.Reason, r.Task.StoryPoints, r.Readiness))
            .ToList();
    }

    [McpServerTool(Name = "update_task_status")]
    [Description("Change a task's status through the audit-aware service layer (writes a TaskStatusChanged activity event + StatusChange comment; no HTTP hop). Valid statuses: Backlog, Todo, InProgress, Review, Done. Enforces Definition of Ready when moving into InProgress from any other status under Enforce/EnforceWithApproval, and Definition of Done when moving -> Done.")]
    public static async Task<TaskStatusResult> UpdateTaskStatus(
        ITaskService taskService,
        [Description("The task id.")] int taskId,
        [Description("New status: Backlog | Todo | InProgress | Review | Done (case-insensitive).")] string status,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("Optional. Needed only to bypass an enforced Definition-of-Ready gate (any move into InProgress) or Definition-of-Done gate (-> Done) with a short explanation recorded as an audited Verification comment.")] string? overrideReason = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<WorkStatus>(status, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new McpException(
                $"Invalid status '{status}'. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}.");

        try
        {
            var updated = await taskService.ChangeStatusAsync(
                taskId, parsed, string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim(), cancellationToken, overrideReason);
            return new TaskStatusResult(
                updated.Id, updated.Name, updated.Status.ToString(),
                "Status updated; audit event recorded.");
        }
        catch (Exception ex) when (ex is FleetLeaseConflictException or FleetLeaseRequiredException)
        {
            throw new McpException(ex.Message);
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (DefinitionOfReadyNotMetException ex)
        {
            throw new McpException(FormatReadinessRefusal(ex));
        }
        catch (DefinitionOfDoneNotMetException ex)
        {
            // mcp-builder convention: the error tells the agent exactly what to do next.
            var list = string.Join("; ", ex.Unmet);
            throw new McpException(
                $"Task {taskId} cannot be marked Done: {ex.UnmetCount} acceptance criterion/criteria are not met ({list}). "
                + "Call list_acceptance_criteria to get their ids, complete each with mark_acceptance_criterion_done, "
                + "then retry this call. If a criterion genuinely will not be met, call update_task_status again with "
                + "overrideReason set to a short explanation of why the task is done despite them.");
        }
        catch (ValidationException ex)
        {
            // An over-length overrideReason. Without this the agent gets a framework-internal
            // error instead of a message naming the limit it just exceeded.
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "project_github_issue")]
    [Description("Atomically create a board task, verified GitHub link and audit together. Supply identity from a verified GitHub read. Identical same-project retries return the current card unchanged; conflicts require human reconciliation. Does not write to GitHub.")]
    public static async Task<ExternalWorkItemProjectionResponse> ProjectGitHubIssue(
        IExternalWorkItemService service,
        int featureId, string name, string repositoryExternalId, string repositoryOwner,
        string repositoryName, string externalNodeId, int externalNumber, string url,
        string? description = null, string? status = null, string? priority = null,
        string? assignee = null, double? sortOrder = null, string? actor = null,
        [Description("Optional override reason when projecting straight into InProgress under an enforced ReadinessPolicy; recorded as an audited Verification comment.")] string? overrideReason = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var dto = new ProjectInboundGitHubIssueDto(name, repositoryExternalId, repositoryOwner,
                repositoryName, externalNodeId, externalNumber, url, description, status, priority,
                assignee, sortOrder, actor ?? DefaultActor, overrideReason);
            var result = await service.ProjectInboundGitHubIssueAsync(
                ApiEndpoints.ToInboundGitHubIssueRequest(featureId, dto), dto.Actor, cancellationToken);
            return ApiEndpoints.MapExternalWorkItemProjection(result);
        }
        catch (ExternalWorkItemConflictException ex)
        {
            throw new McpException($"{ex.ConflictCode}: {ex.Message}");
        }
        catch (DefinitionOfReadyNotMetException ex) { throw new McpException(FormatReadinessRefusal(ex)); }
        catch (FeatureNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "create_task")]
    [Description("Create a task inside a feature through the audit-aware service layer (writes a Created comment + TaskCreated activity event; no HTTP hop). Defaults: status=Backlog, priority=Low. Returns the new task — pass its id to update_task_status, claim_task, or add_task_comment next.")]
    public static async Task<TaskDetailResult> CreateTask(
        ITaskService taskService,
        [Description("The feature id this task belongs to (from get_project_context).")] int featureId,
        [Description("Task name (required, <= 500 chars).")] string name,
        [Description("Optional task description (markdown).")] string? description = null,
        [Description("Optional initial status: Backlog | Todo | InProgress | Review | Done (case-insensitive). Defaults to Backlog.")] string? status = null,
        [Description("Optional initial priority: Low | Medium | High | Critical (case-insensitive). Defaults to Low.")] string? priority = null,
        [Description("Optional free-text assignee label.")] string? assignee = null,
        [Description("Optional finite task rank within the column; may be fractional. Defaults to appending after the feature's last task.")] double? sortOrder = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("Optional finite execution/completion order rank (decoupled from board sortOrder).")] double? completionOrder = null,
        [Description("Optional parent task id in the same feature for nested child subtasks.")] int? parentTaskId = null,
        [Description("Optional developer story points estimate (minimum 3; omit for null/Unestimated).")] int? storyPoints = null,
        [Description("Optional short non-technical summary (<= 1000 chars) exported to Executive Project Plans.")] string? executiveSummary = null,
        [Description("Optional why/value & blast-radius statement (<= 2000 chars).")] string? impact = null,
        [Description("Optional markdown execution & verification plan mapped to acceptance criteria (AC-1..N).")] string? plan = null,
        [Description("Optional override reason if creating directly in InProgress under an enforced ReadinessPolicy.")] string? overrideReason = null,
        [Description("Optional System Map Studio view slug linking this task to a diagram view.")] string? systemMapViewSlug = null,
        [Description("Optional System Map Studio node id linking this task to a node on the diagram.")] string? systemMapNodeId = null,
        [Description("Optional card type, one of the project's cardTypes from get_project_context (e.g. Bug, Task; case-insensitive).")] string? cardType = null,
        [Description("Optional squad role: frontend, backend, qa, infra, or any.")] string? assignedRole = null,
        [Description("Optional required CLI names: claude, codex, agy.")] string[]? requiredCapabilities = null,
        [Description("Optional preferred CLI: claude, codex, or agy.")] string? preferredCli = null,
        CancellationToken cancellationToken = default)
    {
        WorkStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<WorkStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                throw new McpException(
                    $"Invalid status '{status}'. Valid values: {string.Join(", ", Enum.GetNames<WorkStatus>())}.");
            parsedStatus = s;
        }

        TaskPriority? parsedPriority = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            if (!Enum.TryParse<TaskPriority>(priority, ignoreCase: true, out var p) || !Enum.IsDefined(p))
                throw new McpException(
                    $"Invalid priority '{priority}'. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}.");
            parsedPriority = p;
        }

        try
        {
            var created = await taskService.CreateAsync(
                new TaskCreate(featureId, name, description, parsedStatus, parsedPriority, assignee, sortOrder, completionOrder, parentTaskId, storyPoints, ExecutiveSummary: executiveSummary, Impact: impact, Plan: plan, OverrideReason: overrideReason, SystemMapViewSlug: systemMapViewSlug, SystemMapNodeId: systemMapNodeId, CardType: cardType, AssignedRole: assignedRole, RequiredCapabilities: requiredCapabilities, PreferredCli: preferredCli),
                string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim(),
                cancellationToken);
            return new TaskDetailResult(
                created.Id, created.FeatureId, created.Name, created.Description,
                created.Status.ToString(), created.Priority.ToString(), created.Assignee,
                created.SortOrder,
                "Task created; audit event recorded.",
                created.CompletionOrder,
                created.ParentTaskId,
                created.StoryPoints,
                created.ExecutiveSummary,
                created.Impact,
                created.Plan,
                created.PlanUpdatedAt,
                created.PlanApprovedBy,
                created.PlanApprovedAt,
                created.SystemMapViewSlug,
                created.SystemMapNodeId,
                created.CardType, created.AssignedRole, created.RequiredCapabilities, created.PreferredCli);
        }
        catch (FeatureNotFoundException)
        {
            throw new McpException($"Feature {featureId} not found. Call get_project_context to see valid feature ids.");
        }
        catch (DefinitionOfReadyNotMetException ex)
        {
            throw new McpException(FormatReadinessRefusal(ex));
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_task")]
    [Description("Delete a task through the audit-aware service layer (writes a TaskDeleted activity event before removal; no HTTP hop). Cascades to its subtasks, acceptance criteria, comments, and dependencies; the audit row remains. This is irreversible — confirm the id with get_task first.")]
    public static async Task<TaskDeleteResult> DeleteTask(
        ITaskService taskService,
        [Description("The task id to delete.")] int taskId,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await taskService.DeleteAsync(
                taskId, string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim(), cancellationToken);
            return new TaskDeleteResult(taskId, true, $"Task {taskId} deleted; audit event recorded.");
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (ExternalWorkItemConflictException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "add_task_comment")]
    [Description("Add a typed comment to a task's activity stream through the audit-aware service layer (writes a TaskCommentAdded activity event; no HTTP hop). Use this to record decisions, questions, blockers, or handoffs as you work. Valid types: Note, Decision, Question, Blocked, Handoff, Verification, Comment (defaults to Note).")]
    public static async Task<TaskCommentResult> AddTaskComment(
        ITaskService taskService,
        [Description("The task id to comment on.")] int taskId,
        [Description("Comment text (required, non-empty).")] string text,
        [Description("Comment type: Note | Decision | Question | Blocked | Handoff | Verification | Comment (case-insensitive). Defaults to Note.")] string? type = null,
        [Description("Optional comment author label.")] string? author = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        CommentType commentType = CommentType.Note;
        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!Enum.TryParse<CommentType>(type, ignoreCase: true, out var parsed)
                || !taskService.IsUserCommentType(parsed))
                throw new McpException(
                    $"Invalid comment type '{type}'. Valid values: {string.Join(", ", KanbanFlow.Services.TaskService.AllowedUserCommentTypes)}.");
            commentType = parsed;
        }

        try
        {
            var comment = await taskService.AddCommentAsync(
                taskId, text, author, commentType,
                string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim(), cancellationToken);
            return new TaskCommentResult(
                comment.Id, comment.TaskItemId, comment.Text, comment.Author,
                comment.Type.ToString(), comment.CreatedAt);
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "assign_task")]
    [Description("Assign or unassign a task through the audit-aware service layer, optionally claiming it (claim=true) and moving Backlog/Todo tasks to InProgress (startWork=true) atomically so AI agents, humans, and Fleet know who owns and is working on the task. When startWork=true under an enforced ReadinessPolicy, pass overrideReason if readiness requirements are unmet.")]
    public static async Task<TaskAssignmentResult> AssignTask(
        ITaskService taskService,
        ClaimTtlSetting claimTtlSetting,
        [Description("The task id to assign or unassign.")] int taskId,
        [Description("Person or AI session name to assign, or empty/null to clear Assignee.")] string? assignee = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("When true, also claim/renew an active worker lease on this task in the same transaction.")] bool claim = false,
        [Description("When true, move Backlog or Todo tasks to InProgress in the same transaction.")] bool startWork = false,
        [Description("Optional override reason when startWork=true transitions Backlog/Todo -> InProgress under an enforced ReadinessPolicy.")] string? overrideReason = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var updated = await taskService.AssignAsync(
                taskId, assignee, NormalizeActor(actor), claim, startWork, overrideReason, cancellationToken);
            var now = DateTime.UtcNow;
            var isClaimActive = ClaimPolicy.IsActiveClaim(
                updated.ClaimedBy, updated.ClaimedAt, now, claimTtlSetting.Value);
            var activeWorker = ClaimPolicy.ResolveActiveWorker(
                updated.Status, updated.Assignee, updated.ClaimedBy, updated.ClaimedAt, now, claimTtlSetting.Value);
            var msg = string.IsNullOrWhiteSpace(updated.Assignee)
                ? "Task unassigned."
                : $"Task assigned to {updated.Assignee}{(claim ? $" and claimed by {updated.ClaimedBy}" : string.Empty)}.";
            return new TaskAssignmentResult(
                updated.Id,
                updated.Name,
                updated.Status.ToString(),
                updated.Assignee,
                updated.ClaimedBy,
                updated.ClaimedAt,
                isClaimActive,
                activeWorker,
                msg);
        }
        catch (Exception ex) when (ex is FleetLeaseConflictException or FleetLeaseRequiredException) { throw new McpException(ex.Message); }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (DefinitionOfReadyNotMetException ex)
        {
            throw new McpException(FormatReadinessRefusal(ex));
        }
        catch (TaskClaimConflictException ex)
        {
            throw new McpException(
                $"Task {taskId} has a fresh claim held by {ex.ClaimedBy}. Retry claim_task once the claim has passed its configured TTL.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "approve_task_plan")]
    [Description("Approve a task's current non-empty implementation plan revision for Definition-of-Ready enforcement (EnforceWithApproval). Emits a TaskPlanApproved activity event.")]
    public static async Task<PlanApprovalResult> ApproveTaskPlan(
        ITaskService taskService,
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The task id whose plan to approve.")] int taskId,
        [Description("Optional actor label recorded as PlanApprovedBy (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var approved = await taskService.ApprovePlanAsync(taskId, NormalizeActor(actor), cancellationToken);
            var readiness = await BuildTaskReadinessAsync(dbFactory, taskId, cancellationToken);
            return new PlanApprovalResult(
                approved.Id,
                approved.PlanUpdatedAt,
                approved.PlanApprovedBy,
                approved.PlanApprovedAt,
                readiness,
                $"Plan approved by {approved.PlanApprovedBy}; TaskPlanApproved activity event recorded.");
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "claim_task")]
    [Description("Claim a task for an actor through the audit-aware service layer (no HTTP hop). Automatically assigns unassigned tasks to the claiming actor (preserving an existing assignee unless assignToActor=true). Audit behavior: a new claim writes TaskClaimed; a fresh same-actor renewal writes a TaskClaimHeartbeat event; an expired same-actor renewal writes TaskClaimRenewed; takeover of a stale claim writes TaskClaimStolen. Claim before starting work so other agents skip it. Re-claiming by the same actor RENEWS the claim: call it periodically during long work to keep the lease alive, or the claim expires at the TTL and another agent may take the task over.")]
    public static async Task<TaskClaimResult> ClaimTask(
        ITaskService taskService,
        [Description("The task id to claim.")] int taskId,
        [Description("Actor claiming the task (required, non-empty).")] string actor,
        [Description("Optional. By default (null) claims also assign unassigned tasks while preserving an existing assignee. Set true to overwrite Assignee with actor, or false to leave Assignee untouched.")] bool? assignToActor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var claimed = await taskService.ClaimAsync(taskId, actor, cancellationToken, assignToActor);
            return new TaskClaimResult(
                claimed.Id, claimed.Name, claimed.ClaimedBy, claimed.ClaimedAt,
                $"Task claimed by {claimed.ClaimedBy}; claim lease is active.",
                claimed.Assignee,
                !string.IsNullOrWhiteSpace(claimed.ClaimedBy));
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (TaskClaimConflictException ex)
        {
            throw new McpException(
                $"Task {taskId} has a fresh claim held by {ex.ClaimedBy}. Retry claim_task once the claim has passed its configured TTL.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "release_task")]
    [Description("Release a task you previously claimed so other actors can pick it up. An actual release records a TaskReleased activity event. An already unclaimed task needs no change.")]
    public static async Task<TaskClaimResult> ReleaseTask(
        ITaskService taskService,
        [Description("The task id to release.")] int taskId,
        [Description("Optional actor releasing the task (default 'mcp-agent'). Must match the current claimant.")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var released = await taskService.ReleaseAsync(
                taskId, string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim(), cancellationToken);
            return new TaskClaimResult(
                released.Id, released.Name, released.ClaimedBy, released.ClaimedAt,
                "Task is unclaimed.",
                released.Assignee,
                false);
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (TaskClaimConflictException ex)
        {
            throw new McpException(
                $"Task {taskId} is claimed by {ex.ClaimedBy}, not by the releasing actor. Only {ex.ClaimedBy} can release it.");
        }
        catch (TaskClaimStateChangedException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "unblock_worker_card")]
    [Description("Clear a workerBlocked stall flag so an operator can lease or start the card again. Resets stallRetryCount and writes an audited note. Does not change claim ownership.")]
    public static async Task<WorkerLeaseState> UnblockWorkerCard(
        WorkerLeaseService leases,
        [Description("The task id to unblock.")] int taskId,
        [Description("Operator clearing the block (required, non-empty).")] string actor,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await leases.UnblockAsync(taskId, actor, cancellationToken);
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    // ── Acceptance-criteria tools (#438) — the tools the Definition-of-Done gate needs ──
    // #428 gated Done on unmet acceptance criteria across all four transition paths. Until this
    // block existed the native server had NO acceptance-criteria tools at all, so an agent on
    // POST /mcp that hit the gate could not list the criteria blocking it, let alone complete one:
    // its only exit was update_task_status's overrideReason. The gate's escape hatch became the
    // DEFAULT path for native-MCP agents because it was the only path, which inverts the intent of
    // #428 — the audit trail fills with overrides meaning "the tool was missing" rather than
    // "a human judged this done anyway".
    //
    // Criteria use the shared audited save boundary, as do REST and the existing Blazor editors.
    // Their events retain task context so both MCP readers and the card show the same history.

    [McpServerTool(Name = "list_acceptance_criteria")]
    [Description("List a task's acceptance criteria with their canonical AC-N codes, planReference, and completion state, ordered as they appear on the card. Call this when update_task_status refuses a move to Done, to see exactly which criteria are unmet and get the ids to pass to mark_acceptance_criterion_done.")]
    public static async Task<IReadOnlyList<AcceptanceCriterionResult>> ListAcceptanceCriteria(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The task id.")] int taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (!await db.Tasks.AnyAsync(t => t.Id == taskId, cancellationToken))
            throw new McpException($"Task {taskId} not found. Call get_project_context to see valid task ids.");

        var criteria = await db.AcceptanceCriteria.AsNoTracking()
            .Where(c => c.TaskItemId == taskId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

        return TaskReadinessEvaluator.NumberCriteria(criteria)
            .Select(n => new AcceptanceCriterionResult(
                n.Criterion.Id, n.Criterion.TaskItemId, n.Criterion.Text, n.Criterion.Completed, n.Criterion.SortOrder,
                "Listed.", n.Code, n.Criterion.PlanReference))
            .ToList();
    }

    [McpServerTool(Name = "list_project_activity")]
    [Description("Read retained project change history, including deleted items. Returns items, total and nextBeforeId; pass nextBeforeId as beforeId to read older events. Actor is reported attribution, not authenticated identity.")]
    public static async Task<ActivityPage> ListProjectActivity(IDbContextFactory<AppDbContext> dbFactory,
        int projectId, int? limit = null, int? beforeId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            var page = await ActivityLogReader.ReadAsync(db, projectId: projectId, limit: limit, beforeId: beforeId, ct: cancellationToken);
            if (page.Total == 0 && !await db.Projects.AnyAsync(p => p.Id == projectId, cancellationToken))
                throw new McpException($"Project {projectId} not found.");
            return page;
        }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "list_task_activity")]
    [Description("Read retained task history including subtasks, acceptance checks, requirements and dependency changes. Returns items, total and nextBeforeId; pass nextBeforeId as beforeId for older events, including after deletion.")]
    public static async Task<ActivityPage> ListTaskActivity(IDbContextFactory<AppDbContext> dbFactory,
        int taskId, int? limit = null, int? beforeId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            var page = await ActivityLogReader.ReadAsync(db, taskId: taskId, limit: limit, beforeId: beforeId, ct: cancellationToken);
            if (page.Total == 0 && !await db.Tasks.AnyAsync(t => t.Id == taskId, cancellationToken))
                throw new McpException($"Task {taskId} not found.");
            return page;
        }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "create_acceptance_criterion")]
    [Description("Add an acceptance criterion to a task (with optional planReference linking to Task.Plan). Criteria are part of Definition of Ready (>= 1) and Definition of Done: once a task has any, update_task_status refuses to move it to Done until they are all complete (or an overrideReason is given). Returns the new criterion with its AC-N code.")]
    public static async Task<AcceptanceCriterionResult> CreateAcceptanceCriterion(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The task id this criterion belongs to.")] int taskId,
        [Description("The criterion text (required, <= 1000 chars) — a checkable statement.")] string text,
        [Description("Optional rank within the task's criteria, 0 or greater. Defaults to appending after the last one.")] int? sortOrder = null,
        [Description("Optional initial completion state (defaults to false).")] bool completed = false,
        [Description("Optional reference into the task's Plan (<= 64 chars, e.g. 'Step 2').")] string? planReference = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new McpException("Text is required and cannot be blank.");
        if (sortOrder is < 0)
            throw new McpException("sortOrder must be 0 or greater.");
        if (text.Trim().Length > MaxCriterionTextLength)
            throw new McpException($"Text must be {MaxCriterionTextLength} characters or fewer.");

        ITaskService taskService = new TaskService(dbFactory);
        AcceptanceCriterion criterion;
        try
        {
            criterion = await taskService.AddAcceptanceCriterionAsync(
                taskId, text, sortOrder, completed, planReference, DefaultActor, cancellationToken);
        }
        catch (TaskNotFoundException)
        {
            throw new McpException($"Task {taskId} not found. Call get_project_context to see valid task ids.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var taskStatus = await db.Tasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => t.Status).FirstAsync(cancellationToken);
        var code = await ResolveCriterionCodeAsync(db, taskId, criterion.Id, cancellationToken);
        var message = taskStatus == WorkStatus.Done
            ? $"Criterion created, but task {taskId} is already Done — the Definition-of-Done gate "
              + "only runs on a transition INTO Done, so this does not reopen it or block anything."
            : "Criterion created. The task cannot move to Done until it is complete.";

        return new AcceptanceCriterionResult(
            criterion.Id, criterion.TaskItemId, criterion.Text, criterion.Completed, criterion.SortOrder,
            message, code, criterion.PlanReference);
    }

    [McpServerTool(Name = "mark_acceptance_criterion_done")]
    [Description("Mark one acceptance criterion complete (or, with completed=false, reopen it). This is the FIRST remedy when update_task_status refuses a move to Done: complete the criteria it names, then retry the move. Use overrideReason only when a criterion genuinely will not be met.")]
    public static async Task<AcceptanceCriterionResult> MarkAcceptanceCriterionDone(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The acceptance criterion id (from list_acceptance_criteria or get_task).")] int acId,
        [Description("Optional. true (the default) completes the criterion; false reopens it.")] bool completed = true,
        CancellationToken cancellationToken = default)
    {
        ITaskService taskService = new TaskService(dbFactory);
        AcceptanceCriterion criterion;
        try
        {
            criterion = await taskService.UpdateAcceptanceCriterionAsync(
                taskId: 0,
                criterionId: acId,
                completed: completed,
                actor: DefaultActor,
                ct: cancellationToken);
        }
        catch (AcceptanceCriterionNotFoundException)
        {
            throw new McpException(
                $"Acceptance criterion {acId} not found. Call list_acceptance_criteria for a task to see valid ids.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var remaining = await db.AcceptanceCriteria
            .CountAsync(c => c.TaskItemId == criterion.TaskItemId && !c.Completed, cancellationToken);
        var code = await ResolveCriterionCodeAsync(db, criterion.TaskItemId, criterion.Id, cancellationToken);
        var verb = completed ? "completed" : "reopened";
        var message = remaining == 0
            ? $"Criterion {verb}. No unmet criteria remain on task {criterion.TaskItemId} — update_task_status can now move it to Done."
            : $"Criterion {verb}. {remaining} criterion/criteria still unmet on task {criterion.TaskItemId}.";

        return new AcceptanceCriterionResult(
            criterion.Id, criterion.TaskItemId, criterion.Text, criterion.Completed, criterion.SortOrder,
            message, code, criterion.PlanReference);
    }

    [McpServerTool(Name = "update_acceptance_criterion")]
    [Description("Update an acceptance criterion's text, completion, rank, or planReference. Omitted arguments are left unchanged. To only tick a criterion off, prefer mark_acceptance_criterion_done.")]
    public static async Task<AcceptanceCriterionResult> UpdateAcceptanceCriterion(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The acceptance criterion id.")] int acId,
        [Description("Optional new text (<= 1000 chars). Omit to leave unchanged; blank is rejected.")] string? text = null,
        [Description("Optional new completion state. Omit to leave unchanged.")] bool? completed = null,
        [Description("Optional new rank within the task's criteria, 0 or greater. Omit to leave unchanged.")] int? sortOrder = null,
        [Description("Optional reference into the task's Plan (<= 64 chars). Omit to leave unchanged.")] string? planReference = null,
        [Description("Set true to clear planReference back to null.")] bool clearPlanReference = false,
        CancellationToken cancellationToken = default)
    {
        if (sortOrder is < 0)
            throw new McpException("sortOrder must be 0 or greater.");
        if (text is not null)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new McpException("Text cannot be blank. Omit the argument to leave it unchanged.");
            if (text.Trim().Length > MaxCriterionTextLength)
                throw new McpException($"Text must be {MaxCriterionTextLength} characters or fewer.");
        }

        ITaskService taskService = new TaskService(dbFactory);
        AcceptanceCriterion criterion;
        try
        {
            criterion = await taskService.UpdateAcceptanceCriterionAsync(
                taskId: 0,
                criterionId: acId,
                text: text,
                completed: completed,
                sortOrder: sortOrder,
                planReference: planReference,
                clearPlanReference: clearPlanReference,
                actor: DefaultActor,
                ct: cancellationToken);
        }
        catch (AcceptanceCriterionNotFoundException)
        {
            throw new McpException(
                $"Acceptance criterion {acId} not found. Call list_acceptance_criteria for a task to see valid ids.");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var code = await ResolveCriterionCodeAsync(db, criterion.TaskItemId, criterion.Id, cancellationToken);

        return new AcceptanceCriterionResult(
            criterion.Id, criterion.TaskItemId, criterion.Text, criterion.Completed, criterion.SortOrder,
            "Criterion updated.", code, criterion.PlanReference);
    }

    // ── Ideas inbox tools (#180 Phase 3) — native parity with the /api/ideas REST surface ──
    // All five route through IIdeaService (the single audit boundary) instead of touching
    // EF directly, so every mutation writes its ActivityEvent exactly like the REST/Blazor paths.

    [McpServerTool(Name = "create_idea")]
    [Description("Capture a new idea in the inbox through the audit-aware service layer (writes an IdeaCreated activity event; no HTTP hop). Always starts status=New. Returns the new idea — triage it with update_idea or promote it with promote_idea.")]
    public static async Task<IdeaResult> CreateIdea(
        IIdeaService ideaService,
        [Description("Idea title (required, <= 500 chars).")] string title,
        [Description("Optional markdown brain-dump body.")] string? body = null,
        [Description("Optional markdown plan (problem · approach · scope · value).")] string? plan = null,
        [Description("Optional comma-separated tags.")] string? tags = null,
        [Description("Optional priority: Low | Medium | High | Critical (case-insensitive).")] string? priority = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var parsedPriority = ParsePriority(priority);
        try
        {
            var idea = await ideaService.CreateAsync(
                new IdeaCreate(title, body, plan, tags, parsedPriority),
                NormalizeActor(actor), cancellationToken);
            return MapIdea(idea);
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "list_ideas")]
    [Description("List ideas newest-first with optional status, tag, and free-text filters. Use to triage the inbox before promoting. Returns up to 'limit' ideas (default 100).")]
    public static async Task<IReadOnlyList<IdeaResult>> ListIdeas(
        IIdeaService ideaService,
        [Description("Optional status filter: New | Triaging | Promoted | Archived | Rejected (case-insensitive).")] string? status = null,
        [Description("Optional case-insensitive tag substring filter.")] string? tag = null,
        [Description("Optional case-insensitive search across title and body.")] string? q = null,
        [Description("Max results (default 100, clamped 1-500 by the service).")] int? limit = null,
        [Description("Offset for paging (default 0).")] int? offset = null,
        CancellationToken cancellationToken = default)
    {
        var statusFilter = ParseIdeaStatus(status);
        // Service materialises the entities; enums are projected to strings in memory below.
        var ideas = await ideaService.ListAsync(statusFilter, tag, q, limit ?? 100, offset ?? 0, cancellationToken);
        return ideas.Select(MapIdea).ToList();
    }

    [McpServerTool(Name = "get_idea")]
    [Description("Return one idea in detail (title, body, plan, status, tags, priority, promoted project id). Errors if the idea does not exist.")]
    public static async Task<IdeaResult> GetIdea(
        IIdeaService ideaService,
        [Description("The idea id (from list_ideas).")] int ideaId,
        CancellationToken cancellationToken = default)
    {
        var idea = await ideaService.GetByIdAsync(ideaId, cancellationToken)
            ?? throw new McpException($"Idea {ideaId} not found.");
        return MapIdea(idea);
    }

    [McpServerTool(Name = "update_idea")]
    [Description("Update mutable idea fields (title, body, plan, status, tags, priority) through the audit-aware service layer (writes an IdeaUpdated activity event; no HTTP hop). Omitted/null fields are left unchanged. Use clearPriority to unset priority. Idempotent when nothing changes.")]
    public static async Task<IdeaResult> UpdateIdea(
        IIdeaService ideaService,
        [Description("The idea id to update.")] int ideaId,
        [Description("Required: workflowVersion from the idea read you are editing. Reload after a conflict; never fetch a new version just to replay stale fields.")] int expectedWorkflowVersion,
        [Description("New title (<= 500 chars), or omit to leave unchanged.")] string? title = null,
        [Description("New markdown body, or omit.")] string? body = null,
        [Description("New markdown plan, or omit.")] string? plan = null,
        [Description("New status: New | Triaging | Archived | Rejected (case-insensitive), or omit. 'Promoted' is derived and terminal: it is rejected here (promote_idea is its only writer — it also creates the linked project), and an idea that is ALREADY promoted cannot be moved to any other status either. Its other fields stay editable — just omit status.")] string? status = null,
        [Description("New comma-separated tags, or omit.")] string? tags = null,
        [Description("New priority: Low | Medium | High | Critical (case-insensitive), or omit/null to keep unchanged unless clearPriority is true.")] string? priority = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        [Description("Set to true to unset the current priority. Omit priority when clearing it; omit, null, or false preserves the current priority.")] bool? clearPriority = null,
        CancellationToken cancellationToken = default)
    {
        var parsedStatus = ParseIdeaStatus(status);
        var parsedPriority = ParsePriority(priority);
        try
        {
            var idea = await ideaService.UpdateAsync(
                ideaId, new IdeaUpdate(title, body, plan, parsedStatus, tags, parsedPriority, expectedWorkflowVersion, clearPriority == true),
                NormalizeActor(actor), cancellationToken);
            return MapIdea(idea);
        }
        catch (IdeaNotFoundException)
        {
            throw new McpException($"Idea {ideaId} not found.");
        }
        catch (KanbanFlow.Models.Workflows.WorkflowException ex)
        {
            throw new McpException($"{ex.Code}: {ex.Message}");
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "promote_idea")]
    [Description("Promote an idea into a new project (Title→Name, Body→Description, Plan→Goals) through the audit-aware service layer (writes IdeaPromoted + ProjectCreatedFromIdea activity events; no HTTP hop). Fails if the idea is already promoted. Returns the idea id and the new project id.")]
    public static async Task<IdeaPromotionResult> PromoteIdea(
        IIdeaService ideaService,
        [Description("The idea id to promote.")] int ideaId,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await ideaService.PromoteAsync(ideaId, NormalizeActor(actor), ct: cancellationToken);
            return new IdeaPromotionResult(
                result.IdeaId, result.ProjectId,
                $"Idea {result.IdeaId} promoted to project {result.ProjectId}");
        }
        catch (IdeaNotFoundException)
        {
            throw new McpException($"Idea {ideaId} not found.");
        }
        catch (KanbanFlow.Models.Workflows.WorkflowException ex)
        {
            throw new McpException($"{ex.Code}: {ex.Message}");
        }
        catch (ValidationException ex)
        {
            // e.g. the idea is already promoted — surface the service's reason verbatim.
            throw new McpException(ex.Message);
        }
    }

    // ── Knowledge-graph memory tools (#224) — the official MCP memory server contract ──
    // Drop-in implementation of modelcontextprotocol/servers src/memory's 8-tool surface (9 here:
    // read_graph/search_nodes/open_nodes are split reads) on the bi-temporal memory store (#221):
    //   entity.name         -> MemoryNode.Content (identity text; resolved by exact match among
    //                          CURRENT nodes in the namespace)
    //   entity.entityType   -> MemoryNode.Tags (free label); MemoryType defaults to Semantic
    //   entity.observations -> Observation rows (AddObservationAsync)
    //   relation {from,to,relationType} -> MemoryRelation MemoryNode->MemoryNode edge
    // The namespace is MemoryScope.Agent + ScopeKey "knowledge-graph" by default; every tool takes an
    // optional scopeKey so agents can partition graphs, and the zero-arg default always works.
    // Mutations route ONLY through IMemoryService (the #88 single audit boundary); search_nodes reads
    // through IMemorySearch (#223 hybrid retrieval, degrades to keyword+recency without ZeroRouter).
    // ONLY read_graph rides the capped ReadGraphAsync (a whole-graph payload bound, documented
    // there). Everything else — name resolution, mutation dedupe + cascade, and the
    // search_nodes/open_nodes output shaping — is uncapped or id-targeted
    // (ListAsync / GetObservationsForNodesAsync / GetMemoryNodeRelationsAsync), so correctness
    // never degrades as the namespace grows (Gemini + Copilot reviews, PR #259).

    private const string DefaultKnowledgeGraphScopeKey = "knowledge-graph";

    [McpServerTool(Name = "create_entities")]
    [Description("Create multiple new entities in the knowledge-graph memory. Entities whose name already exists are ignored; returns only the newly created entities (official MCP memory contract). Each create writes MemoryCreated/ObservationAdded audit events; no HTTP hop.")]
    public static async Task<IReadOnlyList<MemoryEntity>> CreateEntities(
        IMemoryService memoryService,
        [Description("Entities to create: [{name, entityType, observations}]. 'name' is the unique identity text, 'entityType' a free-form label (e.g. 'person', 'project'), 'observations' an optional array of atomic facts about the entity.")]
        IReadOnlyList<MemoryEntityInput> entities,
        [Description("Optional memory namespace key (default 'knowledge-graph', the shared agent graph).")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (entities is null)
            throw new McpException("entities is required: pass an array of {name, entityType, observations}.");

        // Validate the WHOLE batch before mutating anything, so an invalid item can't leave a
        // half-created batch behind.
        foreach (var entity in entities)
        {
            if (entity is null || string.IsNullOrWhiteSpace(entity.Name))
                throw new McpException("Every entity requires a non-empty 'name' (the unique identity text).");
            foreach (var observation in entity.Observations ?? [])
            {
                if (string.IsNullOrWhiteSpace(observation))
                    throw new McpException($"Entity '{entity.Name.Trim()}' has a blank observation; observations must be non-empty text.");
            }
        }

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        var created = new List<MemoryEntity>();
        try
        {
            foreach (var entity in entities)
            {
                var name = entity.Name.Trim();
                if (byName.ContainsKey(name))
                    continue; // official behavior: silently ignore existing names (and in-batch duplicates)

                var node = await memoryService.CreateNodeAsync(
                    new MemoryNodeCreate(MemoryType.Semantic, MemoryScope.Agent, key, name, Tags: entity.EntityType),
                    who, cancellationToken);
                byName[node.Content] = node;

                var observations = new List<string>();
                foreach (var observation in entity.Observations ?? [])
                {
                    var added = await memoryService.AddObservationAsync(node.Id, observation, source: null, who, cancellationToken);
                    observations.Add(added.Content);
                }

                created.Add(new MemoryEntity(node.Content, node.Tags ?? string.Empty, observations));
            }
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        return created;
    }

    [McpServerTool(Name = "create_relations")]
    [Description("Create multiple new relations between existing knowledge-graph entities. Relations are directed, in active voice (e.g. 'works_at'). Exact duplicates are skipped; returns only the newly created relations. Errors if a referenced entity does not exist (create it with create_entities first). Writes RelationAdded audit events.")]
    public static async Task<IReadOnlyList<MemoryRelationDto>> CreateRelations(
        IMemoryService memoryService,
        [Description("Relations to create: [{from, to, relationType}]. 'from'/'to' are entity names; 'relationType' is an active-voice verb.")]
        IReadOnlyList<MemoryRelationInput> relations,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (relations is null)
            throw new McpException("relations is required: pass an array of {from, to, relationType}.");
        foreach (var relation in relations)
        {
            if (relation is null
                || string.IsNullOrWhiteSpace(relation.From)
                || string.IsNullOrWhiteSpace(relation.To)
                || string.IsNullOrWhiteSpace(relation.RelationType))
                throw new McpException("Every relation requires non-empty 'from', 'to', and 'relationType' values.");
        }

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        // Resolve every endpoint BEFORE mutating (a missing entity fails the whole batch cleanly,
        // matching create_entities' validate-first shape), and collect the endpoint ids so the
        // duplicate check below is id-targeted — correct at any namespace size, unlike the capped
        // graph read (Gemini review, PR #259).
        var resolved = relations
            .Select(r => (From: ResolveEntity(byName, r.From), To: ResolveEntity(byName, r.To), Verb: r.RelationType.Trim()))
            .ToList();
        var endpointIds = resolved.SelectMany(r => new[] { r.From.Id, r.To.Id }).ToHashSet();

        // Existing edges touching the request's endpoints, for the official skip-exact-duplicates behavior.
        var existing = (await memoryService.GetMemoryNodeRelationsAsync(endpointIds, cancellationToken))
            .Select(r => (r.FromId, r.RelationType, r.ToId))
            .ToHashSet();

        var created = new List<MemoryRelationDto>();
        try
        {
            foreach (var (fromNode, toNode, verb) in resolved)
            {
                if (!existing.Add((fromNode.Id, verb, toNode.Id)))
                    continue; // official behavior: skip exact duplicates (including in-batch repeats)

                await memoryService.AddRelationAsync(
                    "MemoryNode", fromNode.Id, verb, "MemoryNode", toNode.Id, who, cancellationToken);
                created.Add(new MemoryRelationDto(fromNode.Content, toNode.Content, verb));
            }
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        return created;
    }

    [McpServerTool(Name = "add_observations")]
    [Description("Add new observations (atomic facts) to existing knowledge-graph entities. Observations already present on an entity are skipped; returns the observations actually added per entity. Errors if an entity does not exist (official MCP memory contract). Writes ObservationAdded audit events.")]
    public static async Task<IReadOnlyList<ObservationAdditionResult>> AddObservations(
        IMemoryService memoryService,
        [Description("Additions: [{entityName, contents}]. 'contents' is an array of observation strings to add to the named entity.")]
        IReadOnlyList<MemoryObservationInput> observations,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (observations is null)
            throw new McpException("observations is required: pass an array of {entityName, contents}.");
        foreach (var addition in observations)
        {
            if (addition is null || string.IsNullOrWhiteSpace(addition.EntityName))
                throw new McpException("Every addition requires a non-empty 'entityName'.");
            foreach (var content in addition.Contents ?? [])
            {
                if (string.IsNullOrWhiteSpace(content))
                    throw new McpException($"Entity '{addition.EntityName.Trim()}' has a blank observation; observations must be non-empty text.");
            }
        }

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        // Resolve every target BEFORE mutating (validate-first, like create_entities), then fetch
        // existing observation contents id-targeted — correct at any namespace size, unlike the
        // capped graph read (Gemini review, PR #259).
        var targets = observations
            .Select(a => (Node: ResolveEntity(byName, a.EntityName), a.Contents))
            .ToList();
        var targetIds = targets.Select(t => t.Node.Id).ToHashSet();

        var existingByNode = (await memoryService.GetObservationsForNodesAsync(targetIds, cancellationToken))
            .GroupBy(o => o.MemoryNodeId)
            .ToDictionary(g => g.Key, g => g.Select(o => o.Content).ToHashSet(StringComparer.Ordinal));

        var results = new List<ObservationAdditionResult>();
        try
        {
            foreach (var (node, contents) in targets)
            {
                if (!existingByNode.TryGetValue(node.Id, out var present))
                    existingByNode[node.Id] = present = new HashSet<string>(StringComparer.Ordinal);

                var added = new List<string>();
                foreach (var content in contents ?? [])
                {
                    var trimmed = content.Trim();
                    if (!present.Add(trimmed))
                        continue; // already observed (or repeated within this batch) — skip, per contract

                    var observation = await memoryService.AddObservationAsync(node.Id, trimmed, source: null, who, cancellationToken);
                    added.Add(observation.Content);
                }

                results.Add(new ObservationAdditionResult(node.Content, added));
            }
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        return results;
    }

    [McpServerTool(Name = "delete_entities")]
    [Description("Delete entities from the knowledge-graph memory by name, cascading their relations. Missing names are silently skipped (official MCP memory contract). Deletion is the store's soft-supersede — history stays queryable; the entity just leaves the current graph. Writes RelationDeleted + MemorySuperseded audit events.")]
    public static async Task<EntityDeletionResult> DeleteEntities(
        IMemoryService memoryService,
        [Description("Names of the entities to delete.")] IReadOnlyList<string> entityNames,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (entityNames is null)
            throw new McpException("entityNames is required: pass an array of entity names to delete.");

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        // Cascade source: edges touching the DELETED nodes, fetched id-targeted so no edge is missed
        // when the namespace outgrows the capped graph read (Gemini review, PR #259).
        var doomedIds = entityNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Where(byName.ContainsKey)
            .Select(n => byName[n].Id)
            .ToHashSet();
        var cascadeEdges = await memoryService.GetMemoryNodeRelationsAsync(doomedIds, cancellationToken);

        var deleted = new List<string>();
        try
        {
            foreach (var rawName in entityNames.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                var name = rawName.Trim();
                if (!byName.TryGetValue(name, out var node))
                    continue; // silent no-op on missing names, per contract

                // Cascade: remove every knowledge-graph edge touching the node before retiring it, so
                // the deletion is explicit in the audit trail (not just invisible-by-filtering).
                foreach (var relation in cascadeEdges.Where(r => r.FromId == node.Id || r.ToId == node.Id))
                {
                    await memoryService.DeleteRelationAsync(
                        relation.FromType, relation.FromId, relation.RelationType,
                        relation.ToType, relation.ToId, who, cancellationToken);
                }

                await memoryService.DeleteNodeAsync(node.Id, who, cancellationToken);
                byName.Remove(name);
                deleted.Add(name);
            }
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (MemoryNodeNotFoundException)
        {
            // Node vanished between resolution and delete (hard-deleted concurrently) — the outcome
            // the caller wanted (gone), so honor the silent-no-op contract.
        }

        return new EntityDeletionResult(deleted, $"{deleted.Count} entit{(deleted.Count == 1 ? "y" : "ies")} deleted; audit events recorded.");
    }

    [McpServerTool(Name = "delete_observations")]
    [Description("Delete specific observations from knowledge-graph entities. Missing entities or observations are silently skipped (official MCP memory contract). Writes ObservationDeleted audit events and keeps the keyword index in sync.")]
    public static async Task<ObservationDeletionResult> DeleteObservations(
        IMemoryService memoryService,
        [Description("Deletions: [{entityName, observations}]. 'observations' is an array of observation strings to remove from the named entity.")]
        IReadOnlyList<MemoryObservationDeletionInput> deletions,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (deletions is null)
            throw new McpException("deletions is required: pass an array of {entityName, observations}.");

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        var deletedCount = 0;
        foreach (var deletion in deletions)
        {
            if (deletion is null || string.IsNullOrWhiteSpace(deletion.EntityName))
                continue; // nothing addressable — silent no-op, per contract
            if (!byName.TryGetValue(deletion.EntityName.Trim(), out var node))
                continue; // missing entity — silent no-op, per contract

            foreach (var content in (deletion.Observations ?? []).Where(c => !string.IsNullOrWhiteSpace(c)))
            {
                try
                {
                    deletedCount += await memoryService.DeleteObservationAsync(node.Id, content, who, cancellationToken);
                }
                catch (MemoryNodeNotFoundException)
                {
                    break; // node vanished mid-batch — remaining deletes for it are no-ops
                }
            }
        }

        return new ObservationDeletionResult(deletedCount, $"{deletedCount} observation(s) deleted; audit events recorded.");
    }

    [McpServerTool(Name = "delete_relations")]
    [Description("Delete relations from the knowledge-graph memory. Relations that do not exist (or reference missing entities) are silently skipped (official MCP memory contract). Writes RelationDeleted audit events.")]
    public static async Task<RelationDeletionResult> DeleteRelations(
        IMemoryService memoryService,
        [Description("Relations to delete: [{from, to, relationType}], matched exactly.")]
        IReadOnlyList<MemoryRelationInput> relations,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (relations is null)
            throw new McpException("relations is required: pass an array of {from, to, relationType}.");

        var key = NormalizeScopeKey(scopeKey);
        var who = NormalizeActor(actor);
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);

        var deletedCount = 0;
        foreach (var relation in relations)
        {
            if (relation is null
                || string.IsNullOrWhiteSpace(relation.From)
                || string.IsNullOrWhiteSpace(relation.To)
                || string.IsNullOrWhiteSpace(relation.RelationType))
                continue; // nothing addressable — silent no-op, per contract
            if (!byName.TryGetValue(relation.From.Trim(), out var fromNode)
                || !byName.TryGetValue(relation.To.Trim(), out var toNode))
                continue; // missing endpoint entity — silent no-op, per contract

            deletedCount += await memoryService.DeleteRelationAsync(
                "MemoryNode", fromNode.Id, relation.RelationType.Trim(), "MemoryNode", toNode.Id,
                who, cancellationToken);
        }

        return new RelationDeletionResult(deletedCount, $"{deletedCount} relation(s) deleted; audit events recorded.");
    }

    [McpServerTool(Name = "read_graph")]
    [Description("Read the entire knowledge-graph memory: every current entity ({name, entityType, observations}) and the relations between them. Capped at the first 900 entities (oldest first). Start here to see what the graph already knows.")]
    public static async Task<KnowledgeGraph> ReadGraph(
        IMemoryService memoryService,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        var graph = await memoryService.ReadGraphAsync(
            MemoryScope.Agent, NormalizeScopeKey(scopeKey), cancellationToken);
        return ShapeGraph(graph, graph.Nodes);
    }

    [McpServerTool(Name = "search_nodes")]
    [Description("Search the knowledge-graph memory with hybrid semantic + keyword retrieval (#223: FTS5 BM25 + cosine + recency + usefulness, fused with RRF; degrades to keyword+recency when embeddings are unavailable). Returns the matching entities, best first, plus only the relations BETWEEN matched entities.")]
    public static async Task<KnowledgeGraph> SearchNodes(
        IMemorySearch memorySearch,
        IMemoryService memoryService,
        [Description("Free-text query; matches entity names, types (tags), and observations.")] string query,
        [Description("Maximum entities to return (default 10; must be greater than zero; capped at 100).")] int k = 10,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        // Guard blank input here — never let the service's ValidationException (or an
        // everything-matches recency scan) surface for what is a caller mistake.
        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("query must be non-empty. Pass the text to search for (e.g. a name, tag, or observed fact).");

        // Ceiling only -- a non-positive k must reach the service guard so the catch below
        // rethrows the same message REST returns. See #338.
        k = Math.Min(k, 100);
        var key = NormalizeScopeKey(scopeKey);

        IReadOnlyList<MemoryHit> hits;
        try
        {
            hits = await memorySearch.SearchAsync(MemoryScope.Agent, key, query, k,
                new RetrievalOptions { RequireQuerySignal = true }, cancellationToken);
        }
        catch (ValidationException ex)
        {
            throw new McpException(ex.Message);
        }

        // The search has already limited the results to query matches. Resolve them through the
        // uncapped list in rank order, skipping nodes retired between the two reads.
        if (hits.Count == 0)
            return new KnowledgeGraph([], []);

        var byId = (await memoryService.ListAsync(MemoryScope.Agent, key, type: null, includeSuperseded: false, cancellationToken))
            .ToDictionary(n => n.Id);
        var matched = hits
            .Where(h => byId.ContainsKey(h.Id))
            .Select(h => byId[h.Id])
            .ToList();

        return await ShapeSelectionAsync(memoryService, matched, cancellationToken);
    }

    [McpServerTool(Name = "open_nodes")]
    [Description("Open specific knowledge-graph entities by name: returns those entities plus only the relations between them. Missing names are silently skipped (official MCP memory contract).")]
    public static async Task<KnowledgeGraph> OpenNodes(
        IMemoryService memoryService,
        [Description("Names of the entities to open.")] IReadOnlyList<string> names,
        [Description("Optional memory namespace key (default 'knowledge-graph').")] string? scopeKey = null,
        CancellationToken cancellationToken = default)
    {
        if (names is null)
            throw new McpException("names is required: pass an array of entity names to open.");

        var key = NormalizeScopeKey(scopeKey);

        // Name resolution is uncapped (ListAsync-backed), so only genuinely MISSING names are
        // skipped — a node beyond the read_graph cap still opens (Copilot review, PR #259).
        var byName = await CurrentNodesByNameAsync(memoryService, key, cancellationToken);
        var matched = names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.Ordinal)
            .Where(byName.ContainsKey)
            .Select(n => byName[n])
            .ToList();

        return await ShapeSelectionAsync(memoryService, matched, cancellationToken);
    }

    // Blank/omitted scopeKey ⇒ the shared agent knowledge graph, so the zero-arg defaults always work.
    private static string NormalizeScopeKey(string? scopeKey) =>
        string.IsNullOrWhiteSpace(scopeKey) ? DefaultKnowledgeGraphScopeKey : scopeKey.Trim();

    /// <summary>
    /// Name -&gt; node map over the CURRENT nodes of the knowledge-graph namespace, via the
    /// (uncapped) <see cref="IMemoryService.ListAsync"/> so mutations never mis-resolve a name that a
    /// capped graph read might miss. Duplicate contents (possible via the REST remember surface)
    /// resolve to the oldest node deterministically.
    /// </summary>
    private static async Task<Dictionary<string, MemoryNode>> CurrentNodesByNameAsync(
        IMemoryService memoryService, string scopeKey, CancellationToken ct)
    {
        var nodes = await memoryService.ListAsync(MemoryScope.Agent, scopeKey, type: null, includeSuperseded: false, ct);
        var byName = new Dictionary<string, MemoryNode>(StringComparer.Ordinal);
        foreach (var node in nodes.OrderBy(n => n.Id))
            byName.TryAdd(node.Content, node);
        return byName;
    }

    private static MemoryNode ResolveEntity(IReadOnlyDictionary<string, MemoryNode> byName, string name)
    {
        var trimmed = name.Trim();
        return byName.TryGetValue(trimmed, out var node)
            ? node
            : throw new McpException($"Entity '{trimmed}' not found in the knowledge graph. Create it with create_entities first, or list what exists with read_graph.");
    }

    /// <summary>
    /// Shape a chosen set of CURRENT nodes into the official contract's <see cref="KnowledgeGraph"/>
    /// using id-targeted reads (observations + relations for exactly those nodes) — never the capped
    /// <see cref="IMemoryService.ReadGraphAsync"/>, so search_nodes/open_nodes stay correct at any
    /// namespace size (Copilot review, PR #259). <see cref="ShapeGraph"/> keeps the between-selected
    /// relation rule.
    /// </summary>
    private static async Task<KnowledgeGraph> ShapeSelectionAsync(
        IMemoryService memoryService, IReadOnlyList<MemoryNode> selected, CancellationToken ct)
    {
        if (selected.Count == 0)
            return new KnowledgeGraph([], []);

        var ids = selected.Select(n => n.Id).ToHashSet();
        var observations = await memoryService.GetObservationsForNodesAsync(ids, ct);
        var relations = await memoryService.GetMemoryNodeRelationsAsync(ids, ct);
        return ShapeGraph(new MemoryGraph(selected, observations, relations), selected);
    }

    /// <summary>
    /// Shape a store-level <see cref="MemoryGraph"/> into the official contract's
    /// <see cref="KnowledgeGraph"/> for a chosen subset of its nodes: those entities plus only the
    /// relations BETWEEN them (edges to unselected nodes are excluded — the search_nodes/open_nodes rule).
    /// </summary>
    private static KnowledgeGraph ShapeGraph(MemoryGraph graph, IReadOnlyList<MemoryNode> selected)
    {
        // Defensive: a duplicate id in the selection (e.g. an upstream ranking edge case) must not
        // crash the ToDictionary below — first occurrence wins (Gemini review, PR #259).
        selected = selected.DistinctBy(n => n.Id).ToList();

        var observationsByNode = graph.Observations
            .GroupBy(o => o.MemoryNodeId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(o => o.Content).ToList());

        var entities = selected
            .Select(n => new MemoryEntity(
                n.Content,
                n.Tags ?? string.Empty,
                observationsByNode.GetValueOrDefault(n.Id, [])))
            .ToList();

        var selectedById = selected.ToDictionary(n => n.Id);
        var relations = graph.Relations
            .Where(r => selectedById.ContainsKey(r.FromId) && selectedById.ContainsKey(r.ToId))
            .Select(r => new MemoryRelationDto(
                selectedById[r.FromId].Content, selectedById[r.ToId].Content, r.RelationType))
            .ToList();

        return new KnowledgeGraph(entities, relations);
    }

    // Normalise the optional audit actor exactly like the task tools do (trim, fall back to default).
    private static string NormalizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim();

    // One DRY enum-parse for the idea tools' string? enum params: null/omitted → null;
    // present-but-blank or unrecognised → McpException listing the valid values (Phase-2 finding).
    private static TaskPriority? ParsePriority(string? priority)
    {
        if (priority is null) return null;
        if (!Enum.TryParse<TaskPriority>(priority, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new McpException(
                $"Invalid priority '{priority}'. Valid values: {string.Join(", ", Enum.GetNames<TaskPriority>())}.");
        return parsed;
    }

    private static IdeaStatus? ParseIdeaStatus(string? status)
    {
        if (status is null) return null;
        if (!Enum.TryParse<IdeaStatus>(status, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new McpException(
                $"Invalid status '{status}'. Valid values: {string.Join(", ", Enum.GetNames<IdeaStatus>())}.");
        return parsed;
    }

    private static string? NormalizeCardTypes(string[]? cardTypes) =>
        CardTypeCatalog.TryNormalizeList(cardTypes ?? [], out var stored, out var error)
            ? stored
            : throw new McpException(error);

    private static ReadinessPolicy? ParseReadinessPolicy(string? policy)
    {
        if (policy is null) return null;
        if (string.IsNullOrWhiteSpace(policy)
            || !Enum.TryParse<ReadinessPolicy>(policy.Trim(), ignoreCase: true, out var parsed)
            || !Enum.IsDefined(parsed))
        {
            throw new McpException(
                $"Invalid readinessPolicy '{policy}'. Valid values: {string.Join(", ", Enum.GetNames<ReadinessPolicy>())}.");
        }
        return parsed;
    }

    private static string FormatReadinessRefusal(DefinitionOfReadyNotMetException ex)
    {
        var missing = string.Join(", ", ex.Missing);
        var fix = new List<string>();
        if (ex.Missing.Contains("impact") || ex.Missing.Contains("plan") || ex.Missing.Contains("effort"))
            fix.Add("update_task (to populate impact, plan, storyPoints)");
        if (ex.Missing.Contains("acceptance_criteria"))
            fix.Add("create_acceptance_criterion (to add >= 1 criterion)");
        if (ex.Missing.Contains("plan_approval"))
            fix.Add("approve_task_plan (to approve the current plan)");
        var remedies = fix.Count > 0 ? $" Remedies: {string.Join("; ", fix)}." : string.Empty;
        return $"{ex.Message}{remedies} Or pass overrideReason to bypass with an audited Verification comment.";
    }

    private static async Task<string> ResolveCriterionCodeAsync(
        AppDbContext db,
        int taskId,
        int criterionId,
        CancellationToken ct)
    {
        var siblings = await db.AcceptanceCriteria.AsNoTracking()
            .Where(c => c.TaskItemId == taskId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .ToListAsync(ct);
        return TaskReadinessEvaluator.BuildCriterionCodeMap(siblings).GetValueOrDefault(criterionId, "AC-1");
    }

    private static async Task<List<TaskItem>> LoadProjectHierarchyTasksAsync(
        AppDbContext db,
        int projectId,
        CancellationToken ct)
    {
        var rows = await db.Tasks.AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Select(t => new
            {
                t.Id,
                t.FeatureId,
                t.ParentTaskId,
                t.Name,
                t.Impact,
                t.Plan,
                t.PlanUpdatedAt,
                t.PlanApprovedBy,
                t.PlanApprovedAt,
                t.StoryPoints,
                t.Status
            })
            .ToListAsync(ct);

        return rows.Select(r => new TaskItem
        {
            Id = r.Id,
            FeatureId = r.FeatureId,
            ParentTaskId = r.ParentTaskId,
            Name = r.Name,
            Impact = r.Impact,
            Plan = r.Plan,
            PlanUpdatedAt = r.PlanUpdatedAt,
            PlanApprovedBy = r.PlanApprovedBy,
            PlanApprovedAt = r.PlanApprovedAt,
            StoryPoints = r.StoryPoints,
            Status = r.Status
        }).ToList();
    }

    private static async Task<TaskReadinessResult?> BuildTaskReadinessAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        int taskId,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature).ThenInclude(f => f.Project)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
            return null;

        var projectTasks = await LoadProjectHierarchyTasksAsync(db, task.Feature.ProjectId, ct);
        return TaskReadinessEvaluator.Evaluate(
            task,
            task.Feature.Project.ReadinessPolicy,
            projectTasks,
            task.AcceptanceCriteria,
            task.Comments);
    }

    // Mirrors the REST MapIdea projection (ApiEndpoints) so MCP and HTTP return the same idea shape.
    // Enums → strings via .ToString()/?.ToString(); the repo has no JsonStringEnumConverter.
    private static IdeaResult MapIdea(Idea idea) => new(
        idea.Id, idea.Title, idea.Body, idea.Plan, idea.Status.ToString(), idea.Tags,
        idea.Priority?.ToString(), idea.PromotedProjectId, idea.CreatedAt, idea.UpdatedAt, idea.WorkflowVersion);
}

// ── Response DTOs (records → serialised to JSON by the MCP SDK) ────────────────────
public sealed record ProjectSummary(int Id, string Name, string? Description, string? Goals, int FeatureCount, int TaskCount, string? RepositoryName = null, string? RepositoryUrl = null, string? SystemMapStudioUrl = null, string? SystemMapSlug = null, string? SystemMapSourcePath = null, string? Company = null, string? ReadinessPolicy = null, int? OrganizationId = null, string? OrganizationName = null, IReadOnlyList<string>? CardTypes = null);
public sealed record ProjectUpdateResult(int Id, string Name, string? Company, string? Description, string? Goals, string? RepositoryName, string? RepositoryUrl, double? TargetVelocityPointsPerDay, bool IncludeWeekendsInForecast, bool ExcludeUsHolidaysInForecast, string Message, string? ReadinessPolicy = null, int? OrganizationId = null, string? OrganizationName = null, IReadOnlyList<string>? CardTypes = null);
public sealed record FeatureNode(int Id, int? ParentFeatureId, string Name, string? Description);
public sealed record TaskNode(int Id, int FeatureId, string Name, string Status, string Priority, string? Assignee, string? ClaimedBy, string? ExecutiveSummary = null, DateTime? ClaimedAt = null, string? CardType = null);
/// <summary>Project records and one memory page; use MemoryNextCursor to retrieve remaining current memory.</summary>
public sealed record ProjectContext(int Id, string Name, string? Description, string? Goals, string? Readme, IReadOnlyList<FeatureNode> Features, IReadOnlyList<TaskNode> Tasks)
{
    public string Authority => "KanbanFlow";
    public string Reference => $"Project:{Id}";
    public string? Company { get; init; }
    public int? OrganizationId { get; init; }
    public string? OrganizationName { get; init; }
    public string? RepositoryName { get; init; }
    public string? RepositoryUrl { get; init; }
    public string? SystemMapStudioUrl { get; init; }
    public string? SystemMapSlug { get; init; }
    public string? SystemMapSourcePath { get; init; }
    public string? ReadinessPolicy { get; init; }
    public IReadOnlyList<string> CardTypes { get; init; } = [];
    public IReadOnlyList<ProjectDocSummary> Documents { get; init; } = [];
    public IReadOnlyList<ProjectMemoryContext> Memory { get; init; } = [];
    public bool MemoryTruncated { get; init; }
    public string? MemoryNextCursor { get; init; }
}
public sealed record ProjectDocSummary(int Id, string Title, string? Category, bool IsPinned, int SortOrder, string? UpdatedBy, DateTime UpdatedAt, int? ParentDocumentId = null, bool IsFolder = false);
public sealed record ProjectDocDetail(int Id, int ProjectId, string Title, string? Category, string Content, bool IsPinned, int SortOrder, string? UpdatedBy, DateTime CreatedAt, DateTime UpdatedAt, int? ParentDocumentId = null, bool IsFolder = false);
public sealed record ProjectDocDeleteResult(int Id, bool Deleted, string Message);
/// <summary>A complete current memory version with its stable reference and source metadata.</summary>
public sealed record ProjectMemoryContext(int Id, string Reference, string Type, string Content, string? Source, DateTime ValidFrom);
public sealed record ChecklistItem(int Id, string Text, bool Completed, string? Code = null, string? PlanReference = null);
public sealed record TaskDetail(int Id, int FeatureId, string Name, string? Description, string Status, string Priority, string? Assignee, string? ClaimedBy, IReadOnlyList<ChecklistItem> AcceptanceCriteria, IReadOnlyList<ChecklistItem> Subtasks, IReadOnlyList<int> DependsOnTaskIds, IReadOnlyList<TaskCommentDetail>? Comments = null, double? CompletionOrder = null, int? ParentTaskId = null, int? StoryPoints = null, string? ExecutiveSummary = null, DateTime? ClaimedAt = null, string? Impact = null, string? Plan = null, DateTime? PlanUpdatedAt = null, string? PlanApprovedBy = null, DateTime? PlanApprovedAt = null, TaskReadinessResult? Readiness = null, string? SystemMapViewSlug = null, string? SystemMapNodeId = null, string? CardType = null, string? AssignedRole = null, string? RequiredCapabilities = null, string? PreferredCli = null);
public sealed record TaskCommentDetail(int Id, string Text, string? Author, string Type, DateTime CreatedAt);
public sealed record NextTask(int Id, string Name, string Status, string Priority, string? ClaimedBy, string Reason, int? StoryPoints = null, TaskReadinessResult? Readiness = null);
public sealed record TaskStatusResult(int Id, string Name, string Status, string Message);
public sealed record TaskDetailResult(int Id, int FeatureId, string Name, string? Description, string Status, string Priority, string? Assignee, double SortOrder, string Message, double? CompletionOrder = null, int? ParentTaskId = null, int? StoryPoints = null, string? ExecutiveSummary = null, string? Impact = null, string? Plan = null, DateTime? PlanUpdatedAt = null, string? PlanApprovedBy = null, DateTime? PlanApprovedAt = null, string? SystemMapViewSlug = null, string? SystemMapNodeId = null, string? CardType = null, string? AssignedRole = null, string? RequiredCapabilities = null, string? PreferredCli = null);
public sealed record TaskDeleteResult(int Id, bool Deleted, string Message);
public sealed record AcceptanceCriterionResult(int Id, int TaskItemId, string Text, bool Completed, int SortOrder, string Message, string? Code = null, string? PlanReference = null);
public sealed record PlanApprovalResult(int Id, DateTime? PlanUpdatedAt, string? PlanApprovedBy, DateTime? PlanApprovedAt, TaskReadinessResult? Readiness, string Message);
public sealed record StepContextResult(StepTaskInfo Task, StepFeatureBreadcrumb Feature, TaskReadinessResult Readiness, IReadOnlyList<StepAcceptanceCriterionItem> AcceptanceCriteria, IReadOnlyList<StepSubtaskNode> Subtasks, IReadOnlyList<StepDependencyItem> Dependencies, int OpenBlockerCount, bool IsBlocked, IReadOnlyList<TaskCommentDetail> RecentComments, IReadOnlyList<StepRequirementItem> RelatedRequirements, IReadOnlyList<StepActivityItem> RecentActivity);
public sealed record StepTaskInfo(int Id, int FeatureId, string Name, string? ExecutiveSummary, string? Description, string? Impact, string? Plan, DateTime? PlanUpdatedAt, string? PlanApprovedBy, DateTime? PlanApprovedAt, string Status, string Priority, string? Assignee, string? ClaimedBy, DateTime? ClaimedAt, double SortOrder, double? CompletionOrder, int? StoryPoints, DateTime CreatedAt, DateTime UpdatedAt, DateTime? CompletedAt, IReadOnlyList<ExternalWorkItemLinkResponse> ExternalLinks, string? CardType = null, string? AssignedRole = null, string? RequiredCapabilities = null, string? PreferredCli = null);
public sealed record StepFeatureBreadcrumb(int Id, string Name, int ProjectId, string ProjectName);
public sealed record StepAcceptanceCriterionItem(int Id, string Code, string Text, bool Completed, int SortOrder, string? PlanReference, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record StepSubtaskNode(int Id, int? ParentSubtaskId, string Text, bool Completed, int SortOrder, DateTime CreatedAt, IReadOnlyList<StepSubtaskNode> Children);
public sealed record StepDependencyItem(int Id, string Direction, string Type, StepDependencyOther Other, DateTime CreatedAt);
public sealed record StepDependencyOther(int Id, string Name, string Status, string? ClaimedBy, bool IsComplete);
public sealed record StepRequirementItem(int Id, string Text, string? Description, string Priority, string Status, string Linkage);
public sealed record StepActivityItem(int Id, string EventType, string? Actor, string? Message, string? BeforeJson, string? AfterJson, DateTime OccurredAt);
public sealed record TaskCommentResult(int Id, int TaskItemId, string Text, string? Author, string Type, DateTime CreatedAt);
public sealed record TaskClaimResult(int Id, string Name, string? ClaimedBy, DateTime? ClaimedAt, string Message, string? Assignee = null, bool IsClaimActive = true);
public sealed record TaskAssignmentResult(int Id, string Name, string Status, string? Assignee, string? ClaimedBy, DateTime? ClaimedAt, bool IsClaimActive, string? ActiveWorker, string Message);

// ── Idea inbox DTOs (#180 Phase 3) — IdeaResult mirrors the REST MapIdea field set ──
public sealed record IdeaResult(int Id, string Title, string? Body, string? Plan, string Status, string? Tags, string? Priority, int? PromotedProjectId, DateTime CreatedAt, DateTime UpdatedAt, int WorkflowVersion);
public sealed record IdeaPromotionResult(int IdeaId, int ProjectId, string Message);

// ── Knowledge-graph memory DTOs (#224) — serialized camelCase by the MCP SDK, so the JSON matches
// the official memory server's shapes exactly: {name, entityType, observations} / {from, to, relationType}.
/// <summary>Input entity: <c>{name, entityType, observations}</c> (official contract shape).</summary>
public sealed record MemoryEntityInput(string Name, string EntityType, IReadOnlyList<string>? Observations = null);
/// <summary>Input/patch for add_observations: <c>{entityName, contents}</c>.</summary>
public sealed record MemoryObservationInput(string EntityName, IReadOnlyList<string>? Contents = null);
/// <summary>Input for delete_observations: <c>{entityName, observations}</c>.</summary>
public sealed record MemoryObservationDeletionInput(string EntityName, IReadOnlyList<string>? Observations = null);
/// <summary>Directed relation in active voice: <c>{from, to, relationType}</c> (input and output shape).</summary>
public sealed record MemoryRelationInput(string From, string To, string RelationType);
/// <summary>Output entity: <c>{name, entityType, observations}</c>.</summary>
public sealed record MemoryEntity(string Name, string EntityType, IReadOnlyList<string> Observations);
/// <summary>Output relation: <c>{from, to, relationType}</c>.</summary>
public sealed record MemoryRelationDto(string From, string To, string RelationType);
/// <summary>The graph payload read_graph/search_nodes/open_nodes return: <c>{entities, relations}</c>.</summary>
public sealed record KnowledgeGraph(IReadOnlyList<MemoryEntity> Entities, IReadOnlyList<MemoryRelationDto> Relations);
/// <summary>add_observations result item: <c>{entityName, addedObservations}</c> (official shape).</summary>
public sealed record ObservationAdditionResult(string EntityName, IReadOnlyList<string> AddedObservations);
/// <summary>delete_entities result: the names actually deleted (missing names are skipped).</summary>
public sealed record EntityDeletionResult(IReadOnlyList<string> Deleted, string Message);
/// <summary>delete_observations result: how many observation rows were removed.</summary>
public sealed record ObservationDeletionResult(int DeletedCount, string Message);
/// <summary>delete_relations result: how many relation rows were removed.</summary>
public sealed record RelationDeletionResult(int DeletedCount, string Message);
