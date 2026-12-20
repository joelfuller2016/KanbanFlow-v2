using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed record MailAccountInput(string Address, string? Provider = null, string? DisplayName = null, string? OwnAddresses = null);

public sealed record MailAccountUpdate(string? DisplayName = null, string? OwnAddresses = null, bool? AiReadingEnabled = null);

/// <summary>Binds an account to a project: by <see cref="MailAccountId"/>, or by <see cref="Address"/> (created when missing).</summary>
public sealed record MailBindingInput(
    int? MailAccountId = null,
    string? Address = null,
    string? Provider = null,
    string? DisplayName = null,
    string? OwnAddresses = null,
    string? Labels = null,
    DateTime? StartDate = null,
    string? ParticipantFilter = null,
    bool? AllMailBelongsToProject = null,
    bool? SyncEnabled = null);

/// <summary>Changes to a binding. Omitted values stay; empty text clears a filter; <see cref="ClearStartDate"/> clears the date.</summary>
public sealed record MailBindingUpdate(
    string? Labels = null,
    DateTime? StartDate = null,
    bool ClearStartDate = false,
    string? ParticipantFilter = null,
    bool? AllMailBelongsToProject = null,
    bool? SyncEnabled = null);

/// <summary>
/// A mail account as the API shows it. <see cref="Connected"/> means a sign-in or IMAP password is
/// saved; neither is ever returned. <see cref="Imap"/> holds an IMAP account's server settings (KF-43).
/// </summary>
public sealed record MailAccountView(
    int Id,
    string Provider,
    string Address,
    string? DisplayName,
    IReadOnlyList<string> OwnAddresses,
    bool Connected,
    DateTime? ConnectedAtUtc,
    DateTime? LastSyncedAtUtc,
    string? LastSyncError,
    string? LastSyncSummary,
    int MessageCount,
    IReadOnlyList<int> ProjectIds,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool AiReadingEnabled = true,
    ImapConnectionSettings? Imap = null);

