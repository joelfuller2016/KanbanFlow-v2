namespace KanbanFlow.Models.Mail;

/// <summary>
/// One mailbox KanbanFlow reads (KF-37). An account can be bound to several projects through
/// <see cref="ProjectMailAccount"/>, and a project can read several accounts. Sync only reads: it
/// never marks mail read, moves it, labels it or sends anything.
/// </summary>
public class MailAccount
{
    public int Id { get; set; }
    public MailProvider Provider { get; set; } = MailProvider.ImportOnly;

    /// <summary>The mailbox address, lower case. Unique across accounts.</summary>
    public required string Address { get; set; }
    public string? DisplayName { get; set; }

    /// <summary>Other addresses that count as this mailbox's owner (aliases), one per line.</summary>
    public string? OwnAddresses { get; set; }

    /// <summary>
    /// Provider sign-in material (for Gmail, the OAuth refresh token), protected with ASP.NET Core
    /// Data Protection. Never returned by the API or MCP.
    /// </summary>
    public string? ProtectedCredential { get; set; }
    public DateTime? ConnectedAtUtc { get; set; }

    /// <summary>Provider sync cursor as JSON, for Gmail the history id and the listing signature.</summary>
    public string? SyncState { get; set; }
    public DateTime? LastSyncedAtUtc { get; set; }
    public string? LastSyncError { get; set; }
    public string? LastSyncSummary { get; set; }

    /// <summary>AI reads this account's mail (KF-40). Switch it off to keep the account's mail away from the model.</summary>
    public bool AiReadingEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<ProjectMailAccount> ProjectBindings { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailProvider { Gmail = 0, Microsoft365 = 1, Imap = 2, ImportOnly = 3 }
