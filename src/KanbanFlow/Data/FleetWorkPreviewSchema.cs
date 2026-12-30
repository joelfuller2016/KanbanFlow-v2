using System.Data;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>Additive startup patcher for live Fleet work-preview thumbnails.</summary>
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
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS FleetWorkPreviews (
                    Id INTEGER NOT NULL CONSTRAINT PK_FleetWorkPreviews PRIMARY KEY AUTOINCREMENT,
                    MachineId TEXT NOT NULL,
                    LaneId TEXT NOT NULL,
                    TaskId INTEGER NULL,
                    TaskIdSent INTEGER NOT NULL DEFAULT 0,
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
                """;
            command.ExecuteNonQuery();
            // Rows from before this column keep 0: nothing says whether their card was sent or kept.
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('FleetWorkPreviews') WHERE name = 'TaskIdSent'";
            if (Convert.ToInt64(command.ExecuteScalar()) == 0)
            {
                command.CommandText = "ALTER TABLE FleetWorkPreviews ADD COLUMN TaskIdSent INTEGER NOT NULL DEFAULT 0";
                command.ExecuteNonQuery();
            }
            command.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetWorkPreviews_MachineId_LaneId
                ON FleetWorkPreviews (MachineId, LaneId)
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_FleetWorkPreviews_TaskId
                ON FleetWorkPreviews (TaskId)
                """;
            command.ExecuteNonQuery();
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }
}