public sealed record ProjectMailBindingView(
    int Id,
    int ProjectId,
    MailAccountView Account,
    IReadOnlyList<string> Labels,
    DateTime? StartDate,
    IReadOnlyList<string> ParticipantFilter,
    bool AllMailBelongsToProject,
    bool SyncEnabled,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record MailAccountDeletion(int AccountId, int BindingsRemoved, int MessagesRemoved);

public interface IMailAccountService
{
    Task<IReadOnlyList<MailAccountView>> ListAccountsAsync(CancellationToken ct = default);
    Task<MailAccountView> GetAccountAsync(int accountId, CancellationToken ct = default);
    Task<MailAccountView> CreateAccountAsync(MailAccountInput input, string? actor, CancellationToken ct = default);
    Task<MailAccountView> UpdateAccountAsync(int accountId, MailAccountUpdate update, string? actor, CancellationToken ct = default);

    /// <summary>Removes the account, its bindings and its copies; emails no other account holds are deleted with their files.</summary>
    Task<MailAccountDeletion> DeleteAccountAsync(int accountId, string? actor, CancellationToken ct = default);

    /// <summary>Forgets the account's saved sign-in. Mail already stored stays.</summary>
    Task<MailAccountView> DisconnectAsync(int accountId, string? actor, CancellationToken ct = default);

    Task<IReadOnlyList<ProjectMailBindingView>> ListBindingsAsync(int projectId, CancellationToken ct = default);
    Task<ProjectMailBindingView> GetBindingAsync(int projectId, int bindingId, CancellationToken ct = default);
    Task<ProjectMailBindingView> AddBindingAsync(int projectId, MailBindingInput input, string? actor, CancellationToken ct = default);
    Task<ProjectMailBindingView> UpdateBindingAsync(int projectId, int bindingId, MailBindingUpdate update, string? actor, CancellationToken ct = default);
    Task UnbindAsync(int projectId, int bindingId, string? actor, CancellationToken ct = default);

    /// <summary>The binding for a file import: the account by address (created import-only) bound to the project.</summary>
    Task<ProjectMailBindingView> EnsureBindingForImportAsync(int projectId, string address, string? actor, CancellationToken ct = default);
}

/// <summary>
/// Mail accounts and their project bindings (KF-37). Binding changes go through the audited save
/// boundary, so each one appears in the project's history.
/// </summary>
public sealed class MailAccountService(IDbContextFactory<AppDbContext> dbFactory, MailStorage storage) : IMailAccountService
{
    public async Task<IReadOnlyList<MailAccountView>> ListAccountsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.MailAccounts.AsNoTracking().OrderBy(a => a.Address).ToListAsync(ct);
        return await ToViewsAsync(db, accounts, ct);
    }

    public async Task<MailAccountView> GetAccountAsync(int accountId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        return (await ToViewsAsync(db, [account], ct))[0];
    }

    public async Task<MailAccountView> CreateAccountAsync(MailAccountInput input, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await CreateAccountCoreAsync(db, input.Address, input.Provider, input.DisplayName, input.OwnAddresses, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return (await ToViewsAsync(db, [account], ct))[0];
    }

    public async Task<MailAccountView> UpdateAccountAsync(int accountId, MailAccountUpdate update, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        var before = MailAccountAudit.Snapshot(account);
        if (update.DisplayName is not null)
            account.DisplayName = NormalizeDisplayName(update.DisplayName);
        var ownChanged = false;
        if (update.OwnAddresses is not null)
        {
            var normalized = MailAddressing.NormalizeOwnAddresses(update.OwnAddresses);
            ownChanged = normalized != account.OwnAddresses;
            account.OwnAddresses = normalized;
        }
        var aiSwitchedOff = update.AiReadingEnabled == false && account.AiReadingEnabled;
        if (update.AiReadingEnabled is bool aiReading)
            account.AiReadingEnabled = aiReading;
        account.UpdatedAt = DateTime.UtcNow;
        if (ownChanged)
        {
            // Direction is stored per source when mail arrives; a changed alias list re-sorts the mail already held.
            var own = MailAddressing.OwnAddresses(account);
            foreach (var source in await db.MailMessageSources.Include(s => s.MailMessage).Where(s => s.MailAccountId == accountId).ToListAsync(ct))
            {
                var direction = source.MailMessage.FromAddress is { } from && own.Contains(from) ? MailDirection.Outbound : MailDirection.Inbound;
                if (source.Direction != direction) source.Direction = direction;
            }
        }
        if (aiSwitchedOff)
        {
            // What AI wrote from this account's conversations may carry its mail: their summaries, and the readings of
            // their emails, which had those summaries as context. They are cleared and written again from the mail AI may
            // still read, so this account's mail never reaches the model again through them.
            var conversations = await db.MailMessageSources.Where(s => s.MailAccountId == accountId && s.MailMessage.ConversationId != null)
                .Select(s => s.MailMessage.ConversationId!.Value).Distinct().ToListAsync(ct);
            await ResetAiReadingsAsync(db, conversations, ct);
        }
        if (JsonSnapshot(before) != JsonSnapshot(MailAccountAudit.Snapshot(account)))
            await MailAccountAudit.RecordAsync(db, account, "MailAccountUpdated", before, actor, $"Mail account {account.Address} updated", ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return (await ToViewsAsync(db, [account], ct))[0];
    }

    private static string JsonSnapshot(object snapshot) => System.Text.Json.JsonSerializer.Serialize(snapshot);

    /// <summary>
    /// Clears what AI wrote about <paramref name="conversationIds"/>: each summary, and the readings of their emails, which
    /// were written with the summary as context. Each is due again, to be written from the mail AI may still read. The
    /// suggestions a person removed are kept. The caller saves.
    /// </summary>
    private static async Task ResetAiReadingsAsync(AppDbContext db, IReadOnlyCollection<int> conversationIds, CancellationToken ct)
    {
        if (conversationIds.Count == 0) return;
        var now = DateTime.UtcNow;
        var readings = await db.MailInsights.Where(i => (i.MailConversationId != null && conversationIds.Contains(i.MailConversationId.Value))
                || (i.MailMessage != null && i.MailMessage.ConversationId != null && conversationIds.Contains(i.MailMessage.ConversationId.Value)))
            .ToListAsync(ct);
        foreach (var reading in readings)
        {
            reading.Status = MailInsightStatus.Pending;
            reading.Summary = null;
            reading.ResultJson = null;
            reading.InputHash = null;
            reading.Error = null;
            reading.Attempts = 0;
            reading.NextAttemptAt = now;
            reading.UpdatedAt = now;
        }
    }

    public async Task<MailAccountDeletion> DeleteAccountAsync(int accountId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // The write transaction comes first: the mail only this account holds is read under it, so an email
        // another account imports meanwhile is never taken for this account's own and deleted with it.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var account = await db.MailAccounts.Include(a => a.ProjectBindings).FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        var bindings = account.ProjectBindings.Count;
        var orphans = await db.MailMessages.AsNoTracking()
            .Where(m => m.Sources.Any(s => s.MailAccountId == accountId) && m.Sources.All(s => s.MailAccountId == accountId))
            .Select(m => new { m.Id, m.ContentHash, m.RawPath, m.ConversationId })
            .ToListAsync(ct);

        // The account's deletion goes in the history of the projects it was bound to, before the bindings go.
        await MailAccountAudit.RecordAsync(db, account, "MailAccountDeleted", MailAccountAudit.Snapshot(account), actor,
            $"Mail account {account.Address} deleted with {orphans.Count} email(s) only it held", ct);
        // Remove bindings through the audited boundary so the project history records them. The links of the
        // emails that go, and of the conversations they leave empty, go the same way, before the bulk deletes.
        db.ProjectMailAccounts.RemoveRange(account.ProjectBindings);
        var orphanIds = orphans.Select(o => o.Id).ToList();
        var touchedConversations = orphans.Select(o => o.ConversationId).OfType<int>().Distinct().ToList();
        var emptiedConversations = touchedConversations.Count == 0 ? []
            : await db.MailConversations.Where(c => touchedConversations.Contains(c.Id)
                && !db.MailMessages.Any(m => m.ConversationId == c.Id && !orphanIds.Contains(m.Id))).Select(c => c.Id).ToListAsync(ct);
        if (orphanIds.Count > 0)
            db.MailLinks.RemoveRange(await db.MailLinks.Where(l => (l.MailMessageId != null && orphanIds.Contains(l.MailMessageId.Value))
                || (l.MailConversationId != null && emptiedConversations.Contains(l.MailConversationId.Value))).ToListAsync(ct));
        await db.SaveChangesWithAuditAsync(actor, ct);
        if (orphanIds.Count > 0)
            await db.MailMessages.Where(m => orphanIds.Contains(m.Id)).ExecuteDeleteAsync(ct);
        await db.MailMessageSources.Where(s => s.MailAccountId == accountId).ExecuteDeleteAsync(ct);
        await db.MailAccounts.Where(a => a.Id == accountId).ExecuteDeleteAsync(ct);
        var leftConversations = new List<int>();
        foreach (var conversationId in orphans.Select(o => o.ConversationId).OfType<int>().Distinct())
        {
            if (await db.MailMessages.AnyAsync(m => m.ConversationId == conversationId, ct))
            {
                await MailImportService.RefreshConversationAsync(db, conversationId, ct);
                leftConversations.Add(conversationId);
            }
            else
                await db.MailConversations.Where(c => c.Id == conversationId).ExecuteDeleteAsync(ct);
        }
        // A conversation that keeps other mail keeps nothing AI wrote from the emails that went with this account.
        await ResetAiReadingsAsync(db, leftConversations, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);

        // The files go under the write lock too, and only when no stored email has the same content: an import
        // writes its files inside its own write transaction, so one that stored this email again since the
        // commit keeps them, and one that comes later writes them afresh.
        await using (var cleanup = await db.Database.BeginTransactionAsync(ct))
        {
            foreach (var orphan in orphans)
                if (!await db.MailMessages.AnyAsync(m => m.ContentHash == orphan.ContentHash, ct))
                    storage.DeleteMessageFiles(orphan.ContentHash, orphan.RawPath);
            await cleanup.CommitAsync(ct);
        }
        return new(accountId, bindings, orphans.Count);
    }

    public async Task<MailAccountView> DisconnectAsync(int accountId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        var before = MailAccountAudit.Snapshot(account);
        account.ProtectedCredential = null;
        account.ConnectedAtUtc = null;
        account.UpdatedAt = DateTime.UtcNow;
        await MailAccountAudit.RecordAsync(db, account, "MailAccountDisconnected", before, actor, $"Mail account {account.Address} disconnected", ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return (await ToViewsAsync(db, [account], ct))[0];
    }

    public async Task<IReadOnlyList<ProjectMailBindingView>> ListBindingsAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        var bindings = await db.ProjectMailAccounts.AsNoTracking().Include(b => b.MailAccount)
            .Where(b => b.ProjectId == projectId).OrderBy(b => b.MailAccount.Address).ToListAsync(ct);
        return await ToBindingViewsAsync(db, bindings, ct);
    }

    public async Task<ProjectMailBindingView> GetBindingAsync(int projectId, int bindingId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var binding = await db.ProjectMailAccounts.AsNoTracking().Include(b => b.MailAccount)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.ProjectId == projectId, ct)
            ?? throw new MailBindingNotFoundException(projectId, bindingId);
        return (await ToBindingViewsAsync(db, [binding], ct))[0];
    }

    public async Task<ProjectMailBindingView> AddBindingAsync(int projectId, MailBindingInput input, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        MailAccount account;
        if (input.MailAccountId is int accountId)
        {
            account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
                ?? throw new MailAccountNotFoundException(accountId);
        }
        else if (!string.IsNullOrWhiteSpace(input.Address))
        {
            var address = MailAddressing.NormalizeAddress(input.Address);
            account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Address == address, ct)
                ?? await CreateAccountCoreAsync(db, address, input.Provider, input.DisplayName, input.OwnAddresses, ct);
        }
        else throw new ValidationException("Give the account's mailAccountId or its address.");

        if (account.Id > 0 && await db.ProjectMailAccounts.AnyAsync(b => b.ProjectId == projectId && b.MailAccountId == account.Id, ct))
            throw new ValidationException($"{account.Address} is already connected to this project.");

        var binding = new ProjectMailAccount
        {
            ProjectId = projectId,
            MailAccount = account,
            Labels = MailAddressing.NormalizeLabels(input.Labels),
            StartDate = input.StartDate is DateTime start ? DateTime.SpecifyKind(start.Date, DateTimeKind.Utc) : null,
            ParticipantFilter = MailAddressing.NormalizeParticipantFilter(input.ParticipantFilter),
            AllMailBelongsToProject = input.AllMailBelongsToProject ?? false,
            SyncEnabled = input.SyncEnabled ?? true
        };
        db.ProjectMailAccounts.Add(binding);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return (await ToBindingViewsAsync(db, [binding], ct))[0];
    }

    public async Task<ProjectMailBindingView> UpdateBindingAsync(int projectId, int bindingId, MailBindingUpdate update, string? actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var binding = await db.ProjectMailAccounts.Include(b => b.MailAccount)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.ProjectId == projectId, ct)
            ?? throw new MailBindingNotFoundException(projectId, bindingId);
        if (update.Labels is not null) binding.Labels = MailAddressing.NormalizeLabels(update.Labels);
        if (update.ClearStartDate) binding.StartDate = null;
        else if (update.StartDate is DateTime start) binding.StartDate = DateTime.SpecifyKind(start.Date, DateTimeKind.Utc);
        if (update.ParticipantFilter is not null) binding.ParticipantFilter = MailAddressing.NormalizeParticipantFilter(update.ParticipantFilter);
        if (update.AllMailBelongsToProject is bool all) binding.AllMailBelongsToProject = all;
        if (update.SyncEnabled is bool enabled) binding.SyncEnabled = enabled;
        binding.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesWithAuditAsync(actor, ct);
        return (await ToBindingViewsAsync(db, [binding], ct))[0];
    }

    public async Task UnbindAsync(int projectId, int bindingId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var binding = await db.ProjectMailAccounts.FirstOrDefaultAsync(b => b.Id == bindingId && b.ProjectId == projectId, ct)
            ?? throw new MailBindingNotFoundException(projectId, bindingId);
        db.ProjectMailAccounts.Remove(binding);
        await db.SaveChangesWithAuditAsync(actor, ct);
    }

    public async Task<ProjectMailBindingView> EnsureBindingForImportAsync(int projectId, string address, string? actor, CancellationToken ct = default)
    {
        var normalized = MailAddressing.NormalizeAddress(address);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        var existing = await db.ProjectMailAccounts.AsNoTracking().Include(b => b.MailAccount)
            .FirstOrDefaultAsync(b => b.ProjectId == projectId && b.MailAccount.Address == normalized, ct);
        if (existing is not null) return (await ToBindingViewsAsync(db, [existing], ct))[0];
        // Only a new import-only mailbox is connected here, with all its mail in the project. An account that exists
        // already (one that syncs, or one other projects import into) keeps its own rules: connecting it here with all
        // its mail would bring that whole mailbox into this project.
        if (await db.MailAccounts.AnyAsync(a => a.Address == normalized, ct))
            throw new ValidationException($"{normalized} is already a mail account here. Connect it to this project under Email accounts, "
                + "with the labels or people whose mail belongs to it, then import the files.");
        var account = await CreateAccountCoreAsync(db, normalized, nameof(MailProvider.ImportOnly), null, null, ct);
        var binding = new ProjectMailAccount { ProjectId = projectId, MailAccount = account, AllMailBelongsToProject = true, SyncEnabled = true };
        db.ProjectMailAccounts.Add(binding);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return (await ToBindingViewsAsync(db, [binding], ct))[0];
    }

    private static async Task<MailAccount> CreateAccountCoreAsync(AppDbContext db, string address, string? provider, string? displayName,
        string? ownAddresses, CancellationToken ct)
    {
        var normalized = MailAddressing.NormalizeAddress(address);
        if (await db.MailAccounts.AnyAsync(a => a.Address == normalized, ct))
            throw new ValidationException($"A mail account for {normalized} already exists.");
        var account = new MailAccount
        {
            Address = normalized,
            Provider = ParseProvider(provider),
            DisplayName = NormalizeDisplayName(displayName),
            OwnAddresses = MailAddressing.NormalizeOwnAddresses(ownAddresses)
        };
        db.MailAccounts.Add(account);
        return account;
    }

    public static MailProvider ParseProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return MailProvider.Gmail;
        var key = provider.Trim().Replace("-", "").Replace(" ", "");
        if (key.Equals("import", StringComparison.OrdinalIgnoreCase)) return MailProvider.ImportOnly;
        if (key.Equals("outlook", StringComparison.OrdinalIgnoreCase) || key.Equals("microsoft", StringComparison.OrdinalIgnoreCase))
            return MailProvider.Microsoft365;
        if (EnumParse.TryParseDefined<MailProvider>(key, out var parsed)) return parsed;
        throw new ValidationException($"Unknown mail provider '{provider}'. Valid values: {string.Join(", ", Enum.GetNames<MailProvider>())}.");
    }

    private static string? NormalizeDisplayName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > 200) throw new ValidationException("A display name is at most 200 characters.");
        return trimmed;
    }

    private static async Task EnsureProjectAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct))
            throw new ProjectNotFoundException(projectId);
    }

    private static async Task<List<MailAccountView>> ToViewsAsync(AppDbContext db, IReadOnlyList<MailAccount> accounts, CancellationToken ct)
    {
        var ids = accounts.Select(a => a.Id).ToList();
        // Emails, not sources: an account can hold two copies of one email (a note to self in Inbox and Sent Items).
        var counts = await db.MailMessageSources.AsNoTracking().Where(s => ids.Contains(s.MailAccountId))
            .GroupBy(s => s.MailAccountId).Select(g => new { g.Key, Count = g.Select(s => s.MailMessageId).Distinct().Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var projects = await db.ProjectMailAccounts.AsNoTracking().Where(b => ids.Contains(b.MailAccountId))
            .Select(b => new { b.MailAccountId, b.ProjectId }).ToListAsync(ct);
        return accounts.Select(a => new MailAccountView(
            a.Id,
            a.Provider.ToString(),
            a.Address,
            a.DisplayName,
            MailAddressing.SplitList(a.OwnAddresses),
            a.ProtectedCredential is not null,
            a.ConnectedAtUtc,
            a.LastSyncedAtUtc,
            a.LastSyncError,
            a.LastSyncSummary,
            counts.GetValueOrDefault(a.Id),
            projects.Where(p => p.MailAccountId == a.Id).Select(p => p.ProjectId).Order().ToList(),
            a.CreatedAt,
            a.UpdatedAt,
            a.AiReadingEnabled,
            a.Provider == MailProvider.Imap ? ImapConnectionSettings.Read(a.ProviderSettings) : null)).ToList();
    }

    private static async Task<List<ProjectMailBindingView>> ToBindingViewsAsync(AppDbContext db, IReadOnlyList<ProjectMailAccount> bindings,
        CancellationToken ct)
    {
        var accounts = await ToViewsAsync(db, bindings.Select(b => b.MailAccount).DistinctBy(a => a.Id).ToList(), ct);
        return bindings.Select(b => new ProjectMailBindingView(
            b.Id,
            b.ProjectId,
            accounts.First(a => a.Id == b.MailAccountId),
            MailAddressing.LabelsFromKey(b.Labels),
            b.StartDate,
            MailAddressing.SplitList(b.ParticipantFilter),
            b.AllMailBelongsToProject,
            b.SyncEnabled,
            b.CreatedAt,
            b.UpdatedAt)).ToList();
    }
}
