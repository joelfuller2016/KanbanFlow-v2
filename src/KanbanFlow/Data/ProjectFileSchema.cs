using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup schema for the Files workspace tables (KF-41) on databases created before them:
/// the EF-generated DDL for <see cref="ProjectFileModelConfiguration"/> with IF NOT EXISTS added, and
/// the columns added later (<see cref="AddedColumns"/>); it never rewrites existing rows.
/// </summary>
public static class ProjectFileSchema
{
    /// <summary>
    /// Columns added after a Files table was first created, for tables made by an earlier build, with the
    /// same definition as the EF DDL below. SQLite appends an added column, so the model declares each
    /// one last, in this order, and a fresh table matches.
    /// </summary>
    internal static readonly (string Table, string Column, string Definition)[] AddedColumns =
    [
        ("ProjectFiles", "StoredName", "TEXT NULL"),
        ("ProjectFiles", "StoredMimeType", "TEXT NULL"),
        ("ProjectFiles", "StoredSize", "INTEGER NULL"),
    ];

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
            "StoredName" TEXT NULL,
            "StoredMimeType" TEXT NULL,
            "StoredSize" INTEGER NULL,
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
        foreach (var (table, column, definition) in AddedColumns)
            EnsureColumn(connection, transaction, table, column, definition);
        transaction.Commit();
    }

    private static void EnsureColumn(DbConnection connection, DbTransaction transaction, string table, string column, string definition)
    {
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column";
        var tableParameter = check.CreateParameter();
        tableParameter.ParameterName = "$table";
        tableParameter.Value = table;
        check.Parameters.Add(tableParameter);
        var columnParameter = check.CreateParameter();
        columnParameter.ParameterName = "$column";
        columnParameter.Value = column;
        check.Parameters.Add(columnParameter);
        if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0) return;
        using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        // Table, column and definition come from the fixed list above, never from input.
        alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}";
        alter.ExecuteNonQuery();
    }
}
