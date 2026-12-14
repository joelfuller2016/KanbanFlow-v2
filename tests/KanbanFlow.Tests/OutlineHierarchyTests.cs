using System.Text.RegularExpressions;
using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

/// <summary>
/// Tests for <see cref="OutlineHierarchy"/> ancestor chains and structural guards preventing
/// duplicate outline hover tooltips or conflicting CSS <c>:hover</c> highlights.
/// </summary>
public sealed class OutlineHierarchyTests
{
    [Fact]
    public void BuildFeatureAncestorMap_IncludesSelfAndAllAncestorsInBottomUpOrder()
    {
        var features = new List<Feature>
        {
            new() { Id = 1, ProjectId = 1, Name = "Root Phase" },
            new() { Id = 2, ProjectId = 1, ParentFeatureId = 1, Name = "Sub-Phase" },
            new() { Id = 3, ProjectId = 1, ParentFeatureId = 2, Name = "Leaf Area" },
            new() { Id = 4, ProjectId = 1, ParentFeatureId = 999, Name = "Orphan" }
        };

        var map = OutlineHierarchy.BuildFeatureAncestorMap(features);

        Assert.Equal([1], map[1]);
        Assert.Equal([2, 1], map[2]);
        Assert.Equal([3, 2, 1], map[3]);
        Assert.Equal([4], map[4]);
    }

    [Fact]
    public void BuildSubtaskAncestorMap_IncludesStrictAncestorsAndExcludesSelf()
    {
        var subtasks = new List<Subtask>
        {
            new() { Id = 10, TaskItemId = 1, Text = "Step 1" },
            new() { Id = 20, TaskItemId = 1, ParentSubtaskId = 10, Text = "Step 1.1" },
            new() { Id = 30, TaskItemId = 1, ParentSubtaskId = 20, Text = "Step 1.1.1" }
        };

        var map = OutlineHierarchy.BuildSubtaskAncestorMap(subtasks);

        Assert.Empty(map[10]);
        Assert.Equal([10], map[20]);
        Assert.Equal([20, 10], map[30]);
    }

    [Fact]
    public void BuildAncestorMaps_HandleNullEmptyAndCyclicInputsSafely()
    {
        Assert.Empty(OutlineHierarchy.BuildFeatureAncestorMap(null));
        Assert.Empty(OutlineHierarchy.BuildFeatureAncestorMap([]));
        Assert.Empty(OutlineHierarchy.BuildSubtaskAncestorMap(null));
        Assert.Empty(OutlineHierarchy.BuildSubtaskAncestorMap([]));

        var cyclicFeatures = new List<Feature>
        {
            new() { Id = 1, ProjectId = 1, ParentFeatureId = 2, Name = "A" },
            new() { Id = 2, ProjectId = 1, ParentFeatureId = 1, Name = "B" }
        };
        var fMap = OutlineHierarchy.BuildFeatureAncestorMap(cyclicFeatures);
        Assert.Equal([1, 2], fMap[1]);
        Assert.Equal([2, 1], fMap[2]);

        var cyclicSubtasks = new List<Subtask>
        {
            new() { Id = 5, TaskItemId = 1, ParentSubtaskId = 6, Text = "Sub A" },
            new() { Id = 6, TaskItemId = 1, ParentSubtaskId = 5, Text = "Sub B" }
        };
        var sMap = OutlineHierarchy.BuildSubtaskAncestorMap(cyclicSubtasks);
        Assert.Equal([6], sMap[5]);
        Assert.Equal([5], sMap[6]);
    }

    [Fact]
    public void FormatCsv_JoinsIdsWithCommas()
    {
        Assert.Equal("", OutlineHierarchy.FormatCsv([]));
        Assert.Equal("7", OutlineHierarchy.FormatCsv([7]));
        Assert.Equal("7,3,1", OutlineHierarchy.FormatCsv([7, 3, 1]));
    }

    [Fact]
    public void ProjectOutlineMarkup_EmitsHierarchyMetadataAndOmitsDuplicateNativeTooltips()
    {
        var razor = RepositorySource.Read("src/KanbanFlow/Components/Shared/ProjectOutline.razor");
        var css = RepositorySource.Read("src/KanbanFlow/Components/Shared/ProjectOutline.razor.css");

        Assert.Contains("data-parent-task-id", razor, StringComparison.Ordinal);
        Assert.Contains("data-ancestor-feature-ids", razor, StringComparison.Ordinal);
        Assert.Contains("data-ancestor-subtask-ids", razor, StringComparison.Ordinal);

        Assert.DoesNotMatch(@"(?<![-\w])title\s*=\s*""@task\.Name""", razor);
        Assert.DoesNotMatch(@"(?<![-\w])title\s*=\s*""@subtask\.Text""", razor);
        Assert.DoesNotMatch(@"(?<![-\w])title\s*=\s*""Priority: @task\.Priority""", razor);

        Assert.Contains(".outline-item.is-hierarchy-linked", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".outline-item:hover", css, StringComparison.Ordinal);
    }

