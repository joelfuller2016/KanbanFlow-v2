namespace KanbanFlow.Models.Mail;

/// <summary>
/// One email address of a <see cref="Person"/> (KF-39). An address belongs to exactly one person;
/// merging and splitting people move addresses, and sync never moves one back.
/// </summary>
public class PersonAddress
{
    public int Id { get; set; }
    public int PersonId { get; set; }

    /// <summary>The address, lower case. Unique across people.</summary>
    public required string Address { get; set; }

    /// <summary>The part after the @, lower case.</summary>
    public required string Domain { get; set; }
    public PersonAddressSource Source { get; set; } = PersonAddressSource.Mail;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Person Person { get; set; } = null!;
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
/// <summary>Where an address's owner came from: the mail itself, or a person's merge, split or edit.</summary>
public enum PersonAddressSource { Mail = 0, User = 1 }
