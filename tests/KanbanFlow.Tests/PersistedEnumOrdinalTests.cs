using KanbanFlow.Models;

namespace KanbanFlow.Tests;

/// <summary>
/// The schema lock for every enum that reaches disk (#301).
///
/// KanbanFlow persists all of these as RAW ORDINAL ints — <c>git grep -c HasConversion -- src/</c>
/// returns zero. That makes the numbers below the DATABASE FORMAT, not an implementation detail,
/// and it makes an ordinary-looking C# edit a silent data-corruption event:
///
///   * reorder a member  → every stored row after it is re-typed
///   * remove a member   → same, shifted down (this is exactly what #159-AC2 and #191-L2 proposed
///                          for CommentType.PriorityChange(4) / AssigneeChange(5), which sit in the
///                          MIDDLE of the enum with six live members after them)
///   * insert in-place   → same
///   * append at the end → SAFE (this is the only permitted change)
///
/// And none of that reproduces locally. Measured on the dev database: TaskComments.Type holds only
/// {0,1,2}; Ideas.Status holds only {0,1,3} (Promoted=2 has zero rows); TaskDependencies is EMPTY.
/// Every persisted enum's live data sits in the low ordinals, so a mid-enum deletion compiles,
/// passes the full suite, and only corrupts installs that used the richer values.
///
/// These tests are the thing that fails instead.
/// </summary>
public class PersistedEnumOrdinalTests
{
    // ── The locked on-disk contract ──────────────────────────────────────────────────────────
    // Each map is the set of ordinals ALREADY WRITTEN TO DATABASES IN THE WILD. They are frozen.
    // To add a value, append it to the enum with a number above the max here and add it here too.
    // Never edit an existing pair. If a test below fails, the fix is to revert the enum — not to
    // update the expectation.

    private static readonly Dictionary<string, int> CommentTypeLock = new()
    {
        ["Comment"] = 0,
        ["StatusChange"] = 1,
        ["Created"] = 2,
        ["FeatureChange"] = 3,
        ["PriorityChange"] = 4,
        ["AssigneeChange"] = 5,
        ["Note"] = 6,
        ["Decision"] = 7,
        ["Question"] = 8,
        ["Blocked"] = 9,
        ["Handoff"] = 10,
        ["Verification"] = 11,
    };

    private static readonly Dictionary<string, int> WorkStatusLock = new()
    {
        ["Backlog"] = 0, ["Todo"] = 1, ["InProgress"] = 2, ["Review"] = 3, ["Done"] = 4,
    };

    private static readonly Dictionary<string, int> TaskPriorityLock = new()
    {
        ["Low"] = 0, ["Medium"] = 1, ["High"] = 2, ["Critical"] = 3,
    };

    private static readonly Dictionary<string, int> IdeaStatusLock = new()
    {
        ["New"] = 0, ["Triaging"] = 1, ["Promoted"] = 2, ["Archived"] = 3, ["Rejected"] = 4,
    };

    private static readonly Dictionary<string, int> TaskDependencyTypeLock = new()
    {
        ["Blocks"] = 0, ["DependsOn"] = 1,
    };

    private static readonly Dictionary<string, int> MemoryTypeLock = new()
    {
        ["Episodic"] = 0, ["Semantic"] = 1, ["Procedural"] = 2, ["Decision"] = 3,
    };

    private static readonly Dictionary<string, int> MemoryScopeLock = new()
    {
        ["Project"] = 0, ["Feature"] = 1, ["Agent"] = 2, ["Session"] = 3,
    };

    private static readonly Dictionary<string, int> RequirementPriorityLock = new()
    {
        ["P0"] = 0, ["P1"] = 1, ["P2"] = 2,
    };

    private static readonly Dictionary<string, int> RequirementStatusLock = new()
    {
        ["Open"] = 0, ["InProgress"] = 1, ["Done"] = 2,
    };

    private static readonly Dictionary<string, int> ExternalProviderLock = new()
    {
        ["GitHub"] = 0,
        ["AzureDevOps"] = 1,
    };

    private static readonly Dictionary<string, int> ProjectSyncProviderLock = new()
    {
        ["None"] = 0,
        ["GitHub"] = 1,
        ["AzureDevOps"] = 2,
    };

    private static readonly Dictionary<string, int> ProjectSyncDirectionLock = new()
    {
        ["LocalOnly"] = 0,
        ["TwoWay"] = 1,
    };

    private static readonly Dictionary<string, int> ExternalLinkStateLock = new()
    {
        ["Active"] = 0, ["Quarantined"] = 1,
    };

    private static readonly Dictionary<string, int> ExternalWriteStateLock = new()
    {
        ["Prepared"] = 0,
        ["Dispatched"] = 1,
        ["Completed"] = 2,
        ["NeedsReview"] = 3,
        ["DefinitiveFailure"] = 4,
        ["ManualRetryAuthorized"] = 5,
    };

