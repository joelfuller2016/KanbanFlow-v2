using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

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
                    HolderTaskId INTEGER NULL,
                    HolderAt TEXT NULL,
                    CardSince TEXT NULL,
                    LaneName TEXT NULL,
                    LaneNameSince TEXT NULL,
                    ReportedAt TEXT NULL,
                    Kind TEXT NOT NULL,
                    SummaryText TEXT NULL,
                    TerminalTail TEXT NULL,
                    DiffSummary TEXT NULL,
                    ContentType TEXT NULL,
                    ImageBytes BLOB NULL,
                    CapturedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    CONSTRAINT FK_FleetWorkPreviews_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE SET NULL
                )
                """);
            // Rows from before these columns keep the defaults: nothing says whether or when their card was sent.
            foreach (var (name, type) in new[]
                     {
                         ("TaskIdSent", "INTEGER NOT NULL DEFAULT 0"), ("TaskIdAt", "TEXT NULL"), ("HolderTaskId", "INTEGER NULL"),
                         ("HolderAt", "TEXT NULL"), ("CardSince", "TEXT NULL"), ("LaneName", "TEXT NULL"), ("LaneNameSince", "TEXT NULL"), ("ReportedAt", "TEXT NULL")
                     })
            {
                if (Count(connection, $"SELECT COUNT(*) FROM pragma_table_info('FleetWorkPreviews') WHERE name = '{name}'") == 0)
                    Execute(connection, $"ALTER TABLE FleetWorkPreviews ADD COLUMN {name} {type}");
            }
            Execute(connection, """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetWorkPreviews_MachineId_LaneId
                ON FleetWorkPreviews (MachineId, LaneId)
                """);
            Execute(connection, """
                CREATE INDEX IF NOT EXISTS IX_FleetWorkPreviews_TaskId
                ON FleetWorkPreviews (TaskId)
                """);
            if (Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_FleetWorkPreviews_Slot'") == 0)
                MakeSlotsUnique(connection);

            Execute(connection, """
                CREATE TABLE IF NOT EXISTS FleetSlotEvents (
                    Id INTEGER NOT NULL CONSTRAINT PK_FleetSlotEvents PRIMARY KEY AUTOINCREMENT,
                    Kind TEXT NOT NULL,
                    MachineId TEXT COLLATE NOCASE NOT NULL,
                    LaneId TEXT COLLATE NOCASE NOT NULL,
                    At TEXT NOT NULL,
                    ReportedAt TEXT NOT NULL,
                    ReceivedAt TEXT NOT NULL,
                    TaskId INTEGER NULL,
                    TaskIdSent INTEGER NOT NULL,
                    HeaderSent INTEGER NOT NULL,
                    HeaderTaskId INTEGER NULL,
                    TextTaskId INTEGER NULL,
                    LaneName TEXT NULL
                )
                """);
            Execute(connection, """
                CREATE INDEX IF NOT EXISTS IX_FleetSlotEvents_MachineId_At
                ON FleetSlotEvents (MachineId, At)
                """);
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    /// <summary>
    /// Older databases compared slot ids by case, so one slot could have several rows. The newest capture is the slot's
    /// output, and its card is the one sent last at or before that capture, whichever row had it.
    /// </summary>
    private static void MakeSlotsUnique(DbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        // A capture time later than the arrival came from a clock that ran ahead.
        Execute(connection, "UPDATE FleetWorkPreviews SET TaskIdAt = UpdatedAt WHERE TaskIdAt > UpdatedAt", transaction);
        Execute(connection, """
            UPDATE FleetWorkPreviews SET ReportedAt = CapturedAt, CapturedAt = UpdatedAt WHERE CapturedAt > UpdatedAt
            """, transaction);
        Execute(connection, """
            CREATE TEMP TABLE FleetSlotKeep AS
            SELECT Id, Slot FROM (
                SELECT Id, lower(MachineId) || '/' || lower(LaneId) AS Slot,
                    row_number() OVER (PARTITION BY lower(MachineId), lower(LaneId) ORDER BY CapturedAt DESC, UpdatedAt DESC, Id DESC) AS Place
                FROM FleetWorkPreviews)
            WHERE Place = 1
            """, transaction);
        // A row without a dated card may have lost it to newer work, so it takes none from an older spelling.
        Execute(connection, """
            UPDATE FleetWorkPreviews AS k SET (TaskId, TaskIdAt) = (
                SELECT o.TaskId, o.TaskIdAt FROM FleetWorkPreviews AS o
                WHERE lower(o.MachineId) = lower(k.MachineId) AND lower(o.LaneId) = lower(k.LaneId)
                    AND o.TaskIdAt IS NOT NULL AND o.TaskIdAt <= k.CapturedAt
                ORDER BY o.TaskIdAt DESC, o.Id = k.Id DESC LIMIT 1)
            WHERE k.Id IN (SELECT Id FROM FleetSlotKeep) AND k.TaskIdSent = 0 AND k.TaskIdAt IS NOT NULL
            """, transaction);
        Execute(connection, "DELETE FROM FleetWorkPreviews WHERE Id NOT IN (SELECT Id FROM FleetSlotKeep)", transaction);
        Execute(connection, "DROP TABLE FleetSlotKeep", transaction);
        Execute(connection, """
            CREATE UNIQUE INDEX IX_FleetWorkPreviews_Slot
            ON FleetWorkPreviews (MachineId COLLATE NOCASE, LaneId COLLATE NOCASE)
            """, transaction);
        transaction.Commit();
    }

    private static long Count(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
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
