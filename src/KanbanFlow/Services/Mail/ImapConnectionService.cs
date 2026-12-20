using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Changes to an account's IMAP settings. Omitted values stay. <see cref="Password"/> is the password
/// or app password; omitted or empty, the saved one stays.
/// </summary>
public sealed record ImapSettingsInput(string? Host = null, int? Port = null, bool? UseSsl = null, string? Username = null, string? Password = null);

/// <summary>
/// Saves IMAP server settings and passwords (KF-43). The password goes into the per-account store
/// (<see cref="MailCredentialProtector"/>) and is never returned; host, port, SSL and username are
/// plain settings. Saving makes the account an IMAP account; the next sync checks the sign-in.
/// </summary>
public sealed class ImapConnectionService(
    IDbContextFactory<AppDbContext> dbFactory,
    MailCredentialProtector protector,
    IMailAccountService accounts,
    TimeProvider time)
{
    /// <summary>
    /// Saves the settings. Each omitted value comes from the account's saved settings, else from the
    /// preset for the address's domain (<see cref="ImapProviderPreset"/>); the username defaults to the address.
    /// </summary>
    public async Task<MailAccountView> SaveAsync(int accountId, ImapSettingsInput input, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == accountId, ct)
                ?? throw new MailAccountNotFoundException(accountId);
            await MailSyncKit.EnsureProviderChangeAllowedAsync(db, account, MailProvider.Imap, ct);
            var current = account.Provider == MailProvider.Imap ? ImapConnectionSettings.Read(account.ProviderSettings) : null;
            var basis = current ?? (ImapProviderPreset.ForAddress(account.Address) is { } preset
                ? new ImapConnectionSettings(preset.Host, preset.Port, preset.UseSsl, account.Address)
                : null);
            var host = string.IsNullOrWhiteSpace(input.Host) ? basis?.Host : input.Host;
            if (string.IsNullOrWhiteSpace(host))
                throw new ValidationException($"Give the IMAP server for {account.Address}, such as imap.example.com. No preset is known for its domain.");
            var useSsl = input.UseSsl ?? basis?.UseSsl ?? true;
            var port = input.Port ?? (basis is not null && basis.UseSsl == useSsl ? basis.Port : ImapConnectionSettings.DefaultPort(useSsl));
            var username = string.IsNullOrWhiteSpace(input.Username) ? basis?.Username ?? account.Address : input.Username;
            var settings = ImapConnectionSettings.Create(host, port, useSsl, username);

            var now = time.GetUtcNow().UtcDateTime;
            string protectedPassword;
            if (!string.IsNullOrEmpty(input.Password))
            {
                if (input.Password.Length > ImapConnectionSettings.MaxPasswordLength)
                    throw new ValidationException($"A password is at most {ImapConnectionSettings.MaxPasswordLength} characters.");
                protectedPassword = protector.ProtectImapPassword(new StoredImapPassword(input.Password, now));
                account.ConnectedAtUtc = now;
            }
            else if (account.Provider == MailProvider.Imap && protector.UnprotectImapPassword(account.ProtectedCredential) is not null)
            {
                protectedPassword = account.ProtectedCredential!;
            }
            else
            {
                throw new ValidationException($"Enter the password or app password for {settings.Username}.");
            }

            var before = MailAccountAudit.Snapshot(account);
            if (account.Provider != MailProvider.Imap)
            {
                account.Provider = MailProvider.Imap;
                account.SyncState = null;
            }
            account.ProviderSettings = settings.ToProviderSettings();
            account.ProtectedCredential = protectedPassword;
            account.ConnectedAtUtc ??= now;
            account.LastSyncError = null;
            account.UpdatedAt = now;
            await MailAccountAudit.RecordAsync(db, account, "MailAccountImapSaved", before, actor,
                $"IMAP settings of {account.Address} saved ({settings.Host}:{settings.Port}, {settings.Username})"
                + (string.IsNullOrEmpty(input.Password) ? "" : " with a new password"), ct);
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
        return await accounts.GetAccountAsync(accountId, ct);
    }
}
