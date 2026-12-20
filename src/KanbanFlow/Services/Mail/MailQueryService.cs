using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed record MailParticipantView(string? Name, string Address);

/// <summary>
/// How an email stands in one project (KF-38): <c>Verified</c>, <c>Suggested</c>, <c>None</c> or
/// <c>Rejected</c>; the source of that state (<c>User</c>, <c>Rule</c>, <c>Thread</c>, <c>Ai</c>,
/// <c>Tie</c>); and the tasks it is linked to.
/// </summary>
public sealed record MailLinkInfo(string State, string? Source, double? Confidence, string? Evidence, IReadOnlyList<int> TaskIds,
    IReadOnlyList<int> LinkIds);

public sealed record MailMessageSummary(
    int Id,
    int? ConversationId,
    string Subject,
    MailParticipantView? From,
    IReadOnlyList<MailParticipantView> To,
    IReadOnlyList<MailParticipantView> Cc,
    DateTime SentAt,
    string Kind,
    string Direction,
    string? Snippet,
    int AttachmentCount,
    string? ActorName,
    string? ActorAddress,
    string? ActorVia,
    IReadOnlyList<int> AccountIds,
    MailLinkInfo? Link = null);

public sealed record MailAttachmentView(int Id, string FileName, string? ContentType, long Size, bool IsInline, string? ContentId, string DownloadUrl);

public sealed record MailSourceView(int AccountId, string AccountAddress, string ProviderMessageId, string? ProviderThreadId,
    IReadOnlyList<string> Labels, string? WebLink, string Direction);

public sealed record MailMessageDetail(
    MailMessageSummary Summary,
    string? MessageIdHeader,
    string? InReplyTo,
    IReadOnlyList<string> References,
    IReadOnlyList<MailParticipantView> ReplyTo,
    string? BodyText,
    string? BodyHtml,
    JsonElement? KindDetails,
    IReadOnlyList<MailAttachmentView> Attachments,
    IReadOnlyList<MailSourceView> Sources,
    string RawUrl,
    long RawSize,
    DateTime ImportedAt);

public sealed record MailMessagePage(IReadOnlyList<MailMessageSummary> Items, int Total, string? NextCursor);

public sealed record MailConversationSummary(int Id, string Subject, DateTime FirstMessageAt, DateTime LastMessageAt, int MessageCount,
    IReadOnlyList<MailParticipantView> Participants, MailMessageSummary LatestMessage);

public sealed record MailConversationPage(IReadOnlyList<MailConversationSummary> Items, int Total, string? NextCursor);

public sealed record MailConversationDetail(int Id, string Subject, DateTime FirstMessageAt, DateTime LastMessageAt, int MessageCount,
    IReadOnlyList<MailMessageSummary> Messages);

/// <summary>One email on the project timeline.</summary>
public sealed record MailTimelinePoint(int MessageId, DateTime SentAt, string Direction, string Kind, string? FromName, string? FromAddress);

/// <summary>One conversation on the project timeline: its span and its emails.</summary>
public sealed record MailTimelineRow(int ConversationId, string Subject, DateTime FirstMessageAt, DateTime LastMessageAt,
    IReadOnlyList<MailTimelinePoint> Points);

public sealed record MailTimeline(IReadOnlyList<MailTimelineRow> Rows, int TotalConversations, DateTime? From, DateTime? To);

/// <summary>Filters for a project's mail. Every filter is optional.</summary>
/// <param name="Scope"><c>project</c> (default): the project's mail. <c>all</c>: every email in the project's accounts.</param>
/// <param name="LinkState"><c>verified</c>, <c>suggested</c>, <c>unlinked</c> or <c>rejected</c>.</param>
/// <param name="Participant">An address, or <c>@domain</c>, among the sender and recipients.</param>
/// <param name="WaitingOnReply">Only emails that are the latest in their conversation, received, and not a notice.</param>
/// <param name="TaskId">Only emails linked to this task, directly or through their conversation.</param>
/// <param name="PersonId">Only emails this person sent or received, including notices sent for them (KF-39).</param>
/// <param name="CompanyId">Only emails any of this company's people sent or received (KF-39).</param>
public sealed record MailMessageQuery(
    int? Limit = null,
    string? Cursor = null,
    int? ConversationId = null,
    string? Kind = null,
    string? Direction = null,
    int? AccountId = null,
    string? Search = null,
    DateTime? SentFrom = null,
    DateTime? SentTo = null,
    string? Scope = null,
    string? LinkState = null,
    string? Participant = null,
    bool? WaitingOnReply = null,
    bool? HasAttachments = null,
    int? TaskId = null,
    int? PersonId = null,
    int? CompanyId = null);

