using System.Data;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup patcher for PC heartbeats and worker-lease columns. Fresh databases get the
/// same tables and columns from <see cref="AppDbContext"/> EnsureCreated; older databases receive
/// them here without dropping or rewriting existing rows.
/// </summary>
public static class FleetWorkerSchema
{
    public static void EnsureSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite())
            return;

        var wasOpen = db.Database.GetDbConnection().State == ConnectionState.Open;
        if (!wasOpen)
            db.Database.OpenConnection();
        try
        {
            var connection = db.Database.GetDbConnection();
            Execute(connection, """
                CREATE TABLE IF NOT EXISTS FleetPcHeartbeats (
                    MachineName TEXT NOT NULL CONSTRAINT PK_FleetPcHeartbeats PRIMARY KEY,
                    CpuPercent REAL NULL,
                    FreeRamGiB REAL NULL,
                    FreeDiskGiB REAL NULL,
                    ClaudeProcesses INTEGER NOT NULL,
                    CodexProcesses INTEGER NOT NULL,
                    WorktreeBranch TEXT NULL,
                    CardId INTEGER NULL,
                    Actor TEXT NULL,
                    RateLimited INTEGER NOT NULL,
                    EngineStatus TEXT NULL,
                    ReceivedAt TEXT NOT NULL,
                    DiskLow INTEGER NOT NULL DEFAULT 0
                )
                """);

            AddColumn(connection, "FleetPcHeartbeats", "SnapshotJson", "TEXT NULL");
            Execute(connection, """
                CREATE TABLE IF NOT EXISTS FleetPcSamples (
                    MachineName TEXT NOT NULL, At TEXT NOT NULL, PollIntervalMs INTEGER NOT NULL,
                    Cpu REAL NOT NULL, Ram REAL NOT NULL, PRIMARY KEY (MachineName, At)
                );
                CREATE INDEX IF NOT EXISTS IX_FleetPcSamples_At ON FleetPcSamples (At);
                CREATE TABLE IF NOT EXISTS FleetMachinePreferences (
                    MachineId TEXT COLLATE NOCASE PRIMARY KEY NOT NULL, Retired INTEGER NOT NULL
                );
                """);
            AddColumn(connection, "FleetPcSamples", "CpuMissing", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(connection, "FleetPcHeartbeats", "DiskLow", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(connection, "Tasks", "LeaseExpiresAt", "TEXT NULL");
            AddColumn(connection, "Tasks", "StallRetryCount", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(connection, "Tasks", "WorkerBlocked", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(connection, "Tasks", "LastWorkerLog", "TEXT NULL");
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    private static void AddColumn(System.Data.Common.DbConnection connection, string table, string column, string definition)
    {
        if (ColumnExists(connection, table, column))
            return;
        Execute(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private static bool ColumnExists(System.Data.Common.DbConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info('{table}')";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void Execute(System.Data.Common.DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
