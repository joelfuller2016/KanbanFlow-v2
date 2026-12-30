using KanbanFlow.Services;
using Microsoft.AspNetCore.Mvc;

namespace KanbanFlow;

public sealed record FleetQueueReorderRequest(IReadOnlyList<int>? TaskIds, string? Actor);

public sealed record FleetQueueSettingsRequest(bool? QueueOnly, int? MaxInReview, string? Actor);

public static class FleetQueueEndpoints
{
    public static WebApplication MapFleetQueueEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectId:int}/fleet-card-status", async (
            int projectId, [FromServices] FleetCardStatusService status, CancellationToken ct) =>
        {
            try { return Results.Ok(await status.ListAsync(projectId, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapGet("/api/projects/{projectId:int}/fleet-queue", async (
            int projectId, [FromServices] FleetWorkQueueStore queue, CancellationToken ct) =>
        {
            try { return Results.Ok(await queue.GetAsync(projectId, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPost("/api/projects/{projectId:int}/fleet-queue", async (
            int projectId, FleetWorkQueueAddRequest request, [FromServices] FleetWorkQueueStore queue, CancellationToken ct) =>
        {
            try { return Results.Ok(await queue.AddAsync(projectId, request, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/projects/{projectId:int}/fleet-queue/reorder", async (
            int projectId, FleetQueueReorderRequest request, [FromServices] FleetWorkQueueStore queue, CancellationToken ct) =>
        {
            try { return Results.Ok(await queue.ReorderAsync(projectId, request.TaskIds ?? [], request.Actor, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapDelete("/api/projects/{projectId:int}/fleet-queue/{taskId:int}", async (
            int projectId, int taskId, string? actor, [FromServices] FleetWorkQueueStore queue, CancellationToken ct) =>
        {
            try { return Results.Ok(await queue.RemoveAsync(projectId, taskId, actor, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPut("/api/projects/{projectId:int}/fleet-queue/settings", async (
            int projectId, FleetQueueSettingsRequest request, [FromServices] FleetWorkQueueStore queue, CancellationToken ct) =>
        {
            try { return Results.Ok(await queue.SetSettingsAsync(projectId, request.QueueOnly, request.MaxInReview, request.Actor, ct)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/next", async (
            FleetNextRequest request, [FromServices] FleetWorkQueueService queue, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var outcome = await queue.NextAsync(request, ct);
                if (outcome.Result is null)
                {
                    if (!string.IsNullOrWhiteSpace(outcome.Reason))
                        http.Response.Headers["X-Fleet-Queue-Reason"] = outcome.Reason;
                    return Results.NoContent();
                }
                return Results.Ok(outcome.Result);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (FleetLeaseConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.Holder });
            }
            catch (TaskClaimConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.ClaimedBy, ex.ClaimedBy, ex.ClaimedAt });
            }
            catch (DefinitionOfReadyNotMetException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        return app;
    }
}
