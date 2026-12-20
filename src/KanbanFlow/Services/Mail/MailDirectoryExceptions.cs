namespace KanbanFlow.Services.Mail;

public sealed class PersonNotFoundException(int personId) : Exception($"Person {personId} not found.")
{
    public int PersonId { get; } = personId;
}

public sealed class CompanyNotFoundException(int companyId) : Exception($"Company {companyId} not found.")
{
    public int CompanyId { get; } = companyId;
}

public sealed class ProjectTieNotFoundException(int projectId, int tieId) : Exception($"Tie {tieId} not found on project {projectId}.")
{
    public int ProjectId { get; } = projectId;
    public int TieId { get; } = tieId;
}

/// <summary>A match of the stored mail is already running; the caller should wait and try again.</summary>
public sealed class MailDirectoryBusyException(string message = "Matching of the stored mail is already running. Try again when it finishes.")
    : Exception(message);
