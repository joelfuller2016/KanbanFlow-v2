using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace KanbanFlow.Services.Mail;

/// <summary>A provider sign-in kept for an account: for Gmail, the OAuth refresh token.</summary>
public sealed record StoredMailCredential(string RefreshToken, string? Scope, DateTime ObtainedAtUtc);

/// <summary>What the Google sign-in round trip carries in its <c>state</c> value.</summary>
public sealed record MailOAuthState(int AccountId, string ReturnUrl, string RedirectUri, string Nonce);

/// <summary>
/// Protects account sign-ins at rest and the OAuth <c>state</c> value in transit (KF-37), with
/// ASP.NET Core Data Protection. The state expires after 15 minutes.
/// </summary>
public sealed class MailCredentialProtector
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _credentials;
    private readonly ITimeLimitedDataProtector _state;

    public MailCredentialProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _credentials = provider.CreateProtector("KanbanFlow.Mail.Credentials.v1");
        _state = provider.CreateProtector("KanbanFlow.Mail.OAuthState.v1").ToTimeLimitedDataProtector();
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
