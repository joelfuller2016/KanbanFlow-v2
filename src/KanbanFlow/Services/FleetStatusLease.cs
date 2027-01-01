using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed class FleetLeaseRequiredException(string message) : Exception(message);

internal static partial class FleetStatusLease
{
    [GeneratedRegex(@"\A(?:(?:[A-Za-z0-9_.-]+-)?(?:claude|codex|agy|gsd)-\d+|lane-[A-Za-z0-9_.:-]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedLaneId();

    internal static async Task EnsureHolderAsync(AppDbContext db, TaskItem task, string? actor,
        DateTime now, CancellationToken ct, string? machineId = null, string? laneId = null)
    {
        var label = actor?.Trim();
        if (machineId is not null || laneId is not null)
        {
            machineId = FleetAssignmentStore.NormalizeMachineId(machineId ?? "");
            laneId = FleetCoordination.NormalizeLaneId(laneId);
        }
        else if (label?.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) == true
            || label?.StartsWith("vm:", StringComparison.OrdinalIgnoreCase) == true)
        {
            var parts = label.Split('/', 2);
            machineId = FleetAssignmentStore.NormalizeMachineId(parts[0]);
            laneId = FleetCoordination.NormalizeLaneId(parts.ElementAtOrDefault(1));
        }
        else if (label?.Split(" · ") is [var machineName, _, var lane])
        {
            // FleetAssignService.FormatAssignee omits the pc:/vm: prefix.
            machineId = machineName;
            laneId = FleetCoordination.NormalizeLaneId(lane);
        }
        else
        {
            if (string.IsNullOrEmpty(label)) return;
            // Custom lane IDs are allowed. Recognize them after release or transfer as well.
            var machines = await db.FleetTaskLeases.Where(l => EF.Functions.Collate(l.LaneId, "NOCASE") == label)
                .Select(l => l.MachineId)
                .Union(db.FleetTaskLeaseHistories.Where(h => EF.Functions.Collate(h.LaneId, "NOCASE") == label)
                    .Select(h => h.MachineId)).ToListAsync(ct);
            if (machines.Count == 0 && !GeneratedLaneId().IsMatch(label)) return;
            if (machines.Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                throw new FleetLeaseRequiredException($"Lane {label} is used on multiple machines. Supply machineId and laneId.");
            machineId = machines.FirstOrDefault();
            laneId = label;
        }

        var lease = await db.FleetTaskLeases.AsNoTracking()
            .FirstOrDefaultAsync(l => l.TaskId == task.Id && l.ExpiresAt > now, ct);
        if (lease is null)
            throw new FleetLeaseRequiredException($"Task {task.Id} has no active fleet lease. Claim the card before changing its status.");
        var machineMatches = string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(lease.MachineId[3..], machineId, StringComparison.OrdinalIgnoreCase);
        if (!machineMatches || !string.Equals(lease.LaneId, laneId, StringComparison.OrdinalIgnoreCase))
            throw new FleetLeaseConflictException(FleetLeaseStore.ToView(lease, task.Feature.ProjectId));
    }
}
