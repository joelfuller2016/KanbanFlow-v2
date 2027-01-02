using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>Additive OrchestratorDecisions table. One transaction; indexes created only when missing.</summary>
public static class OrchestratorDecisionSchema
{
    public static void EnsureSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite()) return;
        var wasOpen = db.Database.GetDbConnection().State == ConnectionState.Open;
        if (!wasOpen) db.Database.OpenConnection();
        try { EnsureSchema(db.Database.GetDbConnection()); }
        finally { if (!wasOpen) db.Database.CloseConnection(); }
    }

    public static void EnsureSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var tx = connection.BeginTransaction();
        Execute(connection, tx, """
            CREATE TABLE IF NOT EXISTS OrchestratorDecisions (
                Id INTEGER NOT NULL CONSTRAINT PK_OrchestratorDecisions PRIMARY KEY AUTOINCREMENT,
                At TEXT NOT NULL, Actor TEXT NOT NULL, Kind TEXT NOT NULL,
                TaskId INTEGER NULL, ProjectId INTEGER NULL, MachineId TEXT NULL, LaneId TEXT NULL,
                Summary TEXT NOT NULL, Reason TEXT NULL, Reversible INTEGER NOT NULL DEFAULT 0,
                ReverseAction TEXT NULL, ReverseArgsJson TEXT NULL, ReversedById INTEGER NULL,
                Audience TEXT NOT NULL DEFAULT 'orchestrator', Status TEXT NOT NULL DEFAULT 'done',
                DeferredUntil TEXT NULL, Recommendation TEXT NULL, AmountUsd REAL NULL,
                ResolvedAt TEXT NULL, ResolvedBy TEXT NULL, OwnerNote TEXT NULL)
            """);
        EnsureIndex(connection, tx, "IX_OrchestratorDecisions_At", "CREATE INDEX IX_OrchestratorDecisions_At ON OrchestratorDecisions (At)");
        EnsureIndex(connection, tx, "IX_OrchestratorDecisions_TaskId_At", "CREATE INDEX IX_OrchestratorDecisions_TaskId_At ON OrchestratorDecisions (TaskId, At)");
        EnsureIndex(connection, tx, "IX_OrchestratorDecisions_Status_Audience", "CREATE INDEX IX_OrchestratorDecisions_Status_Audience ON OrchestratorDecisions (Status, Audience)");
        tx.Commit();
    }

    private static void EnsureIndex(DbConnection connection, DbTransaction tx, string name, string sql)
    {
        using var probe = connection.CreateCommand();
        probe.Transaction = tx;
        probe.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = $name LIMIT 1";
        var p = probe.CreateParameter(); p.ParameterName = "$name"; p.Value = name; probe.Parameters.Add(p);
        if (probe.ExecuteScalar() is null) Execute(connection, tx, sql);
    }

    private static void Execute(DbConnection connection, DbTransaction tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx; command.CommandText = sql; command.ExecuteNonQuery();
    }
}
