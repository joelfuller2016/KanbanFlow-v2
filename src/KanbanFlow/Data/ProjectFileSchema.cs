using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup schema for the Files workspace tables (KF-41) on databases created before them:
/// the EF-generated DDL for <see cref="ProjectFileModelConfiguration"/> with IF NOT EXISTS added.
/// </summary>
public static class ProjectFileSchema
{
    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS "ProjectFileLocations" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectFileLocations" PRIMARY KEY AUTOINCREMENT,
            "ProjectId" INTEGER NOT NULL,
            "Kind" INTEGER NOT NULL,
            "Name" TEXT NOT NULL,
            "RootReference" TEXT NOT NULL,
            "WebUrl" TEXT NULL,
            "AccountAddress" TEXT NULL,
            "ProtectedCredential" TEXT NULL,
            "IsDefault" INTEGER NOT NULL,
            "LastError" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_ProjectFileLocations_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "ProjectFiles" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectFiles" PRIMARY KEY AUTOINCREMENT,
            "ProjectId" INTEGER NOT NULL,
            "Title" TEXT NOT NULL,
            "MimeType" TEXT NULL,
            "Size" INTEGER NULL,
            "SourceKind" INTEGER NOT NULL,
            "SourceReference" TEXT NOT NULL,
            "SourceUrl" TEXT NULL,
            "MailMessageId" INTEGER NULL,
            "SharedByName" TEXT NULL,
            "SharedByAddress" TEXT NULL,
            "SharedAt" TEXT NULL,
            "FileLocationId" INTEGER NULL,
            "StoredReference" TEXT NULL,
            "StoredUrl" TEXT NULL,
            "Access" INTEGER NOT NULL,
            "AccessDetail" TEXT NULL,
            "LastCheckedAt" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_ProjectFiles_ProjectFileLocations_FileLocationId" FOREIGN KEY ("FileLocationId") REFERENCES "ProjectFileLocations" ("Id") ON DELETE SET NULL,
            CONSTRAINT "FK_ProjectFiles_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectFileLocations_ProjectId" ON "ProjectFileLocations" ("ProjectId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectFiles_FileLocationId" ON "ProjectFiles" ("FileLocationId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectFiles_MailMessageId" ON "ProjectFiles" ("MailMessageId")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectFiles_ProjectId_SourceKind_SourceReference" ON "ProjectFiles" ("ProjectId", "SourceKind", "SourceReference")
        """,
    ];

    public static void EnsureTables(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite())
            return;
        var wasOpen = db.Database.GetDbConnection().State == ConnectionState.Open;
        if (!wasOpen)
            db.Database.OpenConnection();
        try
        {
            EnsureTables(db.Database.GetDbConnection());
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    public static void EnsureTables(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var transaction = connection.BeginTransaction();
        foreach (var sql in Statements)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
