namespace KanbanFlow.Services.Mail;

public sealed class MailAccountNotFoundException(int accountId) : Exception($"Mail account {accountId} not found.")
{
    public int AccountId { get; } = accountId;
}

public sealed class MailBindingNotFoundException(int projectId, int bindingId)
    : Exception($"Mail account binding {bindingId} not found on project {projectId}.")
{
    public int ProjectId { get; } = projectId;
    public int BindingId { get; } = bindingId;
}

public sealed class MailLinkNotFoundException(int projectId, int linkId)
    : Exception($"Mail link {linkId} not found on project {projectId}.")
{
    public int ProjectId { get; } = projectId;
    public int LinkId { get; } = linkId;
}

public sealed class MailMessageNotFoundException(int messageId) : Exception($"Email {messageId} not found.")
{
    public int MessageId { get; } = messageId;
}

public sealed class MailConversationNotFoundException(int conversationId) : Exception($"Conversation {conversationId} not found.")
{
    public int ConversationId { get; } = conversationId;
}

/// <summary>A sync of the account is already running; the caller should wait and read the status.</summary>
public sealed class MailSyncBusyException(int accountId) : Exception($"A sync of mail account {accountId} is already running.")
{
    public int AccountId { get; } = accountId;
}

/// <summary>A provider call failed in a way the user has to act on, such as reconnecting the account.</summary>
public sealed class MailSyncException(string message, Exception? inner = null) : Exception(message, inner);
