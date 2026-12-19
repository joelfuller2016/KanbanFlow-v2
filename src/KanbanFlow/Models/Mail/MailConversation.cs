namespace KanbanFlow.Models.Mail;

/// <summary>
/// A conversation: emails grouped by the provider's thread id, then by the In-Reply-To and
/// References headers, then by subject and a shared participant (KF-37).
/// </summary>
public class MailConversation
{
    public int Id { get; set; }
    public string Subject { get; set; } = "";

    /// <summary>The subject without Re:/Fwd: prefixes, lower case; used to match replies that lack reply headers.</summary>
    public string SubjectKey { get; set; } = "";
    public DateTime FirstMessageAt { get; set; }
    public DateTime LastMessageAt { get; set; }
    public int MessageCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<MailMessage> Messages { get; set; } = [];
}
