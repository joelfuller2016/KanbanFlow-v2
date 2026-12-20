namespace KanbanFlow.Models.Mail;

/// <summary>
/// Binds a <see cref="MailAccount"/> to a project (KF-37). The project's mail is the account's mail
/// that passes this binding's filters: on or after <see cref="StartDate"/>, carrying one of
/// <see cref="Labels"/> when any are set, and involving one of <see cref="ParticipantFilter"/> when
/// any are set.
/// </summary>
public class ProjectMailAccount
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int MailAccountId { get; set; }

    /// <summary>
    /// Labels or folders whose mail belongs to the project, comma separated. With no labels, no participant filter
    /// and <see cref="AllMailBelongsToProject"/> off, the account's mail is in All mail only until an email is linked.
    /// </summary>
    public string? Labels { get; set; }

    /// <summary>Only mail sent on or after this date (UTC) belongs to the project; null means all.</summary>
    public DateTime? StartDate { get; set; }

    /// <summary>
    /// Addresses or <c>@domain</c> entries, one per line or comma separated. When set, only mail with
    /// a matching sender or recipient belongs to the project. Used for an account shared by several
    /// projects.
    /// </summary>
    public string? ParticipantFilter { get; set; }

    /// <summary>Every email in this account belongs to this project (an account kept for one project).</summary>
    public bool AllMailBelongsToProject { get; set; }
    public bool SyncEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Project Project { get; set; } = null!;
    public MailAccount MailAccount { get; set; } = null!;
}
