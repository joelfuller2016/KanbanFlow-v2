namespace KanbanFlow.Models.Mail;

/// <summary>
/// Ties a person or a company to a project (KF-39), so that their new mail can be linked to the
/// project as suggested. Exactly one of <see cref="PersonId"/> and <see cref="CompanyId"/> is set.
/// </summary>
public class ProjectTie
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? PersonId { get; set; }
    public int? CompanyId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Project Project { get; set; } = null!;
    public Person? Person { get; set; }
    public Company? Company { get; set; }
}
