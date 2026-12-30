using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed class FleetHandoffStore(
    IDbContextFactory<AppDbContext> factory,
    ITaskResourceService resources,
    ITaskService tasks)
{
    public async Task<IReadOnlyList<FleetHandoffView>> ListAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        var rows = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => h.TaskId == taskId)
            .OrderBy(h => h.CreatedAt).ThenBy(h => h.Id)
            .ToListAsync(ct);
        return rows.Select(ToView).ToArray();
    }

    public async Task<FleetHandoffView> CreateAsync(int taskId, FleetHandoffWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var agentName = FleetCoordination.RequireText(write.AgentName, "Agent name", 200);
        var summary = FleetCoordination.RequireAuthoredText(write.Summary, "Summary", 20_000);
        var nextStep = FleetCoordination.OptionalAuthoredText(write.NextStep, "Next step", 8_000);
        var branch = FleetCoordination.OptionalText(write.Branch, "Branch", 200);
        var status = FleetCoordination.OptionalText(write.Status, "Status", 80);
        var provider = FleetCoordination.NormalizeProvider(write.Provider);
        var prUrl = FleetCoordination.NormalizeGitHubUrl(write.PrUrl, "PR URL");
        var issueUrl = FleetCoordination.NormalizeGitHubUrl(write.IssueUrl, "Issue URL");
        string? machineId = null;
        if (!string.IsNullOrWhiteSpace(write.MachineId))
            machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);

        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        var packet = write.Packet;
        string? worktree = null, testsRun = null, whatsLeft = null, risks = null, howToVerify = null, driveNotes = null, stage = null, outcome = null, environment = null;
        if (packet)
        {
            prUrl = FleetCoordination.NormalizeGitHubPrUrl(write.PrUrl);
            branch = FleetCoordination.RequireText(write.Branch, "Branch", 200);
            worktree = FleetCoordination.RequireText(write.WorktreePath, "Worktree path", 500);
            if (machineId is null)
                throw new ValidationException("machineId is required on a handoff packet.");
            testsRun = FleetCoordination.RequireAuthoredText(write.TestsRun, "Tests run", 20_000);
            whatsLeft = FleetCoordination.RequireAuthoredText(write.WhatsLeft, "What's left", 8_000);
            risks = FleetCoordination.RequireAuthoredText(write.Risks, "Risks", 8_000);
            howToVerify = FleetCoordination.RequireAuthoredText(write.HowToVerify, "How to verify", 8_000);
            driveNotes = FleetCoordination.NormalizeDriveNotesUrl(write.DriveNotesUrl);
            stage = string.IsNullOrWhiteSpace(write.Stage) ? null : write.Stage.Trim().ToLowerInvariant();
            outcome = FleetCoordination.OptionalText(write.Outcome, "Outcome", 40);
            environment = FleetCoordination.OptionalText(write.Environment, "Environment", 40);
        }

        var handoff = new FleetTaskHandoff
        {
            TaskId = taskId,
            MachineId = machineId,
            AgentName = agentName,
            Provider = provider,
            Summary = summary,
            NextStep = nextStep,
            Branch = branch,
            PrUrl = prUrl,
            IssueUrl = issueUrl,
            Status = status,
            CreatedAt = DateTime.UtcNow,
            WorktreePath = worktree,
            TestsRun = testsRun,
            WhatsLeft = whatsLeft,
            Risks = risks,
            HowToVerify = howToVerify,
            DriveNotesUrl = driveNotes,
            Stage = stage,
            Outcome = outcome,
            Environment = environment,
            Packet = packet
        };
        db.FleetTaskHandoffs.Add(handoff);
        await db.SaveChangesWithAuditAsync(agentName, ct);

        await LinkIfMissingAsync(db, taskId, prUrl, "Pull request", agentName, ct);
        await LinkIfMissingAsync(db, taskId, issueUrl, "Issue", agentName, ct);

        var comment = summary;
        if (!string.IsNullOrWhiteSpace(nextStep)) comment += $"\n\nNext: {nextStep}";
        if (!string.IsNullOrWhiteSpace(branch)) comment += $"\nBranch: {branch}";
        if (!string.IsNullOrWhiteSpace(prUrl)) comment += $"\nPR: {prUrl}";
        if (!string.IsNullOrWhiteSpace(issueUrl)) comment += $"\nIssue: {issueUrl}";
        if (!string.IsNullOrWhiteSpace(worktree)) comment += $"\nWorktree: {worktree}";
        if (!string.IsNullOrWhiteSpace(testsRun)) comment += $"\nTests: {testsRun}";
        if (!string.IsNullOrWhiteSpace(whatsLeft)) comment += $"\nWhat's left: {whatsLeft}";
        if (!string.IsNullOrWhiteSpace(risks)) comment += $"\nRisks: {risks}";
        if (!string.IsNullOrWhiteSpace(howToVerify)) comment += $"\nHow to verify: {howToVerify}";
        if (!string.IsNullOrWhiteSpace(driveNotes)) comment += $"\nDrive notes: {driveNotes}";
        await tasks.AddCommentAsync(taskId, comment, agentName, CommentType.Handoff, agentName, ct);

        return ToView(handoff);
    }

    private async Task LinkIfMissingAsync(
        AppDbContext db, int taskId, string? url, string title, string actor, CancellationToken ct)
    {
        if (url == null) return;
        var absolute = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : url;
        var exists = await db.TaskAttachments.AsNoTracking()
            .AnyAsync(a => a.TaskItemId == taskId && (a.SourceUrl == url || a.SourceUrl == absolute), ct);
        if (exists) return;
        await resources.AddLinkAsync(taskId, url, title, "Linked from a fleet lane handoff.", actor, ct);
    }

    private static FleetHandoffView ToView(FleetTaskHandoff handoff) =>
        new(handoff.Id, handoff.TaskId, handoff.MachineId, handoff.AgentName, handoff.Provider,
            handoff.Summary, handoff.NextStep, handoff.Branch, handoff.PrUrl, handoff.IssueUrl,
            handoff.Status, handoff.CreatedAt, handoff.WorktreePath, handoff.TestsRun, handoff.WhatsLeft,
            handoff.Risks, handoff.HowToVerify, handoff.DriveNotesUrl, handoff.Stage, handoff.Outcome,
            handoff.Environment, handoff.Packet);
}
