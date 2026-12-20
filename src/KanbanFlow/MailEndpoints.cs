using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.Mvc;

namespace KanbanFlow;

public record MailAccountCreateDto(string? Address, string? Provider, string? DisplayName, string? OwnAddresses, string? Actor);
public record MailAccountUpdateDto(string? DisplayName, string? OwnAddresses, bool? AiReadingEnabled, string? Actor);
public record MailBindingCreateDto(int? MailAccountId, string? Address, string? Provider, string? DisplayName, string? OwnAddresses,
    string? Labels, DateTime? StartDate, string? ParticipantFilter, bool? AllMailBelongsToProject, bool? SyncEnabled, string? Actor);
public record MailBindingUpdateDto(string? Labels, DateTime? StartDate, bool? ClearStartDate, string? ParticipantFilter,
    bool? AllMailBelongsToProject, bool? SyncEnabled, string? Actor);
public record MailActorDto(string? Actor);
public record MailLinkDto(int? MessageId, int? ConversationId, int? TaskId, int? FeatureId, string? State, string? Source, double? Confidence,
    string? Evidence, string? Actor);
public record MailRejectDto(int? MessageId, int? ConversationId, string? Actor);
public record MailAiPromptDto(string? Text, string? Actor);
public record MailAiRunDto(int? Max);
public record MailImapSettingsDto(string? Host, int? Port, bool? UseSsl, string? Username, string? Password, string? Actor);

/// <summary>REST surface for mail accounts, project bindings, sync, import and reading mail (KF-37, KF-43).</summary>
public static class MailEndpoints
{
    /// <summary>Largest upload accepted by the import endpoint.</summary>
    public const long MaxImportBytes = 200L * 1024 * 1024;

