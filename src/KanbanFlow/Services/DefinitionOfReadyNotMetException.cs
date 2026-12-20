using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Thrown when a task transitions from <see cref="WorkStatus.Backlog"/> or <see cref="WorkStatus.Todo"/>
/// into <see cref="WorkStatus.InProgress"/> under <see cref="ReadinessPolicy.Enforce"/> or
/// <see cref="ReadinessPolicy.EnforceWithApproval"/> while readiness requirements are unmet,
/// and no <c>overrideReason</c> was supplied.
/// </summary>
public sealed class DefinitionOfReadyNotMetException : InvalidOperationException
{
    public int TaskId { get; }
    public ReadinessPolicy Policy { get; }
    public TaskReadinessResult Readiness { get; }
    public IReadOnlyList<string> Missing => Readiness.Missing;
    public int UnmetCount => Readiness.UnmetCount;

    public DefinitionOfReadyNotMetException(int taskId, string taskName, TaskReadinessResult readiness)
        : base(BuildMessage(taskId, taskName, readiness))
    {
        TaskId = taskId;
        Policy = readiness.Policy;
        Readiness = readiness;
    }

    private static string BuildMessage(int taskId, string taskName, TaskReadinessResult readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        var missingCsv = string.Join(", ", readiness.Missing);
        return $"Cannot start task #{taskId} ('{taskName}') until readiness requirements are met (missing: {missingCsv}). Provide overrideReason to bypass.";
    }
}
