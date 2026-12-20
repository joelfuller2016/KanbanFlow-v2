using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed record MailParticipantView(string? Name, string Address);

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
    IReadOnlyList<int> AccountIds);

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

/// <summary>Filters for a project's mail. Every filter is optional.</summary>
public sealed record MailMessageQuery(
    int? Limit = null,
    string? Cursor = null,
    int? ConversationId = null,
    string? Kind = null,
    string? Direction = null,
    int? AccountId = null,
    string? Search = null,
    DateTime? SentFrom = null,
    DateTime? SentTo = null);

public interface IMailQueryService
{
    /// <summary>The project's mail: emails from its bound accounts that pass each binding's filters, newest first.</summary>
    Task<MailMessagePage> ListProjectMessagesAsync(int projectId, MailMessageQuery query, CancellationToken ct = default);

    /// <summary>The conversations that hold at least one of the project's emails, most recent first.</summary>
    Task<MailConversationPage> ListProjectConversationsAsync(int projectId, int? limit, string? cursor, CancellationToken ct = default);

    Task<MailMessageDetail> GetMessageAsync(int messageId, CancellationToken ct = default);

    /// <summary>A conversation's emails in date order. With a project id, only that project's emails are listed.</summary>
    Task<MailConversationDetail> GetConversationAsync(int conversationId, int? projectId, CancellationToken ct = default);

    /// <summary>The stored original source of an email.</summary>
    Task<(string FileName, string Path)> GetRawFileAsync(int messageId, CancellationToken ct = default);

    Task<(MailAttachment Attachment, string Path)> GetAttachmentFileAsync(int messageId, int attachmentId, CancellationToken ct = default);

    /// <summary>The predicate for "this email belongs to the project", from the project's bindings.</summary>
    Task<Expression<Func<MailMessage, bool>>?> ProjectMembershipAsync(AppDbContext db, int projectId, CancellationToken ct = default);
}

