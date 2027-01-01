using KanbanFlow.Data;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class FleetPhaseEventSchemaTests
{
    [Fact]
    public async Task LegacyPatch_CanRunTwice_AndMatchesFreshSchema()
    {
        await using var legacy = NewDatabase();
        await legacy.Database.OpenConnectionAsync();
        await legacy.Database.ExecuteSqlRawAsync("""
            CREATE TABLE Tasks (Id INTEGER NOT NULL PRIMARY KEY, Name TEXT NOT NULL);
            INSERT INTO Tasks VALUES (7, 'Existing card');
            """);
        FleetPhaseEventSchema.EnsureSchema(legacy);
        FleetPhaseEventSchema.EnsureSchema(legacy);
        Assert.Equal("Existing card", await legacy.Database.SqlQueryRaw<string>(
            "SELECT Name AS Value FROM Tasks WHERE Id = 7").SingleAsync());

        await using var fresh = NewDatabase();
        await fresh.Database.OpenConnectionAsync();
        await fresh.Database.EnsureCreatedAsync();
        foreach (var sql in new[]
        {
            "SELECT * FROM pragma_table_info('FleetPhaseEvents') ORDER BY cid",
            "SELECT * FROM pragma_foreign_key_list('FleetPhaseEvents') ORDER BY id, seq",
            """
            SELECT i.name, i."unique", i.origin, i.partial, x.*
            FROM pragma_index_list('FleetPhaseEvents') i, pragma_index_xinfo(i.name) x
            ORDER BY i.name, x.seqno
            """
        })
        {
            var expected = await RowsAsync(fresh, sql);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, await RowsAsync(legacy, sql));
        }
    }

    private static AppDbContext NewDatabase() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);

    private static async Task<List<string>> RowsAsync(AppDbContext db, string sql)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join("|", values));
        }
        return rows;
    }
}
