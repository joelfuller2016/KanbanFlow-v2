using System.ComponentModel;
using System.Text;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for project mail (KF-37). They call the same services as the REST endpoints in
/// <see cref="MailEndpoints"/>; the stdio wrapper forwards the same tool names here
/// (<c>scripts/mail-tools.mjs</c>). Connecting a Gmail account is a browser sign-in, so it stays in
/// the UI: <c>get_mail_account</c> returns the path a person opens.
/// </summary>
[McpServerToolType]
public static class MailMcpTools
{
    private const string DefaultActor = "mcp-agent";

    /// <summary>Largest original source returned inline by <see cref="GetMailMessageSource"/>.</summary>
    public const int MaxInlineSourceBytes = 5 * 1024 * 1024;

    public sealed record MailAccountDetail(MailAccountView Account, bool GoogleConfigured, string ConnectGooglePath);

    [McpServerTool(Name = "list_mail_accounts")]
    [Description("List every mail account KanbanFlow reads, with its provider, connection state, last sync result, message count and the projects it is bound to. Bind one to a project with add_project_mail_account.")]
    public static Task<IReadOnlyList<MailAccountView>> ListMailAccounts(IMailAccountService accounts, CancellationToken cancellationToken = default) =>
        Run(() => accounts.ListAccountsAsync(cancellationToken));

    [McpServerTool(Name = "get_mail_account")]
    [Description("Get one mail account. connectGooglePath is the page a person opens in a browser to connect the account to Google; googleConfigured says whether this server has a Google client id and secret.")]
    public static Task<MailAccountDetail> GetMailAccount(IMailAccountService accounts, GoogleMailOptions google,
        [Description("The mail account id (from list_mail_accounts).")] int accountId, CancellationToken cancellationToken = default) =>
        Run(async () => new MailAccountDetail(await accounts.GetAccountAsync(accountId, cancellationToken), google.IsConfigured,
            $"/api/mail/accounts/{accountId}/connect/google"));

    [McpServerTool(Name = "create_mail_account")]
    [Description("Create a mail account without binding it to a project. provider is Gmail (default), ImportOnly, Microsoft365 or Imap. ownAddresses lists the owner's other addresses (aliases), which count as sent mail.")]
    public static Task<MailAccountView> CreateMailAccount(IMailAccountService accounts,
        [Description("The mailbox address.")] string address,
        [Description("Gmail, ImportOnly, Microsoft365 or Imap. Default Gmail.")] string? provider = null,
        string? displayName = null,
        [Description("Other addresses of the same owner, comma or line separated.")] string? ownAddresses = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => accounts.CreateAccountAsync(new MailAccountInput(address, provider, displayName, ownAddresses), Actor(actor), cancellationToken));

    [McpServerTool(Name = "update_mail_account")]
    [Description("Change a mail account's display name or own addresses. Omitted values stay; an empty ownAddresses clears them.")]
    public static Task<MailAccountView> UpdateMailAccount(IMailAccountService accounts, int accountId, string? displayName = null,
        string? ownAddresses = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => accounts.UpdateAccountAsync(accountId, new MailAccountUpdate(displayName, ownAddresses), Actor(actor), cancellationToken));

    [McpServerTool(Name = "delete_mail_account")]
    [Description("Delete a mail account, its project bindings and its copies of mail. Emails no other account holds are deleted with their stored files. This cannot be undone.")]
    public static Task<MailAccountDeletion> DeleteMailAccount(IMailAccountService accounts, int accountId, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => accounts.DeleteAccountAsync(accountId, Actor(actor), cancellationToken));

    [McpServerTool(Name = "disconnect_mail_account")]
    [Description("Forget a mail account's saved Google sign-in. Stored mail stays; sync stops until someone connects it again.")]
    public static Task<MailAccountView> DisconnectMailAccount(IMailAccountService accounts, int accountId, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => accounts.DisconnectAsync(accountId, Actor(actor), cancellationToken));

