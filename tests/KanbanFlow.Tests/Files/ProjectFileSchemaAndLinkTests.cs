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

    [Theory]
    [InlineData("https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQr/edit?usp=sharing", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://docs.google.com/spreadsheets/d/1AbCdEfGhIjKlMnOpQr/edit#gid=0", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOpQr/view", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/open?id=1AbCdEfGhIjKlMnOpQr", "google:1AbCdEfGhIjKlMnOpQr", false)]
    [InlineData("https://drive.google.com/drive/u/0/folders/1FoLdErIdAbCdEf", "google:1FoLdErIdAbCdEf", true)]
    [InlineData("https://contoso.sharepoint.com/:w:/s/registrar/EaBcDeF?e=1", "microsoft:https://contoso.sharepoint.com/:w:/s/registrar/EaBcDeF", false)]
    [InlineData("https://contoso.sharepoint.com/:f:/s/registrar/EfOlDeR?e=2", "microsoft:https://contoso.sharepoint.com/:f:/s/registrar/EfOlDeR", true)]
    [InlineData("https://1drv.ms/w/s!AbCdEf", "microsoft:https://1drv.ms/w/s!AbCdEf", false)]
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
