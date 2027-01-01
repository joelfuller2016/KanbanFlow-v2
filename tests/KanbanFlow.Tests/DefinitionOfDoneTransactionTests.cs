using System.Data.Common;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests;

/// <summary>
/// Proves the Definition-of-Done gate's read and the status write are ONE serialized unit (#428).
/// </summary>
/// <remarks>
/// <para>
/// The gate reads <see cref="AcceptanceCriterion"/> rows and the status lands later at
/// <c>SaveChangesAsync</c>. Without a write lock spanning both, a concurrent criterion insert can
/// commit in between and <c>Done</c> persists against criteria the gate never saw — the task is
/// complete with an unmet criterion and nothing records that it happened.
/// </para>
/// <para>
/// These tests assert one specific invariant — both statements execute inside the <em>same open
/// transaction</em> — rather than trying to win a timing race. That choice is deliberate: per #347
/// a race test whose barrier timeout is also its success path cannot discriminate, so it passes
/// against a serialized and an unserialized subject alike. A span probe cannot do that: remove the
/// transaction and <see cref="DbCommand.Transaction"/> is null, which is directly observable.
/// </para>
/// <para>
/// ⚠️ <strong>What this does NOT prove.</strong> A shared transaction is necessary but not
/// sufficient for serialization: a <em>deferred</em> SQLite transaction would satisfy every
/// assertion here while still letting another connection reserve the writer slot after the
/// criteria read, so the subject would fail later on lock upgrade with SQLITE_BUSY. The
/// implementation relies on <c>BeginTransactionAsync()</c> issuing BEGIN IMMEDIATE (the provider
/// only defers when the caller passes <c>deferred: true</c>).
/// </para>
/// <para>
/// That immediacy <em>is</em> proven in this suite, just not by this file:
/// <c>TaskDependencyConcurrencyTests</c> (added by #415) drives a <c>DefaultTimeout=1</c>
/// SQLITE_BUSY probe against the <strong>same overload</strong>, showing the writer slot is
/// reserved up front rather than on upgrade. So the guarantee is covered and green; duplicating
/// that harness here would add a second copy of a hard-won rendezvous for no extra coverage.
/// What this file adds on top is the <em>span</em> — that the criteria read and the status write
/// sit inside one such transaction, which the sibling test does not assert.
/// </para>
/// <para>
/// Uses <see cref="SqliteFileTestFactory"/>, not <see cref="SqliteTestFactory"/>: the latter holds
/// one shared <c>:memory:</c> connection, and SQLite locking is per-connection, so anything written
/// against it is serialized by the connection rather than by the code under test (#344).
/// </para>
/// </remarks>
public sealed class DefinitionOfDoneTransactionTests
{
    /// <summary>
    /// Records, for every SQL statement touching acceptance criteria or the task row, which
    /// transaction (if any) it executed under.
    /// </summary>
    private sealed class GateSpanProbe : DbCommandInterceptor
    {
        private readonly Lock _lock = new();
        private readonly List<(string Kind, DbTransaction? Tx)> _observations = [];

        /// <summary>All SQL statements observed since the last <see cref="Reset"/>, in observation order.</summary>
        public IReadOnlyList<(string Kind, DbTransaction? Tx)> Observations
        {
            get { lock (_lock) return _observations.ToArray(); }
        }

        /// <summary>
        /// Discards everything observed so far. Called after seeding and after any set-up query,
        /// so the assertions see ONLY the method under test — otherwise a test's own preparatory
        /// SELECT (which legitimately runs outside a transaction) is indistinguishable from the
        /// subject failing to open one.
        /// </summary>
        public void Reset() { lock (_lock) _observations.Clear(); }

        private void Observe(DbCommand command)
        {
            var sql = command.CommandText;

            if (sql.Contains("ActivityEvents", StringComparison.OrdinalIgnoreCase)
                && sql.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("AuditInsert", command.Transaction));
                return;
            }

            // The gate's read: any SELECT against AcceptanceCriteria.
            if (sql.Contains("AcceptanceCriteria", StringComparison.OrdinalIgnoreCase)
                && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("CriteriaRead", command.Transaction));
                return;
            }

