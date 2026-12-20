using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Starts and finishes connecting an account to Google (KF-37). The finished sign-in is kept only
/// if Google says it belongs to the account's address.
/// </summary>
public sealed class GmailConnectionService(
    IDbContextFactory<AppDbContext> dbFactory,
    GoogleOAuthClient oauth,
    GoogleMailOptions options,
    MailCredentialProtector protector,
    IHttpClientFactory httpFactory,
    TimeProvider time)
{
    public const string CallbackPath = "/api/mail/oauth/google/callback";

    /// <summary>The Google sign-in URL for an account. <paramref name="requestBaseUrl"/> is used when no public URL is set.</summary>
    public async Task<string> BeginAsync(int accountId, string? returnUrl, string requestBaseUrl, CancellationToken ct)
    {
        if (!options.IsConfigured)
            throw new MailSyncException($"Google sign-in is not set up on this server. Set {GoogleMailOptions.ClientIdVariable} and {GoogleMailOptions.ClientSecretVariable}, then restart KanbanFlow.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        var redirectUri = (options.PublicBaseUrl ?? requestBaseUrl.TrimEnd('/')) + CallbackPath;
        var state = protector.ProtectState(new MailOAuthState(account.Id, SafeReturnUrl(returnUrl), redirectUri, Guid.NewGuid().ToString("N")));
        return oauth.BuildAuthorizationUrl(redirectUri, state, account.Address);
    }

    /// <summary>Exchanges the code, checks the Google account matches, and saves the sign-in.</summary>
    public async Task CompleteAsync(MailOAuthState state, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(code)) throw new MailSyncException("Google did not return a sign-in code.");
        var tokens = await oauth.ExchangeCodeAsync(code, state.RedirectUri, ct);
        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new MailSyncException("Google did not return a lasting sign-in. Remove KanbanFlow's access in your Google account settings and connect again.");

        var api = new GmailApiClient(httpFactory.CreateClient(GoogleMailOptions.HttpClientName), (_, _) => Task.FromResult(tokens.AccessToken));
        var profile = await api.GetProfileAsync(ct);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == state.AccountId, ct)
            ?? throw new MailAccountNotFoundException(state.AccountId);
        if (!string.Equals(profile.EmailAddress, account.Address, StringComparison.OrdinalIgnoreCase))
            throw new MailSyncException($"You signed in as {profile.EmailAddress}, but this account is {account.Address}. Connect again with {account.Address}.");

        await MailSyncKit.EnsureProviderChangeAllowedAsync(db, account, MailProvider.Gmail, ct);
        var before = MailAccountAudit.Snapshot(account);
        var now = time.GetUtcNow().UtcDateTime;
        account.ProtectedCredential = protector.ProtectCredential(new StoredMailCredential(tokens.RefreshToken, tokens.Scope, now));
        if (account.Provider != MailProvider.Gmail)
        {
            account.Provider = MailProvider.Gmail;
            account.SyncState = null;
        }
        account.ConnectedAtUtc = now;
        account.LastSyncError = null;
        account.UpdatedAt = now;
        await MailAccountAudit.RecordAsync(db, account, "MailAccountConnected", before, "Google sign-in",
            $"{account.Address} connected to Google", ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A local path to return to after sign-in; anything else becomes the home page.</summary>
    public static string SafeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl)) return "/";
        var trimmed = returnUrl.Trim();
        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/\\", StringComparison.Ordinal)
            || trimmed.Contains('\r') || trimmed.Contains('\n'))
            return "/";
        return trimmed;
    }

    /// <summary>Adds one query value to a local return path.</summary>
    public static string WithQuery(string returnUrl, string key, string value)
    {
        var separator = returnUrl.Contains('?') ? '&' : '?';
        return $"{returnUrl}{separator}{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
    }
}
