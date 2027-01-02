using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetProviderStatus(string Name, bool? Available, int? Runs, bool? RateLimited);

public sealed record FleetClaimStatus(
    int TaskId, int ProjectId, string ClaimedBy, DateTimeOffset? ClaimedAt, string Status);

public sealed record FleetLiveAssignment(
    int Id, int ProjectId, string? ProjectName, int MaxLanes, int Priority,
    IReadOnlyList<string> Providers, bool Enabled,
    IReadOnlyList<string> Roles, string? PreferredCli);

public sealed record FleetLiveMachine(
    string MachineId, string Name, string Kind, string Status, bool? Reachable, DateTimeOffset? HeartbeatAt,
    IReadOnlyList<FleetLane> Lanes, IReadOnlyList<FleetClaimStatus> ActiveClaims,
    IReadOnlyList<FleetProviderStatus> Providers, IReadOnlyList<FleetLiveAssignment> Assignments,
    IReadOnlyList<FleetTaskLeaseView> ActiveLeases,
    IReadOnlyList<FleetCliCapability> Capabilities, IReadOnlyList<string> Roles, string? PreferredCli,
    string? WorkerStatus = null, DateTimeOffset? WorkerHeartbeatAt = null)
{
    public bool Retired { get; init; }
    public StoredPcSnapshot? Sample { get; init; }
    public bool Online => !Retired && (Kind == "vm" ? Status == "online" :
        WorkerStatus == "online" && WorkerHeartbeatAt != null);
}

public sealed record FleetLiveSnapshot(
    DateTimeOffset GeneratedAt, bool InventoryOk, IReadOnlyList<FleetLiveMachine> Machines);

