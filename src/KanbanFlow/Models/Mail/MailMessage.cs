namespace KanbanFlow.Models.Mail;

/// <summary>
/// One email, kept as its own record (KF-37). The same email seen in two accounts is stored once,
/// with one <see cref="MailMessageSource"/> per account. The original source is kept on disk at
/// <see cref="RawPath"/>, relative to the mail storage root.
/// </summary>
public class MailMessage
{
    public int Id { get; set; }

    /// <summary>The Message-ID header without angle brackets; null when the email has none.</summary>
    public string? MessageIdHeader { get; set; }

    /// <summary>SHA-256 of the original source, lower-case hex.</summary>
    public required string ContentHash { get; set; }
    public string? InReplyTo { get; set; }

    /// <summary>The References header's message ids, space separated, without angle brackets.</summary>
    public string? References { get; set; }
    public string Subject { get; set; } = "";
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    public string? SenderAddress { get; set; }

    /// <summary>JSON array of <c>{ name, address }</c>.</summary>
    public string ToJson { get; set; } = "[]";
    public string CcJson { get; set; } = "[]";
    public string? ReplyToJson { get; set; }

    /// <summary>
    /// Every sender and recipient address, lower case, as <c>|a@x.com|b@y.org|</c>, so a project's
    /// participant filter can match an address or an <c>@domain</c> in SQL.
    /// </summary>
    public string ParticipantsKey { get; set; } = "|";
    public DateTime SentAt { get; set; }
    public string? Snippet { get; set; }
    public string? BodyText { get; set; }

    /// <summary>The HTML body after sanitizing; shown only inside a sandboxed frame.</summary>
    public string? BodyHtml { get; set; }
    public MailKind Kind { get; set; } = MailKind.Email;

    /// <summary>Meeting or shared-file details as JSON, by <see cref="Kind"/>.</summary>
    public string? KindDetailsJson { get; set; }

    /// <summary>The person behind a notification, for example "Name (via Google Sheets)".</summary>
    public string? ActorName { get; set; }
    public string? ActorAddress { get; set; }
    public string? ActorVia { get; set; }
    public int AttachmentCount { get; set; }
    public required string RawPath { get; set; }
    public long RawSize { get; set; }
    public int? ConversationId { get; set; }
    public DateTime ImportedAt { get; set; } = DateTime.UtcNow;

    public MailConversation? Conversation { get; set; }
    public List<MailMessageSource> Sources { get; set; } = [];
    public List<MailAttachment> Attachments { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailKind { Email = 0, Meeting = 1, FileShare = 2, Notification = 3 }
