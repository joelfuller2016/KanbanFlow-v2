using System.Globalization;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Mvc;

namespace KanbanFlow;

public static class OrchestratorDecisionEndpoints
{
    public static WebApplication MapOrchestratorDecisionEndpoints(this WebApplication app)
    {
        app.MapPost("/api/fleet/decisions", async (
            OrchestratorDecisionWrite write, [FromServices] OrchestratorDecisionStore store, CancellationToken ct) =>
        {
            try
            {
                var saved = await store.RecordAsync(write, ct);
                return Results.Created($"/api/fleet/decisions/{saved.Id}", saved);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/decisions", async (
            string? since, int? taskId, string? audience, string? status, int? limit,
            [FromServices] OrchestratorDecisionStore store, CancellationToken ct) =>
        {
            try
            {
                DateTime? sinceAt = null;
                if (!string.IsNullOrWhiteSpace(since))
                {
                    if (!DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                        throw new ValidationException("since must be an ISO 8601 timestamp.");
                    sinceAt = parsed.UtcDateTime;
                }
                return Results.Ok(new { decisions = await store.ListAsync(new(sinceAt, taskId, audience, status, limit), ct) });
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });
        return app;
    }
}