            if (sql.Contains("FleetTaskLeases", StringComparison.OrdinalIgnoreCase)
                && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("LeaseRead", command.Transaction));
                return;
            }

            // The status write: an UPDATE against Tasks.
            if (sql.Contains("UPDATE \"Tasks\"", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock) _observations.Add(("TaskUpdate", command.Transaction));
                return;
            }

            // The entity load at the top of the method. This is the discriminator for whether an
            // EXPLICIT transaction was opened: EF wraps SaveChanges in an implicit transaction of
            // its own, so a non-null Transaction on the UPDATE proves nothing. Only a transaction
            // that is already open at this first read can be one the method opened itself.
            if (sql.Contains("FROM \"Tasks\"", StringComparison.OrdinalIgnoreCase)
                && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                lock (_lock) _observations.Add(("TaskRead", command.Transaction));
        }

        /// <summary>Intercepts SELECT statements so the probe can classify and record the observed SQL.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        /// <summary>Intercepts UPDATE/INSERT/DELETE statements so the probe can classify and record the observed SQL.</summary>
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    private static int SeedTaskWithOneMetCriterion(SqliteFileTestFactory f)
    {
        using var db = f.CreateDbContext();
        var project = new Project { Name = "Proj" };
        var feature = new Feature { Name = "Feat", Project = project };
        var task = new TaskItem { Name = "Task", Feature = feature, Status = WorkStatus.InProgress };
        db.Add(task);
        db.SaveChanges();

        // Completed, so the transition SUCCEEDS — a refused transition never reaches the write,
        // and this test is about the read and the write sharing one transaction.
        db.AcceptanceCriteria.Add(new AcceptanceCriterion
        {
            TaskItemId = task.Id,
            Text = "done already",
            Completed = true,
            SortOrder = 0
        });
        db.SaveChanges();
        return task.Id;
    }

    /// <summary>
    /// Asserts the criteria read and the task update both ran, both inside a transaction, and
    /// inside the SAME one.
    /// </summary>
    private static void AssertGateAndWriteShareOneTransaction(GateSpanProbe probe)
    {
        var reads = probe.Observations.Where(o => o.Kind == "CriteriaRead").ToArray();
        var writes = probe.Observations.Where(o => o.Kind == "TaskUpdate").ToArray();

        Assert.NotEmpty(reads);   // guards against the probe silently matching nothing
        Assert.NotEmpty(writes);

        // The whole point: an unserialized implementation runs these with Transaction == null.
        Assert.All(reads, r => Assert.NotNull(r.Tx));
        Assert.All(writes, w => Assert.NotNull(w.Tx));

        // ...and the same transaction object, not merely two separate ones.
        var tx = reads[0].Tx;
        Assert.All(reads, r => Assert.Same(tx, r.Tx));
        Assert.All(writes, w => Assert.Same(tx, w.Tx));

        // The transaction must already be open at the FIRST entity load, not started later at
        // SaveChanges. EF opens an implicit transaction for SaveChanges, so without this the
        // assertions above could be satisfied by EF's own transaction rather than an explicit
        // span the method opened before its reads.
        var taskReads = probe.Observations.Where(o => o.Kind == "TaskRead").ToArray();
        Assert.NotEmpty(taskReads);
        Assert.All(taskReads, r => Assert.Same(tx, r.Tx));
    }

    /// <summary>The DoD gate reads AcceptanceCriteria and writes status atomically; a concurrent criterion insert cannot slip past the gate.</summary>
    [Fact]
    public async Task ChangeStatusAsync_ReadsCriteriaAndWritesStatus_InOneTransaction()
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);

        probe.Reset();
        await new TaskService(f).ChangeStatusAsync(id, WorkStatus.Done, "tester");

        AssertGateAndWriteShareOneTransaction(probe);
    }

    /// <summary>ToggleDoneAsync spans the same read-modify-write transaction as ChangeStatusAsync; the DoD gate cannot be defeated by a concurrent criterion insert here either.</summary>
    [Fact]
    public async Task ToggleDoneAsync_ReadsCriteriaAndWritesStatus_InOneTransaction()
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);

        probe.Reset();
        await new TaskService(f).ToggleDoneAsync(id, "tester");

        AssertGateAndWriteShareOneTransaction(probe);
    }

    /// <summary>UpdateAsync's status-change path runs the DoD gate inside the same transaction, closing the otherwise-unguarded bulk-update route to Done.</summary>
    [Fact]
    public async Task UpdateAsync_ReadsCriteriaAndWritesStatus_InOneTransaction()
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);

        probe.Reset();
        await new TaskService(f).UpdateAsync(id, new TaskUpdate(Status: WorkStatus.Done), "tester");

        AssertGateAndWriteShareOneTransaction(probe);
    }

    /// <summary>
    /// A non-Done status change checks the caller's lease and commits its audit under the
    /// same SQLite writer reservation. Only Done transitions read acceptance criteria.
    /// </summary>
    [Theory]
    [InlineData("tester")]
    [InlineData("pc:Dell/De-codex-1")]
    public async Task NonDoneTransition_ChecksLeaseAndWritesAuditWithoutRunningDoneGate(string actor)
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);
        var leases = new FleetLeaseStore(f, TimeProvider.System, new FleetAssignmentStore(f));
        await leases.AcquireAsync(id, new("pc:Dell", "De-codex-1"));

        probe.Reset();
        await new TaskService(f).ChangeStatusAsync(id, WorkStatus.Review, actor);

        var taskRead = probe.Observations.First(o => o.Kind == "TaskRead");
        Assert.NotNull(taskRead.Tx);
        var leaseReads = probe.Observations.Where(o => o.Kind == "LeaseRead").ToArray();
        Assert.NotEmpty(leaseReads);
        Assert.All(leaseReads, read => Assert.Same(taskRead.Tx, read.Tx));
        AssertAuditedWriteUsesReservedReadTransaction(probe);
        Assert.DoesNotContain(probe.Observations, o => o.Kind == "CriteriaRead");
    }

    /// <summary>A field-only edit loads without a transaction, skips acceptance criteria, then reserves the writer for its atomic audit.</summary>
    [Fact]
    public async Task UpdateAsync_FieldEdit_ReservesWriterForAuditWithoutRunningDoneGate()
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);

        probe.Reset();
        await new TaskService(f).UpdateAsync(id, new TaskUpdate(Name: "renamed"), "tester");

        var reads = probe.Observations.Where(o => o.Kind == "TaskRead").ToArray();
        Assert.NotEmpty(reads);
        Assert.Null(reads[0].Tx);
        AssertAuditedWriteUsesReservedReadTransaction(probe);
        Assert.DoesNotContain(probe.Observations, o => o.Kind == "CriteriaRead");
        Assert.Contains(probe.Observations, o => o.Kind == "TaskUpdate");
    }

    private static void AssertAuditedWriteUsesReservedReadTransaction(GateSpanProbe probe)
    {
        var reads = probe.Observations.Where(o => o.Kind == "TaskRead" && o.Tx is not null).ToArray();
        var writes = probe.Observations.Where(o => o.Kind == "TaskUpdate").ToArray();
        var audits = probe.Observations.Where(o => o.Kind == "AuditInsert").ToArray();
        Assert.NotEmpty(reads);
        Assert.NotEmpty(writes);
        Assert.NotEmpty(audits);
        var transaction = reads[0].Tx;
        Assert.All(reads, read => Assert.Same(transaction, read.Tx));
        Assert.All(writes, write => Assert.Same(transaction, write.Tx));
        Assert.All(audits, audit => Assert.Same(transaction, audit.Tx));
    }

    /// <summary>Drag-to-Done through MoveOnBoardAsync also runs the DoD gate inside the same transaction, so the board path cannot bypass it either.</summary>
    [Fact]
    public async Task MoveOnBoardAsync_ReadsCriteriaAndWritesStatus_InOneTransaction()
    {
        var probe = new GateSpanProbe();
        using var f = new SqliteFileTestFactory(probe);
        var id = SeedTaskWithOneMetCriterion(f);

        int projectId;
        await using (var db = await f.CreateDbContextAsync())
            projectId = await db.Tasks.Where(t => t.Id == id).Select(t => t.Feature!.ProjectId).FirstAsync();

        probe.Reset();
        await new TaskService(f).MoveOnBoardAsync(id, WorkStatus.Done, projectId, 0, "tester");

        AssertGateAndWriteShareOneTransaction(probe);
    }
}
