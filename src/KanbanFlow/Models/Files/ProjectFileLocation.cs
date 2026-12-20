namespace KanbanFlow.Models.Files;

/// <summary>
/// A place a project keeps its files (KF-41): a folder on the KanbanFlow host, a Google Drive folder,
/// or a SharePoint or OneDrive folder. Cloud locations hold their own sign-in, protected with the
/// mail credential protector. One location per project is the default place to save copies.
/// </summary>
public class ProjectFileLocation
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public FileLocationKind Kind { get; set; }
    public required string Name { get; set; }

    /// <summary>
    /// Host folder: the folder name under the project's workspace folder. Google Drive: the folder id
    /// (<c>root</c> for My Drive). SharePoint or OneDrive: <c>driveId/itemId</c>.
    /// </summary>
    public required string RootReference { get; set; }
    public string? WebUrl { get; set; }

    /// <summary>The Google or Microsoft account the location signs in as.</summary>
    public string? AccountAddress { get; set; }

    /// <summary>The location's sign-in (a refresh token), protected; never returned.</summary>
    public string? ProtectedCredential { get; set; }
    public bool IsDefault { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Project Project { get; set; } = null!;
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum FileLocationKind { HostFolder = 0, GoogleDrive = 1, SharePoint = 2, OneDrive = 3 }
