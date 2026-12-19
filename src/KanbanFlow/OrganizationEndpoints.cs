using KanbanFlow.Data;
using KanbanFlow.Services;

namespace KanbanFlow;

/// <summary>
/// REST surface for organizations (KF-44). A project joins an organization through the project
/// endpoints (<c>organizationId</c>, <c>organizationName</c>, or the older <c>company</c>); these
/// endpoints list, create, rename and delete the organizations themselves. Writes take the actor
/// from the body, then the <c>X-KanbanFlow-Actor</c> header, then "api".
/// </summary>
public static class OrganizationEndpoints
{
    public static WebApplication MapOrganizationEndpoints(this WebApplication app)
    {
        // GET /api/organizations — every organization with its projects, in name order
        app.MapGet("/api/organizations", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok(await OrganizationService.ListAsync(db, ct)));

        // GET /api/organizations/{id} — one organization with its projects
        app.MapGet("/api/organizations/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await OrganizationService.GetAsync(db, id, ct));
            }
            catch (OrganizationNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
        });

        // POST /api/organizations — create
        app.MapPost("/api/organizations", async (OrganizationDto dto, AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                var created = await OrganizationService.CreateAsync(db, dto.Name, dto.Description, Actor(dto.Actor), ct);
                return Results.Created($"/api/organizations/{created.Id}", created);
            }
            catch (ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (OrganizationConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
        });

        // PUT /api/organizations/{id} — rename or change the description; omitted fields are kept
        app.MapPut("/api/organizations/{id:int}", async (int id, OrganizationDto dto, AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await OrganizationService.UpdateAsync(db, id, dto.Name, dto.Description, Actor(dto.Actor), ct));
            }
            catch (OrganizationNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (ValidationException ex)
            {
                return Results.UnprocessableEntity(new { message = ex.Message });
            }
            catch (OrganizationConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
        });

        // DELETE /api/organizations/{id} — only an organization with no projects
        app.MapDelete("/api/organizations/{id:int}", async (int id, string? actor, AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                await OrganizationService.DeleteAsync(db, id, Actor(actor), ct);
                return Results.NoContent();
            }
            catch (OrganizationNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (OrganizationConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
        });

        return app;
    }

    // Null falls back to AppDbContext.DefaultAuditActor: the X-KanbanFlow-Actor header, else "api".
    private static string? Actor(string? actor) => string.IsNullOrWhiteSpace(actor) ? null : actor.Trim();
}

/// <summary>Body of an organization create or update. On update, an omitted (null) field is kept and a blank description clears it.</summary>
public sealed record OrganizationDto(string? Name = null, string? Description = null, string? Actor = null);