/// <summary>Reads mail for the REST API, MCP and the UI (KF-37). Membership is computed in SQL from the bindings.</summary>
public sealed class MailQueryService(IDbContextFactory<AppDbContext> dbFactory, MailStorage storage) : IMailQueryService
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<MailMessagePage> ListProjectMessagesAsync(int projectId, MailMessageQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
        var membership = await ProjectMembershipAsync(db, projectId, ct);
        if (membership is null) return new MailMessagePage([], 0, null);
        var accountIds = await ProjectAccountIdsAsync(db, projectId, ct);

        var messages = db.MailMessages.AsNoTracking().Where(membership);
        if (query.ConversationId is int conversationId) messages = messages.Where(m => m.ConversationId == conversationId);
        if (!string.IsNullOrWhiteSpace(query.Kind))
        {
            var kind = ParseEnum<MailKind>(query.Kind, "kind");
            messages = messages.Where(m => m.Kind == kind);
        }
        if (query.AccountId is int accountId) messages = messages.Where(m => m.Sources.Any(s => s.MailAccountId == accountId));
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

        var total = await messages.CountAsync(ct);
        var limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);
        if (DecodeCursor(query.Cursor) is var (cursorAt, cursorId) && cursorId > 0)
            messages = messages.Where(m => m.SentAt < cursorAt || (m.SentAt == cursorAt && m.Id < cursorId));
        var rows = await messages.OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(limit + 1)
            .Include(m => m.Sources).ToListAsync(ct);
        var page = rows.Take(limit).Select(m => ToSummary(m, accountIds)).ToList();
        var next = rows.Count > limit ? EncodeCursor(page[^1].SentAt, page[^1].Id) : null;
        return new MailMessagePage(page, total, next);
    }

    public async Task<MailConversationPage> ListProjectConversationsAsync(int projectId, int? limit, string? cursor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
        var membership = await ProjectMembershipAsync(db, projectId, ct);
        if (membership is null) return new MailConversationPage([], 0, null);
        var accountIds = await ProjectAccountIdsAsync(db, projectId, ct);

        var grouped = db.MailMessages.AsNoTracking().Where(membership).Where(m => m.ConversationId != null)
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
        var projectMessages = await db.MailMessages.AsNoTracking().Where(membership)
            .Where(m => m.ConversationId != null && ids.Contains(m.ConversationId.Value))
            .Include(m => m.Sources).ToListAsync(ct);

        var items = pageRows.Select(r =>
        {
            var inConversation = projectMessages.Where(m => m.ConversationId == r.Id).OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList();
            var participants = inConversation
                .SelectMany(m => new[] { Participant(m.FromName, m.FromAddress) }.OfType<MailParticipantView>()
                    .Concat(ReadParticipants(m.ToJson)).Concat(ReadParticipants(m.CcJson)))
                .GroupBy(p => p.Address, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.FirstOrDefault(p => p.Name is not null) ?? g.First())
                .ToList();
            return new MailConversationSummary(r.Id, subjects.GetValueOrDefault(r.Id, inConversation[0].Subject), r.First, r.Last, r.Count,
                participants, ToSummary(inConversation[^1], accountIds));
        }).ToList();
        var next = rows.Count > take ? EncodeCursor(pageRows[^1].Last, pageRows[^1].Id) : null;
        return new MailConversationPage(items, total, next);
    }

    public async Task<MailMessageDetail> GetMessageAsync(int messageId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var message = await db.MailMessages.AsNoTracking().Include(m => m.Sources).ThenInclude(s => s.MailAccount)
            .Include(m => m.Attachments).FirstOrDefaultAsync(m => m.Id == messageId, ct)
            ?? throw new MailMessageNotFoundException(messageId);
        JsonElement? details = null;
        if (!string.IsNullOrWhiteSpace(message.KindDetailsJson))
        {
            using var document = JsonDocument.Parse(message.KindDetailsJson);
            details = document.RootElement.Clone();
        }
        return new MailMessageDetail(
            ToSummary(message, null),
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

    public async Task<MailConversationDetail> GetConversationAsync(int conversationId, int? projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conversation = await db.MailConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new MailConversationNotFoundException(conversationId);
        var messages = db.MailMessages.AsNoTracking().Where(m => m.ConversationId == conversationId);
        IReadOnlyCollection<int>? accountIds = null;
        if (projectId is int project)
        {
            if (!await db.Projects.AnyAsync(p => p.Id == project, ct)) throw new ProjectNotFoundException(project);
            var membership = await ProjectMembershipAsync(db, project, ct);
            if (membership is null) return new MailConversationDetail(conversation.Id, conversation.Subject, conversation.FirstMessageAt,
                conversation.LastMessageAt, 0, []);
            messages = messages.Where(membership);
            accountIds = await ProjectAccountIdsAsync(db, project, ct);
        }
        var rows = await messages.OrderBy(m => m.SentAt).ThenBy(m => m.Id).Include(m => m.Sources).ToListAsync(ct);
        return new MailConversationDetail(conversation.Id, conversation.Subject, conversation.FirstMessageAt, conversation.LastMessageAt,
            rows.Count, rows.Select(m => ToSummary(m, accountIds)).ToList());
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

    public async Task<Expression<Func<MailMessage, bool>>?> ProjectMembershipAsync(AppDbContext db, int projectId, CancellationToken ct = default)
    {
        var bindings = await db.ProjectMailAccounts.AsNoTracking().Where(b => b.ProjectId == projectId).ToListAsync(ct);
        if (bindings.Count == 0) return null;
        var source = Expression.Parameter(typeof(MailMessageSource), "s");
        Expression? any = null;
        foreach (var binding in bindings)
        {
            Expression clause = Expression.Equal(Expression.Property(source, nameof(MailMessageSource.MailAccountId)), Expression.Constant(binding.MailAccountId));
            var message = Expression.Property(source, nameof(MailMessageSource.MailMessage));
            if (binding.StartDate is DateTime start)
                clause = Expression.AndAlso(clause, Expression.GreaterThanOrEqual(Expression.Property(message, nameof(MailMessage.SentAt)), Expression.Constant(start)));
            var labels = MailAddressing.LabelsFromKey(binding.Labels);
            if (labels.Count > 0)
            {
                var labelProperty = Expression.Property(source, nameof(MailMessageSource.Labels));
                clause = Expression.AndAlso(clause, Expression.AndAlso(
                    Expression.NotEqual(labelProperty, Expression.Constant(null, typeof(string))),
                    AnyContains(Expression.Call(labelProperty, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!),
                        labels.Select(MailAddressing.LabelRuleKey))));
            }
            var participants = MailAddressing.SplitList(binding.ParticipantFilter);
            if (participants.Count > 0)
            {
                var key = Expression.Property(message, nameof(MailMessage.ParticipantsKey));
                clause = Expression.AndAlso(clause, AnyContains(key, participants.Select(p => p.StartsWith('@') ? p + "|" : "|" + p + "|")));
            }
            any = any is null ? clause : Expression.OrElse(any, clause);
        }
        var sourcePredicate = Expression.Lambda<Func<MailMessageSource, bool>>(any!, source);
        var mail = Expression.Parameter(typeof(MailMessage), "m");
        var anyCall = Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(MailMessageSource)],
            Expression.Property(mail, nameof(MailMessage.Sources)), sourcePredicate);
        return Expression.Lambda<Func<MailMessage, bool>>(anyCall, mail);
    }

    private static Expression AnyContains(Expression text, IEnumerable<string> fragments)
    {
        var contains = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
        Expression? result = null;
        foreach (var fragment in fragments)
        {
            Expression test = Expression.Call(text, contains, Expression.Constant(fragment));
            result = result is null ? test : Expression.OrElse(result, test);
        }
        return result ?? Expression.Constant(false);
    }

    private static async Task<List<int>> ProjectAccountIdsAsync(AppDbContext db, int projectId, CancellationToken ct) =>
        await db.ProjectMailAccounts.AsNoTracking().Where(b => b.ProjectId == projectId).Select(b => b.MailAccountId).ToListAsync(ct);

    internal static MailMessageSummary ToSummary(MailMessage message, IReadOnlyCollection<int>? accountIds)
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
            message.Sources.Select(s => s.MailAccountId).Distinct().Order().ToList());
    }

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