    // Mail (KF-37).
    private static readonly Dictionary<string, int> MailProviderLock = new()
    {
        ["Gmail"] = 0, ["Microsoft365"] = 1, ["Imap"] = 2, ["ImportOnly"] = 3,
    };

    private static readonly Dictionary<string, int> MailKindLock = new()
    {
        ["Email"] = 0, ["Meeting"] = 1, ["FileShare"] = 2, ["Notification"] = 3,
    };

    private static readonly Dictionary<string, int> MailDirectionLock = new()
    {
        ["Inbound"] = 0, ["Outbound"] = 1,
    };

    private static readonly Dictionary<string, int> MailLinkStateLock = new()
    {
        ["Suggested"] = 0, ["Verified"] = 1, ["Rejected"] = 2,
    };

    private static readonly Dictionary<string, int> MailLinkSourceLock = new()
    {
        ["User"] = 0, ["Rule"] = 1, ["Thread"] = 2, ["Ai"] = 3, ["Tie"] = 4,
    };

    private static readonly Dictionary<string, int> MailInsightStatusLock = new()
    {
        ["Pending"] = 0, ["Done"] = 1, ["Failed"] = 2,
    };

    // People and companies (KF-39).
    private static readonly Dictionary<string, int> DirectoryStatusLock = new()
    {
        ["Suggested"] = 0, ["Confirmed"] = 1,
    };

    private static readonly Dictionary<string, int> PersonAddressSourceLock = new()
    {
        ["Mail"] = 0, ["User"] = 1,
    };

    private static readonly Dictionary<string, int> MailParticipantRoleLock = new()
    {
        ["From"] = 0, ["To"] = 1, ["Cc"] = 2, ["Bcc"] = 3,
    };

    // The project Files workspace (KF-41).
    private static readonly Dictionary<string, int> FileLocationKindLock = new()
    {
        ["HostFolder"] = 0, ["GoogleDrive"] = 1, ["SharePoint"] = 2, ["OneDrive"] = 3,
    };

    private static readonly Dictionary<string, int> ProjectFileSourceLock = new()
    {
        ["MailAttachment"] = 0, ["GoogleLink"] = 1, ["MicrosoftLink"] = 2, ["WebLink"] = 3, ["Upload"] = 4,
    };

    private static readonly Dictionary<string, int> ProjectFileAccessLock = new()
    {
        ["Unknown"] = 0, ["Available"] = 1, ["NoAccess"] = 2, ["Missing"] = 3,
    };

    private static readonly Dictionary<string, int> ReadinessPolicyLock = new()
    {
        ["Off"] = 0,
        ["Warn"] = 1,
        ["Enforce"] = 2,
        ["EnforceWithApproval"] = 3,
    };

    /// <summary>Every enum that reaches a database column, with its frozen ordinals.</summary>
    public static TheoryData<string, Type, Dictionary<string, int>> PersistedEnums() => new()
    {
        { nameof(CommentType), typeof(CommentType), CommentTypeLock },
        { nameof(WorkStatus), typeof(WorkStatus), WorkStatusLock },
        { nameof(TaskPriority), typeof(TaskPriority), TaskPriorityLock },
        { nameof(IdeaStatus), typeof(IdeaStatus), IdeaStatusLock },
        { nameof(TaskDependencyType), typeof(TaskDependencyType), TaskDependencyTypeLock },
        { nameof(MemoryType), typeof(MemoryType), MemoryTypeLock },
        { nameof(MemoryScope), typeof(MemoryScope), MemoryScopeLock },
        { nameof(RequirementPriority), typeof(RequirementPriority), RequirementPriorityLock },
        { nameof(RequirementStatus), typeof(RequirementStatus), RequirementStatusLock },
        { nameof(ExternalProvider), typeof(ExternalProvider), ExternalProviderLock },
        { nameof(ProjectSyncProvider), typeof(ProjectSyncProvider), ProjectSyncProviderLock },
        { nameof(ProjectSyncDirection), typeof(ProjectSyncDirection), ProjectSyncDirectionLock },
        { nameof(ExternalLinkState), typeof(ExternalLinkState), ExternalLinkStateLock },
        { nameof(ExternalWriteState), typeof(ExternalWriteState), ExternalWriteStateLock },
        { nameof(KanbanFlow.Models.Mail.MailProvider), typeof(KanbanFlow.Models.Mail.MailProvider), MailProviderLock },
        { nameof(KanbanFlow.Models.Mail.MailKind), typeof(KanbanFlow.Models.Mail.MailKind), MailKindLock },
        { nameof(KanbanFlow.Models.Mail.MailDirection), typeof(KanbanFlow.Models.Mail.MailDirection), MailDirectionLock },
        { nameof(KanbanFlow.Models.Mail.MailLinkState), typeof(KanbanFlow.Models.Mail.MailLinkState), MailLinkStateLock },
        { nameof(KanbanFlow.Models.Mail.MailLinkSource), typeof(KanbanFlow.Models.Mail.MailLinkSource), MailLinkSourceLock },
        { nameof(KanbanFlow.Models.Mail.MailInsightStatus), typeof(KanbanFlow.Models.Mail.MailInsightStatus), MailInsightStatusLock },
        { nameof(KanbanFlow.Models.Mail.DirectoryStatus), typeof(KanbanFlow.Models.Mail.DirectoryStatus), DirectoryStatusLock },
        { nameof(KanbanFlow.Models.Mail.PersonAddressSource), typeof(KanbanFlow.Models.Mail.PersonAddressSource), PersonAddressSourceLock },
        { nameof(KanbanFlow.Models.Mail.MailParticipantRole), typeof(KanbanFlow.Models.Mail.MailParticipantRole), MailParticipantRoleLock },
        { nameof(KanbanFlow.Models.Files.FileLocationKind), typeof(KanbanFlow.Models.Files.FileLocationKind), FileLocationKindLock },
        { nameof(KanbanFlow.Models.Files.ProjectFileSource), typeof(KanbanFlow.Models.Files.ProjectFileSource), ProjectFileSourceLock },
        { nameof(KanbanFlow.Models.Files.ProjectFileAccess), typeof(KanbanFlow.Models.Files.ProjectFileAccess), ProjectFileAccessLock },
        { nameof(ReadinessPolicy), typeof(ReadinessPolicy), ReadinessPolicyLock },
    };

