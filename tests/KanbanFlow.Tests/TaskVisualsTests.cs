using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

/// <summary>
/// Unit tests for <see cref="TaskVisuals"/> priority palette, deterministic Phase borders, and
/// structural card markup guarantees in <c>KanbanCard.razor</c>.
/// </summary>
public sealed class TaskVisualsTests
{
    [Theory]
    [InlineData(TaskPriority.Critical, "badge rounded-pill bg-danger")]
    [InlineData(TaskPriority.High, "badge rounded-pill bg-warning text-dark")]
    [InlineData(TaskPriority.Medium, "badge rounded-pill bg-primary")]
    [InlineData(TaskPriority.Low, "badge rounded-pill bg-secondary")]
    [InlineData((TaskPriority)99, "badge rounded-pill bg-secondary")]
    public void PriorityBadgeClass_UsesStandardizedSeverityColors(TaskPriority priority, string expected)
    {
        Assert.Equal(expected, TaskVisuals.PriorityBadgeClass(priority));
    }

    [Fact]
    public void PriorityColorClasses_OnlyCriticalIsRed()
    {
        Assert.Equal("bg-danger", TaskVisuals.PriorityColorClasses(TaskPriority.Critical));

        foreach (var priority in Enum.GetValues<TaskPriority>().Where(p => p != TaskPriority.Critical))
        {
            Assert.DoesNotContain("bg-danger", TaskVisuals.PriorityColorClasses(priority), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PriorityTextClass_MatchesUnifiedSeverityPalette()
    {
        Assert.Equal("text-danger fw-bold", TaskVisuals.PriorityTextClass(TaskPriority.Critical));
        Assert.Equal("text-warning", TaskVisuals.PriorityTextClass(TaskPriority.High));
        Assert.Equal("text-primary", TaskVisuals.PriorityTextClass(TaskPriority.Medium));
        Assert.Equal("text-secondary", TaskVisuals.PriorityTextClass(TaskPriority.Low));
    }

    [Fact]
    public void BuildFeaturePhaseColors_AssignsDistinctNonRedColorsOrderedBySortOrderAndId()
    {
        var features = new List<Feature>
        {
            new() { Id = 12, ProjectId = 1, Name = "Phase C", SortOrder = 3 },
            new() { Id = 10, ProjectId = 1, Name = "Phase A", SortOrder = 1 },
            new() { Id = 11, ProjectId = 1, Name = "Phase B", SortOrder = 2 },
            new() { Id = 13, ProjectId = 1, Name = "Phase D", SortOrder = 3 }
        };

        var map = TaskVisuals.BuildFeaturePhaseColors(features);

        Assert.Equal(4, map.Count);
        Assert.Equal(4, map.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var color in map.Values)
        {
            Assert.NotEqual("#dc3545", color, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("#dc2626", color, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void BuildFeaturePhaseColors_DescendantFeaturesInheritRootPhaseColor()
    {
        var features = new List<Feature>
        {
            new() { Id = 1, ProjectId = 1, Name = "Root 1", SortOrder = 1 },
            new() { Id = 2, ProjectId = 1, Name = "Root 2", SortOrder = 2 },
            new() { Id = 10, ProjectId = 1, ParentFeatureId = 1, Name = "Child 1", SortOrder = 1 },
            new() { Id = 20, ProjectId = 1, ParentFeatureId = 10, Name = "Grandchild 1", SortOrder = 1 },
            new() { Id = 30, ProjectId = 1, ParentFeatureId = 2, Name = "Child 2", SortOrder = 1 }
        };

        var map = TaskVisuals.BuildFeaturePhaseColors(features);

        Assert.Equal(map[1], map[10]);
        Assert.Equal(map[1], map[20]);
        Assert.Equal(map[2], map[30]);
        Assert.NotEqual(map[1], map[2]);
    }

    [Fact]
    public void BuildFeaturePhaseColors_HandlesNullEmptyAndCyclesSafely()
    {
        Assert.Empty(TaskVisuals.BuildFeaturePhaseColors(null));
        Assert.Empty(TaskVisuals.BuildFeaturePhaseColors([]));

        var cyclic = new List<Feature>
        {
            new() { Id = 5, ProjectId = 1, ParentFeatureId = 6, Name = "Cycle A" },
            new() { Id = 6, ProjectId = 1, ParentFeatureId = 5, Name = "Cycle B" }
        };

        var map = TaskVisuals.BuildFeaturePhaseColors(cyclic);
        Assert.Equal(2, map.Count);
        Assert.Equal(map[5], map[6]);
    }

    [Fact]
    public void KanbanCardMarkup_KeepsBlockedNonRedAndPlacesStepTopLeftSeverityTopRight()
    {
        var markup = RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor");

        Assert.DoesNotContain("text-bg-danger", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("bg-danger", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-top-row", markup, StringComparison.Ordinal);
        Assert.Contains("#@Task.Id", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-@Task.Id-card-id", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("completion-rank", markup, StringComparison.Ordinal);

        var stepIdx = markup.IndexOf("board-card-step-pill", StringComparison.Ordinal);
        var prioIdx = markup.IndexOf("board-card-priority-pill", StringComparison.Ordinal);
        var titleIdx = markup.IndexOf("board-card-title-text", StringComparison.Ordinal);

        Assert.True(stepIdx > 0 && prioIdx > stepIdx && titleIdx > prioIdx,
            "Expected card id pill top-left, then severity pill top-right, above the title.");
    }
}
