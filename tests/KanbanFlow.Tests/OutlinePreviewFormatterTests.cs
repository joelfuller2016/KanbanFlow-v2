using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class OutlinePreviewFormatterTests
{
    [Fact]
    public void BuildExcerpt_PrefersPlainOverviewAndExcludesTechnicalDetails()
    {
        var description = """
            ### Overview
            Explain why **this milestone** improves deployment speed and reliability.

            ### Technical Details & Workflow
            - Run `dotnet publish -c Release` against internal host `10.0.1.50`.
            """;

        var excerpt = OutlinePreviewFormatter.BuildExcerpt(description);

        Assert.Equal("Explain why this milestone improves deployment speed and reliability.", excerpt);
        Assert.DoesNotContain("dotnet publish", excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain("10.0.1.50", excerpt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExcerpt_StripsGitHubSyncHeaderAndReturnsBodyText()
    {
        var description = """
            <!-- kanbanflow-sync -->
            **Issue:** https://github.com/example/repo/issues/42
            **State:** OPEN · **Milestone:** M1 · **Labels:** ui
            **Open PR:** none
            **Synced:** 2026-12-14T10:00:00.000Z
            <!-- /kanbanflow-sync -->

            Highlight the matching board card when hovering an outline task.
            """;

        var excerpt = OutlinePreviewFormatter.BuildExcerpt(description);

        Assert.Equal("Highlight the matching board card when hovering an outline task.", excerpt);
        Assert.DoesNotContain("kanbanflow-sync", excerpt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExcerpt_HandlesTruncationWhitespaceAndSimpleProse()
    {
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildExcerpt(null));
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildExcerpt("   \r\n  "));

        Assert.Equal("Simple plain summary.", OutlinePreviewFormatter.BuildExcerpt("Simple **plain** summary."));

        var longText = string.Join(" ", Enumerable.Repeat("milestone", 30));
        var truncated = OutlinePreviewFormatter.BuildExcerpt(longText, maxLength: 60);

        Assert.True(truncated.Length <= 60);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStepsJson_ReturnsOrderedTreeStrippedOfMarkdown()
    {
        var subtasks = new List<Subtask>
        {
            new() { Id = 2, TaskItemId = 1, Text = "**Step 2:** Verify `staging` health", Completed = true, SortOrder = 2 },
            new() { Id = 1, TaskItemId = 1, Text = "Step 1: Deploy `alpha` build", Completed = false, SortOrder = 1 },
            new() { Id = 3, TaskItemId = 1, ParentSubtaskId = 1, Text = "Sub-step 1a: Warm cache", Completed = false, SortOrder = 1 }
        };

        var json = OutlinePreviewFormatter.BuildStepsJson(subtasks);
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;

        Assert.Equal(3, arr.GetArrayLength());
        Assert.Equal(1, arr[0].GetProperty("id").GetInt32());
        Assert.Equal("Step 1: Deploy alpha build", arr[0].GetProperty("text").GetString());
        Assert.False(arr[0].GetProperty("done").GetBoolean());
        Assert.Equal(0, arr[0].GetProperty("depth").GetInt32());

        Assert.Equal(3, arr[1].GetProperty("id").GetInt32());
        Assert.Equal("Sub-step 1a: Warm cache", arr[1].GetProperty("text").GetString());
        Assert.Equal(1, arr[1].GetProperty("depth").GetInt32());

        Assert.Equal(2, arr[2].GetProperty("id").GetInt32());
        Assert.Equal("Step 2: Verify staging health", arr[2].GetProperty("text").GetString());
        Assert.True(arr[2].GetProperty("done").GetBoolean());
    }

    [Fact]
    public void BuildStepsJson_HandlesEmptyMaxItemsAndCyclicSubtasksSafely()
    {
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildStepsJson(null));
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildStepsJson([]));
        Assert.Equal(string.Empty, OutlinePreviewFormatter.CleanStepText("   "));

        var cyclic = new List<Subtask>
        {
            new() { Id = 10, TaskItemId = 1, ParentSubtaskId = 11, Text = "Cycle A", SortOrder = 1 },
            new() { Id = 11, TaskItemId = 1, ParentSubtaskId = 10, Text = "Cycle B", SortOrder = 2 },
            new() { Id = 12, TaskItemId = 1, Text = "Root C", SortOrder = 3 }
        };

        var cappedJson = OutlinePreviewFormatter.BuildStepsJson(cyclic, maxItems: 2);
        using var doc = JsonDocument.Parse(cappedJson);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public void BuildStepsJson_IncludesRecursiveChildTasksWithDepths()
    {
        var root = new TaskItem { Id = 10, FeatureId = 1, Name = "Root", SortOrder = 0 };
        var child1 = new TaskItem { Id = 11, FeatureId = 1, ParentTaskId = 10, Name = "Child A", Status = WorkStatus.Done, SortOrder = 0 };
        var grandchild = new TaskItem { Id = 12, FeatureId = 1, ParentTaskId = 11, Name = "Grandchild A1", Status = WorkStatus.Todo, SortOrder = 0 };

        var json = OutlinePreviewFormatter.BuildStepsJson([root, child1, grandchild], root);
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;

        Assert.Equal(2, arr.GetArrayLength());
        Assert.Equal(11, arr[0].GetProperty("id").GetInt32());
        Assert.True(arr[0].GetProperty("done").GetBoolean());
        Assert.Equal(0, arr[0].GetProperty("depth").GetInt32());

        Assert.Equal(12, arr[1].GetProperty("id").GetInt32());
        Assert.False(arr[1].GetProperty("done").GetBoolean());
        Assert.Equal(1, arr[1].GetProperty("depth").GetInt32());
    }
}
