using System.Data;
using System.Data.Common;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Idempotent, SQLite-only schema patchers for tables added after the original
/// <see cref="DbContext"/>.EnsureCreated() baseline. <see cref="AppDbContext"/>.EnsureCreated()
/// builds these tables for a fresh database; a patcher adds them (idempotently) to a database
/// created before the feature landed — the same <c>Ensure*Table</c> pattern Program.cs uses for
/// Ideas/ActivityEvents (adds to the EF-migrations debt, #86).
///
/// Memory schema lives here (not inline in Program.cs) so the same code path that runs at startup
/// is exercised directly by the tests, including the "pre-existing DB without memory tables"
/// idempotency case (#221).
/// </summary>
public static class SchemaPatcher
{
    /// <summary>Add historical links and recover keys while leaving saved snapshots unchanged.</summary>
    public static void EnsureActivityContextColumns(DbConnection connection)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info('ActivityEvents')";
            using var reader = command.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var name in new[] { "TaskId", "RelatedTaskId" })
        {
            if (!columns.Contains(name))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE ActivityEvents ADD COLUMN {name} INTEGER NULL";
                alter.ExecuteNonQuery();
            }
            using var index = connection.CreateCommand();
            index.CommandText = $"CREATE INDEX IF NOT EXISTS IX_ActivityEvents_{name}_CreatedAt ON ActivityEvents ({name}, CreatedAt)";
            index.ExecuteNonQuery();
        }
        if (!columns.Contains("EntityKey"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE ActivityEvents ADD COLUMN EntityKey TEXT NULL";
            alter.ExecuteNonQuery();
        }
        using var keys = connection.CreateCommand();
        keys.CommandText = """
            CREATE INDEX IF NOT EXISTS IX_ActivityEvents_EntityType_EntityKey_CreatedAt
            ON ActivityEvents (EntityType, EntityKey, CreatedAt);
            UPDATE ActivityEvents SET EntityKey = COALESCE(
                CASE WHEN EntityType = 'WorkRequest' AND json_valid(AfterJson)
                    THEN NULLIF(CAST(json_extract(AfterJson, '$.requestId') AS TEXT), '00000000-0000-0000-0000-000000000000') END,
                CASE WHEN json_valid(BeforeJson) THEN CAST(json_extract(BeforeJson, '$.id') AS TEXT) END,
                CASE WHEN json_valid(AfterJson) THEN CAST(json_extract(AfterJson, '$.id') AS TEXT) END,
                CASE WHEN EntityType = 'WorkRequest' AND EntityId <> 0 THEN CAST(EntityId AS TEXT) END)
            WHERE EntityKey IS NULL AND (EntityId = 0 OR EntityType = 'WorkRequest');
            """;
        keys.ExecuteNonQuery();
    }

    /// <summary>
    /// Ensure the durable external-work-item link and write-journal tables added by #336 exist on
    /// databases created before those entities joined the EF model. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureExternalWorkItemTables(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureExternalWorkItemTables(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>
    /// Connection-level worker for <see cref="EnsureExternalWorkItemTables(AppDbContext)"/>. The
    /// column and index names intentionally match EF's fresh-database schema and every statement is
    /// idempotent.
    /// </summary>
    public static void EnsureExternalWorkItemTables(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS ExternalWorkItemLinks (
                Id INTEGER NOT NULL CONSTRAINT PK_ExternalWorkItemLinks PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                Provider INTEGER NOT NULL,
                State INTEGER NOT NULL,
                RepositoryExternalId TEXT NOT NULL,
                RepositoryOwner TEXT NOT NULL,
                RepositoryName TEXT NOT NULL,
                ExternalNodeId TEXT NULL,
                ExternalNumber INTEGER NULL,
                Url TEXT NULL,
                QuarantineReason TEXT NULL,
                Kind INTEGER NOT NULL DEFAULT 0,
                PullState TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT FK_ExternalWorkItemLinks_Tasks_TaskId FOREIGN KEY (TaskId)
                    REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS ExternalWriteOperations (
                Id INTEGER NOT NULL CONSTRAINT PK_ExternalWriteOperations PRIMARY KEY AUTOINCREMENT,
                OperationId TEXT NOT NULL,
                TaskId INTEGER NOT NULL,
                ProjectId INTEGER NOT NULL,
                Provider INTEGER NOT NULL,
                RepositoryExternalId TEXT NOT NULL,
                RepositoryOwner TEXT NOT NULL,
                RepositoryName TEXT NOT NULL,
                Title TEXT NOT NULL,
                Body TEXT NOT NULL,
                MilestoneTitle TEXT NULL,
                Label TEXT NULL,
                RequestHash TEXT NOT NULL,
                ExpectedTaskUpdatedAt TEXT NOT NULL,
                State INTEGER NOT NULL,
                LeaseToken TEXT NULL,
                LeaseExpiresAt TEXT NULL,
                AttemptCount INTEGER NOT NULL,
                LastAttemptAt TEXT NULL,
                DispatchedAt TEXT NULL,
                LastError TEXT NULL,
                ResultingExternalNodeId TEXT NULL,
                ResultingExternalNumber INTEGER NULL,
                ResultingUrl TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CompletedAt TEXT NULL
            )
            """);

        AddColumnIfMissing(connection, transaction, "ExternalWorkItemLinks", "Kind", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, transaction, "ExternalWorkItemLinks", "PullState", "TEXT NULL");
        // Issue identity stays one row per task. A merged closing PR is a second GitHub row,
        // so the old (TaskId, Provider) unique index has to go. One PR may close several issues,
        // so pull-request node and number uniqueness is per task, not global.
        Execute(connection, transaction, "DROP INDEX IF EXISTS IX_ExternalWorkItemLinks_TaskId_Provider");
        Execute(connection, transaction, "DROP INDEX IF EXISTS IX_ExternalWorkItemLinks_Provider_ExternalNodeId");
        Execute(connection, transaction, "DROP INDEX IF EXISTS IX_ExternalWorkItemLinks_Provider_RepositoryExternalId_ExternalNumber");
        Execute(connection, transaction,
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_ExternalWorkItemLinks_Provider_ExternalNodeId ON ExternalWorkItemLinks (Provider, ExternalNodeId) WHERE \"ExternalNodeId\" IS NOT NULL AND \"Kind\" = 0");
        Execute(connection, transaction, "DROP INDEX IF EXISTS IX_ExternalWorkItemLinks_TaskId_Provider_Issue");
        Execute(connection, transaction, "DROP INDEX IF EXISTS IX_ExternalWorkItemLinks_TaskId_Provider_Pull");
        Execute(connection, transaction,
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_ExternalWorkItemLinks_TaskId_Provider_Kind ON ExternalWorkItemLinks (TaskId, Provider, Kind)");
        Execute(connection, transaction,
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_ExternalWorkItemLinks_Provider_RepositoryExternalId_ExternalNumber ON ExternalWorkItemLinks (Provider, RepositoryExternalId, ExternalNumber) WHERE \"State\" = 0 AND \"ExternalNumber\" IS NOT NULL AND \"Kind\" = 0");
        Execute(connection, transaction,
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_ExternalWriteOperations_OperationId ON ExternalWriteOperations (OperationId)");
        Execute(connection, transaction,
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_ExternalWriteOperations_TaskId_Provider ON ExternalWriteOperations (TaskId, Provider)");

        transaction.Commit();
    }

    /// <summary>
    /// Ensure optional Story Points on Tasks and velocity forecast settings on Projects exist on
    /// pre-existing SQLite databases. Idempotent no-op on non-SQLite providers and patched DBs.
    /// </summary>
    public static void EnsureEstimationAndVelocitySchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureEstimationAndVelocitySchema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureEstimationAndVelocitySchema(AppDbContext)"/>.</summary>
    public static void EnsureEstimationAndVelocitySchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Tasks", "StoryPoints", "INTEGER NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "TargetVelocityPointsPerDay", "REAL NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "IncludeWeekendsInForecast", "INTEGER NOT NULL DEFAULT 0");

        transaction.Commit();
    }

    /// <summary>
    /// Ensure working-hours / US-holiday schedule columns on Projects and the
    /// <c>ProjectTimeOffEntries</c> table exist on pre-existing SQLite databases.
    /// </summary>
    public static void EnsureCalendarScheduleSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureCalendarScheduleSchema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve patch exception.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureCalendarScheduleSchema(AppDbContext)"/>.</summary>
    public static void EnsureCalendarScheduleSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Projects", "WorkingHoursPerDay", "REAL NOT NULL DEFAULT 8.0");
        AddColumnIfMissing(connection, transaction, "Projects", "WorkdayStartTime", "TEXT NOT NULL DEFAULT '08:00'");
        AddColumnIfMissing(connection, transaction, "Projects", "ExcludeUsHolidaysInForecast", "INTEGER NOT NULL DEFAULT 1");

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS "ProjectTimeOffEntries" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectTimeOffEntries" PRIMARY KEY AUTOINCREMENT,
                "ProjectId" INTEGER NOT NULL,
                "Title" TEXT NOT NULL,
                "StartDate" TEXT NOT NULL,
                "EndDate" TEXT NOT NULL,
                "HoursOff" REAL NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_ProjectTimeOffEntries_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
            )
            """);
        Execute(connection, transaction,
            "CREATE INDEX IF NOT EXISTS \"IX_ProjectTimeOffEntries_ProjectId_StartDate_EndDate\" ON \"ProjectTimeOffEntries\" (\"ProjectId\", \"StartDate\", \"EndDate\")");

        transaction.Commit();
    }

    /// <summary>
    /// Ensure the optional <c>ExecutiveSummary</c> column on <c>Tasks</c> exists on
    /// pre-existing SQLite databases. Idempotent no-op on non-SQLite providers and patched DBs.
    /// </summary>
    public static void EnsureTaskExecutiveSummaryColumn(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureTaskExecutiveSummaryColumn(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureTaskExecutiveSummaryColumn(AppDbContext)"/>.</summary>
    public static void EnsureTaskExecutiveSummaryColumn(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();
        AddColumnIfMissing(connection, transaction, "Tasks", "ExecutiveSummary", "TEXT NULL");
        transaction.Commit();
    }

    /// <summary>
    /// Adds <c>Tasks.SystemMapViewSlug</c>, <c>Tasks.SystemMapNodeId</c>, and index
    /// <c>IX_Tasks_SystemMapNodeId</c> idempotently on pre-existing databases.
    /// </summary>
    public static void EnsureTaskSystemMapColumns(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            db.Database.OpenConnection();
        try
        {
            EnsureTaskSystemMapColumns(connection);
        }
        finally
        {
            if (shouldClose)
                db.Database.CloseConnection();
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureTaskSystemMapColumns(AppDbContext)"/>.</summary>
    public static void EnsureTaskSystemMapColumns(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();
        AddColumnIfMissing(connection, transaction, "Tasks", "SystemMapViewSlug", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "SystemMapNodeId", "TEXT NULL");
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """CREATE INDEX IF NOT EXISTS "IX_Tasks_SystemMapNodeId" ON "Tasks" ("SystemMapNodeId");""";
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// Adds <c>Projects.CardTypes</c> and <c>Tasks.CardType</c> idempotently on pre-existing
    /// databases. Existing projects get the default card types and existing cards have no type.
    /// </summary>
    public static void EnsureCardTypeColumns(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            db.Database.OpenConnection();
        try
        {
            EnsureCardTypeColumns(connection);
        }
        finally
        {
            if (shouldClose)
                db.Database.CloseConnection();
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureCardTypeColumns(AppDbContext)"/>.</summary>
    public static void EnsureCardTypeColumns(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();
        AddColumnIfMissing(connection, transaction, "Projects", "CardTypes", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "CardType", "TEXT NULL");
        transaction.Commit();
    }

    /// <summary>
    /// Ensure the memory data model tables (<c>MemoryNodes</c>, <c>Observations</c>,
    /// <c>MemoryRelations</c>) and their indexes exist, and canonicalize legacy project scope keys
    /// with attributed audits. No-op on non-SQLite providers. Opens and closes the context connection.
    /// </summary>
    public static void EnsureMemoryTables(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureMemoryTables(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>
    /// Connection-level worker: runs the <c>CREATE TABLE/INDEX IF NOT EXISTS</c> batch against an
    /// already-open connection. Public so tests can drive it directly against a raw SQLite
    /// connection that has no memory tables (a pre-feature database). Schema creation and project-key
    /// repair are idempotent. Table/column/index names match what
    /// <see cref="AppDbContext"/>.EnsureCreated() produces so a patched DB and a fresh DB converge.
    /// </summary>
    public static void EnsureMemoryTables(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        // MemoryNodes first — Observations references it. Column types mirror the EF model:
        // enums + ints → INTEGER, DateTime → TEXT, double? → REAL, byte[]? → BLOB.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS MemoryNodes (
                Id INTEGER NOT NULL CONSTRAINT PK_MemoryNodes PRIMARY KEY AUTOINCREMENT,
                Type INTEGER NOT NULL,
                Scope INTEGER NOT NULL,
                ScopeKey TEXT NOT NULL,
                Content TEXT NOT NULL,
                Tags TEXT NULL,
                Source TEXT NULL,
                Confidence REAL NULL,
                CreatedAt TEXT NOT NULL,
                ValidFrom TEXT NOT NULL,
                ValidTo TEXT NULL,
                SupersededById INTEGER NULL,
                AccessCount INTEGER NOT NULL,
                LastAccessedAt TEXT NULL,
                EmbeddingBlob BLOB NULL,
                EmbeddingDim INTEGER NULL
            )
            """);

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS Observations (
                Id INTEGER NOT NULL CONSTRAINT PK_Observations PRIMARY KEY AUTOINCREMENT,
                MemoryNodeId INTEGER NOT NULL,
                Content TEXT NOT NULL,
                Source TEXT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_Observations_MemoryNodes_MemoryNodeId FOREIGN KEY (MemoryNodeId)
                    REFERENCES MemoryNodes (Id) ON DELETE CASCADE
            )
            """);

        // No-FK discriminator edges (like ActivityEvent) — endpoints are (Type, Id) pairs.
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS MemoryRelations (
                Id INTEGER NOT NULL CONSTRAINT PK_MemoryRelations PRIMARY KEY AUTOINCREMENT,
                FromType TEXT NOT NULL,
                FromId INTEGER NOT NULL,
                RelationType TEXT NOT NULL,
                ToType TEXT NOT NULL,
                ToId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL
            )
            """);

        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_MemoryNodes_Scope_ScopeKey_Type ON MemoryNodes (Scope, ScopeKey, Type)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_MemoryNodes_SupersededById ON MemoryNodes (SupersededById)");
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_MemoryNodes_CurrentProjectContext
            ON MemoryNodes (Scope, ScopeKey, CreatedAt DESC, Id DESC)
            WHERE ValidTo IS NULL AND SupersededById IS NULL
            """);
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Observations_MemoryNodeId ON Observations (MemoryNodeId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_MemoryRelations_FromType_FromId ON MemoryRelations (FromType, FromId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_MemoryRelations_ToType_ToId ON MemoryRelations (ToType, ToId)");

        using var normalizationDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection).Options);
        normalizationDb.Database.UseTransaction(transaction);
        MemoryService.NormalizeProjectScopeKeys(normalizationDb);

        transaction.Commit();
    }

    /// <summary>
    /// Ensure the FTS5 keyword index <c>fts_memory</c> exists. No-op on non-SQLite providers. This is
    /// a SQLite virtual table (FTS5, built into the pinned <c>SQLitePCLRaw.lib.e_sqlite3</c>, #214 — no
    /// new dependency), so it is NOT part of <see cref="AppDbContext"/>.EnsureCreated()'s EF model and
    /// must be patched in separately (alongside <see cref="EnsureMemoryTables(AppDbContext)"/>). Opens
    /// and closes the context connection like the other startup patchers.
    /// </summary>
    public static void EnsureMemoryFtsTable(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureMemoryFtsTable(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>
    /// Connection-level worker: creates the standalone FTS5 table <c>fts_memory(content)</c> against
    /// an already-open connection. Public so tests can drive it directly against a raw SQLite
    /// connection. Safe to call repeatedly (<c>IF NOT EXISTS</c>). The single <c>content</c> column is
    /// indexed by <c>rowid</c>, which the dual-write (<see cref="Services.MemoryService"/>) and the
    /// reconciler keep aligned 1:1 with <see cref="Models.MemoryNode.Id"/>. The <c>unicode61</c>
    /// tokenizer with <c>remove_diacritics 2</c> gives accent-insensitive matching.
    /// </summary>
    public static void EnsureMemoryFtsTable(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        Execute(connection, transaction,
            "CREATE VIRTUAL TABLE IF NOT EXISTS fts_memory USING fts5(content, tokenize='unicode61 remove_diacritics 2')");

        transaction.Commit();
    }

    /// <summary>
    /// Ensure the schema added by bd1c855 ("recursive nesting for features and subtasks") exists on
    /// databases created before it: the <c>Projects.Readme</c>, <c>Features.ParentFeatureId</c> and
    /// <c>Subtasks.ParentSubtaskId</c> columns and the <c>Requirements</c> and <c>TaskComments</c>
    /// tables. That commit shipped without a patcher, and EnsureCreated() is a no-op on an existing
    /// database, so a board created before it answered <c>GET /api/projects</c> with a 500 ("no such
    /// column: p.Readme"). No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureNestingSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureNestingSchema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>
    /// Connection-level worker for <see cref="EnsureNestingSchema(AppDbContext)"/>. Column types,
    /// nullability, foreign keys (with their ON DELETE behavior) and index names match what
    /// <see cref="AppDbContext"/>.EnsureCreated() produces, so a patched database and a fresh one
    /// converge. An added column lands at the end of its table (SQLite <c>ALTER TABLE ADD COLUMN</c>),
    /// which EF does not depend on. Every statement is idempotent and no existing row is modified.
    /// </summary>
    public static void EnsureNestingSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Projects", "Readme", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Features", "ParentFeatureId",
            "INTEGER NULL REFERENCES Features (Id) ON DELETE RESTRICT");
        AddColumnIfMissing(connection, transaction, "Subtasks", "ParentSubtaskId",
            "INTEGER NULL REFERENCES Subtasks (Id) ON DELETE RESTRICT");

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS Requirements (
                Id INTEGER NOT NULL CONSTRAINT PK_Requirements PRIMARY KEY AUTOINCREMENT,
                ProjectId INTEGER NOT NULL,
                Text TEXT NOT NULL,
                Description TEXT NULL,
                Priority INTEGER NOT NULL,
                Status INTEGER NOT NULL,
                FeatureId INTEGER NULL,
                TaskItemId INTEGER NULL,
                SortOrder INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT FK_Requirements_Features_FeatureId FOREIGN KEY (FeatureId)
                    REFERENCES Features (Id) ON DELETE SET NULL,
                CONSTRAINT FK_Requirements_Projects_ProjectId FOREIGN KEY (ProjectId)
                    REFERENCES Projects (Id) ON DELETE CASCADE,
                CONSTRAINT FK_Requirements_Tasks_TaskItemId FOREIGN KEY (TaskItemId)
                    REFERENCES Tasks (Id) ON DELETE SET NULL
            )
            """);

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS TaskComments (
                Id INTEGER NOT NULL CONSTRAINT PK_TaskComments PRIMARY KEY AUTOINCREMENT,
                TaskItemId INTEGER NOT NULL,
                Text TEXT NOT NULL,
                Author TEXT NULL,
                Type INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_TaskComments_Tasks_TaskItemId FOREIGN KEY (TaskItemId)
                    REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);

        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Features_ParentFeatureId ON Features (ParentFeatureId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Subtasks_ParentSubtaskId ON Subtasks (ParentSubtaskId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Requirements_FeatureId ON Requirements (FeatureId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Requirements_ProjectId ON Requirements (ProjectId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Requirements_TaskItemId ON Requirements (TaskItemId)");
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_TaskComments_TaskItemId ON TaskComments (TaskItemId)");

        transaction.Commit();
    }

    /// <summary>
    /// Idempotently adds project sync configuration and schedule columns to <c>Projects</c>
    /// on databases created before project sync landed. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureProjectSyncColumns(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureProjectSyncColumns(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureProjectSyncColumns(AppDbContext)"/>.</summary>
    public static void EnsureProjectSyncColumns(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Projects", "SyncProvider", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncDirection", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncEnabled", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncIntervalHours", "INTEGER NOT NULL DEFAULT 24");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncOrganization", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncProject", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "SyncAssigneeFilter", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "LastSyncedAtUtc", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "LastSyncSummary", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "LastSyncError", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "LocalDocsRootPath", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "Company", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "RepositoryName", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "RepositoryUrl", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "SystemMapStudioUrl", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "SystemMapSlug", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Projects", "SystemMapSourcePath", "TEXT NULL");

        transaction.Commit();
    }

    /// <summary>
    /// Creates the <c>TaskAttachments</c> table and its unique index idempotently on pre-existing
    /// SQLite databases. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureTaskAttachmentsTable(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        try
        {
            EnsureTaskAttachmentsTable(db.Database.GetDbConnection());
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureTaskAttachmentsTable(AppDbContext)"/>.</summary>
    public static void EnsureTaskAttachmentsTable(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        string? existingSql = null;
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'TaskAttachments'";
            existingSql = probe.ExecuteScalar() as string;
        }

        if (!string.IsNullOrWhiteSpace(existingSql)
            && existingSql.Contains("TaskItems", StringComparison.OrdinalIgnoreCase))
        {
            Execute(connection, transaction, "DROP TABLE TaskAttachments");
        }

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS TaskAttachments (
                Id INTEGER NOT NULL CONSTRAINT PK_TaskAttachments PRIMARY KEY AUTOINCREMENT,
                TaskItemId INTEGER NOT NULL,
                ExternalAttachmentId TEXT NOT NULL,
                SourceUrl TEXT NOT NULL,
                FileName TEXT NOT NULL,
                ContentType TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                RelativePath TEXT NOT NULL,
                IsInline INTEGER NOT NULL,
                Comment TEXT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_TaskAttachments_Tasks_TaskItemId FOREIGN KEY (TaskItemId)
                    REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);

        Execute(connection, transaction, """
            CREATE UNIQUE INDEX IF NOT EXISTS IX_TaskAttachments_TaskItemId_ExternalAttachmentId
            ON TaskAttachments (TaskItemId, ExternalAttachmentId)
            """);

        transaction.Commit();
    }

    /// <summary>
    /// Creates the <c>ProjectDocuments</c> table and its project sort index idempotently on pre-existing
    /// SQLite databases. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureProjectDocumentsTable(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        try
        {
            EnsureProjectDocumentsTable(db.Database.GetDbConnection());
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureProjectDocumentsTable(AppDbContext)"/>.</summary>
    public static void EnsureProjectDocumentsTable(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS ProjectDocuments (
                Id INTEGER NOT NULL CONSTRAINT PK_ProjectDocuments PRIMARY KEY AUTOINCREMENT,
                ProjectId INTEGER NOT NULL,
                ParentDocumentId INTEGER NULL,
                IsFolder INTEGER NOT NULL DEFAULT 0,
                Title TEXT NOT NULL,
                Category TEXT NULL,
                Content TEXT NOT NULL,
                IsPinned INTEGER NOT NULL,
                SortOrder INTEGER NOT NULL,
                UpdatedBy TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT FK_ProjectDocuments_Projects_ProjectId FOREIGN KEY (ProjectId)
                    REFERENCES Projects (Id) ON DELETE CASCADE,
                CONSTRAINT FK_ProjectDocuments_ProjectDocuments_ParentDocumentId FOREIGN KEY (ParentDocumentId)
                    REFERENCES ProjectDocuments (Id) ON DELETE RESTRICT
            )
            """);

        AddColumnIfMissing(connection, transaction, "ProjectDocuments", "ParentDocumentId", "INTEGER NULL");
        AddColumnIfMissing(connection, transaction, "ProjectDocuments", "IsFolder", "INTEGER NOT NULL DEFAULT 0");

        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_ProjectDocuments_ProjectId_ParentDocumentId_SortOrder_Id
            ON ProjectDocuments (ProjectId, ParentDocumentId, SortOrder, Id)
            """);

        transaction.Commit();
    }

    /// <summary>
    /// Ensure <c>Tasks.CompletionOrder</c> exists on databases created before completion ordering
    /// was separated from board <c>SortOrder</c>. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureTaskCompletionOrderColumn(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureTaskCompletionOrderColumn(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>
    /// Connection-level worker for <see cref="EnsureTaskCompletionOrderColumn(AppDbContext)"/>.
    /// Adds nullable <c>REAL</c> column <c>CompletionOrder</c> to <c>Tasks</c> idempotently.
    /// </summary>
    public static void EnsureTaskCompletionOrderColumn(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();
        AddColumnIfMissing(connection, transaction, "Tasks", "CompletionOrder", "REAL NULL");
        transaction.Commit();
    }

    /// <summary>
    /// Ensures <c>Tasks.ParentTaskId</c> (self-referential arbitrary-depth subtasks) and
    /// <c>TaskDocumentLinks</c> exist on pre-existing SQLite databases. No-op on non-SQLite providers.
    /// </summary>
    public static void EnsureTaskHierarchyAndResourcesSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureTaskHierarchyAndResourcesSchema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureTaskHierarchyAndResourcesSchema(AppDbContext)"/>.</summary>
    public static void EnsureTaskHierarchyAndResourcesSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Tasks", "ParentTaskId", "INTEGER NULL REFERENCES Tasks(Id) ON DELETE RESTRICT");

        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_Tasks_ParentTaskId
            ON Tasks (ParentTaskId)
            """);

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS TaskDocumentLinks (
                Id INTEGER NOT NULL CONSTRAINT PK_TaskDocumentLinks PRIMARY KEY AUTOINCREMENT,
                TaskItemId INTEGER NOT NULL,
                ProjectDocumentId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_TaskDocumentLinks_Tasks_TaskItemId FOREIGN KEY (TaskItemId)
                    REFERENCES Tasks (Id) ON DELETE CASCADE,
                CONSTRAINT FK_TaskDocumentLinks_ProjectDocuments_ProjectDocumentId FOREIGN KEY (ProjectDocumentId)
                    REFERENCES ProjectDocuments (Id) ON DELETE CASCADE
            )
            """);

        Execute(connection, transaction, """
            CREATE UNIQUE INDEX IF NOT EXISTS IX_TaskDocumentLinks_TaskItemId_ProjectDocumentId
            ON TaskDocumentLinks (TaskItemId, ProjectDocumentId)
            """);

        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_TaskDocumentLinks_ProjectDocumentId
            ON TaskDocumentLinks (ProjectDocumentId)
            """);

        transaction.Commit();
    }

    /// <summary>
    /// Ensures <c>Projects.ReadinessPolicy</c>, task readiness columns (<c>Impact</c>, <c>Plan</c>,
    /// <c>PlanUpdatedAt</c>, <c>PlanApprovedBy</c>, <c>PlanApprovedAt</c>), and
    /// <c>AcceptanceCriteria.PlanReference</c> exist on pre-existing SQLite databases.
    /// Existing <c>Projects</c> rows receive <c>0</c> (<see cref="Models.ReadinessPolicy.Off"/>).
    /// Idempotent no-op on non-SQLite providers and already-patched databases.
    /// </summary>
    public static void EnsureReadinessSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
            return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureReadinessSchema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try
            {
                db.Database.CloseConnection();
            }
            catch when (patchException is not null)
            {
                // Preserve the patch failure; cleanup is best-effort only on failure path.
            }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureReadinessSchema(AppDbContext)"/>.</summary>
    public static void EnsureReadinessSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var transaction = connection.BeginTransaction();

        AddColumnIfMissing(connection, transaction, "Projects", "ReadinessPolicy", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, transaction, "Tasks", "Impact", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "Plan", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "PlanUpdatedAt", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "PlanApprovedBy", "TEXT NULL");
        AddColumnIfMissing(connection, transaction, "Tasks", "PlanApprovedAt", "TEXT NULL");
        if (TableExists(connection, transaction, "AcceptanceCriteria"))
            AddColumnIfMissing(connection, transaction, "AcceptanceCriteria", "PlanReference", "TEXT NULL");

        transaction.Commit();
    }

    /// <summary>
    /// Ensure the Phase 2 fleet coordination tables exist on databases created before shared
    /// project memory, lane handoffs and timed card leases. Fresh databases get the same tables
    /// from <see cref="AppDbContext"/>.EnsureCreated().
    /// </summary>
    public static void EnsureFleetCoordinationTables(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite()) return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureFleetCoordinationTables(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try { db.Database.CloseConnection(); }
            catch when (patchException is not null) { }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureFleetCoordinationTables(AppDbContext)"/>.</summary>
    public static void EnsureFleetCoordinationTables(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS FleetProjectMemoryNotes (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetProjectMemoryNotes PRIMARY KEY AUTOINCREMENT,
                ProjectId INTEGER NOT NULL,
                Title TEXT NOT NULL,
                Content TEXT NOT NULL,
                Author TEXT NOT NULL,
                Provider TEXT NULL,
                Tags TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                SupersededById INTEGER NULL,
                CONSTRAINT FK_FleetProjectMemoryNotes_Projects_ProjectId FOREIGN KEY (ProjectId) REFERENCES Projects (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetProjectMemoryNotes_ProjectId_UpdatedAt_Id
            ON FleetProjectMemoryNotes (ProjectId, UpdatedAt, Id)
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetProjectMemoryNotes_SupersededById
            ON FleetProjectMemoryNotes (SupersededById)
            """);
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS FleetTaskHandoffs (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetTaskHandoffs PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                MachineId TEXT NULL,
                AgentName TEXT NOT NULL,
                Provider TEXT NULL,
                Summary TEXT NOT NULL,
                NextStep TEXT NULL,
                Branch TEXT NULL,
                PrUrl TEXT NULL,
                IssueUrl TEXT NULL,
                Status TEXT NULL,
                CreatedAt TEXT NOT NULL,
                CONSTRAINT FK_FleetTaskHandoffs_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetTaskHandoffs_TaskId_CreatedAt_Id
            ON FleetTaskHandoffs (TaskId, CreatedAt, Id)
            """);
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS FleetTaskLeases (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetTaskLeases PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                MachineId TEXT NOT NULL,
                LaneId TEXT NOT NULL,
                Provider TEXT NULL,
                TtlSeconds INTEGER NOT NULL,
                AcquiredAt TEXT NOT NULL,
                HeartbeatAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                CONSTRAINT FK_FleetTaskLeases_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, transaction, """
            CREATE UNIQUE INDEX IF NOT EXISTS IX_FleetTaskLeases_TaskId ON FleetTaskLeases (TaskId)
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetTaskLeases_MachineId_ExpiresAt
            ON FleetTaskLeases (MachineId, ExpiresAt)
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetTaskLeases_LaneMachine
            ON FleetTaskLeases (LaneId COLLATE NOCASE, MachineId)
            """);
        transaction.Commit();
    }

    /// <summary>
    /// Additive Phase 3 columns and lease-history table: card squad routing, optional
    /// memory-to-card links, and completed lease rows. Fresh databases get the same
    /// shape from <see cref="AppDbContext"/>.EnsureCreated() plus this patcher.
    /// </summary>
    public static void EnsureFleetPhase3Schema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite()) return;

        db.Database.OpenConnection();
        Exception? patchException = null;
        try
        {
            EnsureFleetPhase3Schema(db.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            patchException = ex;
            throw;
        }
        finally
        {
            try { db.Database.CloseConnection(); }
            catch when (patchException is not null) { }
        }
    }

    /// <summary>Connection-level worker for <see cref="EnsureFleetPhase3Schema(AppDbContext)"/>.</summary>
    public static void EnsureFleetPhase3Schema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var transaction = connection.BeginTransaction();
        if (TableExists(connection, transaction, "Tasks"))
        {
            AddColumnIfMissing(connection, transaction, "Tasks", "AssignedRole", "TEXT NULL");
            AddColumnIfMissing(connection, transaction, "Tasks", "RequiredCapabilities", "TEXT NULL");
            AddColumnIfMissing(connection, transaction, "Tasks", "PreferredCli", "TEXT NULL");
        }
        if (TableExists(connection, transaction, "FleetProjectMemoryNotes"))
            AddColumnIfMissing(connection, transaction, "FleetProjectMemoryNotes", "TaskId", "INTEGER NULL");
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS FleetTaskLeaseHistories (
                Id INTEGER NOT NULL CONSTRAINT PK_FleetTaskLeaseHistories PRIMARY KEY AUTOINCREMENT,
                TaskId INTEGER NOT NULL,
                MachineId TEXT NOT NULL,
                LaneId TEXT NOT NULL,
                Provider TEXT NULL,
                TtlSeconds INTEGER NOT NULL,
                AcquiredAt TEXT NOT NULL,
                HeartbeatAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                EndedAt TEXT NOT NULL,
                EndReason TEXT NOT NULL,
                LeaseId INTEGER NULL,
                CONSTRAINT FK_FleetTaskLeaseHistories_Tasks_TaskId FOREIGN KEY (TaskId) REFERENCES Tasks (Id) ON DELETE CASCADE
            )
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetTaskLeaseHistories_TaskId_EndedAt_Id
            ON FleetTaskLeaseHistories (TaskId, EndedAt, Id)
            """);
        Execute(connection, transaction, """
            CREATE INDEX IF NOT EXISTS IX_FleetTaskLeaseHistories_LaneMachine
            ON FleetTaskLeaseHistories (LaneId COLLATE NOCASE, MachineId)
            """);
        if (TableExists(connection, transaction, "FleetTaskLeaseHistories"))
            AddColumnIfMissing(connection, transaction, "FleetTaskLeaseHistories", "LeaseId", "INTEGER NULL");
        transaction.Commit();
    }

    /// <summary>
    /// Adds <paramref name="column"/> to <paramref name="table"/> unless <c>PRAGMA table_info</c>
    /// already lists it, so the patch is a no-op on fresh and already-patched databases.
    /// </summary>
    private static bool TableExists(DbConnection connection, DbTransaction transaction, string table)
    {
        using var probe = connection.CreateCommand();
        probe.Transaction = transaction;
        probe.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name LIMIT 1";
        var param = probe.CreateParameter();
        param.ParameterName = "@name";
        param.Value = table;
        probe.Parameters.Add(param);
        return probe.ExecuteScalar() is not null;
    }

    private static void AddColumnIfMissing(
        DbConnection connection, DbTransaction transaction, string table, string column, string definition)
    {
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = $"PRAGMA table_info('{table}')";
            using var reader = probe.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        Execute(connection, transaction, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private static void Execute(DbConnection connection, DbTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
