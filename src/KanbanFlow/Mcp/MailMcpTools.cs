using System.ComponentModel;
using System.Text;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for project mail (KF-37, KF-43). They call the same services as the REST endpoints
/// in <see cref="MailEndpoints"/>; the stdio wrapper forwards the same tool names here
/// (<c>scripts/mail-tools.mjs</c>). Connecting a Gmail or Microsoft 365 account is a browser sign-in,
/// so it stays in the UI: <c>get_mail_account</c> returns the paths a person opens. IMAP settings and
/// passwords are saved with <c>set_mail_account_imap</c>.
/// </summary>
[McpServerToolType]
public static class MailMcpTools
{
    private const string DefaultActor = "mcp-agent";

    /// <summary>Largest original source returned inline by <see cref="GetMailMessageSource"/>.</summary>
    public const int MaxInlineSourceBytes = 5 * 1024 * 1024;

    public sealed record MailAccountDetail(MailAccountView Account, bool GoogleConfigured, string ConnectGooglePath, bool MicrosoftConfigured,
        string ConnectMicrosoftPath);

    [McpServerTool(Name = "list_mail_accounts")]
    [Description("List every mail account KanbanFlow reads, with its provider, connection state, last sync result, message count and the projects it is bound to. Bind one to a project with add_project_mail_account.")]
    public static Task<IReadOnlyList<MailAccountView>> ListMailAccounts(IMailAccountService accounts, CancellationToken cancellationToken = default) =>
        Run(() => accounts.ListAccountsAsync(cancellationToken));

    [McpServerTool(Name = "get_mail_account")]
    [Description("Get one mail account. connectGooglePath and connectMicrosoftPath are the pages a person opens in a browser to connect the account to Google or to Microsoft 365; googleConfigured and microsoftConfigured say whether this server has that provider's client id and secret. An IMAP account's server settings are in account.imap; its password is never returned.")]
    public static Task<MailAccountDetail> GetMailAccount(IMailAccountService accounts, GoogleMailOptions google, MicrosoftMailOptions microsoft,
        [Description("The mail account id (from list_mail_accounts).")] int accountId, CancellationToken cancellationToken = default) =>
        Run(async () => new MailAccountDetail(await accounts.GetAccountAsync(accountId, cancellationToken), google.IsConfigured,
            $"/api/mail/accounts/{accountId}/connect/google", microsoft.IsConfigured, $"/api/mail/accounts/{accountId}/connect/microsoft"));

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
    [Description("Change a mail account's display name, own addresses, or whether AI reads its mail (aiReadingEnabled). Omitted values stay; an empty ownAddresses clears them.")]
    public static Task<MailAccountView> UpdateMailAccount(IMailAccountService accounts, int accountId, string? displayName = null,
        string? ownAddresses = null, bool? aiReadingEnabled = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => accounts.UpdateAccountAsync(accountId, new MailAccountUpdate(displayName, ownAddresses, aiReadingEnabled), Actor(actor), cancellationToken));

    [McpServerTool(Name = "delete_mail_account")]
    [Description("Delete a mail account, its project bindings and its copies of mail. Emails no other account holds are deleted with their stored files. This cannot be undone.")]
    public static Task<MailAccountDeletion> DeleteMailAccount(IMailAccountService accounts, int accountId, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => accounts.DeleteAccountAsync(accountId, Actor(actor), cancellationToken));

    [McpServerTool(Name = "disconnect_mail_account")]
    [Description("Forget a mail account's saved sign-in: its Google or Microsoft sign-in, or its IMAP password (the IMAP server settings stay). Stored mail stays; sync stops until someone connects it again.")]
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

