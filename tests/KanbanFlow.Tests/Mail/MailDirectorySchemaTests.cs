using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Mail;

public sealed class MailDirectorySchemaTests
{
    private static readonly string[] DirectoryTables = ["Companies", "People", "PersonAddresses", "MessageParticipants", "ProjectTies"];

    [Fact]
    public void Statements_AreTheEfModelsOwnDdlWithIfNotExists()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var script = db.Database.GenerateCreateScript();
        var efStatements = script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => DirectoryTables.Any(t => IsTableOrIndex(s, t)))
            .Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var patcher = MailDirectorySchema.Statements.Select(s => Normalize(s.Replace(" IF NOT EXISTS", ""))).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(efStatements.Order(), patcher.Order());
    }

    [Fact]
    public async Task EnsureTables_UpgradesADatabaseFromBeforeTheDirectoryAndIsIdempotent()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Kept", Company = "Example University" });
            await db.SaveChangesAsync();
            projectId = await db.Projects.Select(p => p.Id).SingleAsync();
            // A database from before KF-39 has the mail tables but none of the directory tables.
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE "ProjectTies"; DROP TABLE "MessageParticipants"; DROP TABLE "PersonAddresses";
                DROP TABLE "People"; DROP TABLE "Companies";
                """);
        }

        await using (var db = factory.CreateDbContext())
        {
            MailSchema.EnsureTables(db);
            MailDirectorySchema.EnsureTables(db);
            MailDirectorySchema.EnsureTables(db);
        }

        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync();
            Assert.Equal("Example University", project.Company);
            var company = new Company { Name = "Example University", NameKey = "example university", Domains = "example.edu", DomainKeys = "|example.edu|" };
            var person = new Person { Name = "Jordan Ellis", NameKey = "jordan ellis", Company = company };
            person.Addresses.Add(new PersonAddress { Address = "jordan.ellis@example.edu", Domain = "example.edu" });
            db.People.Add(person);
            await db.SaveChangesAsync();
            db.ProjectTies.Add(new ProjectTie { ProjectId = projectId, PersonId = person.Id });
            db.ProjectTies.Add(new ProjectTie { ProjectId = projectId, CompanyId = company.Id });
            await db.SaveChangesAsync();
            var indexes = await db.Database.SqlQueryRaw<string>(
                "SELECT name AS Value FROM sqlite_master WHERE type = 'index' AND (name LIKE 'IX_People%' OR name LIKE 'IX_ProjectTies%' OR name LIKE 'IX_PersonAddresses%')")
                .ToListAsync();
            Assert.Contains("IX_PersonAddresses_Address", indexes);
            Assert.Contains("IX_ProjectTies_ProjectId_PersonId", indexes);
        }

        await using (var db = factory.CreateDbContext())
        {
            // A tie names a person or a company, never both and never neither.
            await Assert.ThrowsAsync<DbUpdateException>(async () =>
            {
                db.ProjectTies.Add(new ProjectTie { ProjectId = projectId });
                await db.SaveChangesAsync();
            });
        }

        await using (var db = factory.CreateDbContext())
        {
            // An address belongs to one person.
            var other = new Person { Name = "Someone", NameKey = "someone" };
            other.Addresses.Add(new PersonAddress { Address = "jordan.ellis@example.edu", Domain = "example.edu" });
            db.People.Add(other);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using (var db = factory.CreateDbContext())
        {
            // Removing a company keeps its people, without the company; removing the project removes its ties.
            db.Companies.Remove(await db.Companies.SingleAsync());
            await db.SaveChangesAsync();
            Assert.Null((await db.People.SingleAsync()).CompanyId);
            db.Projects.Remove(await db.Projects.SingleAsync());
            await db.SaveChangesAsync();
            Assert.Equal(0, await db.ProjectTies.CountAsync());
            Assert.Equal(1, await db.People.CountAsync());
        }
    }

    private static bool IsTableOrIndex(string statement, string table) =>
        statement.StartsWith($"CREATE TABLE \"{table}\"", StringComparison.Ordinal)
        || (statement.Contains("INDEX", StringComparison.Ordinal) && statement.Contains($"ON \"{table}\"", StringComparison.Ordinal));

    private static string Normalize(string statement) =>
        string.Join(' ', statement.Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
}
