using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Directory lookups and writes shared by sync matching and the people and companies service (KF-39).
/// Every match follows video-review's roster rule: an id is assigned only when exactly one candidate
/// fits, and anything else is left as suggested new.
/// </summary>
internal static class MailDirectoryStore
{
    /// <summary>
    /// The company for a mail domain: the one whose domains hold the domain or its nearest parent. With
    /// <paramref name="create"/>, a work domain no company holds gets a new suggested company. Free-mail
    /// domains never have one.
    /// </summary>
    /// <param name="audited">
    /// For a person's own operation (creating or splitting a person): the new company goes through the audited save
    /// boundary, inside the operation's transaction, as <paramref name="actor"/>'s change. Sync leaves it out and saves
    /// plainly, like synced mail.
    /// </param>
    public static async Task<(int? CompanyId, bool Created)> CompanyForDomainAsync(AppDbContext db, string domain, bool create, DateTime now,
        CancellationToken ct, bool audited = false, string? actor = null)
    {
        if (!MailDirectoryRules.IsWorkDomain(domain)) return (null, false);
        foreach (var candidate in MailDirectoryRules.DomainAndParents(domain))
        {
            var key = "|" + candidate + "|";
            var ids = await db.Companies.AsNoTracking().Where(c => c.DomainKeys != null && c.DomainKeys.Contains(key))
                .Select(c => c.Id).Take(2).ToListAsync(ct);
            if (ids.Count == 1) return (ids[0], false);
            // Two companies claim the same domain: never guess between them.
            if (ids.Count > 1) return (null, false);
        }
        if (!create) return (null, false);

        var registrable = MailDirectoryRules.RegistrableDomain(domain);
        var name = MailDirectoryRules.CompanyNameFromDomain(registrable);
        // A different company already goes by that name, so the domain itself names the new one.
        if (await CompaniesNamed(db, name).AnyAsync(ct)) name = registrable;
        var company = new Company
        {
            Name = name,
            NameKey = MailDirectoryRules.NameKey(name),
            Domains = registrable,
            DomainKeys = "|" + registrable + "|",
            Status = DirectoryStatus.Suggested,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Companies.Add(company);
        if (audited) await db.SaveChangesWithAuditAsync(actor, ct);
        else await db.SaveChangesAsync(ct);
        return (company.Id, true);
    }

    /// <summary>Companies whose name or one of whose aliases folds to the same key as <paramref name="name"/>.</summary>
    public static IQueryable<Company> CompaniesNamed(AppDbContext db, string? name)
    {
        var key = MailDirectoryRules.NameKey(name);
        var aliasKey = "|" + key + "|";
        return db.Companies.AsNoTracking().Where(c => key.Length > 0 && (c.NameKey == key || (c.AliasKeys != null && c.AliasKeys.Contains(aliasKey))));
    }

    /// <summary>People whose name or one of whose aliases folds to the same key as <paramref name="name"/>.</summary>
    public static IQueryable<Person> PeopleNamed(AppDbContext db, string? name)
    {
        var key = MailDirectoryRules.NameKey(name);
        var aliasKey = "|" + key + "|";
        return db.People.AsNoTracking().Where(p => key.Length > 0 && (p.NameKey == key || (p.AliasKeys != null && p.AliasKeys.Contains(aliasKey))));
    }

    /// <summary>
    /// The existing person behind a notice. When the notice carries an address (KF-37 finds it from earlier
    /// mail by the same display name), the address decides only if no other person has that name or alias;
    /// otherwise the one person with the name. <c>TrustAddress</c> says the address may stand for the
    /// person, even when it has no person yet.
    /// </summary>
    public static async Task<(int? PersonId, bool TrustAddress)> PersonBehindAsync(AppDbContext db, string? name, string? address,
        CancellationToken ct)
    {
        var named = await PeopleNamed(db, name).Select(p => p.Id).Take(2).ToListAsync(ct);
        if (address is null) return (named.Count == 1 ? named[0] : null, false);
        var owner = await db.PersonAddresses.AsNoTracking().Where(a => a.Address == address).Select(a => (int?)a.PersonId).FirstOrDefaultAsync(ct);
        // Nobody has the address yet: the one person with the name, if there is exactly one, without the address; with
        // nobody of that name the address stands for a person still to come.
        if (owner is null) return named.Count switch { 0 => (null, true), 1 => (named[0], false), _ => (null, false) };
        // Several people with the name, or one other than the address's person: never guess between them.
        var trust = named.Count == 0 || (named.Count == 1 && named[0] == owner);
        return trust ? (owner, true) : (null, false);
    }

    /// <summary>
    /// Assigns notices whose person behind them was not known (a suggested new person) to the person who
    /// now fits by <see cref="PersonBehindAsync"/>. With <paramref name="nameKeys"/>, only those names are
    /// tried. Returns how many notices were assigned.
    /// </summary>
    public static async Task<int> ResolveNoticesAsync(AppDbContext db, IReadOnlyCollection<string>? nameKeys, DateTime now, CancellationToken ct)
    {
        if (nameKeys is { Count: 0 }) return 0;
        var pending = await db.MessageParticipants.AsNoTracking().Where(p => p.PersonId == null && p.Via != null && p.Name != null)
            .Select(p => new { p.Id, p.Name, p.MailMessage.ActorAddress }).ToListAsync(ct);
        var resolved = 0;
        foreach (var group in pending.GroupBy(p => (Key: MailDirectoryRules.NameKey(p.Name), Address: p.ActorAddress?.Trim().ToLowerInvariant())))
        {
            if (group.Key.Key.Length == 0 || (nameKeys is not null && !nameKeys.Contains(group.Key.Key))) continue;
            var (personId, _) = await PersonBehindAsync(db, group.Key.Key, group.Key.Address, ct);
            if (personId is null) continue;
            var ids = group.Select(p => p.Id).ToList();
            resolved += await db.MessageParticipants.Where(p => ids.Contains(p.Id) && p.PersonId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PersonId, personId).SetProperty(p => p.UpdatedAt, now), ct);
        }
        return resolved;
    }

