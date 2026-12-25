using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record StationConfig(string Key, int? ManualSlots = null, int? Recommendation = null,
    DateTimeOffset? CheckedAt = null, string? Alias = null, int Version = 0)
{
    public int? Limit => ManualSlots ?? Recommendation;
}

public sealed record StationPlan(IReadOnlyDictionary<string, StationConfig> Configs,
    IReadOnlyDictionary<int, string> Placements)
{
    public static StationPlan Empty { get; } = new(FrozenDictionary<string, StationConfig>.Empty,
        FrozenDictionary<int, string>.Empty);
    internal IReadOnlyDictionary<int, long> Revisions { get; init; } = FrozenDictionary<int, long>.Empty;
    internal IReadOnlyDictionary<string, int> Occupancy { get; init; } = FrozenDictionary<string, int>.Empty;
    public int Occupied(string key) => Occupancy.TryGetValue(key, out var count) ? count :
        Placements.Values.Count(value => string.Equals(value, key, StringComparison.OrdinalIgnoreCase));
    public long Revision(int ticketId) => Revisions.GetValueOrDefault(ticketId);
}

// Placing a ticket does not claim or launch it. The explicit dispatch transaction
// checks these reservations and limits again when a worker requests admission.
public sealed class StationStore(IDbContextFactory<AppDbContext> factory)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private volatile bool initialized;

    public Task<StationPlan> ReadAsync(int projectId = 51) => AccessAsync(projectId, null);

    public Task<StationPlan> SaveAsync(StationConfig config, int projectId = 51) => AccessAsync(projectId, (tx, plan) =>
    {
        var alias = string.IsNullOrWhiteSpace(config.Alias) ? null : config.Alias.Trim();
        ValidateKey(config.Key);
        if (config.ManualSlots is < 0 or > 32 || config.Recommendation is < 0 or > 32)
            throw new InvalidOperationException("Choose a slot count between 0 and 32.");
        if (alias != null && !Regex.IsMatch(alias, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,62}\z"))
            throw new InvalidOperationException("Enter a GSD computer name of up to 63 characters.");
        var prior = plan.Configs.GetValueOrDefault(config.Key);
        if ((prior?.Version ?? 0) != config.Version)
            throw new InvalidOperationException("The settings changed. Reload this machine before saving.");
        if (alias != null && plan.Configs.Values.Any(c => !Names.Equals(c.Key, config.Key) && Names.Equals(c.Alias, alias)))
            throw new InvalidOperationException("Another machine already uses this GSD computer name.");

        using var cmd = new SqliteCommand("""
            INSERT INTO TeamStationConfigV1 (StationKey, ManualSlots, Recommendation, CheckedAt, Alias, Version)
            VALUES ($key, $manual, $recommendation, $at, $alias, 1)
            ON CONFLICT (StationKey) DO UPDATE SET ManualSlots = excluded.ManualSlots,
                Recommendation = excluded.Recommendation, CheckedAt = excluded.CheckedAt,
                Alias = excluded.Alias, Version = Version + 1
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$key", config.Key);
        cmd.Parameters.AddWithValue("$manual", (object?)config.ManualSlots ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$recommendation", (object?)config.Recommendation ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", (object?)config.CheckedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$alias", (object?)alias ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    public Task<StationPlan> PlaceAsync(int ticketId, string? key, string? expectedKey) =>
        PlaceCoreAsync(ticketId, key, expectedKey, null, 51);

    public Task<StationPlan> PlaceAsync(int ticketId, string? key, string? expectedKey, long expectedRevision, int projectId = 51) =>
        PlaceCoreAsync(ticketId, key, expectedKey, expectedRevision, projectId);

    private Task<StationPlan> PlaceCoreAsync(int ticketId, string? key, string? expectedKey, long? expectedRevision, int projectId) =>
        AccessAsync(projectId, (tx, plan) =>
    {
        using var ticket = new SqliteCommand("""
            SELECT t.Status FROM Tasks t JOIN Features f ON t.FeatureId = f.Id
            WHERE t.Id = $id AND f.ProjectId = $project
            """, tx.Connection, tx);
        ticket.Parameters.AddWithValue("$id", ticketId);
        ticket.Parameters.AddWithValue("$project", projectId);
        if (ticket.ExecuteScalar() is not long status || status == (int)WorkStatus.Done)
            throw new InvalidOperationException("Select an open ticket in this project.");
        var previous = plan.Placements.GetValueOrDefault(ticketId);
        if (!Names.Equals(previous, expectedKey) ||
            (expectedRevision.HasValue && expectedRevision.Value != plan.Revision(ticketId)))
            throw new InvalidOperationException("The ticket placement changed. Reload before moving it.");
        if (Names.Equals(previous, key)) return;

        if (key == null)
        {
            using var release = new SqliteCommand("DELETE FROM TeamStationPlacementV1 WHERE TicketId = $id", tx.Connection, tx);
            release.Parameters.AddWithValue("$id", ticketId);
            release.ExecuteNonQuery();
            return;
        }

        ValidateKey(key);
        if (!plan.Configs.TryGetValue(key, out var config) || config.Limit is not int limit)
            throw new InvalidOperationException("Save a measured or manual limit before placing a ticket.");
        if (!FitsCapacity(tx, plan, config.Key, ticketId, limit))
            throw new InvalidOperationException("There are no open planning slots on this machine.");
        using var place = new SqliteCommand("""
            INSERT INTO TeamStationPlacementV1 (TicketId, StationKey) VALUES ($id, $key)
            ON CONFLICT (TicketId) DO UPDATE SET StationKey = excluded.StationKey
            """, tx.Connection, tx);
        place.Parameters.AddWithValue("$id", ticketId);
        place.Parameters.AddWithValue("$key", config.Key);
        place.ExecuteNonQuery();
    });

    // Shared with dispatch. Both callers hold the SQLite writer lock: neither
    // a new plan nor a dispatch can silently consume the other's last slot.
    // Count the union of placed and held tickets, including expired holds.
    internal static bool FitsCapacity(SqliteTransaction tx, StationPlan plan, string key, int ticketId, int limit)
    {
        var occupied = plan.Placements.Where(pair => Names.Equals(pair.Value, key))
            .Select(pair => pair.Key).ToHashSet();
        occupied.Add(ticketId);
        using var cmd = new SqliteCommand("""
            SELECT t.Id FROM Tasks t
            WHERE length(t.ClaimedBy) = length($prefix) + 64
              AND substr(t.ClaimedBy, 1, length($prefix)) = $prefix COLLATE NOCASE
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$prefix", $"GSD/{key}/");
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) occupied.Add(rows.GetInt32(0));
        return occupied.Count <= limit;
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || !Regex.IsMatch(key, @"\A(?:pc|vm):[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z"))
            throw new InvalidOperationException("Select a Fleet PC or VM.");
    }

    private async Task<StationPlan> AccessAsync(int projectId, Action<SqliteTransaction, StationPlan>? change)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        if (!initialized)
        {
            EnsureSchema(connection);
            initialized = true;
        }

        // BEGIN IMMEDIATE serializes writers before checking versions, prior
        // assignments or available slots, including writers in another process.
        using var tx = connection.BeginTransaction(deferred: change == null);
        if (change != null) change(tx, Read(tx));
        // Never return another board's ticket ids to an interactive session.
        var scoped = Read(tx, projectId);
        tx.Commit();
        return scoped;
    }

    // Read the same committed planning state under the caller's SQLite writer lock.
    // The planning tables are created lazily on first use of the station view.
    internal static StationPlan ReadForDispatch(SqliteTransaction tx)
    {
        using var cmd = new SqliteCommand("""
            SELECT COUNT(*) FROM sqlite_master WHERE type='table'
              AND name IN ('TeamStationConfigV1','TeamStationPlacementV1','TeamStationRevisionV1')
            """, tx.Connection, tx);
        return (long)cmd.ExecuteScalar()! == 0 ? StationPlan.Empty : Read(tx);
    }

    private static StationPlan Read(SqliteTransaction tx, int? projectId = null)
    {
        var configs = new Dictionary<string, StationConfig>(Names);
        var placements = new Dictionary<int, string>();
        var revisions = new Dictionary<int, long>();
        var occupancy = new Dictionary<string, int>(Names);
        using var cmd = new SqliteCommand("""
            SELECT StationKey, ManualSlots, Recommendation, CheckedAt, Alias, Version
            FROM TeamStationConfigV1;
            SELECT p.TicketId, p.StationKey FROM TeamStationPlacementV1 p
            JOIN Tasks t ON t.Id = p.TicketId JOIN Features f ON f.Id = t.FeatureId
            WHERE ($project IS NULL OR f.ProjectId = $project) AND t.Status <> $done;
            SELECT v.TicketId, v.Revision FROM TeamStationRevisionV1 v
            JOIN Tasks t ON t.Id = v.TicketId JOIN Features f ON f.Id = t.FeatureId
            WHERE $project IS NULL OR f.ProjectId = $project;
            SELECT c.StationKey, COUNT(DISTINCT t.Id)
            FROM TeamStationConfigV1 c JOIN Tasks t ON
                (length(t.ClaimedBy) = length(c.StationKey) + 69 AND
                 substr(t.ClaimedBy,1,length(c.StationKey)+5) = 'GSD/' || c.StationKey || '/' COLLATE NOCASE)
                OR (t.Status <> $done AND t.Id IN
                    (SELECT TicketId FROM TeamStationPlacementV1 p WHERE p.StationKey = c.StationKey))
            WHERE $project IS NOT NULL GROUP BY c.StationKey;
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("$project", (object?)projectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$done", (int)WorkStatus.Done);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = r.GetString(0);
            configs.Add(key, new StationConfig(key, r.IsDBNull(1) ? null : r.GetInt32(1),
                r.IsDBNull(2) ? null : r.GetInt32(2),
                r.IsDBNull(3) ? null : DateTimeOffset.ParseExact(r.GetString(3), "O", CultureInfo.InvariantCulture),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5)));
        }
        r.NextResult();
        while (r.Read()) placements.Add(r.GetInt32(0), r.GetString(1));
        r.NextResult();
        while (r.Read()) revisions.Add(r.GetInt32(0), r.GetInt64(1));
        r.NextResult();
        while (r.Read()) occupancy.Add(r.GetString(0), r.GetInt32(1));
        return new StationPlan(configs.ToFrozenDictionary(Names), placements.ToFrozenDictionary())
        {
            Revisions = revisions.ToFrozenDictionary(), Occupancy = occupancy.ToFrozenDictionary(Names)
        };
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        // Completion can come from the board, REST or MCP while the map is
        // closed. Free the slot in the same transaction, even for a quick reopen.
        using var tx = connection.BeginTransaction();
        // Legacy configs were deleted with project 51. Copy both related tables
        // atomically before installing triggers so migration never increments revisions.
        using var probe = new SqliteCommand(
            "SELECT count(*) FROM pragma_foreign_key_list('TeamStationConfigV1') WHERE [table]='Projects'", connection, tx);
        var migrate = (long)probe.ExecuteScalar()! != 0;
        if (migrate)
        {
            using var backup = new SqliteCommand("""
                DROP TRIGGER IF EXISTS TeamStationDoneV1;
                CREATE TEMP TABLE OldConfigs AS SELECT StationKey, ManualSlots, Recommendation, CheckedAt, Alias, Version
                    FROM TeamStationConfigV1;
                CREATE TEMP TABLE OldPlacements AS SELECT TicketId, StationKey FROM TeamStationPlacementV1;
                DROP TABLE TeamStationPlacementV1;
                DROP TABLE TeamStationConfigV1;
                """, connection, tx);
            backup.ExecuteNonQuery();
        }
        const string restore = """
            INSERT INTO TeamStationConfigV1 (StationKey, ManualSlots, Recommendation, CheckedAt, Alias, Version) SELECT * FROM OldConfigs;
            INSERT INTO TeamStationPlacementV1 SELECT * FROM OldPlacements;
            DROP TABLE OldConfigs;
            DROP TABLE OldPlacements;
            """;
        using var cmd = new SqliteCommand($"""
            CREATE TABLE IF NOT EXISTS TeamStationConfigV1 (
                ProjectId INTEGER NOT NULL DEFAULT 51 CHECK (ProjectId = 51),
                StationKey TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                ManualSlots INTEGER CHECK (ManualSlots BETWEEN 0 AND 32),
                Recommendation INTEGER CHECK (Recommendation BETWEEN 0 AND 32),
                CheckedAt TEXT, Alias TEXT COLLATE NOCASE UNIQUE,
                Version INTEGER NOT NULL CHECK (Version >= 1)
            );
            CREATE TABLE IF NOT EXISTS TeamStationPlacementV1 (
                TicketId INTEGER PRIMARY KEY REFERENCES Tasks(Id) ON DELETE CASCADE,
                StationKey TEXT NOT NULL COLLATE NOCASE REFERENCES TeamStationConfigV1(StationKey) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS TeamStationRevisionV1 (
                TicketId INTEGER PRIMARY KEY REFERENCES Tasks(Id) ON DELETE CASCADE,
                Revision INTEGER NOT NULL CHECK (Revision > 0)
            );
            {(migrate ? restore : "")}
            INSERT OR IGNORE INTO TeamStationRevisionV1 (TicketId, Revision)
                SELECT TicketId, 1 FROM TeamStationPlacementV1;
            CREATE TRIGGER IF NOT EXISTS TeamStationReserveV1 AFTER INSERT ON TeamStationPlacementV1
            BEGIN
                INSERT INTO TeamStationRevisionV1 (TicketId, Revision) VALUES (NEW.TicketId, 1)
                    ON CONFLICT(TicketId) DO UPDATE SET Revision = Revision + 1;
            END;
            CREATE TRIGGER IF NOT EXISTS TeamStationMoveV1 AFTER UPDATE OF StationKey ON TeamStationPlacementV1
            WHEN NEW.StationKey <> OLD.StationKey
            BEGIN
                UPDATE TeamStationRevisionV1 SET Revision = Revision + 1 WHERE TicketId = NEW.TicketId;
            END;
            CREATE TRIGGER IF NOT EXISTS TeamStationReleaseV1 AFTER DELETE ON TeamStationPlacementV1
            BEGIN
                UPDATE TeamStationRevisionV1 SET Revision = Revision + 1 WHERE TicketId = OLD.TicketId;
            END;
            CREATE TRIGGER IF NOT EXISTS TeamStationDoneV1 AFTER UPDATE OF Status ON Tasks
            WHEN NEW.Status = {(int)WorkStatus.Done}
            BEGIN
                DELETE FROM TeamStationPlacementV1 WHERE TicketId = NEW.Id;
            END;
            """, connection, tx);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
}