    [Fact]
    public void BulkHierarchyToggles_TogglePhasesTasksAndStepsCleanly()
    {
        var project = new Project
        {
            Id = 1,
            Name = "Sample",
            Features =
            [
                new Feature
                {
                    Id = 10,
                    ProjectId = 1,
                    Name = "Phase 1",
                    Tasks =
                    [
                        new TaskItem
                        {
                            Id = 100,
                            Name = "Ticket 1",
                            Subtasks = [new Subtask { Id = 1000, TaskItemId = 100, Text = "Step 1" }]
                        },
                        new TaskItem
                        {
                            Id = 101,
                            Name = "Ticket 2 (no steps)"
                        }
                    ]
                }
            ]
        };

        var expandedFeatures = new HashSet<int> { 10 };
        var expandedTasks = new HashSet<int> { 100 };

        // Collapse Steps only -> Phases + Tasks stay open
        Assert.False(OutlineHierarchy.ToggleAllSteps(project, expandedFeatures, expandedTasks));
        Assert.True(OutlineHierarchy.ArePhasesExpanded(project, expandedFeatures));
        Assert.False(OutlineHierarchy.AreStepsExpanded(project, expandedFeatures, expandedTasks));

        // Expand Steps from collapsed -> re-expands steps
        Assert.False(OutlineHierarchy.ToggleAllSteps(project, expandedFeatures, expandedTasks));
        Assert.True(OutlineHierarchy.AreStepsExpanded(project, expandedFeatures, expandedTasks));

        // Toggle Tasks when steps are open -> focuses on Tasks (collapses Steps)
        Assert.False(OutlineHierarchy.ToggleAllTasks(project, expandedFeatures, expandedTasks));
        Assert.True(OutlineHierarchy.ArePhasesExpanded(project, expandedFeatures));
        Assert.False(OutlineHierarchy.AreStepsExpanded(project, expandedFeatures, expandedTasks));

        // Toggle Tasks when already in Tasks-only mode -> collapses down to Phases only
        Assert.False(OutlineHierarchy.ToggleAllTasks(project, expandedFeatures, expandedTasks));
        Assert.False(OutlineHierarchy.ArePhasesExpanded(project, expandedFeatures));

        // Toggle Tasks when Phases are collapsed -> expands Phases + Tasks (returns true for Sortable refresh)
        Assert.True(OutlineHierarchy.ToggleAllTasks(project, expandedFeatures, expandedTasks));
        Assert.True(OutlineHierarchy.ArePhasesExpanded(project, expandedFeatures));
        Assert.False(OutlineHierarchy.AreStepsExpanded(project, expandedFeatures, expandedTasks));

        // Toggle Phases -> collapses all Phases, then expands them cleanly
        Assert.False(OutlineHierarchy.ToggleAllPhases(project, expandedFeatures, expandedTasks));
        Assert.Empty(expandedFeatures);
        Assert.True(OutlineHierarchy.ToggleAllPhases(project, expandedFeatures, expandedTasks));
        Assert.Contains(10, expandedFeatures);

        // Null / empty safety
        Assert.False(OutlineHierarchy.ToggleAllPhases(null, expandedFeatures, expandedTasks));
        Assert.False(OutlineHierarchy.ToggleAllTasks(null, expandedFeatures, expandedTasks));
        Assert.False(OutlineHierarchy.ToggleAllSteps(null, expandedFeatures, expandedTasks));
    }

    [Fact]
    public void ProjectOutlineMarkup_IncludesStickyCollapsibleToggleHeader()
    {
        var razor = RepositorySource.Read("src/KanbanFlow/Components/Shared/ProjectOutline.razor");
        var css = RepositorySource.Read("src/KanbanFlow/Components/Shared/ProjectOutline.razor.css");

        Assert.Contains("data-testid=\"outline-header-collapse-toggle\"", razor, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"outline-toggle-phases\"", razor, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"outline-toggle-tasks\"", razor, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"outline-toggle-steps\"", razor, StringComparison.Ordinal);
        Assert.Contains("position: sticky;", css, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTaskAncestorMap_And_ToggleAllSteps_SupportArbitraryDepthChildTasks()
    {
        var childL2 = new TaskItem { Id = 202, FeatureId = 10, ParentTaskId = 201, Name = "Subtask L2", Status = WorkStatus.Todo };
        var childL1 = new TaskItem { Id = 201, FeatureId = 10, ParentTaskId = 200, Name = "Subtask L1", Status = WorkStatus.Todo };
        var root = new TaskItem { Id = 200, FeatureId = 10, Name = "Root Task", Status = WorkStatus.Todo };
        var leaf = new TaskItem { Id = 203, FeatureId = 10, Name = "Leaf Task", Status = WorkStatus.Todo };

        var ancestorMap = OutlineHierarchy.BuildTaskAncestorMap([root, childL1, childL2, leaf]);
        Assert.Empty(ancestorMap[200]);
        Assert.Equal([200], ancestorMap[201]);
        Assert.Equal([201, 200], ancestorMap[202]);

        var project = new Project
        {
            Id = 1,
            Name = "Nested",
            Features =
            [
                new Feature
                {
                    Id = 10,
                    ProjectId = 1,
                    Name = "Phase 1",
                    Tasks = [root, childL1, childL2, leaf]
                }
            ]
        };

        var expandedFeatures = new HashSet<int>();
        var expandedTasks = new HashSet<int>();

        Assert.True(OutlineHierarchy.ToggleAllSteps(project, expandedFeatures, expandedTasks));
        Assert.True(OutlineHierarchy.AreStepsExpanded(project, expandedFeatures, expandedTasks));
        Assert.Contains(200, expandedTasks);
        Assert.Contains(201, expandedTasks);
        Assert.DoesNotContain(202, expandedTasks);
        Assert.DoesNotContain(203, expandedTasks);
    }
}
