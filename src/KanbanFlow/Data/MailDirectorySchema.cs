using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup schema for the people and companies directory (KF-39) on databases created before
/// it. The DDL is the EF-generated DDL for <see cref="MailDirectoryModelConfiguration"/> with IF NOT
/// EXISTS added, so fresh and upgraded databases get identical tables. It creates tables and indexes
/// only; it never alters or rewrites existing rows. Run it after <see cref="MailSchema"/>, whose
/// tables these reference.
/// </summary>
public static class MailDirectorySchema
{
    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS "Companies" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_Companies" PRIMARY KEY AUTOINCREMENT,
            "Name" TEXT NOT NULL,
            "NameKey" TEXT NOT NULL,
            "Aliases" TEXT NULL,
            "AliasKeys" TEXT NULL,
            "Domains" TEXT NULL,
            "DomainKeys" TEXT NULL,
            "Status" INTEGER NOT NULL,
            "NameSetByUser" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "People" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_People" PRIMARY KEY AUTOINCREMENT,
            "Name" TEXT NOT NULL,
            "NameKey" TEXT NOT NULL,
            "Title" TEXT NULL,
            "Aliases" TEXT NULL,
            "AliasKeys" TEXT NULL,
            "CompanyId" INTEGER NULL,
            "Status" INTEGER NOT NULL,
            "NameMadeFromAddress" INTEGER NOT NULL,
            "NameSetByUser" INTEGER NOT NULL,
            "TitleSetByUser" INTEGER NOT NULL,
            "CompanySetByUser" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_People_Companies_CompanyId" FOREIGN KEY ("CompanyId") REFERENCES "Companies" ("Id") ON DELETE SET NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "PersonAddresses" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_PersonAddresses" PRIMARY KEY AUTOINCREMENT,
            "PersonId" INTEGER NOT NULL,
            "Address" TEXT NOT NULL,
            "Domain" TEXT NOT NULL,
            "Source" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_PersonAddresses_People_PersonId" FOREIGN KEY ("PersonId") REFERENCES "People" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "ProjectTies" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectTies" PRIMARY KEY AUTOINCREMENT,
            "ProjectId" INTEGER NOT NULL,
            "PersonId" INTEGER NULL,
            "CompanyId" INTEGER NULL,
            "CreatedAt" TEXT NOT NULL,
            CONSTRAINT "CK_ProjectTies_PersonOrCompany" CHECK (("PersonId" IS NULL) <> ("CompanyId" IS NULL)),
            CONSTRAINT "FK_ProjectTies_Companies_CompanyId" FOREIGN KEY ("CompanyId") REFERENCES "Companies" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_ProjectTies_People_PersonId" FOREIGN KEY ("PersonId") REFERENCES "People" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_ProjectTies_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MessageParticipants" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MessageParticipants" PRIMARY KEY AUTOINCREMENT,
            "MailMessageId" INTEGER NOT NULL,
            "Role" INTEGER NOT NULL,
            "Address" TEXT NOT NULL,
            "Name" TEXT NULL,
            "Via" TEXT NULL,
            "IsAutomated" INTEGER NOT NULL,
            "PersonId" INTEGER NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_MessageParticipants_MailMessages_MailMessageId" FOREIGN KEY ("MailMessageId") REFERENCES "MailMessages" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MessageParticipants_People_PersonId" FOREIGN KEY ("PersonId") REFERENCES "People" ("Id") ON DELETE SET NULL
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_Companies_NameKey" ON "Companies" ("NameKey")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MessageParticipants_MailMessageId_Role_Address" ON "MessageParticipants" ("MailMessageId", "Role", "Address")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MessageParticipants_PersonId" ON "MessageParticipants" ("PersonId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_People_CompanyId" ON "People" ("CompanyId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_People_NameKey" ON "People" ("NameKey")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_PersonAddresses_Address" ON "PersonAddresses" ("Address")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_PersonAddresses_Domain" ON "PersonAddresses" ("Domain")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_PersonAddresses_PersonId" ON "PersonAddresses" ("PersonId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectTies_CompanyId" ON "ProjectTies" ("CompanyId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectTies_PersonId" ON "ProjectTies" ("PersonId")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectTies_ProjectId_CompanyId" ON "ProjectTies" ("ProjectId", "CompanyId") WHERE "CompanyId" IS NOT NULL
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectTies_ProjectId_PersonId" ON "ProjectTies" ("ProjectId", "PersonId") WHERE "PersonId" IS NOT NULL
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
