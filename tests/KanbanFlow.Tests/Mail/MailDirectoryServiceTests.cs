using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Mail;

/// <summary>KF-39: people and companies a person confirms, renames, merges, splits and ties to projects, and their timelines.</summary>
public sealed class MailDirectoryServiceTests
{
    private const string Me = "projects@example.com";
    private const string Actor = "Alex Rivera";

    private static async Task<int> PersonIdAsync(MailTestKit kit, string address)
    {
        await using var db = kit.Db.CreateDbContext();
        return await db.PersonAddresses.Where(a => a.Address == address).Select(a => a.PersonId).SingleAsync();
    }

    private static async Task<int> CompanyIdAsync(MailTestKit kit, string domain)
    {
        await using var db = kit.Db.CreateDbContext();
        return await db.Companies.Where(c => c.DomainKeys!.Contains("|" + domain + "|")).Select(c => c.Id).SingleAsync();
    }

    [Fact]
    public async Task People_CreateUpdateAndConfirm_AndBadInputIsRefused()
    {
        using var kit = new MailTestKit();
        var created = await kit.Directory.CreatePersonAsync(new PersonInput("  Avery   Stone ", "Registrar", Aliases: ["A. Stone", "avery stone"],
            Addresses: ["Avery.Stone@North-Ridge.edu"]), Actor);
        Assert.Equal("Avery Stone", created.Name);
        Assert.Equal("Registrar", created.Title);
        Assert.Equal("Confirmed", created.Status);
        Assert.Equal(["A. Stone"], created.Aliases);
        Assert.Equal("avery.stone@north-ridge.edu", Assert.Single(created.Addresses).Address);
        Assert.Equal("User", created.Addresses[0].Source);
        Assert.True(created.NameSetByUser && created.TitleSetByUser);
        // The company comes from the work domain, as a suggested company, and is not marked as chosen.
        Assert.Equal("North Ridge", created.Company!.Name);
        Assert.Equal("Suggested", created.Company.Status);
        Assert.False(created.CompanySetByUser);

        Assert.Contains("Merge the two people", (await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Directory.CreatePersonAsync(new PersonInput("Someone", Addresses: ["avery.stone@north-ridge.edu"]), Actor))).Message);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.CreatePersonAsync(new PersonInput(" "), Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.CreatePersonAsync(new PersonInput("Bot", Addresses: ["no-reply@example.org"]), Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.CreatePersonAsync(new PersonInput("Bad", Addresses: ["not an address"]), Actor));
        await Assert.ThrowsAsync<CompanyNotFoundException>(() => kit.Directory.CreatePersonAsync(new PersonInput("Lost", CompanyId: 999), Actor));
        await Assert.ThrowsAsync<PersonNotFoundException>(() => kit.Directory.GetPersonAsync(999));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.UpdatePersonAsync(created.Id, new PersonUpdate(Status: "Maybe"), Actor));

        var suggested = await kit.Directory.UpdatePersonAsync(created.Id, new PersonUpdate(Status: "Suggested"), Actor);
        Assert.Equal("Suggested", suggested.Status);
        var renamed = await kit.Directory.UpdatePersonAsync(created.Id, new PersonUpdate(Name: "A. Stone", Title: ""), Actor);
        Assert.Equal("Confirmed", renamed.Status);
        Assert.Empty(renamed.Aliases);
        Assert.Null(renamed.Title);

