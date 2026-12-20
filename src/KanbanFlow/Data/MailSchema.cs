using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// Additive startup schema for the mail tables (KF-37) on databases created before them. The DDL is
/// the EF-generated DDL for <see cref="MailModelConfiguration"/> with IF NOT EXISTS added, so fresh and
/// upgraded databases get identical tables. It creates tables and indexes, and adds the columns
/// introduced later (<see cref="AddedColumns"/>); it never rewrites existing rows.
/// </summary>
public static class MailSchema
{
    /// <summary>
    /// Columns added after a mail table first shipped, for tables created without them (KF-40, KF-43),
    /// with the same definition as the EF DDL below. SQLite appends an added column, so the model
    /// declares each one last, in this order, and a fresh table matches.
    /// </summary>
    internal static readonly (string Table, string Column, string Definition)[] AddedColumns =
    [
        ("MailAccounts", "AiReadingEnabled", "INTEGER NOT NULL DEFAULT (1)"),
        ("MailAccounts", "ProviderSettings", "TEXT NULL"),
        ("MailInsights", "DismissedSuggestions", "TEXT NULL"),
    ];

    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS "MailAccounts" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailAccounts" PRIMARY KEY AUTOINCREMENT,
            "Provider" INTEGER NOT NULL,
            "Address" TEXT NOT NULL,
            "DisplayName" TEXT NULL,
            "OwnAddresses" TEXT NULL,
            "ProtectedCredential" TEXT NULL,
            "ConnectedAtUtc" TEXT NULL,
            "SyncState" TEXT NULL,
            "LastSyncedAtUtc" TEXT NULL,
            "LastSyncError" TEXT NULL,
            "LastSyncSummary" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            "AiReadingEnabled" INTEGER NOT NULL DEFAULT (1),
            "ProviderSettings" TEXT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailAiPrompts" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailAiPrompts" PRIMARY KEY AUTOINCREMENT,
            "Version" INTEGER NOT NULL,
            "Text" TEXT NOT NULL,
            "Actor" TEXT NULL,
            "CreatedAt" TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailConversations" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailConversations" PRIMARY KEY AUTOINCREMENT,
            "Subject" TEXT NOT NULL,
            "SubjectKey" TEXT NOT NULL,
            "FirstMessageAt" TEXT NOT NULL,
            "LastMessageAt" TEXT NOT NULL,
            "MessageCount" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailMessages" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailMessages" PRIMARY KEY AUTOINCREMENT,
            "MessageIdHeader" TEXT NULL,
            "ContentHash" TEXT NOT NULL,
            "InReplyTo" TEXT NULL,
            "References" TEXT NULL,
            "Subject" TEXT NOT NULL,
            "FromAddress" TEXT NULL,
            "FromName" TEXT NULL,
            "SenderAddress" TEXT NULL,
            "ToJson" TEXT NOT NULL,
            "CcJson" TEXT NOT NULL,
            "ReplyToJson" TEXT NULL,
            "ParticipantsKey" TEXT NOT NULL,
            "SentAt" TEXT NOT NULL,
            "Snippet" TEXT NULL,
            "BodyText" TEXT NULL,
            "BodyHtml" TEXT NULL,
            "Kind" INTEGER NOT NULL,
            "KindDetailsJson" TEXT NULL,
            "ActorName" TEXT NULL,
            "ActorAddress" TEXT NULL,
            "ActorVia" TEXT NULL,
            "AttachmentCount" INTEGER NOT NULL,
            "RawPath" TEXT NOT NULL,
            "RawSize" INTEGER NOT NULL,
            "ConversationId" INTEGER NULL,
            "ImportedAt" TEXT NOT NULL,
            CONSTRAINT "FK_MailMessages_MailConversations_ConversationId" FOREIGN KEY ("ConversationId") REFERENCES "MailConversations" ("Id") ON DELETE SET NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "ProjectMailAccounts" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectMailAccounts" PRIMARY KEY AUTOINCREMENT,
            "ProjectId" INTEGER NOT NULL,
            "MailAccountId" INTEGER NOT NULL,
            "Labels" TEXT NULL,
            "StartDate" TEXT NULL,
            "ParticipantFilter" TEXT NULL,
            "AllMailBelongsToProject" INTEGER NOT NULL,
            "SyncEnabled" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_ProjectMailAccounts_MailAccounts_MailAccountId" FOREIGN KEY ("MailAccountId") REFERENCES "MailAccounts" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_ProjectMailAccounts_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailAttachments" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailAttachments" PRIMARY KEY AUTOINCREMENT,
            "MailMessageId" INTEGER NOT NULL,
            "FileName" TEXT NOT NULL,
            "ContentType" TEXT NULL,
            "Size" INTEGER NOT NULL,
            "ContentId" TEXT NULL,
            "IsInline" INTEGER NOT NULL,
            "StoredPath" TEXT NOT NULL,
            "Sha256" TEXT NOT NULL,
            CONSTRAINT "FK_MailAttachments_MailMessages_MailMessageId" FOREIGN KEY ("MailMessageId") REFERENCES "MailMessages" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailInsights" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailInsights" PRIMARY KEY AUTOINCREMENT,
            "MailMessageId" INTEGER NULL,
            "MailConversationId" INTEGER NULL,
            "Status" INTEGER NOT NULL,
            "PromptVersion" INTEGER NOT NULL,
            "Model" TEXT NULL,
            "InputHash" TEXT NULL,
            "ResultJson" TEXT NULL,
            "Summary" TEXT NULL,
            "Error" TEXT NULL,
            "Attempts" INTEGER NOT NULL,
            "NextAttemptAt" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            "DismissedSuggestions" TEXT NULL,
            CONSTRAINT "FK_MailInsights_MailConversations_MailConversationId" FOREIGN KEY ("MailConversationId") REFERENCES "MailConversations" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MailInsights_MailMessages_MailMessageId" FOREIGN KEY ("MailMessageId") REFERENCES "MailMessages" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailMessageSources" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailMessageSources" PRIMARY KEY AUTOINCREMENT,
            "MailMessageId" INTEGER NOT NULL,
            "MailAccountId" INTEGER NOT NULL,
            "ProviderMessageId" TEXT NOT NULL,
            "ProviderThreadId" TEXT NULL,
            "Labels" TEXT NULL,
            "WebLink" TEXT NULL,
            "Direction" INTEGER NOT NULL,
            "ImportedAt" TEXT NOT NULL,
            CONSTRAINT "FK_MailMessageSources_MailAccounts_MailAccountId" FOREIGN KEY ("MailAccountId") REFERENCES "MailAccounts" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MailMessageSources_MailMessages_MailMessageId" FOREIGN KEY ("MailMessageId") REFERENCES "MailMessages" ("Id") ON DELETE CASCADE
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "MailLinks" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_MailLinks" PRIMARY KEY AUTOINCREMENT,
            "ProjectId" INTEGER NOT NULL,
            "MailMessageId" INTEGER NULL,
            "MailConversationId" INTEGER NULL,
            "FeatureId" INTEGER NULL,
            "TaskItemId" INTEGER NULL,
            "State" INTEGER NOT NULL,
            "Source" INTEGER NOT NULL,
            "Confidence" REAL NULL,
            "Evidence" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_MailLinks_Features_FeatureId" FOREIGN KEY ("FeatureId") REFERENCES "Features" ("Id") ON DELETE SET NULL,
            CONSTRAINT "FK_MailLinks_MailConversations_MailConversationId" FOREIGN KEY ("MailConversationId") REFERENCES "MailConversations" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MailLinks_MailMessages_MailMessageId" FOREIGN KEY ("MailMessageId") REFERENCES "MailMessages" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MailLinks_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_MailLinks_Tasks_TaskItemId" FOREIGN KEY ("TaskItemId") REFERENCES "Tasks" ("Id") ON DELETE SET NULL
        )
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailAccounts_Address" ON "MailAccounts" ("Address")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailAiPrompts_Version" ON "MailAiPrompts" ("Version")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailAttachments_MailMessageId" ON "MailAttachments" ("MailMessageId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailConversations_LastMessageAt" ON "MailConversations" ("LastMessageAt")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailConversations_SubjectKey" ON "MailConversations" ("SubjectKey")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailInsights_MailConversationId" ON "MailInsights" ("MailConversationId") WHERE "MailConversationId" IS NOT NULL
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailInsights_MailMessageId" ON "MailInsights" ("MailMessageId") WHERE "MailMessageId" IS NOT NULL
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailInsights_Status_NextAttemptAt" ON "MailInsights" ("Status", "NextAttemptAt")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_FeatureId" ON "MailLinks" ("FeatureId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_MailConversationId" ON "MailLinks" ("MailConversationId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_MailMessageId" ON "MailLinks" ("MailMessageId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_ProjectId_MailConversationId" ON "MailLinks" ("ProjectId", "MailConversationId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_ProjectId_MailMessageId" ON "MailLinks" ("ProjectId", "MailMessageId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailLinks_TaskItemId" ON "MailLinks" ("TaskItemId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailMessages_ContentHash" ON "MailMessages" ("ContentHash")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailMessages_ContentHash_NoMessageId" ON "MailMessages" ("ContentHash") WHERE "MessageIdHeader" IS NULL
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailMessages_ConversationId" ON "MailMessages" ("ConversationId")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailMessages_MessageIdHeader" ON "MailMessages" ("MessageIdHeader") WHERE "MessageIdHeader" IS NOT NULL
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailMessages_SentAt" ON "MailMessages" ("SentAt")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_MailMessageSources_MailAccountId_ProviderMessageId" ON "MailMessageSources" ("MailAccountId", "ProviderMessageId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailMessageSources_MailAccountId_ProviderThreadId" ON "MailMessageSources" ("MailAccountId", "ProviderThreadId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_MailMessageSources_MailMessageId" ON "MailMessageSources" ("MailMessageId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProjectMailAccounts_MailAccountId" ON "ProjectMailAccounts" ("MailAccountId")
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectMailAccounts_ProjectId_MailAccountId" ON "ProjectMailAccounts" ("ProjectId", "MailAccountId")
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
        // Columns added after a table first shipped, for databases made by an earlier build.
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
