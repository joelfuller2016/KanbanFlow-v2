using System.ComponentModel;
using KanbanFlow.Data;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for organizations (KF-44), the same operations as <c>/api/organizations</c> and
/// the stdio wrapper's tools of the same names. A project joins an organization through
/// <c>create_project</c> and <c>update_project</c> (<c>organizationId</c> or <c>organizationName</c>).
/// </summary>
[McpServerToolType]
public static class OrganizationMcpTools
{
    private const string DefaultActor = "mcp-agent";

    [McpServerTool(Name = "list_organizations")]
    [Description("List every organization (company) with its id, name, description and the projects that belong to it (id and name). Use the id as organizationId in create_project, update_project or list_projects. Projects in no organization are the ones list_projects returns with a null organizationId.")]
    public static async Task<IReadOnlyList<OrganizationSummary>> ListOrganizations(
        IDbContextFactory<AppDbContext> dbFactory,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await OrganizationService.ListAsync(db, cancellationToken);
    }

    [McpServerTool(Name = "create_organization")]
    [Description("Create an organization (company) that projects can belong to. Names are unique without regard to case or spacing; creating a name that exists fails and names the existing organization.")]
    public static async Task<OrganizationSummary> CreateOrganization(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("Organization name (required, <= 120 chars).")] string name,
        [Description("Optional markdown description.")] string? description = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            return await OrganizationService.CreateAsync(db, name, description, NormalizeActor(actor), cancellationToken);
        }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
        catch (OrganizationConflictException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "update_organization")]
    [Description("Rename an organization or change its description. Omit or pass null to keep a field; an empty description clears it. A rename also renames the organization on every one of its projects.")]
    public static async Task<OrganizationSummary> UpdateOrganization(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The organization id (from list_organizations).")] int organizationId,
        [Description("Optional new name (<= 120 chars).")] string? name = null,
        [Description("Optional markdown description: omit or null to keep, empty/whitespace to clear.")] string? description = null,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            return await OrganizationService.UpdateAsync(db, organizationId, name, description, NormalizeActor(actor), cancellationToken);
        }
        catch (OrganizationNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
        catch (OrganizationConflictException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "delete_organization")]
    [Description("Delete an organization that has no projects. An organization with projects is refused: move its projects with update_project (organizationId) or clear them (clearOrganization) first. Projects are never deleted by this tool.")]
    public static async Task<OrganizationDeleteResult> DeleteOrganization(
        IDbContextFactory<AppDbContext> dbFactory,
        [Description("The organization id (from list_organizations).")] int organizationId,
        [Description("Optional actor label recorded in the audit trail (default 'mcp-agent').")] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            await OrganizationService.DeleteAsync(db, organizationId, NormalizeActor(actor), cancellationToken);
            return new OrganizationDeleteResult(organizationId, "Organization deleted");
        }
        catch (OrganizationNotFoundException ex) { throw new McpException(ex.Message); }
        catch (OrganizationConflictException ex) { throw new McpException(ex.Message); }
    }

    private static string NormalizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim();
}

public sealed record OrganizationDeleteResult(int Id, string Message);
