using KanbanFlow.Models;

namespace KanbanFlow.Services;

public sealed record FleetOverviewProject(
    int Id, string Name, string? Organization);

public sealed record FleetOverviewProjectLink(
    int ProjectId, string ProjectName, string? Organization, bool Enabled);

public sealed record FleetOverviewMachine(
    string MachineId, string Name, string Kind, string Status,
    IReadOnlyList<FleetOverviewProjectLink> Projects);

public sealed record FleetOverviewSnapshot(
    int MachineCount, int OnlineCount, int OfflineCount, int UnknownCount,
    IReadOnlyList<FleetOverviewMachine> Machines,
    IReadOnlyList<FleetOverviewProject> Projects);

/// <summary>
/// Cross-project Fleet overview for <c>/fleet</c>. Assignment links stay inside the
/// projects the current board can already list; unknown machines keep their live status.
/// </summary>
public static class FleetOverviewComposer
{
    public static FleetOverviewSnapshot Compose(
        FleetLiveSnapshot live,
        IReadOnlyList<FleetOverviewProject> projects)
    {
        var known = projects.ToDictionary(p => p.Id);
        var machines = live.Machines.Where(m => !m.Retired).Select(machine =>
        {
            var links = machine.Assignments
                .Where(a => known.ContainsKey(a.ProjectId))
                .Select(a =>
                {
                    var project = known[a.ProjectId];
                    return new FleetOverviewProjectLink(
                        project.Id,
                        project.Name,
                        project.Organization,
                        a.Enabled);
                })
                .OrderBy(link => link.ProjectName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(link => link.ProjectId)
                .ToArray();
            return new FleetOverviewMachine(
                machine.MachineId, machine.Name, machine.Kind, machine.Online ? "online" :
                    machine.Status == "unknown" && machine.WorkerHeartbeatAt == null ? "unknown" : "offline", links);
        }).ToArray();

        return new(
            machines.Length,
            machines.Count(m => m.Status == "online"),
            machines.Count(m => m.Status == "offline"),
            machines.Count(m => m.Status is not "online" and not "offline"),
            machines,
            projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToArray());
    }

    public static FleetOverviewProject FromProject(Project project) =>
        new(project.Id, project.Name, project.Organization?.Name ?? project.Company);
}