    public static WebApplication MapMailEndpoints(this WebApplication app)
    {
        app.MapGet("/api/mail/settings", (GoogleMailOptions google, MicrosoftMailOptions microsoft) => Results.Ok(new
        {
            googleConfigured = google.IsConfigured,
            publicUrl = google.PublicBaseUrl,
            requiredVariables = new[] { GoogleMailOptions.ClientIdVariable, GoogleMailOptions.ClientSecretVariable },
            microsoftConfigured = microsoft.IsConfigured,
            microsoftTenant = microsoft.Tenant,
            microsoftRequiredVariables = new[] { MicrosoftMailOptions.ClientIdVariable, MicrosoftMailOptions.ClientSecretVariable },
            imapPresets = ImapProviderPreset.Defaults
        }));

        // ── Accounts ─────────────────────────────────────────────────────
        app.MapGet("/api/mail/accounts", async (IMailAccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.ListAccountsAsync(ct)));

        app.MapPost("/api/mail/accounts", (MailAccountCreateDto dto, HttpContext http, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () =>
            {
                var created = await accounts.CreateAccountAsync(new MailAccountInput(dto.Address ?? "", dto.Provider, dto.DisplayName, dto.OwnAddresses),
                    Actor(http, dto.Actor), ct);
                return Results.Created($"/api/mail/accounts/{created.Id}", created);
            }));

        app.MapGet("/api/mail/accounts/{id:int}", (int id, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () => Results.Ok(await accounts.GetAccountAsync(id, ct))));

        app.MapPut("/api/mail/accounts/{id:int}", (int id, MailAccountUpdateDto dto, HttpContext http, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () => Results.Ok(await accounts.UpdateAccountAsync(id, new MailAccountUpdate(dto.DisplayName, dto.OwnAddresses, dto.AiReadingEnabled), Actor(http, dto.Actor), ct))));

        app.MapDelete("/api/mail/accounts/{id:int}", (int id, string? actor, HttpContext http, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () => Results.Ok(await accounts.DeleteAccountAsync(id, Actor(http, actor), ct))));

        app.MapPost("/api/mail/accounts/{id:int}/disconnect", (int id, MailActorDto? dto, HttpContext http, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () => Results.Ok(await accounts.DisconnectAsync(id, Actor(http, dto?.Actor), ct))));

        app.MapPost("/api/mail/accounts/{id:int}/sync", (int id, IMailSyncService sync, CancellationToken ct) =>
            Run(async () => Results.Ok(await sync.SyncAccountAsync(id, ct))));

        // ── Google sign-in ───────────────────────────────────────────────
        app.MapGet("/api/mail/accounts/{id:int}/connect/google", (int id, string? returnUrl, HttpContext http, GmailConnectionService connect,
            CancellationToken ct) => Run(async () =>
            {
                var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
                return Results.Redirect(await connect.BeginAsync(id, returnUrl, baseUrl, ct));
            }));

        app.MapGet(GmailConnectionService.CallbackPath, async (string? code, string? state, string? error, MailCredentialProtector protector,
            GmailConnectionService connect, ILogger<GmailConnectionService> logger, CancellationToken ct) =>
        {
            var parsed = protector.UnprotectState(state);
            if (parsed is null)
                return Results.BadRequest(new { message = "The Google sign-in link expired or was changed. Start again from Project Settings." });
            if (!string.IsNullOrWhiteSpace(error))
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mailError", error));
            try
            {
                await connect.CompleteAsync(parsed, code ?? "", ct);
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mail", "connected"));
            }
            catch (Exception ex) when (ex is MailSyncException or GoogleOAuthException or GmailApiException or MailAccountNotFoundException or HttpRequestException)
            {
                logger.LogWarning(ex, "[mail] Google sign-in for account {AccountId} did not complete.", parsed.AccountId);
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mailError", ex.Message));
            }
        });

        // ── Microsoft sign-in (KF-43) ────────────────────────────────────
        app.MapGet("/api/mail/accounts/{id:int}/connect/microsoft", (int id, string? returnUrl, HttpContext http, MicrosoftConnectionService connect,
            CancellationToken ct) => Run(async () =>
            {
                var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
                return Results.Redirect(await connect.BeginAsync(id, returnUrl, baseUrl, ct));
            }));

        app.MapGet(MicrosoftConnectionService.CallbackPath, async (string? code, string? state, string? error,
            [FromQuery(Name = "error_description")] string? errorDescription, MailCredentialProtector protector, MicrosoftConnectionService connect,
            ILogger<MicrosoftConnectionService> logger, CancellationToken ct) =>
        {
            var parsed = protector.UnprotectState(state);
            if (parsed is null)
                return Results.BadRequest(new { message = "The Microsoft sign-in link expired or was changed. Start again from Project Settings." });
            if (!string.IsNullOrWhiteSpace(error))
            {
                var reason = MicrosoftOAuthClient.FirstLine(errorDescription) is { } description ? $"{error} ({description})" : error;
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mailError", reason));
            }
            try
            {
                await connect.CompleteAsync(parsed, code ?? "", ct);
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mail", "connected"));
            }
            catch (Exception ex) when (ex is MailSyncException or MicrosoftOAuthException or MailAccountNotFoundException or HttpRequestException)
            {
                logger.LogWarning(ex, "[mail] Microsoft sign-in for account {AccountId} did not complete.", parsed.AccountId);
                return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "mailError", ex.Message));
            }
        });

        // ── IMAP settings (KF-43) ────────────────────────────────────────
        app.MapPut("/api/mail/accounts/{id:int}/imap", (int id, MailImapSettingsDto dto, HttpContext http, ImapConnectionService imap,
            CancellationToken ct) => Run(async () =>
                Results.Ok(await imap.SaveAsync(id, new ImapSettingsInput(dto.Host, dto.Port, dto.UseSsl, dto.Username, dto.Password),
                    Actor(http, dto.Actor), ct))));

        // ── Project bindings ─────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/mail/accounts", (int projectId, IMailAccountService accounts, CancellationToken ct) =>
            Run(async () => Results.Ok(await accounts.ListBindingsAsync(projectId, ct))));

        app.MapPost("/api/projects/{projectId:int}/mail/accounts", (int projectId, MailBindingCreateDto dto, HttpContext http,
            IMailAccountService accounts, CancellationToken ct) => Run(async () =>
            {
                var binding = await accounts.AddBindingAsync(projectId, new MailBindingInput(dto.MailAccountId, dto.Address, dto.Provider, dto.DisplayName,
                    dto.OwnAddresses, dto.Labels, dto.StartDate, dto.ParticipantFilter, dto.AllMailBelongsToProject, dto.SyncEnabled),
                    Actor(http, dto.Actor), ct);
                return Results.Created($"/api/projects/{projectId}/mail/accounts/{binding.Id}", binding);
            }));

        app.MapPut("/api/projects/{projectId:int}/mail/accounts/{bindingId:int}", (int projectId, int bindingId, MailBindingUpdateDto dto,
            HttpContext http, IMailAccountService accounts, CancellationToken ct) => Run(async () =>
                Results.Ok(await accounts.UpdateBindingAsync(projectId, bindingId, new MailBindingUpdate(dto.Labels, dto.StartDate,
                    dto.ClearStartDate ?? false, dto.ParticipantFilter, dto.AllMailBelongsToProject, dto.SyncEnabled), Actor(http, dto.Actor), ct))));

        app.MapDelete("/api/projects/{projectId:int}/mail/accounts/{bindingId:int}", (int projectId, int bindingId, string? actor, HttpContext http,
            IMailAccountService accounts, CancellationToken ct) => Run(async () =>
            {
                await accounts.UnbindAsync(projectId, bindingId, Actor(http, actor), ct);
                return Results.NoContent();
            }));

        app.MapPost("/api/projects/{projectId:int}/mail/import", async (int projectId, HttpRequest request, IMailImportService importer,
            CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.UnprocessableEntity(new { message = "Multipart form-data with an accountAddress field and one or more files is required." });
            if (request.ContentLength is > MaxImportBytes)
                return Results.UnprocessableEntity(new { message = $"An import is at most {MaxImportBytes / (1024 * 1024)} MB. Split the upload." });
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                return Results.BadRequest(new { message = "Malformed multipart form upload." });
            }
            var address = form["accountAddress"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(address))
                return Results.UnprocessableEntity(new { message = "accountAddress is required: the mailbox the emails came from." });
            if (form.Files.Count == 0)
                return Results.UnprocessableEntity(new { message = "Attach one or more .eml or .mbox files." });
            var streams = new List<Stream>();
            try
            {
                var files = new List<MailUploadFile>();
                foreach (var file in form.Files)
                {
                    var stream = file.OpenReadStream();
                    streams.Add(stream);
                    files.Add(new MailUploadFile(file.FileName, stream));
                }
                return await Run(async () => Results.Ok(await importer.ImportFilesAsync(projectId, address, files,
                    Actor(request.HttpContext, form["actor"].FirstOrDefault()), ct)));
            }
            finally
            {
                foreach (var stream in streams) await stream.DisposeAsync();
            }
        }).DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxImportBytes))
          .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxImportBytes });

        // ── Reading mail ─────────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/mail/messages", (int projectId, int? limit, string? cursor, int? conversationId, string? kind,
            string? direction, int? accountId, string? q, DateTime? from, DateTime? to, string? scope, string? linkState, string? participant,
            bool? waitingOnReply, bool? hasAttachments, int? taskId, int? personId, int? companyId, IMailQueryService mail, CancellationToken ct) =>
            Run(async () => Results.Ok(await mail.ListProjectMessagesAsync(projectId,
                new MailMessageQuery(limit, cursor, conversationId, kind, direction, accountId, q, from, to, scope, linkState, participant,
                    waitingOnReply, hasAttachments, taskId, personId, companyId), ct))));

        app.MapGet("/api/projects/{projectId:int}/mail/conversations", (int projectId, int? limit, string? cursor, string? scope, IMailQueryService mail,
            CancellationToken ct) => Run(async () => Results.Ok(await mail.ListProjectConversationsAsync(projectId, limit, cursor, ct, scope))));

        app.MapGet("/api/projects/{projectId:int}/mail/timeline", (int projectId, string? scope, int? limit, IMailQueryService mail,
            CancellationToken ct) => Run(async () => Results.Ok(await mail.GetProjectTimelineAsync(projectId, scope, limit, ct))));

        app.MapGet("/api/projects/{projectId:int}/mail/participants", (int projectId, string? scope, int? limit, IMailQueryService mail,
            CancellationToken ct) => Run(async () => Results.Ok((await mail.ListProjectParticipantsAsync(projectId, scope, limit ?? 50, ct))
                .Select(p => new { p.Participant.Name, p.Participant.Address, p.Count }))));

        app.MapGet("/api/mail/messages/{id:int}", (int id, int? projectId, IMailQueryService mail, CancellationToken ct) =>
            Run(async () => Results.Ok(await mail.GetMessageAsync(id, ct, projectId))));

        app.MapGet("/api/tasks/{taskId:int}/mail", (int taskId, int? limit, string? cursor, IMailQueryService mail, CancellationToken ct) =>
            Run(async () => Results.Ok(await mail.ListTaskMessagesAsync(taskId, limit, cursor, ct))));

        // ── Links (KF-38) ────────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/mail/links", (int projectId, int? messageId, int? conversationId, int? taskId,
            IMailLinkService links, CancellationToken ct) => Run(async () =>
                Results.Ok(await links.ListLinksAsync(projectId, messageId, conversationId, taskId, ct))));

        app.MapPost("/api/projects/{projectId:int}/mail/links", (int projectId, MailLinkDto dto, HttpContext http, IMailLinkService links,
            CancellationToken ct) => Run(async () => Results.Ok(await links.SetLinkAsync(projectId, new MailLinkInput(dto.MessageId, dto.ConversationId,
                dto.TaskId, dto.FeatureId, dto.State, dto.Source, dto.Confidence, dto.Evidence), Actor(http, dto.Actor), ct))));

        app.MapPost("/api/projects/{projectId:int}/mail/links/reject", (int projectId, MailRejectDto dto, HttpContext http, IMailLinkService links,
            CancellationToken ct) => Run(async () => Results.Ok(await links.RejectAsync(projectId, dto.MessageId, dto.ConversationId,
                Actor(http, dto.Actor), ct))));

        app.MapDelete("/api/projects/{projectId:int}/mail/links/{linkId:int}", (int projectId, int linkId, string? actor, HttpContext http,
            IMailLinkService links, CancellationToken ct) => Run(async () =>
            {
                await links.RemoveLinkAsync(projectId, linkId, Actor(http, actor), ct);
                return Results.NoContent();
            }));

        app.MapGet("/api/mail/messages/{id:int}/raw", (int id, IMailQueryService mail, CancellationToken ct) => Run(async () =>
        {
            var (name, path) = await mail.GetRawFileAsync(id, ct);
            return Results.File(path, "message/rfc822", name);
        }));

        app.MapGet("/api/mail/messages/{id:int}/attachments/{attachmentId:int}", (int id, int attachmentId, IMailQueryService mail,
            CancellationToken ct) => Run(async () =>
            {
                var (attachment, path) = await mail.GetAttachmentFileAsync(id, attachmentId, ct);
                // Always a download: an email attachment is outside content, never rendered on this origin.
                return Results.File(path, "application/octet-stream", attachment.FileName);
            }));

        app.MapGet("/api/mail/conversations/{id:int}", (int id, int? projectId, string? scope, IMailQueryService mail, CancellationToken ct) =>
            Run(async () => Results.Ok(await mail.GetConversationAsync(id, projectId, ct, scope))));

        // ── AI reading (KF-40) ───────────────────────────────────────────
        app.MapGet("/api/mail/ai/settings", (IMailAiService ai, CancellationToken ct) => Run(async () =>
            Results.Ok(ai.Settings((await ai.GetPromptAsync(ct)).Version))));

        app.MapGet("/api/mail/ai/prompt", (IMailAiService ai, CancellationToken ct) => Run(async () => Results.Ok(await ai.GetPromptAsync(ct))));

        app.MapPut("/api/mail/ai/prompt", (MailAiPromptDto dto, HttpContext http, IMailAiService ai, CancellationToken ct) =>
            Run(async () => Results.Ok(await ai.UpdatePromptAsync(dto.Text ?? "", Actor(http, dto.Actor), ct))));

        app.MapPost("/api/mail/ai/run", (MailAiRunDto? dto, IMailAiService ai, CancellationToken ct) =>
            Run(async () => Results.Ok(await ai.ReadPendingAsync(dto?.Max, ct))));

        app.MapGet("/api/mail/messages/{id:int}/insight", (int id, IMailAiService ai, CancellationToken ct) => Run(async () =>
            await ai.GetMessageInsightAsync(id, ct) is { } insight ? Results.Ok(insight) : Results.NotFound(new { message = $"Email {id} has not been read by AI yet." })));

        app.MapPost("/api/mail/messages/{id:int}/insight", (int id, IMailAiService ai, CancellationToken ct) =>
            Run(async () => Results.Ok(await ai.ReadMessageAsync(id, force: true, ct))));

        app.MapGet("/api/mail/conversations/{id:int}/insight", (int id, IMailAiService ai, CancellationToken ct) => Run(async () =>
            await ai.GetConversationInsightAsync(id, ct) is { } insight ? Results.Ok(insight) : Results.NotFound(new { message = $"Conversation {id} has no AI summary yet." })));

        app.MapPost("/api/mail/conversations/{id:int}/insight", (int id, IMailAiService ai, CancellationToken ct) =>
            Run(async () => Results.Ok(await ai.SummarizeConversationAsync(id, ct))));

        // Inline images for the reader's sandboxed frame: raster images only, shown inline, never sniffed.
        app.MapGet("/api/mail/messages/{id:int}/attachments/{attachmentId:int}/inline", (int id, int attachmentId, HttpContext http,
            IMailQueryService mail, CancellationToken ct) => Run(async () =>
            {
                var (attachment, path) = await mail.GetAttachmentFileAsync(id, attachmentId, ct);
                var type = attachment.ContentType?.ToLowerInvariant();
                if (type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp"))
                    return Results.NotFound(new { message = "Only raster images are shown inline. Download the attachment instead." });
                http.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.File(path, type);
            }));

        return app;
    }

    internal static string Actor(HttpContext http, string? explicitActor)
    {
        if (!string.IsNullOrWhiteSpace(explicitActor)) return explicitActor.Trim();
        var header = http.Request.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(header) ? "api" : header;
    }

    /// <summary>Maps the mail services' exceptions to the API's usual status codes and <c>{ message }</c> bodies.</summary>
    internal static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or MailAccountNotFoundException or MailBindingNotFoundException
            or MailMessageNotFoundException or MailConversationNotFoundException or MailLinkNotFoundException or TaskNotFoundException)
        {
            return Results.NotFound(new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
        catch (Exception ex) when (ex is MailSyncBusyException or MailSyncException)
        {
            return Results.Conflict(new { message = ex.Message });
        }
    }
}
