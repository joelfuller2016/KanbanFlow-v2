namespace KanbanFlow.Models.Mail;

/// <summary>
/// One sender or recipient of an email, matched to a <see cref="Person"/> (KF-39). A notice sent
/// for someone, such as "Name (via Google Sheets)" or a calendar notice, keeps the notification
/// address in <see cref="Address"/> and the person behind it in <see cref="Name"/>, <see cref="Via"/>
/// and <see cref="PersonId"/>.
/// </summary>
public class MessageParticipant
{
    public int Id { get; set; }
    public int MailMessageId { get; set; }
    public MailParticipantRole Role { get; set; }

    /// <summary>The address in the header, lower case.</summary>
    public required string Address { get; set; }

    /// <summary>The display name in the header, or for a notice the name of the person behind it.</summary>
    public string? Name { get; set; }

    /// <summary>Set when the email is a notice sent for someone: the app it came through, such as "Google Drive".</summary>
    public string? Via { get; set; }

    /// <summary>The header address is a no-reply or notification address, never a person of its own.</summary>
    public bool IsAutomated { get; set; }

    /// <summary>The person; null while nobody fits (a suggested new person) or for an automated address with nobody behind it.</summary>
    public int? PersonId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public MailMessage MailMessage { get; set; } = null!;
    public Person? Person { get; set; }
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailParticipantRole { From = 0, To = 1, Cc = 2, Bcc = 3 }
