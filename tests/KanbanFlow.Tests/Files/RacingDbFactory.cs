using System.Data.Common;
using KanbanFlow.Data;
using KanbanFlow.Models.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// A context factory over a test database where, the next time a context is about to save new workspace
/// files, another writer lists a file first and commits (test double: test project only). This is the
/// overlap of two gatherings, or of a gathering and a person adding the same link: both read the file
/// as not listed, and the later save meets the unique index.
/// </summary>
internal sealed class RacingDbFactory(SqliteTestFactory inner) : IDbContextFactory<AppDbContext>
{
    private readonly Racer _racer = new(inner);

    /// <summary>The file the other writer lists, once, just before the next save of new files begins its transaction.</summary>
    public ProjectFile? ListFirst
    {
        get => _racer.File;
        set => _racer.File = value;
    }

    public bool Raced => _racer.Raced;

    public AppDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>(inner.Options).AddInterceptors(_racer).Options);

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());

    private sealed class Racer(SqliteTestFactory inner) : DbTransactionInterceptor
    {
        public ProjectFile? File { get; set; }
        public bool Raced { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (File is { } first && eventData.Context is AppDbContext db
                && db.ChangeTracker.Entries<ProjectFile>().Any(e => e.State == EntityState.Added))
            {
                File = null;
                // The other writer: its own context, without this interceptor, committed before this save starts.
                await using var other = new AppDbContext(inner.Options);
                other.ProjectFiles.Add(first);
                await other.SaveChangesAsync(cancellationToken);
                Raced = true;
            }
            return result;
        }
    }
}
