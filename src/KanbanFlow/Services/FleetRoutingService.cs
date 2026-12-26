using KanbanFlow.Data;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetRoutingSnapshot(
    FleetCardRouting Card,
    IReadOnlyList<FleetMachineEligibility> Machines);

/// <summary>Card-scoped squad/CLI routing against registered Fleet machines.</summary>
public sealed class FleetRoutingService(
    IDbContextFactory<AppDbContext> factory, FleetAssignmentStore assignments)
{
    public async Task<FleetCardRouting> GetCardAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Id, t.Feature.ProjectId, t.AssignedRole, t.RequiredCapabilities, t.PreferredCli })
            .FirstOrDefaultAsync(ct);
        if (task == null) throw new TaskNotFoundException(taskId);
        return new(task.Id, task.ProjectId, FleetRouting.NormalizeRole(task.AssignedRole),
            FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
            string.IsNullOrWhiteSpace(task.PreferredCli) ? null : FleetRouting.OptionalCli(task.PreferredCli));
    }

    public async Task<FleetRoutingSnapshot> EvaluateCardAsync(int taskId, CancellationToken ct = default)
    {
        var card = await GetCardAsync(taskId, ct);
        var machines = await assignments.ListMachinesAsync(ct);
        var assigned = await assignments.ListAsync(card.ProjectId, ct: ct);
        var rows = machines.Select(machine =>
        {
            var assignment = assigned.FirstOrDefault(a =>
                string.Equals(a.MachineId, machine.MachineId, StringComparison.OrdinalIgnoreCase));
            return FleetRouting.Evaluate(
                machine.MachineId,
                machine.Capabilities ?? [],
                machine.Roles ?? [FleetRouting.DefaultRole],
                assignment?.Roles ?? [],
                machine.PreferredCli,
                card);
        }).ToArray();
        return new(card, rows);
    }

    public async Task<IReadOnlyList<FleetAssignment>> FilterAssignmentsAsync(
        int? projectId, string? machineId, string? role, string? capability, CancellationToken ct = default)
    {
        var rows = await assignments.ListAsync(projectId, machineId, ct);
        var machines = (await assignments.ListMachinesAsync(ct))
            .ToDictionary(m => m.MachineId, StringComparer.OrdinalIgnoreCase);
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? null : FleetRouting.NormalizeRole(role);
        var normalizedCli = string.IsNullOrWhiteSpace(capability) ? null : FleetRouting.NormalizeCli(capability);
        return rows.Where(assignment =>
        {
            machines.TryGetValue(assignment.MachineId, out var machine);
            if (normalizedRole != null && normalizedRole != FleetRouting.DefaultRole)
            {
                var roles = FleetRouting.MergeRoles(machine?.Roles ?? [], assignment.Roles ?? []);
                if (!roles.Contains(FleetRouting.DefaultRole, StringComparer.Ordinal)
                    && !roles.Contains(normalizedRole, StringComparer.Ordinal))
                    return false;
            }
            if (normalizedCli != null)
            {
                var caps = machine?.Capabilities ?? [];
                if (caps.Count > 0 && !caps.Any(c => c.Name == normalizedCli && c.Available))
                    return false;
            }
            return true;
        }).ToArray();
    }
}
