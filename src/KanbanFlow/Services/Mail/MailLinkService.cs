using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>Links an email, or a whole conversation, to the project or to one of its features or tasks.</summary>
/// <param name="State"><c>Verified</c> (default) or <c>Suggested</c>. Use <see cref="IMailLinkService.RejectAsync"/> for "not this project".</param>
/// <param name="Source"><c>User</c> (default), <c>Rule</c>, <c>Thread</c>, <c>Ai</c> or <c>Tie</c>.</param>
/// <param name="Confidence">Omitted, an existing link keeps its own (verifying a suggestion keeps why it was suggested).</param>
/// <param name="Evidence">Omitted, an existing link keeps its own.</param>
public sealed record MailLinkInput(
    int? MessageId = null,
    int? ConversationId = null,
    int? TaskId = null,
    int? FeatureId = null,
    string? State = null,
    string? Source = null,
    double? Confidence = null,
    string? Evidence = null);

public sealed record MailLinkView(int Id, int ProjectId, int? MessageId, int? ConversationId, int? FeatureId, int? TaskId, string? TaskName,
    string State, string Source, double? Confidence, string? Evidence, DateTime CreatedAt, DateTime UpdatedAt);

public interface IMailLinkService
{
    /// <summary>
    /// Creates or updates the link between one email or conversation and the project (or a feature or
    /// task in it). A verified link, or any link a person makes (source User), clears an earlier "not this
    /// project" on the same email or conversation. A suggestion from a rule, the thread, AI or a tie never
    /// does: on mail marked "not this project" it is refused.
    /// </summary>
    Task<MailLinkView> SetLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Saves a link as <see cref="SetLinkAsync"/> does, unless a person has already decided about the email
    /// in the project: it or its conversation is marked "not this project", or the same link (same task, or
    /// none) was made or verified by a person. The check and the write share one transaction, so a decision
    /// made while AI read the email always stands. Returns null when nothing was saved.
    /// </summary>
    Task<MailLinkView?> SuggestLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Changes one link between Verified and Suggested and nothing else: its email or conversation, task,
    /// feature, source, confidence and evidence stay as they are.
    /// </summary>
    Task<MailLinkView> SetLinkStateAsync(int projectId, int linkId, string? state, string? actor, CancellationToken ct = default);

    Task<IReadOnlyList<MailLinkView>> ListLinksAsync(int projectId, int? messageId, int? conversationId, int? taskId, CancellationToken ct = default);

