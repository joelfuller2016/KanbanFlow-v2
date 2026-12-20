using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

public sealed partial class MailDirectoryService
{
    public async Task<CompanyPage> ListCompaniesAsync(CompanyQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var companies = db.Companies.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = MailDirectoryRules.NameKey(query.Search);
            companies = companies.Where(c => c.NameKey.Contains(term)
                || (c.AliasKeys != null && c.AliasKeys.Contains(term))
                || (c.DomainKeys != null && c.DomainKeys.Contains(term)));
        }
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var status = ParseStatus(query.Status);
            companies = companies.Where(c => c.Status == status);
        }
        IQueryable<int>? scope = null;
        if (query.ProjectId is int projectId)
        {
            scope = await ProjectMessageIdsAsync(db, projectId, ct);
            var projectScope = scope;
            companies = companies.Where(c => db.MessageParticipants.Any(mp => mp.Person != null && mp.Person.CompanyId == c.Id
                    && projectScope.Contains(mp.MailMessageId))
                || db.ProjectTies.Any(t => t.ProjectId == projectId && t.CompanyId == c.Id));
        }

        var total = await companies.CountAsync(ct);
        var limit = ClampLimit(query.Limit);
        if (DecodeNameCursor(query.Cursor) is var (key, id))
            companies = companies.Where(c => string.Compare(c.NameKey, key) > 0 || (c.NameKey == key && c.Id > id));
        var rows = await companies.OrderBy(c => c.NameKey).ThenBy(c => c.Id).Take(limit + 1).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var ids = page.Select(c => c.Id).ToList();
        var stats = await CompanyStatsAsync(db, ids, scope, ct);
        var people = await PeopleCountsAsync(db, ids, ct);
        var items = page.Select(c => ToSummary(c, people.GetValueOrDefault(c.Id), stats.GetValueOrDefault(c.Id))).ToList();
        var next = rows.Count > limit ? EncodeNameCursor(page[^1].NameKey, page[^1].Id) : null;
        return new CompanyPage(items, total, next);
    }

    public async Task<CompanyDetail> GetCompanyAsync(int companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await CompanyDetailAsync(db, companyId, ct);
    }

    public async Task<CompanyDetail> CreateCompanyAsync(CompanyInput input, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = MailDirectoryRules.NormalizeName(input.Name, "A company's name");
        var aliases = MailDirectoryRules.NormalizeAliases(input.Aliases, name);
        var domains = MailDirectoryRules.NormalizeDomains(input.Domains);
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EnsureDomainsFreeAsync(db, domains, null, ct);
        var company = new Company
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            Aliases = MailDirectoryRules.JoinLines(aliases.ToList()),
            AliasKeys = MailDirectoryRules.AliasKeysOf(aliases),
            Domains = MailDirectoryRules.JoinLines(domains.ToList()),
            DomainKeys = MailDirectoryRules.KeysOf(domains),
            Status = DirectoryStatus.Confirmed,
            NameSetByUser = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Companies.Add(company);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await MailDirectoryStore.FillCompanyForDomainsAsync(db, company.Id, domains, now, actor, ct);
        await transaction.CommitAsync(ct);
        return await CompanyDetailAsync(db, company.Id, ct);
    }

    public async Task<CompanyDetail> UpdateCompanyAsync(int companyId, CompanyUpdate update, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var company = await db.Companies.FirstOrDefaultAsync(c => c.Id == companyId, ct) ?? throw new CompanyNotFoundException(companyId);
        var changed = false;
        if (update.Name is not null)
        {
            var name = MailDirectoryRules.NormalizeName(update.Name, "A company's name");
            company.Name = name;
            company.NameKey = MailDirectoryRules.NameKey(name);
            company.NameSetByUser = true;
            changed = true;
        }
        if (update.Aliases is not null || update.Name is not null)
        {
            var aliases = MailDirectoryRules.NormalizeAliases(update.Aliases ?? MailDirectoryRules.SplitLines(company.Aliases), company.Name,
                enforceLimit: update.Aliases is not null);
            company.Aliases = MailDirectoryRules.JoinLines(aliases.ToList());
            company.AliasKeys = MailDirectoryRules.AliasKeysOf(aliases);
            changed |= update.Aliases is not null;
        }
        IReadOnlyList<string> added = [];
        if (update.Domains is not null)
        {
            var domains = MailDirectoryRules.NormalizeDomains(update.Domains);
            await EnsureDomainsFreeAsync(db, domains, companyId, ct);
            var before = MailDirectoryRules.SplitLines(company.Domains);
            added = domains.Where(d => !before.Contains(d)).ToList();
            company.Domains = MailDirectoryRules.JoinLines(domains.ToList());
            company.DomainKeys = MailDirectoryRules.KeysOf(domains);
            changed = true;
        }
        if (update.Status is not null) company.Status = ParseStatus(update.Status);
        else if (changed) company.Status = DirectoryStatus.Confirmed;
        company.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync(actor, ct);
        await MailDirectoryStore.FillCompanyForDomainsAsync(db, companyId, added, now, actor, ct);
        await transaction.CommitAsync(ct);
        return await CompanyDetailAsync(db, companyId, ct);
    }

    public async Task<CompanyDetail> MergeCompaniesAsync(int companyId, IReadOnlyList<int>? mergeCompanyIds, string? actor, CancellationToken ct = default)
    {
        var sourceIds = (mergeCompanyIds ?? []).Distinct().ToList();
        if (sourceIds.Count == 0) throw new ValidationException("Choose at least one company to merge into this one.");
        if (sourceIds.Contains(companyId)) throw new ValidationException("A company cannot be merged into itself.");
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var target = await db.Companies.FirstOrDefaultAsync(c => c.Id == companyId, ct) ?? throw new CompanyNotFoundException(companyId);
        var sources = await db.Companies.Where(c => sourceIds.Contains(c.Id)).ToListAsync(ct);
        var missing = sourceIds.Where(id => sources.All(s => s.Id != id)).ToList();
        if (missing.Count > 0) throw new CompanyNotFoundException(missing[0]);

        var aliases = MailDirectoryRules.SplitLines(target.Aliases).ToList();
        var domains = MailDirectoryRules.SplitLines(target.Domains).ToList();
        foreach (var source in sources.OrderBy(s => s.Id))
        {
            // The merged names stay as aliases, so a project's Company text and notices still match.
            aliases.Add(source.Name);
            aliases.AddRange(MailDirectoryRules.SplitLines(source.Aliases));
            domains.AddRange(MailDirectoryRules.SplitLines(source.Domains).Where(d => !domains.Contains(d)));
        }
        var merged = MailDirectoryRules.NormalizeAliases(aliases, target.Name, enforceLimit: false);
        target.Aliases = MailDirectoryRules.JoinLines(merged.ToList());
        target.AliasKeys = MailDirectoryRules.AliasKeysOf(merged);
        target.Domains = MailDirectoryRules.JoinLines(domains);
        target.DomainKeys = MailDirectoryRules.KeysOf(domains);
        target.Status = DirectoryStatus.Confirmed;
        target.UpdatedAt = now;

        // The merged companies' people move with them, tracked, so each move is in their history.
        foreach (var person in await db.People.Where(p => p.CompanyId != null && sourceIds.Contains(p.CompanyId.Value)).ToListAsync(ct))
        {
            person.CompanyId = companyId;
            person.UpdatedAt = now;
        }
        var tiedProjects = await db.ProjectTies.Where(t => t.CompanyId == companyId).Select(t => t.ProjectId).ToListAsync(ct);
        foreach (var tie in await db.ProjectTies.Where(t => t.CompanyId != null && sourceIds.Contains(t.CompanyId.Value)).ToListAsync(ct))
        {
            if (tiedProjects.Contains(tie.ProjectId)) db.ProjectTies.Remove(tie);
            else
            {
                tie.CompanyId = companyId;
                tiedProjects.Add(tie.ProjectId);
            }
        }
        db.ChangeTracker.DetectChanges();
        db.Companies.RemoveRange(sources);
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return await CompanyDetailAsync(db, companyId, ct);
    }

    public async Task<CompanySplitResult> SplitCompanyAsync(int companyId, CompanySplit split, string? actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(split);
        var domains = MailDirectoryRules.NormalizeDomains(split.Domains);
        if (domains.Count == 0) throw new ValidationException("Choose the domains to split off into a new company.");
        var now = Now;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var company = await db.Companies.FirstOrDefaultAsync(c => c.Id == companyId, ct) ?? throw new CompanyNotFoundException(companyId);
        var current = MailDirectoryRules.SplitLines(company.Domains).ToList();
        foreach (var domain in domains)
            if (!current.Contains(domain)) throw new ValidationException($"{domain} is not a domain of {company.Name}.");
        var remaining = current.Where(d => !domains.Contains(d)).ToList();

        var nameGiven = !string.IsNullOrWhiteSpace(split.Name);
        var name = nameGiven ? MailDirectoryRules.NormalizeName(split.Name, "The new company's name") : MailDirectoryRules.CompanyNameFromDomain(domains[0]);
        if (!nameGiven && await MailDirectoryStore.CompaniesNamed(db, name).AnyAsync(ct)) name = MailDirectoryRules.RegistrableDomain(domains[0]);
        var created = new Company
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            Domains = MailDirectoryRules.JoinLines(domains.ToList()),
            DomainKeys = MailDirectoryRules.KeysOf(domains),
            Status = DirectoryStatus.Confirmed,
            NameSetByUser = nameGiven,
            CreatedAt = now,
            UpdatedAt = now
        };
        company.Domains = MailDirectoryRules.JoinLines(remaining);
        company.DomainKeys = MailDirectoryRules.KeysOf(remaining);
        // A merge kept the split-off company's name as an alias; it leaves with the company, as a person split does.
        var keptAliases = MailDirectoryRules.SplitLines(company.Aliases).Where(a => MailDirectoryRules.NameKey(a) != created.NameKey).ToList();
        company.Aliases = MailDirectoryRules.JoinLines(keptAliases);
        company.AliasKeys = MailDirectoryRules.AliasKeysOf(keptAliases);
        company.UpdatedAt = now;
        db.Companies.Add(created);
        await db.SaveChangesWithAuditAsync(actor, ct);

        // People whose work addresses are all on the split-off domains move with them, unless a person chose their company.
        // An address is on the most specific of the company's domains that covers it, as new mail is matched, so the
        // people of a subdomain the company keeps stay with it.
        string? OwnerOf(string addressDomain) => current.Where(d => MailDirectoryStore.Covers(d, addressDomain)).MaxBy(d => d.Length);
        var people = await db.People.Include(p => p.Addresses).Where(p => p.CompanyId == companyId && !p.CompanySetByUser).ToListAsync(ct);
        foreach (var person in people)
        {
            var work = person.Addresses.Where(a => MailDirectoryRules.IsWorkDomain(a.Domain)).ToList();
            if (work.Count > 0 && work.All(a => OwnerOf(a.Domain) is { } owner && domains.Contains(owner)))
            {
                person.CompanyId = created.Id;
                person.UpdatedAt = now;
            }
        }
        await db.SaveChangesWithAuditAsync(actor, ct);
        await transaction.CommitAsync(ct);
        return new CompanySplitResult(await CompanyDetailAsync(db, companyId, ct), await CompanyDetailAsync(db, created.Id, ct));
    }

    public async Task<DirectoryTimelinePage> GetCompanyTimelineAsync(int companyId, TimelineQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Companies.AnyAsync(c => c.Id == companyId, ct)) throw new CompanyNotFoundException(companyId);
        return await TimelineAsync(db, p => p.Person != null && p.Person.CompanyId == companyId, query, ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private async Task<CompanyDetail> CompanyDetailAsync(AppDbContext db, int companyId, CancellationToken ct)
    {
        var company = await db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId, ct)
            ?? throw new CompanyNotFoundException(companyId);
        var stats = (await CompanyStatsAsync(db, [companyId], null, ct)).GetValueOrDefault(companyId);
        var people = await db.People.AsNoTracking().Include(p => p.Company).Include(p => p.Addresses)
            .Where(p => p.CompanyId == companyId).OrderBy(p => p.NameKey).ThenBy(p => p.Id).ToListAsync(ct);
        var peopleStats = await PersonStatsAsync(db, people.Select(p => p.Id).ToList(), null, ct);
        var ties = await db.ProjectTies.AsNoTracking().Where(t => t.CompanyId == companyId).ToDictionaryAsync(t => t.ProjectId, t => t.Id, ct);
        var namedBy = await ProjectsNamingAsync(db, company, ct);
        var projects = await ProjectsOfAsync(db, MailDirectoryQueries.MessageIdsForCompany(db, companyId), ties, namedBy, ct);
        return new CompanyDetail(
            company.Id,
            company.Name,
            company.Status.ToString(),
            MailDirectoryRules.SplitLines(company.Aliases),
            MailDirectoryRules.SplitLines(company.Domains),
            company.NameSetByUser,
            people.Count,
            stats?.Count ?? 0,
            stats?.First,
            stats?.Last,
            people.Select(p => ToSummary(p, peopleStats.GetValueOrDefault(p.Id))).ToList(),
            projects,
            company.CreatedAt,
            company.UpdatedAt);
    }

    /// <summary>The projects whose Company text names this company and no other (by name or alias).</summary>
    private static async Task<List<int>> ProjectsNamingAsync(AppDbContext db, Company company, CancellationToken ct)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { company.NameKey };
        foreach (var alias in MailDirectoryRules.SplitLines(company.Aliases)) keys.Add(MailDirectoryRules.NameKey(alias));
        var projects = await db.Projects.AsNoTracking().Where(p => p.Company != null).Select(p => new { p.Id, p.Company }).ToListAsync(ct);
        var result = new List<int>();
        foreach (var group in projects.GroupBy(p => MailDirectoryRules.NameKey(p.Company)).Where(g => keys.Contains(g.Key)))
        {
            var candidates = await MailDirectoryStore.CompaniesNamed(db, group.Key).Select(c => c.Id).Take(2).ToListAsync(ct);
            if (candidates.Count == 1 && candidates[0] == company.Id) result.AddRange(group.Select(p => p.Id));
        }
        return result;
    }

    private static CompanySummary ToSummary(Company company, int peopleCount, EntryStats? stats) =>
        new(company.Id, company.Name, company.Status.ToString(), MailDirectoryRules.SplitLines(company.Domains),
            MailDirectoryRules.SplitLines(company.Aliases), peopleCount, stats?.Count ?? 0, stats?.Last);

    private static async Task<Dictionary<int, int>> PeopleCountsAsync(AppDbContext db, IReadOnlyCollection<int> companyIds, CancellationToken ct) =>
        companyIds.Count == 0 ? [] : await db.People.AsNoTracking().Where(p => p.CompanyId != null && companyIds.Contains(p.CompanyId.Value))
            .GroupBy(p => p.CompanyId!.Value).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    private static async Task EnsureDomainsFreeAsync(AppDbContext db, IReadOnlyList<string> domains, int? exceptCompanyId, CancellationToken ct)
    {
        foreach (var domain in domains)
        {
            var key = "|" + domain + "|";
            var owner = await db.Companies.AsNoTracking().Where(c => c.Id != exceptCompanyId && c.DomainKeys != null && c.DomainKeys.Contains(key))
                .Select(c => c.Name).FirstOrDefaultAsync(ct);
            if (owner is not null) throw new ValidationException($"{domain} already belongs to {owner}. Merge the two companies instead.");
        }
    }
}
