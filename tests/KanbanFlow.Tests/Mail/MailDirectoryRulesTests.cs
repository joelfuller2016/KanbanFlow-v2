using KanbanFlow.Services;
using KanbanFlow.Services.Mail;

namespace KanbanFlow.Tests.Mail;

public sealed class MailDirectoryRulesTests
{
    [Theory]
    [InlineData("example.edu", true)]
    [InlineData("cs.example.edu", true)]
    [InlineData("example.co.uk", true)]
    [InlineData("gmail.com", false)]
    [InlineData("GMAIL.COM", false)]
    [InlineData("outlook.com", false)]
    [InlineData("yahoo.com", false)]
    [InlineData("yahoo.co.uk", false)]
    [InlineData("localhost", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("", false)]
    public void IsWorkDomain_NeverTreatsFreeMailAsACompany(string domain, bool expected) =>
        Assert.Equal(expected, MailDirectoryRules.IsWorkDomain(domain));

    [Theory]
    [InlineData("example.edu", "example.edu")]
    [InlineData("mail.cs.example.edu", "example.edu")]
    [InlineData("example.co.uk", "example.co.uk")]
    [InlineData("staff.example.ac.jp", "example.ac.jp")]
    [InlineData("example.io", "example.io")]
    public void RegistrableDomain_KeepsTheOrganizationsDomain(string domain, string expected) =>
        Assert.Equal(expected, MailDirectoryRules.RegistrableDomain(domain));

    [Fact]
    public void DomainAndParents_RunFromMostSpecificToTheRegistrableDomain()
    {
        Assert.Equal(["mail.cs.example.edu", "cs.example.edu", "example.edu"], MailDirectoryRules.DomainAndParents("mail.cs.example.edu"));
        Assert.Equal(["example.co.uk"], MailDirectoryRules.DomainAndParents("example.co.uk"));
    }

    [Theory]
    [InlineData("jordan.ellis@example.edu", "Jordan Ellis")]
    [InlineData("sam_patel+news@example.edu", "Sam Patel")]
    [InlineData("JELLIS@example.edu", "Jellis")]
    public void NameFromAddress_MakesAReadablePlaceholder(string address, string expected) =>
        Assert.Equal(expected, MailDirectoryRules.NameFromAddress(address));

    [Theory]
    [InlineData("example.edu", "Example")]
    [InlineData("north-ridge.org", "North Ridge")]
    [InlineData("cs.example.co.uk", "Example")]
    public void CompanyNameFromDomain_UsesTheOrganizationsLabel(string domain, string expected) =>
        Assert.Equal(expected, MailDirectoryRules.CompanyNameFromDomain(domain));

    [Theory]
    [InlineData("  Jordan   Ellis ", "jordan ellis")]
    [InlineData("\"Jordan Ellis\"", "jordan ellis")]
    [InlineData("'JORDAN ELLIS'", "jordan ellis")]
    public void NameKey_FoldsCaseQuotesAndSpaces(string name, string expected) =>
        Assert.Equal(expected, MailDirectoryRules.NameKey(name));

    [Fact]
    public void CleanDisplayName_DropsBlankNamesAndBareAddresses()
    {
        Assert.Null(MailDirectoryRules.CleanDisplayName(null));
        Assert.Null(MailDirectoryRules.CleanDisplayName("  "));
        Assert.Null(MailDirectoryRules.CleanDisplayName("jordan.ellis@example.edu"));
        Assert.Equal("Ellis, Jordan", MailDirectoryRules.CleanDisplayName("\"Ellis,   Jordan\""));
    }

    [Fact]
    public void CleanDisplayName_RefusesANameLongerThanANameMayBe_NeverShorteningIt()
    {
        var longest = new string('a', MailDirectoryRules.MaxNameLength);
        Assert.Equal(longest, MailDirectoryRules.CleanDisplayName(longest));
        Assert.Null(MailDirectoryRules.CleanDisplayName(longest + "b"));
    }

    [Fact]
    public void NormalizeDomains_RefusesFreeMailAndMalformedDomains()
    {
        Assert.Equal(["example.edu", "example.org"], MailDirectoryRules.NormalizeDomains(["@Example.EDU", "www.example.org", "example.edu", " "]));
        Assert.Contains("free-mail", Assert.Throws<ValidationException>(() => MailDirectoryRules.NormalizeDomains(["gmail.com"])).Message);
        Assert.Throws<ValidationException>(() => MailDirectoryRules.NormalizeDomains(["not a domain"]));
        Assert.Throws<ValidationException>(() => MailDirectoryRules.NormalizeDomains(["example"]));
        Assert.Throws<ValidationException>(() => MailDirectoryRules.NormalizeDomains(["jordan@example.edu"]));
    }

    [Fact]
    public void NormalizeAliases_KeepsOneOfEachAndNotTheNameItself()
    {
        Assert.Equal(["J. Ellis", "Ellis, Jordan"], MailDirectoryRules.NormalizeAliases(["J. Ellis", "jordan ellis", "j.  ellis", "Ellis, Jordan"], "Jordan Ellis"));
        Assert.Throws<ValidationException>(() => MailDirectoryRules.NormalizeAliases(Enumerable.Range(0, 51).Select(i => $"Alias {i}"), "Name"));
        Assert.Equal(51, MailDirectoryRules.NormalizeAliases(Enumerable.Range(0, 51).Select(i => $"Alias {i}"), "Name", enforceLimit: false).Count);
    }

    [Theory]
    [InlineData("drive-shares-dm-noreply@google.com", true)]
    [InlineData("calendar-notification@google.com", true)]
    [InlineData("comments-noreply@docs.google.com", true)]
    [InlineData("no-reply@example.org", true)]
    [InlineData("postmaster@example.org", true)]
    [InlineData("jordan.ellis@example.edu", false)]
    [InlineData("info@example.edu", false)]
    public void IsAutomatedAddress_FindsNoReplyAndNotificationSenders(string address, bool expected) =>
        Assert.Equal(expected, MailClassifier.IsAutomatedAddress(address));

    [Fact]
    public void ParseCalendar_KeepsTheOrganizersAddress()
    {
        var meeting = MailClassifier.ParseCalendar(SampleMail.Calendar());
        Assert.Equal("Pat Lee", meeting!.Organizer);
        Assert.Equal("pat.lee@example.edu", meeting.OrganizerAddress);
    }
}
