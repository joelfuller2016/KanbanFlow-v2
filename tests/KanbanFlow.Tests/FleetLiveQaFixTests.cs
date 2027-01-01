namespace KanbanFlow.Tests;

public sealed class FleetLiveQaFixTests
{
    [Fact]
    public void QueueBadgeTooltipUsesCurrentFleetStateAndBoardCardsShowTheRealId()
    {
        var projectView = RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor");
        var card = RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor");
        Assert.Contains("FleetStatusFor(taskId)?.Label ?? QueueBadgeFor(taskId)", projectView, StringComparison.Ordinal);
        Assert.Contains("FleetVisibleTaskIds()", projectView, StringComparison.Ordinal);
        Assert.Contains("FleetCardStatusComposer.ActiveBoardTaskIds", projectView, StringComparison.Ordinal);
        Assert.DoesNotContain("fleetCardStatusByTask.Keys", projectView, StringComparison.Ordinal);
        Assert.DoesNotContain("fleetStatusByTask", projectView, StringComparison.Ordinal);
        Assert.Contains("#@Task.Id", card, StringComparison.Ordinal);
        Assert.Contains("FleetStatus is null", card, StringComparison.Ordinal);
        Assert.DoesNotContain("LastStatus", card, StringComparison.Ordinal);
    }
}
