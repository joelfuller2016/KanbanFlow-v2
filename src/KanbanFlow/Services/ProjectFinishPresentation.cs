using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Plain-language labels for how a project's cards finish, derived from
/// <see cref="Project.FleetMergedIsEnough"/>, and for a Done card whose linked PR merged.
/// </summary>
public static class ProjectFinishPresentation
{
    public const string FinishesWhenMerged = "Finishes when merged";
    public const string NeedsDeployApproval = "Needs deploy approval";

    public static string FinishRuleLabel(bool mergedIsEnough) =>
        mergedIsEnough ? FinishesWhenMerged : NeedsDeployApproval;

    /// <summary>
    /// The finish-rule chip is a Fleet pipeline label. Hide it when the project is not
    /// on the fleet, even though <see cref="Project.FleetMergedIsEnough"/> still defaults
    /// to false on every project.
    /// </summary>
    public static string? VisibleFinishRuleLabel(bool usesFleet, bool mergedIsEnough) =>
        usesFleet ? FinishRuleLabel(mergedIsEnough) : null;

    public static string MergedPullLabel(int pullNumber) => $"PR #{pullNumber} merged";
}
