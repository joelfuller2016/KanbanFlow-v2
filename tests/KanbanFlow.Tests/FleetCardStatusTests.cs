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

    [Theory]
    [InlineData(null)]
    [InlineData("former-bot")]
    public void ReleasedDispatchKeepsLabelWithoutLiveHolder(string? heartbeat)
    {
        var dispatch = Queue(1, 1, "dispatched", "build") with
        {
            DispatchedLaneId = "former-bot", DispatchedMachineId = "pc:Desk"
        };
        var status = FleetCardStatusComposer.Map(Task(1, WorkStatus.InProgress), dispatch, null, heartbeat);
        Assert.Equal("Dispatched · former-bot", status?.Label);
        Assert.Null(status!.LaneId);
        Assert.False(status.Work?.Held);
        Assert.Null(status.Work?.Lane);
        Assert.Null(status.Work?.Machine);
        Assert.Equal("Build", status.Work?.Chip);
    }

    [Fact]
    public void ActiveBoardTaskIdsKeepOpenFleetWorkAndHideDoneSubtasks()
    {
        var statuses = new[]
        {
            new FleetCardStatusView(3617, "Queued #1", "queued", 1, null, false),
            new FleetCardStatusView(3618, "Building · lane", "building", 2, "lane", true),
            new FleetCardStatusView(3619, "Review", "review", 3, "lane", true),
            new FleetCardStatusView(3620, "QA", "qa", 4, "lane", true),
            new FleetCardStatusView(3621, "Awaiting deploy", "deploy", 5, "lane", true),
            new FleetCardStatusView(3999, "Done", "done", 6, null, true),
            new FleetCardStatusView(4000, "Done", "done", null, null, true)
        };
        var taskStatus = new Dictionary<int, WorkStatus>
        {
            [3617] = WorkStatus.Todo,
            [3618] = WorkStatus.InProgress,
            [3619] = WorkStatus.Review,
            [3620] = WorkStatus.Review,
            [3621] = WorkStatus.Review,
            [3622] = WorkStatus.InProgress,
            [3999] = WorkStatus.Done,
            [4000] = WorkStatus.Done
        };

        var ids = FleetCardStatusComposer.ActiveBoardTaskIds(
            [Queue(3617, 1, "queued", "build"), Queue(3999, 6, "done", "build")],
            statuses,
            [3622, 4000],
            taskStatus);

        Assert.Equal(new HashSet<int> { 3617, 3618, 3619, 3620, 3621, 3622 }, ids);
        Assert.DoesNotContain(3999, ids);
        Assert.DoesNotContain(4000, ids);
        Assert.False(FleetCardStatusComposer.IsActiveBoardWork(statuses[5]));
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
