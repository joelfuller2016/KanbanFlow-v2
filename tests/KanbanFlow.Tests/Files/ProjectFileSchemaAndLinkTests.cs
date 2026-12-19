using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Files;
using KanbanFlow.Services.Files;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Files;

public sealed class ProjectFileSchemaAndLinkTests
{
    private static readonly string[] FileTables = ["ProjectFileLocations", "ProjectFiles"];

    [Fact]
    public void Statements_AreTheEfModelsOwnDdlWithIfNotExists()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var efStatements = db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => FileTables.Any(t => IsTableOrIndex(s, t))).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var patcher = ProjectFileSchema.Statements.Select(s => Normalize(s.Replace(" IF NOT EXISTS", ""))).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(efStatements.Order(), patcher.Order());
    }

    [Fact]
    public async Task EnsureTables_UpgradesADatabaseFromBeforeTheWorkspaceAndIsIdempotent()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Kept" });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""DROP TABLE "ProjectFiles"; DROP TABLE "ProjectFileLocations";""");
        }
        await using (var db = factory.CreateDbContext())
        {
            ProjectFileSchema.EnsureTables(db);
            ProjectFileSchema.EnsureTables(db);
        }
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync();
            var location = new ProjectFileLocation { ProjectId = project.Id, Kind = FileLocationKind.HostFolder, Name = "Files", RootReference = "Files", IsDefault = true };
            db.ProjectFileLocations.Add(location);
            await db.SaveChangesAsync();
            db.ProjectFiles.Add(new ProjectFile
            {
                ProjectId = project.Id, Title = "a.txt", SourceKind = ProjectFileSource.Upload, SourceReference = "upload:1:a.txt", FileLocationId = location.Id
            });
            await db.SaveChangesAsync();
            // The same source twice in one project is refused by the unique index.
            db.ProjectFiles.Add(new ProjectFile { ProjectId = project.Id, Title = "b.txt", SourceKind = ProjectFileSource.Upload, SourceReference = "upload:1:a.txt" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task EnsureTables_AddsTheSavedCopyColumnsToAProjectFilesTableFromAnEarlierBuild_AndKeepsItsRows()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Kept" });
            await db.SaveChangesAsync();
            // The ProjectFiles table as the first KF-41 build made it, before the saved-copy columns.
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE "ProjectFiles";
                CREATE TABLE "ProjectFiles" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_ProjectFiles" PRIMARY KEY AUTOINCREMENT,
                    "ProjectId" INTEGER NOT NULL, "Title" TEXT NOT NULL, "MimeType" TEXT NULL, "Size" INTEGER NULL,
                    "SourceKind" INTEGER NOT NULL, "SourceReference" TEXT NOT NULL, "SourceUrl" TEXT NULL, "MailMessageId" INTEGER NULL,
                    "SharedByName" TEXT NULL, "SharedByAddress" TEXT NULL, "SharedAt" TEXT NULL, "FileLocationId" INTEGER NULL,
                    "StoredReference" TEXT NULL, "StoredUrl" TEXT NULL, "Access" INTEGER NOT NULL, "AccessDetail" TEXT NULL,
                    "LastCheckedAt" TEXT NULL, "CreatedAt" TEXT NOT NULL, "UpdatedAt" TEXT NOT NULL,
                    CONSTRAINT "FK_ProjectFiles_ProjectFileLocations_FileLocationId" FOREIGN KEY ("FileLocationId") REFERENCES "ProjectFileLocations" ("Id") ON DELETE SET NULL,
                    CONSTRAINT "FK_ProjectFiles_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE);
                INSERT INTO "ProjectFiles" ("ProjectId", "Title", "SourceKind", "SourceReference", "Access", "CreatedAt", "UpdatedAt")
                SELECT "Id", 'kept.txt', 3, 'web:https://example.com/kept', 0, '2026-12-01 00:00:00', '2026-12-01 00:00:00' FROM "Projects";
                """);
        }

        await using (var db = factory.CreateDbContext())
        {
            ProjectFileSchema.EnsureTables(db);
            ProjectFileSchema.EnsureTables(db);
        }

        await using (var db = factory.CreateDbContext())
        {
            var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('ProjectFiles')").ToListAsync();
            Assert.Equal(["StoredName", "StoredMimeType", "StoredSize"], columns.TakeLast(3));
            var kept = await db.ProjectFiles.SingleAsync();
            Assert.Equal(("kept.txt", null), (kept.Title, kept.StoredName));
            kept.StoredName = "kept.pdf";
            kept.StoredMimeType = "application/pdf";
            kept.StoredSize = 12;
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
            Assert.Equal(("kept.pdf", "application/pdf", 12L), ((await db.ProjectFiles.SingleAsync()).StoredName,
                (await db.ProjectFiles.SingleAsync()).StoredMimeType, (await db.ProjectFiles.SingleAsync()).StoredSize!.Value));
    }

    [Fact]
    public void AddedColumns_AreDeclaredInTheModelSoAFreshTableHasThem()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        foreach (var (table, column, _) in ProjectFileSchema.AddedColumns)
        {
            var entity = db.Model.GetEntityTypes().Single(e => e.GetTableName() == table);
            Assert.Contains(entity.GetProperties(), p => p.GetColumnName() == column);
        }
    }

    [Theory]
    [InlineData("https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQr/edit?usp=sharing", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://docs.google.com/spreadsheets/d/1AbCdEfGhIjKlMnOpQr/edit#gid=0", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOpQr/view", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/open?id=1AbCdEfGhIjKlMnOpQr", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/drive/u/0/folders/1FoLdErIdAbCdEf", "google:1FoLdErIdAbCdEf", true)]
    [InlineData("https://contoso.sharepoint.com/:w:/s/registrar/EaBcDeF?e=1", "microsoft:https://contoso.sharepoint.com/:w:/s/registrar/EaBcDeF", false)]
    [InlineData("https://contoso.sharepoint.com/:f:/s/registrar/EfOlDeR?e=2", "microsoft:https://contoso.sharepoint.com/:f:/s/registrar/EfOlDeR", true)]
    [InlineData("https://1drv.ms/w/s!AbCdEf", "microsoft:https://1drv.ms/w/s!AbCdEf", false)]
    // The query can name the file: those parameters stay, sorted; view and tracking parameters go.
    [InlineData("https://onedrive.live.com/?cid=ABC123&id=ABC123%21105&authkey=%21AkEy", "microsoft:https://onedrive.live.com/?cid=ABC123&id=ABC123%21105", false)]
    [InlineData("https://onedrive.live.com/?id=ABC123%21105&cid=ABC123&wdOrigin=OUTLOOK", "microsoft:https://onedrive.live.com/?cid=ABC123&id=ABC123%21105", false)]
    [InlineData("https://contoso.sharepoint.com/sites/registrar/_layouts/15/Doc.aspx?sourcedoc=%7B1A2B3C%7D&file=Plan.docx&action=default&mobileredirect=true&cid=9f8e",
        "microsoft:https://contoso.sharepoint.com/sites/registrar/_layouts/15/Doc.aspx?file=Plan.docx&sourcedoc=%7B1A2B3C%7D", false)]
    public void Classify_KeysCloudLinksByTheirFile(string url, string reference, bool isFolder)
    {
        var link = FileLinkFinder.Classify(url);

        Assert.NotNull(link);
        Assert.Equal((reference, isFolder), (link.Reference, link.IsFolder));
    }

    [Theory]
    [InlineData("http://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQr/edit")]
    [InlineData("https://docs.google.com/document/d/short/edit")]
    [InlineData("https://www.google.com/search?q=docs")]
    [InlineData("https://example.com/report.pdf")]
    public void Classify_IgnoresEverythingElse(string url) => Assert.Null(FileLinkFinder.Classify(url));

    [Fact]
    public void Find_KeepsOneDriveFilesApartThatDifferOnlyInTheirQuery_AndOneFileTrackedTwoWaysTogether()
    {
        var found = FileLinkFinder.Find(
            "One: https://onedrive.live.com/?cid=ABC123&id=ABC123%21105\n"
            + "Two: https://onedrive.live.com/?cid=ABC123&id=ABC123%21106&e=x1\n"
            + "One again: https://onedrive.live.com/?id=ABC123%21105&cid=ABC123&wdOrigin=OUTLOOK", null);

        Assert.Equal(["microsoft:https://onedrive.live.com/?cid=ABC123&id=ABC123%21105", "microsoft:https://onedrive.live.com/?cid=ABC123&id=ABC123%21106"],
            found.Select(f => f.Reference));
    }

    [Fact]
    public void Find_ReadsTextAndHtml_OnceEach_WithTheLinkText()
    {
        var found = FileLinkFinder.Find(
            "Doc: https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQr/edit.\nAgain (https://drive.google.com/open?id=1AbCdEfGhIjKlMnOpQr)",
            "<p><a href=\"https://contoso.sharepoint.com/:x:/s/finance/EbUdGeT?e=3&amp;at=9\">Budget <b>2027</b></a></p>");

        Assert.Equal(2, found.Count);
        Assert.Equal("https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQr/edit", found[0].Url);
        Assert.Null(found[0].Title);
        Assert.Equal(("Budget 2027", "https://contoso.sharepoint.com/:x:/s/finance/EbUdGeT?e=3&at=9"), (found[1].Title, found[1].Url));
    }

    private static bool IsTableOrIndex(string statement, string table) =>
        statement.StartsWith($"CREATE TABLE \"{table}\"", StringComparison.Ordinal)
        || (statement.Contains("INDEX", StringComparison.Ordinal) && statement.Contains($"ON \"{table}\"", StringComparison.Ordinal));

    private static string Normalize(string statement) =>
        string.Join(' ', statement.Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
}
