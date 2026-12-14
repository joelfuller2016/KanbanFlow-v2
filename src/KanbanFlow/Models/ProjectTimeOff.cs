namespace KanbanFlow.Models;

/// <summary>
/// Scheduled personal time off or non-working block on a project calendar. When <see cref="HoursOff"/>
/// is <c>null</c> (or equals/exceeds daily working hours), each date in the range has zero capacity;
/// otherwise that many hours are deducted from each workday in range.
/// </summary>
public class ProjectTimeOff
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public required string Title { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public double? HoursOff { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
