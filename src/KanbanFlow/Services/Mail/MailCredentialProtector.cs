using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace KanbanFlow.Services.Mail;

/// <summary>A provider sign-in kept for an account: the Google or Microsoft OAuth refresh token.</summary>
public sealed record StoredMailCredential(string RefreshToken, string? Scope, DateTime ObtainedAtUtc);

/// <summary>An IMAP account's password or app password (KF-43). Kept protected; never returned.</summary>
public sealed record StoredImapPassword(string Password, DateTime SavedAtUtc);

/// <summary>
/// What a sign-in round trip carries in its <c>state</c> value. <see cref="CodeVerifier"/> is the
/// PKCE verifier of a Microsoft sign-in (KF-43); Google sign-ins have none.
/// </summary>
public sealed record MailOAuthState(int AccountId, string ReturnUrl, string RedirectUri, string Nonce, string? CodeVerifier = null);

/// <summary>
/// Protects account sign-ins at rest and the OAuth <c>state</c> value in transit (KF-37), with
/// ASP.NET Core Data Protection. The state expires after 15 minutes. IMAP passwords (KF-43) use
/// their own purpose, so an OAuth sign-in can never be read back as a password or the reverse.
/// </summary>
public sealed class MailCredentialProtector
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _credentials;
    private readonly IDataProtector _imapPasswords;
    private readonly ITimeLimitedDataProtector _state;

    private readonly IDataProtectionProvider _provider;

    public MailCredentialProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _credentials = provider.CreateProtector("KanbanFlow.Mail.Credentials.v1");
        _imapPasswords = provider.CreateProtector("KanbanFlow.Mail.ImapPasswords.v1");
        _state = provider.CreateProtector("KanbanFlow.Mail.OAuthState.v1").ToTimeLimitedDataProtector();
    }

    /// <summary>
    /// Protects another sign-in round trip's state under its own purpose (KF-41 file locations), so a
    /// state made for one flow cannot be used at another flow's callback.
    /// </summary>
    public string ProtectState<T>(T state, string purpose) =>
        _provider.CreateProtector(purpose).ToTimeLimitedDataProtector().Protect(JsonSerializer.Serialize(state, Json), StateLifetime);

    public T? UnprotectState<T>(string? protectedText, string purpose) where T : class
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(_provider.CreateProtector(purpose).ToTimeLimitedDataProtector().Unprotect(protectedText), Json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public static TimeSpan StateLifetime { get; } = TimeSpan.FromMinutes(15);

    public string ProtectCredential(StoredMailCredential credential) =>
        _credentials.Protect(JsonSerializer.Serialize(credential, Json));

    /// <summary>The saved sign-in, or null when it is missing or can no longer be read (the account must reconnect).</summary>
    public StoredMailCredential? UnprotectCredential(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return null;
        try
        {
            return JsonSerializer.Deserialize<StoredMailCredential>(_credentials.Unprotect(protectedText), Json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public string ProtectImapPassword(StoredImapPassword password) =>
        _imapPasswords.Protect(JsonSerializer.Serialize(password, Json));

    /// <summary>The saved IMAP password, or null when it is missing, not an IMAP password, or can no longer be read.</summary>
    public StoredImapPassword? UnprotectImapPassword(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredImapPassword>(_imapPasswords.Unprotect(protectedText), Json);
            return string.IsNullOrEmpty(stored?.Password) ? null : stored;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public string ProtectState(MailOAuthState state) =>
        _state.Protect(JsonSerializer.Serialize(state, Json), StateLifetime);

    /// <summary>The state, or null when it is missing, expired or changed.</summary>
    public MailOAuthState? UnprotectState(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return null;
        try
        {
            return JsonSerializer.Deserialize<MailOAuthState>(_state.Unprotect(protectedText), Json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }
}