    /// <summary>Removes one link. A removed rejection lets rules and suggestions apply again.</summary>
    Task RemoveLinkAsync(int projectId, int linkId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// "Not this project": removes the email's or conversation's links here and records a rejection. Rejecting a
    /// conversation also removes the links its emails have here, apart from a mark on a single email.
    /// </summary>
    Task<MailLinkView> RejectAsync(int projectId, int? messageId, int? conversationId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Undoes "not this project" for one email: its own mark goes, and a mark on its whole conversation becomes
    /// one on each of the conversation's other emails, so only this email comes back. With
    /// <paramref name="wholeConversation"/>, every mark on the conversation and on its emails goes instead.
    /// </summary>
    Task UndoRejectionAsync(int projectId, int messageId, bool wholeConversation, string? actor, CancellationToken ct = default);
}

/// <summary>Email links (KF-38). Every change goes through the audited save boundary, so it shows in the project and task history.</summary>
public sealed class MailLinkService(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time) : IMailLinkService
{
    public async Task<MailLinkView> SetLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default) =>
        (await SaveLinkAsync(projectId, input, actor, keepDecisions: false, ct))!;

    public Task<MailLinkView?> SuggestLinkAsync(int projectId, MailLinkInput input, string? actor, CancellationToken ct = default) =>
        SaveLinkAsync(projectId, input, actor, keepDecisions: true, ct);

    private async Task<MailLinkView?> SaveLinkAsync(int projectId, MailLinkInput input, string? actor, bool keepDecisions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var state = ParseState(input.State);
        if (state == MailLinkState.Rejected)
            throw new ValidationException("Use the reject operation to mark mail as not belonging to the project.");
        var source = ParseSource(input.Source);
        // Only a verified link, or one a person makes, overrides "not this project". A suggestion from a rule, the
        // thread, AI or a tie never brings rejected mail back.
        var overridesRejection = state == MailLinkState.Verified || source == MailLinkSource.User;
        if (input.Confidence is double confidence && (confidence < 0 || confidence > 1 || double.IsNaN(confidence)))
            throw new ValidationException("confidence is between 0 and 1.");
        var evidence = NormalizeEvidence(input.Evidence);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await ValidateTargetAsync(db, projectId, input.MessageId, input.ConversationId, ct);
        if (input.TaskId is int taskId
            && !await db.Tasks.AnyAsync(t => t.Id == taskId && t.Feature.ProjectId == projectId, ct))
            throw new ValidationException($"Task {taskId} is not in project {projectId}.");
        if (input.FeatureId is int featureId && !await db.Features.AnyAsync(f => f.Id == featureId && f.ProjectId == projectId, ct))
            throw new ValidationException($"Feature {featureId} is not in project {projectId}.");

        var now = time.GetUtcNow().UtcDateTime;
        // The write transaction comes before the lookup, so two requests linking the same email at once update
        // one link instead of each adding its own.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (keepDecisions && await HasDecisionAsync(db, projectId, input, ct)) return null;
        if (!overridesRejection && await IsRejectedAsync(db, projectId, input.MessageId, input.ConversationId, ct))
            throw new ValidationException((input.MessageId is int rejected ? $"Email {rejected} or its conversation is" : $"Conversation {input.ConversationId} is")
                + " marked not this project's mail, and only a verified link, or one a person makes, changes that.");
        if (overridesRejection)
            await OverrideRejectionsAsync(db, projectId, input.MessageId, input.ConversationId, now, ct);
        var sameTarget = await db.MailLinks.Where(l => l.ProjectId == projectId
            && l.MailMessageId == input.MessageId && l.MailConversationId == input.ConversationId).ToListAsync(ct);
        // Linking overrides an earlier "not this project" on the same email or conversation (a suggestion was refused above).
        db.MailLinks.RemoveRange(sameTarget.Where(l => l.State == MailLinkState.Rejected));
        var link = sameTarget.FirstOrDefault(l => l.State != MailLinkState.Rejected && l.TaskItemId == input.TaskId && l.FeatureId == input.FeatureId);
        if (link is null)
        {
            link = new MailLink
            {
                ProjectId = projectId,
                MailMessageId = input.MessageId,
                MailConversationId = input.ConversationId,
                TaskItemId = input.TaskId,
                FeatureId = input.FeatureId,
                CreatedAt = now
            };
            db.MailLinks.Add(link);
        }
        link.State = state;
        link.Source = source;
        link.Confidence = input.Confidence ?? link.Confidence;
        link.Evidence = evidence ?? link.Evidence;
        link.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return (await ToViewsAsync(db, [link], ct))[0];
    }

    public async Task<IReadOnlyList<MailLinkView>> ListLinksAsync(int projectId, int? messageId, int? conversationId, int? taskId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
        var links = db.MailLinks.AsNoTracking().Where(l => l.ProjectId == projectId);
        if (messageId is int message)
        {
            var conversation = await db.MailMessages.AsNoTracking().Where(m => m.Id == message).Select(m => m.ConversationId).FirstOrDefaultAsync(ct);
            links = links.Where(l => l.MailMessageId == message || (conversation != null && l.MailConversationId == conversation));
        }
        if (conversationId is int conversationFilter) links = links.Where(l => l.MailConversationId == conversationFilter
            || (l.MailMessage != null && l.MailMessage.ConversationId == conversationFilter));
        if (taskId is int task) links = links.Where(l => l.TaskItemId == task);
        return await ToViewsAsync(db, await links.OrderBy(l => l.Id).ToListAsync(ct), ct);
    }

    public async Task<MailLinkView> SetLinkStateAsync(int projectId, int linkId, string? state, string? actor, CancellationToken ct = default)
    {
        var parsed = ParseState(state);
        if (parsed == MailLinkState.Rejected)
            throw new ValidationException("Use the reject operation to mark mail as not belonging to the project.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var link = await db.MailLinks.FirstOrDefaultAsync(l => l.Id == linkId && l.ProjectId == projectId, ct)
            ?? throw new MailLinkNotFoundException(projectId, linkId);
        if (link.State == MailLinkState.Rejected)
            throw new ValidationException("This link records \"not this project\". Remove it, or link the email again, instead.");
        if (link.State != parsed)
        {
            link.State = parsed;
            link.UpdatedAt = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
        return (await ToViewsAsync(db, [link], ct))[0];
    }

    public async Task RemoveLinkAsync(int projectId, int linkId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var link = await db.MailLinks.FirstOrDefaultAsync(l => l.Id == linkId && l.ProjectId == projectId, ct)
            ?? throw new MailLinkNotFoundException(projectId, linkId);
        db.MailLinks.Remove(link);
        if (link is { Source: MailLinkSource.Ai, State: MailLinkState.Suggested, MailMessageId: int messageId }
            && await db.MailInsights.FirstOrDefaultAsync(i => i.MailMessageId == messageId, ct) is { } reading)
        {
            // A person removed what AI suggested: a later reading of the email never suggests it again (HasDecisionAsync).
            var key = MailInsight.DismissalKey(projectId, link.TaskItemId);
            if (reading.DismissedSuggestions?.Contains(key, StringComparison.Ordinal) != true)
                reading.DismissedSuggestions = (reading.DismissedSuggestions ?? "").TrimEnd('|') + key;
        }
        await db.SaveChangesWithAuditAsync(actor, ct);
    }

    public async Task<MailLinkView> RejectAsync(int projectId, int? messageId, int? conversationId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await ValidateTargetAsync(db, projectId, messageId, conversationId, ct);
        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var sameTarget = await db.MailLinks.Where(l => l.ProjectId == projectId
            && l.MailMessageId == messageId && l.MailConversationId == conversationId).ToListAsync(ct);
        var rejection = sameTarget.FirstOrDefault(l => l.State == MailLinkState.Rejected);
        db.MailLinks.RemoveRange(sameTarget.Where(l => l != rejection));
        if (conversationId is int conversation)
        {
            // The conversation's emails take their own links here with it, as reject_project_mail says. A mark on a
            // single email stays, so undoing the conversation's mark leaves that email marked.
            db.MailLinks.RemoveRange(await db.MailLinks.Where(l => l.ProjectId == projectId && l.State != MailLinkState.Rejected
                && l.MailMessageId != null && l.MailMessage!.ConversationId == conversation).ToListAsync(ct));
        }
        if (rejection is null)
        {
            rejection = new MailLink
            {
                ProjectId = projectId,
                MailMessageId = messageId,
                MailConversationId = conversationId,
                State = MailLinkState.Rejected,
                Source = MailLinkSource.User,
                CreatedAt = now
            };
            db.MailLinks.Add(rejection);
        }
        rejection.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return (await ToViewsAsync(db, [rejection], ct))[0];
    }

    public async Task UndoRejectionAsync(int projectId, int messageId, bool wholeConversation, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await ValidateTargetAsync(db, projectId, messageId, null, ct);
        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var conversation = await db.MailMessages.Where(m => m.Id == messageId).Select(m => m.ConversationId).FirstOrDefaultAsync(ct);
        if (wholeConversation && conversation is int whole)
        {
            db.MailLinks.RemoveRange(await db.MailLinks.Where(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected
                && (l.MailConversationId == whole || (l.MailMessageId != null && l.MailMessage!.ConversationId == whole))).ToListAsync(ct));
        }
        else
        {
            // A mark on the whole conversation becomes one on each of its other emails; then this email's own mark goes.
            await OverrideRejectionsAsync(db, projectId, messageId, null, now, ct);
            db.MailLinks.RemoveRange(await db.MailLinks.Where(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected
                && l.MailMessageId == messageId).ToListAsync(ct));
        }
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>The email, or its conversation (or, for a conversation, the conversation itself), is marked "not this project".</summary>
    private static async Task<bool> IsRejectedAsync(AppDbContext db, int projectId, int? messageId, int? conversationId, CancellationToken ct)
    {
        var conversation = messageId is int message
            ? await db.MailMessages.Where(m => m.Id == message).Select(m => m.ConversationId).FirstOrDefaultAsync(ct)
            : conversationId;
        return await db.MailLinks.AnyAsync(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected
            && ((messageId != null && l.MailMessageId == messageId)
                || (conversation != null && l.MailMessageId == null && l.MailConversationId == conversation)), ct);
    }

    /// <summary>
    /// A person's decision that a suggestion never overrides: the email, or its conversation, marked "not this
    /// project", a link to the same task (or to the project itself) that a person made or verified, or the same
    /// suggestion removed from the email before.
    /// </summary>
    private static async Task<bool> HasDecisionAsync(AppDbContext db, int projectId, MailLinkInput input, CancellationToken ct)
    {
        var messageId = input.MessageId;
        var taskId = input.TaskId;
        if (messageId is int id)
        {
            var dismissed = MailInsight.DismissalKey(projectId, taskId);
            if (await db.MailInsights.AnyAsync(i => i.MailMessageId == id && i.DismissedSuggestions != null && i.DismissedSuggestions.Contains(dismissed), ct))
                return true;
        }
        var conversationId = messageId is int message
            ? await db.MailMessages.Where(m => m.Id == message).Select(m => m.ConversationId).FirstOrDefaultAsync(ct)
            : input.ConversationId;
        return await db.MailLinks.AnyAsync(l => l.ProjectId == projectId
            && ((messageId != null && l.MailMessageId == messageId) || (conversationId != null && l.MailConversationId == conversationId))
            && (l.State == MailLinkState.Rejected
                || (l.TaskItemId == taskId && (l.Source == MailLinkSource.User || l.State == MailLinkState.Verified))), ct);
    }

    /// <summary>
    /// The latest decision wins across an email and its conversation. Linking one email of a conversation marked
    /// "not this project" turns that mark into one on each of the conversation's other emails, so only this email
    /// comes back. Linking a whole conversation clears the marks on its emails too.
    /// </summary>
    private static async Task OverrideRejectionsAsync(AppDbContext db, int projectId, int? messageId, int? conversationId, DateTime now,
        CancellationToken ct)
    {
        if (messageId is int message)
        {
            var conversation = await db.MailMessages.Where(m => m.Id == message).Select(m => m.ConversationId).FirstOrDefaultAsync(ct);
            if (conversation is not int conversationOfMessage) return;
            var marks = await db.MailLinks.Where(l => l.ProjectId == projectId && l.MailConversationId == conversationOfMessage
                && l.MailMessageId == null && l.State == MailLinkState.Rejected).ToListAsync(ct);
            if (marks.Count == 0) return;
            var marked = await db.MailLinks.Where(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected && l.MailMessageId != null
                && l.MailMessage!.ConversationId == conversationOfMessage).Select(l => l.MailMessageId!.Value).ToListAsync(ct);
            var others = await db.MailMessages.Where(m => m.ConversationId == conversationOfMessage && m.Id != message && !marked.Contains(m.Id))
                .Select(m => m.Id).ToListAsync(ct);
            foreach (var other in others)
                db.MailLinks.Add(new MailLink
                {
                    ProjectId = projectId,
                    MailMessageId = other,
                    State = MailLinkState.Rejected,
                    Source = MailLinkSource.User,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            db.MailLinks.RemoveRange(marks);
        }
        else if (conversationId is int conversation)
        {
            db.MailLinks.RemoveRange(await db.MailLinks.Where(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected
                && l.MailMessageId != null && l.MailMessage!.ConversationId == conversation).ToListAsync(ct));
        }
    }

    /// <summary>The email or conversation must exist and be in the project's mail accounts (its All mail).</summary>
    private static async Task ValidateTargetAsync(AppDbContext db, int projectId, int? messageId, int? conversationId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
        if ((messageId is null) == (conversationId is null))
            throw new ValidationException("Give exactly one of messageId or conversationId.");
        var scope = await MailProjectScope.LoadAsync(db, projectId, ct);
        if (messageId is int message)
        {
            if (!await db.MailMessages.AnyAsync(m => m.Id == message, ct)) throw new MailMessageNotFoundException(message);
            if (!await db.MailMessages.Where(m => m.Id == message).AnyAsync(scope.AccountScope, ct))
                throw new ValidationException($"Email {message} is not in this project's mail accounts.");
        }
        else
        {
            var conversation = conversationId!.Value;
            if (!await db.MailConversations.AnyAsync(c => c.Id == conversation, ct)) throw new MailConversationNotFoundException(conversation);
            if (!await db.MailMessages.Where(m => m.ConversationId == conversation).AnyAsync(scope.AccountScope, ct))
                throw new ValidationException($"Conversation {conversation} has no email in this project's mail accounts.");
        }
    }

    private static MailLinkState ParseState(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return MailLinkState.Verified;
        return EnumParse.TryParseDefined<MailLinkState>(value.Trim(), out var state)
            ? state
            : throw new ValidationException($"Invalid state: {value}. Valid values: Verified, Suggested.");
    }

    private static MailLinkSource ParseSource(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return MailLinkSource.User;
        return EnumParse.TryParseDefined<MailLinkSource>(value.Trim(), out var source)
            ? source
            : throw new ValidationException($"Invalid source: {value}. Valid values: {string.Join(", ", Enum.GetNames<MailLinkSource>())}.");
    }

    private static string? NormalizeEvidence(string? evidence)
    {
        var trimmed = evidence?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > 2000) throw new ValidationException("evidence is at most 2000 characters.");
        return trimmed;
    }

    private static async Task<List<MailLinkView>> ToViewsAsync(AppDbContext db, IReadOnlyList<MailLink> links, CancellationToken ct)
    {
        var taskIds = links.Select(l => l.TaskItemId).OfType<int>().Distinct().ToList();
        var names = await db.Tasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        return links.Select(l => new MailLinkView(l.Id, l.ProjectId, l.MailMessageId, l.MailConversationId, l.FeatureId, l.TaskItemId,
            l.TaskItemId is int id ? names.GetValueOrDefault(id) : null, l.State.ToString(), l.Source.ToString(), l.Confidence, l.Evidence,
            l.CreatedAt, l.UpdatedAt)).ToList();
    }
}
