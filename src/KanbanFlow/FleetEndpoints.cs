using System.Globalization;
using System.Text;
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
    string? Branch, string? PrUrl, string? IssueUrl, string? Status,
    string? WorktreePath = null, string? TestsRun = null, string? WhatsLeft = null, string? Risks = null,
    string? HowToVerify = null, string? DriveNotesUrl = null, string? Stage = null, string? Outcome = null,
    string? Environment = null, bool Packet = false);

public sealed record FleetLeaseWriteRequest(
    string? MachineId, string? LaneId, string? Provider, int? TtlSeconds, bool RateLimited = false);

public static class FleetEndpoints
{
    public static WebApplication MapFleetEndpoints(this WebApplication app)
    {
        app.MapGet("/api/fleet/live", async (
            HttpContext http, [FromServices] FleetLiveService live, CancellationToken ct) =>
        {
            var snapshot = await live.GetAsync(ct);
            var composer = http.RequestServices.GetService<FleetLiveComposer>();
            return Results.Ok(composer == null ? snapshot : await composer.WithBotReportsAsync(snapshot, ct));
        });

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
            HttpContext http, IDbContextFactory<AppDbContext> factory, CancellationToken ct) =>
        {
            try
            {
                // Read the body as UTF-8 bytes so a missing or wrong charset cannot
                // turn punctuation into CP437/Windows-1252 mojibake.
                var body = await ReadUtf8JsonAsync(http.Request, ct);
                // PC workers send machineName metrics; Fleet runners send machineId capabilities.
                // One route keeps both contracts after the Phase 3 merge. Callers that send
                // machineId plus telemetry without machineName still record a PC heartbeat.
                var hasMachineName = HasText(body, "machineName");
                var hasMachineId = HasProperty(body, "machineId");
                if (!hasMachineName && !hasMachineId)
                    throw new ValidationException("machineName or machineId is required.");

                object? worker = null;
                object? machine = null;
                var pcBody = body;
                if (!hasMachineName && hasMachineId && HasTelemetry(body)
                    && TryDeriveMachineName(body, out var derivedName))
                {
                    pcBody = WithMachineName(body, derivedName);
                    hasMachineName = true;
                }
                if (hasMachineName)
                    worker = await RecordPcHeartbeatAsync(pcBody, http, ct);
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
            catch (FleetLeaseRevokedException) { return Revoked(); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (JsonException) { return Results.UnprocessableEntity(new { message = "Heartbeat body is not valid JSON." }); }
            catch (DecoderFallbackException) { return Results.UnprocessableEntity(new { message = "Heartbeat body is not valid UTF-8." }); }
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
            int taskId, FleetHandoffWriteRequest request, [FromServices] FleetHandoffStore handoffs,
            HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var write = new FleetHandoffWrite(
                    request.MachineId, request.AgentName ?? "", request.Provider, request.Summary ?? "",
                    request.NextStep, request.Branch, request.PrUrl, request.IssueUrl, request.Status,
                    request.WorktreePath, request.TestsRun, request.WhatsLeft, request.Risks,
                    request.HowToVerify, request.DriveNotesUrl, request.Stage, request.Outcome,
                    request.Environment, request.Packet);
                var saved = request.Packet
                    ? await http.RequestServices.GetRequiredService<FleetHandoffPipelineService>()
                        .SavePacketAsync(taskId, write, ct)
                    : await handoffs.CreateAsync(taskId, write, ct);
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
            int taskId, string? machineId, string? laneId, string? reason, int? leaseId, [FromServices] FleetLeaseStore leases, CancellationToken ct) =>
        {
            try
            {
                await leases.ReleaseAsync(taskId, new(machineId ?? "", laneId ?? "", Reason: reason, LeaseId: leaseId), ct);
                return Results.NoContent();
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (FleetLeaseConflictException ex) { return Conflict(ex); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (DefinitionOfDoneNotMetException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (DefinitionOfReadyNotMetException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/assign", async (
            FleetAssignRequest request, [FromServices] FleetAssignService assign, CancellationToken ct) =>
        {
            try { return Results.Ok(await assign.ExecuteAsync(request, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (FleetLeaseRevokedException) { return Revoked(); }
            catch (FleetLeaseConflictException ex) { return Conflict(ex); }
            catch (TaskClaimConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message, holder = ex.ClaimedBy, ex.ClaimedBy, ex.ClaimedAt });
            }
            catch (DefinitionOfReadyNotMetException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/fleet/work-preview", async (HttpRequest http, [FromServices] FleetWorkPreviewStore previews, CancellationToken ct) =>
        {
            try { return Results.Ok(await ReadPreviewAsync(http, previews, ct)); }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapPost("/api/tasks/{taskId:int}/work-preview", async (
            int taskId, HttpRequest http, [FromServices] FleetWorkPreviewStore previews, CancellationToken ct) =>
        {
            try
            {
                var saved = await ReadPreviewAsync(http, previews, ct, taskId);
                return Results.Ok(saved);
            }
            catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/work-preview/{*key}", async (
            string key, [FromServices] FleetWorkPreviewStore previews, CancellationToken ct) =>
        {
            try
            {
                var image = await previews.GetImageAsync(key, ct);
                if (image is { } served)
                    return Results.File(served.Bytes, served.ContentType);
                var view = await previews.GetAsync(key, ct);
                return view == null
                    ? Results.NotFound(new { message = "No work preview is stored for that key." })
                    : Results.Ok(view);
            }
            catch (ValidationException ex) { return Results.UnprocessableEntity(new { message = ex.Message }); }
        });

        app.MapGet("/api/fleet/work-previews", async ([FromServices] FleetWorkPreviewStore previews, CancellationToken ct) =>
            Results.Ok(new { previews = await previews.ListAsync(ct) }));

        return app;
    }

    private static async Task<FleetWorkPreviewView> ReadPreviewAsync(
        HttpRequest http, FleetWorkPreviewStore previews, CancellationToken ct, int? taskId = null)
    {
        if (taskId is <= 0)
            throw new ValidationException(FleetWorkPreviewStore.InvalidTaskIdMessage);

        if (http.HasFormContentType)
        {
            var form = await http.ReadFormAsync(ct);
            byte[]? image = null;
            string? contentType = null;
            var file = form.Files.GetFile("image") ?? form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is { Length: > 0 })
            {
                if (file.Length > FleetWorkPreviewStore.MaxImageBytes)
                    throw new ValidationException($"Preview image must be at most {FleetWorkPreviewStore.MaxImageBytes} bytes.");
                await using var stream = file.OpenReadStream();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                image = buffer.ToArray();
                contentType = file.ContentType;
            }

            return await previews.UpsertAsync(new(
                form["machineId"], form["laneId"], taskId ?? ReadPreviewTaskId(form),
                form["kind"], form["summaryText"], form["terminalTail"],
                form["diffSummary"],
                contentType, image, ParseTime(form["capturedAt"]), taskId is not null || form.ContainsKey("taskId")), ct);
        }

        JsonElement body;
        try { body = await ReadUtf8JsonAsync(http, ct); }
        catch (JsonException) { throw new ValidationException("Preview body is not valid JSON."); }
        catch (DecoderFallbackException) { throw new ValidationException("Preview body is not valid UTF-8."); }

        byte[]? decoded = null;
        var imageText = ReadText(body, "imageBase64") ?? ReadText(body, "image");
        if (!string.IsNullOrWhiteSpace(imageText))
        {
            var payload = imageText.Contains(',') ? imageText[(imageText.IndexOf(',') + 1)..] : imageText;
            try { decoded = Convert.FromBase64String(payload); }
            catch (FormatException) { throw new ValidationException("imageBase64 is not valid base64."); }
        }

        return await previews.UpsertAsync(new(
            ReadText(body, "machineId"), ReadText(body, "laneId"),
            taskId ?? ReadPreviewTaskId(body),
            ReadText(body, "kind"), ReadText(body, "summaryText"),
            ReadText(body, "terminalTail"), ReadText(body, "diffSummary"),
            ReadText(body, "contentType"), decoded, ReadTime(body, "capturedAt"), taskId is not null || HasProperty(body, "taskId")), ct);
    }

    private static async Task<JsonElement> ReadUtf8JsonAsync(HttpRequest http, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await http.Body.CopyToAsync(buffer, ct);
        string json;
        try { json = FleetText.DecodeUtf8(buffer.ToArray()); }
        catch (DecoderFallbackException) { throw new ValidationException("Request body is not valid UTF-8."); }
        if (string.IsNullOrWhiteSpace(json))
            throw new ValidationException("Request body is required.");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>Null when the field is absent or explicitly empty; any other non-positive or malformed value is rejected.</summary>
    private static int? ReadPreviewTaskId(IFormCollection form)
    {
        if (!form.TryGetValue("taskId", out var values) || (values.Count == 1 && string.IsNullOrEmpty(values[0])))
            return null;
        var raw = values.Count == 1 ? values[0] : null;
        if (raw is not null
            && !raw.Any(char.IsControl)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return parsed;
        throw new ValidationException(FleetWorkPreviewStore.InvalidTaskIdMessage);
    }

    /// <summary>Null when the property is absent or JSON null; a repeated property (in any casing) or any other non-positive or malformed value is rejected.</summary>
    private static int? ReadPreviewTaskId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        int? taskId = null;
        var seen = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "taskId", StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen)
                throw new ValidationException("taskId must be sent only once.");
            seen = true;
            if (property.Value.ValueKind == JsonValueKind.Null)
                taskId = null;
            else if (property.Value.ValueKind == JsonValueKind.Number
                     && property.Value.TryGetInt32(out var number) && number > 0)
                taskId = number;
            else
                throw new ValidationException(FleetWorkPreviewStore.InvalidTaskIdMessage);
        }

        return taskId;
    }

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private static DateTimeOffset? ReadTime(JsonElement root, string name)
    {
        var text = ReadText(root, name);
        return DateTimeOffset.TryParse(text, out var parsed) ? parsed : null;
    }

    private static readonly JsonSerializerOptions LeaseJson = new(JsonSerializerDefaults.Web);

    internal static IResult Revoked() =>
        Results.Conflict(new { code = "LEASE_REVOKED", revokedBy = "owner", reason = FleetLeaseStore.OwnerStop });

    internal static async Task<IResult> DispatchLeaseWriteAsync(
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
                var leases = services.GetService<FleetLeaseStore>();
                if (leases is null)
                    return Results.UnprocessableEntity(new { message = "Lane leases require the Fleet lease store." });
                try
                {
                    return heartbeat
                        ? Results.Ok(await leases.HeartbeatAsync(taskId, ToLease(request), ct))
                        : Results.Ok(await leases.AcquireAsync(taskId, ToLease(request), ct));
                }
                catch (TaskNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
                catch (FleetLeaseRevokedException) { return Revoked(); }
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
                catch (FleetLeaseRevokedException) { return Revoked(); }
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
            diskLow = row.DiskLow,
            receivedAt = row.ReceivedAt,
            lease
        };
    }

    private static readonly string[] TelemetryFields =
    [
        "claudeProcesses", "codexProcesses", "cpuPercent", "freeRamGiB", "freeDiskGiB",
        "cardId", "actor", "engineStatus", "worktreeBranch", "rateLimited", "diskLow", "lanes", "snapshot"
    ];

    private static bool HasTelemetry(JsonElement body) =>
        TelemetryFields.Any(field => HasProperty(body, field));

    private static bool TryDeriveMachineName(JsonElement body, out string machineName)
    {
        machineName = "";
        var machineId = ReadText(body, "machineId");
        if (!string.IsNullOrWhiteSpace(machineId))
        {
            var trimmed = machineId.Trim();
            if (trimmed.StartsWith("pc:", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 3)
            {
                machineName = trimmed[3..];
                return true;
            }
        }

        var displayName = ReadText(body, "displayName");
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            machineName = displayName.Trim();
            return true;
        }

        return false;
    }

    private static JsonElement WithMachineName(JsonElement body, string machineName)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(body.GetRawText()) as System.Text.Json.Nodes.JsonObject
            ?? throw new ValidationException("Heartbeat body is required.");
        node["machineName"] = machineName;
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static string? ReadText(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        }

        return null;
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