        await using var db = kit.Db.CreateDbContext();
        var audit = await db.ActivityEvents.Where(a => a.EntityType == nameof(Person)).OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["PersonCreated", "PersonUpdated", "PersonUpdated"], audit.Select(a => a.EventType));
        Assert.All(audit, a => Assert.Equal(Actor, a.Actor));
    }

    [Fact]
    public async Task CompaniesAPersonsOperationMakes_AndThePeopleACompanyFillsIn_AreInTheHistory()
    {
        using var kit = new MailTestKit();
        // Creating a person, and splitting off an address, at work domains no company holds makes their companies.
        var avery = await kit.Directory.CreatePersonAsync(new PersonInput("Avery Stone", Addresses: ["avery@north-ridge.edu", "avery@south-lake.edu"]), Actor);
        var split = await kit.Directory.SplitPersonAsync(avery.Id, new PersonSplit(["avery@south-lake.edu"], "Avery Lake"), Actor);
        Assert.Equal(("North Ridge", "South Lake"), (avery.Company!.Name, split.Created.Company!.Name));
        // A person with no company, at a domain a company is then made for, gets that company.
        int quinn;
        await using (var db = kit.Db.CreateDbContext())
        {
            var person = new Person { Name = "Quinn Hale", NameKey = "quinn hale", Status = DirectoryStatus.Suggested };
            person.Addresses.Add(new PersonAddress { Address = "quinn@east-bay.edu", Domain = "east-bay.edu", Source = PersonAddressSource.Mail });
            db.People.Add(person);
            await db.SaveChangesAsync();
            quinn = person.Id;
        }
        var eastBay = await kit.Directory.CreateCompanyAsync(new CompanyInput("East Bay", Domains: ["east-bay.edu"]), Actor);
        Assert.Equal(eastBay.Id, (await kit.Directory.GetPersonAsync(quinn)).Company!.Id);

        await using var check = kit.Db.CreateDbContext();
        var companies = await check.ActivityEvents.Where(a => a.EntityType == nameof(Company) && a.EventType == "CompanyCreated").ToListAsync();
        Assert.Equal(3, companies.Count);
        Assert.All(companies, a => Assert.Equal(Actor, a.Actor));
        var filled = Assert.Single(await check.ActivityEvents.Where(a => a.EntityType == nameof(Person) && a.EntityId == quinn).ToListAsync());
        Assert.Equal(("PersonUpdated", Actor), (filled.EventType, filled.Actor));
    }

    [Fact]
    public async Task People_ListSearchesFiltersAndPages()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var project = await kit.CreateProjectAsync();
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff", cc: "Sam Patel <sam.patel@example.edu>"));
        var outsider = await kit.Directory.CreatePersonAsync(new PersonInput("Quinn Hale", Addresses: ["quinn@example.net"]), Actor);

        var all = await kit.Directory.ListPeopleAsync(new PersonQuery());
        Assert.Equal(["Jordan Ellis", "Projects", "Quinn Hale", "Sam Patel"], all.Items.Select(p => p.Name));
        var first = await kit.Directory.ListPeopleAsync(new PersonQuery(Limit: 2));
        Assert.Equal(4, first.Total);
        var second = await kit.Directory.ListPeopleAsync(new PersonQuery(Limit: 2, Cursor: first.NextCursor));
        Assert.Equal(["Quinn Hale", "Sam Patel"], second.Items.Select(p => p.Name));
        Assert.Null(second.NextCursor);

        Assert.Equal("Sam Patel", Assert.Single((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "sam.patel@"))).Items).Name);
        Assert.Equal(["Quinn Hale"], (await kit.Directory.ListPeopleAsync(new PersonQuery(Status: "Confirmed"))).Items.Select(p => p.Name));
        var edu = await CompanyIdAsync(kit, "example.edu");
        Assert.Equal(2, (await kit.Directory.ListPeopleAsync(new PersonQuery(CompanyId: edu))).Total);

        // A project's people are the ones in its mail, plus the ones tied to it.
        Assert.Equal(3, (await kit.Directory.ListPeopleAsync(new PersonQuery(ProjectId: project))).Total);
        await kit.Directory.TieAsync(project, outsider.Id, null, Actor);
        var inProject = await kit.Directory.ListPeopleAsync(new PersonQuery(ProjectId: project));
        Assert.Equal(4, inProject.Total);
        Assert.Equal(0, inProject.Items.Single(p => p.Name == "Quinn Hale").MessageCount);
        Assert.Equal(1, inProject.Items.Single(p => p.Name == "Jordan Ellis").MessageCount);

        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.ListPeopleAsync(new PersonQuery(Cursor: "bad")));
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => kit.Directory.ListPeopleAsync(new PersonQuery(ProjectId: project + 9)));
    }

    [Fact]
    public async Task People_MergeMovesAddressesEmailsAndTies_AndAnotherSyncKeepsTheMerge()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var project = await kit.CreateProjectAsync();
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        await kit.ImportAsync(account, SampleMail.Build("Jordan <jordan.e@gmail.com>", Me, "From my phone", date: SampleMail.BaseDate.AddHours(1)));
        var work = await PersonIdAsync(kit, "jordan.ellis@example.edu");
        var personal = await PersonIdAsync(kit, "jordan.e@gmail.com");
        await kit.Directory.TieAsync(project, personal, null, Actor);

        var merged = await kit.Directory.MergePeopleAsync(work, [personal], Actor);
        Assert.Equal("Jordan Ellis", merged.Name);
        Assert.Equal("Confirmed", merged.Status);
        Assert.Equal(["jordan.e@gmail.com", "jordan.ellis@example.edu"], merged.Addresses.Select(a => a.Address));
        // The moved address is now the person's by a merge; Jordan's own address still comes from the mail.
        Assert.Equal(["User", "Mail"], merged.Addresses.Select(a => a.Source));
        Assert.True(merged.Addresses.Single(a => a.Address == "jordan.e@gmail.com").IsFreeMail);
        Assert.Equal(["Jordan"], merged.Aliases);
        Assert.Equal(2, merged.MessageCount);
        Assert.Equal(project, Assert.Single(merged.Projects).ProjectId);
        await Assert.ThrowsAsync<PersonNotFoundException>(() => kit.Directory.GetPersonAsync(personal));

        // Syncing again, and new mail from either address, keep the merge.
        await kit.ImportAsync(account, SampleMail.Build("Jordan <jordan.e@gmail.com>", Me, "Again", date: SampleMail.BaseDate.AddHours(2)));
        var rerun = await kit.Matcher.MatchStoredMailAsync();
        Assert.Equal(0, rerun.ParticipantsAdded + rerun.PeopleCreated + rerun.CompaniesCreated + rerun.PeopleUpdated);
        var after = await kit.Directory.GetPersonAsync(work);
        Assert.Equal(3, after.MessageCount);
        Assert.Equal(2, after.Addresses.Count);
        await using (var db = kit.Db.CreateDbContext())
        {
            Assert.Equal(2, await db.People.CountAsync());
            var audit = await db.ActivityEvents.Where(a => a.Actor == Actor).Select(a => a.EventType).ToListAsync();
            Assert.Contains("PersonDeleted", audit);
            Assert.Contains("PersonAddressUpdated", audit);
            Assert.Contains("ProjectTieUpdated", audit);
        }

        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.MergePeopleAsync(work, [work], Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.MergePeopleAsync(work, [], Actor));
        await Assert.ThrowsAsync<PersonNotFoundException>(() => kit.Directory.MergePeopleAsync(work, [personal], Actor));
    }

    [Fact]
    public async Task People_SplitTakesTheCalendarNoticesTheMovedAddressOrganized()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Office <office@example.edu>", Me, "Hours"));
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "Hello", date: SampleMail.BaseDate.AddHours(1)));
        var office = await PersonIdAsync(kit, "office@example.edu");
        await kit.Directory.MergePeopleAsync(office, [await PersonIdAsync(kit, "pat.lee@example.edu")], Actor);
        var invite = await kit.ImportAsync(account, SampleMail.Build("Google Calendar <calendar-notification@google.com>", Me,
            "Notification: Kickoff @ Thu Dec 17", "Reminder.", date: SampleMail.BaseDate.AddHours(2), calendar: SampleMail.Calendar()));
        var before = Assert.Single(await kit.Directory.ListParticipantsAsync([invite.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal(office, before.Person!.Id);

        var split = await kit.Directory.SplitPersonAsync(office, new PersonSplit(["pat.lee@example.edu"]), Actor);

        var after = Assert.Single(await kit.Directory.ListParticipantsAsync([invite.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal(split.Created.Id, after.Person!.Id);
        Assert.Equal(2, split.Created.MessageCount);
    }

    [Fact]
    public async Task People_AMergedPersonWithManyAliases_CanStillBeRenamed()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Patricia Lee <pat@example.org>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var work = await PersonIdAsync(kit, "pat.lee@example.edu");
        var other = await PersonIdAsync(kit, "pat@example.org");
        await kit.Directory.UpdatePersonAsync(work, new PersonUpdate(Aliases: Enumerable.Range(1, 30).Select(i => $"Work name {i}").ToList()), Actor);
        await kit.Directory.UpdatePersonAsync(other, new PersonUpdate(Aliases: Enumerable.Range(1, 30).Select(i => $"Other name {i}").ToList()), Actor);
        var merged = await kit.Directory.MergePeopleAsync(work, [other], Actor);
        Assert.True(merged.Aliases.Count > MailDirectoryRules.MaxListEntries);

        var renamed = await kit.Directory.UpdatePersonAsync(work, new PersonUpdate(Name: "Pat Lee-Morgan"), Actor);

        Assert.Equal("Pat Lee-Morgan", renamed.Name);
        Assert.Equal(merged.Aliases.Count, renamed.Aliases.Count);
    }

    [Fact]
    public async Task People_AMergeKeepsATitleThePersonCleared()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat@example.org>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var work = await PersonIdAsync(kit, "pat.lee@example.edu");
        var other = await PersonIdAsync(kit, "pat@example.org");
        await kit.Directory.UpdatePersonAsync(other, new PersonUpdate(Title: "Registrar"), Actor);
        await kit.Directory.UpdatePersonAsync(work, new PersonUpdate(Title: "Dean"), Actor);
        await kit.Directory.UpdatePersonAsync(work, new PersonUpdate(Title: ""), Actor); // cleared by a person

        var merged = await kit.Directory.MergePeopleAsync(work, [other], Actor);

        Assert.Null(merged.Title);
    }

    [Fact]
    public async Task Companies_SplittingOffAMergedCompanyAgain_TakesItsNameFromTheOriginalsAliases()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example-university.edu>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var companies = (await kit.Directory.ListCompaniesAsync(new CompanyQuery())).Items;
        var target = companies.Single(c => c.Domains.Contains("example.edu")).Id;
        var source = companies.Single(c => c.Domains.Contains("example-university.edu"));
        var merged = await kit.Directory.MergeCompaniesAsync(target, [source.Id], Actor);
        Assert.Contains(source.Name, merged.Aliases);

        var split = await kit.Directory.SplitCompanyAsync(target, new CompanySplit(["example-university.edu"], source.Name), Actor);

        Assert.Equal(source.Name, split.Created.Name);
        Assert.DoesNotContain(source.Name, split.Original.Aliases);
        var named = (await kit.Directory.ListCompaniesAsync(new CompanyQuery(Search: source.Name))).Items;
        Assert.DoesNotContain(named, c => c.Id == target && c.Name != source.Name && c.Aliases.Contains(source.Name));
    }

    [Fact]
    public async Task Companies_AMergeRecordsThePeopleItMoves()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example-university.edu>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var companies = (await kit.Directory.ListCompaniesAsync(new CompanyQuery())).Items;
        var target = companies.Single(c => c.Domains.Contains("example.edu")).Id;
        var source = companies.Single(c => c.Domains.Contains("example-university.edu")).Id;
        var sam = await PersonIdAsync(kit, "sam.patel@example-university.edu");

        await kit.Directory.MergeCompaniesAsync(target, [source], Actor);

        Assert.Equal(target, (await kit.Directory.GetPersonAsync(sam)).Company!.Id);
        await using var db = kit.Db.CreateDbContext();
        var moved = await db.ActivityEvents.AsNoTracking().Where(e => e.EventType == "PersonUpdated" && e.EntityId == sam).ToListAsync();
        Assert.Contains(moved, e => e.Actor == Actor && e.AfterJson!.Contains($"\"companyId\":{target}"));
    }

    [Fact]
    public async Task People_SplitTakesTheCalendarNoticesOfAMovedAddress_StoredWithTheOrganizerOnlyAsText()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Office <office@example.edu>", Me, "Hours"));
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "Hello", date: SampleMail.BaseDate.AddHours(1)));
        var invite = await kit.ImportAsync(account, SampleMail.Build("Google Calendar <calendar-notification@google.com>", Me,
            "Notification: Kickoff @ Thu Dec 17", "Reminder.", date: SampleMail.BaseDate.AddHours(2), calendar: SampleMail.Calendar()));
        await using (var db = kit.Db.CreateDbContext())
        {
            // A notice stored before KF-39 names its organizer only as text: the address, with no organizerAddress field.
            await db.MailMessages.Where(m => m.Id == invite.MessageId)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.KindDetailsJson, "{\"title\":\"Kickoff\",\"organizer\":\"pat.lee@example.edu\"}"));
        }
        var office = await PersonIdAsync(kit, "office@example.edu");
        await kit.Directory.MergePeopleAsync(office, [await PersonIdAsync(kit, "pat.lee@example.edu")], Actor);

        var split = await kit.Directory.SplitPersonAsync(office, new PersonSplit(["pat.lee@example.edu"]), Actor);

        await using var check = kit.Db.CreateDbContext();
        var from = await check.MessageParticipants.SingleAsync(p => p.MailMessageId == invite.MessageId && p.Role == MailParticipantRole.From);
        Assert.Equal(split.Created.Id, from.PersonId);
    }

    [Fact]
    public async Task People_SplitMovesAddressesAndTheirEmails_AndAnotherSyncKeepsTheSplit()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Office <office@example.edu>", Me, "Hours"));
        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "Hello", date: SampleMail.BaseDate.AddHours(1)));
        var office = await PersonIdAsync(kit, "office@example.edu");
        await kit.Directory.MergePeopleAsync(office, [await PersonIdAsync(kit, "pat.lee@example.edu")], Actor);

        var split = await kit.Directory.SplitPersonAsync(office, new PersonSplit(["pat.lee@example.edu"]), Actor);
        Assert.Equal("Pat Lee", split.Created.Name);
        Assert.Equal("Confirmed", split.Created.Status);
        Assert.Equal("pat.lee@example.edu", Assert.Single(split.Created.Addresses).Address);
        Assert.Equal(1, split.Created.MessageCount);
        Assert.Equal("Example", split.Created.Company!.Name);
        Assert.Equal("office@example.edu", Assert.Single(split.Original.Addresses).Address);
        Assert.Equal(1, split.Original.MessageCount);
        Assert.Empty(split.Original.Aliases);

        await kit.ImportAsync(account, SampleMail.Build("Pat Lee <pat.lee@example.edu>", Me, "Follow-up", date: SampleMail.BaseDate.AddHours(2)));
        await kit.Matcher.MatchStoredMailAsync();
        Assert.Equal(2, (await kit.Directory.GetPersonAsync(split.Created.Id)).MessageCount);
        Assert.Equal(1, (await kit.Directory.GetPersonAsync(office)).MessageCount);

        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.SplitPersonAsync(office, new PersonSplit(["pat.lee@example.edu"]), Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.SplitPersonAsync(office, new PersonSplit([]), Actor));
    }

    [Fact]
    public async Task Timeline_ShowsAPersonsEmailsAcrossAccountsAndProjects_NewestFirst()
    {
        using var kit = new MailTestKit();
        var first = await kit.CreateAccountAsync(Me);
        var second = await kit.CreateAccountAsync("team@example.org");
        var alpha = await kit.CreateProjectAsync("Alpha");
        var beta = await kit.CreateProjectAsync("Beta");
        await kit.AddBindingAsync(alpha, first, allMail: true);
        await kit.AddBindingAsync(beta, second, allMail: true);
        var a = await kit.ImportAsync(first, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Alpha scope", messageId: "a@example.edu"));
        var b = await kit.ImportAsync(second, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", "team@example.org", "Beta scope",
            messageId: "b@example.edu", date: SampleMail.BaseDate.AddHours(1)));
        // One email both accounts hold, so it belongs to both projects.
        var both = SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Both", cc: "team@example.org", messageId: "c@example.edu",
            date: SampleMail.BaseDate.AddHours(2));
        var c = await kit.ImportAsync(first, both);
        await kit.ImportAsync(second, both);
        await kit.ImportAsync(first, SampleMail.Build("Sam Patel <sam.patel@example.edu>", Me, "Not Jordan", date: SampleMail.BaseDate.AddHours(3)));
        var jordan = await PersonIdAsync(kit, "jordan.ellis@example.edu");

        var timeline = await kit.Directory.GetPersonTimelineAsync(jordan, new TimelineQuery());
        Assert.Equal(3, timeline.Total);
        Assert.Equal([c.MessageId, b.MessageId, a.MessageId], timeline.Items.Select(i => i.Message.Id));
        Assert.Equal([alpha, beta], timeline.Items[0].ProjectIds);
        Assert.Equal([beta], timeline.Items[1].ProjectIds);
        Assert.Equal([alpha], timeline.Items[2].ProjectIds);
        Assert.Equal(["Alpha", "Beta"], timeline.Projects.Select(p => p.Name));
        Assert.Equal([Me, "team@example.org"], timeline.Accounts.Select(x => x.Name));
        Assert.Equal([first, second], timeline.Items[0].Message.AccountIds);

        var page = await kit.Directory.GetPersonTimelineAsync(jordan, new TimelineQuery(Limit: 2));
        Assert.NotNull(page.NextCursor);
        var rest = await kit.Directory.GetPersonTimelineAsync(jordan, new TimelineQuery(Limit: 2, Cursor: page.NextCursor));
        Assert.Equal([a.MessageId], rest.Items.Select(i => i.Message.Id));
        Assert.Equal([b.MessageId, c.MessageId], (await kit.Directory.GetPersonTimelineAsync(jordan, new TimelineQuery(ProjectId: beta)))
            .Items.Select(i => i.Message.Id).Order());
        Assert.Equal(2, (await kit.Directory.GetPersonTimelineAsync(jordan, new TimelineQuery(AccountId: first))).Total);

        var detail = await kit.Directory.GetPersonAsync(jordan);
        Assert.Equal(3, detail.MessageCount);
        Assert.Equal([(alpha, 2), (beta, 2)], detail.Projects.Select(p => (p.ProjectId, p.MessageCount)).OrderBy(p => p.ProjectId));

        // The company's timeline holds the mail of all its people.
        var company = await kit.Directory.GetCompanyTimelineAsync(await CompanyIdAsync(kit, "example.edu"), new TimelineQuery());
        Assert.Equal(4, company.Total);
        Assert.Equal("Sam Patel", company.Items[0].Involved.Single().Name);
        await Assert.ThrowsAsync<PersonNotFoundException>(() => kit.Directory.GetPersonTimelineAsync(999, new TimelineQuery()));
    }

    [Fact]
    public async Task Companies_AUserSavedNameStaysAndANewCompanysDomainIsUsedBySync()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        var edu = await CompanyIdAsync(kit, "example.edu");
        var renamed = await kit.Directory.UpdateCompanyAsync(edu, new CompanyUpdate(Name: "Example University", Aliases: ["EU"]), Actor);
        Assert.Equal("Confirmed", renamed.Status);
        Assert.True(renamed.NameSetByUser);

        await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example.edu>", Me, "Hello", date: SampleMail.BaseDate.AddHours(1)));
        await kit.Matcher.MatchStoredMailAsync();
        var after = await kit.Directory.GetCompanyAsync(edu);
        Assert.Equal("Example University", after.Name);
        Assert.Equal(["EU"], after.Aliases);
        Assert.Equal(["Jordan Ellis", "Sam Patel"], after.People.Select(p => p.Name));

        // A company a person adds owns its domain: later mail from it joins that company instead of a new one.
        var college = await kit.Directory.CreateCompanyAsync(new CompanyInput("North Ridge College", Domains: ["northridge.edu"]), Actor);
        await kit.ImportAsync(account, SampleMail.Build("Lee Park <lee@mail.northridge.edu>", Me, "Visit", date: SampleMail.BaseDate.AddHours(2)));
        Assert.Equal(college.Id, (await kit.Directory.GetPersonAsync(await PersonIdAsync(kit, "lee@mail.northridge.edu"))).Company!.Id);

        Assert.Contains("already belongs to Example University", (await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Directory.CreateCompanyAsync(new CompanyInput("Copy", Domains: ["example.edu"]), Actor))).Message);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.UpdateCompanyAsync(college.Id, new CompanyUpdate(Domains: ["gmail.com"]), Actor));
        await Assert.ThrowsAsync<CompanyNotFoundException>(() => kit.Directory.GetCompanyAsync(999));

        var list = await kit.Directory.ListCompaniesAsync(new CompanyQuery(Search: "northridge"));
        Assert.Equal("North Ridge College", Assert.Single(list.Items).Name);
        Assert.Equal(1, list.Items[0].PeopleCount);
    }

    [Fact]
    public async Task Companies_MergeKeepsTheMergedNameAsAnAliasAndSplitMovesTheirPeople()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var project = await kit.CreateProjectAsync();
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        await kit.ImportAsync(account, SampleMail.Build("Robin Gray <robin@example.org>", Me, "Grant", date: SampleMail.BaseDate.AddHours(1)));
        await kit.ImportAsync(account, SampleMail.Build("Casey Moss <casey@example.org>", Me, "Grant 2", date: SampleMail.BaseDate.AddHours(2)));
        var edu = await CompanyIdAsync(kit, "example.edu");
        var org = await CompanyIdAsync(kit, "example.org");
        Assert.Equal("example.org", (await kit.Directory.GetCompanyAsync(org)).Name);
        await kit.Directory.TieAsync(project, null, org, Actor);
        // Casey's company was chosen by a person, so a split leaves it alone.
        var casey = await PersonIdAsync(kit, "casey@example.org");
        await kit.Directory.UpdatePersonAsync(casey, new PersonUpdate(CompanyId: org), Actor);

        var merged = await kit.Directory.MergeCompaniesAsync(edu, [org], Actor);
        Assert.Equal(["example.edu", "example.org"], merged.Domains);
        Assert.Equal(["example.org"], merged.Aliases);
        Assert.Equal(3, merged.PeopleCount);
        Assert.Equal(project, Assert.Single(merged.Projects).ProjectId);
        await Assert.ThrowsAsync<CompanyNotFoundException>(() => kit.Directory.GetCompanyAsync(org));
        await kit.ImportAsync(account, SampleMail.Build("Robin Gray <robin@example.org>", Me, "Grant 3", date: SampleMail.BaseDate.AddHours(3)));
        Assert.Equal(edu, (await kit.Directory.GetPersonAsync(await PersonIdAsync(kit, "robin@example.org"))).Company!.Id);

        var split = await kit.Directory.SplitCompanyAsync(edu, new CompanySplit(["example.org"], "Example Foundation"), Actor);
        Assert.Equal("Example Foundation", split.Created.Name);
        Assert.Equal(["example.org"], split.Created.Domains);
        Assert.Equal(["Robin Gray"], split.Created.People.Select(p => p.Name));
        Assert.Equal(["Casey Moss", "Jordan Ellis"], split.Original.People.Select(p => p.Name));
        Assert.Equal(["example.edu"], split.Original.Domains);

        await kit.ImportAsync(account, SampleMail.Build("Drew Fox <drew@example.org>", Me, "Hello", date: SampleMail.BaseDate.AddHours(4)));
        Assert.Equal(split.Created.Id, (await kit.Directory.GetPersonAsync(await PersonIdAsync(kit, "drew@example.org"))).Company!.Id);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.SplitCompanyAsync(edu, new CompanySplit(["example.net"]), Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.MergeCompaniesAsync(edu, [edu], Actor));
    }

    [Fact]
    public async Task SplittingOffAParentDomain_LeavesThePeopleOfASubdomainTheCompanyKeeps()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var department = (await kit.Directory.CreateCompanyAsync(new CompanyInput("Example Lab", Domains: ["dept.example.edu"]), Actor)).Id;
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@dept.example.edu>", Me, "Lab", date: SampleMail.BaseDate.AddHours(1)));
        var edu = await CompanyIdAsync(kit, "example.edu");
        var merged = await kit.Directory.MergeCompaniesAsync(edu, [department], Actor);
        Assert.Equal(["dept.example.edu", "example.edu"], merged.Domains.Order());

        // Split off the parent domain and keep the department's.
        var split = await kit.Directory.SplitCompanyAsync(edu, new CompanySplit(["example.edu"], "Example University"), Actor);

        Assert.Equal(["Jordan Ellis"], split.Created.People.Select(p => p.Name));
        Assert.Equal(["Sam Patel"], split.Original.People.Select(p => p.Name));
        Assert.Equal(["dept.example.edu"], split.Original.Domains);
        // New department mail joins the same company as the department's people already there.
        await kit.ImportAsync(account, SampleMail.Build("Riley Chen <riley.chen@dept.example.edu>", Me, "Lab 2", date: SampleMail.BaseDate.AddHours(2)));
        Assert.Equal(edu, (await kit.Directory.GetPersonAsync(await PersonIdAsync(kit, "riley.chen@dept.example.edu"))).Company!.Id);
    }

    [Fact]
    public async Task DeletingAProject_RecordsTheRemovalOfItsTies()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var person = await kit.Directory.CreatePersonAsync(new PersonInput("Jordan Ellis"), Actor);
        var company = await kit.Directory.CreateCompanyAsync(new CompanyInput("Example University"), Actor);
        await kit.Directory.TieAsync(project, person.Id, null, Actor);
        await kit.Directory.TieAsync(project, null, company.Id, Actor);

        await new TaskService(kit.Db).DeleteProjectAsync(project, "test-deleter");

        await using var db = kit.Db.CreateDbContext();
        Assert.False(await db.ProjectTies.AnyAsync());
        var removed = await db.ActivityEvents.Where(a => a.EventType == "ProjectTieDeleted").ToListAsync();
        Assert.Equal(2, removed.Count);
        Assert.All(removed, a => Assert.Equal("test-deleter", a.Actor));
        Assert.True(await db.People.AnyAsync(p => p.Id == person.Id)); // the person and company stay in the directory
    }

    [Fact]
    public async Task Ties_AreAuditedOnTheProjectAndValidated()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var person = await kit.Directory.CreatePersonAsync(new PersonInput("Jordan Ellis"), Actor);
        var company = await kit.Directory.CreateCompanyAsync(new CompanyInput("Example University"), Actor);

        var personTie = await kit.Directory.TieAsync(project, person.Id, null, Actor);
        var companyTie = await kit.Directory.TieAsync(project, null, company.Id, Actor);
        Assert.Equal("Person", personTie.Kind);
        Assert.Equal("Company", companyTie.Kind);
        Assert.Equal("Example University", companyTie.Company!.Name);
        Assert.Contains("already tied", (await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.TieAsync(project, person.Id, null, Actor))).Message);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.TieAsync(project, person.Id, company.Id, Actor));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.TieAsync(project, null, null, Actor));
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => kit.Directory.TieAsync(project + 9, person.Id, null, Actor));
        await Assert.ThrowsAsync<PersonNotFoundException>(() => kit.Directory.TieAsync(project, 999, null, Actor));

        var directory = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Equal(2, directory.Ties.Count);
        Assert.True(directory.People.Single().Tied);

        await kit.Directory.UntieAsync(project, personTie.Id, Actor);
        await Assert.ThrowsAsync<ProjectTieNotFoundException>(() => kit.Directory.UntieAsync(project, personTie.Id, Actor));
        await using var db = kit.Db.CreateDbContext();
        var audit = await db.ActivityEvents.Where(a => a.EntityType == nameof(ProjectTie)).OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["ProjectTieCreated", "ProjectTieCreated", "ProjectTieDeleted"], audit.Select(a => a.EventType));
        Assert.All(audit, a => Assert.Equal(project, a.ProjectId));
    }

    [Fact]
    public async Task ProjectCompany_MatchesOneCompanyByNameOrAliasWithoutChangingTheProject()
    {
        using var kit = new MailTestKit();
        int project;
        await using (var db = kit.Db.CreateDbContext())
        {
            var entity = new Project { Name = "Portal", Company = "  example   university " };
            db.Projects.Add(entity);
            await db.SaveChangesAsync();
            project = entity.Id;
        }
        var none = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Equal("NotFound", none.Company.State);
        Assert.Equal("example university", Assert.Single((await kit.Directory.GetSuggestionsAsync()).ProjectCompanies).Name);

        var example = await kit.Directory.CreateCompanyAsync(new CompanyInput("Example", Aliases: ["Example University"]), Actor);
        var matched = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Equal("Matched", matched.Company.State);
        Assert.Equal(example.Id, matched.Company.Company!.Id);
        Assert.True(Assert.Single((await kit.Directory.GetCompanyAsync(example.Id)).Projects).NamedByProject);
        Assert.Empty((await kit.Directory.GetSuggestionsAsync()).ProjectCompanies);

        await kit.Directory.CreateCompanyAsync(new CompanyInput("Example University"), Actor);
        var ambiguous = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Equal("Ambiguous", ambiguous.Company.State);
        Assert.Null(ambiguous.Company.Company);
        Assert.Equal(2, ambiguous.Company.Candidates.Count);
        Assert.Empty((await kit.Directory.GetCompanyAsync(example.Id)).Projects);

        await using var check = kit.Db.CreateDbContext();
        Assert.Equal("  example   university ", (await check.Projects.SingleAsync()).Company);
    }

    [Fact]
    public async Task ProjectDirectory_ListsThePeopleAndCompaniesInTheProjectsMail()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var project = await kit.CreateProjectAsync();
        await kit.AddBindingAsync(project, account, participants: "@example.edu");
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        await kit.ImportAsync(account, SampleMail.Build("Riley Chen <riley.chen@gmail.com>", Me, "Outside the filter", date: SampleMail.BaseDate.AddHours(2)));

        var directory = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Equal(2, directory.PeopleTotal);
        Assert.Equal(("Jordan Ellis", 2), (directory.People[0].Name, directory.People[0].MessageCount));
        Assert.DoesNotContain(directory.People, p => p.Name == "Riley Chen");
        Assert.Equal(2, directory.CompaniesTotal);
        Assert.Equal("None", directory.Company.State);
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => kit.Directory.GetProjectDirectoryAsync(project + 9));
    }

    [Fact]
    public async Task Participants_ListEachEmailsPeopleAndCompanies()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var one = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "One", cc: "riley.chen@gmail.com"));
        var two = await kit.ImportAsync(account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Two", date: SampleMail.BaseDate.AddHours(1)));

        var views = await kit.Directory.ListParticipantsAsync([two.MessageId, one.MessageId]);
        Assert.Equal([two.MessageId, one.MessageId], views.Select(v => v.MessageId));
        var first = views[1].Participants;
        Assert.Equal(["From", "To", "Cc"], first.Select(p => p.Role));
        Assert.Equal("Jordan Ellis", first[0].Person!.Name);
        Assert.Equal("Example", first[0].Person!.Company!.Name);
        Assert.Null(first[2].Person!.Company);
        Assert.All(first, p => Assert.Equal("Person", p.Match));

        await Assert.ThrowsAsync<MailMessageNotFoundException>(() => kit.Directory.ListParticipantsAsync([one.MessageId, 999]));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.ListParticipantsAsync([]));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.ListParticipantsAsync(Enumerable.Range(1, 201).ToList()));

        // KF-38 filters mail by person or company with these subqueries.
        await using var db = kit.Db.CreateDbContext();
        var jordan = await PersonIdAsync(kit, "jordan.ellis@example.edu");
        var ids = MailDirectoryQueries.MessageIdsForPerson(db, jordan);
        Assert.Equal(2, await db.MailMessages.CountAsync(m => ids.Contains(m.Id)));
        var companyIds = MailDirectoryQueries.MessageIdsForCompany(db, await CompanyIdAsync(kit, "example.edu"));
        Assert.Equal(2, await db.MailMessages.CountAsync(m => companyIds.Contains(m.Id)));
    }
}
