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
    public WorkStatus Status { get; set; } = WorkStatus.Backlog;
    public TaskPriority Priority { get; set; } = TaskPriority.Low;
    public string? Assignee { get; set; }
    public string? ClaimedBy { get; set; }
    public DateTime? ClaimedAt { get; set; }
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
    /// Optional developer effort estimate in Story Points (minimum 3 when set; leaf tasks default to 3).
    /// </summary>
    public int? StoryPoints { get; set; }
    public string? SystemMapViewSlug { get; set; }
    public string? SystemMapNodeId { get; set; }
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
