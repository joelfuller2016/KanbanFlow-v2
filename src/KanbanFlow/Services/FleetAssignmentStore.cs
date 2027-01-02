using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace KanbanFlow.Services;

public sealed record FleetMachineRecord(
    string MachineId, string DisplayName, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? LastSeenAt,
    IReadOnlyList<FleetCliCapability>? Capabilities = null, IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

public sealed record FleetAssignment(
    int Id, string MachineId, int ProjectId, string? ProjectName, int MaxLanes, int Priority,
    IReadOnlyList<string> Providers, bool Enabled, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

public sealed record FleetAssignmentWrite(
    string MachineId, int ProjectId, int MaxLanes = 1, int Priority = 0,
    IReadOnlyList<string>? Providers = null, bool Enabled = true,
    IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

/// <summary>
/// Many-to-many machine-to-project assignments. Existing station planning tables stay
/// intact; this store is the shared source of truth for KanbanFlow and GSD.
/// </summary>
public sealed class FleetAssignmentStore(IDbContextFactory<AppDbContext> factory)
{
    public const int MaxLaneCap = 32;
    public static readonly IReadOnlyList<string> KnownProviders = ["Claude", "Codex"];
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private volatile bool initialized;
    private string auditActor = "api";

    public Task EnsureReadyAsync(CancellationToken ct = default) => AccessAsync(null, ct);

    public Task<IReadOnlyList<FleetMachineRecord>> ListMachinesAsync(CancellationToken ct = default) =>
        AccessAsync(tx => ReadMachines(tx), ct);

    public Task<IReadOnlyList<FleetAssignment>> ListAsync(int? projectId = null, string? machineId = null,
        CancellationToken ct = default) =>
        AccessAsync(tx => ReadAssignments(tx, projectId, machineId), ct);

    public Task<FleetAssignment?> GetAsync(int id, CancellationToken ct = default) =>
        AccessAsync(tx => ReadAssignments(tx).FirstOrDefault(a => a.Id == id), ct);

    public Task RegisterMachinesAsync(IEnumerable<(string MachineId, string DisplayName)> machines,
        CancellationToken ct = default) =>
        RegisterMachinesAsync(machines.Select(m => (m.MachineId, m.DisplayName, (DateTimeOffset?)null)), ct);

    public Task RegisterMachinesAsync(
        IEnumerable<(string MachineId, string DisplayName, DateTimeOffset? ObservedAt)> machines,
        CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            foreach (var (machineId, displayName, observedAt) in machines)
            {
                if (!TryNormalizeMachineId(machineId, out var key)) continue;
                UpsertMachine(tx, key, displayName, observedAt);
            }
            return true;
        }, ct);

    public Task<FleetMachineRecord> HeartbeatAsync(FleetMachineHeartbeatWrite write, CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var machineId = NormalizeMachineId(write.MachineId);
            var displayName = string.IsNullOrWhiteSpace(write.DisplayName) ? DisplayName(machineId) : write.DisplayName.Trim();
            UpsertMachine(tx, machineId, displayName, DateTimeOffset.UtcNow);
            if (write.Capabilities != null || write.Roles != null || write.PreferredCli != null)
                SaveMachineRouting(tx, machineId, write.Capabilities, write.Roles, write.PreferredCli);
            return ReadMachines(tx).Single(m => Names.Equals(m.MachineId, machineId));
        }, ct);

    public Task<FleetMachineRecord?> GetMachineAsync(string machineId, CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            if (!TryNormalizeMachineId(machineId, out var key))
                throw new ValidationException("Select a Fleet PC or VM.");
            return ReadMachines(tx).FirstOrDefault(m => Names.Equals(m.MachineId, key));
        }, ct);

    public Task<FleetAssignment> UpsertAsync(FleetAssignmentWrite write, CancellationToken ct = default) =>
        AccessAsync(tx => Upsert(tx, write), ct);

    public Task<IReadOnlyList<FleetAssignment>> UpsertManyAsync(IReadOnlyList<FleetAssignmentWrite> writes,
        CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var normalized = writes.Select(NormalizeWrite).ToArray();
            EnsureUniquePairs(normalized);
            var saved = new List<FleetAssignment>(normalized.Length);
            foreach (var write in normalized) saved.Add(Upsert(tx, write));
            return (IReadOnlyList<FleetAssignment>)saved;
        }, ct);

    public Task<FleetAssignment> UpdateAsync(int id, FleetAssignmentWrite write, CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var existing = ReadAssignments(tx).FirstOrDefault(a => a.Id == id)
                ?? throw new KeyNotFoundException($"Assignment {id} was not found.");
            if (!string.IsNullOrWhiteSpace(write.MachineId) &&
                !Names.Equals(existing.MachineId, NormalizeMachineId(write.MachineId)))
                throw new ValidationException("An assignment cannot move to a different machine.");
            if (write.ProjectId > 0 && write.ProjectId != existing.ProjectId)
                throw new ValidationException("An assignment cannot move to a different project.");
            return Upsert(tx, write with { MachineId = existing.MachineId, ProjectId = existing.ProjectId });
        }, ct);

    public Task DeleteAsync(int id, CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var existing = ReadAssignments(tx).FirstOrDefault(a => a.Id == id)
                ?? throw new KeyNotFoundException($"Assignment {id} was not found.");
            using var cmd = new SqliteCommand("DELETE FROM FleetMachineProjectAssignmentV1 WHERE Id = $id", tx.Connection, tx);
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0)
                throw new KeyNotFoundException($"Assignment {id} was not found.");
            WriteAudit(tx, existing, null);
            return true;
        }, ct);

    public Task<IReadOnlyList<FleetAssignment>> ReplaceAllAsync(IReadOnlyList<FleetAssignmentWrite> writes,
        CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var normalized = writes.Select(NormalizeWrite).ToArray();
            EnsureUniquePairs(normalized);
            var before = ReadAssignments(tx);
            using (var clear = new SqliteCommand("DELETE FROM FleetMachineProjectAssignmentV1", tx.Connection, tx))
                clear.ExecuteNonQuery();
            foreach (var write in normalized) Upsert(tx, write, audit: false);
            var after = ReadAssignments(tx);
            AuditDiff(tx, before, after);
            return after;
        }, ct);

    public Task<IReadOnlyList<FleetAssignment>> ReplaceMachineAsync(string machineId,
        IReadOnlyList<FleetAssignmentWrite> writes, CancellationToken ct = default) =>
        AccessAsync(tx =>
        {
            var key = NormalizeMachineId(machineId);
            var normalized = writes.Select(w => NormalizeWrite(w with { MachineId = key })).ToArray();
            if (normalized.Any(w => !Names.Equals(w.MachineId, key)))
                throw new ValidationException("Every assignment in this request must use the same machine.");
            EnsureUniquePairs(normalized);
            var before = ReadAssignments(tx, machineId: key);
            UpsertMachine(tx, key, DisplayName(key));
            using (var clear = new SqliteCommand(
                "DELETE FROM FleetMachineProjectAssignmentV1 WHERE MachineId = $id", tx.Connection, tx))
            {
                clear.Parameters.AddWithValue("$id", key);
                clear.ExecuteNonQuery();
            }
            foreach (var write in normalized) Upsert(tx, write, audit: false);
            var after = ReadAssignments(tx, machineId: key);
            AuditDiff(tx, before, after);
            return after;
        }, ct);

    public static string NormalizeMachineId(string machineId)
    {
        if (!TryNormalizeMachineId(machineId, out var key))
            throw new ValidationException("Select a Fleet PC or VM.");
        return key;
    }

    public static bool TryNormalizeMachineId(string? machineId, out string key)
    {
        key = "";
        if (string.IsNullOrWhiteSpace(machineId)) return false;
        var trimmed = machineId.Trim();
        if (!Regex.IsMatch(trimmed, @"\A(?:pc|vm):[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", RegexOptions.IgnoreCase))
            return false;
        var prefix = trimmed.StartsWith("vm:", StringComparison.OrdinalIgnoreCase) ? "vm:" : "pc:";
        key = prefix + trimmed[3..];
        return true;
    }

    public static IReadOnlyList<string> NormalizeProviders(IReadOnlyList<string>? providers)
    {
        if (providers == null) return KnownProviders;
        if (providers.Count == 0)
            throw new ValidationException("Choose at least one provider.");
        var result = new List<string>();
        foreach (var raw in providers)
        {
            var match = KnownProviders.FirstOrDefault(p => p.Equals(raw?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw new ValidationException("Providers must be Claude, Codex, or both.");
            if (!result.Contains(match, StringComparer.Ordinal)) result.Add(match);
        }
        if (result.Count == 0)
            throw new ValidationException("Choose at least one provider.");
        return result;
    }

    private static FleetAssignmentWrite NormalizeWrite(FleetAssignmentWrite write)
    {
        var machineId = NormalizeMachineId(write.MachineId);
        if (write.ProjectId <= 0)
            throw new ValidationException("Choose a valid project.");
        if (write.MaxLanes is < 0 or > MaxLaneCap)
            throw new ValidationException($"Choose a lane cap between 0 and {MaxLaneCap}.");
        return write with
        {
            MachineId = machineId,
            Providers = NormalizeProviders(write.Providers),
            Roles = write.Roles == null ? null : FleetRouting.NormalizeRoles(write.Roles),
            PreferredCli = write.PreferredCli == null ? null : FleetRouting.OptionalCli(write.PreferredCli) ?? ""
        };
    }

    private static void EnsureUniquePairs(IReadOnlyList<FleetAssignmentWrite> writes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var write in writes)
        {
            if (!seen.Add($"{write.MachineId}\n{write.ProjectId}"))
                throw new ValidationException("Each machine can be assigned to a project only once.");
        }
    }

    private FleetAssignment Upsert(SqliteTransaction tx, FleetAssignmentWrite write, bool audit = true)
    {
        var normalized = NormalizeWrite(write);
        EnsureProjectExists(tx, normalized.ProjectId);
        var before = ReadAssignments(tx, normalized.ProjectId, normalized.MachineId).FirstOrDefault();
        UpsertMachine(tx, normalized.MachineId, DisplayName(normalized.MachineId));
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var roles = normalized.Roles ?? before?.Roles ?? FleetRouting.NormalizeRoles(null);
        var preferredCli = normalized.PreferredCli switch
        {
            null => before?.PreferredCli,
            "" => null,
            var value => value
        };
        using var cmd = new SqliteCommand("""
            INSERT INTO FleetMachineProjectAssignmentV1
                (MachineId, ProjectId, MaxLanes, Priority, Providers, Enabled, Roles, PreferredCli, CreatedAt, UpdatedAt)
            VALUES ($machine, $project, $lanes, $priority, $providers, $enabled, $roles, $cli, $now, $now)
            ON CONFLICT (MachineId, ProjectId) DO UPDATE SET
                MaxLanes = excluded.MaxLanes,
                Priority = excluded.Priority,
                Providers = excluded.Providers,
                Enabled = excluded.Enabled,
                Roles = excluded.Roles,
                PreferredCli = excluded.PreferredCli,
                UpdatedAt = excluded.UpdatedAt
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$machine", normalized.MachineId);
        cmd.Parameters.AddWithValue("$project", normalized.ProjectId);
        cmd.Parameters.AddWithValue("$lanes", normalized.MaxLanes);
        cmd.Parameters.AddWithValue("$priority", normalized.Priority);
        cmd.Parameters.AddWithValue("$providers", JsonSerializer.Serialize(normalized.Providers, Json));
        cmd.Parameters.AddWithValue("$enabled", normalized.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$roles", FleetRouting.SerializeList(roles));
        cmd.Parameters.AddWithValue("$cli", (object?)preferredCli ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
        var saved = ReadAssignments(tx, normalized.ProjectId, normalized.MachineId).Single();
        if (audit) WriteAudit(tx, before, saved);
        return saved;
    }

    private static void EnsureProjectExists(SqliteTransaction tx, int projectId)
    {
        using var cmd = new SqliteCommand("SELECT 1 FROM Projects WHERE Id = $id", tx.Connection, tx);
        cmd.Parameters.AddWithValue("$id", projectId);
        if (cmd.ExecuteScalar() is null)
            throw new ValidationException($"Project {projectId} was not found.");
    }

    private static void UpsertMachine(SqliteTransaction tx, string machineId, string displayName,
        DateTimeOffset? observedAt = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var seen = observedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        using var cmd = new SqliteCommand("""
            INSERT INTO FleetMachineV1 (MachineId, DisplayName, LastSeenAt, CreatedAt, UpdatedAt)
            VALUES ($id, $name, $seen, $now, $now)
            ON CONFLICT (MachineId) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                LastSeenAt = CASE
                    WHEN excluded.LastSeenAt IS NULL THEN FleetMachineV1.LastSeenAt
                    WHEN FleetMachineV1.LastSeenAt IS NULL THEN excluded.LastSeenAt
                    WHEN excluded.LastSeenAt > FleetMachineV1.LastSeenAt THEN excluded.LastSeenAt
                    ELSE FleetMachineV1.LastSeenAt
                END,
                UpdatedAt = excluded.UpdatedAt
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$id", machineId);
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(displayName) ? DisplayName(machineId) : displayName.Trim());
        cmd.Parameters.AddWithValue("$seen", (object?)seen ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    private static string DisplayName(string machineId) =>
        machineId.Length > 3 ? machineId[3..] : machineId;

    // Card reads can already be inside an owner action transaction. Reuse it and
    // avoid registering machines or running schema/backfill writes on this path.
    internal static async Task<FleetLiveSnapshot> ReadWorkersAsync(AppDbContext db, FleetInventory inventory,
        IReadOnlyDictionary<string, FleetWorkerPresence> workers, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var current = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
            using var read = current == null
                ? ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true) : null;
            var tx = current ?? read!;
            return FleetLiveService.Build(inventory, ReadMachines(tx), ReadAssignments(tx), [], workers: workers);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static IReadOnlyList<FleetMachineRecord> ReadMachines(SqliteTransaction tx)
    {
        var rows = new List<FleetMachineRecord>();
        using var cmd = new SqliteCommand("""
            SELECT MachineId, DisplayName, CreatedAt, UpdatedAt, LastSeenAt, CapabilitiesJson, RolesJson, PreferredCli
            FROM FleetMachineV1 ORDER BY DisplayName COLLATE NOCASE, MachineId
            """, tx.Connection, tx);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new(reader.GetString(0), reader.GetString(1), Stamp(reader.GetString(2)),
                Stamp(reader.GetString(3)), reader.IsDBNull(4) ? null : Stamp(reader.GetString(4)),
                FleetRouting.ParseCapabilities(reader.IsDBNull(5) ? null : reader.GetString(5)),
                FleetRouting.ParseRoles(reader.IsDBNull(6) ? null : reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return rows;
    }

    private static IReadOnlyList<FleetAssignment> ReadAssignments(SqliteTransaction tx, int? projectId = null,
        string? machineId = null)
    {
        var rows = new List<FleetAssignment>();
        using var cmd = new SqliteCommand("""
            SELECT a.Id, a.MachineId, a.ProjectId, p.Name, a.MaxLanes, a.Priority, a.Providers, a.Enabled,
                   a.CreatedAt, a.UpdatedAt, a.Roles, a.PreferredCli
            FROM FleetMachineProjectAssignmentV1 a
            LEFT JOIN Projects p ON p.Id = a.ProjectId
            WHERE ($project IS NULL OR a.ProjectId = $project)
              AND ($machine IS NULL OR a.MachineId = $machine)
            ORDER BY a.MachineId COLLATE NOCASE, a.Priority DESC, a.ProjectId
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$project", (object?)projectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$machine", string.IsNullOrWhiteSpace(machineId) ? DBNull.Value : NormalizeMachineId(machineId));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5),
                ParseProviders(reader.GetString(6)), reader.GetInt32(7) != 0,
                Stamp(reader.GetString(8)), Stamp(reader.GetString(9)),
                FleetRouting.ParseRoles(reader.IsDBNull(10) ? null : reader.GetString(10)),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        return rows;
    }

    private static IReadOnlyList<string> ParseProviders(string json)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(json, Json);
            return NormalizeProviders(parsed);
        }
        catch (Exception ex) when (ex is JsonException or ValidationException)
        {
            return KnownProviders;
        }
    }

    private static DateTimeOffset Stamp(string value) =>
        DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture);

    private void AuditDiff(SqliteTransaction tx, IReadOnlyList<FleetAssignment> before,
        IReadOnlyList<FleetAssignment> after)
    {
        var previous = before.ToDictionary(PairKey, StringComparer.OrdinalIgnoreCase);
        var next = after.ToDictionary(PairKey, StringComparer.OrdinalIgnoreCase);
        foreach (var old in before)
        {
            if (!next.ContainsKey(PairKey(old))) WriteAudit(tx, old, null);
        }
        foreach (var saved in after)
        {
            previous.TryGetValue(PairKey(saved), out var old);
            WriteAudit(tx, old, saved);
        }
    }

    private void WriteAudit(SqliteTransaction tx, FleetAssignment? before, FleetAssignment? after)
    {
        if (before == null && after == null) return;
        if (before != null && after != null && SameAssignment(before, after)) return;
        if (!HasActivityEvents(tx)) return;
        var current = after ?? before!;
        var eventType = before == null ? "FleetAssignmentCreated"
            : after == null ? "FleetAssignmentDeleted" : "FleetAssignmentUpdated";
        var action = before == null ? "created" : after == null ? "deleted" : "updated";
        var hasEntityKey = HasActivityColumn(tx, "EntityKey");
        using var cmd = new SqliteCommand(hasEntityKey
            ? """
            INSERT INTO ActivityEvents
                (ProjectId, EntityType, EntityId, EntityKey, Actor, EventType, BeforeJson, AfterJson, Message, CreatedAt)
            VALUES ($project, 'FleetAssignment', $id, $key, $actor, $event, $before, $after, $message, $now)
            """
            : """
            INSERT INTO ActivityEvents
                (ProjectId, EntityType, EntityId, Actor, EventType, BeforeJson, AfterJson, Message, CreatedAt)
            VALUES ($project, 'FleetAssignment', $id, $actor, $event, $before, $after, $message, $now)
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$project", current.ProjectId);
        cmd.Parameters.AddWithValue("$id", current.Id);
        if (hasEntityKey)
            cmd.Parameters.AddWithValue("$key", $"{current.MachineId}:{current.ProjectId}");
        cmd.Parameters.AddWithValue("$actor", auditActor);
        cmd.Parameters.AddWithValue("$event", eventType);
        cmd.Parameters.AddWithValue("$before", before == null ? DBNull.Value : JsonSerializer.Serialize(Snapshot(before), Json));
        cmd.Parameters.AddWithValue("$after", after == null ? DBNull.Value : JsonSerializer.Serialize(Snapshot(after), Json));
        cmd.Parameters.AddWithValue("$message",
            $"Fleet assignment {current.MachineId} → project {current.ProjectId} {action}");
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    private static bool HasActivityEvents(SqliteTransaction tx)
    {
        using var cmd = new SqliteCommand(
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'ActivityEvents' LIMIT 1",
            tx.Connection, tx);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool HasActivityColumn(SqliteTransaction tx, string name)
    {
        using var cmd = new SqliteCommand("PRAGMA table_info('ActivityEvents')", tx.Connection, tx);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool SameAssignment(FleetAssignment left, FleetAssignment right) =>
        left.MaxLanes == right.MaxLanes && left.Priority == right.Priority && left.Enabled == right.Enabled
        && left.Providers.SequenceEqual(right.Providers, StringComparer.Ordinal)
        && (left.Roles ?? []).SequenceEqual(right.Roles ?? [], StringComparer.Ordinal)
        && string.Equals(left.PreferredCli, right.PreferredCli, StringComparison.Ordinal);

    private static string PairKey(FleetAssignment assignment) =>
        $"{assignment.MachineId}\n{assignment.ProjectId}";

    private static object Snapshot(FleetAssignment assignment) => new
    {
        assignment.Id,
        assignment.MachineId,
        assignment.ProjectId,
        assignment.MaxLanes,
        assignment.Priority,
        assignment.Providers,
        assignment.Enabled,
        assignment.Roles,
        assignment.PreferredCli
    };

    private void SaveMachineRouting(SqliteTransaction tx, string machineId,
        IReadOnlyList<FleetCliCapabilityWrite>? capabilities, IReadOnlyList<string>? roles, string? preferredCli)
    {
        var current = ReadMachines(tx).First(m => Names.Equals(m.MachineId, machineId));
        var nextCapabilities = capabilities == null
            ? current.Capabilities ?? []
            : FleetRouting.NormalizeCapabilities(capabilities);
        var nextRoles = roles == null ? current.Roles ?? FleetRouting.NormalizeRoles(null) : FleetRouting.NormalizeRoles(roles);
        var nextCli = preferredCli == null ? current.PreferredCli : FleetRouting.OptionalCli(preferredCli);
        if (SameMachineRouting(current, nextCapabilities, nextRoles, nextCli)) return;

        using var cmd = new SqliteCommand("""
            UPDATE FleetMachineV1
            SET CapabilitiesJson = $caps, RolesJson = $roles, PreferredCli = $cli, UpdatedAt = $now
            WHERE MachineId = $id
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$id", machineId);
        cmd.Parameters.AddWithValue("$caps", nextCapabilities.Count == 0 ? DBNull.Value : FleetRouting.SerializeCapabilities(nextCapabilities));
        cmd.Parameters.AddWithValue("$roles", FleetRouting.SerializeList(nextRoles));
        cmd.Parameters.AddWithValue("$cli", (object?)nextCli ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
        WriteMachineRoutingAudit(tx, current, nextCapabilities, nextRoles, nextCli);
    }

    private static bool SameMachineRouting(FleetMachineRecord current,
        IReadOnlyList<FleetCliCapability> capabilities, IReadOnlyList<string> roles, string? preferredCli) =>
        (current.Capabilities ?? []).SequenceEqual(capabilities)
        && (current.Roles ?? []).SequenceEqual(roles, StringComparer.Ordinal)
        && string.Equals(current.PreferredCli, preferredCli, StringComparison.Ordinal);

    private void WriteMachineRoutingAudit(SqliteTransaction tx, FleetMachineRecord before,
        IReadOnlyList<FleetCliCapability> capabilities, IReadOnlyList<string> roles, string? preferredCli)
    {
        if (!HasActivityEvents(tx)) return;
        var hasEntityKey = HasActivityColumn(tx, "EntityKey");
        using var cmd = new SqliteCommand(hasEntityKey
            ? """
            INSERT INTO ActivityEvents
                (ProjectId, EntityType, EntityId, EntityKey, Actor, EventType, BeforeJson, AfterJson, Message, CreatedAt)
            VALUES (0, 'FleetMachine', 0, $key, $actor, 'FleetMachineRoutingUpdated', $before, $after, $message, $now)
            """
            : """
            INSERT INTO ActivityEvents
                (ProjectId, EntityType, EntityId, Actor, EventType, BeforeJson, AfterJson, Message, CreatedAt)
            VALUES (0, 'FleetMachine', 0, $actor, 'FleetMachineRoutingUpdated', $before, $after, $message, $now)
            """, tx.Connection, tx);
        if (hasEntityKey)
            cmd.Parameters.AddWithValue("$key", before.MachineId);
        cmd.Parameters.AddWithValue("$actor", auditActor);
        cmd.Parameters.AddWithValue("$before", JsonSerializer.Serialize(MachineRoutingSnapshot(before.MachineId,
            before.Capabilities ?? [], before.Roles ?? [], before.PreferredCli), Json));
        cmd.Parameters.AddWithValue("$after", JsonSerializer.Serialize(MachineRoutingSnapshot(before.MachineId,
            capabilities, roles, preferredCli), Json));
        cmd.Parameters.AddWithValue("$message", $"Fleet machine {before.MachineId} routing updated");
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    private static object MachineRoutingSnapshot(string machineId,
        IReadOnlyList<FleetCliCapability> capabilities, IReadOnlyList<string> roles, string? preferredCli) => new
    {
        machineId,
        capabilities,
        roles,
        preferredCli
    };

    private Task<T> AccessAsync<T>(Func<SqliteTransaction, T>? work, CancellationToken ct) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => AccessOnceAsync(work, ct), ct);

    private async Task<T> AccessOnceAsync<T>(Func<SqliteTransaction, T>? work, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        auditActor = string.IsNullOrWhiteSpace(db.DefaultAuditActor) ? "api" : db.DefaultAuditActor;
        await db.Database.OpenConnectionAsync(ct);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        SqliteConcurrency.Apply(connection);
        if (!initialized)
        {
            EnsureSchema(connection);
            initialized = true;
        }
        else
        {
            RetryBackfill(connection);
        }
        using var tx = connection.BeginTransaction(deferred: work == null);
        if (work == null)
        {
            tx.Commit();
            return default!;
        }
        var result = work(tx);
        tx.Commit();
        return result;
    }

    private Task AccessAsync(Func<SqliteTransaction, bool>? work, CancellationToken ct) =>
        AccessAsync<bool>(work, ct);

    internal static void EnsureSchema(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using (var create = new SqliteCommand("""
            CREATE TABLE IF NOT EXISTS FleetMachineV1 (
                MachineId TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                DisplayName TEXT NOT NULL,
                LastSeenAt TEXT,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS FleetMachineProjectAssignmentV1 (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                MachineId TEXT NOT NULL COLLATE NOCASE REFERENCES FleetMachineV1(MachineId) ON DELETE CASCADE,
                ProjectId INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE CASCADE,
                MaxLanes INTEGER NOT NULL CHECK (MaxLanes BETWEEN 0 AND 32),
                Priority INTEGER NOT NULL DEFAULT 0,
                Providers TEXT NOT NULL,
                Enabled INTEGER NOT NULL CHECK (Enabled IN (0, 1)),
                Roles TEXT,
                PreferredCli TEXT,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                UNIQUE (MachineId, ProjectId)
            );
            CREATE INDEX IF NOT EXISTS IX_FleetAssignment_Project
                ON FleetMachineProjectAssignmentV1 (ProjectId, Enabled, Priority);
            CREATE TABLE IF NOT EXISTS FleetAssignmentMetaV1 (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, connection, tx))
        {
            create.ExecuteNonQuery();
        }
        AddColumnIfMissing(connection, tx, "FleetMachineV1", "CapabilitiesJson", "TEXT");
        AddColumnIfMissing(connection, tx, "FleetMachineV1", "RolesJson", "TEXT");
        AddColumnIfMissing(connection, tx, "FleetMachineV1", "PreferredCli", "TEXT");
        AddColumnIfMissing(connection, tx, "FleetMachineProjectAssignmentV1", "Roles", "TEXT");
        AddColumnIfMissing(connection, tx, "FleetMachineProjectAssignmentV1", "PreferredCli", "TEXT");
        BackfillProject51(connection, tx);
        tx.Commit();
    }

    private static void RetryBackfill(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        BackfillProject51(connection, tx);
        tx.Commit();
    }

    // Existing station configs were locked to project 51. Copy those machines into the
    // many-to-many registry once so Project 51 keeps working after the upgrade.
    private static void BackfillProject51(SqliteConnection connection, SqliteTransaction tx)
    {
        using var done = new SqliteCommand(
            "SELECT Value FROM FleetAssignmentMetaV1 WHERE Key = 'project51Backfill'", connection, tx);
        if (done.ExecuteScalar() is string) return;

        using var stations = new SqliteCommand("""
            SELECT count(*) FROM sqlite_master WHERE type='table' AND name='TeamStationConfigV1'
            """, connection, tx);
        if ((long)stations.ExecuteScalar()! == 0) return;

        using var project = new SqliteCommand("SELECT 1 FROM Projects WHERE Id = 51", connection, tx);
        var hasProject51 = project.ExecuteScalar() is not null;
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        using var read = new SqliteCommand("""
            SELECT StationKey, ManualSlots, Recommendation FROM TeamStationConfigV1
            """, connection, tx);
        using var reader = read.ExecuteReader();
        var configs = new List<(string Key, int Lanes)>();
        while (reader.Read())
        {
            var lanes = !reader.IsDBNull(1) ? reader.GetInt32(1)
                : !reader.IsDBNull(2) ? reader.GetInt32(2) : 1;
            configs.Add((reader.GetString(0), Math.Clamp(lanes, 0, MaxLaneCap)));
        }
        reader.Close();

        foreach (var (key, lanes) in configs)
        {
            if (!TryNormalizeMachineId(key, out var machineId)) continue;
            using var machine = new SqliteCommand("""
                INSERT INTO FleetMachineV1 (MachineId, DisplayName, LastSeenAt, CreatedAt, UpdatedAt)
                VALUES ($id, $name, NULL, $now, $now)
                ON CONFLICT (MachineId) DO NOTHING
                """, connection, tx);
            machine.Parameters.AddWithValue("$id", machineId);
            machine.Parameters.AddWithValue("$name", DisplayName(machineId));
            machine.Parameters.AddWithValue("$now", now);
            machine.ExecuteNonQuery();
            if (!hasProject51) continue;
            using var assign = new SqliteCommand("""
                INSERT INTO FleetMachineProjectAssignmentV1
                    (MachineId, ProjectId, MaxLanes, Priority, Providers, Enabled, CreatedAt, UpdatedAt)
                VALUES ($id, 51, $lanes, 0, $providers, 1, $now, $now)
                ON CONFLICT (MachineId, ProjectId) DO NOTHING
                """, connection, tx);
            assign.Parameters.AddWithValue("$id", machineId);
            assign.Parameters.AddWithValue("$lanes", lanes);
            assign.Parameters.AddWithValue("$providers", JsonSerializer.Serialize(KnownProviders, Json));
            assign.Parameters.AddWithValue("$now", now);
            assign.ExecuteNonQuery();
        }

        if (!hasProject51 && configs.Count > 0) return;

        using var mark = new SqliteCommand("""
            INSERT INTO FleetAssignmentMetaV1 (Key, Value) VALUES ('project51Backfill', $at)
            ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value
            """, connection, tx);
        mark.Parameters.AddWithValue("$at", now);
        mark.ExecuteNonQuery();
    }

    private static void AddColumnIfMissing(SqliteConnection connection, SqliteTransaction tx, string table, string column, string definition)
    {
        using var probe = new SqliteCommand($"PRAGMA table_info('{table}')", connection, tx);
        using var reader = probe.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        reader.Close();
        using var alter = new SqliteCommand($"ALTER TABLE {table} ADD COLUMN {column} {definition}", connection, tx);
        alter.ExecuteNonQuery();
    }
}
