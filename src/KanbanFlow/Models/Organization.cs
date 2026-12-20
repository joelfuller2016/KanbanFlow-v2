namespace KanbanFlow.Models;

/// <summary>
/// A company or organization that projects belong to (KF-44). A project belongs to at most one
/// organization through <see cref="Project.OrganizationId"/>; <see cref="Project.Company"/> keeps a
/// copy of the organization's name so builds from before KF-44, and clients that read
/// <c>company</c>, still see the grouping.
/// </summary>
public class Organization
{
    public int Id { get; set; }

    /// <summary>The name as a person typed it, trimmed.</summary>
    public required string Name { get; set; }

    /// <summary>
    /// The name folded for uniqueness: trimmed, runs of white space made one space, lower case.
    /// Two organizations never share a key, so "SBE" and " sbe " are the same organization.
    /// </summary>
    public string NameKey { get; set; } = "";

    /// <summary>Optional markdown description of the organization.</summary>
    public string? Description { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>For queries only; kept out of JSON like <see cref="Project.Organization"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<Project> Projects { get; set; } = [];
}