public interface IMailQueryService
{
    /// <summary>A project's mail, newest first: the Project list by default, or All mail with <c>Scope = "all"</c>.</summary>
    Task<MailMessagePage> ListProjectMessagesAsync(int projectId, MailMessageQuery query, CancellationToken ct = default);

    /// <summary>The conversations holding a project's emails (Project or All mail), most recent first.</summary>
    Task<MailConversationPage> ListProjectConversationsAsync(int projectId, int? limit, string? cursor, CancellationToken ct = default,
        string? scope = null, MailMessageQuery? filters = null);

    Task<MailMessageDetail> GetMessageAsync(int messageId, CancellationToken ct = default, int? projectId = null);

    /// <summary>A conversation's emails in date order. With a project id, only that project's emails (or its All mail, by scope).</summary>
    Task<MailConversationDetail> GetConversationAsync(int conversationId, int? projectId, CancellationToken ct = default, string? scope = null);

    /// <summary>The emails linked to a task, directly or through their conversation, newest first.</summary>
    /// <summary>The emails linked to a task, directly or through their conversation, newest first, a page at a time.</summary>
    Task<MailMessagePage> ListTaskMessagesAsync(int taskId, int? limit = null, string? cursor = null, CancellationToken ct = default);

    /// <summary>The project timeline: one row per conversation, most recent first, at most <paramref name="limit"/> rows.</summary>
    Task<MailTimeline> GetProjectTimelineAsync(int projectId, string? scope, int? limit, CancellationToken ct = default, MailMessageQuery? filters = null);

    /// <summary>The addresses that appear most in a project's mail, for the people filter.</summary>
    Task<IReadOnlyList<(MailParticipantView Participant, int Count)>> ListProjectParticipantsAsync(int projectId, string? scope, int limit,
        CancellationToken ct = default);

    Task<(string FileName, string Path)> GetRawFileAsync(int messageId, CancellationToken ct = default);

    Task<(MailAttachment Attachment, string Path)> GetAttachmentFileAsync(int messageId, int attachmentId, CancellationToken ct = default);
}

