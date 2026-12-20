using System.Linq.Expressions;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// The two mail lists of a project (KF-38), as SQL predicates.
/// <list type="bullet">
/// <item><b>All mail:</b> every email held by an account bound to the project, on or after that binding's start date.</item>
/// <item><b>Project:</b> the emails that belong to the project. That is a binding rule (the binding
/// says every email belongs, or the email matches its labels or participant filter), a verified or
/// suggested link on the email or its conversation, or a reply in a conversation with a verified
/// email, unless a rejected link says the email or its conversation is not this project's.</item>
/// </list>
/// </summary>
public sealed class MailProjectScope
{
    private MailProjectScope(int projectId, IReadOnlyList<int> accountIds, Expression<Func<MailMessage, bool>> accountScope,
        Expression<Func<MailMessage, bool>> rule)
    {
        ProjectId = projectId;
        AccountIds = accountIds;
        AccountScope = accountScope;
        Rule = rule;
    }

    public int ProjectId { get; }
    public IReadOnlyList<int> AccountIds { get; }

    /// <summary>All mail: the email is in a bound account, on or after that binding's start date.</summary>
    public Expression<Func<MailMessage, bool>> AccountScope { get; }

    /// <summary>A binding rule says the email belongs to the project.</summary>
    public Expression<Func<MailMessage, bool>> Rule { get; }

    /// <summary>The scope of a project with no bindings: no email at all.</summary>
    public bool IsEmpty => AccountIds.Count == 0;

    public static async Task<MailProjectScope> LoadAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var bindings = await db.ProjectMailAccounts.AsNoTracking().Where(b => b.ProjectId == projectId).ToListAsync(ct);
        var source = Expression.Parameter(typeof(MailMessageSource), "s");
        Expression? inScope = null;
        Expression? byRule = null;
        foreach (var binding in bindings)
        {
            Expression clause = Expression.Equal(Expression.Property(source, nameof(MailMessageSource.MailAccountId)), Expression.Constant(binding.MailAccountId));
            var message = Expression.Property(source, nameof(MailMessageSource.MailMessage));
            if (binding.StartDate is DateTime start)
                clause = Expression.AndAlso(clause, Expression.GreaterThanOrEqual(Expression.Property(message, nameof(MailMessage.SentAt)), Expression.Constant(start)));
            inScope = inScope is null ? clause : Expression.OrElse(inScope, clause);

            var labels = MailAddressing.LabelsFromKey(binding.Labels);
            var participants = MailAddressing.SplitList(binding.ParticipantFilter);
            if (!binding.AllMailBelongsToProject && labels.Count == 0 && participants.Count == 0)
                continue; // An account bound without a rule: its mail is in All mail only, until linked.
            var rule = clause;
            if (labels.Count > 0)
            {
                var labelProperty = Expression.Property(source, nameof(MailMessageSource.Labels));
                rule = Expression.AndAlso(rule, Expression.AndAlso(
                    Expression.NotEqual(labelProperty, Expression.Constant(null, typeof(string))),
                    AnyContains(Expression.Call(labelProperty, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!),
                        labels.Select(MailAddressing.LabelRuleKey))));
            }
            if (participants.Count > 0)
            {
                var key = Expression.Property(message, nameof(MailMessage.ParticipantsKey));
                rule = Expression.AndAlso(rule, AnyContains(key, participants.Select(p => p.StartsWith('@') ? p + "|" : "|" + p + "|")));
            }
            byRule = byRule is null ? rule : Expression.OrElse(byRule, rule);
        }

