using System.ComponentModel.DataAnnotations;

namespace KanbanFlow.Models;

public class TaskItem
{
    public int Id { get; set; }
    public int FeatureId { get; set; }
    public int? ParentTaskId { get; set; }
    public required string Name { get; set; }
    /// <summary>
    /// Optional short non-technical summary (max 1000 chars) written for leadership and
    /// exported into Project Plan reports ahead of detailed technical descriptions.
    /// </summary>
    public string? ExecutiveSummary { get; set; }
    public string? Description { get; set; }
    /// <summary>
    /// Optional why/value statement (blast radius, affected users/systems, risk, rollback impact; max 2000 chars).
    /// </summary>
    [MaxLength(2000)]
    public string? Impact { get; set; }
    /// <summary>
    /// Optional Markdown execution &amp; verification plan mapped to acceptance criteria (AC-1..N).
    /// </summary>
    public string? Plan { get; set; }
    /// <summary>UTC timestamp when <see cref="Plan"/> was last created, edited, or cleared.</summary>
    public DateTime? PlanUpdatedAt { get; set; }
    /// <summary>Actor name who approved the current <see cref="Plan"/> revision.</summary>
    [MaxLength(100)]
    public string? PlanApprovedBy { get; set; }
    /// <summary>UTC timestamp when the current plan revision was approved; cleared when readiness inputs change.</summary>
    public DateTime? PlanApprovedAt { get; set; }
    public WorkStatus Status { get; set; } = WorkStatus.Backlog;
    public TaskPriority Priority { get; set; } = TaskPriority.Low;
    public string? Assignee { get; set; }
    public string? ClaimedBy { get; set; }
    public DateTime? ClaimedAt { get; set; }
    /// <summary>UTC expiry of a worker lease. Null when the card is not held by a timed worker lease.</summary>
    public DateTime? LeaseExpiresAt { get; set; }
    /// <summary>How many times an expired worker lease has returned this card to Todo.</summary>
    public int StallRetryCount { get; set; }
    /// <summary>True after more than two stall recoveries. Distinct from dependency blocking.</summary>
    public bool WorkerBlocked { get; set; }
    /// <summary>Last 30 worker log lines submitted with a lease heartbeat or failure report, stored in full.</summary>
    public string? LastWorkerLog { get; set; }
    /// <summary>
    /// Finite ordering rank. Fractional values let a drag place this task between two
    /// persisted siblings without rewriting either sibling's rank (#307).
    /// </summary>
    public double SortOrder { get; set; }
    /// <summary>
    /// Optional explicit execution/completion rank used in the Outline and execution views,
    /// stored independently from <see cref="SortOrder"/> so reordering completion sequence never
    /// alters Kanban board card order and vice versa.
    /// </summary>
    public double? CompletionOrder { get; set; }
    /// <summary>
    /// Optional developer effort estimate in Story Points (minimum 3 when set; null means Unestimated).
    /// </summary>
    public int? StoryPoints { get; set; }
    public string? SystemMapViewSlug { get; set; }
    public string? SystemMapNodeId { get; set; }
    /// <summary>
    /// Optional kind of card (Bug, Task, ...), one of the project's card types when it was set.
    /// Null means the card has no type. See <see cref="Services.CardTypeCatalog"/>.
    /// </summary>
    [MaxLength(40)]
    public string? CardType { get; set; }
    /// <summary>
    /// Optional squad/role routing tag: frontend, backend, qa, infra, or any.
    /// Null is treated as <c>any</c> so existing cards stay claimable by every machine.
    /// </summary>
    [MaxLength(20)]
    public string? AssignedRole { get; set; }
    /// <summary>JSON array of required CLI names (<c>claude</c>, <c>codex</c>, <c>agy</c>).</summary>
    public string? RequiredCapabilities { get; set; }
    /// <summary>Optional preferred CLI for this card: claude, codex, or agy.</summary>
    [MaxLength(20)]
    public string? PreferredCli { get; set; }
    /// <summary>
    /// Optional GitHub <c>owner/name</c> override when this card's code lives in a
    /// different repository from the project default.
    /// </summary>
    [MaxLength(200)]
    public string? RepositoryOverride { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    public Feature Feature { get; set; } = null!;
    public TaskItem? ParentTask { get; set; }
    public List<TaskItem> ChildTasks { get; set; } = [];
    public List<Subtask> Subtasks { get; set; } = [];
    public List<AcceptanceCriterion> AcceptanceCriteria { get; set; } = [];
    public List<TaskComment> Comments { get; set; } = [];
    public List<TaskDependency> Dependencies { get; set; } = [];
    public List<TaskDependency> BlockingDependencies { get; set; } = [];
    public List<ExternalWorkItemLink> ExternalLinks { get; set; } = [];
    public List<TaskAttachment> Attachments { get; set; } = [];
    public List<TaskDocumentLink> DocumentLinks { get; set; } = [];
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum WorkStatus
{
    Backlog = 0,
    Todo = 1,
    InProgress = 2,
    Review = 3,
    Done = 4
}

// ON-DISK CONTRACT: persisted as a raw ordinal int (no HasConversion). Append only — never
// change, reorder, or remove a member. Locked by PersistedEnumOrdinalTests. See CommentType.
public enum TaskPriority
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3
}
