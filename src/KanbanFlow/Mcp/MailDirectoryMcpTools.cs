using System.ComponentModel;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for the people and companies directory (KF-39). They call the same services as the
/// REST endpoints in <see cref="MailDirectoryEndpoints"/>; the stdio wrapper forwards the same tool names
/// here (<c>scripts/directory-tools.mjs</c>).
/// </summary>
[McpServerToolType]
public static class MailDirectoryMcpTools
{
    private const string DefaultActor = "mcp-agent";

    // ── People ───────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_people")]
    [Description("List the people in the mail directory, by name. Every sender and recipient address belongs to a person; status Suggested means sync made the person and nobody has confirmed them yet. Filter by query (name, alias, title, address or company), status (Suggested or Confirmed), companyId, or projectId (people in that project's mail or tied to it, with counts for that project). Page with cursor = nextCursor.")]
    public static Task<PersonPage> ListPeople(IMailDirectoryService directory,
        [Description("Text to find in the name, aliases, title, addresses or company.")] string? query = null,
        [Description("Suggested or Confirmed.")] string? status = null,
        int? companyId = null,
        [Description("Only people in this project's mail or tied to it.")] int? projectId = null,
        [Description("Page size, 1-200; default 50.")] int? limit = null,
        [Description("nextCursor from the previous page.")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Run(() => directory.ListPeopleAsync(new PersonQuery(query, status, companyId, projectId, limit, cursor), cancellationToken));

    [McpServerTool(Name = "get_person")]
    [Description("Get one person: name, title, company, aliases, addresses (and whether each came from the mail or was set by a person: added, merged or split), which values a person saved (sync never overwrites those), email counts, the projects they appear in or are tied to, and possible duplicates to merge.")]
    public static Task<PersonDetail> GetPerson(IMailDirectoryService directory,
        [Description("The person id (from list_people).")] int personId, CancellationToken cancellationToken = default) =>
        Run(() => directory.GetPersonAsync(personId, cancellationToken));

    [McpServerTool(Name = "create_person")]
    [Description("Add a person to the directory, confirmed. Addresses must not belong to anyone yet (merge people instead). Without companyId, the company comes from the first work-domain address.")]
    public static Task<PersonDetail> CreatePerson(IMailDirectoryService directory,
        string name,
        [Description("Title or role.")] string? title = null,
        int? companyId = null,
        [Description("Other names the person goes by.")] string[]? aliases = null,
        [Description("The person's email addresses.")] string[]? addresses = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.CreatePersonAsync(new PersonInput(name, title, companyId, aliases, addresses), Actor(actor), cancellationToken));

    [McpServerTool(Name = "update_person")]
    [Description("Rename a person, or change their title, company or aliases. Omitted values stay; an empty title clears it; clearCompany sets no company; aliases replace the list. Saving any change confirms the person (status Confirmed) unless status is given, and later syncs and AI runs never overwrite a saved value.")]
    public static Task<PersonDetail> UpdatePerson(IMailDirectoryService directory, int personId,
        string? name = null,
        string? title = null,
        int? companyId = null,
        [Description("True to set no company.")] bool? clearCompany = null,
        string[]? aliases = null,
        [Description("Suggested or Confirmed. Pass Confirmed alone to confirm a suggested person.")] string? status = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.UpdatePersonAsync(personId, new PersonUpdate(name, title, companyId, clearCompany ?? false, aliases, status),
            Actor(actor), cancellationToken));

    [McpServerTool(Name = "merge_people")]
    [Description("Merge other people into this one: their addresses, emails, aliases and project ties move here, their names become aliases, and they are removed. Later syncs keep the merge.")]
    public static Task<PersonDetail> MergePeople(IMailDirectoryService directory,
        [Description("The person who stays.")] int personId,
        [Description("The people to merge into them.")] int[] mergePersonIds,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.MergePeopleAsync(personId, mergePersonIds, Actor(actor), cancellationToken));

    [McpServerTool(Name = "split_person")]
    [Description("Split addresses off a person into a new, confirmed person, with the emails sent from or to those addresses. name defaults to the name those addresses used in the mail. Later syncs keep the split.")]
    public static Task<PersonSplitResult> SplitPerson(IMailDirectoryService directory, int personId,
        [Description("Addresses of the person to move to the new person.")] string[] addresses,
        string? name = null, string? title = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.SplitPersonAsync(personId, new PersonSplit(addresses, name, title), Actor(actor), cancellationToken));

    [McpServerTool(Name = "get_person_timeline")]
    [Description("A person's emails, newest first, across every account and project: each email's summary, how the person appears on it (From, To or Cc, including notices sent for them), and the projects it belongs to. projects and accounts name the ids on the page. Filter by projectId or accountId; page with cursor = nextCursor.")]
    public static Task<DirectoryTimelinePage> GetPersonTimeline(IMailDirectoryService directory, int personId,
        int? projectId = null, int? accountId = null,
        [Description("Page size, 1-200; default 50.")] int? limit = null,
        string? cursor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.GetPersonTimelineAsync(personId, new TimelineQuery(projectId, accountId, limit, cursor), cancellationToken));

    // ── Companies ────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_companies")]
    [Description("List the companies in the mail directory, by name, with domains, people and email counts. Sync makes a Suggested company for each work domain; free-mail domains (gmail.com, outlook.com, yahoo.com and the like) never become one. Filter by query (name, alias or domain), status, or projectId. Page with cursor = nextCursor.")]
    public static Task<CompanyPage> ListCompanies(IMailDirectoryService directory,
        string? query = null,
        [Description("Suggested or Confirmed.")] string? status = null,
        [Description("Only companies in this project's mail or tied to it.")] int? projectId = null,
        int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.ListCompaniesAsync(new CompanyQuery(query, status, projectId, limit, cursor), cancellationToken));

    [McpServerTool(Name = "get_company")]
    [Description("Get one company: name, aliases, domains, its people with email counts, and the projects it appears in, is tied to, or that name it in their Company field.")]
    public static Task<CompanyDetail> GetCompany(IMailDirectoryService directory,
        [Description("The company id (from list_companies).")] int companyId, CancellationToken cancellationToken = default) =>
        Run(() => directory.GetCompanyAsync(companyId, cancellationToken));

    [McpServerTool(Name = "create_company")]
    [Description("Add a company, confirmed. A domain belongs to one company, and free-mail domains are refused. People with no company on these domains join it, and later mail from them does too.")]
    public static Task<CompanyDetail> CreateCompany(IMailDirectoryService directory, string name,
        string[]? aliases = null,
        [Description("Mail domains, such as example.edu. A domain covers its subdomains.")] string[]? domains = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.CreateCompanyAsync(new CompanyInput(name, aliases, domains), Actor(actor), cancellationToken));

    [McpServerTool(Name = "update_company")]
    [Description("Rename a company, or change its aliases or domains. Omitted values stay; aliases and domains replace their lists. Saving any change confirms the company unless status is given; sync never renames it after that.")]
    public static Task<CompanyDetail> UpdateCompany(IMailDirectoryService directory, int companyId,
        string? name = null, string[]? aliases = null, string[]? domains = null,
        [Description("Suggested or Confirmed. Pass Confirmed alone to confirm a suggested company.")] string? status = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.UpdateCompanyAsync(companyId, new CompanyUpdate(name, aliases, domains, status), Actor(actor), cancellationToken));

    [McpServerTool(Name = "merge_companies")]
    [Description("Merge other companies into this one: their domains, aliases, people and project ties move here, their names become aliases, and they are removed.")]
    public static Task<CompanyDetail> MergeCompanies(IMailDirectoryService directory,
        [Description("The company that stays.")] int companyId,
        [Description("The companies to merge into it.")] int[] mergeCompanyIds,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.MergeCompaniesAsync(companyId, mergeCompanyIds, Actor(actor), cancellationToken));

    [McpServerTool(Name = "split_company")]
    [Description("Split domains off a company into a new, confirmed company. People whose work addresses are all on those domains move with them, unless a person chose their company. An address is on the most specific of the company's domains that covers it, so the people of a subdomain the company keeps stay.")]
    public static Task<CompanySplitResult> SplitCompany(IMailDirectoryService directory, int companyId,
        [Description("Domains of the company to move to the new company.")] string[] domains,
        string? name = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.SplitCompanyAsync(companyId, new CompanySplit(domains, name), Actor(actor), cancellationToken));

    [McpServerTool(Name = "get_company_timeline")]
    [Description("A company's emails, newest first, across every account and project: the mail of all its people, with which of them appear on each email and how, and the projects each belongs to. Filter by projectId or accountId; page with cursor = nextCursor.")]
    public static Task<DirectoryTimelinePage> GetCompanyTimeline(IMailDirectoryService directory, int companyId,
        int? projectId = null, int? accountId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.GetCompanyTimelineAsync(companyId, new TimelineQuery(projectId, accountId, limit, cursor), cancellationToken));

    // ── Projects ─────────────────────────────────────────────────────────

    [McpServerTool(Name = "get_project_directory")]
    [Description("The people and companies of a project: those in its mail with email counts (the first 100 of each, with totals), the people and companies tied to it, and its free-text Company matched to a directory company by name or alias (state Matched, Ambiguous, NotFound or None; the project's text is never changed).")]
    public static Task<ProjectDirectoryView> GetProjectDirectory(IMailDirectoryService directory,
        [Description("The project id (from list_projects).")] int projectId,
        [Description("project (default: the project's mail) or all (every email in the project's accounts).")] string? scope = null,
        CancellationToken cancellationToken = default) =>
        Run(() => directory.GetProjectDirectoryAsync(projectId, cancellationToken, scope));

    [McpServerTool(Name = "tie_to_project")]
    [Description("Tie a person or a company to a project, so their new mail can be linked to it as suggested. Give personId or companyId.")]
    public static Task<ProjectTieView> TieToProject(IMailDirectoryService directory, int projectId,
        int? personId = null, int? companyId = null, string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => directory.TieAsync(projectId, personId, companyId, Actor(actor), cancellationToken));

    [McpServerTool(Name = "untie_from_project")]
    [Description("Remove a person's or company's tie to a project. Their mail and the directory stay.")]
    public static Task<string> UntieFromProject(IMailDirectoryService directory, int projectId,
        [Description("The tie id (from get_project_directory).")] int tieId,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            await directory.UntieAsync(projectId, tieId, Actor(actor), cancellationToken);
            return $"Tie {tieId} removed from project {projectId}.";
        });

    // ── Mail ─────────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_mail_participants")]
    [Description("The senders and recipients of up to 200 emails, with the person and company each is. match is Person, SuggestedNew (a person behind a notice that nobody or several people fit) or Automated (a no-reply or notification address with nobody behind it). A notice such as \"Name (via Google Sheets)\" keeps the notification address with the person behind it.")]
    public static Task<IReadOnlyList<MessageParticipantsView>> ListMailParticipants(IMailDirectoryService directory,
        [Description("Email ids (from list_project_mail).")] int[] messageIds, CancellationToken cancellationToken = default) =>
        Run(() => directory.ListParticipantsAsync(messageIds, cancellationToken));

    [McpServerTool(Name = "match_mail_directory")]
    [Description("Match stored mail to people and companies now: every email, or one with messageId. Sync matches each new email as it arrives; run this for mail stored before, or after changing aliases. It is idempotent (a second run adds nothing) and never changes a value a person saved. Fails while another run is going.")]
    public static Task<MailDirectoryMatchResult> MatchMailDirectory(IMailDirectoryMatcher matcher,
        int? messageId = null, CancellationToken cancellationToken = default) =>
        Run(() => matcher.MatchStoredMailAsync(messageId, cancellationToken));

    [McpServerTool(Name = "get_directory_suggestions")]
    [Description("What waits for review: counts of suggested people and companies, names behind notices that no single person fits (with the candidates), and project Company texts that no single company fits.")]
    public static Task<DirectorySuggestions> GetDirectorySuggestions(IMailDirectoryService directory, CancellationToken cancellationToken = default) =>
        Run(() => directory.GetSuggestionsAsync(cancellationToken));

    private static string Actor(string? actor) => string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim();

    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or PersonNotFoundException or CompanyNotFoundException
            or ProjectTieNotFoundException or MailMessageNotFoundException or ValidationException or MailDirectoryBusyException)
        {
            throw new McpException(ex.Message);
        }
    }
}
