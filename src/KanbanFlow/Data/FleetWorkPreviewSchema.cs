using System.Data;
using System.Data.Common;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace KanbanFlow.Data;

/// <summary>Additive startup patcher for live Fleet work-preview thumbnails and the dated evidence about their slots.</summary>
public static class FleetWorkPreviewSchema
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
                CREATE TABLE IF NOT EXISTS FleetWorkPreviews (
                    Id INTEGER NOT NULL CONSTRAINT PK_FleetWorkPreviews PRIMARY KEY AUTOINCREMENT,
                    MachineId TEXT COLLATE NOCASE NOT NULL,
                    LaneId TEXT COLLATE NOCASE NOT NULL,
                    TaskId INTEGER NULL,
                    TaskIdSent INTEGER NOT NULL DEFAULT 0,
                    TaskIdAt TEXT NULL,
                    TaskIdCleared INTEGER NOT NULL DEFAULT 0,
                    HolderTaskId INTEGER NULL,
                    HolderAt TEXT NULL,
                    HolderInferred INTEGER NOT NULL DEFAULT 0,
                    StatedTaskId INTEGER NULL,
                    StatedAt TEXT NULL,
                    StatedSince TEXT NULL,
                    StatedProjectId INTEGER NULL,
                    StatedRunKey TEXT NULL,
                    CardSince TEXT NULL,
                    RunProjectId INTEGER NULL,
                    RunKey TEXT NULL,
                    LaneName TEXT NULL,
                    LaneNameSince TEXT NULL,
                    ReportedAt TEXT NULL,
                    EventId INTEGER NULL,
                    Kind TEXT NOT NULL,
                    SummaryText TEXT NULL,
                    TerminalTail TEXT NULL,
                    DiffSummary TEXT NULL,
                    ContentType TEXT NULL,
                    ImageBytes BLOB NULL,
                    CapturedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    WriteCount INTEGER NOT NULL DEFAULT 0,
                    CONSTRAINT FK_FleetWorkPreviews_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE SET NULL
                )
                """);
            Execute(connection, """
                CREATE TABLE IF NOT EXISTS FleetSlotEvents (
                    Id INTEGER NOT NULL CONSTRAINT PK_FleetSlotEvents PRIMARY KEY AUTOINCREMENT,
                    Kind TEXT NOT NULL,
                    MachineId TEXT COLLATE NOCASE NOT NULL,
                    LaneId TEXT COLLATE NOCASE NOT NULL,
                    SlotId TEXT COLLATE NOCASE NULL,
                    MachineInferred INTEGER NOT NULL DEFAULT 0,
                    At TEXT NOT NULL,
                    ReportedAt TEXT NOT NULL,
                    ReceivedAt TEXT NOT NULL,
                    TaskId INTEGER NULL,
                    TaskIdSent INTEGER NOT NULL,
                    HeaderSent INTEGER NOT NULL,
                    HeaderTaskId INTEGER NULL,
                    TextTaskId INTEGER NULL,
                    LaneName TEXT NULL,
                    ProjectId INTEGER NULL,
                    OccupiedSince TEXT NULL,
                    NamedSince TEXT NULL
                )
                """);
            Execute(connection, """
                CREATE INDEX IF NOT EXISTS IX_FleetSlotEvents_MachineId_At
                ON FleetSlotEvents (MachineId, At)
                """);
            foreach (var (name, type) in new[]
                     {
                         ("MachineInferred", "INTEGER NOT NULL DEFAULT 0"), ("ProjectId", "INTEGER NULL"), ("SlotId", "TEXT COLLATE NOCASE NULL"),
                         ("OccupiedSince", "TEXT NULL"), ("NamedSince", "TEXT NULL")
                     })
                AddColumn(connection, "FleetSlotEvents", name, type);
            // Rows from before these columns keep the defaults: nothing says whether or when their card was sent.
            foreach (var (name, type) in new[]
                     {
                         ("TaskIdSent", "INTEGER NOT NULL DEFAULT 0"), ("TaskIdAt", "TEXT NULL"), ("HolderTaskId", "INTEGER NULL"),
                         ("HolderAt", "TEXT NULL"), ("HolderInferred", "INTEGER NOT NULL DEFAULT 0"), ("StatedTaskId", "INTEGER NULL"),
                         ("StatedAt", "TEXT NULL"), ("StatedSince", "TEXT NULL"), ("CardSince", "TEXT NULL"),
                         ("RunProjectId", "INTEGER NULL"), ("RunKey", "TEXT NULL"), ("LaneName", "TEXT NULL"), ("LaneNameSince", "TEXT NULL"),
                         ("StatedProjectId", "INTEGER NULL"), ("StatedRunKey", "TEXT NULL"), ("EventId", "INTEGER NULL"),
                         ("ReportedAt", "TEXT NULL"), ("WriteCount", "INTEGER NOT NULL DEFAULT 0")
                     })
                AddColumn(connection, "FleetWorkPreviews", name, type);
            using (var once = connection.BeginTransaction())
            {
                // An empty card id is a clear, unless the evidence shows that a card was sent then and has been deleted since.
                // Rows from before the column have no other way to say so.
                if (AddColumn(connection, "FleetWorkPreviews", "TaskIdCleared", "INTEGER NOT NULL DEFAULT 0", once))
                    Execute(connection, $"""
                        UPDATE FleetWorkPreviews AS p SET TaskIdCleared = 1
                        WHERE p.TaskId IS NULL AND (p.TaskIdSent = 1 OR p.TaskIdAt IS NOT NULL) AND ({SentThen("v.TaskId")}) IS NULL
                        """, once);
                // An earlier version could stop between adding the column and filling it. Where the evidence itself has the
                // clear it is filled now, however often this runs.
                Execute(connection, $"""
                    UPDATE FleetWorkPreviews AS p SET TaskIdCleared = 1
                    WHERE p.TaskIdCleared = 0 AND p.TaskId IS NULL AND p.HolderTaskId IS NULL
                        AND (p.TaskIdSent = 1 OR p.TaskIdAt IS NOT NULL) AND ({SentThen("v.TaskId IS NULL")}) = 1
                    """, once);
                once.Commit();
            }
            Execute(connection, """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetWorkPreviews_MachineId_LaneId
                ON FleetWorkPreviews (MachineId, LaneId)
                """);
            Execute(connection, """
                CREATE INDEX IF NOT EXISTS IX_FleetWorkPreviews_TaskId
                ON FleetWorkPreviews (TaskId)
                """);
            Settle(db, connection);
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    /// <summary>Reads the newest event that sent a card, or that there is none, at the time that a preview row gives for it.</summary>
    private static string SentThen(string value) => $"""
        SELECT {value} FROM FleetSlotEvents AS v
        WHERE v.Kind = 'preview' AND v.TaskIdSent = 1 AND v.At = coalesce(p.TaskIdAt, p.CapturedAt)
            AND v.MachineId = p.MachineId COLLATE NOCASE AND v.LaneId = p.LaneId COLLATE NOCASE
        ORDER BY v.ReportedAt DESC, v.Id DESC LIMIT 1
        """;

    /// <summary>
    /// Settles every stored preview from its evidence again, so what an earlier version made of it does not stay on a machine
    /// that is quiet. Older databases compared slot ids by case, so there one slot can also have several rows. See
    /// <see cref="FleetSlotLedger.SettleStored"/>.
    /// </summary>
    private static void Settle(AppDbContext db, DbConnection connection)
    {
        using var owned = db.Database.BeginTransaction();
        var transaction = owned.GetDbTransaction();
        // The replay reads the heartbeats, whose own patcher adds this column too.
        AddColumn(connection, "FleetPcHeartbeats", "LaneId", "TEXT NULL", transaction);
        if (Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_FleetWorkPreviews_Slot'", transaction) > 0)
        {
            FleetSlotLedger.SettleStored(db, DateTime.UtcNow);
            owned.Commit();
            return;
        }
        // A capture time later than the arrival came from a clock that ran ahead.
        Execute(connection, "UPDATE FleetWorkPreviews SET TaskIdAt = UpdatedAt WHERE TaskIdAt > UpdatedAt", transaction);
        Execute(connection, """
            UPDATE FleetWorkPreviews SET ReportedAt = CapturedAt, CapturedAt = UpdatedAt WHERE CapturedAt > UpdatedAt
            """, transaction);
        FleetSlotLedger.SettleStored(db, DateTime.UtcNow);
        Execute(connection, """
            CREATE UNIQUE INDEX IX_FleetWorkPreviews_Slot
            ON FleetWorkPreviews (MachineId COLLATE NOCASE, LaneId COLLATE NOCASE)
            """, transaction);
        owned.Commit();
    }

    /// <summary>True when the column was missing.</summary>
    private static bool AddColumn(DbConnection connection, string table, string name, string type, DbTransaction? transaction = null)
    {
        if (Count(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{name}'", transaction) > 0) return false;
        Execute(connection, $"ALTER TABLE {table} ADD COLUMN {name} {type}", transaction);
        return true;
    }

    private static long Count(DbConnection connection, string sql, DbTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Execute(DbConnection connection, string sql, DbTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
