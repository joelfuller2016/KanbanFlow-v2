namespace KanbanFlow.Models;

/// <summary>
/// Join entity linking a <see cref="TaskItem"/> (root task or nested subtask) to a
/// <see cref="ProjectDocument"/> wiki page or folder so attached documentation is navigable from
/// the task's folder view and inherited by descendant subtasks.
/// </summary>
public sealed class TaskDocumentLink
{
    public int Id { get; set; }
    public int TaskItemId { get; set; }
    public TaskItem TaskItem { get; set; } = null!;

    public int ProjectDocumentId { get; set; }
    public ProjectDocument ProjectDocument { get; set; } = null!;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
