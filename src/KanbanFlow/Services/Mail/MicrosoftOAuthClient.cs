using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Mail;

public sealed record MicrosoftTokens(string AccessToken, string? RefreshToken, int ExpiresInSeconds, string? Scope, string? IdToken);

/// <summary>Who signed in, from the ID token's claims (KF-43). Used only to check the mailbox matches the account.</summary>
public sealed record MicrosoftSignIn(string? PreferredUsername, string? Email, string? Audience)
{
    /// <summary>The signed-in name to show the user.</summary>
    public string Display => Email ?? PreferredUsername ?? "an account without an email address";

    public bool Matches(string address) =>
        string.Equals(Email, address, StringComparison.OrdinalIgnoreCase)
        || string.Equals(PreferredUsername, address, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Microsoft refused a token request. <see cref="Error"/> is its error code, such as <c>invalid_grant</c>.</summary>
public sealed class MicrosoftOAuthException(string error, string message) : Exception(message)
{
    public string Error { get; } = error;
}

/// <summary>
/// The Microsoft identity platform authorization-code flow (v2.0 endpoints) for delegated, read-only
/// mail access (KF-43), with PKCE. It runs over plain HTTP calls in the same way as
/// <see cref="GoogleOAuthClient"/>, so the refresh token is kept in the per-account store
/// (<see cref="MailCredentialProtector"/>) and the app itself has no sign-in.
/// </summary>
public sealed class MicrosoftOAuthClient(IHttpClientFactory httpFactory, MicrosoftMailOptions options)
{
    public string BuildAuthorizationUrl(string redirectUri, string state, string? loginHint, string codeChallenge, string? scopes = null)
    {
        RequireConfigured();
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = options.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["response_mode"] = "query",
            ["scope"] = scopes ?? MicrosoftMailOptions.Scopes,
            ["state"] = state,
            // The person picks the mailbox; the hint pre-fills the account's address.
            ["prompt"] = "select_account",
            ["login_hint"] = loginHint,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        var encoded = string.Join('&', query.Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
        return options.AuthorizationEndpoint + "?" + encoded;
    }

    /// <summary>
    /// Redeems a sign-in code. <paramref name="scopes"/> must be those the sign-in asked for (the mail
    /// scopes by default; a file location asks for the file scopes).
    /// </summary>
    public Task<MicrosoftTokens> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct, string? scopes = null)
    {
        RequireConfigured();
        return PostAsync(new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId!,
            ["client_secret"] = options.ClientSecret!,
            ["scope"] = scopes ?? MicrosoftMailOptions.Scopes,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        }, ct);
    }

    /// <summary>
    /// A fresh access token. Microsoft usually returns a new refresh token too, which replaces the saved
    /// one. <paramref name="scopes"/> must be those of the original sign-in (the mail scopes by default).
    /// </summary>
    public Task<MicrosoftTokens> RefreshAsync(string refreshToken, CancellationToken ct, string? scopes = null)
    {
        RequireConfigured();
        return PostAsync(new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId!,
            ["client_secret"] = options.ClientSecret!,
            ["scope"] = scopes ?? MicrosoftMailOptions.Scopes,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        }, ct);
    }

    /// <summary>A PKCE code verifier: 32 random bytes, base64url (RFC 7636).</summary>
    public static string CreateCodeVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>The S256 code challenge for a verifier.</summary>
    public static string CodeChallenge(string codeVerifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

    /// <summary>Whether the token response's scopes include Mail.Read (listed space separated, with or without the Graph prefix).</summary>
    public static bool GrantsMailRead(string? scope) =>
        Uri.UnescapeDataString(scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(s => s.Equals(MicrosoftMailOptions.MailReadScope, StringComparison.OrdinalIgnoreCase)
                || s.Equals("Mail.Read", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads the claims of an ID token that came straight from the token endpoint over TLS, so the
    /// connection vouches for its issuer (OpenID Connect Core 3.1.3.7). Null when there is none or it
    /// cannot be read.
    /// </summary>
    public static MicrosoftSignIn? ReadSignIn(string? idToken)
    {
        var parts = (idToken ?? "").Split('.');
        if (parts.Length < 2 || parts[1].Length == 0) return null;
        try
        {
            using var claims = JsonDocument.Parse(GmailApiClient.DecodeBase64Url(parts[1]));
            string? Claim(string name) => claims.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return new MicrosoftSignIn(Claim("preferred_username"), Claim("email"), Claim("aud"));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private async Task<MicrosoftTokens> PostAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(MicrosoftMailOptions.HttpClientName);
        using var response = await http.PostAsync(options.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        TokenResponse? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize<TokenResponse>(body);
        }
        catch (JsonException)
        {
            // Reported below with the status code.
        }
        if (!response.IsSuccessStatusCode || parsed?.AccessToken is null)
        {
            var error = parsed?.Error ?? $"http_{(int)response.StatusCode}";
            // The description's first line names the cause; the rest is trace and correlation ids.
            var description = FirstLine(parsed?.ErrorDescription) ?? response.ReasonPhrase ?? "no details";
            throw new MicrosoftOAuthException(error, $"Microsoft refused the sign-in request ({error}: {description}).");
        }
        return new MicrosoftTokens(parsed.AccessToken, parsed.RefreshToken, parsed.ExpiresIn ?? 3600, parsed.Scope, parsed.IdToken);
    }

    /// <summary>The first line of an error description, whole: the lines after it are trace and correlation ids.</summary>
    internal static string? FirstLine(string? text)
    {
        var line = text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? null : line;
    }

    private void RequireConfigured()
    {
        if (!options.IsConfigured)
            throw new MailSyncException($"Microsoft sign-in is not set up on this server. Set {MicrosoftMailOptions.ClientIdVariable} and {MicrosoftMailOptions.ClientSecretVariable}.");
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("id_token")] public string? IdToken { get; set; }
        [JsonPropertyName("expires_in"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int? ExpiresIn { get; set; }
        [JsonPropertyName("scope")] public string? Scope { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }
}
