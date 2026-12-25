namespace KanbanFlow.Services;

public static class GsdLinks
{
    public static IReadOnlyList<string> Models { get; } = Array.AsReadOnly(
        new[] { "haiku", "sonnet", "opus", "codex", "gemini", "ollama" });

    private const string Dashboard = "https://gsd.heystack.studio/#";
    public static string Fleet(int projectId, int? taskId = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        if (taskId is <= 0) throw new ArgumentOutOfRangeException(nameof(taskId));
        const string host = "https://toriesdesktop-1.tail85d2f2.ts.net:8445/";
        var scope = taskId.HasValue ? $"?project={projectId}&task={taskId}" :
            projectId == 51 ? "" : $"?project={projectId}";
        return $"{host}{scope}#gsd";
    }

    public static string Import(int projectId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        return $"{Dashboard}kanban/{projectId}";
    }

    private static string PlanView(string plan, string view) =>
        $"{Dashboard}project/{Uri.EscapeDataString(plan)}/{view}";
    public static string Manager(string planId) => PlanView(planId, "manager");
    public static string RunMap(string planId) => PlanView(planId, "map");
    public static string Launch(string planId) => PlanView(planId, "plan");
    public static string Connections(string planId) => PlanView(planId, "connections");
}
