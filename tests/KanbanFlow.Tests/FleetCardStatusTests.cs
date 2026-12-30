using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetCardStatusTests
{
    [Fact]
    public void MapsQueuedBuildingReviewQaDeployAndDone()
    {
        var queued = FleetCardStatusComposer.Map(
            Task(1, WorkStatus.Todo),
            Queue(1, 3, "queued", "build"),
            null, null);
        Assert.Equal("Queued #3", queued?.Label);
        Assert.False(queued?.OnTile);

        var building = FleetCardStatusComposer.Map(
            Task(2, WorkStatus.InProgress),
            Queue(2, 1, "dispatched", "build") with { DispatchedLaneId = "De-codex-1" },
            Lease(2, "De-codex-1"),
            null);
        Assert.Equal("Building · De-codex-1", building?.Label);

        var review = FleetCardStatusComposer.Map(
            Task(3, WorkStatus.Review),
            Queue(3, 1, "queued", "review"),
            null, null);
        Assert.Equal("Review", review?.Label);

        var qa = FleetCardStatusComposer.Map(
            Task(4, WorkStatus.Review),
            Queue(4, 1, "queued", "qa"),
            null, null);
        Assert.Equal("QA", qa?.Label);

        var deploy = FleetCardStatusComposer.Map(
            Task(5, WorkStatus.Review),
            Queue(5, 1, "dispatched", "deploy"),
            null, null);
        Assert.Equal("Awaiting deploy", deploy?.Label);

        var leasedQa = FleetCardStatusComposer.Map(
            Task(8, WorkStatus.Review),
            Queue(8, 1, "dispatched", "qa") with { DispatchedLaneId = "De-codex-qa" },
            Lease(8, "De-codex-qa"),
            null);
        Assert.Equal("QA", leasedQa?.Label);
        Assert.Equal("qa", leasedQa?.Kind);

        var leasedDeploy = FleetCardStatusComposer.Map(
            Task(9, WorkStatus.Review),
            Queue(9, 1, "dispatched", "deploy") with { DispatchedLaneId = "De-codex-deploy" },
            Lease(9, "De-codex-deploy"),
            null);
        Assert.Equal("Awaiting deploy", leasedDeploy?.Label);
        Assert.Equal("deploy", leasedDeploy?.Kind);

        var done = FleetCardStatusComposer.Map(
            Task(6, WorkStatus.Done),
            Queue(6, 1, "done", "build"),
            null, null);
        Assert.Equal("Done", done?.Label);

        var staleHeartbeat = FleetCardStatusComposer.Map(
            Task(10, WorkStatus.Done),
            Queue(10, 1, "dispatched", "build") with { DispatchedLaneId = "De-codex-1" },
            Lease(10, "De-codex-1"),
            "De-codex-1");
        Assert.Equal("Done", staleHeartbeat?.Label);
        Assert.Equal("done", staleHeartbeat?.Kind);

        Assert.Null(FleetCardStatusComposer.Map(Task(7, WorkStatus.Todo), null, null, null));
    }

    private static TaskItem Task(int id, WorkStatus status) => new()
    {
        Id = id, Name = "Card " + id, Status = status, FeatureId = 1
    };

    private static FleetWorkQueueItemView Queue(int taskId, int position, string status, string stage) =>
        new(taskId, 10, taskId, position, "owner", DateTime.UtcNow, null, null, null, status,
            null, null, null, null, "Card " + taskId, stage, "dev", null);

    private static FleetTaskLeaseView Lease(int taskId, string lane) =>
        new(taskId, taskId, 10, "pc:Dell", lane, "Codex", 600,
            DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow, DateTime.UtcNow.AddMinutes(8));
}
