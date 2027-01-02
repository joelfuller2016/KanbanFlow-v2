using System.ComponentModel;
using System.Text.Json;
using KanbanFlow.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for shared project memory, lane handoffs and timed card leases.
/// Same operations as the REST routes under <c>/api/projects/{id}/memory</c>,
/// <c>/api/tasks/{id}/handoffs</c> and <c>/api/tasks/{id}/lease</c>.
/// </summary>
[McpServerToolType]
public static class FleetMcpTools
{
    [McpServerTool(Name = "list_project_memory")]
    [Description("List shared project memory notes that every Claude, Codex and GSD lane can read. Current notes only unless includeSuperseded is true. Read this before starting work so you do not re-learn project context.")]
    public static async Task<object> ListProjectMemory(
        FleetProjectMemoryStore memory,
        [Description("Project id.")] int projectId,
        [Description("When true, include superseded notes.")] bool includeSuperseded = false,
        CancellationToken cancellationToken = default)
    {
        try { return new { notes = await memory.ListAsync(projectId, includeSuperseded, cancellationToken) }; }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "create_project_memory")]
    [Description("Write a shared project memory note (title + Markdown/plain content). Pass author or agentName, optional provider (Claude, Codex, GSD) and tags. Pass supersedesId to replace an earlier note without losing the chain.")]
    public static async Task<FleetMemoryNoteView> CreateProjectMemory(
        FleetProjectMemoryStore memory,
        int projectId, string title, string content,
        string? author = null, string? agentName = null, string? provider = null, string? tags = null,
        int? supersedesId = null, int? taskId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await memory.CreateAsync(projectId, new(title, content, author, agentName, provider, tags, supersedesId, taskId), cancellationToken);
        }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (KeyNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "delete_project_memory")]
    [Description("Delete a shared project memory note by id.")]
    public static async Task<object> DeleteProjectMemory(
        FleetProjectMemoryStore memory, int projectId, int noteId, string? actor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await memory.DeleteAsync(projectId, noteId, actor, cancellationToken);
            return new { deleted = true, projectId, noteId };
        }
        catch (KeyNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "list_task_handoffs")]
    [Description("Read the structured lane handoff log for a card: what was learned, changed, and linked. Call this before taking over a card from another agent.")]
    public static async Task<object> ListTaskHandoffs(
        FleetHandoffStore handoffs, int taskId, CancellationToken cancellationToken = default)
    {
        try { return new { handoffs = await handoffs.ListAsync(taskId, cancellationToken) }; }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "create_task_handoff")]
    [Description("Append a structured handoff to a card (summary, nextStep, branch, prUrl, issueUrl, status). GitHub PR and issue URLs are linked onto the card automatically.")]
    public static async Task<FleetHandoffView> CreateTaskHandoff(
        FleetHandoffStore handoffs, int taskId, string agentName, string summary,
        string? machineId = null, string? provider = null, string? nextStep = null, string? branch = null,
        string? prUrl = null, string? issueUrl = null, string? status = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await handoffs.CreateAsync(taskId, new(
                machineId, agentName, provider, summary, nextStep, branch, prUrl, issueUrl, status), cancellationToken);
        }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "get_task_lease")]
    [Description("Read the active timed lease on a card, or report that none is held.")]
    public static async Task<object> GetTaskLease(
        FleetLeaseStore leases, int taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            var lease = await leases.GetAsync(taskId, cancellationToken);
            return lease == null ? new { taskId, active = false } : new { taskId, active = true, lease };
        }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "acquire_task_lease")]
    [Description("Acquire a timed exclusive lease on a card for a machine lane. Another lane's fresh lease conflicts; an expired lease is reclaimed automatically. Re-acquiring your own lease renews it.")]
    public static async Task<FleetTaskLeaseView> AcquireTaskLease(
        FleetLeaseStore leases, int taskId, string machineId, string laneId,
        string? provider = null, int? ttlSeconds = null, CancellationToken cancellationToken = default)
    {
        try { return await leases.AcquireAsync(taskId, new(machineId, laneId, provider, ttlSeconds), cancellationToken); }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (FleetLeaseConflictException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "heartbeat_task_lease")]
    [Description("Renew a card lease you hold. Pass rateLimited=true to release the lease immediately so another lane can fail over.")]
    public static async Task<FleetLeaseHeartbeatResult> HeartbeatTaskLease(
        FleetLeaseStore leases, int taskId, string machineId, string laneId,
        string? provider = null, int? ttlSeconds = null, bool rateLimited = false,
        CancellationToken cancellationToken = default)
    {
        try { return await leases.HeartbeatAsync(taskId, new(machineId, laneId, provider, ttlSeconds, rateLimited), cancellationToken); }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (FleetLeaseConflictException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "release_task_lease")]
    [Description("Release a card lease held by the same machine and lane so another agent can pick the card up.")]
    public static async Task<object> ReleaseTaskLease(
        FleetLeaseStore leases, int taskId, string machineId, string laneId, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await leases.ReleaseAsync(taskId, new(machineId, laneId, Reason: reason), cancellationToken);
            return new { released = true, taskId, machineId, laneId };
        }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (FleetLeaseConflictException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "report_fleet_capabilities")]
    [Description("Register or heartbeat a Fleet PC/VM and persist detected CLI capabilities (claude, codex, agy) with version, status and available flags. Omitting capabilities leaves the last report unchanged.")]
    public static async Task<FleetMachineRecord> ReportFleetCapabilities(
        FleetAssignmentStore assignments, string machineId, string? displayName = null,
        FleetCliCapabilityWrite[]? capabilities = null, string[]? roles = null, string? preferredCli = null,
        CancellationToken cancellationToken = default)
    {
        try { return await assignments.HeartbeatAsync(new(machineId, displayName, capabilities, roles, preferredCli), cancellationToken); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "get_task_fleet_activity")]
    [Description("Read one card's Fleet activity: routing, active and past leases, lane handoffs, verifier rounds, and linked shared memory notes.")]
    public static async Task<FleetCardActivity> GetTaskFleetActivity(
        FleetCardActivityStore activity, int taskId, CancellationToken cancellationToken = default)
    {
        try { return await activity.GetAsync(taskId, cancellationToken); }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "record_orchestrator_decision")]
    [Description("Append an orchestrator decision (kind, summary ≤140, optional card/machine/lane, reverseAction, amountUsd for spend).")]
    public static async Task<OrchestratorDecisionView> RecordOrchestratorDecision(
        OrchestratorDecisionStore decisions, string actor, string kind, string summary,
        int? taskId = null, string? machineId = null, string? laneId = null, string? reason = null,
        bool reversible = false, string? reverseAction = null, JsonElement? reverseArgs = null, string? audience = null,
        string? recommendation = null, double? amountUsd = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await decisions.RecordAsync(new(actor, kind, taskId, machineId, laneId, summary, reason,
                reversible, reverseAction, reverseArgs, audience, recommendation, amountUsd), cancellationToken);
        }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "list_orchestrator_decisions")]
    [Description("List orchestrator decisions newest first. Optional since, taskId, audience, status and limit (default 50, max 200).")]
    public static async Task<object> ListOrchestratorDecisions(
        OrchestratorDecisionStore decisions, DateTime? since = null, int? taskId = null,
        string? audience = null, string? status = null, int? limit = null,
        CancellationToken cancellationToken = default)
    {
        try { return new { decisions = await decisions.ListAsync(new(since, taskId, audience, status, limit), cancellationToken) }; }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "get_task_fleet_routing")]
    [Description("Read a card's squad role and required CLIs, plus which registered machines are eligible to claim it.")]
    public static async Task<FleetRoutingSnapshot> GetTaskFleetRouting(
        FleetRoutingService routing, int taskId, CancellationToken cancellationToken = default)
    {
        try { return await routing.EvaluateCardAsync(taskId, cancellationToken); }
        catch (TaskNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ValidationException ex) { throw new McpException(ex.Message); }
    }
}
