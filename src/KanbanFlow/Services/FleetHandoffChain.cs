using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetHandoffChainEntry(
    string Actor,
    string? MachineId,
    string? LaneId,
    string? Provider,
    string Role,
    DateTime StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? EndedAt,
    long DurationSeconds,
    string Outcome);

/// <summary>
/// Read-only card handoff chain: one row per lease (and unmatched handoff), oldest first.
/// Reuses <see cref="FleetCardActivityStore"/> for leases and handoffs.
/// </summary>
public sealed class FleetHandoffChain(
    FleetCardActivityStore activity,
    IDbContextFactory<AppDbContext> factory,
    TimeProvider clock)
{
    public const int MaxEntries = 50;

    public async Task<IReadOnlyList<FleetHandoffChainEntry>> GetAsync(int taskId, CancellationToken ct = default)
    {
        var card = await activity.GetAsync(taskId, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var phases = await db.FleetPhaseEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId)
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
            .ToListAsync(ct);
        var qaEvents = await db.FleetCardEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.Qa)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync(ct);

        var now = clock.GetUtcNow().UtcDateTime;
        var used = new HashSet<int>();
        var entries = new List<FleetHandoffChainEntry>();

        foreach (var past in card.PastLeases)
            entries.Add(FromLease(past.MachineId, past.LaneId, past.Provider, past.AcquiredAt, past.EndedAt,
                past.EndReason, card, phases, qaEvents, used, now, active: false));

        if (card.ActiveLease is { } active)
            entries.Add(FromLease(active.MachineId, active.LaneId, active.Provider, active.AcquiredAt, endedAt: null,
                endReason: null, card, phases, qaEvents, used, now, active: true));

        foreach (var handoff in card.Handoffs.Where(h => !used.Contains(h.Id)))
            entries.Add(FromHandoff(handoff, card));

        return entries
            .OrderBy(e => e.StartedAt).ThenBy(e => e.LaneId, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Actor)
            .TakeLast(MaxEntries)
            .ToArray();
    }

    private static FleetHandoffChainEntry FromLease(
        string machineId, string laneId, string? provider, DateTime startedAt, DateTime? endedAt, string? endReason,
        FleetCardActivity card, IReadOnlyList<FleetPhaseEvent> phases, IReadOnlyList<FleetCardEvent> qaEvents,
        HashSet<int> used, DateTime now, bool active)
    {
        var end = endedAt ?? now;
        var leaseHandoffs = card.Handoffs.Where(h => MatchesLease(h, machineId, laneId, startedAt, end)).ToArray();
        foreach (var handoff in leaseHandoffs) used.Add(handoff.Id);
        var leasePhases = phases.Where(p => MatchesHolder(p.MachineId, p.LaneId, machineId, laneId)
            && p.OccurredAt >= startedAt && p.OccurredAt <= end).ToArray();
        var leaseQa = qaEvents.Where(e => e.CreatedAt >= startedAt && e.CreatedAt <= end
            && (string.IsNullOrWhiteSpace(e.LaneId) || e.LaneId.Equals(laneId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(e.MachineId) || e.MachineId.Equals(machineId, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        var role = RoleFromStage(leaseHandoffs.Select(h => h.Stage).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)))
            ?? RoleFromPhases(leasePhases)
            ?? RoleFromAssignments(card, machineId);
        var actor = FirstNonEmpty(provider, leaseHandoffs.Select(h => h.AgentName).FirstOrDefault(), laneId) ?? laneId;
        var outcome = Outcome(active, endReason, role, leaseHandoffs, leasePhases, leaseQa);
        return new(actor, machineId, laneId, provider, role, startedAt, endedAt,
            Math.Max(0, (long)(end - startedAt).TotalSeconds), outcome);
    }

    private static FleetHandoffChainEntry FromHandoff(FleetHandoffView handoff, FleetCardActivity card)
    {
        var role = RoleFromStage(handoff.Stage) ?? RoleFromAssignments(card, handoff.MachineId);
        var actor = FirstNonEmpty(handoff.Provider, handoff.AgentName) ?? handoff.AgentName;
        var outcome = Outcome(active: false, endReason: "released", role, [handoff], [], []);
        return new(actor, handoff.MachineId, handoff.AgentName, handoff.Provider, role,
            handoff.CreatedAt, handoff.CreatedAt, 0, outcome);
    }

    private static bool MatchesLease(FleetHandoffView handoff, string machineId, string laneId, DateTime start, DateTime end)
    {
        if (handoff.CreatedAt < start || handoff.CreatedAt > end) return false;
        var agentMatches = handoff.AgentName.Equals(laneId, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(handoff.MachineId)) return agentMatches;
        return handoff.MachineId.Equals(machineId, StringComparison.OrdinalIgnoreCase) && agentMatches;
    }

    private static bool MatchesHolder(string machineId, string laneId, string leaseMachine, string leaseLane) =>
        machineId.Equals(leaseMachine, StringComparison.OrdinalIgnoreCase)
        && laneId.Equals(leaseLane, StringComparison.OrdinalIgnoreCase);

    private static string? RoleFromStage(string? stage) => stage?.Trim().ToLowerInvariant() switch
    {
        "build" => "build",
        "review" => "review",
        "qa" => "qa",
        "deploy" => "deploy",
        "owner" => "owner",
        _ => null
    };

    private static string? RoleFromPhases(IReadOnlyList<FleetPhaseEvent> phases)
    {
        if (phases.Any(p => p.Phase is "deploy" or "merge")) return "deploy";
        if (phases.Any(p => p.Phase == "qa")) return "qa";
        if (phases.Any(p => p.Phase == "review")) return "review";
        if (phases.Any(p => p.Phase == "pr-opened")) return "build";
        return null;
    }

    private static string RoleFromAssignments(FleetCardActivity card, string? machineId)
    {
        var roles = card.EligibleMachines
            .FirstOrDefault(m => machineId != null && m.MachineId.Equals(machineId, StringComparison.OrdinalIgnoreCase))
            ?.Roles ?? [];
        if (roles.Contains("qa", StringComparer.OrdinalIgnoreCase)) return "qa";
        if (roles.Contains("deployer", StringComparer.OrdinalIgnoreCase)) return "deploy";
        return "build";
    }

    private static string Outcome(
        bool active, string? endReason, string role,
        IReadOnlyList<FleetHandoffView> handoffs, IReadOnlyList<FleetPhaseEvent> phases,
        IReadOnlyList<FleetCardEvent> qaEvents)
    {
        if (active) return "in-progress";
        if (string.Equals(endReason, "expired", StringComparison.OrdinalIgnoreCase)) return "expired";

        if (role == "qa")
        {
            if (qaEvents.Any(e => IsFail(e.Detail) || IsFail(e.Message))
                || handoffs.Any(h => IsFail(h.Outcome) || IsFail(h.Status)))
                return "qa-failed";
            if (qaEvents.Any(e => IsPass(e.Detail) || IsPass(e.Message))
                || handoffs.Any(h => IsPass(h.Outcome) || IsPass(h.Status)))
                return "qa-passed";
        }
        if (role == "review" && (handoffs.Count > 0 || phases.Any(p => p.Phase == "review")))
            return "reviewed";
        if (role == "build" && (phases.Any(p => p.Phase == "pr-opened") || handoffs.Any(h => !string.IsNullOrWhiteSpace(h.PrUrl))))
            return "pr-opened";
        if (handoffs.Count > 0) return "handed-off";
        return "released";
    }

    private static bool IsFail(string? value) =>
        value != null && (value.Equals("fail", StringComparison.OrdinalIgnoreCase)
            || value.Equals("failed", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("QA failed", StringComparison.OrdinalIgnoreCase));

    private static bool IsPass(string? value) =>
        value != null && (value.Equals("pass", StringComparison.OrdinalIgnoreCase)
            || value.Equals("passed", StringComparison.OrdinalIgnoreCase)
            || value.Contains("QA passed", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("QA not applicable", StringComparison.OrdinalIgnoreCase));

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
