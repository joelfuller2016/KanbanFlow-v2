using System.Data;
using System.Data.Common;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup patcher for the per-project Fleet work queue and the queue-only flag.
/// Fresh databases get the same shape from <see cref="AppDbContext"/> EnsureCreated plus this patcher.
/// </summary>
public static class FleetWorkQueueSchema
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
                CREATE TABLE IF NOT EXISTS FleetWorkQueueItems (
                    Id INTEGER NOT NULL CONSTRAINT PK_FleetWorkQueueItems PRIMARY KEY AUTOINCREMENT,
                    ProjectId INTEGER NOT NULL,
                    TaskId INTEGER NOT NULL,
                    Position INTEGER NOT NULL,
                    QueuedBy TEXT NOT NULL,
                    QueuedAt TEXT NOT NULL,
                    TargetMachineId TEXT NULL,
                    TargetEngine TEXT NULL,
                    TargetLaneId TEXT NULL,
                    Stage TEXT NOT NULL DEFAULT 'build',
                    Role TEXT NOT NULL DEFAULT 'dev',
                    HandoffId INTEGER NULL,
                    Status TEXT NOT NULL,
                    DispatchedMachineId TEXT NULL,
                    DispatchedLaneId TEXT NULL,
                    DispatchedLeaseId INTEGER NULL,
                    DispatchedAt TEXT NULL,
                    UpdatedAt TEXT NOT NULL,
                    CONSTRAINT FK_FleetWorkQueueItems_Projects_ProjectId FOREIGN KEY (ProjectId) REFERENCES Projects (Id) ON DELETE CASCADE,
                    CONSTRAINT FK_FleetWorkQueueItems_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
                )
                """);
            Execute(connection, """
                CREATE INDEX IF NOT EXISTS IX_FleetWorkQueueItems_ProjectId_Status_Position
                ON FleetWorkQueueItems (ProjectId, Status, Position, Id)
                """);
            Execute(connection, """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetWorkQueueItems_ProjectId_TaskId_Active
                ON FleetWorkQueueItems (ProjectId, TaskId)
                WHERE Status IN ('queued', 'dispatched')
                """);
            AddColumn(connection, "FleetWorkQueueItems", "Stage", "TEXT NOT NULL DEFAULT 'build'");
            AddColumn(connection, "FleetWorkQueueItems", "Role", "TEXT NOT NULL DEFAULT 'dev'");
            AddColumn(connection, "FleetWorkQueueItems", "HandoffId", "INTEGER NULL");
            AddColumn(connection, "Projects", "FleetQueueOnly", "INTEGER NOT NULL DEFAULT 1");
            AddColumn(connection, "Projects", "FleetMaxInReview", "INTEGER NOT NULL DEFAULT 20");
            AddColumn(connection, "Projects", "FleetDefaultBranch", "TEXT NULL");
            AddColumn(connection, "Tasks", "RepositoryOverride", "TEXT NULL");
            AddColumn(connection, "FleetWorkQueueItems", "PreviousStatus", "INTEGER NULL");
    }

    /// <summary>
    /// Project 2 is KanbanFlow-v2 on the live board. Seed its repository only when
    /// name, URL, and GitHub sync still cannot resolve an <c>owner/name</c>.
    /// </summary>
    public static void EnsureProjectDefaultRepository(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var project = db.Projects.FirstOrDefault(p => p.Id == 2);
        if (project is null) return;
        if (FleetRepoResolver.ResolveProjectDefault(project) is not null) return;
        project.RepositoryName = "joelfuller2016/KanbanFlow-v2";
        if (string.IsNullOrWhiteSpace(project.RepositoryUrl))
            project.RepositoryUrl = "https://github.com/joelfuller2016/KanbanFlow-v2";
        project.UpdatedAt = DateTime.UtcNow;
        db.SaveChanges();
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
