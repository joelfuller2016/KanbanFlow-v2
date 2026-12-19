namespace KanbanFlow.Models.Mail;

/// <summary>
/// A person in the mail directory (KF-39). Every sender and recipient address belongs to one person,
/// and a person can have several addresses. Sync creates a person as
/// <see cref="DirectoryStatus.Suggested"/>; the <c>*SetByUser</c> flags mark values a person saved,
/// which later syncs and AI runs never overwrite.
/// </summary>
public class Person
{
    public int Id { get; set; }
    public required string Name { get; set; }

    /// <summary>The name folded for matching: trimmed, single spaced, lower case.</summary>
    public string NameKey { get; set; } = "";

    /// <summary>Title or role, such as "Registrar".</summary>
    public string? Title { get; set; }

    /// <summary>Other names the person goes by, one per line.</summary>
    public string? Aliases { get; set; }

    /// <summary>The aliases folded for matching as <c>|a|b|</c>, so one alias matches in SQL.</summary>
    public string? AliasKeys { get; set; }
    public int? CompanyId { get; set; }
    public DirectoryStatus Status { get; set; } = DirectoryStatus.Suggested;

    /// <summary>
    /// The name was made from an address because no mail named the person yet. Sync replaces such a
    /// name with the first display name it meets, unless a person saved the name.
    /// </summary>
    public bool NameMadeFromAddress { get; set; }
    public bool NameSetByUser { get; set; }
    public bool TitleSetByUser { get; set; }

    /// <summary>A person chose the company, or chose none; sync no longer fills it from the mail domain.</summary>
    public bool CompanySetByUser { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Company? Company { get; set; }
    public List<PersonAddress> Addresses { get; set; } = [];
}
