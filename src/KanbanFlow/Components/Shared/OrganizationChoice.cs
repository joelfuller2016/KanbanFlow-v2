using System.Globalization;
using KanbanFlow.Data;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Components.Shared;

/// <summary>An organization as a dropdown lists it.</summary>
public sealed record OrganizationOption(int Id, string Name)
{
    /// <summary>Every organization in name order, for an <see cref="OrganizationPicker"/>.</summary>
    public static async Task<List<OrganizationOption>> LoadAsync(AppDbContext db, CancellationToken ct = default) =>
        await db.Organizations.AsNoTracking()
            .OrderBy(o => o.NameKey)
            .ThenBy(o => o.Id)
            .Select(o => new OrganizationOption(o.Id, o.Name))
            .ToListAsync(ct);
}

/// <summary>
/// What an <see cref="OrganizationPicker"/> holds (KF-44): no organization, an existing one by id, or
/// a new one by name. The form that owns it turns it into an <see cref="OrganizationRequest"/> when
/// it saves.
/// </summary>
public sealed class OrganizationChoice
{
    /// <summary>The dropdown value of "New organization…".</summary>
    public const string NewValue = "new";

    /// <summary>The dropdown value: empty for none, an organization id, or <see cref="NewValue"/>.</summary>
    public string SelectValue { get; set; } = string.Empty;

    /// <summary>The name typed for a new organization.</summary>
    public string? NewName { get; set; }

    public bool IsNew => SelectValue == NewValue;

    public int? SelectedId =>
        int.TryParse(SelectValue, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>A choice showing the organization a project already has.</summary>
    public static OrganizationChoice For(int? organizationId) => new()
    {
        SelectValue = organizationId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
    };

    public OrganizationChoice Clone() => new() { SelectValue = SelectValue, NewName = NewName };

    /// <summary>True when the two choices ask for the same organization.</summary>
    public bool SameAs(OrganizationChoice other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return SelectValue == other.SelectValue
            && (!IsNew || string.Equals(NewName?.Trim(), other.NewName?.Trim(), StringComparison.Ordinal));
    }

    /// <summary>The request for the project write: clear, an existing organization, or a new name.</summary>
    public bool TryCreateRequest(out OrganizationRequest request, out string? error)
    {
        if (IsNew)
        {
            if (!OrganizationService.TryNormalizeName(NewName, out var name, out error))
            {
                error = $"New organization: {error}";
                request = OrganizationRequest.Keep;
                return false;
            }
            request = new OrganizationRequest(OrganizationRequestKind.ByName, Name: name);
            return true;
        }

        request = SelectedId is int id
            ? new OrganizationRequest(OrganizationRequestKind.ById, id)
            : OrganizationRequest.Clear;
        error = null;
        return true;
    }
}
