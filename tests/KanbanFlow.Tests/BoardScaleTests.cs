using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class BoardScaleTests
{
    [Theory]
    [InlineData(BoardFleetState.NotInFleet, null, false, true)]
    [InlineData(BoardFleetState.NotInFleet, null, true, false)]
    [InlineData(BoardFleetState.Queued, "queued", true, true)]
    [InlineData(BoardFleetState.Working, "queued", true, false)]
    [InlineData(BoardFleetState.Working, "building", true, true)]
    [InlineData(BoardFleetState.Working, "qa", true, true)]
    [InlineData(BoardFleetState.Working, null, true, true)]
    [InlineData(BoardFleetState.NeedsYou, "deploy", true, true)]
    [InlineData(BoardFleetState.Done, "building", true, false)]
    public void FleetAndLabelCombineWithExistingFilters(BoardFleetState state, string? kind, bool active, bool expected)
    {
        var item = new TaskItem { Name = "Fix bug", Assignee = "Lee", Priority = TaskPriority.High };
        var existing = new TaskFilterState { Assignee = "Lee", Priorities = [TaskPriority.High], Search = "fix" };
        var filters = new BoardFilters(state, "Bug");
        bool Matches() => TaskFilter.Matches(item, existing) && filters.Matches(item, ["bug"], kind, active, false);
        Assert.Equal(expected, Matches());
        Assert.False(filters.Matches(item, ["debug"], kind, active, false));
        item.Assignee = "Sam";
        Assert.False(Matches());
    }

    [Fact]
    public void BlockersAndApprovalNeedAttentionButDoneTakesPrecedence()
    {
        var item = new TaskItem { Name = "Deploy" };
        bool Match(BoardFleetState state, bool approval = false) =>
            new BoardFilters(state).Matches(item, [], "building", true, approval);
        Assert.True(Match(BoardFleetState.NeedsYou, true));
        item.WorkerBlocked = true;
        Assert.True(Match(BoardFleetState.NeedsYou));
        Assert.True(Match(BoardFleetState.Stuck));
        Assert.False(Match(BoardFleetState.Working));
        item.Status = WorkStatus.Done;
        Assert.True(Match(BoardFleetState.Done));
        Assert.False(Match(BoardFleetState.Stuck));
        Assert.False(Match(BoardFleetState.NeedsYou, true));
    }

    [Fact]
    public void LabelsComeFromBothImportHeadersAndIgnoreBodyText()
    {
        var item = new TaskItem { Name = "Issue", Description = """
            <!-- kanbanflow-sync -->
            **State:** OPEN · **Milestone:** M1 · **Labels:** bug, help wanted
            <!-- /kanbanflow-sync -->
            Body · **Labels:** fake
            """ };
        Assert.Equal(["bug", "help wanted"], BoardFilters.Labels(item));
        item.Description = "**GitHub:** [#1](url) · **State:** OPEN · **Labels:** bug; help wanted\nBody";
        Assert.Equal(["bug", "help wanted"], BoardFilters.Labels(item));
        item.Description = "Body · **Labels:** fake";
        Assert.Empty(BoardFilters.Labels(item));
    }

    [Fact]
    public void LabelsSurviveSyncHeadersLongerThanThePreview()
    {
        var item = new TaskItem
        {
            Name = "Issue",
            Description = "<!-- kanbanflow-sync -->\n**State:** OPEN · **Milestone:** "
                + new string('x', MirroredDescription.ScanChars)
                + " · **Labels:** bug, help wanted\n<!-- /kanbanflow-sync -->\nBody · **Labels:** fake"
        };
        Assert.Equal(["bug", "help wanted"], BoardFilters.Labels(item));
    }

    [Fact]
    public void QueryPreservesExistingFiltersAndSpecialCharacters()
    {
        var filters = new BoardFilters(BoardFleetState.NeedsYou, "C# & C++");
        var uri = "https://board.test/project/1" + filters.AppendTo("?q=test");
        Assert.Equal(filters, BoardFilters.FromUri(uri));
        Assert.Equal("test", TaskFilterState.FromUri(uri).Search);
        Assert.False(BoardFilters.FromUri("https://board.test/project/1?fleetState=100").Active);
    }

    [Fact]
    public void RangeUsesVisibleOrderInBothDirectionsAndFallsBackWhenAnchorHidden()
    {
        HashSet<int> selected = [1];
        BoardScale.Toggle(selected, 5, null, null);
        BoardScale.Toggle(selected, 9, 5, [9, 2, 5, 7]);
        Assert.True(selected.SetEquals([1, 2, 5, 9]));
        BoardScale.Toggle(selected, 7, 9, [9, 2, 5, 7]);
        Assert.Contains(7, selected);
        BoardScale.Toggle(selected, 7, 9, [5, 7]);
        Assert.DoesNotContain(7, selected);
    }

    [Fact]
    public async Task MoveReportsForeignProjectAndContinuesWithValidCard()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        static TaskItem NewCard(string name) => new()
        {
            Name = name, Feature = new Feature { Name = name, Project = new Project { Name = name } }
        };
        var valid = NewCard("Here");
        var foreign = NewCard("Elsewhere");
        db.AddRange(valid, foreign);
        await db.SaveChangesAsync();
        var service = new TaskService(factory);
        var errors = await BoardScale.ApplyAsync([foreign.Id, valid.Id],
            id => service.MoveOnBoardAsync(id, WorkStatus.Todo, valid.Feature.Project.Id, 0, "User"), default);
        Assert.Equal(foreign.Id, Assert.Single(errors).Key);
        await db.Entry(valid).ReloadAsync();
        await db.Entry(foreign).ReloadAsync();
        Assert.Equal(WorkStatus.Todo, valid.Status);
        Assert.Equal(WorkStatus.Backlog, foreign.Status);
    }

    [Fact]
    public async Task BulkCallsEachCardOnceAndPreservesRefusals()
    {
        var calls = new List<int>();
        var errors = await BoardScale.ApplyAsync([3, 5, 3, 7], id =>
        {
            calls.Add(id);
            return id == 5 ? Task.CompletedTask : Task.FromException(new InvalidOperationException($"Refused {id}"));
        }, default);
        Assert.Equal([3, 5, 7], calls);
        Assert.Equal("Refused 3", errors[3]);
        Assert.Equal("Refused 7", errors[7]);
        Assert.DoesNotContain(5, errors.Keys);
    }

    [Fact]
    public void DensityAndSelectionAreScopedToTheTaskBoard()
    {
        Assert.Equal("kanbanflow.boardDensity.v1", BoardScale.DensityKey);
        var host = RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.Board.cs");
        Assert.Contains("\"localStorage.getItem\", _cts.Token, BoardScale.DensityKey", host);
        Assert.Contains("SaveBoardPreferenceAsync(BoardScale.DensityKey", host);
        Assert.Contains("\"localStorage.getItem\", _cts.Token, BoardScale.PreviewKey", host);
        Assert.Contains("SaveBoardPreferenceAsync(BoardScale.PreviewKey", host);
        Assert.Contains("\"localStorage.setItem\", _cts.Token, key, value", host);
        var css = RepositorySource.Read("src/KanbanFlow/wwwroot/app.css");
        Assert.Contains(".board-compact .board-card-reveal { display: none;", css);
        Assert.Contains(".board-compact .board-card .card-body { padding:", css);
        var card = RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor");
        Assert.Matches(@"@if \(SelectMode\)\s*\{\s*<button[^>]+select-checkbox", card);
        var page = RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor");
        Assert.Contains("status => status == WorkStatus.Done && doneCollapsed", page);
    }

    [Fact]
    public void CollapsedDoneGripIsVisibleOutsideTheToggleAndHasNoButtonOverlay()
    {
        var css = RepositorySource.Read("src/KanbanFlow/wwwroot/app.css");
        Assert.Matches(@"\.task-board \.kanban-column-collapsed \.kanban-column-drag-grip\s*\{\s*display: block;", css);
        Assert.DoesNotContain(".kanban-column-header button::after", css);
        Assert.Matches(@"\.kanban-column-collapsed > \.d-flex\s*\{[^}]*position:\s*relative;", css);
        var column = RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanColumn.razor");
        Assert.Matches(@"data-column-drag-handle=[^>]+>\s*<span class=""kanban-column-drag-grip", column);
    }
}
