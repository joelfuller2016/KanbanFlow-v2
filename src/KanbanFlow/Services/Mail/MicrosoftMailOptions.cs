using System.Text.RegularExpressions;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Microsoft sign-in settings for Microsoft 365 and Outlook.com accounts (KF-43), read from the
/// environment like <see cref="GoogleMailOptions"/>. Without a client id and secret the app cannot
/// connect a Microsoft 365 account; import and the other providers still work.
/// </summary>
public sealed partial record MicrosoftMailOptions(string? ClientId, string? ClientSecret, string Tenant, string? PublicBaseUrl)
{
    public const string ClientIdVariable = "KANBANFLOW_MICROSOFT_CLIENT_ID";
    public const string ClientSecretVariable = "KANBANFLOW_MICROSOFT_CLIENT_SECRET";

    /// <summary>Who can sign in: <c>common</c> (work, school and personal accounts), <c>organizations</c>, <c>consumers</c>, or one tenant's id or domain.</summary>
    public const string TenantVariable = "KANBANFLOW_MICROSOFT_TENANT";
    public const string DefaultTenant = "common";

    /// <summary>Delegated read-only mail access: KanbanFlow never sends, moves, flags or marks mail.</summary>
    public const string MailReadScope = "https://graph.microsoft.com/Mail.Read";

    /// <summary>Reads the signed-in mailbox's own addresses (<c>/me</c>), to check it is the account's mailbox.</summary>
    public const string UserReadScope = "https://graph.microsoft.com/User.Read";

    /// <summary>
    /// What a sign-in asks for. <c>offline_access</c> returns the refresh token sync needs between
    /// visits; <c>openid profile email</c> and <c>User.Read</c> only name the signed-in mailbox, which must match the account.
    /// </summary>
    public const string Scopes = "openid profile email offline_access " + MailReadScope + " " + UserReadScope;

    public const string HttpClientName = "KanbanFlow.Microsoft";
    public static readonly Uri GraphApiBase = new("https://graph.microsoft.com/v1.0/me/");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret) && IsValidTenant(Tenant);

    public Uri AuthorizationEndpoint => new($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize");
    public Uri TokenEndpoint => new($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token");

    /// <summary>A tenant segment the identity platform accepts: a name such as <c>common</c>, a GUID, or a domain.</summary>
    public static bool IsValidTenant(string? tenant) => tenant is { Length: > 0 and <= 255 } && TenantPattern().IsMatch(tenant);

    public static MicrosoftMailOptions FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return new(Clean(read(ClientIdVariable)), Clean(read(ClientSecretVariable)), Clean(read(TenantVariable)) ?? DefaultTenant,
            Clean(read(GoogleMailOptions.PublicUrlVariable))?.TrimEnd('/'));
    }

    // A record prints every property; keep the client secret out of logs and debugger views.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"ClientId = {ClientId}, Tenant = {Tenant}, PublicBaseUrl = {PublicBaseUrl}, IsConfigured = {IsConfigured}");
        return true;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]*$")]
    private static partial Regex TenantPattern();
}