    [McpServerTool(Name = "list_project_mail_accounts")]
    [Description("List the mail accounts bound to a project, with each binding's filters: labels, start date, participant filter, whether every email in the account belongs to the project, and whether it syncs.")]
    public static Task<IReadOnlyList<ProjectMailBindingView>> ListProjectMailAccounts(IMailAccountService accounts,
        [Description("The project id (from list_projects).")] int projectId, CancellationToken cancellationToken = default) =>
        Run(() => accounts.ListBindingsAsync(projectId, cancellationToken));

    [McpServerTool(Name = "add_project_mail_account")]
    [Description("Bind a mail account to a project, by mailAccountId or by address (the account is created when missing). A project's mail is the account's mail on or after startDate, carrying one of labels when set, and involving one of participantFilter (addresses or @domains) when set.")]
    public static Task<ProjectMailBindingView> AddProjectMailAccount(IMailAccountService accounts,
        [Description("The project id (from list_projects).")] int projectId,
        int? mailAccountId = null,
        [Description("The mailbox address, when binding by address.")] string? address = null,
        [Description("Provider for a new account: Gmail (default), ImportOnly, Microsoft365 or Imap.")] string? provider = null,
        string? displayName = null,
        string? ownAddresses = null,
        [Description("Gmail labels or folder names, comma separated, matched in any case (a comma in a label's name is written as a space); empty means all mail.")] string? labels = null,
        [Description("Only mail sent on or after this date belongs to the project.")] DateTime? startDate = null,
        [Description("Addresses or @domains, comma separated; when set, only mail with a matching sender or recipient belongs to the project.")] string? participantFilter = null,
        [Description("Every email in this account belongs to this project.")] bool? allMailBelongsToProject = null,
        bool? syncEnabled = null,
        string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => accounts.AddBindingAsync(projectId, new MailBindingInput(mailAccountId, address, provider, displayName, ownAddresses, labels, startDate,
            participantFilter, allMailBelongsToProject, syncEnabled), Actor(actor), cancellationToken));

    [McpServerTool(Name = "update_project_mail_account")]
    [Description("Change a project binding's filters. Omitted values stay; empty labels or participantFilter clear that filter; clearStartDate removes the start date.")]
    public static Task<ProjectMailBindingView> UpdateProjectMailAccount(IMailAccountService accounts, int projectId, int bindingId,
        string? labels = null, DateTime? startDate = null, bool? clearStartDate = null, string? participantFilter = null,
        bool? allMailBelongsToProject = null, bool? syncEnabled = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => accounts.UpdateBindingAsync(projectId, bindingId, new MailBindingUpdate(labels, startDate, clearStartDate ?? false,
            participantFilter, allMailBelongsToProject, syncEnabled), Actor(actor), cancellationToken));

