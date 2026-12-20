using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>Raised when an organization id does not exist.</summary>
public sealed class OrganizationNotFoundException(int organizationId)
    : Exception($"Organization {organizationId} not found. Call list_organizations (or GET /api/organizations) to see valid ids.")
{
    public int OrganizationId { get; } = organizationId;
}

/// <summary>Raised when a write would break an organization rule the caller can fix: a duplicate name, or deleting an organization that still has projects.</summary>
public sealed class OrganizationConflictException(string message, string? existingName = null) : Exception(message)
{
    /// <summary>For a duplicate name, the name of the organization that already has it; otherwise null.</summary>
    public string? ExistingName { get; } = existingName;
}

/// <summary>A project as listed under its organization.</summary>
public sealed record OrganizationProjectRef(int Id, string Name);

/// <summary>An organization with the projects that belong to it, in name order.</summary>
public sealed record OrganizationSummary(
    int Id,
    string Name,
    string? Description,
    int ProjectCount,
    IReadOnlyList<OrganizationProjectRef> Projects,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>What a project write asks for its organization (KF-44).</summary>
public enum OrganizationRequestKind
{
    /// <summary>Nothing was sent: the project keeps its organization.</summary>
    Keep,
    /// <summary>The project leaves its organization.</summary>
    Clear,
    /// <summary>The project joins the organization with <see cref="OrganizationRequest.OrganizationId"/>.</summary>
    ById,
    /// <summary>The project joins the organization named <see cref="OrganizationRequest.Name"/>, which is created when no organization has that name.</summary>
    ByName
}

/// <summary>
/// A validated organization choice for one project write. Build it with
/// <see cref="OrganizationService.TryCreateRequest"/>, resolve it with
/// <see cref="OrganizationService.ResolveAsync"/>, then apply it with
/// <see cref="OrganizationService.Apply"/>.
/// </summary>
public readonly record struct OrganizationRequest(OrganizationRequestKind Kind, int? OrganizationId = null, string? Name = null)
{
    public static OrganizationRequest Keep => new(OrganizationRequestKind.Keep);
    public static OrganizationRequest Clear => new(OrganizationRequestKind.Clear);
}

/// <summary>
/// The organization a resolved request points at: its id and name, or null for both when the
/// request keeps or clears the organization.
/// </summary>
public readonly record struct OrganizationTarget(OrganizationRequestKind Kind, int? OrganizationId, string? Name);

/// <summary>
/// Organizations and the link from a project to its organization (KF-44). Every write that changes a
/// project's organization goes through <see cref="Apply"/>, which sets
/// <see cref="Project.OrganizationId"/> and keeps <see cref="Project.Company"/> equal to the
/// organization's name. Organization writes are saved through
/// <see cref="ChangeAudit.SaveChangesWithAuditAsync"/>, so each one leaves an audit row.
/// </summary>
public static class OrganizationService
{
    /// <summary>Longest organization name accepted, the same limit the company field has always had.</summary>
    public const int MaxNameLength = ProjectCompanyHelper.MaxLength;

    /// <summary>Validates and trims an organization name. Blank is an error here: an organization needs a name.</summary>
    public static bool TryNormalizeName(string? value, out string name, out string? error)
    {
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Organization name is required.";
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Any(char.IsControl))
        {
            error = "Organization name cannot contain control characters.";
            return false;
        }

        if (trimmed.Length > MaxNameLength)
        {
            error = $"Organization name must be at most {MaxNameLength} characters.";
            return false;
        }

        name = trimmed;
        error = null;
        return true;
    }

    /// <summary>
    /// The uniqueness key of a name: trimmed, every run of white space made one space, lower case.
    /// </summary>
    public static string NameKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    /// <summary>
    /// Builds the organization choice of a project write from the fields a caller may send.
    /// <paramref name="company"/> is the older name for <paramref name="organizationName"/> and is
    /// accepted with the rules it always had. A blank name clears the organization, as a blank
    /// company always did.
    /// </summary>
    public static bool TryCreateRequest(
        int? organizationId,
        string? organizationName,
        string? company,
        bool clearOrganization,
        out OrganizationRequest request,
        out string? error)
    {
        request = OrganizationRequest.Keep;

        string? name = null;
        var nameSent = false;
        if (organizationName is not null)
        {
            nameSent = true;
            if (!string.IsNullOrWhiteSpace(organizationName))
            {
                if (!TryNormalizeName(organizationName, out var normalized, out error))
                    return false;
                name = normalized;
            }
        }

        if (company is not null)
        {
            if (!ProjectCompanyHelper.TryNormalize(company, out var normalizedCompany, out error))
                return false;
            if (nameSent && !string.Equals(KeyOrEmpty(name), KeyOrEmpty(normalizedCompany), StringComparison.Ordinal))
            {
                error = "organizationName and company name different organizations; send one of them.";
                return false;
            }
            nameSent = true;
            name = normalizedCompany;
        }

        if (organizationId is not null && organizationId <= 0)
        {
            error = "organizationId must be a positive organization id.";
            return false;
        }

        if (clearOrganization)
        {
            if (organizationId is not null || name is not null)
            {
                error = "clearOrganization cannot be combined with organizationId or organizationName.";
                return false;
            }
            request = OrganizationRequest.Clear;
            error = null;
            return true;
        }

        if (organizationId is int id)
        {
            if (nameSent && name is null)
            {
                error = "A blank organizationName clears the organization and cannot be combined with organizationId.";
                return false;
            }
            request = new OrganizationRequest(OrganizationRequestKind.ById, id, name);
            error = null;
            return true;
        }

        if (nameSent)
        {
            request = name is null
                ? OrganizationRequest.Clear
                : new OrganizationRequest(OrganizationRequestKind.ByName, Name: name);
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Finds the organization a request points at. A <see cref="OrganizationRequestKind.ByName"/>
    /// request whose name no organization has creates the organization and saves it, audited, so the
    /// project write that follows links to a real id. Call it before changing the project, inside the
    /// caller's transaction when the project write must commit with the new organization.
    /// </summary>
    /// <exception cref="OrganizationNotFoundException">The id does not exist.</exception>
    /// <exception cref="ValidationException">The id and the name sent with it do not match.</exception>
    public static async Task<OrganizationTarget> ResolveAsync(
        AppDbContext db, OrganizationRequest request, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return request.Kind switch
        {
            OrganizationRequestKind.Keep or OrganizationRequestKind.Clear => new OrganizationTarget(request.Kind, null, null),
            OrganizationRequestKind.ById => await ResolveByIdAsync(db, request.OrganizationId!.Value, request.Name, ct),
            OrganizationRequestKind.ByName => await ResolveByNameAsync(db, request.Name!, actor, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Unknown organization request.")
        };
    }

    private static async Task<OrganizationTarget> ResolveByIdAsync(AppDbContext db, int id, string? expectedName, CancellationToken ct)
    {
        var organization = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == id)
            .Select(o => new { o.Id, o.Name, o.NameKey })
            .FirstOrDefaultAsync(ct)
            ?? throw new OrganizationNotFoundException(id);
        if (expectedName is not null && !string.Equals(NameKey(expectedName), organization.NameKey, StringComparison.Ordinal))
            throw new ValidationException($"organizationName '{expectedName}' does not match organization {id} ('{organization.Name}').");
        return new OrganizationTarget(OrganizationRequestKind.ById, organization.Id, organization.Name);
    }

    private static async Task<OrganizationTarget> ResolveByNameAsync(AppDbContext db, string name, string? actor, CancellationToken ct)
    {
        var key = NameKey(name);
        var existing = await db.Organizations.AsNoTracking()
            .Where(o => o.NameKey == key)
            .Select(o => new { o.Id, o.Name })
            .FirstOrDefaultAsync(ct);
        if (existing is not null)
            return new OrganizationTarget(OrganizationRequestKind.ById, existing.Id, existing.Name);

        var created = new Organization { Name = name, NameKey = key };
        db.Organizations.Add(created);
        try
        {
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
        catch (DbUpdateException)
        {
            // Another writer created the same name between the read and the insert; the unique
            // NameKey index refused this copy. Use theirs.
            db.Entry(created).State = EntityState.Detached;
            var raced = await db.Organizations.AsNoTracking()
                .Where(o => o.NameKey == key)
                .Select(o => new { o.Id, o.Name })
                .FirstOrDefaultAsync(ct);
            if (raced is null) throw;
            return new OrganizationTarget(OrganizationRequestKind.ById, raced.Id, raced.Name);
        }
        return new OrganizationTarget(OrganizationRequestKind.ById, created.Id, created.Name);
    }

    /// <summary>
    /// Points <paramref name="project"/> at the resolved organization and keeps its company copy equal
    /// to the organization's name. Returns true when anything changed; the caller saves.
    /// </summary>
    public static bool Apply(Project project, OrganizationTarget target)
    {
        ArgumentNullException.ThrowIfNull(project);
        switch (target.Kind)
        {
            case OrganizationRequestKind.Keep:
                return false;

            case OrganizationRequestKind.Clear:
                if (project.OrganizationId is null && project.Company is null)
                    return false;
                project.OrganizationId = null;
                project.Organization = null;
                project.Company = null;
                return true;

            default:
                if (project.OrganizationId == target.OrganizationId
                    && string.Equals(project.Company, target.Name, StringComparison.Ordinal))
                {
                    return false;
                }
                project.OrganizationId = target.OrganizationId;
                project.Company = target.Name;
                return true;
        }
    }

    /// <summary>Every organization with its projects, in name order.</summary>
    public static async Task<IReadOnlyList<OrganizationSummary>> ListAsync(AppDbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var organizations = await db.Organizations.AsNoTracking()
            .OrderBy(o => o.NameKey)
            .ThenBy(o => o.Id)
            .Select(o => new { o.Id, o.Name, o.Description, o.CreatedAt, o.UpdatedAt })
            .ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.OrganizationId != null)
            .Select(p => new { p.Id, p.Name, OrganizationId = p.OrganizationId!.Value })
            .ToListAsync(ct);
        var byOrganization = projects
            .GroupBy(p => p.OrganizationId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<OrganizationProjectRef>)g
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.Id)
                    .Select(p => new OrganizationProjectRef(p.Id, p.Name))
                    .ToList());

        return organizations
            .Select(o =>
            {
                var members = byOrganization.GetValueOrDefault(o.Id) ?? [];
                return new OrganizationSummary(o.Id, o.Name, o.Description, members.Count, members, o.CreatedAt, o.UpdatedAt);
            })
            .ToList();
    }

    /// <summary>One organization with its projects.</summary>
    /// <exception cref="OrganizationNotFoundException">The id does not exist.</exception>
    public static async Task<OrganizationSummary> GetAsync(AppDbContext db, int organizationId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var organization = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId)
            .Select(o => new { o.Id, o.Name, o.Description, o.CreatedAt, o.UpdatedAt })
            .FirstOrDefaultAsync(ct)
            ?? throw new OrganizationNotFoundException(organizationId);
        var members = await db.Projects.AsNoTracking()
            .Where(p => p.OrganizationId == organizationId)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(ct);
        var ordered = members
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id)
            .Select(p => new OrganizationProjectRef(p.Id, p.Name))
            .ToList();
        return new OrganizationSummary(organization.Id, organization.Name, organization.Description, ordered.Count, ordered,
            organization.CreatedAt, organization.UpdatedAt);
    }

    /// <summary>Creates an organization.</summary>
    /// <exception cref="ValidationException">The name is blank, too long or has control characters.</exception>
    /// <exception cref="OrganizationConflictException">An organization already has this name.</exception>
    public static async Task<OrganizationSummary> CreateAsync(
        AppDbContext db, string? name, string? description, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!TryNormalizeName(name, out var normalized, out var error))
            throw new ValidationException(error!);
        var key = NameKey(normalized);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.Organizations.AsNoTracking()
            .Where(o => o.NameKey == key)
            .Select(o => new { o.Id, o.Name })
            .FirstOrDefaultAsync(ct);
        if (existing is not null)
            throw new OrganizationConflictException($"Organization '{existing.Name}' (id {existing.Id}) already has this name.", existing.Name);

        var organization = new Organization
        {
            Name = normalized,
            NameKey = key,
            Description = string.IsNullOrWhiteSpace(description) ? null : description
        };
        db.Organizations.Add(organization);
        try
        {
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
        catch (DbUpdateException)
        {
            if (!await NameTakenAsync(db, key, exceptId: null))
                throw;
            throw new OrganizationConflictException("Another organization with this name was created at the same time.");
        }
        await transaction.CommitAsync(ct);

        return new OrganizationSummary(organization.Id, organization.Name, organization.Description, 0, [],
            organization.CreatedAt, organization.UpdatedAt);
    }

    /// <summary>
    /// Renames an organization or changes its description. Omit (null) a field to keep it; a blank
    /// description clears it. A rename also updates the company copy on every project of the
    /// organization, in the same transaction.
    /// </summary>
    /// <exception cref="OrganizationNotFoundException">The id does not exist.</exception>
    /// <exception cref="ValidationException">The new name is blank, too long or has control characters.</exception>
    /// <exception cref="OrganizationConflictException">Another organization already has the new name.</exception>
    public static async Task<OrganizationSummary> UpdateAsync(
        AppDbContext db, int organizationId, string? name, string? description, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        string? normalized = null;
        if (name is not null && !TryNormalizeName(name, out normalized, out var error))
            throw new ValidationException(error!);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var organization = await db.Organizations.FirstOrDefaultAsync(o => o.Id == organizationId, ct)
            ?? throw new OrganizationNotFoundException(organizationId);

        var changed = false;
        if (normalized is not null && !string.Equals(organization.Name, normalized, StringComparison.Ordinal))
        {
            var key = NameKey(normalized);
            if (!string.Equals(key, organization.NameKey, StringComparison.Ordinal))
            {
                var clash = await db.Organizations.AsNoTracking()
                    .Where(o => o.NameKey == key && o.Id != organizationId)
                    .Select(o => new { o.Id, o.Name })
                    .FirstOrDefaultAsync(ct);
                if (clash is not null)
                    throw new OrganizationConflictException($"Organization '{clash.Name}' (id {clash.Id}) already has this name.", clash.Name);
            }

            organization.Name = normalized;
            organization.NameKey = key;
            changed = true;

            var members = await db.Projects.Where(p => p.OrganizationId == organizationId).ToListAsync(ct);
            foreach (var project in members.Where(p => !string.Equals(p.Company, normalized, StringComparison.Ordinal)))
                project.Company = normalized;
        }

        if (description is not null)
        {
            var nextDescription = string.IsNullOrWhiteSpace(description) ? null : description;
            if (!string.Equals(organization.Description, nextDescription, StringComparison.Ordinal))
            {
                organization.Description = nextDescription;
                changed = true;
            }
        }

        if (changed)
        {
            organization.UpdatedAt = DateTime.UtcNow;
            try
            {
                await db.SaveChangesWithAuditAsync(actor, ct);
            }
            catch (DbUpdateException)
            {
                if (!await NameTakenAsync(db, organization.NameKey, exceptId: organizationId))
                    throw;
                throw new OrganizationConflictException("Another organization with this name was created at the same time.");
            }
        }
        await transaction.CommitAsync(ct);

        return await GetAsync(db, organizationId, ct);
    }

    /// <summary>Deletes an organization that has no projects.</summary>
    /// <exception cref="OrganizationNotFoundException">The id does not exist.</exception>
    /// <exception cref="OrganizationConflictException">Projects still belong to the organization.</exception>
    public static async Task DeleteAsync(AppDbContext db, int organizationId, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var organization = await db.Organizations.FirstOrDefaultAsync(o => o.Id == organizationId, ct)
            ?? throw new OrganizationNotFoundException(organizationId);
        var projectCount = await db.Projects.CountAsync(p => p.OrganizationId == organizationId, ct);
        if (projectCount > 0)
        {
            throw new OrganizationConflictException(
                $"Organization '{organization.Name}' still has {projectCount} project{(projectCount == 1 ? "" : "s")}. Move them to another organization or clear their organization first.");
        }

        db.Organizations.Remove(organization);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
    }

    private static string KeyOrEmpty(string? name) => name is null ? string.Empty : NameKey(name);

    // Runs after a failed save, so it ignores the caller's token: the answer decides which error the
    // caller sees, and a cancelled read here would hide the real failure.
    private static Task<bool> NameTakenAsync(AppDbContext db, string key, int? exceptId) =>
        db.Organizations.AsNoTracking()
            .AnyAsync(o => o.NameKey == key && (exceptId == null || o.Id != exceptId), CancellationToken.None);
}
