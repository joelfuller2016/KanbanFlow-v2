using System.Globalization;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;

namespace KanbanFlow;

public record PersonCreateDto(string? Name, string? Title, int? CompanyId, IReadOnlyList<string>? Aliases, IReadOnlyList<string>? Addresses, string? Actor);
public record PersonUpdateDto(string? Name, string? Title, int? CompanyId, bool? ClearCompany, IReadOnlyList<string>? Aliases, string? Status, string? Actor);
public record PersonMergeDto(IReadOnlyList<int>? PersonIds, string? Actor);
public record PersonSplitDto(IReadOnlyList<string>? Addresses, string? Name, string? Title, string? Actor);
public record CompanyCreateDto(string? Name, IReadOnlyList<string>? Aliases, IReadOnlyList<string>? Domains, string? Actor);
public record CompanyUpdateDto(string? Name, IReadOnlyList<string>? Aliases, IReadOnlyList<string>? Domains, string? Status, string? Actor);
public record CompanyMergeDto(IReadOnlyList<int>? CompanyIds, string? Actor);
public record CompanySplitDto(IReadOnlyList<string>? Domains, string? Name, string? Actor);
public record ProjectTieDto(int? PersonId, int? CompanyId, string? Actor);
public record MailDirectoryMatchDto(int? MessageId);

/// <summary>
/// REST surface for the people and companies directory built from the mail (KF-39). The native MCP
/// tools in <see cref="Mcp.MailDirectoryMcpTools"/> call the same services.
/// </summary>
public static class MailDirectoryEndpoints
{
    public static WebApplication MapMailDirectoryEndpoints(this WebApplication app)
    {
        // ── People ───────────────────────────────────────────────────────
        app.MapGet("/api/people", (string? q, string? status, int? companyId, int? projectId, int? limit, string? cursor,
            IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.ListPeopleAsync(new PersonQuery(q, status, companyId, projectId, limit, cursor), ct))));

        app.MapPost("/api/people", (PersonCreateDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () =>
            {
                var created = await directory.CreatePersonAsync(new PersonInput(dto.Name, dto.Title, dto.CompanyId, dto.Aliases, dto.Addresses),
                    MailEndpoints.Actor(http, dto.Actor), ct);
                return Results.Created($"/api/people/{created.Id}", created);
            }));

        app.MapGet("/api/people/{id:int}", (int id, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetPersonAsync(id, ct))));

        app.MapPut("/api/people/{id:int}", (int id, PersonUpdateDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.UpdatePersonAsync(id,
                new PersonUpdate(dto.Name, dto.Title, dto.CompanyId, dto.ClearCompany ?? false, dto.Aliases, dto.Status),
                MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapPost("/api/people/{id:int}/merge", (int id, PersonMergeDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.MergePeopleAsync(id, dto.PersonIds, MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapPost("/api/people/{id:int}/split", (int id, PersonSplitDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.SplitPersonAsync(id, new PersonSplit(dto.Addresses, dto.Name, dto.Title),
                MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapGet("/api/people/{id:int}/timeline", (int id, int? projectId, int? accountId, int? limit, string? cursor,
            IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetPersonTimelineAsync(id, new TimelineQuery(projectId, accountId, limit, cursor), ct))));

        // ── Companies ────────────────────────────────────────────────────
        app.MapGet("/api/companies", (string? q, string? status, int? projectId, int? limit, string? cursor, IMailDirectoryService directory,
            CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.ListCompaniesAsync(new CompanyQuery(q, status, projectId, limit, cursor), ct))));

        app.MapPost("/api/companies", (CompanyCreateDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () =>
            {
                var created = await directory.CreateCompanyAsync(new CompanyInput(dto.Name, dto.Aliases, dto.Domains), MailEndpoints.Actor(http, dto.Actor), ct);
                return Results.Created($"/api/companies/{created.Id}", created);
            }));

        app.MapGet("/api/companies/{id:int}", (int id, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetCompanyAsync(id, ct))));

        app.MapPut("/api/companies/{id:int}", (int id, CompanyUpdateDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.UpdateCompanyAsync(id, new CompanyUpdate(dto.Name, dto.Aliases, dto.Domains, dto.Status),
                MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapPost("/api/companies/{id:int}/merge", (int id, CompanyMergeDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.MergeCompaniesAsync(id, dto.CompanyIds, MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapPost("/api/companies/{id:int}/split", (int id, CompanySplitDto dto, HttpContext http, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.SplitCompanyAsync(id, new CompanySplit(dto.Domains, dto.Name), MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapGet("/api/companies/{id:int}/timeline", (int id, int? projectId, int? accountId, int? limit, string? cursor,
            IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetCompanyTimelineAsync(id, new TimelineQuery(projectId, accountId, limit, cursor), ct))));

        // ── Projects ─────────────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/directory", (int projectId, string? scope, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetProjectDirectoryAsync(projectId, ct, scope))));

        app.MapPost("/api/projects/{projectId:int}/ties", (int projectId, ProjectTieDto dto, HttpContext http, IMailDirectoryService directory,
            CancellationToken ct) => Run(async () =>
            {
                var tie = await directory.TieAsync(projectId, dto.PersonId, dto.CompanyId, MailEndpoints.Actor(http, dto.Actor), ct);
                return Results.Created($"/api/projects/{projectId}/ties/{tie.Id}", tie);
            }));

        app.MapDelete("/api/projects/{projectId:int}/ties/{tieId:int}", (int projectId, int tieId, string? actor, HttpContext http,
            IMailDirectoryService directory, CancellationToken ct) => Run(async () =>
            {
                await directory.UntieAsync(projectId, tieId, MailEndpoints.Actor(http, actor), ct);
                return Results.NoContent();
            }));

        // ── Mail ─────────────────────────────────────────────────────────
        app.MapGet("/api/mail/messages/{id:int}/participants", (int id, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok((await directory.ListParticipantsAsync([id], ct))[0])));

        app.MapGet("/api/mail/participants", (string? messageIds, IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.ListParticipantsAsync(ParseIds(messageIds), ct))));

        app.MapPost("/api/mail/directory/match", (int? messageId, MailDirectoryMatchDto? dto, IMailDirectoryMatcher matcher, CancellationToken ct) =>
            Run(async () => Results.Ok(await matcher.MatchStoredMailAsync(dto?.MessageId ?? messageId, ct))));

        app.MapGet("/api/mail/directory/suggestions", (IMailDirectoryService directory, CancellationToken ct) =>
            Run(async () => Results.Ok(await directory.GetSuggestionsAsync(ct))));

        return app;
    }

    /// <summary>Comma separated email ids, as in <c>?messageIds=12,15</c>.</summary>
    private static List<int> ParseIds(string? ids)
    {
        var result = new List<int>();
        foreach (var part in (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new ValidationException($"'{part}' is not an email id. Give ids as messageIds=12,15.");
            result.Add(id);
        }
        return result;
    }

    /// <summary>Maps the directory services' exceptions to the API's usual status codes and <c>{ message }</c> bodies.</summary>
    internal static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or PersonNotFoundException or CompanyNotFoundException
            or ProjectTieNotFoundException or MailMessageNotFoundException)
        {
            return Results.NotFound(new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
        catch (MailDirectoryBusyException ex)
        {
            return Results.Conflict(new { message = ex.Message });
        }
    }
}
