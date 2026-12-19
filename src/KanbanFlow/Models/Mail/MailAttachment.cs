namespace KanbanFlow.Models.Mail;

/// <summary>An attachment saved from an email (KF-37). The bytes are on disk at <see cref="StoredPath"/>.</summary>
public class MailAttachment
{
    public int Id { get; set; }
    public int MailMessageId { get; set; }
    public required string FileName { get; set; }
    public string? ContentType { get; set; }
    public long Size { get; set; }

    /// <summary>The Content-ID of an inline part, without angle brackets.</summary>
    public string? ContentId { get; set; }
    public bool IsInline { get; set; }

    /// <summary>Relative to the mail storage root.</summary>
    public required string StoredPath { get; set; }
    public required string Sha256 { get; set; }

    public MailMessage MailMessage { get; set; } = null!;
}
