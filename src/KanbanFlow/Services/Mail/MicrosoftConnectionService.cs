using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Starts and finishes connecting an account to Microsoft 365 or Outlook.com (KF-43), in the same
/// way as <see cref="GmailConnectionService"/>. The finished sign-in is kept only if it grants
/// Mail.Read and the signed-in mailbox is the account's address.
/// </summary>
public sealed class MicrosoftConnectionService(
    IDbContextFactory<AppDbContext> dbFactory,
    MicrosoftOAuthClient oauth,
    MicrosoftMailOptions options,
    MailCredentialProtector protector,
    TimeProvider time)
{
    public const string CallbackPath = "/api/mail/oauth/microsoft/callback";

    /// <summary>The Microsoft sign-in URL for an account. <paramref name="requestBaseUrl"/> is used when no public URL is set.</summary>
    public async Task<string> BeginAsync(int accountId, string? returnUrl, string requestBaseUrl, CancellationToken ct)
    {
        if (!options.IsConfigured)
            throw new MailSyncException(MicrosoftMailOptions.IsValidTenant(options.Tenant)
                ? $"Microsoft sign-in is not set up on this server. Set {MicrosoftMailOptions.ClientIdVariable} and {MicrosoftMailOptions.ClientSecretVariable}, then restart KanbanFlow."
                : $"{MicrosoftMailOptions.TenantVariable} is not a tenant Microsoft accepts. Use common, organizations, consumers, or a tenant id or domain, then restart KanbanFlow.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct)
            ?? throw new MailAccountNotFoundException(accountId);
        var redirectUri = (options.PublicBaseUrl ?? requestBaseUrl.TrimEnd('/')) + CallbackPath;
        RequireAllowedRedirect(redirectUri);
        var verifier = MicrosoftOAuthClient.CreateCodeVerifier();
        var state = protector.ProtectState(new MailOAuthState(account.Id, GmailConnectionService.SafeReturnUrl(returnUrl), redirectUri,
            Guid.NewGuid().ToString("N"), verifier));
        return oauth.BuildAuthorizationUrl(redirectUri, state, account.Address, MicrosoftOAuthClient.CodeChallenge(verifier));
    }

    /// <summary>
    /// The Microsoft identity platform redirects only to HTTPS addresses, except <c>localhost</c> and
    /// <c>127.0.0.1</c> (it does not accept <c>[::1]</c>).
    /// </summary>
    public static void RequireAllowedRedirect(string redirectUri)
    {
        if (Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps
                || (uri.Scheme == Uri.UriSchemeHttp && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1"))))
            return;
        throw new MailSyncException($"Microsoft sign-in needs KanbanFlow's address to be HTTPS (or localhost), not {redirectUri}. "
            + $"Set {GoogleMailOptions.PublicUrlVariable} to the https:// address people open, then restart KanbanFlow.");
    }

    /// <summary>Exchanges the code, checks the grant and the mailbox, and saves the sign-in.</summary>
    /// <summary>
    /// The mailbox signed in is this account's: one of the account's addresses (its address, or an own address) is the
    /// ID token's email or user name, or the mailbox's primary address, user principal name or one of its SMTP aliases.
    /// </summary>
    internal static bool SignInMatches(MailAccount account, MicrosoftSignIn? signIn, IReadOnlyList<string>? mailbox)
    {
        var own = MailAddressing.OwnAddresses(account);
        return new[] { signIn?.Email, signIn?.PreferredUsername }.Concat(mailbox ?? [])
            .Any(address => !string.IsNullOrWhiteSpace(address) && own.Contains(address.Trim()));
    }

    public async Task CompleteAsync(MailOAuthState state, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(code)) throw new MailSyncException("Microsoft did not return a sign-in code.");
        if (string.IsNullOrEmpty(state.CodeVerifier) || !state.RedirectUri.EndsWith(CallbackPath, StringComparison.Ordinal))
            throw new MailSyncException("This sign-in did not start as a Microsoft sign-in. Start again from Project Settings.");
        var tokens = await oauth.ExchangeCodeAsync(code, state.RedirectUri, state.CodeVerifier, ct);
        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new MailSyncException("Microsoft did not return a lasting sign-in. Connect again and accept every permission KanbanFlow asks for.");
        if (!MicrosoftOAuthClient.GrantsMailRead(tokens.Scope))
            throw new MailSyncException("Microsoft did not grant permission to read mail (Mail.Read). Connect again and accept it, or ask your administrator to allow KanbanFlow.");
        var signIn = MicrosoftOAuthClient.ReadSignIn(tokens.IdToken);
        if (signIn?.Audience is { } audience && !string.Equals(audience, options.ClientId, StringComparison.OrdinalIgnoreCase))
            throw new MailSyncException("Microsoft returned a sign-in made for another application. Start again from Project Settings.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MailAccounts.FirstOrDefaultAsync(a => a.Id == state.AccountId, ct)
            ?? throw new MailAccountNotFoundException(state.AccountId);
        var mailbox = await oauth.ReadMailboxAddressesAsync(tokens.AccessToken, ct);
        if (!SignInMatches(account, signIn, mailbox))
            throw new MailSyncException($"You signed in as {signIn?.Display ?? mailbox?.FirstOrDefault() ?? "an unknown account"}, but this account is {account.Address}. Connect again with {account.Address}.");

        await MailSyncKit.EnsureProviderChangeAllowedAsync(db, account, MailProvider.Microsoft365, ct);
        var before = MailAccountAudit.Snapshot(account);
        var now = time.GetUtcNow().UtcDateTime;
        account.ProtectedCredential = protector.ProtectCredential(new StoredMailCredential(tokens.RefreshToken, tokens.Scope, now));
        if (account.Provider != MailProvider.Microsoft365)
        {
            account.Provider = MailProvider.Microsoft365;
            account.SyncState = null;
        }
        account.ConnectedAtUtc = now;
        account.LastSyncError = null;
        account.UpdatedAt = now;
        await MailAccountAudit.RecordAsync(db, account, "MailAccountConnected", before, "Microsoft sign-in",
            $"{account.Address} connected to Microsoft", ct);
        await db.SaveChangesAsync(ct);
    }
}
