using KanbanFlow.Services;
using Microsoft.AspNetCore.Diagnostics;

// TaskNotFoundException lives in the KanbanFlow root namespace.

namespace KanbanFlow;

/// <summary>
/// Maps escaped API exceptions to JSON. Production <c>UseExceptionHandler("/Error")</c>
/// re-executes the original method, and the Blazor <c>/Error</c> page only allows GET,
/// so a DELETE or POST failure otherwise becomes HTTP 405.
/// </summary>
public static class ApiExceptionHandling
{
    public static bool IsApiPath(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/mcp");

    public static async Task WriteAsync(HttpContext context)
    {
        var feature = context.Features.Get<IExceptionHandlerPathFeature>();
        var path = feature?.Path ?? context.Request.Path.Value ?? "";
        var error = feature?.Error;
        if (IsApiPath(path) || IsApiPath(context.Request.Path))
        {
            await WriteJsonAsync(context, error);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("An error occurred while processing your request.");
    }

    public static async Task WriteJsonAsync(HttpContext context, Exception? error)
    {
        var (status, message) = Map(error);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { message });
    }

    public static (int Status, string Message) Map(Exception? error) => error switch
    {
        TaskNotFoundException ex => (StatusCodes.Status404NotFound, ex.Message),
        KeyNotFoundException ex => (StatusCodes.Status404NotFound, ex.Message),
        FleetLeaseConflictException ex => (StatusCodes.Status409Conflict, ex.Message),
        FleetLeaseRequiredException ex => (StatusCodes.Status409Conflict, ex.Message),
        TaskClaimConflictException ex => (StatusCodes.Status409Conflict, ex.Message),
        ValidationException ex => (StatusCodes.Status422UnprocessableEntity, ex.Message),
        DefinitionOfReadyNotMetException ex => (StatusCodes.Status422UnprocessableEntity, ex.Message),
        DefinitionOfDoneNotMetException ex => (StatusCodes.Status422UnprocessableEntity, ex.Message),
        FleetRateLimitException ex => (StatusCodes.Status429TooManyRequests, ex.Message),
        _ => (StatusCodes.Status500InternalServerError, "The request failed.")
    };
}
