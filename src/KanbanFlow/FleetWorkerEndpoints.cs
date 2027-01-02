using KanbanFlow.Services;

namespace KanbanFlow;

public static class FleetWorkerEndpoints
{
    public static WebApplication MapFleetWorkerEndpoints(this WebApplication app) =>
        MapFleetWorkerEndpoints(app, mapWorkerLeaseAcquireAndHeartbeat: true);

    public static WebApplication MapFleetWorkerEndpoints(this WebApplication app, bool mapWorkerLeaseAcquireAndHeartbeat)
    {
        app.MapGet("/api/fleet/heartbeats", async (FleetHeartbeatStore store, FleetLiveComposer composer, int? projectId, CancellationToken ct) =>
        {
            var snapshot = await composer.ComposeAsync(projectId is > 0 ? projectId.Value : 1, ct);
            var rows = await store.ListAsync(ct);
            return Results.Ok(new
            {
                snapshot.At,
                snapshot.VmReadFailed,
                snapshot.VmWarning,
                snapshot.Attention,
                machines = snapshot.Machines,
                heartbeats = rows
            });
        }).WithSummary("Read live Fleet machines composed from Fleet inventory, PC heartbeats and Azure VMs.");

        app.MapGet("/api/github/{owner}/{repo}/reads", async (string owner, string repo, GitHubReadCache cache, CancellationToken ct) =>
        {
            try { return Results.Ok(await cache.GetSnapshotAsync(owner, repo, ct)); }
            catch (GitHubRepoNotApprovedException ex) { return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status403Forbidden); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        }).WithSummary("Cached GitHub open PRs, check runs and path locks (60s TTL).");

        app.MapGet("/api/github/{owner}/{repo}/pulls", async (string owner, string repo, GitHubReadCache cache, CancellationToken ct) =>
        {
            try
            {
                var snap = await cache.GetPullsAsync(owner, repo, ct);
                return Results.Ok(new { snap.Owner, snap.Repo, snap.Cache, pulls = snap.Pulls });
            }
            catch (GitHubRepoNotApprovedException ex) { return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status403Forbidden); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/github/{owner}/{repo}/checks", async (string owner, string repo, string? sha, GitHubReadCache cache, CancellationToken ct) =>
        {
            try
            {
                var snap = await cache.GetChecksAsync(owner, repo, sha, ct);
                return Results.Ok(new { snap.Owner, snap.Repo, snap.Cache, checks = snap.Checks });
            }
            catch (GitHubRepoNotApprovedException ex) { return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status403Forbidden); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/github/{owner}/{repo}/path-locks", async (string owner, string repo, GitHubReadCache cache, CancellationToken ct) =>
        {
            try
            {
                var snap = await cache.GetPathLocksAsync(owner, repo, ct);
                return Results.Ok(new { snap.Owner, snap.Repo, snap.Cache, pathLocks = snap.PathLocks });
            }
            catch (GitHubRepoNotApprovedException ex) { return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status403Forbidden); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        if (mapWorkerLeaseAcquireAndHeartbeat)
        {
            app.MapPost("/api/tasks/{id:int}/lease", async (int id, HttpRequest http, IServiceProvider services, CancellationToken ct) =>
                await FleetEndpoints.DispatchLeaseWriteAsync(id, http, services, heartbeat: false, ct));

            app.MapPost("/api/tasks/{id:int}/lease/heartbeat", async (int id, HttpRequest http, IServiceProvider services, CancellationToken ct) =>
                await FleetEndpoints.DispatchLeaseWriteAsync(id, http, services, heartbeat: true, ct));
        }

        app.MapPost("/api/tasks/{id:int}/lease/failure", async (int id, LeaseDto dto, WorkerLeaseService leases, CancellationToken ct) =>
            await MapLease(id, () => leases.FailAsync(id, dto.Actor ?? "", dto.LogLines, ct)));

        app.MapPost("/api/tasks/{id:int}/lease/release", async (int id, LeaseDto dto, WorkerLeaseService leases, CancellationToken ct) =>
            await MapLease(id, () => leases.ReleaseAsync(id, dto.Actor ?? "", ct)));

        app.MapPost("/api/tasks/{id:int}/lease/unblock", async (int id, LeaseDto dto, WorkerLeaseService leases, CancellationToken ct) =>
            await MapLease(id, () => leases.UnblockAsync(id, dto.Actor ?? "", ct)));

        return app;
    }

    private static async Task<IResult> MapLease(int id, Func<Task<WorkerLeaseState>> action)
    {
        try { return Results.Ok(await action()); }
        catch (TaskNotFoundException) { return Results.NotFound(new { message = $"Task {id} not found." }); }
        catch (FleetLeaseRevokedException) { return FleetEndpoints.Revoked(); }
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

    public sealed record LeaseDto(string? Actor, IReadOnlyList<string>? LogLines);
}
