namespace KanbanFlow.Services.Mail;

// ── References ─────────────────────────────────────────────────────────────

public sealed record CompanyRef(int Id, string Name, string Status);

public sealed record PersonRef(int Id, string Name, string Status, CompanyRef? Company);

public sealed record NamedRef(int Id, string Name);

// ── People ─────────────────────────────────────────────────────────────────

public sealed record PersonAddressView(string Address, string Source, bool IsFreeMail, DateTime CreatedAt);

public sealed record PersonSummary(int Id, string Name, string? Title, string Status, CompanyRef? Company, IReadOnlyList<string> Addresses,
    int MessageCount, DateTime? LastMessageAt);

public sealed record PersonPage(IReadOnlyList<PersonSummary> Items, int Total, string? NextCursor);

/// <summary>A project a person or company appears in: through its mail, a tie, or (companies) the project's Company text.</summary>
public sealed record DirectoryProjectView(int ProjectId, string Name, int MessageCount, int? TieId, bool NamedByProject);

public sealed record PersonDetail(
    int Id,
    string Name,
    string? Title,
    string Status,
    CompanyRef? Company,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<PersonAddressView> Addresses,
    bool NameSetByUser,
    bool TitleSetByUser,
    bool CompanySetByUser,
    int MessageCount,
    DateTime? FirstMessageAt,
    DateTime? LastMessageAt,
    IReadOnlyList<DirectoryProjectView> Projects,
    IReadOnlyList<PersonRef> PossibleDuplicates,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record PersonSplitResult(PersonDetail Original, PersonDetail Created);

// ── Companies ──────────────────────────────────────────────────────────────

public sealed record CompanySummary(int Id, string Name, string Status, IReadOnlyList<string> Domains, IReadOnlyList<string> Aliases,
    int PeopleCount, int MessageCount, DateTime? LastMessageAt);

public sealed record CompanyPage(IReadOnlyList<CompanySummary> Items, int Total, string? NextCursor);

public sealed record CompanyDetail(
    int Id,
    string Name,
    string Status,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> Domains,
    bool NameSetByUser,
    int PeopleCount,
    int MessageCount,
    DateTime? FirstMessageAt,
    DateTime? LastMessageAt,
    IReadOnlyList<PersonSummary> People,
    IReadOnlyList<DirectoryProjectView> Projects,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record CompanySplitResult(CompanyDetail Original, CompanyDetail Created);

// ── Timelines ──────────────────────────────────────────────────────────────

/// <summary>A directory person on one email, with how they appear on it: From, To or Cc.</summary>
public sealed record TimelineInvolvement(int PersonId, string Name, IReadOnlyList<string> Roles);

public sealed record DirectoryTimelineItem(MailMessageSummary Message, IReadOnlyList<TimelineInvolvement> Involved, IReadOnlyList<int> ProjectIds);

/// <summary>A page of a person's or company's emails, newest first, across accounts and projects.</summary>
public sealed record DirectoryTimelinePage(
    IReadOnlyList<DirectoryTimelineItem> Items,
    int Total,
    string? NextCursor,
    IReadOnlyList<NamedRef> Projects,
    IReadOnlyList<NamedRef> Accounts);

// ── Mail participants ──────────────────────────────────────────────────────

/// <summary>
/// One sender or recipient of an email and who it is. <c>Match</c> is <c>Person</c> (matched to a person,
/// who may still be suggested), <c>SuggestedNew</c> (a person behind a notice that nobody, or several
/// people, fit) or <c>Automated</c> (a no-reply or notification address with nobody behind it).
/// </summary>
public sealed record MessageParticipantView(int Id, int MessageId, string Role, string Address, string? Name, string? Via, bool IsAutomated,
    string Match, PersonRef? Person);

public sealed record MessageParticipantsView(int MessageId, IReadOnlyList<MessageParticipantView> Participants);

// ── Projects ───────────────────────────────────────────────────────────────

public sealed record ProjectTieView(int Id, int ProjectId, string Kind, PersonRef? Person, CompanyRef? Company, DateTime CreatedAt);

/// <summary>
/// The project's free-text Company matched to a directory company by name or alias. <c>State</c> is
/// <c>None</c> (no text), <c>Matched</c> (exactly one company fits), <c>Ambiguous</c> (several fit) or
/// <c>NotFound</c>. The project's text is never changed.
/// </summary>
public sealed record ProjectCompanyMatch(string? Text, string State, CompanyRef? Company, IReadOnlyList<CompanyRef> Candidates);

public sealed record DirectoryEntryCount(int Id, string Name, string Status, int MessageCount, DateTime? LastMessageAt, bool Tied);

public sealed record ProjectDirectoryView(
    int ProjectId,
    string ProjectName,
    ProjectCompanyMatch Company,
    IReadOnlyList<ProjectTieView> Ties,
    IReadOnlyList<DirectoryEntryCount> People,
    int PeopleTotal,
    IReadOnlyList<DirectoryEntryCount> Companies,
    int CompaniesTotal);

// ── Suggestions ────────────────────────────────────────────────────────────

/// <summary>A name behind notices that no single person fits: nobody (add the person) or several (merge or rename them).</summary>
public sealed record UnmatchedNoticeName(string Name, string? Via, int MessageCount, DateTime? LastMessageAt, IReadOnlyList<PersonRef> Candidates);

/// <summary>A project Company text that no single directory company fits.</summary>
public sealed record UnmatchedProjectCompany(string Name, IReadOnlyList<NamedRef> Projects, IReadOnlyList<CompanyRef> Candidates);

public sealed record DirectorySuggestions(int SuggestedPeople, int SuggestedCompanies, IReadOnlyList<UnmatchedNoticeName> Notices,
    IReadOnlyList<UnmatchedProjectCompany> ProjectCompanies);

// ── Inputs ─────────────────────────────────────────────────────────────────

public sealed record PersonQuery(string? Search = null, string? Status = null, int? CompanyId = null, int? ProjectId = null, int? Limit = null,
    string? Cursor = null);

public sealed record PersonInput(string? Name, string? Title = null, int? CompanyId = null, IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? Addresses = null);

/// <summary>Changes to a person. Omitted values stay. Saving any change confirms the person unless <see cref="Status"/> says otherwise.</summary>
public sealed record PersonUpdate(string? Name = null, string? Title = null, int? CompanyId = null, bool ClearCompany = false,
    IReadOnlyList<string>? Aliases = null, string? Status = null);

public sealed record PersonSplit(IReadOnlyList<string>? Addresses, string? Name = null, string? Title = null);

public sealed record CompanyQuery(string? Search = null, string? Status = null, int? ProjectId = null, int? Limit = null, string? Cursor = null);

public sealed record CompanyInput(string? Name, IReadOnlyList<string>? Aliases = null, IReadOnlyList<string>? Domains = null);

/// <summary>Changes to a company. Omitted values stay; a domains list replaces the domains. Saving any change confirms it unless <see cref="Status"/> says otherwise.</summary>
public sealed record CompanyUpdate(string? Name = null, IReadOnlyList<string>? Aliases = null, IReadOnlyList<string>? Domains = null,
    string? Status = null);

public sealed record CompanySplit(IReadOnlyList<string>? Domains, string? Name = null);

public sealed record TimelineQuery(int? ProjectId = null, int? AccountId = null, int? Limit = null, string? Cursor = null);
