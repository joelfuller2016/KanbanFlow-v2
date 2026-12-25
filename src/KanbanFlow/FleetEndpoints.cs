using KanbanFlow.Data;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow;

public sealed record FleetAssignmentWriteRequest(
    string? MachineId, int ProjectId, int? MaxLanes, int? Priority,
    IReadOnlyList<string>? Providers, bool? Enabled);

public sealed record FleetAssignmentsPutRequest(
    IReadOnlyList<FleetAssignmentWriteRequest>? Assignments, bool Replace = false);

public sealed record FleetMachineAssignmentWriteRequest(
    int ProjectId, int? MaxLanes, int? Priority, IReadOnlyList<string>? Providers, bool? Enabled);

public sealed record FleetMachineAssignmentsPutRequest(
    IReadOnlyList<FleetMachineAssignmentWriteRequest>? Assignments);

public static class FleetEndpoints
{
    public static WebApplication MapFleetEndpoints(this WebApplication app)
    {
        app.MapGet("/api/fleet/live", async (
            IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            var live = new FleetLiveService(factory, new FleetAssignmentStore(factory));
            return Results.Ok(await live.GetAsync(ct));
        });

        app.MapGet("/api/fleet/assignments", async (
            int? projectId, string? machineId, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                var store = new FleetAssignmentStore(factory);
                return Results.Ok(new { assignments = await store.ListAsync(projectId, machineId, ct) });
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
                var saved = new List<FleetAssignment>();
                foreach (var write in writes) saved.Add(await store.UpsertAsync(write, ct));
                return Results.Ok(new { assignments = saved });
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
                    machineId, row.ProjectId, row.MaxLanes ?? 1, row.Priority ?? 0, row.Providers, row.Enabled ?? true)).ToArray();
                return Results.Ok(new { assignments = await store.ReplaceMachineAsync(machineId, writes, ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        return app;
    }

    private static FleetAssignmentWrite ToWrite(FleetAssignmentWriteRequest request, bool requireMachine = true)
    {
        if (requireMachine && string.IsNullOrWhiteSpace(request.MachineId))
            throw new ValidationException("Select a Fleet PC or VM.");
        return new(request.MachineId ?? "", request.ProjectId, request.MaxLanes ?? 1, request.Priority ?? 0,
            request.Providers, request.Enabled ?? true);
    }
}
