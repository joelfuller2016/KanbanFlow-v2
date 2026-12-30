using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetRepoResolverTests
{
    [Fact]
    public void FromDescription_KeepsTrailingHyphenInRepoToken()
    {
        Assert.Equal("owner/service-", FleetRepoResolver.FromDescription("Clone repo:owner/service- before build."));
        Assert.Equal("owner/service-", FleetRepoResolver.FromDescription("repo:owner/service-"));
        Assert.Equal("joelfuller2016/gsd-workflow", FleetRepoResolver.FromDescription(
            "Work lives in repo:joelfuller2016/gsd-workflow for this card."));
    }

    [Fact]
    public void ResolveRepository_FallsBackToRepositoryUrlWhenDisplayNameIsNotOwnerName()
    {
        var project = new Project
        {
            Name = "Short label",
            RepositoryName = "service",
            RepositoryUrl = "https://github.com/joelfuller2016/KanbanFlow-v2.git"
        };

        Assert.Equal(
            "joelfuller2016/KanbanFlow-v2",
            FleetRepoResolver.ResolveRepository(null, null, null, null, project));
        Assert.Equal("joelfuller2016/KanbanFlow-v2", FleetRepoResolver.ResolveProjectDefault(project));
    }

    [Fact]
    public void ResolveRepository_KeepsExplicitOwnerNameOverUrl()
    {
        var project = new Project
        {
            Name = "Named",
            RepositoryName = "owner/custom",
            RepositoryUrl = "https://github.com/owner/other"
        };

        Assert.Equal("owner/custom", FleetRepoResolver.ResolveProjectDefault(project));
    }
}