/// <summary>Aggregates inventory, claims, station configs and project assignments for GSD and the Fleet UI.</summary>
public sealed class FleetLiveService(
    IDbContextFactory<AppDbContext> factory, FleetAssignmentStore assignments, FleetLeaseStore leases,
    FleetHeartbeatStore? heartbeats = null, TimeProvider? clock = null)
{
    public async Task<FleetLiveSnapshot> GetAsync(CancellationToken ct = default) =>
        await GetAsync(await TeamMapFeed.ReadInventoryAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    internal async Task<FleetLiveSnapshot> GetAsync(FleetInventory inventory, CancellationToken ct = default)
    {
        IReadOnlyDictionary<string, FleetWorkerPresence>? workers = null;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var reporters = inventory.Machines.ToDictionary(m => m.Key, m => m.ReporterLanes ??
            m.Lanes.Select(l => l with { HeartbeatAt = l.HeartbeatAt ?? m.SampleAt }).ToArray(), StringComparer.OrdinalIgnoreCase);
        if (heartbeats != null)
        {
            workers = await heartbeats.ListPresenceAsync(now, ct);
            inventory = OverlayHeartbeats(inventory, workers);
        }
        inventory = inventory with
        {
            Machines = inventory.Machines.Select(m => m with
            {
                Lanes = MergeLanes(heartbeats?.WorkerLanes(m.Key, now) ?? [],
                    reporters.GetValueOrDefault(m.Key) ?? [], now, workers?.GetValueOrDefault(m.Key)?.Online == true)
            }).ToArray()
        };
        await assignments.RegisterMachinesAsync(
            inventory.Machines.Select(m => (m.Key, m.Name, m.SampleAt)), ct).ConfigureAwait(false);
        var registered = await assignments.ListMachinesAsync(ct).ConfigureAwait(false);
        var assigned = await assignments.ListAsync(ct: ct).ConfigureAwait(false);
        var claims = await LoadClaimsAsync(ct).ConfigureAwait(false);
        var activeLeases = await leases.ListActiveAsync(ct).ConfigureAwait(false);
        var live = Build(inventory, registered, assigned, claims, activeLeases, workers);
        await using var db = await factory.CreateDbContextAsync(ct);
        var retired = await db.FleetMachinePreferences.AsNoTracking().Where(p => p.Retired)
            .Select(p => p.MachineId).ToHashSetAsync(StringComparer.OrdinalIgnoreCase, ct);
        return live with { Machines = live.Machines.Select(m => m with { Retired = retired.Contains(m.MachineId) }).ToArray() };
    }

    internal static FleetLane[] MergeLanes(IReadOnlyList<FleetLane> workers, IReadOnlyList<FleetLane> reporters,
        DateTimeOffset now, bool workerOnline = false)
    {
        var fresh = workers.Where(l => !l.Stale).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // PC presence survives a restart, but worker lanes arrive with the next lane-bearing heartbeat.
        var awaitingLanes = workerOnline && workers.Count == 0;
        var visible = reporters.Where(l => (fresh.Count == 0 && !awaitingLanes) || !fresh.Contains(l.Name) &&
            (l.State is "working" or "finishing" || l.CardId != null || !string.IsNullOrWhiteSpace(l.Reference)));
        return workers.Concat(visible.Select(l => l with
        {
            Stale = l.Stale || now - l.HeartbeatAt > TimeSpan.FromMinutes(10)
        })).ToArray();
    }

    internal static FleetLiveSnapshot Build(
        FleetInventory inventory,
        IReadOnlyList<FleetMachineRecord> registered,
        IReadOnlyList<FleetAssignment> assigned,
        IReadOnlyList<(string MachineId, FleetClaimStatus Claim)> claims,
        IReadOnlyList<FleetTaskLeaseView>? leases = null,
        IReadOnlyDictionary<string, FleetWorkerPresence>? workers = null)
    {
        leases ??= [];
        var live = inventory.Machines.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in inventory.Machines) ids.Add(machine.Key);
        foreach (var machine in registered) ids.Add(machine.MachineId);
        foreach (var assignment in assigned) ids.Add(assignment.MachineId);
        foreach (var lease in leases) ids.Add(lease.MachineId);

        var machines = ids.Select(id =>
        {
            live.TryGetValue(id, out var observed);
            var record = registered.FirstOrDefault(m => string.Equals(m.MachineId, id, StringComparison.OrdinalIgnoreCase));
            var name = observed?.Name ?? record?.DisplayName ?? (id.Length > 3 ? id[3..] : id);
            var kind = id.StartsWith("vm:", StringComparison.OrdinalIgnoreCase) ? "vm" : "pc";
            var worker = workers?.GetValueOrDefault(id);
            var workerStatus = kind == "vm" ? null : worker?.Online == true ? "online"
                : worker?.NotReporting == true ? "not-reporting" : "offline";
            var status = Status(observed);
            var machineClaims = claims.Where(c => string.Equals(c.MachineId, id, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Claim).ToArray();
            var machineAssignments = assigned
                .Where(a => string.Equals(a.MachineId, id, StringComparison.OrdinalIgnoreCase))
                .Select(a => new FleetLiveAssignment(a.Id, a.ProjectId, a.ProjectName, a.MaxLanes, a.Priority, a.Providers, a.Enabled,
                    a.Roles ?? [FleetRouting.DefaultRole], a.PreferredCli))
                .ToArray();
            var machineLeases = leases
                .Where(l => string.Equals(l.MachineId, id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var capabilities = Capabilities(record);
            return new FleetLiveMachine(
                id, name, kind, status, observed?.Reachable, observed?.SampleAt ?? record?.LastSeenAt,
                observed?.Lanes ?? [], machineClaims, Providers(observed, capabilities), machineAssignments, machineLeases,
                capabilities, record?.Roles ?? [FleetRouting.DefaultRole], record?.PreferredCli,
                workerStatus, worker?.Sample?.EffectiveAt ?? worker?.ReceivedAt) { Sample = worker?.Sample };
        })
        .OrderByDescending(m => m.Status == "online")
        .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
        .ToArray();

        return new(inventory.At, inventory.Ok, machines);
    }

    private static FleetInventory OverlayHeartbeats(FleetInventory inventory, IReadOnlyDictionary<string, FleetWorkerPresence> workers)
    {
        var machines = inventory.Machines.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, worker) in workers)
        {
            var beat = worker.Heartbeat;
            machines.TryGetValue(key, out var existing);
            if (!worker.Online)
            {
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
                SampleAt = worker.Sample?.EffectiveAt ?? worker.ReceivedAt,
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

        return inventory with
        {
            Machines = machines.Values.OrderBy(m => m.IsVm).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    private async Task<IReadOnlyList<(string MachineId, FleetClaimStatus Claim)>> LoadClaimsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.Tasks.AsNoTracking()
            .Where(t => t.ClaimedBy != null && t.Status != WorkStatus.Done)
            .Select(t => new { t.Id, t.ClaimedBy, t.ClaimedAt, t.Status, t.Feature.ProjectId })
            .ToListAsync(ct).ConfigureAwait(false);
        var claims = new List<(string, FleetClaimStatus)>();
        foreach (var row in rows)
        {
            if (!TryMachineFromClaim(row.ClaimedBy, out var machineId)) continue;
            DateTimeOffset? claimedAt = row.ClaimedAt is DateTime at
                ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
            claims.Add((machineId, new(row.Id, row.ProjectId, row.ClaimedBy!, claimedAt, row.Status.ToString())));
        }
        return claims;
    }

    internal static bool TryMachineFromClaim(string? claimedBy, out string machineId)
    {
        machineId = "";
        if (string.IsNullOrWhiteSpace(claimedBy) || !claimedBy.StartsWith("GSD/", StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = claimedBy[4..];
        var slash = rest.LastIndexOf('/');
        if (slash <= 0) return false;
        return FleetAssignmentStore.TryNormalizeMachineId(rest[..slash], out machineId);
    }

    private static string Status(TeamMachine? machine)
    {
        if (machine == null) return "unknown";
        if (machine.IsVm)
            return machine.Power is "running" ? "online" : machine.Power is null ? "unknown" : "offline";
        return machine.Reachable switch { true => "online", false => "offline", _ => "unknown" };
    }

    private static IReadOnlyList<FleetCliCapability> Capabilities(FleetMachineRecord? record)
    {
        if (record?.Capabilities is { Count: > 0 } reported) return reported;
        // Reachability is host telemetry. Until a machine reports CLI capabilities, keep
        // Claude/Codex/agy unreported rather than treating an online PC as installed.
        return [];
    }

    private static IReadOnlyList<FleetProviderStatus> Providers(TeamMachine? machine, IReadOnlyList<FleetCliCapability> capabilities)
    {
        bool? Available(string name) =>
            capabilities.FirstOrDefault(c => c.Name == name)?.Available;

        return
        [
            new("Claude", Available("claude"), machine?.ClaudeRuns, null),
            new("Codex", Available("codex"), machine?.CodexRuns, null),
            new("Antigravity/agy", Available("agy"), null, null)
        ];
    }
}
