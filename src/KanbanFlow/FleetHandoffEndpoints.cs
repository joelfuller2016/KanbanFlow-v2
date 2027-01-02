using KanbanFlow.Services;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace KanbanFlow;

public static class FleetHandoffEndpoints
{
    public static WebApplication MapFleetHandoffEndpoints(this WebApplication app)
    {
        app.MapGet("/api/fleet/cards/{id:int}/brief", async (
            int id, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.GetBriefBundleAsync(id, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPut("/api/fleet/cards/{id:int}/brief", async (
            int id, FleetCardBriefWrite request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.SaveBriefAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/handoff", async (
            int id, FleetHandoffWriteRequest request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try
            {
                var saved = await pipeline.SavePacketAsync(id, new(
                    request.MachineId, request.AgentName ?? "", request.Provider, request.Summary ?? "",
                    request.NextStep, request.Branch, request.PrUrl, request.IssueUrl, request.Status,
                    request.WorktreePath, request.TestsRun, request.WhatsLeft, request.Risks,
                    request.HowToVerify, request.DriveNotesUrl, request.Stage, request.Outcome,
                    request.Environment, Packet: true), ct);
                return Results.Created($"/api/fleet/cards/{id}/brief", saved);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/advance", async (
            int id, FleetAdvanceWrite request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.AdvanceAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (DefinitionOfDoneNotMetException ex)
            {
                return Results.UnprocessableEntity(new
                {
                    message = ex.Message,
                    taskId = ex.TaskId,
                    unmetCount = ex.UnmetCount,
                    unmet = ex.Unmet
                });
            }
        });

        app.MapPost("/api/fleet/cards/{id:int}/review", async (
            int id, FleetReviewWrite request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.RecordReviewAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/qa", async (
            int id, FleetQaWrite request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.RecordQaAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/deploy", async (
            int id, HttpRequest http, FleetDeploymentWrite request, IConfiguration config,
            [FromServices] FleetDeploymentStore deployments, CancellationToken ct) =>
        {
            var token = config["Fleet:DeployCallbackToken"];
            if (string.IsNullOrWhiteSpace(token))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (http.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Headers.Authorization[0], out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(auth.Parameter) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(auth.Parameter)))
                return Results.Unauthorized();
            try { return Results.Ok(await deployments.RecordAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (DeploymentConflictException ex) { return Results.Conflict(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/approve-deploy", async (
            int id, FleetDeployApproveWrite request, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try { return Results.Ok(await pipeline.ApproveDeployAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/cards/{id:int}/activity", async (
            int id, [FromServices] FleetCardEventStore events, CancellationToken ct) =>
        {
            try { return Results.Ok(await events.GetBoardAsync(id, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapGet("/api/tasks/{id:int}/handoff-chain", async (
            int id, [FromServices] FleetHandoffChain chain, CancellationToken ct) =>
        {
            try { return Results.Ok(await chain.GetAsync(id, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cards/{id:int}/update", async (
            int id, HttpResponse response, FleetCardUpdateWrite request, [FromServices] FleetCardEventStore events, CancellationToken ct) =>
        {
            try { return Results.Ok(await events.PostUpdateAsync(id, request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (FleetRateLimitException ex)
            {
                response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/cleanup", async (
            string? machineId, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(machineId))
                    throw new ValidationException("machineId is required.");
                return Results.Ok(await pipeline.ConsumeCleanupAsync(machineId, ct));
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/pipeline", async (
            int? projectId, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try
            {
                if (projectId is null or <= 0)
                    throw new ValidationException("projectId is required.");
                return Results.Ok(await pipeline.ListProjectPipelineAsync(projectId.Value, ct));
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/cleanup", async (
            string? machineId, [FromServices] FleetHandoffPipelineService pipeline, CancellationToken ct) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(machineId))
                    throw new ValidationException("machineId is required.");
                return Results.Ok(await pipeline.ListCleanupAsync(machineId, ct));
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        return app;
    }
}
