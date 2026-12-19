namespace KanbanFlow.Models.Mail;

/// <summary>Where an email was seen: one row per account that holds it (KF-37).</summary>
public class MailMessageSource
{
    public int Id { get; set; }
    public int MailMessageId { get; set; }
    public int MailAccountId { get; set; }

    /// <summary>The provider's id for the email in this account (Gmail message id, or <c>import:</c> plus the content hash).</summary>
    public required string ProviderMessageId { get; set; }
    public string? ProviderThreadId { get; set; }

    /// <summary>Gmail label names or folder names as <c>,INBOX,SENT,</c> (leading and trailing commas), so a label matches in SQL.</summary>
    public string? Labels { get; set; }
    public string? WebLink { get; set; }

    /// <summary>Outbound when the sender is one of the account's own addresses.</summary>
    public MailDirection Direction { get; set; }
    public DateTime ImportedAt { get; set; } = DateTime.UtcNow;

    public MailMessage MailMessage { get; set; } = null!;
    public MailAccount MailAccount { get; set; } = null!;
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailDirection { Inbound = 0, Outbound = 1 }