/// <summary>Reads mail for the REST API, MCP and the UI (KF-37, KF-38). The lists are computed in SQL from <see cref="MailProjectScope"/>.</summary>
public sealed class MailQueryService(IDbContextFactory<AppDbContext> dbFactory, MailStorage storage) : IMailQueryService
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<MailMessagePage> ListProjectMessagesAsync(int projectId, MailMessageQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var scope = await ScopeAsync(db, projectId, ct);
        if (scope.IsEmpty) return new MailMessagePage([], 0, null);

        var messages = FilteredMessages(db, scope, query);
        var accountIds = scope.AccountIds;

        var total = await messages.CountAsync(ct);
        var limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);
        if (DecodeCursor(query.Cursor) is var (cursorAt, cursorId) && cursorId > 0)
            messages = messages.Where(m => m.SentAt < cursorAt || (m.SentAt == cursorAt && m.Id < cursorId));
        var rows = await messages.OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(limit + 1)
            .Include(m => m.Sources).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var links = await LinkInfoAsync(db, scope, page, ct);
        var items = page.Select(m => ToSummary(m, accountIds, links.GetValueOrDefault(m.Id))).ToList();
        var next = rows.Count > limit ? EncodeCursor(page[^1].SentAt, page[^1].Id) : null;
        return new MailMessagePage(items, total, next);
    }

    /// <summary>
    /// The project's mail in the query's scope with every filter of the query applied. The Messages
    /// list, and the Conversations list and timeline when they are filtered, use the same predicate.
    /// </summary>
    private IQueryable<MailMessage> FilteredMessages(AppDbContext db, MailProjectScope scope, MailMessageQuery query)
    {
        // Mail marked "not this project" is never in the Project list, so the rejected filter reads All mail.
        var listScope = IsRejectedFilter(query.LinkState) ? "all" : query.Scope;
        var messages = db.MailMessages.AsNoTracking().Where(ScopePredicate(db, scope, listScope));
        if (query.ConversationId is int conversationId) messages = messages.Where(m => m.ConversationId == conversationId);
        if (!string.IsNullOrWhiteSpace(query.Kind))
        {
            var kind = ParseEnum<MailKind>(query.Kind, "kind");
            messages = messages.Where(m => m.Kind == kind);
        }
        if (query.AccountId is int accountId) messages = messages.Where(m => m.Sources.Any(s => s.MailAccountId == accountId));
        var accountIds = scope.AccountIds;
        if (!string.IsNullOrWhiteSpace(query.Direction))
        {
            var direction = ParseEnum<MailDirection>(query.Direction, "direction");
            messages = direction == MailDirection.Outbound
                ? messages.Where(m => m.Sources.Any(s => accountIds.Contains(s.MailAccountId) && s.Direction == MailDirection.Outbound))
                : messages.Where(m => !m.Sources.Any(s => accountIds.Contains(s.MailAccountId) && s.Direction == MailDirection.Outbound));
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            messages = messages.Where(m => m.Subject.ToLower().Contains(term)
                || (m.FromName != null && m.FromName.ToLower().Contains(term))
                || (m.FromAddress != null && m.FromAddress.Contains(term))
                || (m.Snippet != null && m.Snippet.ToLower().Contains(term)));
        }
        if (query.SentFrom is DateTime from) messages = messages.Where(m => m.SentAt >= from);
        if (query.SentTo is DateTime to) messages = messages.Where(m => m.SentAt <= to);
        if (!string.IsNullOrWhiteSpace(query.LinkState)) messages = messages.Where(LinkStatePredicate(db, scope, query.LinkState));
        if (!string.IsNullOrWhiteSpace(query.Participant))
        {
            var participant = query.Participant.Trim().ToLowerInvariant();
            var fragment = participant.StartsWith('@') ? participant + "|" : "|" + participant + "|";
            // The person behind a notice counts as its participant too, as the People list shows them.
            messages = participant.StartsWith('@')
                ? messages.Where(m => m.ParticipantsKey.Contains(fragment) || (m.ActorAddress != null && m.ActorAddress.EndsWith(participant)))
                : messages.Where(m => m.ParticipantsKey.Contains(fragment) || m.ActorAddress == participant);
        }
        if (query.HasAttachments is bool withFiles)
            messages = withFiles ? messages.Where(m => m.AttachmentCount > 0) : messages.Where(m => m.AttachmentCount == 0);
        if (query.WaitingOnReply == true)
        {
            // A newer email counts only when the project's accounts hold it: mail in another account never
            // hides the latest email this project sees.
            var inAccounts = db.MailMessages.Where(scope.AccountScope);
            messages = messages.Where(m => m.Kind == MailKind.Email
                && !m.Sources.Any(s => accountIds.Contains(s.MailAccountId) && s.Direction == MailDirection.Outbound)
                && !inAccounts.Any(o => o.ConversationId != null && o.ConversationId == m.ConversationId
                    && (o.SentAt > m.SentAt || (o.SentAt == m.SentAt && o.Id > m.Id))));
        }
        if (query.TaskId is int taskId) messages = messages.Where(scope.LinkedToTask(db, taskId));
        if (query.PersonId is int personId)
            messages = messages.Where(m => db.MessageParticipants.Any(p => p.MailMessageId == m.Id && p.PersonId == personId));
        if (query.CompanyId is int companyId)
            messages = messages.Where(m => db.MessageParticipants.Any(p => p.MailMessageId == m.Id && p.Person != null && p.Person.CompanyId == companyId));
        return messages;
    }

    public async Task<MailConversationPage> ListProjectConversationsAsync(int projectId, int? limit, string? cursor, CancellationToken ct = default,
        string? scope = null, MailMessageQuery? filters = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectScope = await ScopeAsync(db, projectId, ct);
        if (projectScope.IsEmpty) return new MailConversationPage([], 0, null);
        // With filters, the conversations holding a matching email, each shown by its matching emails.
        var inScope = FilteredMessages(db, projectScope, (filters ?? new MailMessageQuery()) with { Scope = scope, Limit = null, Cursor = null });

        var grouped = inScope.Where(m => m.ConversationId != null)
            .GroupBy(m => m.ConversationId!.Value)
            .Select(g => new { Id = g.Key, Last = g.Max(m => m.SentAt), First = g.Min(m => m.SentAt), Count = g.Count() });
        var total = await grouped.CountAsync(ct);
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        if (DecodeCursor(cursor) is var (cursorAt, cursorId) && cursorId > 0)
            grouped = grouped.Where(g => g.Last < cursorAt || (g.Last == cursorAt && g.Id < cursorId));
        var rows = await grouped.OrderByDescending(g => g.Last).ThenByDescending(g => g.Id).Take(take + 1).ToListAsync(ct);
        var pageRows = rows.Take(take).ToList();
        var ids = pageRows.Select(r => r.Id).ToList();
        var subjects = await db.MailConversations.AsNoTracking().Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Subject, ct);
        var inPage = await inScope
            .Where(m => m.ConversationId != null && ids.Contains(m.ConversationId.Value))
            .Include(m => m.Sources).ToListAsync(ct);
        var links = await LinkInfoAsync(db, projectScope, inPage, ct);

        var items = pageRows
            .Select(r => (Row: r, Emails: inPage.Where(m => m.ConversationId == r.Id).OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList()))
            // A link changed between the two reads can leave a conversation with no email in scope: skip it.
            .Where(x => x.Emails.Count > 0)
            .Select(x =>
            {
                var latest = x.Emails[^1];
                return new MailConversationSummary(x.Row.Id, subjects.GetValueOrDefault(x.Row.Id, x.Emails[0].Subject), x.Row.First, x.Row.Last,
                    x.Row.Count, Participants(x.Emails), ToSummary(latest, projectScope.AccountIds, links.GetValueOrDefault(latest.Id)));
            }).ToList();
        var next = rows.Count > take ? EncodeCursor(pageRows[^1].Last, pageRows[^1].Id) : null;
        return new MailConversationPage(items, total, next);
    }

    public async Task<MailMessageDetail> GetMessageAsync(int messageId, CancellationToken ct = default, int? projectId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var message = await db.MailMessages.AsNoTracking().Include(m => m.Sources).ThenInclude(s => s.MailAccount)
            .Include(m => m.Attachments).FirstOrDefaultAsync(m => m.Id == messageId, ct)
            ?? throw new MailMessageNotFoundException(messageId);
        MailLinkInfo? link = null;
        IReadOnlyCollection<int>? accountIds = null;
        if (projectId is int project)
        {
            var scope = await ScopeAsync(db, project, ct);
            accountIds = scope.AccountIds;
            link = (await LinkInfoAsync(db, scope, [message], ct)).GetValueOrDefault(message.Id);
        }
        JsonElement? details = null;
        if (!string.IsNullOrWhiteSpace(message.KindDetailsJson))
        {
            using var document = JsonDocument.Parse(message.KindDetailsJson);
            details = document.RootElement.Clone();
        }
        return new MailMessageDetail(
            ToSummary(message, accountIds, link),
            message.MessageIdHeader,
            message.InReplyTo,
            (message.References ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ReadParticipants(message.ReplyToJson),
            message.BodyText,
            message.BodyHtml,
            details,
            message.Attachments.OrderBy(a => a.Id).Select(a => new MailAttachmentView(a.Id, a.FileName, a.ContentType, a.Size, a.IsInline,
                a.ContentId, $"/api/mail/messages/{message.Id}/attachments/{a.Id}")).ToList(),
            message.Sources.OrderBy(s => s.MailAccount.Address).Select(s => new MailSourceView(s.MailAccountId, s.MailAccount.Address,
                s.ProviderMessageId, s.ProviderThreadId, MailAddressing.LabelsFromKey(s.Labels), s.WebLink, s.Direction.ToString())).ToList(),
            $"/api/mail/messages/{message.Id}/raw",
            message.RawSize,
            message.ImportedAt);
    }

    public async Task<MailConversationDetail> GetConversationAsync(int conversationId, int? projectId, CancellationToken ct = default,
        string? scope = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conversation = await db.MailConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new MailConversationNotFoundException(conversationId);
        var messages = db.MailMessages.AsNoTracking().Where(m => m.ConversationId == conversationId);
        MailProjectScope? projectScope = null;
        if (projectId is int project)
        {
            projectScope = await ScopeAsync(db, project, ct);
            if (projectScope.IsEmpty)
                return new MailConversationDetail(conversation.Id, conversation.Subject, conversation.FirstMessageAt, conversation.LastMessageAt, 0, []);
            messages = messages.Where(ScopePredicate(db, projectScope, scope));
        }
        var rows = await messages.OrderBy(m => m.SentAt).ThenBy(m => m.Id).Include(m => m.Sources).ToListAsync(ct);
        var links = projectScope is null ? new Dictionary<int, MailLinkInfo>() : await LinkInfoAsync(db, projectScope, rows, ct);
        return new MailConversationDetail(conversation.Id, conversation.Subject, conversation.FirstMessageAt, conversation.LastMessageAt,
            rows.Count, rows.Select(m => ToSummary(m, projectScope?.AccountIds, links.GetValueOrDefault(m.Id))).ToList());
    }

    public async Task<MailMessagePage> ListTaskMessagesAsync(int taskId, int? limit = null, string? cursor = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectId = await db.Tasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (int?)t.Feature.ProjectId).FirstOrDefaultAsync(ct)
            ?? throw new TaskNotFoundException(taskId);
        var scope = await ScopeAsync(db, projectId, ct);
        var linked = db.MailMessages.AsNoTracking().Where(scope.AccountScope).Where(scope.LinkedToTask(db, taskId))
            .Where(MailProjectScope.Not(scope.Rejected(db)));
        var total = await linked.CountAsync(ct);
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        if (DecodeCursor(cursor) is var (cursorAt, cursorId) && cursorId > 0)
            linked = linked.Where(m => m.SentAt < cursorAt || (m.SentAt == cursorAt && m.Id < cursorId));
        var rows = await linked.OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(take + 1).Include(m => m.Sources).ToListAsync(ct);
        var page = rows.Take(take).ToList();
        var links = await LinkInfoAsync(db, scope, page, ct);
        var next = rows.Count > take ? EncodeCursor(page[^1].SentAt, page[^1].Id) : null;
        return new MailMessagePage(page.Select(m => ToSummary(m, scope.AccountIds, links.GetValueOrDefault(m.Id))).ToList(), total, next);
    }

    public async Task<MailTimeline> GetProjectTimelineAsync(int projectId, string? scope, int? limit, CancellationToken ct = default,
        MailMessageQuery? filters = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectScope = await ScopeAsync(db, projectId, ct);
        if (projectScope.IsEmpty) return new MailTimeline([], 0, null, null);
        var inScope = FilteredMessages(db, projectScope, (filters ?? new MailMessageQuery()) with { Scope = scope, Limit = null, Cursor = null });
        var take = Math.Clamp(limit ?? 100, 1, 500);
        var grouped = inScope.Where(m => m.ConversationId != null)
            .GroupBy(m => m.ConversationId!.Value).Select(g => new { Id = g.Key, Last = g.Max(m => m.SentAt) });
        var total = await grouped.CountAsync(ct);
        var ids = await grouped.OrderByDescending(g => g.Last).ThenByDescending(g => g.Id).Take(take).Select(g => g.Id).ToListAsync(ct);
        var subjects = await db.MailConversations.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Subject, ct);
        var messages = await inScope
            .Where(m => m.ConversationId != null && ids.Contains(m.ConversationId.Value))
            .Include(m => m.Sources).ToListAsync(ct);
        var accountIds = projectScope.AccountIds;
        var rows = ids
            .Select(id => (Id: id, Points: messages.Where(m => m.ConversationId == id).OrderBy(m => m.SentAt).ThenBy(m => m.Id)
                .Select(m => new MailTimelinePoint(m.Id, m.SentAt,
                    m.Sources.Any(s => accountIds.Contains(s.MailAccountId) && s.Direction == MailDirection.Outbound) ? "Outbound" : "Inbound",
                    m.Kind.ToString(), m.ActorName ?? m.FromName, m.ActorAddress ?? m.FromAddress)).ToList()))
            // A link changed between the two reads can leave a conversation with no email in scope: skip it.
            .Where(x => x.Points.Count > 0)
            .Select(x => new MailTimelineRow(x.Id, subjects.GetValueOrDefault(x.Id, ""), x.Points[0].SentAt, x.Points[^1].SentAt, x.Points))
            .ToList();
        return new MailTimeline(rows, total, rows.Count == 0 ? null : rows.Min(r => r.FirstMessageAt), rows.Count == 0 ? null : rows.Max(r => r.LastMessageAt));
    }

    /// <summary>How many of the newest emails in scope the People counts read, so a large mailbox stays quick to open.</summary>
    internal const int ParticipantScanLimit = 2000;

    public Task<IReadOnlyList<(MailParticipantView Participant, int Count)>> ListProjectParticipantsAsync(int projectId, string? scope, int limit,
        CancellationToken ct = default) =>
        ListProjectParticipantsAsync(projectId, scope, limit, ParticipantScanLimit, ct);

    internal async Task<IReadOnlyList<(MailParticipantView Participant, int Count)>> ListProjectParticipantsAsync(int projectId, string? scope, int limit,
        int scanLimit, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectScope = await ScopeAsync(db, projectId, ct);
        if (projectScope.IsEmpty) return [];
        var own = (await db.MailAccounts.AsNoTracking().Where(a => projectScope.AccountIds.Contains(a.Id)).ToListAsync(ct))
            .SelectMany(MailAddressing.OwnAddresses).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The newest emails only: reading every email's recipients on each open makes a large mailbox slow.
        var rows = await db.MailMessages.AsNoTracking().Where(ScopePredicate(db, projectScope, scope))
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(scanLimit)
            .Select(m => new { m.FromName, m.FromAddress, m.ToJson, m.CcJson, m.ActorName, m.ActorAddress, m.Kind })
            .ToListAsync(ct);
        var counts = new Dictionary<string, (string? Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name, string? address)
        {
            if (string.IsNullOrWhiteSpace(address) || own.Contains(address)) return;
            var current = counts.GetValueOrDefault(address);
            counts[address] = (current.Name ?? (string.IsNullOrWhiteSpace(name) ? null : name), current.Count + 1);
        }
        foreach (var row in rows)
        {
            // A notice "via" an app counts as the person behind it, not the notification address.
            if (row.ActorAddress is not null) Add(row.ActorName, row.ActorAddress);
            else if (row.Kind == MailKind.Email || row.Kind == MailKind.Meeting) Add(row.FromName, row.FromAddress);
            foreach (var p in ReadParticipants(row.ToJson).Concat(ReadParticipants(row.CcJson))) Add(p.Name, p.Address);
        }
        return counts.OrderByDescending(c => c.Value.Count).ThenBy(c => c.Key, StringComparer.Ordinal).Take(Math.Clamp(limit, 1, 200))
            .Select(c => (new MailParticipantView(c.Value.Name, c.Key.ToLowerInvariant()), c.Value.Count)).ToList();
    }

    public async Task<(string FileName, string Path)> GetRawFileAsync(int messageId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var message = await db.MailMessages.AsNoTracking().Where(m => m.Id == messageId)
            .Select(m => new { m.Subject, m.RawPath }).FirstOrDefaultAsync(ct)
            ?? throw new MailMessageNotFoundException(messageId);
        var path = storage.Resolve(message.RawPath);
        if (!File.Exists(path)) throw new MailMessageNotFoundException(messageId);
        var name = MailStorage.SafeFileName(string.IsNullOrWhiteSpace(message.Subject) ? $"email-{messageId}" : message.Subject);
        return (name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? name : name + ".eml", path);
    }

    public async Task<(MailAttachment Attachment, string Path)> GetAttachmentFileAsync(int messageId, int attachmentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var attachment = await db.MailAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attachmentId && a.MailMessageId == messageId, ct)
            ?? throw new MailMessageNotFoundException(messageId);
        var path = storage.Resolve(attachment.StoredPath);
        if (!File.Exists(path)) throw new MailMessageNotFoundException(messageId);
        return (attachment, path);
    }

    private static async Task<MailProjectScope> ScopeAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
        return await MailProjectScope.LoadAsync(db, projectId, ct);
    }

    private static Expression<Func<MailMessage, bool>> ScopePredicate(AppDbContext db, MailProjectScope scope, string? value) =>
        (value ?? "project").Trim().ToLowerInvariant() switch
        {
            "project" or "" => scope.ProjectMail(db),
            "all" => scope.AccountScope,
            _ => throw new ValidationException($"Invalid scope: {value}. Valid values: project, all.")
        };

    private static bool IsRejectedFilter(string? linkState) =>
        string.Equals(linkState?.Trim(), "rejected", StringComparison.OrdinalIgnoreCase);

    private static Expression<Func<MailMessage, bool>> LinkStatePredicate(AppDbContext db, MailProjectScope scope, string value)
    {
        var verified = MailProjectScope.Or(scope.Rule, scope.Linked(db, MailLinkState.Verified));
        var suggested = MailProjectScope.Or(scope.Linked(db, MailLinkState.Suggested), scope.ThreadOfVerified(db));
        var notRejected = MailProjectScope.Not(scope.Rejected(db));
        return value.Trim().ToLowerInvariant() switch
        {
            "verified" => MailProjectScope.And(notRejected, verified),
            "suggested" => MailProjectScope.And(notRejected, MailProjectScope.And(MailProjectScope.Not(verified), suggested)),
            "unlinked" or "none" => MailProjectScope.And(notRejected, MailProjectScope.And(MailProjectScope.Not(verified),
                MailProjectScope.Not(MailProjectScope.Or(suggested, scope.Linked(db, null))))),
            "rejected" => scope.Rejected(db),
            _ => throw new ValidationException($"Invalid linkState: {value}. Valid values: verified, suggested, unlinked, rejected.")
        };
    }

    /// <summary>Each email's state in the project, from its links, its conversation's links and the binding rules.</summary>
    internal static async Task<Dictionary<int, MailLinkInfo>> LinkInfoAsync(AppDbContext db, MailProjectScope scope, IReadOnlyList<MailMessage> messages,
        CancellationToken ct)
    {
        var result = new Dictionary<int, MailLinkInfo>();
        if (messages.Count == 0) return result;
        var ids = messages.Select(m => m.Id).ToList();
        var conversationIds = messages.Select(m => m.ConversationId).OfType<int>().Distinct().ToList();
        var links = await db.MailLinks.AsNoTracking()
            .Where(l => l.ProjectId == scope.ProjectId
                && ((l.MailMessageId != null && ids.Contains(l.MailMessageId.Value))
                    || (l.MailConversationId != null && conversationIds.Contains(l.MailConversationId.Value))))
            .ToListAsync(ct);
        var verifiedInConversations = await db.MailLinks.AsNoTracking()
            .Where(l => l.ProjectId == scope.ProjectId && l.State == MailLinkState.Verified && l.MailMessage != null
                && l.MailMessage.ConversationId != null && conversationIds.Contains(l.MailMessage.ConversationId.Value))
            .Select(l => new { MessageId = l.MailMessageId!.Value, ConversationId = l.MailMessage!.ConversationId!.Value })
            .ToListAsync(ct);
        var byRule = scope.IsEmpty ? [] : (await db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.Id)).Where(scope.Rule)
            .Select(m => m.Id).ToListAsync(ct)).ToHashSet();

        foreach (var message in messages)
        {
            var applicable = links.Where(l => l.MailMessageId == message.Id
                || (l.MailConversationId is int c && c == message.ConversationId)).ToList();
            var taskIds = applicable.Where(l => l.State != MailLinkState.Rejected && l.TaskItemId is not null)
                .Select(l => l.TaskItemId!.Value).Distinct().Order().ToList();
            var linkIds = applicable.Select(l => l.Id).Order().ToList();
            MailLink? Pick(MailLinkState state) => applicable.Where(l => l.State == state)
                .OrderByDescending(l => l.MailMessageId is not null).ThenBy(l => l.Id).FirstOrDefault();
            if (Pick(MailLinkState.Rejected) is { } rejected)
                result[message.Id] = new MailLinkInfo("Rejected", rejected.Source.ToString(), rejected.Confidence, rejected.Evidence, [], linkIds);
            else if (Pick(MailLinkState.Verified) is { } verified)
                result[message.Id] = new MailLinkInfo("Verified", verified.Source.ToString(), verified.Confidence, verified.Evidence, taskIds, linkIds);
            else if (byRule.Contains(message.Id))
                result[message.Id] = new MailLinkInfo("Verified", nameof(MailLinkSource.Rule), null, null, taskIds, linkIds);
            else if (Pick(MailLinkState.Suggested) is { } suggested)
                result[message.Id] = new MailLinkInfo("Suggested", suggested.Source.ToString(), suggested.Confidence, suggested.Evidence, taskIds, linkIds);
            else if (verifiedInConversations.Any(v => v.ConversationId == message.ConversationId && v.MessageId != message.Id))
                result[message.Id] = new MailLinkInfo("Suggested", nameof(MailLinkSource.Thread), null,
                    "Another email in this conversation is linked to the project.", taskIds, linkIds);
            else
                result[message.Id] = new MailLinkInfo("None", null, null, null, taskIds, linkIds);
        }
        return result;
    }

    internal static MailMessageSummary ToSummary(MailMessage message, IReadOnlyCollection<int>? accountIds, MailLinkInfo? link = null)
    {
        var sources = accountIds is null ? message.Sources : message.Sources.Where(s => accountIds.Contains(s.MailAccountId)).ToList();
        var outbound = sources.Any(s => s.Direction == MailDirection.Outbound);
        return new MailMessageSummary(
            message.Id,
            message.ConversationId,
            message.Subject,
            Participant(message.FromName, message.FromAddress),
            ReadParticipants(message.ToJson),
            ReadParticipants(message.CcJson),
            message.SentAt,
            message.Kind.ToString(),
            outbound ? nameof(MailDirection.Outbound) : nameof(MailDirection.Inbound),
            message.Snippet,
            message.AttachmentCount,
            message.ActorName,
            message.ActorAddress,
            message.ActorVia,
            message.Sources.Select(s => s.MailAccountId).Distinct().Order().ToList(),
            link);
    }

    private static IReadOnlyList<MailParticipantView> Participants(IEnumerable<MailMessage> messages) =>
        messages.SelectMany(m => new[] { Participant(m.FromName, m.FromAddress) }.OfType<MailParticipantView>()
                .Concat(ReadParticipants(m.ToJson)).Concat(ReadParticipants(m.CcJson)))
            .GroupBy(p => p.Address, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(p => p.Name is not null) ?? g.First())
            .ToList();

    private static MailParticipantView? Participant(string? name, string? address) =>
        string.IsNullOrWhiteSpace(address) ? null : new MailParticipantView(name, address);

    internal static IReadOnlyList<MailParticipantView> ReadParticipants(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<MailParticipantView>>(json, Json) ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p.Address)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static T ParseEnum<T>(string value, string name) where T : struct, Enum =>
        EnumParse.TryParseDefined<T>(value.Trim(), out var parsed)
            ? parsed
            : throw new ValidationException($"Invalid {name}: {value}. Valid values: {string.Join(", ", Enum.GetNames<T>())}.");

    public static string EncodeCursor(DateTime at, int id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(at.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + id.ToString(CultureInfo.InvariantCulture)));

    public static (DateTime At, int Id) DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return (default, 0);
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':');
            if (parts.Length == 2 && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var ticks)
                && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var id) && id > 0)
                return (new DateTime(ticks, DateTimeKind.Utc), id);
        }
        catch (FormatException)
        {
            // Reported below.
        }
        throw new ValidationException("The cursor is not valid. Use nextCursor from the previous page.");
    }
}
