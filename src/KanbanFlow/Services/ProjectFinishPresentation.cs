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

    public static string MergedPullLabel(int pullNumber) => $"PR #{pullNumber} merged";
}
