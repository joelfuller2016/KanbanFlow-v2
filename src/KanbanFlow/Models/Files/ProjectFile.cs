namespace KanbanFlow.Models.Files;

/// <summary>
/// A file in a project's Files workspace (KF-41): an email attachment, a link in the project's mail
/// to a Google or Microsoft file or folder, an uploaded file, or a web link. It records where it came
/// from (the email, who shared it, when) and, once saved, where the copy is kept.
/// </summary>
public class ProjectFile
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public required string Title { get; set; }
    public string? MimeType { get; set; }
    public long? Size { get; set; }
    public ProjectFileSource SourceKind { get; set; }

    /// <summary>What identifies the source: the attachment id, the cloud file id, or the URL.</summary>
    public required string SourceReference { get; set; }
    public string? SourceUrl { get; set; }
    public int? MailMessageId { get; set; }
    public string? SharedByName { get; set; }
    public string? SharedByAddress { get; set; }
    public DateTime? SharedAt { get; set; }

    /// <summary>Where the saved copy is, when there is one.</summary>
    public int? FileLocationId { get; set; }

    /// <summary>The copy: a path relative to the host folder, or the cloud file id.</summary>
    public string? StoredReference { get; set; }
    public string? StoredUrl { get; set; }
    public ProjectFileAccess Access { get; set; } = ProjectFileAccess.Unknown;
    public string? AccessDetail { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The saved copy's own name, type and size, which differ from the source's when a Google Doc is
    /// saved as Word or PDF. Declared last: <see cref="Data.ProjectFileSchema.AddedColumns"/> adds them to older tables.
    /// </summary>
    public string? StoredName { get; set; }
    public string? StoredMimeType { get; set; }
    public long? StoredSize { get; set; }

    public Project Project { get; set; } = null!;
    public ProjectFileLocation? FileLocation { get; set; }
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum ProjectFileSource { MailAttachment = 0, GoogleLink = 1, MicrosoftLink = 2, WebLink = 3, Upload = 4 }

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum ProjectFileAccess { Unknown = 0, Available = 1, NoAccess = 2, Missing = 3 }
