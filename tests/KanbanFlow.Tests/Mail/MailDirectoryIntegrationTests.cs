using System.Text.Json;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// KF-39 with KF-38 and KF-40: ties make new mail a suggested link, the project's mail filters by
/// person and company, and the people the AI finds fill the directory's blanks.
/// </summary>
public sealed class MailDirectoryIntegrationTests
{
    private const string Me = "projects@example.com";
    private const string Actor = "Alex Rivera";

    [Fact]
    public async Task AnotherAccountsCopyOfMailStoredBeforeATie_IsNotSuggested()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync("Registrar systems");
        var first = await kit.CreateAccountAsync(Me);
        var second = await kit.CreateAccountAsync("owner@example.org");
        await kit.AddBindingAsync(project, first);
        await kit.AddBindingAsync(project, second);
        var raw = SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", $"{Me}, owner@example.org", "Hello", messageId: "hello@example.edu");
        var stored = await kit.ImportAsync(first, raw, "f-1");
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        await kit.Directory.TieAsync(project, jordan.Id, null, Actor);

        // The second account's sync brings its copy of the same email after the tie.
        var copy = await kit.ImportAsync(second, raw, "s-1");

        Assert.Equal(stored.MessageId, copy.MessageId);
        Assert.Empty(await new MailLinkService(kit.Db, TimeProvider.System).ListLinksAsync(project, stored.MessageId, null, null));
    }

    [Fact]
    public async Task APersonTheAiAdds_ResolvesTheNoticesWaitingForThatName()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        var notice = await kit.ImportAsync(account, SampleMail.Build("\"Sam Lee (via Google Docs)\" <comments-noreply@docs.google.com>", Me,
            "Comment on Budget", "Sam Lee commented."));
        Assert.Null(Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From").Person);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Contacts",
            "For the budget, write to Sam Lee <sam.lee@example.edu>.", date: SampleMail.BaseDate.AddHours(1)));

        await kit.Matcher.ApplyAiFindingsAsync(email.MessageId, [new MailAiPerson("Sam Lee", "sam.lee@example.edu", null, null)]);

        var from = Assert.Single(await kit.Directory.ListParticipantsAsync([notice.MessageId])).Participants.Single(p => p.Role == "From");
        Assert.Equal("Sam Lee", from.Person!.Name);
    }

    [Fact]
    public async Task NewMailFromATiedPersonOrCompanyIsSuggestedForTheProject()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync("Registrar systems");
        var other = await kit.CreateProjectAsync("Unrelated");
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account);
        await kit.AddBindingAsync(other, account);
        var first = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Hello"));
        // Without a tie, a binding with no rule keeps the email out of the project list.
        Assert.Empty((await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items);

        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        await kit.Directory.TieAsync(project, jordan.Id, null, Actor);
        var reply = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope question",
            date: SampleMail.BaseDate.AddDays(1)));

        var listed = Assert.Single((await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery())).Items);
        Assert.Equal(reply.MessageId, listed.Id);
        Assert.Equal(("Suggested", "Tie"), (listed.Link!.State, listed.Link.Source));
        var link = Assert.Single(await new MailLinkService(kit.Db, TimeProvider.System).ListLinksAsync(project, reply.MessageId, null, null));
        Assert.Equal("Jordan Ellis is tied to this project.", link.Evidence);
        // Only new mail is suggested, and only for the project the tie names.
        Assert.DoesNotContain(listed.Id, new[] { first.MessageId });
        Assert.Empty((await kit.Queries.ListProjectMessagesAsync(other, new MailMessageQuery())).Items);
        await using (var db = kit.Db.CreateDbContext())
        {
            var created = await db.ActivityEvents.Where(e => e.EventType == "MailLinkCreated").ToListAsync();
            Assert.Equal(MailDirectoryMatcher.TieActor, Assert.Single(created).Actor);
        }

        // A company tie covers its people; the second address at example.edu is a new person of the same company.
        var company = (await kit.Directory.ListCompaniesAsync(new CompanyQuery())).Items.Single(c => c.Domains.Contains("example.edu"));
        await kit.Directory.TieAsync(other, null, company.Id, Actor);
        var fromSam = await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example.edu>", Me, "Records review",
            date: SampleMail.BaseDate.AddDays(2)));
        var otherListed = Assert.Single((await kit.Queries.ListProjectMessagesAsync(other, new MailMessageQuery())).Items);
        Assert.Equal(fromSam.MessageId, otherListed.Id);
        Assert.Equal($"{company.Name} is tied to this project.",
            (await new MailLinkService(kit.Db, TimeProvider.System).ListLinksAsync(other, fromSam.MessageId, null, null)).Single().Evidence);
    }

    [Fact]
    public async Task ATieNeverOverridesARejectionARuleOrAnotherProjectsAccounts()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var ruled = await kit.CreateProjectAsync("By rule");
        var elsewhere = await kit.CreateProjectAsync("Other accounts");
        var account = await kit.CreateAccountAsync(Me);
        var otherAccount = await kit.CreateAccountAsync("other@example.com");
        await kit.AddBindingAsync(project, account);
        await kit.AddBindingAsync(ruled, account, allMail: true);
        await kit.AddBindingAsync(elsewhere, otherAccount);
        var first = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Thread", messageId: "<t1@example.edu>"));
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        foreach (var id in new[] { project, ruled, elsewhere }) await kit.Directory.TieAsync(id, jordan.Id, null, Actor);
        var links = new MailLinkService(kit.Db, TimeProvider.System);
        await links.RejectAsync(project, null, first.ConversationId, Actor);

        var reply = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Re: Thread",
            date: SampleMail.BaseDate.AddHours(2), inReplyTo: "<t1@example.edu>"));

        Assert.Equal(first.ConversationId, reply.ConversationId);
        Assert.DoesNotContain(await links.ListLinksAsync(project, reply.MessageId, null, null), l => l.Source == "Tie");
        Assert.Empty(await links.ListLinksAsync(ruled, reply.MessageId, null, null));
        Assert.Empty(await links.ListLinksAsync(elsewhere, reply.MessageId, null, null));
        Assert.Equal("Verified", (await kit.Queries.ListProjectMessagesAsync(ruled, new MailMessageQuery())).Items.First().Link!.State);
    }

    [Fact]
    public async Task ATie_ChecksForAPersonsLinksUnderTheWriteLockOfItsSuggestion()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Hello"));
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        await using (var db = kit.Db.CreateDbContext())
        {
            // A tie that predates the email, as when the tie is made while the email is being stored.
            db.ProjectTies.Add(new KanbanFlow.Models.Mail.ProjectTie { ProjectId = project, PersonId = jordan.Id, CreatedAt = DateTime.UnixEpoch });
            await db.SaveChangesAsync();
        }
        var probe = new LinkLookupProbe();
        var matcher = new MailDirectoryMatcher(new ProbedFactory(kit.Db, probe), new MailDirectoryRunLock(), TimeProvider.System,
            NullLogger<MailDirectoryMatcher>.Instance);

        Assert.Equal(1, await matcher.SuggestForTiedProjectsAsync(email.MessageId, CancellationToken.None));

        Assert.Equal("Tie", Assert.Single(await new MailLinkService(kit.Db, TimeProvider.System).ListLinksAsync(project, email.MessageId, null, null)).Source);
        Assert.NotEmpty(probe.Lookups);
        Assert.All(probe.Lookups, inTransaction => Assert.True(inTransaction, "the tie reads the email's links under the write lock"));
    }

    /// <summary>Records whether each read of an email's links ran inside a transaction (test double: test project only).</summary>
    private sealed class LinkLookupProbe : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<bool> Lookups { get; } = [];

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && command.CommandText.Contains("FROM \"MailLinks\" AS", StringComparison.Ordinal)
                && command.CommandText.Contains("\"MailConversationId\" =", StringComparison.Ordinal))
                Lookups.Add(command.Transaction is not null);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ProbedFactory(SqliteTestFactory inner, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor probe)
        : IDbContextFactory<KanbanFlow.Data.AppDbContext>
    {
        public KanbanFlow.Data.AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<KanbanFlow.Data.AppDbContext>(inner.Options).AddInterceptors(probe).Options);

        public Task<KanbanFlow.Data.AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task ProjectMailFiltersByPersonAndCompany()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "One"));
        await kit.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example.edu>", Me, "Two", date: SampleMail.BaseDate.AddHours(1)));
        await kit.ImportAsync(account, SampleMail.Build("Pat Kim <pat.kim@gmail.com>", Me, "Three", date: SampleMail.BaseDate.AddHours(2)));
        var jordan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single();
        var company = (await kit.Directory.ListCompaniesAsync(new CompanyQuery())).Items.Single(c => c.Domains.Contains("example.edu"));

        var byPerson = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(PersonId: jordan.Id));
        var byCompany = await kit.Queries.ListProjectMessagesAsync(project, new MailMessageQuery(CompanyId: company.Id));

        Assert.Equal("One", Assert.Single(byPerson.Items).Subject);
        Assert.Equal(["Two", "One"], byCompany.Items.Select(m => m.Subject));
        var directory = await kit.Directory.GetProjectDirectoryAsync(project);
        Assert.Contains(directory.People, p => p.Id == jordan.Id && p.MessageCount == 1);
    }

    [Fact]
    public async Task TheProjectDirectoryCanFollowTheAllMailList()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account); // no rule: the mail is in All mail only
        await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Hello"));

        Assert.Empty((await kit.Directory.GetProjectDirectoryAsync(project)).People);
        var all = await kit.Directory.GetProjectDirectoryAsync(project, default, "all");
        Assert.Contains(all.People, p => p.Name == "Jordan Ellis");
        await Assert.ThrowsAsync<ValidationException>(() => kit.Directory.GetProjectDirectoryAsync(project, default, "everything"));
    }

    [Fact]
    public async Task TheAiMustNameAWholeAddressOfTheEmail()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Contacts",
            "Write to joann@example.edu about the records."));

        var added = await kit.Matcher.ApplyAiFindingsAsync(email.MessageId,
            [new MailAiPerson("Ann", "ann@example.edu", "Clerk", null), new MailAiPerson("Joann", "joann@example.edu", "Records", null)]);

        Assert.Equal(2, added); // Joann added, and her blank title filled; Ann never
        Assert.DoesNotContain((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "ann@example.edu"))).Items,
            p => p.Addresses.Contains("ann@example.edu"));
        Assert.Contains((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "joann"))).Items, p => p.Title == "Records");
    }

    [Fact]
    public async Task ARoleOrCompanyTheEmailDoesNotState_IsNotGivenToThePerson()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.Directory.CreateCompanyAsync(new CompanyInput("Northwind Records", Domains: ["northwind.example"]), Actor);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Kickoff",
            "Can we start Monday? Riley (riley.chen@gmail.com) will join us.", date: clock.GetUtcNow().AddDays(-1)));
        var llm = new FakeLlmClient();
        llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages) ? "{\"summary\":\"Kickoff.\"}" : JsonSerializer.Serialize(new
        {
            summary = "Jordan asks to start on Monday.",
            people = new object[]
            {
                new { name = "Jordan Ellis", email = "jordan.ellis@example.edu", role = "Project Manager" },
                new { name = "Riley Chen", email = "riley.chen@gmail.com", role = "Developer", company = "Northwind Records" }
            }
        }), "test-model");
        var ai = new MailAiService(kit.Db, llm, new MailLinkService(kit.Db, clock), kit.Queries, kit.Matcher, MailAiOptions.Default, clock,
            NullLogger<MailAiService>.Instance);

        Assert.Equal("Done", (await ai.ReadMessageAsync(email.MessageId, force: true)).Status);

        Assert.Null((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Jordan"))).Items.Single().Title);
        var riley = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "riley.chen@gmail.com"))).Items.Single();
        Assert.Null(riley.Title);
        Assert.Null(riley.Company);
    }

    [Fact]
    public async Task PeopleTheAiFindsFillBlanksAndNeverOverwriteSavedValues()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync(Me);
        await kit.AddBindingAsync(project, account, allMail: true);
        await kit.Directory.CreateCompanyAsync(new CompanyInput("Northwind Records", Domains: ["northwind.example"]), Actor);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        var email = await kit.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Records",
            "Please loop in Morgan Diaz (m.diaz@example.edu), our registrar. Sam is cc'd.", date: clock.GetUtcNow().AddDays(-1),
            cc: "Sam Patel <sam.patel@example.edu>"));
        var sam = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Sam"))).Items.Single();
        await kit.Directory.UpdatePersonAsync(sam.Id, new PersonUpdate(Title: "Dean"), Actor);
        var llm = new FakeLlmClient();
        llm.Responder = messages => LlmResult.Success(FakeLlmClient.IsConversation(messages) ? "{\"summary\":\"Records.\"}" : JsonSerializer.Serialize(new
        {
            summary = "Jordan asks to bring in the registrar.",
            people = new object[]
            {
                new { name = "Morgan Diaz", email = "m.diaz@example.edu", role = "Registrar" },
                new { name = "Sam Patel", email = "sam.patel@example.edu", role = "Assistant", company = "Northwind Records" },
                new { name = "Invented Person", email = "nobody@example.org", role = "Ghost" },
                new { name = "No Address", role = "Unknown" }
            }
        }), "test-model");
        var ai = new MailAiService(kit.Db, llm, new MailLinkService(kit.Db, clock), kit.Queries, kit.Matcher, MailAiOptions.Default, clock,
            NullLogger<MailAiService>.Instance);

        var read = await ai.ReadMessageAsync(email.MessageId, force: true);

        Assert.Equal("Done", read.Status);
        var morgan = (await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Morgan"))).Items.Single();
        Assert.Equal("Registrar", morgan.Title);
        Assert.Equal("Suggested", morgan.Status);
        Assert.Equal("Example", morgan.Company!.Name);
        var samAfter = await kit.Directory.GetPersonAsync(sam.Id);
        Assert.Equal("Dean", samAfter.Title); // saved by a person, so the model's "Assistant" is ignored
        Assert.Equal("Example", samAfter.Company!.Name); // the domain's company came first; the model's name does not replace it
        Assert.Empty((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "Invented"))).Items);
        Assert.Empty((await kit.Directory.ListPeopleAsync(new PersonQuery(Search: "No Address"))).Items);
    }
}
