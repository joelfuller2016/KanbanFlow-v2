using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetHeartbeatRequest(
    string? MachineName,
    double? CpuPercent,
    double? FreeRamGiB,
    double? FreeDiskGiB,
    int? ClaudeProcesses,
    int? CodexProcesses,
    string? WorktreeBranch,
    int? CardId,
    string? Actor,
    bool? RateLimited,
    string? EngineStatus,
    IReadOnlyList<string>? LogLines,
    bool? DiskLow = null,
    string? LaneId = null);

public sealed class FleetHeartbeatStore(
    IDbContextFactory<AppDbContext> factory,
    TimeProvider clock,
    FleetWorkerOptions options)
{
    private static readonly Regex MachineNamePattern = new(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public async Task<FleetPcHeartbeat> RecordAsync(FleetHeartbeatRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = request.MachineName?.Trim();
        if (string.IsNullOrWhiteSpace(name) || !MachineNamePattern.IsMatch(name))
            throw new ValidationException("machineName must be 1-64 letters, digits, dots, underscores or hyphens.");

        var cpu = Bound(request.CpuPercent, 0, 100);
        var ram = Bound(request.FreeRamGiB, 0, 1_048_576);
        var disk = Bound(request.FreeDiskGiB, 0, 1_048_576);
        var claude = Measured(request.ClaudeProcesses) ?? 0;
        var codex = Measured(request.CodexProcesses) ?? 0;
        var branch = TrimTo(request.WorktreeBranch, 200);
        var lane = LaneOf(request.LaneId);
        var actor = TrimTo(request.Actor, 200);
        var engine = TrimTo(request.EngineStatus, 80);
        var cardId = request.CardId is > 0 ? request.CardId : null;
        var now = clock.GetUtcNow().UtcDateTime;

        return await SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            await WriteGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
                SqliteConcurrency.Apply(db.Database.GetDbConnection());
                var row = await FindCanonicalAsync(db, name, ct);
                if (row is null)
                {
                    row = new FleetPcHeartbeat { MachineName = name };
                    db.FleetPcHeartbeats.Add(row);
                }

                row.CpuPercent = cpu;
                row.FreeRamGiB = ram;
                row.FreeDiskGiB = disk;
                row.ClaudeProcesses = claude;
                row.CodexProcesses = codex;
                row.WorktreeBranch = branch;
                row.LaneId = lane;
                row.CardId = cardId;
                row.Actor = actor;
                row.RateLimited = request.RateLimited == true
                    || string.Equals(engine, "rate-limited", StringComparison.OrdinalIgnoreCase);
                row.EngineStatus = engine;
                row.DiskLow = FleetHandoffPipelineService.IsDiskLow(disk, request.DiskLow);
                row.ReceivedAt = now;
                // The next lane on this PC overwrites the row, so what it says about this one is kept.
                // A sender that leaves a count out does not say that nothing of that engine runs.
                await FleetSlotLedger.RememberHeartbeatAsync(db, "pc:" + name, lane, branch, cardId, engine, Measured(request.ClaudeProcesses), Measured(request.CodexProcesses), now, ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.SaveChangesAsync(ct);
                await FleetSlotLedger.PruneHeartbeatsAsync(db, "pc:" + name, now, ct);
                await transaction.CommitAsync(ct);
                return row;
            }
            finally
            {
                WriteGate.Release();
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FleetPcHeartbeat>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.FleetPcHeartbeats.AsNoTracking().ToListAsync(ct);
        return rows
            .GroupBy(h => h.MachineName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(h => h.ReceivedAt).ThenBy(h => h.MachineName, StringComparer.Ordinal).First())
            .OrderBy(h => h.MachineName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// What every lane's heartbeats said within the lane reporting window, by PC name: the last one with a card, and with it
    /// the earlier ones and the stops. A lane that only stopped gives its stop. That one counts for as long as a lease can
    /// last, or the lane would seem to run again under the lease that it still has.
    /// </summary>
    public async Task<ILookup<string, FleetSlotBeat>> SlotBeatsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - FleetLaneReportSet.KeepFor;
        var leased = now.AddSeconds(-FleetCoordination.MaxLeaseTtlSeconds);
        // Only PCs send heartbeats. What an older version knew of a VM's slot is kept in the same form, and is not this PC's.
        // Neither is a card that only a claim gave the slot, since that claim may mean the VM.
        var events = (await db.FleetSlotEvents.AsNoTracking()
                .Where(v => v.Kind == FleetSlotEventKinds.Heartbeat && !v.MachineInferred && v.At >= leased).ToListAsync(ct))
            .Where(v => !FleetSlotId.IsVm(v.MachineId));
        return events.GroupBy(v => FleetSlotId.Of(v.MachineId, Beat(v).LaneName))
            .Select(lane => lane.OrderBy(v => v.At).ThenBy(ArrivalOf).ToArray())
            .Select(lane => lane[^1].At >= cutoff ? [.. lane.Where(v => v.At >= cutoff)] : lane[^1].TaskId is null ? lane[^1..] : [])
            .Where(lane => lane.Length > 0)
            .ToLookup(lane => FleetSlotId.Name(lane[^1].MachineId), lane =>
            {
                var cards = lane.Where(v => v.TaskId is not null).ToArray();
                return Beat(cards.LastOrDefault() ?? lane[^1]) with
                {
                    Earlier = [.. cards.SkipLast(1).Select(Beat)], Stops = [.. lane.Where(v => v.TaskId is null).Select(v => new FleetSlotStop(v.At, ArrivalOf(v)))]
                };
            }, StringComparer.OrdinalIgnoreCase);

        static FleetSlotBeat Beat(FleetSlotEvent item) => new(item.SlotId ?? item.LaneId, item.TaskId, item.At)
        {
            Arrival = ArrivalOf(item),
            HasPhysicalSlot = item.SlotId is not null,
            IsUnnamed = string.IsNullOrWhiteSpace(item.LaneId) || item.LaneId.Contains('/') || item.SlotId is string slot && !StationLogic.Same(slot, item.LaneId)
        };

        static FleetSlotArrival ArrivalOf(FleetSlotEvent item) => new(item.ReceivedAt, item.Id);
    }

    /// <summary>The observed PC with a fresh heartbeat laid over it. The inventory keeps the time it was taken.</summary>
    public static TeamMachine Overlay(TeamMachine machine, FleetPcHeartbeat beat, IEnumerable<FleetSlotBeat> slotBeats) =>
        machine with
        {
            Reachable = true,
            InventoryAt = machine.InventoryAt,
            SampleAt = new DateTimeOffset(DateTime.SpecifyKind(beat.ReceivedAt, DateTimeKind.Utc)),
            CpuPercent = beat.CpuPercent ?? machine.CpuPercent,
            FreeGb = beat.FreeRamGiB ?? machine.FreeGb,
            DiskGb = beat.FreeDiskGiB ?? machine.DiskGb,
            ClaudeRuns = beat.ClaudeProcesses,
            CodexRuns = beat.CodexProcesses,
            CurrentCardId = beat.CardId,
            WorktreeBranch = beat.WorktreeBranch,
            LaneSent = beat.LaneId,
            EngineStatus = beat.EngineStatus,
            FromHeartbeat = true,
            RateLimited = beat.RateLimited,
            SlotBeats = [.. slotBeats],
            SlotBeatsExpired = false
        };

    /// <summary>
    /// A PC whose heartbeat has expired. It says nothing about what runs now, but still which card each slot had when, so
    /// output from before the last handover does not come back.
    /// </summary>
    public static TeamMachine Expired(TeamMachine? machine, FleetPcHeartbeat beat, IEnumerable<FleetSlotBeat> slotBeats) =>
        (machine ?? new TeamMachine(beat.MachineName, false) { FromHeartbeat = true, ClaudeRuns = 0, CodexRuns = 0 }) with
        {
            SlotBeats = [.. slotBeats], SlotBeatsExpired = true
        };

    private static async Task<FleetPcHeartbeat?> FindCanonicalAsync(AppDbContext db, string name, CancellationToken ct)
    {
        var key = name.ToLowerInvariant();
        var matches = await db.FleetPcHeartbeats
            .Where(h => h.MachineName.ToLower() == key)
            .ToListAsync(ct);
        if (matches.Count == 0)
            return null;

        var keep = matches
            .OrderByDescending(h => h.ReceivedAt)
            .ThenBy(h => h.MachineName, StringComparer.Ordinal)
            .First();
        foreach (var extra in matches)
        {
            if (!ReferenceEquals(extra, keep))
                db.FleetPcHeartbeats.Remove(extra);
        }

        return keep;
    }

    public bool IsFresh(FleetPcHeartbeat heartbeat, DateTimeOffset now) =>
        now - new DateTimeOffset(DateTime.SpecifyKind(heartbeat.ReceivedAt, DateTimeKind.Utc)) <= options.HeartbeatOfflineAfter
        && heartbeat.ReceivedAt <= now.UtcDateTime.AddMinutes(5);

    private static double? Bound(double? value, double min, double max) =>
        value is double n && double.IsFinite(n) && n >= min && n <= max ? n : null;

    private static int? Measured(int? value) => value is >= 0 and <= 256 ? value : null;

    /// <summary>The slot that the sender gave, or null when it is no lane id. The machine telemetry counts either way.</summary>
    private static string? LaneOf(string? laneId)
    {
        if (string.IsNullOrWhiteSpace(laneId)) return null;
        try { return FleetCoordination.NormalizeLaneId(laneId); }
        catch (ValidationException) { return null; }
    }

    private static string? TrimTo(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
