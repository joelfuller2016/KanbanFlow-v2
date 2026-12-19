namespace KanbanFlow.Models.Mail;

/// <summary>
/// A company or organization in the mail directory (KF-39). Sync creates one, as
/// <see cref="DirectoryStatus.Suggested"/>, for each work domain it meets; free-mail domains never
/// become a company. A domain belongs to at most one company.
/// </summary>
public class Company
{
    public int Id { get; set; }
    public required string Name { get; set; }

    /// <summary>The name folded for matching: trimmed, single spaced, lower case.</summary>
    public string NameKey { get; set; } = "";

    /// <summary>Other names the company goes by, one per line.</summary>
    public string? Aliases { get; set; }

    /// <summary>The aliases folded for matching as <c>|a|b|</c>, so one alias matches in SQL.</summary>
    public string? AliasKeys { get; set; }

    /// <summary>The company's mail domains, lower case, one per line. A domain also covers its subdomains.</summary>
    public string? Domains { get; set; }

    /// <summary>The domains as <c>|example.edu|example.org|</c>, so one domain matches in SQL.</summary>
    public string? DomainKeys { get; set; }

    public DirectoryStatus Status { get; set; } = DirectoryStatus.Suggested;

    /// <summary>A person saved the name; sync and AI never change it after that.</summary>
    public bool NameSetByUser { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<Person> People { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
/// <summary>Whether a person or company was made by sync and waits for review, or a person confirmed it.</summary>
public enum DirectoryStatus { Suggested = 0, Confirmed = 1 }
