using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup patcher for Fleet card briefs, pipeline state, handoff packets,
/// cleanup instructions, and the heartbeat disk-low flag.
/// </summary>
public static class FleetHandoffPipelineSchema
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
            EnsureSchema(db.Database.GetDbConnection());
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    public static void EnsureSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetCardBriefs (
                TaskId INTEGER NOT NULL CONSTRAINT PK_FleetCardBriefs PRIMARY KEY,
                Goal TEXT NOT NULL,
                FilesToTouch TEXT NOT NULL,
                TestPlan TEXT NOT NULL,
                DoneWhen TEXT NOT NULL,
                UpdatedBy TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT FK_FleetCardBriefs_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetCardPipelines (
                TaskId INTEGER NOT NULL CONSTRAINT PK_FleetCardPipelines PRIMARY KEY,
                ProjectId INTEGER NOT NULL,
                Stage TEXT NOT NULL DEFAULT 'build',
                PreferredMachineId TEXT NULL,
                WorktreePath TEXT NULL,
                Branch TEXT NULL,
                LastHandoffId INTEGER NULL,
                ReviewRecorded INTEGER NOT NULL DEFAULT 0,
                ReviewVerdict TEXT NULL,
                ReviewNotes TEXT NULL,
                Reviewer TEXT NULL,
                QaEnvironment TEXT NULL,
                QaPassed INTEGER NULL,
                QaFindings TEXT NULL,
                DeployApproved INTEGER NOT NULL DEFAULT 0,
                DeployApprovedBy TEXT NULL,
                DeployApprovedAt TEXT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT FK_FleetCardPipelines_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE,
                CONSTRAINT FK_FleetCardPipelines_Projects_ProjectId FOREIGN KEY (ProjectId) REFERENCES Projects (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetCleanupItems (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetCleanupItems PRIMARY KEY AUTOINCREMENT,
                MachineId TEXT NOT NULL,
                TaskId INTEGER NOT NULL,
                WorktreePath TEXT NULL,
                Branch TEXT NULL,
                CreatedAt TEXT NOT NULL,
                ConsumedAt TEXT NULL,
                CONSTRAINT FK_FleetCleanupItems_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, """
            CREATE INDEX IF NOT EXISTS IX_FleetCleanupItems_MachineId_ConsumedAt
            ON FleetCleanupItems (MachineId, ConsumedAt, Id)
            """);

        AddColumn(connection, "FleetCardPipelines", "GitHubPrUrl", "TEXT NULL");
        AddColumn(connection, "FleetCardPipelines", "GitHubPrState", "TEXT NULL");
        AddColumn(connection, "FleetCardPipelines", "GitHubHeadSha", "TEXT NULL");
        AddColumn(connection, "FleetCardPipelines", "GitHubReview", "TEXT NULL");
        AddColumn(connection, "FleetCardPipelines", "GitHubReviewId", "INTEGER NULL");
        AddColumn(connection, "FleetCardPipelines", "GitHubChecks", "TEXT NULL");
        AddColumn(connection, "FleetCardPipelines", "MergeSha", "TEXT NULL");

        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetDeployments (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetDeployments PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL REFERENCES Tasks (Id) ON DELETE CASCADE,
                Environment TEXT NOT NULL, BuildId TEXT NOT NULL, Sha TEXT NOT NULL, Url TEXT NOT NULL,
                Status TEXT NOT NULL, ReceivedAt TEXT NOT NULL, ComparedMergeSha TEXT NULL, ContainsMerge INTEGER NOT NULL
            )
            """);
        Execute(connection, """
            CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetDeployments_TaskId_Environment_BuildId
            ON FleetDeployments (TaskId, Environment, BuildId)
            """);

        if (TableExists(connection, "FleetTaskHandoffs"))
        {
            AddColumn(connection, "FleetTaskHandoffs", "WorktreePath", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "TestsRun", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "WhatsLeft", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "Risks", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "HowToVerify", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "DriveNotesUrl", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "Stage", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "Outcome", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "Environment", "TEXT NULL");
            AddColumn(connection, "FleetTaskHandoffs", "Packet", "INTEGER NOT NULL DEFAULT 0");
        }

        if (TableExists(connection, "FleetPcHeartbeats"))
            AddColumn(connection, "FleetPcHeartbeats", "DiskLow", "INTEGER NOT NULL DEFAULT 0");

        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetCardEvents (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetCardEvents PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                Kind TEXT NOT NULL,
                Actor TEXT NOT NULL,
                MachineId TEXT NULL,
                LaneId TEXT NULL,
                Message TEXT NOT NULL,
                Detail TEXT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_FleetCardEvents_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, """
            CREATE INDEX IF NOT EXISTS IX_FleetCardEvents_TaskId_CreatedAt
            ON FleetCardEvents (TaskId, CreatedAt, Id)
            """);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetCardChecklistItems (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetCardChecklistItems PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                Position INTEGER NOT NULL,
                Text TEXT NOT NULL,
                Done INTEGER NOT NULL DEFAULT 0,
                DoneBy TEXT NULL,
                DoneAt TEXT NULL,
                CONSTRAINT FK_FleetCardChecklistItems_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, """
            CREATE INDEX IF NOT EXISTS IX_FleetCardChecklistItems_TaskId_Position
            ON FleetCardChecklistItems (TaskId, Position, Id)
            """);
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS FleetLaneUpdateLimits (
                LaneId TEXT NOT NULL CONSTRAINT PK_FleetLaneUpdateLimits PRIMARY KEY,
                LastUpdateAt TEXT NOT NULL
            )
            """);
    }

    private static bool TableExists(DbConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name LIMIT 1";
        var param = command.CreateParameter();
        param.ParameterName = "@name";
        param.Value = table;
        command.Parameters.Add(param);
        return command.ExecuteScalar() is not null;
    }

    private static void AddColumn(DbConnection connection, string table, string column, string definition)
    {
        if (ColumnExists(connection, table, column))
            return;
        Execute(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private static bool ColumnExists(DbConnection connection, string table, string column)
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

    private static void Execute(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
