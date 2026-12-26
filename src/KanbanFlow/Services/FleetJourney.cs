using System.Text.RegularExpressions;
using KanbanFlow.Models;

namespace KanbanFlow.Services;

public sealed record FleetCard(TaskItem Task, string Reason, bool Ready, bool Claimed, bool Linked, bool Recent)
{
    public bool Assigned => Task.Status != WorkStatus.Done && !string.IsNullOrWhiteSpace(Task.Assignee);
    public bool Blocked => Task.Status == WorkStatus.Todo && !Ready && !Claimed && !Recent;
}

/// <summary>
/// Read-only guidance for the unfiltered board. Ready means a candidate for the plan.
/// Dispatch still checks ownership, capacity, dependencies and the saved version.
/// </summary>
public sealed record FleetJourney(
    int Step, string Title, string Guidance, IReadOnlyList<FleetCard> Cards, FleetCard? Next, TeamSnapshot? Snapshot)
{
    public int Total => Cards.Count;
    public int Done => Cards.Count(c => c.Task.Status == WorkStatus.Done);
    public int Backlog => Cards.Count(c => c.Task.Status == WorkStatus.Backlog);
    public int Ready => Cards.Count(c => c.Ready);
    public int Blocked => Cards.Count(c => c.Blocked);
    public int InProgress => Cards.Count(c => c.Task.Status == WorkStatus.InProgress);
    public int Review => Cards.Count(c => c.Task.Status == WorkStatus.Review);
    public int Claimed => Cards.Count(c => c.Claimed);
    public int Assigned => Cards.Count(c => c.Assigned);
    public int Recent => Cards.Count(c => c.Recent);
    public bool Complete => Total > 0 && Done == Total;
    public string? PlanId => Snapshot?.PlanId;
    public string? RunStatus => Snapshot?.RunStatus;

    public static string? PinnedModel(string? name)
    {
        if (name is not { Length: <= 200 } || !name.StartsWith("GSD · ", StringComparison.Ordinal)) return null;
        var pin = Regex.Match(name, @"\AGSD · ([A-Za-z0-9_-]{1,60})(?: @ [A-Za-z0-9_.-]{1,100})?\z");
        if (!pin.Success) return null;
        var profile = pin.Groups[1].Value;
        return GsdLinks.Models.FirstOrDefault(m => string.Equals(m, profile, StringComparison.OrdinalIgnoreCase)) ?? profile;
    }

    public static bool IsGsdAssignee(string? name) => PinnedModel(name) is string model && GsdLinks.Models.Contains(model);

    public static FleetJourney Build(Project? project,
        IReadOnlyDictionary<int, TaskReadinessResult>? readiness = null, TeamSnapshot? snapshot = null,
        TimeSpan? claimTtl = null, DateTimeOffset? now = null)
    {
        if (project is not { Id: > 0 })
            return new(1, "Choose a project", "Start with an idea or open an existing board.", [], null, null);

        var at = now ?? DateTimeOffset.UtcNow;
        var feed = Scope(snapshot, project.Id, at);
        var tasks = project.Features.Where(f => f.ProjectId == project.Id)
            .SelectMany(f => f.Tasks.Where(t => t.FeatureId == f.Id))
            .OrderByDescending(t => t.Priority).ThenBy(t => t.CompletionOrder ?? double.MaxValue)
            .ThenBy(t => t.SortOrder).ThenBy(t => t.Id).ToArray();
        var byId = tasks.ToDictionary(t => t.Id);
        readiness ??= TaskReadinessEvaluator.EvaluateProject(project.ReadinessPolicy, tasks);
        var cards = tasks.Select(t => Describe(t, project.Id, byId, readiness.GetValueOrDefault(t.Id),
            feed, at, claimTtl ?? ClaimPolicy.DefaultTtl)).ToArray();

        FleetJourney Show(int step, string title, string guidance, FleetCard? next = null) =>
            new(step, title, guidance, cards, next, feed);

        if (cards.Length == 0)
            return Show(2, "Describe the first task", "Add a card with the outcome and how you’ll check it.");
        if (cards.All(c => c.Task.Status == WorkStatus.Done))
            return Show(5, "All cards are done", "Review the results or add the next request.");

        var linked = cards.FirstOrDefault(c => c.Linked && c.Task.Status != WorkStatus.Done);
        var active = cards.FirstOrDefault(c => c.Recent) ??
            cards.FirstOrDefault(c => c.Task.Status == WorkStatus.InProgress || c.Claimed);
        if (feed?.RunStatus == "running")
            return Show(4, "Follow the run", "Check the latest turn and worker activity in the run map.", active is { Linked: true } ? active : linked);
        if (feed?.RunStatus is "blocked" or "paused" or "interrupted")
            return Show(4, "Check the stopped run", "Inspect the last result before resuming or reassigning work.", active is { Linked: true } ? active : linked);
        if (cards.FirstOrDefault(c => c.Task.Status == WorkStatus.Review) is { } review)
            return Show(5, "Review the results", review.Reason, review);
        if (active != null)
            return Show(4, "Check work in progress", active.Reason, active);
        if (feed?.RunStatus == "complete" && linked != null)
            return Show(5, "Check the completed run", "Compare the evidence with the original request before closing cards.", linked);

        var candidate = cards.FirstOrDefault(c => c.Ready && c.Linked) ?? cards.FirstOrDefault(c => c.Ready);
        if (candidate == null)
        {
            var fix = cards.FirstOrDefault(c => c.Blocked) ?? cards.First(c => c.Task.Status != WorkStatus.Done);
            return Show(2, "Prepare the next card", fix.Reason, fix);
        }
        if (feed is { RunStatus: "ready", PartialBoard: false } && candidate.Linked)
        {
            if (cards.FirstOrDefault(c => c.Linked && c.Blocked) is { } hold)
                return Show(2, "Resolve the hold", hold.Reason, hold);
            return feed.Staged == true
                ? Show(4, "Review the start request", "Confirm the computer, checks and call limit before starting the team.", candidate)
                : Show(4, "Prepare the coordinator", "Check that a paired computer has staged the approved plan.", candidate);
        }
        if (feed?.PlanIssue == "Competing plans")
            return Show(3, "Resolve competing plans", "Confirm which GSD plan owns this board before assigning work.", candidate);
        if (feed?.PartialBoard == true || feed?.PlanId != null && !candidate.Linked)
            return Show(3, "Check the selected cards", "Verify the plan includes this card before assigning a computer.", candidate);
        return Show(3, "Choose a computer and AI", "Check availability and review the worker and reviewer for each card.", candidate);
    }

    // TeamMapFeed validates the project and timestamps on each poll. Never reuse a
    // previous project's snapshot while a new board loads, or a poll that has aged out.
    private static TeamSnapshot? Scope(TeamSnapshot? feed, int projectId, DateTimeOffset now)
    {
        if (feed == null || feed.ProjectId != projectId || !feed.BoardOk ||
            (now - feed.At).TotalSeconds is < -5 or > 30 ||
            feed.BoardAt is { } board && (now - board).TotalSeconds is < -5 or > 30)
            return null;
        if (feed.RunOk && feed.PlanIssue == null && feed.PlanId is { Length: 12 } plan &&
            Regex.IsMatch(plan, @"\A[a-f0-9]{8}-[a-f0-9]{3}\z") &&
            (feed.RunStatus is "draft" or "ready" or "paused" or "interrupted" or "blocked" or "complete" ||
                feed.RunStatus == "running" && feed.Attempt > 0) &&
            (feed.ProjectedAt == null || (now - feed.ProjectedAt.Value).TotalSeconds is >= -5 and <= 90))
            return feed;
        return feed with { RunOk = false, PlanId = null, RunStatus = null, Staged = null, Tickets = new Dictionary<int, TeamTicketInfo>() };
    }

    private static FleetCard Describe(TaskItem task, int projectId, IReadOnlyDictionary<int, TaskItem> tasks,
        TaskReadinessResult? readiness, TeamSnapshot? feed, DateTimeOffset now, TimeSpan ttl)
    {
        var ticket = feed?.Tickets.GetValueOrDefault(task.Id);
        if (ticket == null || ticket.TaskId != task.Id || string.IsNullOrEmpty(ticket.GsdTask)) ticket = null;
        var recent = task.Status != WorkStatus.Done && feed?.RunStatus == "running" &&
            ticket is { Recent: true, TurnAt: { } turn } &&
            (now - turn).TotalSeconds is >= 0 and < 30;
        var claimed = task.Status != WorkStatus.Done &&
            ClaimPolicy.IsActiveClaim(task.ClaimedBy, task.ClaimedAt, now.UtcDateTime, ttl);
        FleetCard Card(string reason, bool ready = false) => new(task, reason, ready, claimed, ticket != null, recent);

        if (task.Status == WorkStatus.Done) return Card("Done");
        if (task.WorkerBlocked) return Card("Blocked after repeated worker stalls. Read the last worker log on the card.");
        if (task.Status == WorkStatus.Review) return Card("Check the changes and test results against the acceptance criteria.");
        if (recent) return Card("A recent AI turn was recorded. Check its progress in the run map.");
        if (claimed) return Card("Reserved on the board. Check with the owner before reassigning.");
        if (task.ClaimedBy != null || task.ClaimedAt != null)
            return Card("Check the expired or incomplete claim before reassigning.");
        if (task.Status == WorkStatus.InProgress) return Card("Confirm who is working on this card. No recent AI turn is visible.");
        if (task.Status != WorkStatus.Todo) return Card("Confirm the scope and move this card to To Do.");
        foreach (var edge in task.Dependencies)
            if (edge.ProjectId != projectId || !tasks.TryGetValue(edge.DependsOnTaskItemId, out var dependency) ||
                dependency.Status != WorkStatus.Done)
                return Card($"Resolve dependency #{edge.DependsOnTaskItemId} first.");
        if (readiness?.IsReady != true)
            return Card(readiness?.Checks.FirstOrDefault(c => !c.Passed)?.Detail ?? "Check this card’s readiness.");
        if (!string.IsNullOrEmpty(task.Assignee) && !IsGsdAssignee(task.Assignee))
            return Card("Confirm the existing owner before assigning an AI worker.");
        if (ticket?.Held == true || StationLogic.Failed(ticket))
            return Card("Inspect the hold or last failed turn in GSD Manager.");
        return Card("Ready for planning", ready: true);
    }
}
