using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

public static class FleetPhaseEventSchema
{
    public static void EnsureSchema(AppDbContext db)
    {
        if (!db.Database.IsSqlite()) return;
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS FleetPhaseEvents (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL REFERENCES Tasks(Id) ON DELETE CASCADE,
                MachineId TEXT COLLATE NOCASE NOT NULL,
                LaneId TEXT COLLATE NOCASE NOT NULL,
                LeaseId INTEGER NOT NULL,
                Phase TEXT NOT NULL,
                Reason TEXT,
                Detail TEXT,
                OccurredAt TEXT NOT NULL,
                ReceivedAt TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetPhaseEvents_Report
                ON FleetPhaseEvents(TaskId, MachineId, LaneId, Phase, OccurredAt);
            CREATE INDEX IF NOT EXISTS IX_FleetPhaseEvents_LeaseId ON FleetPhaseEvents(LeaseId);
            """);
    }
}
