using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Services;

public sealed record OrchestratorDecisionWrite(
    string? Actor, string? Kind, int? TaskId = null, string? MachineId = null, string? LaneId = null,
    string? Summary = null, string? Reason = null, bool Reversible = false, string? ReverseAction = null,
    JsonElement? ReverseArgs = null, string? Audience = null, string? Recommendation = null, double? AmountUsd = null);

public sealed record OrchestratorDecisionQuery(
    DateTime? Since = null, int? TaskId = null, string? Audience = null, string? Status = null, int? Limit = null);

public sealed record OrchestratorDecisionView(
    int Id, DateTime At, string Actor, string Kind, int? TaskId, int? ProjectId, string? MachineId, string? LaneId,
    string Summary, string? Reason, bool Reversible, string? ReverseAction, JsonElement? ReverseArgs, int? ReversedById,
    string Audience, string Status, DateTime? DeferredUntil, string? Recommendation, double? AmountUsd,
    DateTime? ResolvedAt, string? ResolvedBy, string? OwnerNote);

public sealed class OrchestratorDecisionStore(IDbContextFactory<AppDbContext> factory, TimeProvider clock, ILogger<OrchestratorDecisionStore> logger)
{
    private static readonly HashSet<string> Kinds = new(
        ["requeue", "retry", "reassign", "review-approve", "review-changes", "merge", "mark-blocked",
         "unblock", "deploy-test", "escalate", "defer", "reverse", "spend", "cleanup-stale"], StringComparer.Ordinal);
    private static readonly HashSet<string> Statuses = new(["done", "open", "deferred", "resolved", "declined"], StringComparer.Ordinal);
    private static readonly HashSet<string> Audiences = new(["owner", "orchestrator"], StringComparer.Ordinal);
    private readonly object _pruneGate = new();
    private DateTime? _lastPruneUtc;

    public async Task<OrchestratorDecisionView> RecordAsync(OrchestratorDecisionWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var actor = FleetCoordination.RequireText(write.Actor, "Actor", 200);
        var kind = FleetCoordination.RequireText(write.Kind, "Kind", 40);
        if (!Kinds.Contains(kind)) throw new ValidationException("Unknown decision kind.");
        if (string.IsNullOrWhiteSpace(write.Summary)) throw new ValidationException("Summary is required.");
        if (write.Summary.Length > 140) throw new ValidationException("Summary must be at most 140 characters.");
        var reverseAction = string.IsNullOrWhiteSpace(write.ReverseAction) ? null : write.ReverseAction.Trim();
        if (reverseAction != null && !WorkerActionRegistry.IsKnown(reverseAction))
            throw new ValidationException("reverseAction must be a WorkerActionRegistry id or null.");
        var audience = string.IsNullOrWhiteSpace(write.Audience) ? "orchestrator" : write.Audience.Trim();
        if (!Audiences.Contains(audience)) throw new ValidationException("Audience must be owner or orchestrator.");
        if (kind == "spend") { if (write.AmountUsd is not > 0) throw new ValidationException("spend requires amountUsd greater than 0."); }
        else if (write.AmountUsd != null) throw new ValidationException("amountUsd is only valid when kind is spend.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await PruneIfDueAsync(db, ct);
        int? projectId = write.TaskId is int taskId
            ? await db.Tasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (int?)t.Feature.ProjectId).FirstOrDefaultAsync(ct)
            : null;
        var row = new OrchestratorDecision
        {
            At = clock.GetUtcNow().UtcDateTime, Actor = actor, Kind = kind, TaskId = write.TaskId, ProjectId = projectId,
            MachineId = FleetCoordination.OptionalText(write.MachineId, "Machine id", 80),
            LaneId = FleetCoordination.OptionalText(write.LaneId, "Lane id", 64), Summary = write.Summary,
            Reason = FleetCoordination.OptionalAuthoredText(write.Reason, "Reason", 4000), Reversible = write.Reversible,
            ReverseAction = reverseAction, ReverseArgsJson = SerializeArgs(write.ReverseArgs), Audience = audience,
            Recommendation = FleetCoordination.OptionalAuthoredText(write.Recommendation, "Recommendation", 4000),
            AmountUsd = kind == "spend" ? write.AmountUsd : null
        };
        db.OrchestratorDecisions.Add(row);
        await db.SaveChangesWithAuditAsync(actor, ct);
        return ToView(row);
    }

    public async Task<IReadOnlyList<OrchestratorDecisionView>> ListAsync(OrchestratorDecisionQuery query, CancellationToken ct = default)
    {
        query ??= new();
        var limit = query.Limit ?? 50;
        if (limit < 1) throw new ValidationException("limit must be at least 1.");
        if (limit > 200) limit = 200;
        if (query.Audience != null && !Audiences.Contains(query.Audience)) throw new ValidationException("Audience must be owner or orchestrator.");
        if (query.Status != null && !Statuses.Contains(query.Status)) throw new ValidationException("Unknown decision status.");
        await using var db = await factory.CreateDbContextAsync(ct);
        await PruneIfDueAsync(db, ct);
        var rows = db.OrchestratorDecisions.AsNoTracking().AsQueryable();
        if (query.Since is DateTime since) rows = rows.Where(d => d.At >= since);
        if (query.TaskId is int taskId) rows = rows.Where(d => d.TaskId == taskId);
        if (query.Audience != null) rows = rows.Where(d => d.Audience == query.Audience);
        if (query.Status != null) rows = rows.Where(d => d.Status == query.Status);
        return (await rows.OrderByDescending(d => d.At).ThenByDescending(d => d.Id).Take(limit).ToListAsync(ct)).Select(ToView).ToArray();
    }

    internal async Task PruneIfDueAsync(AppDbContext db, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        DateTime? previous;
        lock (_pruneGate)
        {
            if (_lastPruneUtc is DateTime last && now - last < TimeSpan.FromDays(1)) return;
            previous = _lastPruneUtc;
            _lastPruneUtc = now;
        }
        try
        {
            var stale = await db.OrchestratorDecisions.Where(d => d.At < now.AddDays(-90) && (d.Status == "done" || d.Status == "resolved" || d.Status == "declined")).ToListAsync(ct);
            if (stale.Count == 0) return;
            db.OrchestratorDecisions.RemoveRange(stale);
            await db.SaveChangesWithAuditAsync("orchestrator-prune", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear(); lock (_pruneGate) { _lastPruneUtc = previous; }
            logger.LogWarning(ex, "Orchestrator decision prune failed; the write or read continues.");
        }
    }

    private static string? SerializeArgs(JsonElement? args) =>
        args is { } value && value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ? value.GetRawText() : null;

    private static OrchestratorDecisionView ToView(OrchestratorDecision row) => new(
        row.Id, DateTime.SpecifyKind(row.At, DateTimeKind.Utc), row.Actor, row.Kind, row.TaskId, row.ProjectId,
        row.MachineId, row.LaneId, row.Summary, row.Reason, row.Reversible, row.ReverseAction, ParseArgs(row.ReverseArgsJson),
        row.ReversedById, row.Audience, row.Status, Utc(row.DeferredUntil), row.Recommendation, row.AmountUsd,
        Utc(row.ResolvedAt), row.ResolvedBy, row.OwnerNote);

    private static DateTime? Utc(DateTime? value) => value is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;

    private static JsonElement? ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
