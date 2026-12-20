using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Change history for mail accounts. An account holds a sign-in, so it is not an automatic audit
/// candidate (that would copy the protected sign-in into the history); instead each change adds an
/// event, with the account's settings and never its sign-in or password, to every project the account
/// is bound to. The events are added to the same context, so they commit with the change.
/// </summary>
public static class MailAccountAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The account's settings as the history shows them: never the sign-in or password, only whether there is one.</summary>
    public static object Snapshot(MailAccount account) => new
    {
        account.Address,
        Provider = account.Provider.ToString(),
        account.DisplayName,
        account.OwnAddresses,
        account.AiReadingEnabled,
        Connected = account.ProtectedCredential is not null,
        account.ProviderSettings
    };

    /// <summary>Adds an event for the change to every project the account is bound to.</summary>
    public static async Task RecordAsync(AppDbContext db, MailAccount account, string eventType, object? before, string? actor, string message,
        CancellationToken ct)
    {
        var projectIds = await db.ProjectMailAccounts.AsNoTracking().Where(b => b.MailAccountId == account.Id)
            .Select(b => b.ProjectId).Distinct().ToListAsync(ct);
        var beforeJson = before is null ? null : JsonSerializer.Serialize(before, Json);
        var afterJson = JsonSerializer.Serialize(Snapshot(account), Json);
        var who = string.IsNullOrWhiteSpace(actor) ? db.DefaultAuditActor : actor.Trim();
        var now = DateTime.UtcNow;
        foreach (var projectId in projectIds)
        {
            db.ActivityEvents.Add(new ActivityEvent
            {
                ProjectId = projectId,
                EntityType = nameof(MailAccount),
                EntityId = account.Id,
                EntityKey = account.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Actor = who,
                EventType = eventType,
                BeforeJson = beforeJson,
                AfterJson = afterJson,
                Message = message,
                CreatedAt = now
            });
        }
    }
}
