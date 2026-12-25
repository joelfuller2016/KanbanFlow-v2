using System.Text.Json;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

// Replay Fleet's 5-second poll cadence against the production state transition.
public sealed class TeamMapDeploymentTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TeamEvent Board = new("board:8", 301, Origin, "board", "StatusChanged", "Review");
    private static readonly TeamEvent Turn = new("000000000000000000000002", 301, Origin, "seat", "implement", "running", "Birch");

    private static TeamSnapshot Frame(int seconds, params TeamEvent[] events) =>
        new(51, Origin.AddSeconds(seconds), true, true, "aaaaaaaa-bbb", "running", 2,
            new Dictionary<int, TeamTicketInfo> { [301] = new(301, "T1"), [302] = new(302, "T2") },
            [new("Birch", true), new("Cedar", true)], events) { BoardEventsOk = true };

    private static void Quiet(TeamMapState state)
    {
        Assert.Empty(state.Flashes);
        Assert.Empty(state.MachineFlashes);
    }

    [Fact]
    public void LateBoardEventCanPulseOnceEvenWhenGsdIsOnlyPlanning()
    {
        // The board is cached for 15 seconds. Three polls can see an unchanged
        // board before a real ticket change first reaches the Team Map.
        var prior = Frame(15) with { RunStatus = "draft", Attempt = null };
        var delivered = prior with { At = Origin.AddSeconds(20), Events = [Board] };
        var updated = TeamMapState.Next(prior, delivered);
        Assert.Equal(301, Assert.Single(updated.Flashes));
        Assert.Empty(updated.MachineFlashes);
        Quiet(TeamMapState.Next(delivered, delivered with { At = Origin.AddSeconds(25) }));
    }

    [Fact]
    public void UnlinkedCardPulsesOnBoardActivityDuringGsdOutageButForeignCardDoesNot()
    {
        var at = Origin.ToUnixTimeMilliseconds();
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, projectId = 51, now = at, boardAt = at, boardOk = true,
            cards = new[] { new { id = 301 } }, gsd = new { status = "unavailable" },
            boardEventsOk = true,
            boardEvents = new[]
            {
                new { id = "board:8", kind = "board", taskId = 301, at, stage = "Created" },
                new { id = "board:9", kind = "board", taskId = 902, at, stage = "Created" }
            }
        });
        var current = TeamMapFeed.Parse(51, json, null, Origin.AddSeconds(5));
        Assert.True(current.BoardEventsOk);
        Assert.False(current.RunOk);
        Assert.Empty(current.Tickets);
        var prior = current with { At = Origin.AddSeconds(-5), Events = [] };
        var result = TeamMapState.Next(prior, current);
        Assert.Equal(301, Assert.Single(result.Flashes));
        Assert.Empty(result.MachineFlashes);
    }

    [Fact]
    public void ActivitySourceRecoverySuppressesBoardReplayButKeepsNewGsdTurns()
    {
        var prior = Frame(0) with { BoardEventsOk = false };
        var recovered = Frame(5, Board, Turn with { TaskId = 302 });
        var state = TeamMapState.Next(prior, recovered);
        Assert.Equal(302, Assert.Single(state.Flashes));
        Assert.Equal("Birch", Assert.Single(state.MachineFlashes));
        var change = Board with { Id = "board:12", At = Origin.AddSeconds(8) };
        var next = TeamMapState.Next(recovered, Frame(10, change, Board, Turn));
        Assert.Equal(301, Assert.Single(next.Flashes));
        Assert.Empty(next.MachineFlashes);
    }

    [Fact]
    public void FirstLoadAndReconnectionBaselineHistoryInsteadOfReplayingIt()
    {
        var current = Frame(5, Board, Turn);
        Quiet(TeamMapState.Next(null, current));
        Quiet(TeamMapState.Next(TeamSnapshot.Empty(51) with { At = Origin }, current));
        Quiet(TeamMapState.Next(Frame(0) with { RunOk = false }, Frame(5, Turn)));
        Quiet(TeamMapState.Next(Frame(-30), current));
        Quiet(TeamMapState.Next(Frame(0) with { ProjectId = 50 }, current));
        // A fresh change on the next healthy poll must still work.
        var resumed = Turn with { Id = "000000000000000000000003", At = Origin.AddSeconds(7) };
        var state = TeamMapState.Next(current, Frame(10, resumed, Board, Turn));
        Assert.Equal(301, Assert.Single(state.Flashes));
        Assert.Equal("Birch", Assert.Single(state.MachineFlashes));
    }

    [Fact]
    public void DuplicateIdsCannotPulseOtherTicketsOrOtherMachines()
    {
        var repeated = Turn with { TaskId = 302, Pc = "Cedar" };
        var delivered = Frame(5, Turn, repeated);
        var first = TeamMapState.Next(Frame(0), delivered);
        Assert.Equal(301, Assert.Single(first.Flashes));
        Assert.Equal("Birch", Assert.Single(first.MachineFlashes));
        Quiet(TeamMapState.Next(delivered, Frame(10, repeated)));
    }

    [Fact]
    public void RejectsFutureObservationsAndOutOfOrderPolls()
    {
        var future = Origin.AddSeconds(5).AddMilliseconds(1);
        Quiet(TeamMapState.Next(Frame(0), Frame(5, Turn with { At = future }, Board with { At = future })));
        Quiet(TeamMapState.Next(Frame(5), Frame(5, Board, Turn)));
        Quiet(TeamMapState.Next(Frame(5), Frame(4, Board, Turn)));
    }

    [Theory]
    [InlineData("Birch", true)]
    [InlineData("Cedar", false)]
    [InlineData(null, false)]
    public void SendingAMessageDoesNotProveRecipientActivity(string? reportedPc, bool confirmedSender)
    {
        var message = new TeamEvent("000000000000000000000004", 301, Origin.AddSeconds(2),
            "message", "message", "sent", reportedPc, "Birch", "Cedar");
        var state = TeamMapState.Next(Frame(0), Frame(5, message));
        Assert.Equal(301, Assert.Single(state.Flashes));
        Assert.DoesNotContain("Cedar", state.MachineFlashes);
        if (confirmedSender) Assert.Equal("Birch", Assert.Single(state.MachineFlashes));
        else Assert.Empty(state.MachineFlashes);
    }

    [Fact]
    public void NewRunOrDifferentGsdPlanDoesNotReplayItsJournal()
    {
        Quiet(TeamMapState.Next(Frame(0), Frame(5, Turn) with { Attempt = 3 }));
        Quiet(TeamMapState.Next(Frame(0), Frame(5, Turn) with { PlanId = "bbbbbbbb-aaa" }));
    }
    [Fact]
    public void ReturningFromOneMissingPollCannotRepeatTheSameEvent()
    {
        var first = TeamMapState.Next(Frame(-1), Frame(5, Board, Turn));
        var gap = TeamMapState.Next(first.Snapshot, Frame(10));
        Quiet(TeamMapState.Next(gap.Snapshot, Frame(15, Board, Turn)));
    }

    [Fact]
    public void SameMachineWithDifferentCasingGetsOneIndicator()
    {
        var change = TeamMapState.Next(Frame(-1), Frame(5, Turn with { Pc = "BIRCH" }));
        Assert.True(change.MachineFlashes.Contains("Birch"));
        Assert.Single(change.MachineFlashes);
    }
}