    [McpServerTool(Name = "set_mail_account_imap")]
    [Description("Save an IMAP account's server settings and its password or app password, and make it an IMAP account. Omitted values stay; host, port and useSsl default to the preset for the address's domain (Gmail, Yahoo Mail, AOL, iCloud, Proton Mail Bridge) and username to the address. The password is stored encrypted and never returned; omit it to keep the saved one. Then sync with sync_mail_account, which checks the sign-in.")]
    public static Task<MailAccountView> SetMailAccountImap(ImapConnectionService imap,
        [Description("The mail account id (from list_mail_accounts).")] int accountId,
        [Description("The IMAP server, such as imap.example.com.")] string? host = null,
        [Description("The IMAP port: 993 with SSL, 143 without.")] int? port = null,
        [Description("TLS from the start of the connection (port 993). Without it the connection must upgrade with STARTTLS, except to a server on this machine.")] bool? useSsl = null,
        [Description("The IMAP username; default the mailbox address.")] string? username = null,
        [Description("The password or app password. Omit to keep the saved one.")] string? password = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => imap.SaveAsync(accountId, new ImapSettingsInput(host, port, useSsl, username, password), Actor(actor), cancellationToken));

    [McpServerTool(Name = "sync_mail_account")]
    [Description("Sync a connected Gmail, Microsoft 365 or IMAP account now. It only reads the mailbox: the first sync lists all mail (Gmail) or the Inbox and Sent folders (Microsoft 365, IMAP); later syncs read only what changed. Returns how many emails were downloaded. Fails when a sync of the account is already running.")]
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
    [Description("List a project's emails, newest first, each with its sender, recipients, date, kind (Email, Meeting, FileShare, Notification), direction, snippet and link state in the project (Verified, Suggested, None, Rejected). scope=project (default) lists the project's mail; scope=all lists every email in the project's accounts. Page with cursor = nextCursor. Filter by conversationId, kind, direction (Inbound or Outbound), accountId, query text, sentFrom/sentTo, linkState (verified, suggested, unlinked, rejected), participant (address or @domain), waitingOnReply, hasAttachments, taskId, personId and companyId (from list_people and list_companies).")]
    public static Task<MailMessagePage> ListProjectMail(IMailQueryService mail,
        [Description("The project id (from list_projects).")] int projectId,
        [Description("Page size, 1-200; default 50.")] int? limit = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        int? conversationId = null, string? kind = null, string? direction = null, int? accountId = null,
        [Description("Text to find in the subject, sender or snippet.")] string? query = null,
        DateTime? sentFrom = null, DateTime? sentTo = null,
        [Description("project (default) or all.")] string? scope = null,
        [Description("verified, suggested, unlinked or rejected (rejected lists the marked mail from all of the project's mail, whatever the scope).")] string? linkState = null,
        [Description("An address or @domain among the sender and recipients.")] string? participant = null,
        [Description("Only emails still waiting on a reply: the latest in their conversation, received, not a notice.")] bool? waitingOnReply = null,
        bool? hasAttachments = null,
        [Description("Only emails linked to this task.")] int? taskId = null,
        [Description("Only emails this person sent or received (from list_people).")] int? personId = null,
        [Description("Only emails any of this company's people sent or received (from list_companies).")] int? companyId = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.ListProjectMessagesAsync(projectId, new MailMessageQuery(limit, cursor, conversationId, kind, direction, accountId, query,
            sentFrom, sentTo, scope, linkState, participant, waitingOnReply, hasAttachments, taskId, personId, companyId), cancellationToken));

    [McpServerTool(Name = "list_project_conversations")]
    [Description("List the conversations holding a project's emails, most recent first, with participants and the latest email. scope=project (default) or all. Page with cursor = nextCursor.")]
    public static Task<MailConversationPage> ListProjectConversations(IMailQueryService mail, int projectId, int? limit = null, string? cursor = null,
        [Description("project (default) or all.")] string? scope = null, CancellationToken cancellationToken = default) =>
        Run(() => mail.ListProjectConversationsAsync(projectId, limit, cursor, cancellationToken, scope));

    [McpServerTool(Name = "get_mail_message")]
    [Description("Get one email in full: headers, text and sanitized HTML body, meeting or shared-file details, attachments with download paths, and the accounts that hold it. With projectId, the result includes its link state in that project.")]
    public static Task<MailMessageDetail> GetMailMessage(IMailQueryService mail, int messageId, int? projectId = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.GetMessageAsync(messageId, cancellationToken, projectId));

