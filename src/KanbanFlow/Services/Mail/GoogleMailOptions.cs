namespace KanbanFlow.Services.Mail;

/// <summary>
/// Google sign-in settings for Gmail accounts (KF-37), read from the environment like the LLM
/// settings. Without a client id and secret the app still imports .eml and .mbox files, but cannot
/// connect a Gmail account.
/// </summary>
public sealed record GoogleMailOptions(string? ClientId, string? ClientSecret, string? PublicBaseUrl)
{
    public const string ClientIdVariable = "KANBANFLOW_GOOGLE_CLIENT_ID";
    public const string ClientSecretVariable = "KANBANFLOW_GOOGLE_CLIENT_SECRET";

    /// <summary>The address people open KanbanFlow at, for the sign-in redirect (for example the tailnet name).</summary>
    public const string PublicUrlVariable = "KANBANFLOW_PUBLIC_URL";

    /// <summary>Read-only Gmail access: KanbanFlow never sends, labels, moves or marks mail.</summary>
    public const string GmailReadOnlyScope = "https://www.googleapis.com/auth/gmail.readonly";

    public const string HttpClientName = "KanbanFlow.Google";
    public static readonly Uri AuthorizationEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");
    public static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    public static readonly Uri GmailApiBase = new("https://gmail.googleapis.com/gmail/v1/users/me/");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public static GoogleMailOptions FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return new(Clean(read(ClientIdVariable)), Clean(read(ClientSecretVariable)), Clean(read(PublicUrlVariable))?.TrimEnd('/'));
    }
}
