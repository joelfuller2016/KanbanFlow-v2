using System.Globalization;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Files;

namespace KanbanFlow.Services.Files;

/// <summary>
/// Change history for file locations (KF-41). A location holds a sign-in, so, like a mail account, it
/// is not an automatic audit candidate (that would copy the protected sign-in into the history);
/// instead each change adds an event with the location's settings, never its sign-in, only whether
/// there is one. The event is added to the same context, so it commits with the change.
/// </summary>
public static class FileLocationAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The location's settings as the history shows them.</summary>
    public static object Snapshot(ProjectFileLocation location) => new
    {
        location.Name,
        Kind = location.Kind.ToString(),
        location.RootReference,
        location.WebUrl,
        location.AccountAddress,
        location.IsDefault,
        Connected = location.ProtectedCredential is not null,
        location.LastError
    };

    /// <summary>Whether the location's settings differ from an earlier <see cref="Snapshot"/>.</summary>
    public static bool Changed(object before, ProjectFileLocation location) =>
        JsonSerializer.Serialize(before, Json) != JsonSerializer.Serialize(Snapshot(location), Json);

    /// <summary>Adds the event for a change to the location; <paramref name="removed"/> leaves the after state empty.</summary>
    public static void Record(AppDbContext db, ProjectFileLocation location, string eventType, object? before, string? actor, string message,
        bool removed = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(location);
        db.ActivityEvents.Add(new ActivityEvent
        {
            ProjectId = location.ProjectId,
            EntityType = nameof(ProjectFileLocation),
            EntityId = location.Id,
            EntityKey = location.Id.ToString(CultureInfo.InvariantCulture),
            Actor = string.IsNullOrWhiteSpace(actor) ? db.DefaultAuditActor : actor.Trim(),
            EventType = eventType,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before, Json),
            AfterJson = removed ? null : JsonSerializer.Serialize(Snapshot(location), Json),
            Message = message,
            CreatedAt = DateTime.UtcNow
        });
    }
}
