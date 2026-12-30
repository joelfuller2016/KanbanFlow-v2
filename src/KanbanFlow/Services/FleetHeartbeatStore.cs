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
    bool? DiskLow = null);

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
        var claude = BoundCount(request.ClaudeProcesses);
        var codex = BoundCount(request.CodexProcesses);
        var branch = TrimTo(request.WorktreeBranch, 200);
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
                row.CardId = cardId;
                row.Actor = actor;
                row.RateLimited = request.RateLimited == true
                    || string.Equals(engine, "rate-limited", StringComparison.OrdinalIgnoreCase);
                row.EngineStatus = engine;
                row.DiskLow = FleetHandoffPipelineService.IsDiskLow(disk, request.DiskLow);
                row.ReceivedAt = now;
                // The next lane on this PC overwrites the row, so what it says about this one is kept.
                if (branch is not null)
                    await FleetSlotLedger.RememberHeartbeatAsync(db, "pc:" + name, branch, cardId, engine, now, ct);
                await db.SaveChangesAsync(ct);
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

    /// <summary>The last heartbeat of every lane that sent one within the lane reporting window, by PC name.</summary>
    public async Task<ILookup<string, FleetSlotBeat>> SlotBeatsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var cutoff = clock.GetUtcNow().UtcDateTime - FleetLaneReportSet.KeepFor;
        var events = await db.FleetSlotEvents.AsNoTracking()
            .Where(v => v.Kind == FleetSlotEventKinds.Heartbeat && v.TaskId != null && v.At >= cutoff).ToListAsync(ct);
        return events.GroupBy(v => FleetSlotId.Of(v.MachineId, v.LaneId)).Select(lane => lane.OrderBy(v => v.At).ThenBy(v => v.Id).ToArray())
            .ToLookup(lane => FleetSlotId.Name(lane[^1].MachineId), lane => new FleetSlotBeat(lane[^1].LaneId, lane[^1].TaskId!.Value, lane[^1].At)
            {
                Earlier = [.. lane.SkipLast(1).Select(v => new FleetSlotBeat(v.LaneId, v.TaskId!.Value, v.At))]
            }, StringComparer.OrdinalIgnoreCase);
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
            EngineStatus = beat.EngineStatus,
            FromHeartbeat = true,
            RateLimited = beat.RateLimited,
            SlotBeats = [.. slotBeats]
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

    private static int BoundCount(int? value) => value is >= 0 and <= 256 ? value.Value : 0;

    private static string? TrimTo(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
