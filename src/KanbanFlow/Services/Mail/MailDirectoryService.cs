using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public interface IMailDirectoryService
{
    // People
    Task<PersonPage> ListPeopleAsync(PersonQuery query, CancellationToken ct = default);
    Task<PersonDetail> GetPersonAsync(int personId, CancellationToken ct = default);
    Task<PersonDetail> CreatePersonAsync(PersonInput input, string? actor, CancellationToken ct = default);
    Task<PersonDetail> UpdatePersonAsync(int personId, PersonUpdate update, string? actor, CancellationToken ct = default);

    /// <summary>Merges other people into this one: their addresses, emails, aliases and project ties move here, and they are removed.</summary>
    Task<PersonDetail> MergePeopleAsync(int personId, IReadOnlyList<int>? mergePersonIds, string? actor, CancellationToken ct = default);

    /// <summary>Splits addresses off into a new person, with the emails sent from or to them.</summary>
    Task<PersonSplitResult> SplitPersonAsync(int personId, PersonSplit split, string? actor, CancellationToken ct = default);

    Task<DirectoryTimelinePage> GetPersonTimelineAsync(int personId, TimelineQuery query, CancellationToken ct = default);

    // Companies
    Task<CompanyPage> ListCompaniesAsync(CompanyQuery query, CancellationToken ct = default);
    Task<CompanyDetail> GetCompanyAsync(int companyId, CancellationToken ct = default);
    Task<CompanyDetail> CreateCompanyAsync(CompanyInput input, string? actor, CancellationToken ct = default);
    Task<CompanyDetail> UpdateCompanyAsync(int companyId, CompanyUpdate update, string? actor, CancellationToken ct = default);

    /// <summary>Merges other companies into this one: their domains, aliases, people and project ties move here, and they are removed.</summary>
    Task<CompanyDetail> MergeCompaniesAsync(int companyId, IReadOnlyList<int>? mergeCompanyIds, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Splits domains off into a new company, with the people whose addresses are only on those domains. An address is
    /// on the most specific of the company's domains that covers it, so the people of a subdomain the company keeps stay.
    /// </summary>
    Task<CompanySplitResult> SplitCompanyAsync(int companyId, CompanySplit split, string? actor, CancellationToken ct = default);

    Task<DirectoryTimelinePage> GetCompanyTimelineAsync(int companyId, TimelineQuery query, CancellationToken ct = default);

    // Projects
    /// <summary>
    /// A project's people and companies, with their email counts. <paramref name="scope"/> is <c>project</c>
    /// (default: the project's mail) or <c>all</c> (every email in the project's accounts), as the Communication view's lists.
    /// </summary>
    Task<ProjectDirectoryView> GetProjectDirectoryAsync(int projectId, CancellationToken ct = default, string? scope = null);
    Task<ProjectTieView> TieAsync(int projectId, int? personId, int? companyId, string? actor, CancellationToken ct = default);
    Task UntieAsync(int projectId, int tieId, string? actor, CancellationToken ct = default);

    // Mail
    /// <summary>The senders and recipients of each email, with the person and company each one is.</summary>
    Task<IReadOnlyList<MessageParticipantsView>> ListParticipantsAsync(IReadOnlyList<int>? messageIds, CancellationToken ct = default);

    /// <summary>What waits for review: suggested people and companies, notice names no single person fits, and project Company texts no single company fits.</summary>
    Task<DirectorySuggestions> GetSuggestionsAsync(CancellationToken ct = default);
}

/// <summary>
/// People and companies from the mail (KF-39): read them, confirm, rename, merge and split them, read
/// their timelines, and tie them to projects. Every change a person makes goes through the audited save
/// boundary and sets the matching <c>*SetByUser</c> flag, so later syncs and AI runs never overwrite it.
/// </summary>
public sealed partial class MailDirectoryService(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
    : IMailDirectoryService
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxParticipantMessages = 200;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private sealed record EntryStats(int Count, DateTime? First, DateTime? Last);

    // ── References and parsing ────────────────────────────────────────────

    private static CompanyRef? CompanyRefOf(Company? company) =>
        company is null ? null : new CompanyRef(company.Id, company.Name, company.Status.ToString());

    private static PersonRef PersonRefOf(Person person) =>
        new(person.Id, person.Name, person.Status.ToString(), CompanyRefOf(person.Company));

    private static DirectoryStatus ParseStatus(string value) =>
        EnumParse.TryParseDefined<DirectoryStatus>(value.Trim(), out var status)
            ? status
            : throw new ValidationException($"Invalid status: {value}. Valid values: {string.Join(", ", Enum.GetNames<DirectoryStatus>())}.");

    private static int ClampLimit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    private static string EncodeNameCursor(string key, int id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(id.ToString(CultureInfo.InvariantCulture) + ":" + key));

    private static (string Key, int Id)? DecodeNameCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var colon = text.IndexOf(':');
            if (colon > 0 && int.TryParse(text[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                return (text[(colon + 1)..], id);
        }
        catch (FormatException)
        {
            // Reported below.
        }
        throw new ValidationException("The cursor is not valid. Use nextCursor from the previous page.");
    }

    private static async Task EnsureProjectAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
    }

    /// <summary>The ids of a project's emails, as a subquery; nothing when the project reads no mail account.</summary>
    /// <summary>
    /// The project's mail as the Communication view's Project list counts it (KF-38): a binding rule,
    /// a verified or suggested link, or a reply to a verified email, minus rejections. Null when the
    /// project has no accounts.
    /// </summary>
    private static async Task<Expression<Func<MailMessage, bool>>?> ProjectMailAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var scope = await MailProjectScope.LoadAsync(db, projectId, ct);
        return scope.IsEmpty ? null : scope.ProjectMail(db);
    }

    /// <summary>The All mail list's predicate: every email in the project's accounts after each binding's start date.</summary>
    private static async Task<Expression<Func<MailMessage, bool>>?> AccountScopeAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var scope = await MailProjectScope.LoadAsync(db, projectId, ct);
        return scope.IsEmpty ? null : scope.AccountScope;
    }

    private async Task<IQueryable<int>> ProjectMessageIdsAsync(AppDbContext db, int projectId, CancellationToken ct, string? scope = null)
    {
        await EnsureProjectAsync(db, projectId, ct);
        var all = (scope ?? "project").Trim().ToLowerInvariant() switch
        {
            "project" => false,
            "all" => true,
            _ => throw new ValidationException($"Invalid scope: {scope}. Valid values: project, all.")
        };
        var membership = all ? await AccountScopeAsync(db, projectId, ct) : await ProjectMailAsync(db, projectId, ct);
        return membership is null
            ? db.MailMessages.Where(m => false).Select(m => m.Id)
            : db.MailMessages.Where(membership).Select(m => m.Id);
    }

    // ── Counts ────────────────────────────────────────────────────────────

    private static async Task<Dictionary<int, EntryStats>> PersonStatsAsync(AppDbContext db, IReadOnlyCollection<int> personIds,
        IQueryable<int>? scope, CancellationToken ct)
    {
        if (personIds.Count == 0) return [];
        var participants = db.MessageParticipants.AsNoTracking().Where(p => p.PersonId != null && personIds.Contains(p.PersonId.Value));
        if (scope is not null) participants = participants.Where(p => scope.Contains(p.MailMessageId));
        var rows = await (from p in participants
                          join m in db.MailMessages on p.MailMessageId equals m.Id
                          group new { p.MailMessageId, m.SentAt } by p.PersonId!.Value into g
                          select new { PersonId = g.Key, Count = g.Select(x => x.MailMessageId).Distinct().Count(), First = g.Min(x => x.SentAt), Last = g.Max(x => x.SentAt) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.PersonId, r => new EntryStats(r.Count, r.First, r.Last));
    }

    private static async Task<Dictionary<int, EntryStats>> CompanyStatsAsync(AppDbContext db, IReadOnlyCollection<int> companyIds,
        IQueryable<int>? scope, CancellationToken ct)
    {
        if (companyIds.Count == 0) return [];
        var participants = db.MessageParticipants.AsNoTracking()
            .Where(p => p.Person != null && p.Person.CompanyId != null && companyIds.Contains(p.Person.CompanyId.Value));
        if (scope is not null) participants = participants.Where(p => scope.Contains(p.MailMessageId));
        var rows = await (from p in participants
                          join m in db.MailMessages on p.MailMessageId equals m.Id
                          group new { p.MailMessageId, m.SentAt } by p.Person!.CompanyId!.Value into g
                          select new { CompanyId = g.Key, Count = g.Select(x => x.MailMessageId).Distinct().Count(), First = g.Min(x => x.SentAt), Last = g.Max(x => x.SentAt) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.CompanyId, r => new EntryStats(r.Count, r.First, r.Last));
    }

    // ── Projects of emails ────────────────────────────────────────────────

    /// <summary>For each email, the projects it belongs to by their mail account bindings (KF-37's membership rule).</summary>
    private async Task<Dictionary<int, List<int>>> ProjectsOfMessagesAsync(AppDbContext db, IReadOnlyList<MailMessage> messages, CancellationToken ct)
    {
        var result = messages.ToDictionary(m => m.Id, _ => new List<int>());
        if (messages.Count == 0) return result;
        var accountIds = messages.SelectMany(m => m.Sources.Select(s => s.MailAccountId)).Distinct().ToList();
        var projectIds = await db.ProjectMailAccounts.AsNoTracking().Where(b => accountIds.Contains(b.MailAccountId))
            .Select(b => b.ProjectId).Distinct().OrderBy(id => id).ToListAsync(ct);
        var messageIds = result.Keys.ToList();
        foreach (var projectId in projectIds)
        {
            var membership = await ProjectMailAsync(db, projectId, ct);
            if (membership is null) continue;
            var members = await db.MailMessages.AsNoTracking().Where(membership).Where(m => messageIds.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct);
            foreach (var id in members) result[id].Add(projectId);
        }
        return result;
    }

    /// <summary>The projects a set of emails belongs to, with counts, plus the projects tied or (for companies) naming the entry.</summary>
    private async Task<List<DirectoryProjectView>> ProjectsOfAsync(AppDbContext db, IQueryable<int> messageIds,
        IReadOnlyDictionary<int, int> tieByProject, IReadOnlyCollection<int> namedBy, CancellationToken ct)
    {
        var accountIds = await db.MailMessageSources.AsNoTracking().Where(s => messageIds.Contains(s.MailMessageId))
            .Select(s => s.MailAccountId).Distinct().ToListAsync(ct);
        var boundProjects = await db.ProjectMailAccounts.AsNoTracking().Where(b => accountIds.Contains(b.MailAccountId))
            .Select(b => b.ProjectId).Distinct().ToListAsync(ct);
        var counts = new Dictionary<int, int>();
        foreach (var projectId in boundProjects)
        {
            var membership = await ProjectMailAsync(db, projectId, ct);
            if (membership is null) continue;
            var count = await db.MailMessages.AsNoTracking().Where(membership).Where(m => messageIds.Contains(m.Id)).CountAsync(ct);
            if (count > 0) counts[projectId] = count;
        }
        var all = counts.Keys.Union(tieByProject.Keys).Union(namedBy).ToList();
        var names = await db.Projects.AsNoTracking().Where(p => all.Contains(p.Id)).Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return all.Where(names.ContainsKey)
            .Select(id => new DirectoryProjectView(id, names[id], counts.GetValueOrDefault(id),
                tieByProject.TryGetValue(id, out var tieId) ? tieId : null, namedBy.Contains(id)))
            .OrderByDescending(p => p.MessageCount).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ProjectId)
            .ToList();
    }

    // ── Timelines ─────────────────────────────────────────────────────────

    /// <summary>The emails of the participants that <paramref name="involved"/> selects, newest first, with the projects each belongs to.</summary>
    private async Task<DirectoryTimelinePage> TimelineAsync(AppDbContext db, Expression<Func<MessageParticipant, bool>> involved, TimelineQuery query,
        CancellationToken ct)
    {
        var ids = db.MessageParticipants.Where(involved).Select(p => p.MailMessageId);
        var messages = db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.Id));
        if (query.ProjectId is int projectId)
        {
            var projectIds = await ProjectMessageIdsAsync(db, projectId, ct);
            messages = messages.Where(m => projectIds.Contains(m.Id));
        }
        if (query.AccountId is int accountId) messages = messages.Where(m => m.Sources.Any(s => s.MailAccountId == accountId));

        var total = await messages.CountAsync(ct);
        var limit = ClampLimit(query.Limit);
        if (MailQueryService.DecodeCursor(query.Cursor) is var (cursorAt, cursorId) && cursorId > 0)
            messages = messages.Where(m => m.SentAt < cursorAt || (m.SentAt == cursorAt && m.Id < cursorId));
        var rows = await messages.OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(limit + 1)
            .Include(m => m.Sources).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var pageIds = page.Select(m => m.Id).ToList();

        var involvement = await db.MessageParticipants.AsNoTracking().Where(involved)
            .Where(p => pageIds.Contains(p.MailMessageId) && p.PersonId != null)
            .Select(p => new { p.MailMessageId, PersonId = p.PersonId!.Value, p.Person!.Name, p.Role })
            .ToListAsync(ct);
        var projectsByMessage = await ProjectsOfMessagesAsync(db, page, ct);
        var projectIdsOnPage = projectsByMessage.Values.SelectMany(p => p).Distinct().ToList();
        var accountIdsOnPage = page.SelectMany(m => m.Sources.Select(s => s.MailAccountId)).Distinct().ToList();
        var projects = await db.Projects.AsNoTracking().Where(p => projectIdsOnPage.Contains(p.Id)).OrderBy(p => p.Id)
            .Select(p => new NamedRef(p.Id, p.Name)).ToListAsync(ct);
        var accounts = await db.MailAccounts.AsNoTracking().Where(a => accountIdsOnPage.Contains(a.Id)).OrderBy(a => a.Id)
            .Select(a => new NamedRef(a.Id, a.Address)).ToListAsync(ct);

        var items = page.Select(m => new DirectoryTimelineItem(
            MailQueryService.ToSummary(m, null),
            involvement.Where(i => i.MailMessageId == m.Id).GroupBy(i => i.PersonId)
                .Select(g => new TimelineInvolvement(g.Key, g.First().Name, g.Select(i => i.Role).Distinct().Order().Select(r => r.ToString()).ToList()))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            projectsByMessage[m.Id])).ToList();
        var next = rows.Count > limit ? MailQueryService.EncodeCursor(page[^1].SentAt, page[^1].Id) : null;
        return new DirectoryTimelinePage(items, total, next, projects, accounts);
    }
}
