using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetQaResultTests
{
    private const string Findings =
        @"npm test in apps\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4";
    private const string Repo = "joelfuller2016/gsd-workflow";

    [Fact]
    public void FailureMessageNamesTheRepoAndTheCommand()
    {
        Assert.Equal(
            "QA failed on TEST: joelfuller2016/gsd-workflow: " + Findings,
            FleetQaResult.FailureMessage(Findings, Repo));
    }

    [Fact]
    public void FailureMessageWithoutARepoStillNamesTheCommand()
    {
        Assert.Equal("QA failed on TEST: " + Findings, FleetQaResult.FailureMessage(Findings, null));
        Assert.Equal("QA failed on TEST: " + Findings, FleetQaResult.FailureMessage(Findings, "  "));
    }

    [Fact]
    public void WithRepoDoesNotDuplicateARepoAlreadyInTheFindings()
    {
        var named = Repo + ": " + Findings;
        Assert.Equal(named, FleetQaResult.WithRepo(named, Repo));
        Assert.Equal(Findings, FleetQaResult.WithRepo(Findings, null));
    }

    [Fact]
    public void DisplayAddsTheRepoToAnOlderFailureEvent()
    {
        var stored = "QA failed on TEST: " + Findings;
        Assert.Equal(
            "QA failed on TEST: joelfuller2016/gsd-workflow: " + Findings,
            FleetQaResult.Display(FleetCardEventKinds.Qa, stored, Repo));
    }

    [Fact]
    public void DisplayLeavesAnOlderFailureUnchangedWhenTheRepoIsUnknown()
    {
        var stored = "QA failed on TEST: " + Findings;
        Assert.Equal(stored, FleetQaResult.Display(FleetCardEventKinds.Qa, stored, null));
        Assert.Equal("QA failed on TEST.", FleetQaResult.Display(FleetCardEventKinds.Qa, "QA failed on TEST.", Repo));
    }

    [Fact]
    public void DisplayAddsTheRepoToAnOlderRequeueThatCarriesTheTestResult()
    {
        var stored = "Requeued for build: " + Findings;
        Assert.Equal(
            "Requeued for build: joelfuller2016/gsd-workflow: " + Findings,
            FleetQaResult.Display(FleetCardEventKinds.Requeued, stored, Repo));
        Assert.Equal(
            "Requeued for build: Review requested changes.",
            FleetQaResult.Display(FleetCardEventKinds.Requeued, "Requeued for build: Review requested changes.", Repo));
    }
}
