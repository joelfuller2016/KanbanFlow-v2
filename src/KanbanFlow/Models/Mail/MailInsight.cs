namespace KanbanFlow.Models.Mail;

/// <summary>
/// What AI read in one email, or the running summary of one conversation (KF-40). Exactly one of
/// <see cref="MailMessageId"/> and <see cref="MailConversationId"/> is set. It is read once per email
/// and prompt version, and read again on demand.
/// </summary>
public class MailInsight
{
    public int Id { get; set; }
    public int? MailMessageId { get; set; }
    public int? MailConversationId { get; set; }
    public MailInsightStatus Status { get; set; } = MailInsightStatus.Pending;
    public int PromptVersion { get; set; }
    public string? Model { get; set; }

    /// <summary>SHA-256 of the text sent to the model, so an unchanged email is not read twice.</summary>
    public string? InputHash { get; set; }

    /// <summary>The schema-checked result as JSON.</summary>
    public string? ResultJson { get; set; }

    /// <summary>The short summary, kept separately for lists.</summary>
    public string? Summary { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The AI suggestions a person removed from this email, as <c>|project:task|</c> entries (task 0 for the project
    /// itself), so a later reading never suggests them again. A new reading or a reset keeps them.
    /// </summary>
    public string? DismissedSuggestions { get; set; }

    public MailMessage? MailMessage { get; set; }
    public MailConversation? MailConversation { get; set; }

    /// <summary>The entry of <see cref="DismissedSuggestions"/> for a suggestion of a project, or of one of its tasks.</summary>
    public static string DismissalKey(int projectId, int? taskId) => $"|{projectId}:{taskId ?? 0}|";
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailInsightStatus { Pending = 0, Done = 1, Failed = 2 }

/// <summary>A version of the instructions AI follows when it reads an email (KF-40). Editing adds a version.</summary>
public class MailAiPrompt
{
    public int Id { get; set; }
    public int Version { get; set; }
    public required string Text { get; set; }
    public string? Actor { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
