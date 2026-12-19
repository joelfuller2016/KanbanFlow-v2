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
    /// Provider sign-in material (the Google or Microsoft OAuth refresh token, or the IMAP password),
    /// protected with ASP.NET Core Data Protection. Never returned by the API or MCP.
    /// </summary>
    public string? ProtectedCredential { get; set; }
    public DateTime? ConnectedAtUtc { get; set; }

    /// <summary>
    /// Provider sync cursor as JSON: for Gmail the history id and the listing signature, for
    /// Microsoft 365 the delta link of each folder, for IMAP the UIDVALIDITY and last UID of each folder.
    /// </summary>
    public string? SyncState { get; set; }
    public DateTime? LastSyncedAtUtc { get; set; }
    public string? LastSyncError { get; set; }
    public string? LastSyncSummary { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// AI reads this account's mail (KF-40). Switch it off to keep the account's mail away from the
    /// model. Declared after <see cref="UpdatedAt"/> because <c>MailSchema</c> adds it at the end of tables created before it.
    /// </summary>
    public bool AiReadingEnabled { get; set; } = true;

    /// <summary>
    /// Connection settings that are not secret, as JSON (KF-43): for IMAP the host, port, SSL and
    /// username. The IMAP password is in <see cref="ProtectedCredential"/>, never here. Declared last
    /// because <c>MailSchema</c> adds it at the end of tables created before it.
    /// </summary>
    public string? ProviderSettings { get; set; }

    public List<ProjectMailAccount> ProjectBindings { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum MailProvider { Gmail = 0, Microsoft365 = 1, Imap = 2, ImportOnly = 3 }
