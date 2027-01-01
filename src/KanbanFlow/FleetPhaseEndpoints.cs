using KanbanFlow.Services;

namespace KanbanFlow;

public static class FleetPhaseEndpoints
{
    public static void MapFleetPhaseEndpoints(this WebApplication app)
    {
        app.MapPost("/api/fleet/cards/{taskId:int}/phase", async (
            int taskId, FleetPhaseWrite write, FleetPhaseEventStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.RecordAsync(taskId, write, ct)); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { error = ex.Message }); }
        });

        app.MapGet("/api/fleet/lanes/{machineId}/{laneId}", async (
            string machineId, string laneId, FleetPhaseEventStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.GetLaneAsync(machineId, laneId, ct)); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { error = ex.Message }); }
        });
    }
}