    [McpServerTool(Name = "get_mail_conversation")]
    [Description("Get a conversation's emails in date order. With projectId, only that project's emails are listed (scope=all lists every email of the conversation in the project's accounts).")]
    public static Task<MailConversationDetail> GetMailConversation(IMailQueryService mail, int conversationId, int? projectId = null,
        string? scope = null, CancellationToken cancellationToken = default) =>
        Run(() => mail.GetConversationAsync(conversationId, projectId, cancellationToken, scope));

    [McpServerTool(Name = "get_project_mail_timeline")]
    [Description("Get the project timeline: one row per conversation, most recent first, with each email's date, direction, kind and sender. scope=project (default) or all; limit 1-500, default 100.")]
    public static Task<MailTimeline> GetProjectMailTimeline(IMailQueryService mail, int projectId, string? scope = null, int? limit = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.GetProjectTimelineAsync(projectId, scope, limit, cancellationToken));

    public sealed record MailParticipantCount(string? Name, string Address, int Count);

    [McpServerTool(Name = "list_project_mail_participants")]
    [Description("List the people who appear most in a project's mail (senders and recipients, the person behind a 'via' notice, never the mailbox owner), with how many emails each appears in.")]
    public static Task<IReadOnlyList<MailParticipantCount>> ListProjectMailParticipants(IMailQueryService mail, int projectId, string? scope = null,
        int? limit = null, CancellationToken cancellationToken = default) =>
        Run(async () => (IReadOnlyList<MailParticipantCount>)(await mail.ListProjectParticipantsAsync(projectId, scope, limit ?? 50, cancellationToken))
            .Select(p => new MailParticipantCount(p.Participant.Name, p.Participant.Address, p.Count)).ToList());

    [McpServerTool(Name = "list_task_mail")]
    [Description("List the emails linked to a task, directly or through their conversation, newest first, with the total. Page with cursor = nextCursor.")]
    public static Task<MailMessagePage> ListTaskMail(IMailQueryService mail, int taskId,
        [Description("Page size, 1-200; default 50.")] int? limit = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => mail.ListTaskMessagesAsync(taskId, limit, cursor, cancellationToken));

    [McpServerTool(Name = "link_project_mail")]
    [Description("Link an email (messageId) or a whole conversation (conversationId) to the project, or to one of its tasks (taskId) or features (featureId). state is Verified (default) or Suggested; a suggestion should carry evidence and a 0-1 confidence. Linking again updates the same link. A Verified link, or any link with source User, clears an earlier rejection; a suggestion from a rule, the thread, AI or a tie is refused on mail marked not this project.")]
    public static Task<MailLinkView> LinkProjectMail(IMailLinkService links, int projectId, int? messageId = null, int? conversationId = null,
        int? taskId = null, int? featureId = null,
        [Description("Verified (default) or Suggested.")] string? state = null,
        [Description("User (default), Rule, Thread, Ai or Tie.")] string? source = null,
        double? confidence = null, string? evidence = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => links.SetLinkAsync(projectId, new MailLinkInput(messageId, conversationId, taskId, featureId, state, source, confidence, evidence),
            Actor(actor), cancellationToken));

    [McpServerTool(Name = "list_project_mail_links")]
    [Description("List a project's email links, optionally for one email (with its conversation's links), one conversation or one task.")]
    public static Task<IReadOnlyList<MailLinkView>> ListProjectMailLinks(IMailLinkService links, int projectId, int? messageId = null,
        int? conversationId = null, int? taskId = null, CancellationToken cancellationToken = default) =>
        Run(() => links.ListLinksAsync(projectId, messageId, conversationId, taskId, cancellationToken));

