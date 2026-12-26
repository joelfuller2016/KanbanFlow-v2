using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow;

public sealed record FleetAssignmentWriteRequest(
    string? MachineId, int ProjectId, int? MaxLanes, int? Priority,
    IReadOnlyList<string>? Providers, bool? Enabled,
    IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

public sealed record FleetAssignmentsPutRequest(
    IReadOnlyList<FleetAssignmentWriteRequest>? Assignments, bool Replace = false);

public sealed record FleetMachineAssignmentWriteRequest(
    int ProjectId, int? MaxLanes, int? Priority, IReadOnlyList<string>? Providers, bool? Enabled,
    IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

public sealed record FleetMachineAssignmentsPutRequest(
    IReadOnlyList<FleetMachineAssignmentWriteRequest>? Assignments);

public sealed record FleetMemoryWriteRequest(
    string? Title, string? Content, string? Author, string? AgentName, string? Provider, string? Tags, int? SupersedesId,
    int? TaskId = null);

public sealed record FleetCapabilityHeartbeatRequest(
    string? MachineId, string? DisplayName, IReadOnlyList<FleetCliCapabilityWrite>? Capabilities,
    IReadOnlyList<string>? Roles, string? PreferredCli);

public sealed record FleetHandoffWriteRequest(
    string? MachineId, string? AgentName, string? Provider, string? Summary, string? NextStep,
    string? Branch, string? PrUrl, string? IssueUrl, string? Status);

public sealed record FleetLeaseWriteRequest(
    string? MachineId, string? LaneId, string? Provider, int? TtlSeconds, bool RateLimited = false);

public static class FleetEndpoints
{
    public static WebApplication MapFleetEndpoints(this WebApplication app)
    {
        app.MapGet("/api/fleet/live", async ([FromServices] FleetLiveService live, CancellationToken ct) =>
            Results.Ok(await live.GetAsync(ct)));

        app.MapGet("/api/fleet/assignments", async (
            int? projectId, string? machineId, string? role, string? capability,
            [FromServices] FleetRoutingService routing, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(new { assignments = await routing.FilterAssignmentsAsync(projectId, machineId, role, capability, ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/heartbeat", async (
            JsonElement body, HttpContext http, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                // PC workers send machineName metrics; Fleet runners send machineId capabilities.
                // One route keeps both contracts after the Phase 3 merge.
                var hasMachineName = HasText(body, "machineName");
                var hasMachineId = HasProperty(body, "machineId");
                if (!hasMachineName && !hasMachineId)
                    throw new ValidationException("machineName or machineId is required.");

                object? worker = null;
                object? machine = null;
                if (hasMachineName)
                    worker = await RecordPcHeartbeatAsync(body, http, ct);
                if (hasMachineId)
                {
                    var request = body.Deserialize<FleetCapabilityHeartbeatRequest>(HeartbeatJson)
                        ?? throw new ValidationException("Heartbeat body is required.");
                    var store = new FleetAssignmentStore(factory);
                    machine = await store.HeartbeatAsync(new(
                        request.MachineId ?? "", request.DisplayName, request.Capabilities, request.Roles, request.PreferredCli), ct);
                }

                if (worker is not null && machine is null) return Results.Ok(worker);
                if (machine is not null && worker is null) return Results.Ok(machine);
                return Results.Ok(new { heartbeat = worker, machine });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (JsonException) { return Results.UnprocessableEntity(new { message = "Heartbeat body is not valid JSON." }); }
        });

        app.MapGet("/api/fleet/machines/{machineId}/capabilities", async (
            string machineId, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                var machine = await store.GetMachineAsync(machineId, ct);
                return machine == null
                    ? Results.NotFound(new { message = $"Machine {machineId} was not found." })
                    : Results.Ok(machine);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/machines/{machineId}/heartbeat", async (
            string machineId, FleetCapabilityHeartbeatRequest request, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                var saved = await store.HeartbeatAsync(new(
                    machineId, request.DisplayName, request.Capabilities, request.Roles, request.PreferredCli), ct);
                return Results.Ok(saved);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPut("/api/fleet/assignments", async (
            FleetAssignmentsPutRequest request, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                var writes = (request.Assignments ?? []).Select(row => ToWrite(row)).ToArray();
                if (request.Replace)
                    return Results.Ok(new { assignments = await store.ReplaceAllAsync(writes, ct) });
                return Results.Ok(new { assignments = await store.UpsertManyAsync(writes, ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/assignments", async (
            FleetAssignmentWriteRequest request, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                var saved = await store.UpsertAsync(ToWrite(request), ct);
                return Results.Created($"/api/fleet/assignments/{saved.Id}", saved);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/assignments/{id:int}", async (
            int id, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            var store = new FleetAssignmentStore(factory);
            var assignment = await store.GetAsync(id, ct);
            return assignment == null
                ? Results.NotFound(new { message = $"Assignment {id} was not found." })
                : Results.Ok(assignment);
        });

        app.MapPut("/api/fleet/assignments/{id:int}", async (
            int id, FleetAssignmentWriteRequest request, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                return Results.Ok(await store.UpdateAsync(id, ToWrite(request, requireMachine: false), ct));
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapDelete("/api/fleet/assignments/{id:int}", async (
            int id, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                await store.DeleteAsync(id, ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/machines/{machineId}/assignments", async (
            string machineId, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                return Results.Ok(new { assignments = await store.ListAsync(machineId: machineId, ct: ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPut("/api/fleet/machines/{machineId}/assignments", async (
            string machineId, FleetMachineAssignmentsPutRequest request,
            IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                var writes = (request.Assignments ?? []).Select(row => new FleetAssignmentWrite(
                    machineId, row.ProjectId, row.MaxLanes ?? 1, row.Priority ?? 0, row.Providers, row.Enabled ?? true,
                    row.Roles, row.PreferredCli)).ToArray();
                return Results.Ok(new { assignments = await store.ReplaceMachineAsync(machineId, writes, ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/projects/{projectId:int}/memory", async (
            int projectId, bool? includeSuperseded, [FromServices] FleetProjectMemoryStore memory, CancellationToken ct) =>
        {
            try { return Results.Ok(new { notes = await memory.ListAsync(projectId, includeSuperseded == true, ct) }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/projects/{projectId:int}/memory", async (
            int projectId, FleetMemoryWriteRequest request, [FromServices] FleetProjectMemoryStore memory, CancellationToken ct) =>
        {
            try
            {
                var saved = await memory.CreateAsync(projectId, new(
                    request.Title ?? "", request.Content ?? "", request.Author, request.AgentName,
                    request.Provider, request.Tags, request.SupersedesId, request.TaskId), ct);
                return Results.Created($"/api/projects/{projectId}/memory/{saved.Id}", saved);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapDelete("/api/projects/{projectId:int}/memory/{noteId:int}", async (
            int projectId, int noteId, string? actor, [FromServices] FleetProjectMemoryStore memory, CancellationToken ct) =>
        {
            try
            {
                await memory.DeleteAsync(projectId, noteId, actor, ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/tasks/{taskId:int}/fleet-activity", async (
            int taskId, [FromServices] FleetCardActivityStore activity, CancellationToken ct) =>
        {
            try { return Results.Ok(await activity.GetAsync(taskId, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapGet("/api/tasks/{taskId:int}/fleet-routing", async (
            int taskId, [FromServices] FleetRoutingService routing, CancellationToken ct) =>
        {
            try { return Results.Ok(await routing.EvaluateCardAsync(taskId, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/tasks/{taskId:int}/handoffs", async (
            int taskId, [FromServices] FleetHandoffStore handoffs, CancellationToken ct) =>
        {
            try { return Results.Ok(new { handoffs = await handoffs.ListAsync(taskId, ct) }); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPost("/api/tasks/{taskId:int}/handoffs", async (
            int taskId, FleetHandoffWriteRequest request, [FromServices] FleetHandoffStore handoffs, CancellationToken ct) =>
        {
            try
            {
                var saved = await handoffs.CreateAsync(taskId, new(
                    request.MachineId, request.AgentName ?? "", request.Provider, request.Summary ?? "",
                    request.NextStep, request.Branch, request.PrUrl, request.IssueUrl, request.Status), ct);
                return Results.Created($"/api/tasks/{taskId}/handoffs/{saved.Id}", saved);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/tasks/{taskId:int}/lease", async (
            int taskId, [FromServices] FleetLeaseStore leases, CancellationToken ct) =>
        {
            try
            {
                var lease = await leases.GetAsync(taskId, ct);
                return lease == null
                    ? Results.NotFound(new { message = $"Task {taskId} has no active lease." })
                    : Results.Ok(lease);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPost("/api/tasks/{taskId:int}/lease", async (
            int taskId, HttpRequest http, IServiceProvider services, CancellationToken ct) =>
            await DispatchLeaseWriteAsync(taskId, http, services, heartbeat: false, ct));

        app.MapPost("/api/tasks/{taskId:int}/lease/heartbeat", async (
            int taskId, HttpRequest http, IServiceProvider services, CancellationToken ct) =>
            await DispatchLeaseWriteAsync(taskId, http, services, heartbeat: true, ct));

        app.MapDelete("/api/tasks/{taskId:int}/lease", async (
            int taskId, string? machineId, string? laneId, [FromServices] FleetLeaseStore leases, CancellationToken ct) =>
        {
            try
            {
                await leases.ReleaseAsync(taskId, new(machineId ?? "", laneId ?? ""), ct);
                return Results.NoContent();
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (FleetLeaseConflictException ex) { return Conflict(ex); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        return app;
    }

    private static readonly JsonSerializerOptions LeaseJson = new(JsonSerializerDefaults.Web);

    private static async Task<IResult> DispatchLeaseWriteAsync(
        int taskId, HttpRequest http, IServiceProvider services, bool heartbeat, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(http.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return Results.UnprocessableEntity(new { message = "Lease body must be JSON." });
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Results.UnprocessableEntity(new { message = "Lease body must be a JSON object." });

            var hasFleet = HasText(root, "machineId") || HasText(root, "laneId");
            var hasWorker = HasText(root, "actor");
            if (hasFleet && hasWorker)
            {
                return Results.UnprocessableEntity(new
                {
                    message = "Send either a lane lease (machineId/laneId) or a worker lease (actor), not both."
                });
            }

            if (hasFleet)
            {
                var request = root.Deserialize<FleetLeaseWriteRequest>(LeaseJson) ?? new(null, null, null, null);
                var leases = services.GetRequiredService<FleetLeaseStore>();
                try
                {
                    return heartbeat
                        ? Results.Ok(await leases.HeartbeatAsync(taskId, ToLease(request), ct))
                        : Results.Ok(await leases.AcquireAsync(taskId, ToLease(request), ct));
                }
                catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
                catch (FleetLeaseConflictException ex) { return Conflict(ex); }
                catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            }

            if (hasWorker)
            {
                var worker = services.GetService<WorkerLeaseService>();
                if (worker is null)
                {
                    return Results.UnprocessableEntity(new
                    {
                        message = "Worker leases require the Fleet worker services."
                    });
                }

                var dto = root.Deserialize<FleetWorkerEndpoints.LeaseDto>(LeaseJson) ?? new(null, null);
                try
                {
                    var state = heartbeat
                        ? await worker.HeartbeatAsync(taskId, dto.Actor ?? "", dto.LogLines, ct)
                        : await worker.AcquireAsync(taskId, dto.Actor ?? "", dto.LogLines, ct);
                    return Results.Ok(state);
                }
                catch (TaskNotFoundException) { return Results.NotFound(new { message = $"Task {taskId} not found." }); }
                catch (TaskClaimConflictException ex)
                {
                    return Results.Conflict(new { message = ex.Message, ex.ClaimedBy, ex.ClaimedAt });
                }
                catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
                catch (DefinitionOfReadyNotMetException ex)
                {
                    return Results.UnprocessableEntity(new { message = ex.Message });
                }
            }

            return Results.UnprocessableEntity(new
            {
                message = "Lease requires machineId and laneId, or actor."
            });
        }
    }

    private static readonly JsonSerializerOptions HeartbeatJson = new(JsonSerializerDefaults.Web);

    private static async Task<object> RecordPcHeartbeatAsync(JsonElement body, HttpContext http, CancellationToken ct)
    {
        var store = http.RequestServices.GetService<FleetHeartbeatStore>()
            ?? throw new ValidationException("PC heartbeat store is not available.");
        var dto = body.Deserialize<FleetHeartbeatRequest>(HeartbeatJson)
            ?? throw new ValidationException("Heartbeat body is required.");
        var row = await store.RecordAsync(dto, ct);
        WorkerLeaseState? lease = null;
        var leases = http.RequestServices.GetService<WorkerLeaseService>();
        if (leases is not null && row.CardId is int cardId && !string.IsNullOrWhiteSpace(row.Actor ?? dto.Actor))
        {
            try
            {
                lease = await leases.HeartbeatAsync(cardId, row.Actor ?? dto.Actor!, dto.LogLines, ct);
            }
            catch (Exception ex) when (ex is TaskClaimConflictException or ValidationException or TaskNotFoundException)
            {
                // Machine telemetry still lands when the card lease is missing or held elsewhere.
            }
        }

        return new
        {
            row.MachineName,
            row.CpuPercent,
            row.FreeRamGiB,
            row.FreeDiskGiB,
            row.ClaudeProcesses,
            row.CodexProcesses,
            row.WorktreeBranch,
            row.CardId,
            row.Actor,
            row.RateLimited,
            row.EngineStatus,
            receivedAt = row.ReceivedAt,
            lease
        };
    }

    private static bool HasProperty(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool HasText(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            return property.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(property.Value.GetString());
        }

        return false;
    }

    private static IResult Conflict(FleetLeaseConflictException ex) =>
        Results.Conflict(new
        {
            message = ex.Message,
            holder = ex.Holder
        });

    private static FleetLeaseWrite ToLease(FleetLeaseWriteRequest request) =>
        new(request.MachineId ?? "", request.LaneId ?? "", request.Provider, request.TtlSeconds, request.RateLimited);

    private static FleetAssignmentWrite ToWrite(FleetAssignmentWriteRequest request, bool requireMachine = true)
    {
        if (requireMachine && string.IsNullOrWhiteSpace(request.MachineId))
            throw new ValidationException("Select a Fleet PC or VM.");
        return new(request.MachineId ?? "", request.ProjectId, request.MaxLanes ?? 1, request.Priority ?? 0,
            request.Providers, request.Enabled ?? true, request.Roles, request.PreferredCli);
    }
}
