using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Mail;

public sealed class MailSchemaTests
{
    private static readonly string[] MailTables =
        ["MailAccounts", "ProjectMailAccounts", "MailConversations", "MailMessages", "MailMessageSources", "MailAttachments", "MailLinks", "MailInsights", "MailAiPrompts"];

    [Fact]
    public void Statements_AreTheEfModelsOwnDdlWithIfNotExists()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var script = db.Database.GenerateCreateScript();
        var efStatements = script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => MailTables.Any(t => IsMailIndexOrTable(s, t)))
            .Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var patcher = MailSchema.Statements.Select(s => Normalize(s.Replace(" IF NOT EXISTS", ""))).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(efStatements.Order(), patcher.Order());
    }

    [Fact]
    public async Task EnsureTables_UpgradesADatabaseFromBeforeMailAndIsIdempotent()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Kept" });
            await db.SaveChangesAsync();
            projectId = await db.Projects.Select(p => p.Id).SingleAsync();
            // A database created before KF-37 has none of the mail tables.
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE "MailInsights"; DROP TABLE "MailAiPrompts"; DROP TABLE "MailLinks"; DROP TABLE "MailAttachments"; DROP TABLE "MailMessageSources"; DROP TABLE "MailMessages";
                DROP TABLE "MailConversations"; DROP TABLE "ProjectMailAccounts"; DROP TABLE "MailAccounts";
                """);
        }

        await using (var db = factory.CreateDbContext())
        {
            MailSchema.EnsureTables(db);
            MailSchema.EnsureTables(db);
        }

        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal("Kept", (await db.Projects.SingleAsync()).Name);
            var account = new MailAccount { Address = "projects@example.com" };
            db.MailAccounts.Add(account);
            db.ProjectMailAccounts.Add(new ProjectMailAccount { ProjectId = projectId, MailAccount = account });
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.ProjectMailAccounts.CountAsync());
            var indexes = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'index' AND name LIKE 'IX_Mail%'").ToListAsync();
            Assert.Contains("IX_MailMessages_MessageIdHeader", indexes);
            Assert.Contains("IX_MailMessageSources_MailAccountId_ProviderMessageId", indexes);
            // Deleting the project removes its bindings, not the account.
            db.Projects.Remove(await db.Projects.SingleAsync());
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(0, await db.ProjectMailAccounts.CountAsync());
            Assert.Equal(1, await db.MailAccounts.CountAsync());
        }
    }

    [Fact]
    public async Task EnsureTables_AddsColumnsThatAnEarlierMailBuildLacked()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.MailAccounts.Add(new MailAccount { Address = "kept@example.com" });
            await db.SaveChangesAsync();
            // A KF-37 database: MailAccounts without the AI switch.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"MailAccounts\" DROP COLUMN \"AiReadingEnabled\"");
        }

        await using (var db = factory.CreateDbContext())
        {
            MailSchema.EnsureTables(db);
            MailSchema.EnsureTables(db);
        }

        await using (var db = factory.CreateDbContext())
        {
            var account = await db.MailAccounts.SingleAsync();
            Assert.Equal("kept@example.com", account.Address);
            Assert.True(account.AiReadingEnabled);
        }
    }

    [Fact]
    public async Task EnsureTables_AddsProviderSettingsToAMailAccountsTableFromKf37AndKeepsItsRows()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            // The KF-37 MailAccounts table, before KF-40 and KF-43 added their columns. Later mail tables
            // keep foreign keys to the tables dropped here, so foreign keys are off on this connection.
            await db.Database.ExecuteSqlRawAsync("""
                PRAGMA foreign_keys = OFF;
                DROP TABLE "MailAttachments"; DROP TABLE "MailMessageSources"; DROP TABLE "MailMessages";
                DROP TABLE "MailConversations"; DROP TABLE "ProjectMailAccounts"; DROP TABLE "MailAccounts";
                CREATE TABLE "MailAccounts" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_MailAccounts" PRIMARY KEY AUTOINCREMENT,
                    "Provider" INTEGER NOT NULL, "Address" TEXT NOT NULL, "DisplayName" TEXT NULL, "OwnAddresses" TEXT NULL,
                    "ProtectedCredential" TEXT NULL, "ConnectedAtUtc" TEXT NULL, "SyncState" TEXT NULL, "LastSyncedAtUtc" TEXT NULL,
                    "LastSyncError" TEXT NULL, "LastSyncSummary" TEXT NULL, "CreatedAt" TEXT NOT NULL, "UpdatedAt" TEXT NOT NULL);
                INSERT INTO "MailAccounts" ("Provider", "Address", "CreatedAt", "UpdatedAt")
                VALUES (0, 'kept@example.com', '2026-12-01 00:00:00', '2026-12-01 00:00:00');
                """);
        }

        await using (var db = factory.CreateDbContext())
        {
            MailSchema.EnsureTables(db);
            MailSchema.EnsureTables(db);
        }

        await using (var db = factory.CreateDbContext())
        {
            var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('MailAccounts')").ToListAsync();
            Assert.Single(columns, c => c == "ProviderSettings");
            var kept = await db.MailAccounts.SingleAsync();
            Assert.Equal("kept@example.com", kept.Address);
            Assert.Null(kept.ProviderSettings);
            kept.ProviderSettings = "{\"imap\":{\"host\":\"imap.example.com\"}}";
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
            Assert.Contains("imap.example.com", (await db.MailAccounts.SingleAsync()).ProviderSettings);
    }

    [Fact]
    public void AddedColumns_AreDeclaredInTheModelSoAFreshTableHasThem()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        foreach (var (table, column, _) in MailSchema.AddedColumns)
        {
            var entity = db.Model.GetEntityTypes().Single(e => e.GetTableName() == table);
            Assert.Contains(entity.GetProperties(), p => p.GetColumnName() == column);
        }
    }

    private static bool IsMailIndexOrTable(string statement, string table) =>
        statement.StartsWith($"CREATE TABLE \"{table}\"", StringComparison.Ordinal)
        || (statement.Contains("INDEX", StringComparison.Ordinal) && statement.Contains($"ON \"{table}\"", StringComparison.Ordinal));

    private static string Normalize(string statement) =>
        string.Join(' ', statement.Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
}