    [McpServerTool(Name = "remove_project_mail_link")]
    [Description("Remove one email link (use list_project_mail_links for its id). Removing a rejection lets rules and suggestions apply again; removing a link AI suggested keeps that suggestion from coming back with a later reading of the email.")]
    public static Task<string> RemoveProjectMailLink(IMailLinkService links, int projectId, int linkId, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            await links.RemoveLinkAsync(projectId, linkId, Actor(actor), cancellationToken);
            return $"Link {linkId} removed from project {projectId}.";
        });

    [McpServerTool(Name = "reject_project_mail")]
    [Description("Mark an email (messageId) or a whole conversation (conversationId) as not belonging to the project: its links here are removed (for a conversation, its emails' own links too) and no rule or suggestion brings it back until the rejection is removed.")]
    public static Task<MailLinkView> RejectProjectMail(IMailLinkService links, int projectId, int? messageId = null, int? conversationId = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => links.RejectAsync(projectId, messageId, conversationId, Actor(actor), cancellationToken));

    [McpServerTool(Name = "get_mail_insight")]
    [Description("Get what AI read in an email: its summary, kind, importance, whether it needs a reply, the next step, people, companies, requests (who asked whom for what, by when), decisions, dates, files, and project and task suggestions with confidence and evidence. Status is Pending, Done or Failed.")]
    public static Task<MailInsightView?> GetMailInsight(IMailAiService ai, int messageId, CancellationToken cancellationToken = default) =>
        Run(() => ai.GetMessageInsightAsync(messageId, cancellationToken));

    [McpServerTool(Name = "read_mail_with_ai")]
    [Description("Read one email with AI now, even if it was read before, and refresh its conversation's summary. Suggestions become suggested links in the projects whose accounts hold the email, never over a person's own decision.")]
    public static Task<MailInsightView> ReadMailWithAi(IMailAiService ai, int messageId, CancellationToken cancellationToken = default) =>
        Run(() => ai.ReadMessageAsync(messageId, force: true, cancellationToken));

    [McpServerTool(Name = "get_conversation_insight")]
    [Description("Get a conversation's AI summary: the summary, open questions and decisions.")]
    public static Task<MailInsightView?> GetConversationInsight(IMailAiService ai, int conversationId, CancellationToken cancellationToken = default) =>
        Run(() => ai.GetConversationInsightAsync(conversationId, cancellationToken));

    [McpServerTool(Name = "summarize_conversation_with_ai")]
    [Description("Summarize a conversation with AI now.")]
    public static Task<MailInsightView> SummarizeConversationWithAi(IMailAiService ai, int conversationId, CancellationToken cancellationToken = default) =>
        Run(() => ai.SummarizeConversationAsync(conversationId, cancellationToken));

    [McpServerTool(Name = "run_mail_ai")]
    [Description("Read up to max waiting emails with AI now (default 10, at most 100), newest first. Emails of accounts with AI reading switched off are skipped.")]
    public static Task<MailAiBatchResult> RunMailAi(IMailAiService ai, int? max = null, CancellationToken cancellationToken = default) =>
        Run(() => ai.ReadPendingAsync(max, cancellationToken));

    [McpServerTool(Name = "get_mail_ai_prompt")]
    [Description("Get the current instructions AI follows when it reads an email, with their version.")]
    public static Task<MailAiPromptView> GetMailAiPrompt(IMailAiService ai, CancellationToken cancellationToken = default) =>
        Run(() => ai.GetPromptAsync(cancellationToken));

    [McpServerTool(Name = "update_mail_ai_prompt")]
    [Description("Save new instructions for AI reading as the next version. Emails from the last 30 days that were read with an older version are read again.")]
    public static Task<MailAiPromptView> UpdateMailAiPrompt(IMailAiService ai, string text, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => ai.UpdatePromptAsync(text, Actor(actor), cancellationToken));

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
            or MailMessageNotFoundException or MailConversationNotFoundException or MailLinkNotFoundException or TaskNotFoundException
            or ValidationException or MailSyncBusyException or MailSyncException)
        {
            throw new McpException(ex.Message);
        }
    }
}