        return new MailProjectScope(projectId, bindings.Select(b => b.MailAccountId).Distinct().ToList(),
            SourcesAny(inScope ?? Expression.Constant(false), source),
            SourcesAny(byRule ?? Expression.Constant(false), source));
    }

    /// <summary>The Project list's predicate.</summary>
    public Expression<Func<MailMessage, bool>> ProjectMail(AppDbContext db) =>
        And(AccountScope, And(Not(Rejected(db)), Or(Rule, Or(Linked(db, null), ThreadOfVerified(db)))));

    /// <summary>A verified or suggested link (by state, or either when null) on the email or its conversation.</summary>
    public Expression<Func<MailMessage, bool>> Linked(AppDbContext db, MailLinkState? state)
    {
        var projectId = ProjectId;
        return state switch
        {
            MailLinkState.Verified => m => db.MailLinks.Any(l => l.ProjectId == projectId && l.State == MailLinkState.Verified
                && (l.MailMessageId == m.Id || (l.MailConversationId != null && l.MailConversationId == m.ConversationId))),
            MailLinkState.Suggested => m => db.MailLinks.Any(l => l.ProjectId == projectId && l.State == MailLinkState.Suggested
                && (l.MailMessageId == m.Id || (l.MailConversationId != null && l.MailConversationId == m.ConversationId))),
            _ => m => db.MailLinks.Any(l => l.ProjectId == projectId && l.State != MailLinkState.Rejected
                && (l.MailMessageId == m.Id || (l.MailConversationId != null && l.MailConversationId == m.ConversationId))),
        };
    }

    /// <summary>A rejected link on the email or its conversation: not this project's mail.</summary>
    public Expression<Func<MailMessage, bool>> Rejected(AppDbContext db)
    {
        var projectId = ProjectId;
        return m => db.MailLinks.Any(l => l.ProjectId == projectId && l.State == MailLinkState.Rejected
            && (l.MailMessageId == m.Id || (l.MailConversationId != null && l.MailConversationId == m.ConversationId)));
    }

    /// <summary>Another email in the same conversation has a verified link: replies follow it as suggested.</summary>
    public Expression<Func<MailMessage, bool>> ThreadOfVerified(AppDbContext db)
    {
        var projectId = ProjectId;
        return m => m.ConversationId != null && db.MailLinks.Any(l => l.ProjectId == projectId && l.State == MailLinkState.Verified
            && l.MailMessage != null && l.MailMessage.ConversationId == m.ConversationId);
    }

    /// <summary>Linked to a task, directly or through its conversation.</summary>
    public Expression<Func<MailMessage, bool>> LinkedToTask(AppDbContext db, int taskId)
    {
        var projectId = ProjectId;
        return m => db.MailLinks.Any(l => l.ProjectId == projectId && l.TaskItemId == taskId && l.State != MailLinkState.Rejected
            && (l.MailMessageId == m.Id || (l.MailConversationId != null && l.MailConversationId == m.ConversationId)));
    }

    public static Expression<Func<T, bool>> And<T>(Expression<Func<T, bool>> left, Expression<Func<T, bool>> right) =>
        Combine(left, right, Expression.AndAlso);

    public static Expression<Func<T, bool>> Or<T>(Expression<Func<T, bool>> left, Expression<Func<T, bool>> right) =>
        Combine(left, right, Expression.OrElse);

    public static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> predicate) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    private static Expression<Func<T, bool>> Combine<T>(Expression<Func<T, bool>> left, Expression<Func<T, bool>> right,
        Func<Expression, Expression, BinaryExpression> join)
    {
        var parameter = left.Parameters[0];
        var rightBody = new ReplaceParameter(right.Parameters[0], parameter).Visit(right.Body)!;
        return Expression.Lambda<Func<T, bool>>(join(left.Body, rightBody), parameter);
    }

    private static Expression<Func<MailMessage, bool>> SourcesAny(Expression body, ParameterExpression source)
    {
        var sourcePredicate = Expression.Lambda<Func<MailMessageSource, bool>>(body, source);
        var mail = Expression.Parameter(typeof(MailMessage), "m");
        var any = Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(MailMessageSource)],
            Expression.Property(mail, nameof(MailMessage.Sources)), sourcePredicate);
        return Expression.Lambda<Func<MailMessage, bool>>(any, mail);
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

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
