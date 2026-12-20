using System.Collections.Concurrent;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed record MailSyncResult(int AccountId, string Address, string Status, int Downloaded, int AlreadyStored, int NoLongerAvailable,
    int Skipped, bool Incremental, string Summary, string? Error, DateTime FinishedAtUtc);

public sealed record MailSyncOptions(bool BackgroundEnabled, TimeSpan Interval, TimeSpan BurstInterval, TimeSpan StartupDelay)
{
    public static MailSyncOptions Default { get; } = new(true, TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45));
}

/// <summary>
/// One lock per mail account, so a sync of an account runs one at a time (KF-37). Registered once
/// per app and shared by every scope; each test builds its own, so parallel tests never share one.
/// </summary>
public sealed class MailSyncLocks
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(int accountId) => _locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));

    public bool IsHeld(int accountId) => _locks.TryGetValue(accountId, out var gate) && gate.CurrentCount == 0;
}

public interface IMailSyncService
{
    /// <summary>Syncs one account now. Throws <see cref="MailSyncBusyException"/> when a sync of it is already running.</summary>
    Task<MailSyncResult> SyncAccountAsync(int accountId, CancellationToken ct = default);

    /// <summary>Syncs every connected account that has an enabled project binding and is due. Returns the number of new emails.</summary>
    Task<int> SyncDueAccountsAsync(CancellationToken ct = default);

    /// <summary>
    /// Syncs every due account and the accounts in <paramref name="active"/>, those that received mail
    /// in the previous pass. On return <paramref name="active"/> holds the accounts that downloaded mail now.
    /// </summary>
    Task<int> SyncDueAccountsAsync(ISet<int> active, CancellationToken ct = default);

    bool IsRunning(int accountId);
}

/// <summary>
/// Runs account syncs (KF-37): one at a time per account, for Sync now and the background schedule.
/// The account's last result and cursor are saved after every run, failed or not. Each account syncs
/// through the <see cref="IMailSyncProvider"/> for its provider: Gmail, Microsoft 365 or IMAP (KF-43).
/// </summary>
public sealed class MailSyncService(
    IDbContextFactory<AppDbContext> dbFactory,
    IEnumerable<IMailSyncProvider> providers,
    MailSyncLocks locks,
    MailSyncOptions options,
    TimeProvider time,
    ILogger<MailSyncService> logger) : IMailSyncService
{
    public bool IsRunning(int accountId) => locks.IsHeld(accountId);

    public async Task<MailSyncResult> SyncAccountAsync(int accountId, CancellationToken ct = default)
    {
        var gate = locks.For(accountId);
        if (!await gate.WaitAsync(0, ct)) throw new MailSyncBusyException(accountId);
        try
        {
            MailAccount account;
            DateTime? earliestStart;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct)
                    ?? throw new MailAccountNotFoundException(accountId);
                var bindings = await db.ProjectMailAccounts.AsNoTracking().Where(b => b.MailAccountId == accountId)
                    .Select(b => new { b.SyncEnabled, b.StartDate }).ToListAsync(ct);
                // The bindings that sync in the background set the start. When none does (Sync now on an account whose
                // background sync is off), every binding's start date still applies, so older mail is never downloaded.
                var starts = (bindings.Any(b => b.SyncEnabled) ? bindings.Where(b => b.SyncEnabled) : bindings).Select(b => b.StartDate).ToList();
                earliestStart = starts.Count == 0 || starts.Any(s => s is null) ? null : starts.Min();
            }

            if (account.Provider == MailProvider.ImportOnly)
                throw new ValidationException($"{account.Address} is import-only. Import .eml or .mbox files, or make it a Gmail, Microsoft 365 or IMAP account first.");
            var provider = providers.FirstOrDefault(p => p.Provider == account.Provider)
                ?? throw new ValidationException($"{account.Provider} accounts cannot be synced on this server.");

            try
            {
                var outcome = await provider.SyncAsync(account, earliestStart, ct);
                var finished = time.GetUtcNow().UtcDateTime;
                await SaveResultAsync(accountId, finished, outcome.Summary, null, outcome.NewSyncState, ct);
                return new MailSyncResult(accountId, account.Address, "completed", outcome.Downloaded, outcome.AlreadyStored, outcome.NoLongerAvailable,
                    outcome.Skipped, outcome.Incremental, outcome.Summary, null, finished);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Every failure is saved on the account, with its whole message, so the account goes to the back of the
                // background queue and an unexpected error never stops the other accounts' syncs. An OperationCanceledException
                // nobody asked for is a provider call that timed out.
                var finished = time.GetUtcNow().UtcDateTime;
                var expected = ex is MailSyncException or GmailApiException or GoogleOAuthException or GraphApiException or MicrosoftOAuthException
                    or HttpRequestException or ValidationException or OperationCanceledException;
                var message = expected ? ex.Message : $"Sync stopped on an unexpected error ({ex.GetType().Name}): {ex.Message}";
                if (expected) logger.LogWarning(ex, "[mail] Sync of {Address} did not finish; saved mail is kept.", account.Address);
                else logger.LogError(ex, "[mail] Sync of {Address} stopped on an unexpected error; saved mail is kept.", account.Address);
                await SaveResultAsync(accountId, finished, null, message, null, CancellationToken.None);
                return new MailSyncResult(accountId, account.Address, "failed", 0, 0, 0, 0, false, "Sync did not finish.", message, finished);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<int> SyncDueAccountsAsync(CancellationToken ct = default) => SyncDueAccountsAsync(new HashSet<int>(), ct);

    public async Task<int> SyncDueAccountsAsync(ISet<int> active, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(active);
        var dueBefore = time.GetUtcNow().UtcDateTime - options.Interval;
        var burst = active.ToList();
        active.Clear();
        List<int> due;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            due = await db.MailAccounts.AsNoTracking()
                .Where(a => a.Provider != MailProvider.ImportOnly && a.ProtectedCredential != null
                    && a.ProjectBindings.Any(b => b.SyncEnabled)
                    && (a.LastSyncedAtUtc == null || a.LastSyncedAtUtc < dueBefore || burst.Contains(a.Id)))
                .OrderBy(a => a.LastSyncedAtUtc)
                .Select(a => a.Id)
                .ToListAsync(ct);
        }
        var downloaded = 0;
        foreach (var accountId in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await SyncAccountAsync(accountId, ct);
                downloaded += result.Downloaded;
                if (result.Downloaded > 0) active.Add(accountId);
            }
            catch (MailSyncBusyException)
            {
                // Sync now is running it; the next pass picks it up if still due.
            }
            catch (MailAccountNotFoundException)
            {
                // Removed while the pass ran.
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A failure before the sync itself started (reading the account, say) skips only this account.
                logger.LogError(ex, "[mail] Background sync of account {AccountId} could not start.", accountId);
            }
        }
        return downloaded;
    }

    private async Task SaveResultAsync(int accountId, DateTime finished, string? summary, string? error, string? newState, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return;
        account.LastSyncedAtUtc = finished;
        account.LastSyncError = error;
        if (summary is not null) account.LastSyncSummary = summary;
        if (newState is not null) account.SyncState = newState;
        await db.SaveChangesAsync(ct);
    }
}
