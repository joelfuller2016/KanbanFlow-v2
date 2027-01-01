using System.Collections.Concurrent;
using System.Text.Json;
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
    JsonElement? Lanes = null,
    JsonElement? LanesSchema = null);

internal sealed record FleetWorkerPresence(FleetPcHeartbeat Heartbeat, bool Online)
{
    public DateTimeOffset ReceivedAt => new(DateTime.SpecifyKind(Heartbeat.ReceivedAt, DateTimeKind.Utc));
}

public sealed class FleetHeartbeatStore(
    IDbContextFactory<AppDbContext> factory,
    TimeProvider clock,
    FleetWorkerOptions options)
{
    private static readonly Regex MachineNamePattern = new(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private readonly ConcurrentDictionary<string, FleetLane[]> snapshots = new(StringComparer.OrdinalIgnoreCase);

    private sealed record LaneReport(string LaneId, string State, string? Provider, string? Role,
        int? CardId, int? LeaseId, string? Phase, DateTimeOffset? PhaseSince, DateTimeOffset? LastActivityAt, string? Error);

    private static FleetLane[]? ParseLanes(FleetHeartbeatRequest request, DateTimeOffset received)
    {
        if (request.Lanes is not { ValueKind: JsonValueKind.Array } lanes ||
            request.LanesSchema is { } schema && (schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out var version) || version != 1)) return null;

        static bool Invalid(string? value, int max) => value != null &&
            (value.Length > max || value.Any(c => char.IsControl(c) || c is '<' or '>'));
        var result = new Dictionary<string, FleetLane>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in lanes.EnumerateArray().Take(32))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            try
            {
                var report = item.Deserialize<LaneReport>(JsonSerializerOptions.Web);
                if (report == null || report.State is not ("idle" or "working" or "stalled" or "error")
                    || Invalid(report.LaneId, 64) || Invalid(report.Provider, 64) || Invalid(report.Role, 64)
                    || Invalid(report.Error, 500) || report.CardId <= 0 || report.LeaseId <= 0) continue;
                var name = FleetCoordination.NormalizeLaneId(report.LaneId);
                if (report.Phase != null) _ = FleetPhaseEventStore.Label(report.Phase);
                result.TryAdd(name, new(name, report.State, Provider: report.Provider, Source: "worker",
                    CardId: report.CardId, LeaseId: report.LeaseId, Phase: report.Phase, PhaseSince: report.PhaseSince,
                    LastActivityAt: report.LastActivityAt, HeartbeatAt: received, Role: report.Role, Error: report.Error));
            }
            catch (Exception ex) when (ex is JsonException or ValidationException) { /* Ignore only this lane. */ }
        }
        return result.Count == 0 && lanes.GetArrayLength() > 0 ? null : result.Values.ToArray();
    }

    internal IReadOnlyList<FleetLane> WorkerLanes(string machineId, DateTimeOffset now)
    {
        if (!snapshots.TryGetValue(machineId, out var lanes)) return [];
        return lanes.Select(l => now - l.HeartbeatAt > TimeSpan.FromMinutes(2)
            ? l with { State = "offline", Stale = true } : l).ToArray();
    }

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
        var received = clock.GetUtcNow();
        var lanes = ParseLanes(request, received);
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
                row.ReceivedAt = received.UtcDateTime;
                await db.SaveChangesAsync(ct);
                if (lanes != null) snapshots["pc:" + row.MachineName] = lanes;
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
        now - new DateTimeOffset(DateTime.SpecifyKind(heartbeat.ReceivedAt, DateTimeKind.Utc)) < options.HeartbeatOfflineAfter
        && heartbeat.ReceivedAt <= now.UtcDateTime.AddMinutes(5);

    internal async Task<IReadOnlyDictionary<string, FleetWorkerPresence>> ListPresenceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var rows = await ListAsync(ct);
        return rows.ToDictionary(row => "pc:" + row.MachineName,
            row => new FleetWorkerPresence(row, IsFresh(row, now)), StringComparer.OrdinalIgnoreCase);
    }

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
