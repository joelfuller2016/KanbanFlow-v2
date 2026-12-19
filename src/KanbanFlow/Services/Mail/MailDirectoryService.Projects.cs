using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed partial class MailDirectoryService
{
    /// <summary>How many people and companies the project directory lists; the totals count them all.</summary>
    public const int ProjectDirectoryLimit = 100;

    public async Task<ProjectDirectoryView> GetProjectDirectoryAsync(int projectId, CancellationToken ct = default, string? scope = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => new { p.Id, p.Name, p.Company })
            .FirstOrDefaultAsync(ct) ?? throw new ProjectNotFoundException(projectId);
        var company = await MatchProjectCompanyAsync(db, project.Company, ct);
        var ties = await TiesAsync(db, projectId, ct);
        var inScope = await ProjectMessageIdsAsync(db, projectId, ct, scope);

        var personRows = await (from p in db.MessageParticipants.AsNoTracking()
                                where p.PersonId != null && inScope.Contains(p.MailMessageId)
                                join m in db.MailMessages on p.MailMessageId equals m.Id
                                group new { p.MailMessageId, m.SentAt } by p.PersonId!.Value into g
                                select new { Id = g.Key, Count = g.Select(x => x.MailMessageId).Distinct().Count(), Last = g.Max(x => x.SentAt) })
            .ToListAsync(ct);
        var companyRows = await (from p in db.MessageParticipants.AsNoTracking()
                                 where p.Person != null && p.Person.CompanyId != null && inScope.Contains(p.MailMessageId)
                                 join m in db.MailMessages on p.MailMessageId equals m.Id
                                 group new { p.MailMessageId, m.SentAt } by p.Person!.CompanyId!.Value into g
                                 select new { Id = g.Key, Count = g.Select(x => x.MailMessageId).Distinct().Count(), Last = g.Max(x => x.SentAt) })
            .ToListAsync(ct);
        var tiedPeople = ties.Where(t => t.Person is not null).Select(t => t.Person!.Id).ToHashSet();
        var tiedCompanies = ties.Where(t => t.Company is not null).Select(t => t.Company!.Id).ToHashSet();

        var personIds = personRows.Select(r => r.Id).Union(tiedPeople).ToList();
        var people = await db.People.AsNoTracking().Where(p => personIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name, p.Status }).ToDictionaryAsync(p => p.Id, ct);
        var companyIds = companyRows.Select(r => r.Id).Union(tiedCompanies).ToList();
        var companies = await db.Companies.AsNoTracking().Where(c => companyIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name, c.Status }).ToDictionaryAsync(c => c.Id, ct);

        var peopleEntries = personIds.Where(people.ContainsKey).Select(id =>
            {
                var row = personRows.FirstOrDefault(r => r.Id == id);
                return new DirectoryEntryCount(id, people[id].Name, people[id].Status.ToString(), row?.Count ?? 0, row?.Last, tiedPeople.Contains(id));
            })
            .OrderByDescending(e => e.MessageCount).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Id).ToList();
        var companyEntries = companyIds.Where(companies.ContainsKey).Select(id =>
            {
                var row = companyRows.FirstOrDefault(r => r.Id == id);
                return new DirectoryEntryCount(id, companies[id].Name, companies[id].Status.ToString(), row?.Count ?? 0, row?.Last, tiedCompanies.Contains(id));
            })
            .OrderByDescending(e => e.MessageCount).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Id).ToList();
        return new ProjectDirectoryView(project.Id, project.Name, company, ties,
            peopleEntries.Take(ProjectDirectoryLimit).ToList(), peopleEntries.Count,
            companyEntries.Take(ProjectDirectoryLimit).ToList(), companyEntries.Count);
    }

    public async Task<ProjectTieView> TieAsync(int projectId, int? personId, int? companyId, string? actor, CancellationToken ct = default)
    {
        if (personId is null == companyId is null) throw new ValidationException("Give either personId or companyId to tie to the project.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        if (personId is int person)
        {
            var name = await db.People.Where(p => p.Id == person).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? throw new PersonNotFoundException(person);
            if (await db.ProjectTies.AnyAsync(t => t.ProjectId == projectId && t.PersonId == person, ct))
                throw new ValidationException($"{name} is already tied to this project.");
        }
        else
        {
            var company = companyId!.Value;
            var name = await db.Companies.Where(c => c.Id == company).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? throw new CompanyNotFoundException(company);
            if (await db.ProjectTies.AnyAsync(t => t.ProjectId == projectId && t.CompanyId == company, ct))
                throw new ValidationException($"{name} is already tied to this project.");
        }
        var tie = new ProjectTie { ProjectId = projectId, PersonId = personId, CompanyId = companyId, CreatedAt = Now };
        db.ProjectTies.Add(tie);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return (await TiesAsync(db, projectId, ct)).First(t => t.Id == tie.Id);
    }

    public async Task UntieAsync(int projectId, int tieId, string? actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tie = await db.ProjectTies.FirstOrDefaultAsync(t => t.Id == tieId && t.ProjectId == projectId, ct)
            ?? throw new ProjectTieNotFoundException(projectId, tieId);
        db.ProjectTies.Remove(tie);
        await db.SaveChangesWithAuditAsync(actor, ct);
    }

    public async Task<IReadOnlyList<MessageParticipantsView>> ListParticipantsAsync(IReadOnlyList<int>? messageIds, CancellationToken ct = default)
    {
        var ids = (messageIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw new ValidationException("Give one or more email ids.");
        if (ids.Count > MaxParticipantMessages) throw new ValidationException($"At most {MaxParticipantMessages} emails at a time.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var known = await db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct);
        var missing = ids.Where(id => !known.Contains(id)).ToList();
        if (missing.Count > 0) throw new MailMessageNotFoundException(missing[0]);
        var participants = await db.MessageParticipants.AsNoTracking().Include(p => p.Person).ThenInclude(p => p!.Company)
            .Where(p => ids.Contains(p.MailMessageId)).OrderBy(p => p.Role).ThenBy(p => p.Id).ToListAsync(ct);
        return ids.Select(id => new MessageParticipantsView(id, participants.Where(p => p.MailMessageId == id).Select(ToView).ToList())).ToList();
    }

    public async Task<DirectorySuggestions> GetSuggestionsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var suggestedPeople = await db.People.CountAsync(p => p.Status == DirectoryStatus.Suggested, ct);
        var suggestedCompanies = await db.Companies.CountAsync(c => c.Status == DirectoryStatus.Suggested, ct);

        var pending = await db.MessageParticipants.AsNoTracking().Where(p => p.PersonId == null && p.Via != null && p.Name != null)
            .Select(p => new { p.Name, p.Via, p.MailMessageId, p.MailMessage.SentAt }).ToListAsync(ct);
        var notices = new List<UnmatchedNoticeName>();
        foreach (var group in pending.GroupBy(p => MailDirectoryRules.NameKey(p.Name)).Where(g => g.Key.Length > 0))
        {
            var candidates = await MailDirectoryStore.PeopleNamed(db, group.Key).Include(p => p.Company)
                .OrderBy(p => p.NameKey).ThenBy(p => p.Id).Take(10).ToListAsync(ct);
            notices.Add(new UnmatchedNoticeName(
                group.OrderByDescending(p => p.SentAt).First().Name!,
                group.GroupBy(p => p.Via).OrderByDescending(v => v.Count()).First().Key,
                group.Select(p => p.MailMessageId).Distinct().Count(),
                group.Max(p => p.SentAt),
                candidates.Select(PersonRefOf).ToList()));
        }

        var projects = await db.Projects.AsNoTracking().Where(p => p.Company != null).OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.Name, p.Company }).ToListAsync(ct);
        var unmatched = new List<UnmatchedProjectCompany>();
        foreach (var group in projects.GroupBy(p => MailDirectoryRules.NameKey(p.Company)).Where(g => g.Key.Length > 0))
        {
            var candidates = await MailDirectoryStore.CompaniesNamed(db, group.Key).OrderBy(c => c.NameKey).ThenBy(c => c.Id).Take(10).ToListAsync(ct);
            if (candidates.Count == 1) continue;
            unmatched.Add(new UnmatchedProjectCompany(MailDirectoryRules.CleanDisplayName(group.First().Company) ?? group.Key,
                group.Select(p => new NamedRef(p.Id, p.Name)).ToList(), candidates.Select(c => CompanyRefOf(c)!).ToList()));
        }
        return new DirectorySuggestions(suggestedPeople, suggestedCompanies,
            notices.OrderByDescending(n => n.LastMessageAt).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            unmatched.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>The project's free-text Company matched by name or alias to exactly one directory company. The text is only read.</summary>
    internal static async Task<ProjectCompanyMatch> MatchProjectCompanyAsync(AppDbContext db, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return new ProjectCompanyMatch(null, "None", null, []);
        var candidates = await MailDirectoryStore.CompaniesNamed(db, text).OrderBy(c => c.NameKey).ThenBy(c => c.Id).Take(10).ToListAsync(ct);
        var refs = candidates.Select(c => CompanyRefOf(c)!).ToList();
        return candidates.Count switch
        {
            0 => new ProjectCompanyMatch(text, "NotFound", null, []),
            1 => new ProjectCompanyMatch(text, "Matched", refs[0], refs),
            _ => new ProjectCompanyMatch(text, "Ambiguous", null, refs)
        };
    }

    private static async Task<List<ProjectTieView>> TiesAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var ties = await db.ProjectTies.AsNoTracking().Include(t => t.Person).ThenInclude(p => p!.Company).Include(t => t.Company)
            .Where(t => t.ProjectId == projectId).OrderBy(t => t.Id).ToListAsync(ct);
        return ties.Select(t => new ProjectTieView(t.Id, t.ProjectId, t.PersonId is null ? "Company" : "Person",
            t.Person is null ? null : PersonRefOf(t.Person), CompanyRefOf(t.Company), t.CreatedAt)).ToList();
    }

    private static MessageParticipantView ToView(MessageParticipant participant)
    {
        var match = participant.PersonId is not null ? "Person"
            : participant.Via is null && participant.IsAutomated ? "Automated"
            : "SuggestedNew";
        return new MessageParticipantView(participant.Id, participant.MailMessageId, participant.Role.ToString(), participant.Address,
            participant.Name, participant.Via, participant.IsAutomated, match,
            participant.Person is null ? null : PersonRefOf(participant.Person));
    }
}