    /// <summary>
    /// Gives people with no company, whose company nobody chose, the company that now holds one of their
    /// address domains (the fill-blanks rule: a value a person saved is never replaced).
    /// </summary>
    public static async Task<int> FillCompanyForDomainsAsync(AppDbContext db, int companyId, IReadOnlyCollection<string> domains, DateTime now,
        string? actor, CancellationToken ct)
    {
        if (domains.Count == 0) return 0;
        var candidates = await db.PersonAddresses.AsNoTracking()
            .Where(a => a.Person.CompanyId == null && !a.Person.CompanySetByUser)
            .Select(a => new { a.PersonId, a.Domain }).ToListAsync(ct);
        var ids = candidates.Where(c => domains.Any(d => Covers(d, c.Domain))).Select(c => c.PersonId).Distinct().ToList();
        if (ids.Count == 0) return 0;
        var people = await db.People.Where(p => ids.Contains(p.Id) && p.CompanyId == null && !p.CompanySetByUser).ToListAsync(ct);
        foreach (var person in people)
        {
            person.CompanyId = companyId;
            person.UpdatedAt = now;
        }
        // A person's change to a company's domains: each person it fills is recorded in the history with it.
        await db.SaveChangesWithAuditAsync(actor, ct);
        return people.Count;
    }

    /// <summary>True when a company domain covers an address domain: the same domain or one of its subdomains.</summary>
    public static bool Covers(string companyDomain, string addressDomain) =>
        addressDomain.Equals(companyDomain, StringComparison.OrdinalIgnoreCase)
        || addressDomain.EndsWith("." + companyDomain, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Composable queries over the directory (KF-39), for views that filter mail by person or company,
/// such as the Communication view (KF-38): <c>db.MailMessages.Where(m => ids.Contains(m.Id))</c>.
/// </summary>
public static class MailDirectoryQueries
{
    /// <summary>Ids of the emails a person sent or received, including notices sent for them.</summary>
    public static IQueryable<int> MessageIdsForPerson(AppDbContext db, int personId)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.MessageParticipants.Where(p => p.PersonId == personId).Select(p => p.MailMessageId).Distinct();
    }

    /// <summary>Ids of the emails any of a company's people sent or received.</summary>
    public static IQueryable<int> MessageIdsForCompany(AppDbContext db, int companyId)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.MessageParticipants.Where(p => p.Person != null && p.Person.CompanyId == companyId).Select(p => p.MailMessageId).Distinct();
    }

    /// <summary>Ids of the people and companies tied to a project, whose new mail is suggested for it.</summary>
    public static async Task<(IReadOnlyList<int> PersonIds, IReadOnlyList<int> CompanyIds)> ProjectTiesAsync(AppDbContext db, int projectId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var ties = await db.ProjectTies.AsNoTracking().Where(t => t.ProjectId == projectId)
            .Select(t => new { t.PersonId, t.CompanyId }).ToListAsync(ct);
        return (ties.Select(t => t.PersonId).OfType<int>().ToList(), ties.Select(t => t.CompanyId).OfType<int>().ToList());
    }
}
