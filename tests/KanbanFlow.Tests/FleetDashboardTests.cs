using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetDashboardTests
{
    [Fact]
    public async Task CompactFleetLandsOnTheMachineTableWithoutTheWizardOrCardDump()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("GamingPC", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, CpuPercent = 33, FreeGb = 12.4, FromHeartbeat = true,
                    CurrentCardId = 1839, Lanes = [new("lane-1", "working")]
                }
            ],
            Attention = ["Dell is offline"]
        };
        var cards = new[] { new TaskItem { Id = 1839, Name = "Heartbeat ingestion", Status = WorkStatus.InProgress, FeatureId = 1 } };

        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        RenderFragment child = b =>
        {
            b.OpenComponent<FleetDashboard>(0);
            b.AddAttribute(1, nameof(FleetDashboard.Project), project);
            b.AddAttribute(2, nameof(FleetDashboard.Tasks), cards);
            b.CloseComponent();
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<CascadingValue<TeamMapState>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = TeamMapState.Next(null, snapshot),
                    ["ChildContent"] = child
                }));
            return result.ToHtmlString();
        });
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-machine-table']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-attention']"));
        Assert.Contains("Needs attention", doc.Body!.TextContent);
        Assert.Contains("GamingPC", doc.Body.TextContent);
        Assert.Contains("33%", doc.Body.TextContent);
        Assert.Contains("12.4 GiB", doc.Body.TextContent);
        Assert.Contains("#1839", doc.Body.TextContent);
        Assert.Null(doc.QuerySelector("[data-testid='fleet-step-1']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-card-1839']"));
        Assert.DoesNotContain("Step 5 of 5", doc.Body.TextContent);
    }
}
