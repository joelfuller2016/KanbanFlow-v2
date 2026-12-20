using System.Text;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Mail;

/// <summary>KF-39: each email is matched to people and companies as it is stored, and again by the backfill.</summary>
public sealed class MailDirectoryMatchingTests
{
    private const string Me = "projects@example.com";

    [Fact]
    public async Task Import_AssignsEverySenderAndRecipientToAPersonAndWorkDomainsToCompanies()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var kickoff = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff", cc: "sam.patel@example.edu"));
        await kit.ImportAsync(account, SampleMail.Build("Riley Chen <riley.chen@gmail.com>", Me, "From my own mail", date: SampleMail.BaseDate.AddHours(1)));

        await using var db = kit.Db.CreateDbContext();
        var people = await db.People.Include(p => p.Addresses).Include(p => p.Company).ToListAsync();
        var jordan = people.Single(p => p.Addresses.Any(a => a.Address == "jordan.ellis@example.edu"));
        Assert.Equal("Jordan Ellis", jordan.Name);
        Assert.Equal(DirectoryStatus.Suggested, jordan.Status);
        Assert.False(jordan.NameMadeFromAddress);
        var sam = people.Single(p => p.Addresses.Any(a => a.Address == "sam.patel@example.edu"));
        Assert.Equal("Sam Patel", sam.Name);
        Assert.True(sam.NameMadeFromAddress);
        var me = people.Single(p => p.Addresses.Any(a => a.Address == Me));
        var riley = people.Single(p => p.Addresses.Any(a => a.Address == "riley.chen@gmail.com"));
        Assert.Equal(4, people.Count);

        // example.edu is a company, and the people on it belong to it.
        var edu = await db.Companies.SingleAsync(c => c.DomainKeys!.Contains("|example.edu|"));
        Assert.Equal("Example", edu.Name);
        Assert.Equal(DirectoryStatus.Suggested, edu.Status);
        Assert.Equal(edu.Id, jordan.CompanyId);
        Assert.Equal(edu.Id, sam.CompanyId);
        // The owner's work domain is a company too; its derived name was taken, so the domain names it.
        Assert.Equal("example.com", me.Company!.Name);
        // A free-mail sender is a person with no company, and free mail never becomes a company.
        Assert.Null(riley.CompanyId);
        Assert.False(await db.Companies.AnyAsync(c => c.DomainKeys!.Contains("gmail.com")));
        Assert.Equal(2, await db.Companies.CountAsync());

