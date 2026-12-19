using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Mail;

public sealed record GoogleTokens(string AccessToken, string? RefreshToken, int ExpiresInSeconds, string? Scope);

/// <summary>Google refused a token request. <see cref="Error"/> is Google's error code, such as <c>invalid_grant</c>.</summary>
public sealed class GoogleOAuthException(string error, string message) : Exception(message)
{
    public string Error { get; } = error;
}

/// <summary>The Google OAuth 2.0 web-server flow: Gmail read access (KF-37) and Drive file locations (KF-41).</summary>
public sealed class GoogleOAuthClient(IHttpClientFactory httpFactory, GoogleMailOptions options)
{
    public string BuildAuthorizationUrl(string redirectUri, string state, string? loginHint, string? scope = null)
    {
        RequireConfigured();
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = scope ?? GoogleMailOptions.GmailReadOnlyScope,
            // offline + consent: Google returns a refresh token, which sync needs between visits.
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "false",
            ["state"] = state,
            ["login_hint"] = loginHint
        };
        var encoded = string.Join('&', query.Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
        return GoogleMailOptions.AuthorizationEndpoint + "?" + encoded;
    }

    public Task<GoogleTokens> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct)
    {
        RequireConfigured();
        return PostAsync(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = options.ClientId!,
            ["client_secret"] = options.ClientSecret!,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        }, ct);
    }

    public async Task<string> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        RequireConfigured();
        var tokens = await PostAsync(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = options.ClientId!,
            ["client_secret"] = options.ClientSecret!,
            ["grant_type"] = "refresh_token"
        }, ct);
        return tokens.AccessToken;
    }

    private async Task<GoogleTokens> PostAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(GoogleMailOptions.HttpClientName);
        using var response = await http.PostAsync(GoogleMailOptions.TokenEndpoint, new FormUrlEncodedContent(form), ct);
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
            var description = parsed?.ErrorDescription ?? response.ReasonPhrase ?? "no details";
            throw new GoogleOAuthException(error, $"Google refused the sign-in request ({error}: {description}).");
        }
        return new GoogleTokens(parsed.AccessToken, parsed.RefreshToken, parsed.ExpiresIn ?? 3600, parsed.Scope);
    }

    private void RequireConfigured()
    {
        if (!options.IsConfigured)
            throw new MailSyncException($"Google sign-in is not set up on this server. Set {GoogleMailOptions.ClientIdVariable} and {GoogleMailOptions.ClientSecretVariable}.");
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public int? ExpiresIn { get; set; }
        [JsonPropertyName("scope")] public string? Scope { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }
}
