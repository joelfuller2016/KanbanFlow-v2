namespace KanbanFlow.Models.Mail;

/// <summary>
/// Ties an email, or a whole conversation, to a project and optionally to one of its features or
/// tasks (KF-38). A conversation link covers every email in it, including later replies. A
/// <see cref="MailLinkState.Rejected"/> link marks mail as not belonging to the project, so neither a
/// rule nor a suggestion brings it back.
/// </summary>
public class MailLink
{
    public int Id { get; set; }
    public int ProjectId { get; set; }

    /// <summary>The linked email; exactly one of this and <see cref="MailConversationId"/> is set.</summary>
    public int? MailMessageId { get; set; }
    public int? MailConversationId { get; set; }
    public int? FeatureId { get; set; }
    public int? TaskItemId { get; set; }
    public MailLinkState State { get; set; } = MailLinkState.Verified;
    public MailLinkSource Source { get; set; } = MailLinkSource.User;

    /// <summary>0 to 1, for suggestions made by a rule or by AI.</summary>
    public double? Confidence { get; set; }

    /// <summary>Why the link was suggested, in a sentence.</summary>
    public string? Evidence { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Project Project { get; set; } = null!;
    public MailMessage? MailMessage { get; set; }
    public MailConversation? MailConversation { get; set; }
    public Feature? Feature { get; set; }
    public TaskItem? TaskItem { get; set; }
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailLinkState { Suggested = 0, Verified = 1, Rejected = 2 }

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailLinkSource { User = 0, Rule = 1, Thread = 2, Ai = 3, Tie = 4 }