    [McpServerTool(Name = "remove_project_mail_account")]
    [Description("Unbind a mail account from a project. The account and its stored mail stay.")]
    public static Task<string> RemoveProjectMailAccount(IMailAccountService accounts, int projectId, int bindingId, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            await accounts.UnbindAsync(projectId, bindingId, Actor(actor), cancellationToken);
            return $"Binding {bindingId} removed from project {projectId}.";
        });

    [McpServerTool(Name = "sync_mail_account")]
    [Description("Sync a connected Gmail account now. It only reads the mailbox: the first sync lists all mail, later syncs read Gmail's history. Returns how many emails were downloaded. Fails when a sync of the account is already running.")]
    public static Task<MailSyncResult> SyncMailAccount(IMailSyncService sync, int accountId, CancellationToken cancellationToken = default) =>
        Run(() => sync.SyncAccountAsync(accountId, cancellationToken));

    [McpServerTool(Name = "import_project_mail_message")]
    [Description("Import one email, given as its full RFC 822 source text, into a project's mailbox. accountAddress is the mailbox it came from; the account is created import-only and bound to the project when needed. Importing the same email again adds nothing.")]
    public static Task<MailImportResult> ImportProjectMailMessage(IMailImportService importer, IMailAccountService accounts,
        int projectId, string accountAddress,
        [Description("The complete email source (headers and body), as in an .eml file.")] string rawEmail,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(rawEmail)) throw new ValidationException("rawEmail is required.");
            var binding = await accounts.EnsureBindingForImportAsync(projectId, accountAddress, Actor(actor), cancellationToken);
            return await importer.ImportAsync(new MailImportRequest(binding.Account.Id, Encoding.UTF8.GetBytes(rawEmail)), cancellationToken);
        });

    [McpServerTool(Name = "list_project_mail")]
    [Description("List a project's emails, newest first: each email's sender, recipients, date, kind (Email, Meeting, FileShare, Notification), direction and snippet. Page with cursor = nextCursor. Filter by conversationId, kind, direction (Inbound or Outbound), accountId, query text and sentFrom/sentTo.")]
    public static Task<MailMessagePage> ListProjectMail(IMailQueryService mail,
        [Description("The project id (from list_projects).")] int projectId,
        [Description("Page size, 1-200; default 50.")] int? limit = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        int? conversationId = null, string? kind = null, string? direction = null, int? accountId = null,
        [Description("Text to find in the subject, sender or snippet.")] string? query = null,
        DateTime? sentFrom = null, DateTime? sentTo = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.ListProjectMessagesAsync(projectId, new MailMessageQuery(limit, cursor, conversationId, kind, direction, accountId, query,
            sentFrom, sentTo), cancellationToken));

    [McpServerTool(Name = "list_project_conversations")]
    [Description("List the conversations holding a project's emails, most recent first, with participants and the latest email. Page with cursor = nextCursor.")]
    public static Task<MailConversationPage> ListProjectConversations(IMailQueryService mail, int projectId, int? limit = null, string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.ListProjectConversationsAsync(projectId, limit, cursor, cancellationToken));

    [McpServerTool(Name = "get_mail_message")]
    [Description("Get one email in full: headers, text and sanitized HTML body, meeting or shared-file details, attachments with download paths, and the accounts that hold it.")]
    public static Task<MailMessageDetail> GetMailMessage(IMailQueryService mail, int messageId, CancellationToken cancellationToken = default) =>
        Run(() => mail.GetMessageAsync(messageId, cancellationToken));

    [McpServerTool(Name = "get_mail_conversation")]
    [Description("Get a conversation's emails in date order. With projectId, only that project's emails are listed.")]
    public static Task<MailConversationDetail> GetMailConversation(IMailQueryService mail, int conversationId, int? projectId = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.GetConversationAsync(conversationId, projectId, cancellationToken));

    [McpServerTool(Name = "get_mail_message_source")]
    [Description("Get an email's original RFC 822 source as text, up to 5 MB, unchanged. Larger emails, and ones with 8-bit text in a character set other than UTF-8, fail with the REST path to download instead.")]
    public static Task<string> GetMailMessageSource(IMailQueryService mail, int messageId, CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            var (_, path) = await mail.GetRawFileAsync(messageId, cancellationToken);
            var length = new FileInfo(path).Length;
            if (length > MaxInlineSourceBytes)
                throw new ValidationException($"Email {messageId} is {length / 1024} KB, more than MCP returns. Download it from /api/mail/messages/{messageId}/raw.");
            // The original as it is, or not at all: a UTF-8 reading of 8-bit text in another character set would alter it,
            // and importing that text again would store the altered form.
            try
            {
                return StrictUtf8.GetString(await File.ReadAllBytesAsync(path, cancellationToken));
            }
            catch (DecoderFallbackException)
            {
                throw new ValidationException($"Email {messageId}'s original holds 8-bit text in a character set other than UTF-8, so MCP cannot "
                    + $"return it unchanged. Download it from /api/mail/messages/{messageId}/raw.");
            }
        });

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string Actor(string? actor) => string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim();

    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or MailAccountNotFoundException or MailBindingNotFoundException
            or MailMessageNotFoundException or MailConversationNotFoundException or ValidationException or MailSyncBusyException or MailSyncException)
        {
            throw new McpException(ex.Message);
        }
    }
}