        var participants = await db.MessageParticipants.Where(p => p.MailMessageId == kickoff.MessageId).OrderBy(p => p.Role).ToListAsync();
        Assert.Equal([MailParticipantRole.From, MailParticipantRole.To, MailParticipantRole.Cc], participants.Select(p => p.Role));
        Assert.Equal([jordan.Id, me.Id, sam.Id], participants.Select(p => p.PersonId!.Value));
        Assert.All(participants, p => Assert.False(p.IsAutomated));
    }

    [Fact]
    public async Task Import_ASubdomainBelongsToItsOrganizationsCompany()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me, provider: MailProvider.ImportOnly);
        await kit.ImportAsync(account, SampleMail.Build("Avery Stone <avery@cs.example.edu>", Me, "Lab access"));
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff", date: SampleMail.BaseDate.AddHours(1)));
        await kit.ImportAsync(account, SampleMail.Build("Lee Park <lee@example.co.uk>", Me, "Hello", date: SampleMail.BaseDate.AddHours(2)));

        await using var db = kit.Db.CreateDbContext();
        var edu = await db.Companies.SingleAsync(c => c.Domains == "example.edu");
        var people = await db.People.Include(p => p.Addresses).ToListAsync();
        Assert.Equal(edu.Id, people.Single(p => p.Name == "Avery Stone").CompanyId);
        Assert.Equal(edu.Id, people.Single(p => p.Name == "Jordan Ellis").CompanyId);
        var leeCompany = people.Single(p => p.Name == "Lee Park").CompanyId;
        Assert.Equal("example.co.uk", (await db.Companies.SingleAsync(c => c.Id == leeCompany)).Domains);
    }

    [Fact]
    public async Task Import_ANoReplySenderIsAutomatedWithNobodyBehindIt()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var notice = await kit.ImportAsync(account, SampleMail.Build("Account Team <no-reply@example.org>", Me, "Your account is ready"));

        await using var db = kit.Db.CreateDbContext();
        var from = await db.MessageParticipants.SingleAsync(p => p.MailMessageId == notice.MessageId && p.Role == MailParticipantRole.From);
        Assert.True(from.IsAutomated);
        Assert.Null(from.PersonId);
        Assert.False(await db.PersonAddresses.AnyAsync(a => a.Address == "no-reply@example.org"));
        Assert.False(await db.Companies.AnyAsync(c => c.Domains == "example.org"));

        var view = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId]));
        Assert.Equal("Automated", view.Participants.Single(p => p.Role == "From").Match);
    }

    [Fact]
    public async Task Import_AShareNoticeShowsThePersonWhoSharedTheFileNotTheNotificationAddress()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Hello there"));
        var share = await kit.ImportAsync(account, SampleMail.Build("\"Morgan Diaz (via Google Sheets)\" <drive-shares-dm-noreply@google.com>", Me,
            "Spreadsheet shared with you: \"Ticket tracker\"", "Morgan Diaz shared a spreadsheet.\nOpen https://docs.google.com/spreadsheets/d/abc123/edit",
            date: SampleMail.BaseDate.AddHours(1)));

        await using var db = kit.Db.CreateDbContext();
        var morgan = await db.People.SingleAsync(p => p.Addresses.Any(a => a.Address == "m.diaz@example.edu"));
        var from = await db.MessageParticipants.SingleAsync(p => p.MailMessageId == share.MessageId && p.Role == MailParticipantRole.From);
        Assert.Equal("drive-shares-dm-noreply@google.com", from.Address);
        Assert.True(from.IsAutomated);
        Assert.Equal("Morgan Diaz", from.Name);
        Assert.Equal("Google Sheets", from.Via);
        Assert.Equal(morgan.Id, from.PersonId);
        // The notification address is nobody's address, and google.com did not become a company.
        Assert.False(await db.PersonAddresses.AnyAsync(a => a.Address.Contains("google.com")));
        Assert.False(await db.Companies.AnyAsync(c => c.DomainKeys!.Contains("google.com")));

        var timeline = await kit.Directory.GetPersonTimelineAsync(morgan.Id, new TimelineQuery());
        Assert.Equal(2, timeline.Total);
        Assert.Equal(share.MessageId, timeline.Items[0].Message.Id);
        Assert.Equal(["From"], timeline.Items[0].Involved.Single().Roles);
    }

    [Fact]
    public async Task Import_ANoticeThatArrivesBeforeThePersonsOwnMailIsSuggestedNewUntilTheyWrite()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var share = await kit.ImportAsync(account, SampleMail.Build("\"Morgan Diaz (via Google Docs)\" <comments-noreply@docs.google.com>", Me,
            "Comment on Plan", "Morgan Diaz commented."));

        var before = Assert.Single(await kit.Directory.ListParticipantsAsync([share.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal("SuggestedNew", before.Match);
        Assert.Null(before.Person);
        var suggestions = await kit.Directory.GetSuggestionsAsync();
        var waiting = Assert.Single(suggestions.Notices);
        Assert.Equal("Morgan Diaz", waiting.Name);
        Assert.Empty(waiting.Candidates);

        await kit.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Hello there", date: SampleMail.BaseDate.AddHours(1)));

        var after = Assert.Single(await kit.Directory.ListParticipantsAsync([share.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal("Person", after.Match);
        Assert.Equal("Morgan Diaz", after.Person!.Name);
        Assert.Empty((await kit.Directory.GetSuggestionsAsync()).Notices);
    }

    [Fact]
    public async Task ABccRecipientOfSentMail_IsAParticipant_AndTheirMailIsOnTheirTimeline()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var raw = Encoding.UTF8.GetString(SampleMail.Build(Me, "jordan.ellis@example.edu", "Budget", "The budget is attached."));
        var sent = await kit.ImportAsync(account, Encoding.UTF8.GetBytes("Bcc: Sam Patel <sam.patel@example.edu>\r\n" + raw));

        var participants = Assert.Single(await kit.Directory.ListParticipantsAsync([sent.MessageId])).Participants;

        var bcc = Assert.Single(participants, p => p.Role == "Bcc");
        Assert.Equal("sam.patel@example.edu", bcc.Address);
        var sam = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "sam.patel"))).Items.Single();
        Assert.Equal(1, (await kit.Directory.GetPersonAsync(sam.Id)).MessageCount);

        // The stored-mail pass adds it to mail matched before too, once.
        await kit.Matcher.MatchStoredMailAsync();
        Assert.Single((await kit.Directory.ListParticipantsAsync([sent.MessageId]))[0].Participants, p => p.Role == "Bcc");
    }

    [Fact]
    public async Task Import_ACalendarNoticeFromANotificationAddressResolvesToTheOrganizer()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var invite = await kit.ImportAsync(account, SampleMail.Build("Google Calendar <calendar-notification@google.com>", Me,
            "Notification: Kickoff @ Thu Dec 17", "Reminder.", calendar: SampleMail.Calendar()));

        await using var db = kit.Db.CreateDbContext();
        var from = await db.MessageParticipants.Include(p => p.Person).SingleAsync(p => p.MailMessageId == invite.MessageId && p.Role == MailParticipantRole.From);
        Assert.Equal("Calendar", from.Via);
        Assert.Equal("Pat Lee", from.Person!.Name);
        Assert.True(await db.PersonAddresses.AnyAsync(a => a.Address == "pat.lee@example.edu" && a.PersonId == from.PersonId));
        Assert.False(await db.PersonAddresses.AnyAsync(a => a.Address == "calendar-notification@google.com"));
    }

    [Fact]
    public async Task Matching_ANoticeNameSeveralPeopleShareIsNeverGuessed()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Sam Lee <sam.lee@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Sam Lee <sam@example.org>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var notice = await kit.ImportAsync(account, SampleMail.Build("\"Sam Lee (via Google Docs)\" <comments-noreply@docs.google.com>", Me,
            "Comment on Budget", "Sam Lee commented.", date: SampleMail.BaseDate.AddHours(2)));

        var from = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal("SuggestedNew", from.Match);
        var waiting = Assert.Single((await kit.Directory.GetSuggestionsAsync()).Notices);
        Assert.Equal(2, waiting.Candidates.Count);

        // Once the two are merged, exactly one person fits, and the merge itself assigns the notice.
        await kit.Directory.MergePeopleAsync(waiting.Candidates[0].Id, [waiting.Candidates[1].Id], "Alex Rivera");
        from = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal(waiting.Candidates[0].Id, from.Person!.Id);
        Assert.Empty((await kit.Directory.GetSuggestionsAsync()).Notices);
        Assert.Equal(0, (await kit.Matcher.MatchStoredMailAsync()).NoticesResolved); // nothing left for the backfill
    }

    [Fact]
    public async Task RenamingOneOfTwoPeopleWhoShareANoticesName_AssignsTheNoticeToTheOther()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        // Two people named by hand, with no mail under that name, so the notice carries no address of its actor.
        var first = await kit.Directory.CreatePersonAsync(new PersonInput("Sam Lee", Addresses: ["sam.lee@example.edu"]), "Alex Rivera");
        var second = await kit.Directory.CreatePersonAsync(new PersonInput("Sam Lee", Addresses: ["sam@example.org"]), "Alex Rivera");
        var notice = await kit.ImportAsync(account, SampleMail.Build("\"Sam Lee (via Google Docs)\" <comments-noreply@docs.google.com>", Me,
            "Comment on Budget", "Sam Lee commented.", date: SampleMail.BaseDate.AddHours(2)));
        Assert.Equal(2, Assert.Single((await kit.Directory.GetSuggestionsAsync()).Notices).Candidates.Count);

        // The People page says to rename one of them: the old name then fits only the other, who gets the notice.
        await kit.Directory.UpdatePersonAsync(second.Id, new PersonUpdate(Name: "Samuel Lee"), "Alex Rivera");

        var from = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal(first.Id, from.Person?.Id);
        Assert.Empty((await kit.Directory.GetSuggestionsAsync()).Notices);
    }

    [Fact]
    public async Task RemovingAnAliasTwoPeopleShared_AssignsTheNoticeThatWaitedOnIt()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Sam Lee <sam.lee@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Samantha Ortiz <s.ortiz@example.org>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        var ortiz = Assert.Single((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Ortiz"))).Items);
        await kit.Directory.UpdatePersonAsync(ortiz.Id, new PersonUpdate(Aliases: ["Sam Lee"]), "Alex Rivera");
        var notice = await kit.ImportAsync(account, SampleMail.Build("\"Sam Lee (via Google Docs)\" <comments-noreply@docs.google.com>", Me,
            "Comment on Budget", "Sam Lee commented.", date: SampleMail.BaseDate.AddHours(2)));
        Assert.Equal(2, Assert.Single((await kit.Directory.GetSuggestionsAsync()).Notices).Candidates.Count);

        await kit.Directory.UpdatePersonAsync(ortiz.Id, new PersonUpdate(Aliases: []), "Alex Rivera");

        var from = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal("Sam Lee", from.Person!.Name);
        Assert.Empty((await kit.Directory.GetSuggestionsAsync()).Notices);
    }

    [Fact]
    public async Task AiFindings_NameAPersonOnlyWithANameTheEmailStates()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Intro",
            "Please write to registrar.office@example.edu, or to Pat Moreno at pat.moreno@example.edu."));

        await kit.Matcher.ApplyAiFindingsAsync(email.MessageId, [
            new MailAiPerson("Dana Whitfield", "registrar.office@example.edu", null, null), // a name the email never states
            new MailAiPerson("Pat Moreno", "pat.moreno@example.edu", null, null)]);

        await using var db = kit.Db.CreateDbContext();
        async Task<string> NameOf(string address) =>
            await db.PersonAddresses.Where(a => a.Address == address).Select(a => a.Person.Name).SingleAsync();
        Assert.NotEqual("Dana Whitfield", await NameOf("registrar.office@example.edu"));
        Assert.Equal("Pat Moreno", await NameOf("pat.moreno@example.edu"));
    }

    [Fact]
    public async Task AiFindings_TakeANameRoleOrCompanyOnlyAsWholeWordsTheEmailStates()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Annual report",
            "The annual report is due. Ask Deanna at registrar.office@example.edu, who works at Northwind Traders."));

        await kit.Matcher.ApplyAiFindingsAsync(email.MessageId, [new MailAiPerson("Ann", "registrar.office@example.edu", "Dean", "Northwind")]);

        await using var db = kit.Db.CreateDbContext();
        var person = await db.PersonAddresses.Where(a => a.Address == "registrar.office@example.edu").Select(a => a.Person).SingleAsync();
        Assert.NotEqual("Ann", person.Name);   // "annual" does not state the name Ann
        Assert.Null(person.Title);             // nor "Deanna" the role Dean
        Assert.True(MailDirectoryMatcher.States("ask deanna at the office.", "Deanna"));
        Assert.False(MailDirectoryMatcher.States("northwind traders", "Northwind T"));
    }

    [Fact]
    public async Task ANoticeWhoseAddressNobodyHasYet_GoesToTheOnePersonWithItsName()
    {
        using var kit = new MailTestKit();
        var sam = await kit.Directory.CreatePersonAsync(new PersonInput("Sam Lee", Addresses: ["sam.lee@example.edu"]), "Alex Rivera");
        await using var db = kit.Db.CreateDbContext();

        Assert.Equal((sam.Id, false), await MailDirectoryStore.PersonBehindAsync(db, "Sam Lee", "sam@new.example.org", CancellationToken.None));
        // With nobody of that name the address stands for a person still to come; with two, nobody is guessed.
        Assert.Equal(((int?)null, true), await MailDirectoryStore.PersonBehindAsync(db, "Riley Chen", "riley@new.example.org", CancellationToken.None));
        await kit.Directory.CreatePersonAsync(new PersonInput("Sam Lee", Addresses: ["sam@old.example.org"]), "Alex Rivera");
        Assert.Equal(((int?)null, false), await MailDirectoryStore.PersonBehindAsync(db, "Sam Lee", "sam@new.example.org", CancellationToken.None));
    }

    [Fact]
    public async Task StoredMailMatch_SuggestsAnEmailItMatchesForTheFirstTime_ToTheProjectsItsPeopleAreTiedTo()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Hello"));
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        await using (var db = kit.Db.CreateDbContext())
        {
            // Mail stored before KF-39 has no participants yet; the tie predates the email.
            await db.MessageParticipants.ExecuteDeleteAsync();
            db.ProjectTies.Add(new ProjectTie { ProjectId = project, PersonId = jordan.Id, CreatedAt = DateTime.UnixEpoch });
            await db.SaveChangesAsync();
        }

        await kit.Matcher.MatchStoredMailAsync();

        Assert.Contains(await new MailLinkService(kit.Db, TimeProvider.System).ListLinksAsync(project, email.MessageId, null, null), l => l.Source == "Tie");
    }

    [Fact]
    public async Task AnEmailWhoseMatchDidNotFinish_IsMatchedByTheBackgroundRetry()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Hello"));
        await using (var db = kit.Db.CreateDbContext())
            await db.MessageParticipants.ExecuteDeleteAsync(); // as when the match at import did not finish

        Assert.Equal(1, await kit.Matcher.MatchUnmatchedMailAsync(100));

        Assert.Contains(Assert.Single(await kit.Directory.ListParticipantsAsync([email.MessageId])).Participants, p => p.Role == "From");
        Assert.Equal(0, await kit.Matcher.MatchUnmatchedMailAsync(100)); // nothing is left to match
    }

    [Fact]
    public async Task StoredMailMatch_TakesThePeopleAStoredAiReadingFound()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Transcripts",
            "Best, Jordan Ellis, Registrar"));
        await using (var db = kit.Db.CreateDbContext())
        {
            // A reading made before the directory, and mail with no participants yet.
            db.MailInsights.Add(new MailInsight
            {
                MailMessageId = email.MessageId, Status = MailInsightStatus.Done, Summary = "Jordan writes about transcripts.",
                ResultJson = "{\"summary\":\"Jordan writes about transcripts.\",\"people\":[{\"name\":\"Jordan Ellis\",\"email\":\"jordan.ellis@example.edu\",\"role\":\"Registrar\",\"company\":null}]}"
            });
            await db.SaveChangesAsync();
            await db.MessageParticipants.ExecuteDeleteAsync();
        }

        await kit.Matcher.MatchStoredMailAsync();

        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        Assert.Equal("Registrar", (await kit.Directory.GetPersonAsync(jordan.Id)).Title);
    }

    [Fact]
    public async Task Backfill_MatchesMailStoredBeforeTheDirectoryAndASecondRunChangesNothing()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff", cc: "sam.patel@example.edu"));
        await kit.ImportAsync(account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Kickoff", date: SampleMail.BaseDate.AddHours(1)));
        await kit.ImportAsync(account, SampleMail.Build("Riley Chen <riley.chen@gmail.com>", Me, "Hi", date: SampleMail.BaseDate.AddHours(2)));
        await using (var db = kit.Db.CreateDbContext())
        {
            // Mail stored before KF-39 has no participants, people or companies yet.
            await db.MessageParticipants.ExecuteDeleteAsync();
            await db.PersonAddresses.ExecuteDeleteAsync();
            await db.People.ExecuteDeleteAsync();
            await db.Companies.ExecuteDeleteAsync();
        }

        var first = await kit.Matcher.MatchStoredMailAsync();
        Assert.Equal(new MailDirectoryMatchResult(3, 7, 4, 2, 0, 0), first);
        var second = await kit.Matcher.MatchStoredMailAsync();
        Assert.Equal(new MailDirectoryMatchResult(3, 0, 0, 0, 0, 0), second);

        await using var check = kit.Db.CreateDbContext();
        Assert.Equal(4, await check.People.CountAsync());
        Assert.Equal(7, await check.MessageParticipants.CountAsync());
        Assert.False(kit.Matcher.IsRunning);
    }

    [Fact]
    public async Task Backfill_OneEmailOrAMissingOne()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var stored = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        await using (var db = kit.Db.CreateDbContext()) await db.MessageParticipants.ExecuteDeleteAsync();

        var result = await kit.Matcher.MatchStoredMailAsync(stored.MessageId);
        Assert.Equal(1, result.MessagesScanned);
        Assert.Equal(2, result.ParticipantsAdded);
        await Assert.ThrowsAsync<MailMessageNotFoundException>(() => kit.Matcher.MatchStoredMailAsync(stored.MessageId + 100));
    }

    [Fact]
    public async Task Sync_ReplacesOnlyAPlaceholderNameAndNeverANameAPersonSaved()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build(Me, "sam.patel@example.edu", "Agenda"));
        await kit.ImportAsync(account, SampleMail.Build("Samantha Patel <sam.patel@example.edu>", Me, "Re: Agenda", date: SampleMail.BaseDate.AddHours(1)));

        int samId;
        await using (var db = kit.Db.CreateDbContext())
        {
            var sam = await db.People.SingleAsync(p => p.Addresses.Any(a => a.Address == "sam.patel@example.edu"));
            Assert.Equal("Samantha Patel", sam.Name);
            Assert.False(sam.NameMadeFromAddress);
            samId = sam.Id;
        }

        // A later display name does not replace a real one.
        await kit.ImportAsync(account, SampleMail.Build("S. Patel <sam.patel@example.edu>", Me, "Again", date: SampleMail.BaseDate.AddHours(2)));
        Assert.Equal("Samantha Patel", (await kit.Directory.GetPersonAsync(samId)).Name);

        // A saved name stays through later syncs and the backfill.
        await kit.Directory.UpdatePersonAsync(samId, new PersonUpdate(Name: "Sam P."), "Alex Rivera");
        await kit.ImportAsync(account, SampleMail.Build("Samantha Patel <sam.patel@example.edu>", Me, "Once more", date: SampleMail.BaseDate.AddHours(3)));
        await kit.Matcher.MatchStoredMailAsync();
        var saved = await kit.Directory.GetPersonAsync(samId);
        Assert.Equal("Sam P.", saved.Name);
        Assert.True(saved.NameSetByUser);
        Assert.Equal("Confirmed", saved.Status);
    }

    [Fact]
    public async Task Sync_FillsAMissingCompanyButNeverReplacesAChosenOne()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff"));
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "jordan"))).Items.Single();
        Assert.Equal("Example", jordan.Company!.Name);

        // The person says Jordan belongs to no company: later mail does not put it back.
        await kit.Directory.UpdatePersonAsync(jordan.Id, new PersonUpdate(ClearCompany: true), "Alex Rivera");
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Follow-up", date: SampleMail.BaseDate.AddHours(1)));
        await kit.Matcher.MatchStoredMailAsync();
        var detail = await kit.Directory.GetPersonAsync(jordan.Id);
        Assert.Null(detail.Company);
        Assert.True(detail.CompanySetByUser);
    }
}
