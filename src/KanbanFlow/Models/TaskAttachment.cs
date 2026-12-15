namespace KanbanFlow.Models;

/// <summary>
/// A file or inline media attachment stored locally on disk and linked to a task
/// (typically pulled read-only from Azure DevOps work item attachments/comments).
/// </summary>
public sealed class TaskAttachment
{
    public int Id { get; set; }
    public int TaskItemId { get; set; }
    public TaskItem TaskItem { get; set; } = null!;

    /// <summary>Provider attachment identifier (for example an ADO attachment GUID).</summary>
    public string ExternalAttachmentId { get; set; } = "";

    /// <summary>Original upstream URL where the attachment was downloaded from.</summary>
    public string SourceUrl { get; set; } = "";

    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }

    /// <summary>Relative path underneath the configured attachment storage root.</summary>
    public string RelativePath { get; set; } = "";

    /// <summary>True when discovered solely from inline HTML image tags rather than explicit work-item relations.</summary>
    public bool IsInline { get; set; }

    public string? Comment { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
