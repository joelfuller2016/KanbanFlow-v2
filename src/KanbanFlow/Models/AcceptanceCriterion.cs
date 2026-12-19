using System.ComponentModel.DataAnnotations;

namespace KanbanFlow.Models;

public class AcceptanceCriterion
{
    public int Id { get; set; }
    public int TaskItemId { get; set; }
    public required string Text { get; set; }
    public bool Completed { get; set; }
    public int SortOrder { get; set; }
    /// <summary>
    /// Optional reference into <see cref="TaskItem.Plan"/> (e.g., "Step 2", "Section: Gate"; max 64 chars).
    /// </summary>
    [MaxLength(64)]
    public string? PlanReference { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public TaskItem TaskItem { get; set; } = null!;
}