    /// <summary>
    /// Catches a REMOVED member and a MOVED member — the two edits that silently re-type existing
    /// rows. This is the assertion that #159-AC2 would have tripped.
    /// </summary>
    [Theory]
    [MemberData(nameof(PersistedEnums))]
    public void LockedMembers_KeepTheirOrdinals(string enumName, Type enumType, Dictionary<string, int> locked)
    {
        foreach (var (member, expected) in locked)
        {
            Assert.True(
                Enum.IsDefined(enumType, member),
                $"{enumName}.{member} was REMOVED. It is persisted as the raw int {expected}, and every " +
                $"member after it shifts down — silently re-typing existing rows on every install that " +
                $"used them. Restore it. If it is genuinely dead, leave the member in place (or reserve " +
                $"the slot) rather than compacting the enum.");

            var actual = Convert.ToInt32(Enum.Parse(enumType, member));
            Assert.True(
                actual == expected,
                $"{enumName}.{member} MOVED from {expected} to {actual}. That number is the on-disk " +
                $"format: every row already stored as {expected} now reads back as a different member. " +
                $"Revert the enum — do not update this expectation.");
        }
    }

    /// <summary>
    /// Appending is the ONE safe change, and this proves a new member was actually appended rather
    /// than slipped into the middle. #247 (adding <c>CommentType.Reflection</c>) is safe only at
    /// ordinal 12 — nothing but this test enforces that.
    /// </summary>
    [Theory]
    [MemberData(nameof(PersistedEnums))]
    public void NewMembers_AreAppendedAboveTheLockedRange(string enumName, Type enumType, Dictionary<string, int> locked)
    {
        var highestLocked = locked.Values.Max();

        foreach (var member in Enum.GetNames(enumType))
        {
            if (locked.ContainsKey(member))
                continue;

            var value = Convert.ToInt32(Enum.Parse(enumType, member));
            Assert.True(
                value > highestLocked,
                $"{enumName}.{member} = {value} was inserted INSIDE the locked range (0..{highestLocked}). " +
                $"It collides with a member already written to disk. Give it {highestLocked + 1} or higher, " +
                $"and add it to the lock map in {nameof(PersistedEnumOrdinalTests)}.");
        }
    }

    /// <summary>
    /// Guards the guard. If someone adds an enum member without adding it here, the lock silently
    /// stops covering it — so require the lock map to be exhaustive, not merely consistent.
    /// </summary>
    [Theory]
    [MemberData(nameof(PersistedEnums))]
    public void LockMap_CoversEveryMember(string enumName, Type enumType, Dictionary<string, int> locked)
    {
        var uncovered = Enum.GetNames(enumType).Where(m => !locked.ContainsKey(m)).ToArray();

        Assert.True(
            uncovered.Length == 0,
            $"{enumName} has member(s) missing from the lock map: {string.Join(", ", uncovered)}. " +
            $"Every persisted member must be pinned here, or a later reorder of it goes unnoticed. " +
            $"Add them with their exact ordinals.");

        var duplicateOrdinals = locked
            .GroupBy(kv => kv.Value)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: [{string.Join(", ", g.Select(kv => kv.Key))}]")
            .ToArray();

        Assert.True(
            duplicateOrdinals.Length == 0,
            $"{enumName} lock map has duplicate ordinals: {string.Join("; ", duplicateOrdinals)}. " +
            $"C# allows two enum members to share an int value, so a collision slips past " +
            $"LockedMembers_KeepTheirOrdinals and NewMembers_AreAppendedAboveTheLockedRange. " +
            $"Each locked ordinal must be unique.");
    }
}
