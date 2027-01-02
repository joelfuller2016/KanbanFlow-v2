using KanbanFlow.Models;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Services;

public static class FleetCapacity
{
    public static int Busy(TeamMachine machine, int recentTurns)
    {
        var lanes = machine.Lanes.Count(l => l.State is "working" or "finishing");
        var processes = (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0);
        var heartbeatJob = machine.FromHeartbeat && machine.CurrentCardId is > 0 ? 1 : 0;
        return Math.Max(Math.Max(recentTurns, lanes), Math.Max(processes, heartbeatJob));
    }

    public static int? Max(TeamMachine machine, int? configuredLimit, int? estimate)
    {
        var lanes = machine.Lanes.Count;
        if (configuredLimit is > 0)
            return Math.Max(configuredLimit.Value, lanes);
        if (estimate is int slots && slots > 0)
            return Math.Max(slots, lanes);
        if (lanes > 0) return lanes;
        if (machine.FromHeartbeat) return Math.Max(1, Busy(machine, 0));
        return configuredLimit is 0 ? 0 : null;
    }

    public static string Label(int busy, int? max) =>
        max is int cap ? $"{busy}/{cap} slots" : busy > 0 ? $"{busy} busy · slots unset" : "Slots unset";
}

public sealed class FleetLiveComposer(
    FleetHeartbeatStore heartbeats,
    AzureVmDiscovery azure,
    TimeProvider clock,
    ILogger<FleetLiveComposer>? logger = null)
{
    // A card and a map opened together share the GSD and inventory requests.
    // Keep the worker API uncached and let each viewer cancel its own wait.
    private readonly Dictionary<int, (DateTimeOffset Started, Task<TeamSnapshot> Read)> viewReads = new();

    internal Task<TeamSnapshot> ForViewAsync(int projectId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (viewReads)
        {
            var now = clock.GetUtcNow();
            foreach (var (id, entry) in viewReads)
            {
                if (entry.Read.IsCompleted && (now - entry.Started >= TimeSpan.FromSeconds(2)
                    || !entry.Read.IsCompletedSuccessfully || !entry.Read.Result.BoardOk))
                    viewReads.Remove(id);
            }
            if (!viewReads.TryGetValue(projectId, out var current))
                viewReads[projectId] = current = (now, ComposeAsync(projectId, CancellationToken.None));
            return current.Read.WaitAsync(ct);
        }
    }

    public async Task<TeamSnapshot> ComposeAsync(int projectId, CancellationToken ct)
    {
        var feed = await TeamMapFeed.ReadAsync(projectId, ct).ConfigureAwait(false);
        if (!feed.BoardOk)
            logger?.LogWarning("GSD board read failed for project {ProjectId}: GET http://127.0.0.1:8787/api/gsd?project={ProjectId} returned no usable JSON.", projectId, projectId);
        else if (feed.PlanIssue == "GSD read failed")
            logger?.LogWarning("GSD feed reported status failed for project {ProjectId}.", projectId);
        return await OverlayAsync(feed, ct).ConfigureAwait(false);
    }

    internal async Task<TeamSnapshot> ForMapAsync(TeamSnapshot feed,
        Func<CancellationToken, Task<FleetInventory>> readInventory, CancellationToken ct)
    {
        if (feed.ProjectId != 0 && !feed.InventoryDiscarded) return feed;

        // A rejected board scope discards diagnostics. Use the same independent
        // inventory as /fleet without trusting anything from the rejected board.
        var inventory = await readInventory(ct);
        return await OverlayAsync(TeamSnapshot.Empty(feed.ProjectId) with
        {
            At = inventory.At, Machines = inventory.Machines, VmReadFailed = !inventory.Ok
        }, ct);
    }

    internal static void OverlayVms(Dictionary<string, TeamMachine> machines, AzureVmDiscoverySnapshot azureSnap)
    {
        foreach (var vm in azureSnap.Machines)
        {
            if (!machines.ContainsKey(vm.Key))
                machines[vm.Key] = vm;
            else if (machines[vm.Key].IsVm && machines[vm.Key].Power is null)
                machines[vm.Key] = machines[vm.Key] with { Power = vm.Power, SampleAt = vm.SampleAt ?? machines[vm.Key].SampleAt };
        }
    }

    public async Task<TeamSnapshot> OverlayAsync(TeamSnapshot feed, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var beats = await heartbeats.ListAsync(ct).ConfigureAwait(false);
        var azureSnap = azure.Current;
        var machines = feed.Machines.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var beat in beats)
        {
            var key = "pc:" + beat.MachineName;
            var presence = heartbeats.Presence(beat, now);
            var fresh = presence.Online;
            machines.TryGetValue(key, out var existing);
            var beatAt = presence.Sample?.EffectiveAt ?? new DateTimeOffset(DateTime.SpecifyKind(beat.ReceivedAt, DateTimeKind.Utc));
            if (fresh
                && existing?.FromHeartbeat == true
                && existing.SampleAt is DateTimeOffset prior
                && prior > beatAt)
            {
                continue;
            }
            if (!fresh)
            {
                // Expired heartbeats must not overwrite live inventory or keep a PC counted as busy.
                if (existing is null)
                {
                    machines[key] = new TeamMachine(beat.MachineName, false)
                    {
                        FromHeartbeat = true,
                        ClaudeRuns = 0,
                        CodexRuns = 0
                    };
                }
                continue;
            }

            var machine = existing ?? new TeamMachine(beat.MachineName, true);
            machines[key] = machine with
            {
                Reachable = true,
                SampleAt = beatAt,
                CpuPercent = beat.CpuPercent ?? machine.CpuPercent,
                FreeGb = beat.FreeRamGiB ?? machine.FreeGb,
                DiskGb = beat.FreeDiskGiB ?? machine.DiskGb,
                ClaudeRuns = beat.ClaudeProcesses,
                CodexRuns = beat.CodexProcesses,
                CurrentCardId = beat.CardId,
                WorktreeBranch = beat.WorktreeBranch,
                EngineStatus = beat.EngineStatus,
                FromHeartbeat = true,
                RateLimited = beat.RateLimited,
                DiskLow = beat.DiskLow || FleetHandoffPipelineService.IsDiskLow(beat.FreeDiskGiB)
            };
        }

        OverlayVms(machines, azureSnap);

        var vmWarning = azureSnap.Warning;
        // A later discovery failure keeps the last VM inventory, but the guided dashboard
        // only renders VmWarning when VmReadFailed is true.
        var vmFailed = feed.VmReadFailed || !string.IsNullOrWhiteSpace(vmWarning);

        var attention = new List<string>();
        foreach (var machine in machines.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!machine.IsVm && machine.Reachable == false)
                attention.Add($"{machine.Name} is offline");
            if (machine.RateLimited)
                attention.Add($"{machine.Name} engine is rate-limited");
        }
        if (vmFailed)
            attention.Add(string.IsNullOrWhiteSpace(vmWarning) ? "VM inventory incomplete" : vmWarning);
        else if (!string.IsNullOrWhiteSpace(vmWarning))
            attention.Add(vmWarning);

        return feed with
        {
            At = now,
            Machines = machines.Values.OrderBy(m => m.IsVm).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            VmReadFailed = vmFailed,
            VmWarning = vmWarning,
            Attention = attention
        };
    }
}
