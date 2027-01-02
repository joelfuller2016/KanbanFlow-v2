using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace KanbanFlow.Services;

/// <summary>Audited persistence for board writes outside the established domain event methods.</summary>
public static class ChangeAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> SaveChangesWithAuditAsync(this AppDbContext db, string? actor = null, CancellationToken ct = default)
    {
        db.ChangeTracker.DetectChanges();
        var entries = db.ChangeTracker.Entries().Where(IsCandidate).ToList();
        if (entries.Count == 0) return await db.SaveChangesAsync(ct);
        var attribution = string.IsNullOrWhiteSpace(actor) ? db.DefaultAuditActor : actor.Trim();
        if (attribution.Length > 200) throw new ValidationException("Audit actor must be at most 200 characters.");

        // Reserve the SQLite writer before reading actual persisted values. Detached UI objects
        // may already be edited when attached, so ChangeTracker originals alone are insufficient.
        await using var owned = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var transaction = db.Database.CurrentTransaction!;
        var savepoint = owned is null ? "audit_" + Guid.NewGuid().ToString("N") : null;
        if (savepoint is not null) await transaction.CreateSavepointAsync(savepoint, ct);
        var added = db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added)
            .Select(e => (Entry: e, Values: e.Properties.Select(p => (p.Metadata.Name, p.CurrentValue, p.IsTemporary)).ToList())).ToList();

        try
        {
            var persisted = await ReadPersistedValuesAsync(db, entries, ct);
            var pending = new List<Pending>();
            foreach (var entry in entries)
            {
                var state = entry.State;
                var type = entry.Entity is TaskItem ? "Task" : entry.Metadata.ClrType.Name;
                var beforeValues = persisted.GetValueOrDefault(entry);
                if (state != EntityState.Added && beforeValues is null) continue; // the normal save reports the stale write
                var before = beforeValues is null ? null : Snapshot(beforeValues);
                var after = state == EntityState.Deleted ? null : before is null ? Snapshot(entry.CurrentValues) : new Dictionary<string, object?>(before);
                if (state == EntityState.Modified)
                {
                    foreach (var property in entry.Properties.Where(p => p.IsModified))
                        WriteSnapshotValue(after!, property.Metadata.Name, property.CurrentValue);
                    if (!before!.Any(p => p.Key != "updatedAt" && !Equals(p.Value, after![p.Key])))
                    {
                        if (entry.Metadata.FindProperty("UpdatedAt") is not null)
                        {
                            entry.Property("UpdatedAt").CurrentValue = beforeValues!["UpdatedAt"];
                            entry.Property("UpdatedAt").IsModified = false;
                        }
                        continue;
                    }
                }

                var id = EntityId(entry);
                // Established Task/Idea/etc. services retain their semantic event and comment
                // contracts. Their event already describes this write; do not add a duplicate.
                var entityKey = EntityKey(id!);
                var semanticEvents = db.ChangeTracker.Entries<ActivityEvent>().Where(e => e.State == EntityState.Added &&
                    e.Entity.EntityType == type && (e.Entity.EntityKey == entityKey || (id is int intId && e.Entity.EntityId == intId)) &&
                    e.Entity.EventType != "TaskCommentAdded" &&
                    e.Entity.EventType != "TaskDoneOverridden" &&
                    e.Entity.EventType != "TaskStartOverridden").ToList();
                if (semanticEvents.Count > 0)
                {
                    // Keep the semantic contract, but reconcile it with persisted values. An
                    // ordinary edit may have read before another client changed an untouched field.
                    foreach (var semantic in semanticEvents)
                    {
                        semantic.Entity.EntityKey = entityKey;
                        semantic.Entity.BeforeJson = Reconcile(semantic.Entity.BeforeJson, before);
                        semantic.Entity.AfterJson = Reconcile(semantic.Entity.AfterJson, after);
                        if (string.IsNullOrWhiteSpace(semantic.Entity.Actor)) semantic.Entity.Actor = attribution;
                    }
                    continue;
                }

                pending.Add(new(entry, state, type, before, after));
            }

            var contexts = await ContextLookup.LoadAsync(db, pending.SelectMany(p => new[] { p.Before, p.After }), ct);

            // Keep entity states unaccepted until BOTH the data and its audit rows commit.
            // Raw parameterized inserts avoid a second SaveChanges resubmitting pending entities.
            var affected = await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            var addedContexts = await ContextLookup.LoadAsync(db, pending.Where(p => p.State == EntityState.Added)
                .Select(p => Snapshot(p.Entry.CurrentValues)), ct);
            foreach (var change in pending)
            {
                var after = change.After;
                if (change.State == EntityState.Added) after = Snapshot(change.Entry.CurrentValues);
                var values = after ?? change.Before!;
                var rawId = values.GetValueOrDefault("id") ?? values.GetValueOrDefault("taskId") ?? 0;
                var id = rawId is int intId ? intId : 0;
                var entityKey = EntityKey(rawId);
                var context = (change.State == EntityState.Added ? addedContexts : contexts)
                    .Resolve(change.Type, values, change.Before);
                var action = change.State switch { EntityState.Added => "Created", EntityState.Deleted => "Deleted", _ => "Updated" };
                var eventType = change.Type == "Task" && change.State == EntityState.Modified &&
                    change.Before!.Any(p => p.Key == "sortOrder" && !Equals(p.Value, after![p.Key])) ? "TaskReordered" : change.Type + action;
                var label = values.GetValueOrDefault("name") ?? values.GetValueOrDefault("title") ?? values.GetValueOrDefault("text") ?? rawId;
                var message = $"{change.Type} '{label}' {action.ToLowerInvariant()}";
                var beforeJson = change.Before is null ? null : JsonSerializer.Serialize(change.Before, Json);
                var afterJson = after is null ? null : JsonSerializer.Serialize(after, Json);
                var now = DateTime.UtcNow;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO ActivityEvents (ProjectId, EntityType, EntityId, EntityKey, TaskId, RelatedTaskId, Actor, EventType, BeforeJson, AfterJson, Message, CreatedAt)
                    VALUES ({context.ProjectId}, {change.Type}, {id}, {entityKey}, {context.TaskId}, {context.RelatedTaskId}, {attribution}, {eventType}, {beforeJson}, {afterJson}, {message}, {now})
                    """, ct);
            }
            if (owned is not null) await owned.CommitAsync(ct);
            else await transaction.ReleaseSavepointAsync(savepoint!, ct);
            db.ChangeTracker.AcceptAllChanges();
            return affected;
        }
        catch
        {
            if (owned is not null) await owned.RollbackAsync(CancellationToken.None);
            else await transaction.RollbackToSavepointAsync(savepoint!, CancellationToken.None);
            // SaveChanges(false) retains modified/deleted state. Restore generated values on new
            // records too, so a failed audit cannot leave a rolled-back ID in a later retry.
            foreach (var item in added)
                foreach (var (name, value, temporary) in item.Values)
                {
                    item.Entry.Property(name).CurrentValue = value;
                    item.Entry.Property(name).IsTemporary = temporary;
                }
            throw;
        }
    }

    private static bool IsCandidate(EntityEntry entry)
    {
        if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) return false;
        // Task creation and comment insertion already have explicit, generated-ID-aware audit
        // methods. They remain the only production writers for those operations.
        if (entry.Entity is TaskItem && entry.State == EntityState.Added) return false;
        if (entry.Entity is TaskComment && entry.State != EntityState.Deleted) return false;
        return entry.Entity is Project or Organization or ProjectDocument or Feature or TaskItem or Subtask or AcceptanceCriterion or Requirement or TaskDependency or TaskComment
            // A project's mail account bindings are project settings (KF-37); synced mail content is not a board edit.
            || entry.Entity is Models.Mail.ProjectMailAccount or Models.Mail.MailLink
            // People and companies a person edits, merges or splits, and project ties (KF-39). Sync writes these with a
            // plain save, so only a person's changes are audited.
            || entry.Entity is Models.Mail.Person or Models.Mail.Company or Models.Mail.PersonAddress or Models.Mail.ProjectTie
            // Files a person adds, uploads, copies or removes with a location (KF-41). Gathering and checks only list
            // what the mail and the providers hold, and write with a plain save, as sync does for people.
            || entry.Entity is Models.Files.ProjectFile
            || entry.Entity is FleetProjectMemoryNote or FleetTaskHandoff or FleetTaskLease or FleetTaskLeaseHistory
            || entry.Entity is FleetWorkQueueItem
            || entry.Entity is FleetCardBrief or FleetCardPipeline or FleetCleanupItem or FleetDeployment
            || entry.Entity is FleetPhaseEvent or FleetCardEvent or FleetCardChecklistItem or OrchestratorDecision
            || (entry.Entity is ExternalWorkItemLink && entry.State == EntityState.Deleted)
            || (entry.Entity is Idea && entry.State == EntityState.Modified && entry.Property("PromotedProjectId").IsModified)
            || (entry.State == EntityState.Deleted && entry.Metadata.ClrType.Namespace == "KanbanFlow.Models.Workflows")
            || (entry.Entity is Models.Workflows.WorkRequest && entry.State == EntityState.Modified &&
                ((entry.Property("ProjectId").IsModified && entry.Property("ProjectId").CurrentValue is null) ||
                 (entry.Property("FeatureId").IsModified && entry.Property("FeatureId").CurrentValue is null)));
    }

    private static Dictionary<string, object?> Snapshot(PropertyValues values)
    {
        var snapshot = new Dictionary<string, object?>();
        foreach (var property in values.Properties)
            WriteSnapshotValue(snapshot, property.Name, values[property]);
        return snapshot;
    }

    private static void WriteSnapshotValue(Dictionary<string, object?> snapshot, string propertyName, object? value)
    {
        // The retained worker log stays on the task row. Generic audits must not copy
        // that blob into BeforeJson/AfterJson, including when LastWorkerLog itself changes.
        if (propertyName == nameof(TaskItem.LastWorkerLog))
        {
            var log = value as string;
            snapshot["hasLastWorkerLog"] = !string.IsNullOrEmpty(log);
            snapshot["lastWorkerLogLineCount"] = string.IsNullOrEmpty(log)
                ? 0
                : log.Count(c => c == '\n') + 1;
            snapshot["lastWorkerLogSha256"] = TaskService.ComputeLastWorkerLogSha256(log);
            return;
        }

        snapshot[Key(propertyName)] = value;
    }
    private static string? Reconcile(string? snapshot, Dictionary<string, object?>? actual)
    {
        if (snapshot is null || actual is null) return snapshot;
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(snapshot)!;
        return JsonSerializer.Serialize(fields.ToDictionary(p => p.Key,
            p => actual.TryGetValue(Key(p.Key), out var value) ? value : (object?)p.Value), Json);
    }
    private static string Key(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);
    private static int? Int(Dictionary<string, object?> values, string key) => values.GetValueOrDefault(key) is int id && id > 0 ? id : null;

    private static object EntityId(EntityEntry entry) =>
        entry.Metadata.FindProperty("Id") is not null
            ? entry.Property("Id").CurrentValue!
            : entry.Property("TaskId").CurrentValue!;

    private static string EntityKey(object id) => id is Guid guid ? guid.ToString("D")
        : Convert.ToString(id, CultureInfo.InvariantCulture)!;

    private static readonly MethodInfo ReadBatchMethod = typeof(ChangeAudit).GetMethod(nameof(ReadBatchAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    // Read fresh values once per entity type, inside the writer transaction. Using tracked
    // originals for deletes would silently record stale data when another editor saved first.
    private static async Task<Dictionary<EntityEntry, PropertyValues>> ReadPersistedValuesAsync(
        AppDbContext db, IEnumerable<EntityEntry> entries, CancellationToken ct)
    {
        var result = new Dictionary<EntityEntry, PropertyValues>();
        foreach (var group in entries.Where(e => e.State != EntityState.Added).GroupBy(e => e.Metadata))
        {
            var batch = group.ToArray();
            var keyName = KeyProperty(group.Key);
            var read = ReadBatchMethod.MakeGenericMethod(group.Key.ClrType, group.Key.FindProperty(keyName)!.ClrType);
            var values = await (Task<Dictionary<object, PropertyValues>>)read.Invoke(null, [db, batch, keyName, ct])!;
            foreach (var entry in batch)
                if (values.TryGetValue(entry.Property(keyName).CurrentValue!, out var snapshot)) result.Add(entry, snapshot);
        }
        return result;
    }

    private static async Task<Dictionary<object, PropertyValues>> ReadBatchAsync<TEntity, TKey>(
        AppDbContext db, EntityEntry[] entries, string keyName, CancellationToken ct) where TEntity : class where TKey : notnull
    {
        var keys = entries.Select(e => (TKey)e.Property(keyName).CurrentValue!).Distinct().ToArray();
        var rows = await db.Set<TEntity>().AsNoTracking().Where(e => keys.Contains(EF.Property<TKey>(e, keyName))).ToListAsync(ct);
        return rows.Select(e => db.Entry(e).CurrentValues).ToDictionary(v => v[keyName]!, v => v);
    }

    private static string KeyProperty(Microsoft.EntityFrameworkCore.Metadata.IEntityType type) =>
        type.FindProperty("Id") is not null ? "Id" : "TaskId";

    private sealed class ContextLookup
    {
        private readonly Dictionary<int, int?> tasks = [];
        private readonly Dictionary<int, int?> features = [];
        private readonly Dictionary<Guid, int?> requests = [];
        private readonly Dictionary<Guid, AuditContext> workItems = [];

        public static async Task<ContextLookup> LoadAsync(AppDbContext db, IEnumerable<Dictionary<string, object?>?> snapshots, CancellationToken ct)
        {
            var values = snapshots.OfType<Dictionary<string, object?>>().ToArray();
            var taskIds = values.SelectMany(v => new[] { Int(v, "taskItemId"), Int(v, "taskId") }).OfType<int>().Distinct().ToArray();
            var featureIds = values.Select(v => Int(v, "featureId")).OfType<int>().Distinct().ToArray();
            var requestIds = values.Select(v => v.GetValueOrDefault("requestId")).OfType<Guid>().Distinct().ToArray();
            var workItemIds = values.Select(v => v.GetValueOrDefault("workItemId")).OfType<Guid>().Distinct().ToArray();
            var lookup = new ContextLookup();
            if (taskIds.Length > 0)
                foreach (var row in await db.Tasks.Where(t => taskIds.Contains(t.Id)).Select(t => new { t.Id, t.Feature.ProjectId }).ToListAsync(ct))
                    lookup.tasks.Add(row.Id, row.ProjectId);
            if (featureIds.Length > 0)
                foreach (var row in await db.Features.Where(f => featureIds.Contains(f.Id)).Select(f => new { f.Id, f.ProjectId }).ToListAsync(ct))
                    lookup.features.Add(row.Id, row.ProjectId);
            if (requestIds.Length > 0)
                foreach (var row in await db.WorkRequests.Where(r => requestIds.Contains(r.Id)).Select(r => new { r.Id, r.ProjectId }).ToListAsync(ct))
                    lookup.requests.Add(row.Id, row.ProjectId);
            if (workItemIds.Length > 0)
                foreach (var row in await db.PlannedTasks.Where(w => workItemIds.Contains(w.Id))
                    .Select(w => new { w.Id, w.TaskItemId, w.Task.Feature.ProjectId }).ToListAsync(ct))
                    lookup.workItems.Add(row.Id, new(row.ProjectId, row.TaskItemId, null));
            return lookup;
        }

        public AuditContext Resolve(string type, Dictionary<string, object?> values, Dictionary<string, object?>? before)
        {
            var taskId = type == "Task" ? Int(values, "id")
                : type is nameof(ExternalWorkItemLink) or nameof(FleetTaskHandoff) or nameof(FleetTaskLease) or nameof(FleetTaskLeaseHistory) or nameof(FleetWorkQueueItem) or nameof(FleetCardBrief) or nameof(FleetCardPipeline) or nameof(FleetCleanupItem) or nameof(FleetDeployment) or nameof(FleetPhaseEvent) or nameof(FleetCardEvent) or nameof(FleetCardChecklistItem) or nameof(OrchestratorDecision)
                    ? Int(values, "taskId") : Int(values, "taskItemId");
            var previousTaskId = before is null ? null
                : type is nameof(ExternalWorkItemLink) or nameof(FleetTaskHandoff) or nameof(FleetTaskLease) or nameof(FleetTaskLeaseHistory) or nameof(FleetWorkQueueItem) or nameof(FleetCardBrief) or nameof(FleetCardPipeline) or nameof(FleetCleanupItem) or nameof(FleetDeployment) or nameof(FleetPhaseEvent) or nameof(FleetCardEvent) or nameof(FleetCardChecklistItem) or nameof(OrchestratorDecision)
                    ? Int(before, "taskId") : Int(before, "taskItemId");
            var relatedTaskId = Int(values, "dependsOnTaskItemId") ?? (previousTaskId != taskId ? previousTaskId : null);
            taskId ??= previousTaskId;
            var projectId = type == "Project" ? Int(values, "id") : Int(values, "projectId");
            if (projectId is null && before is not null) projectId = Int(before, "projectId");
            if (type == "Idea") projectId = Int(values, "promotedProjectId") ?? (before is null ? null : Int(before, "promotedProjectId"));
            var featureId = type == "Feature" ? Int(values, "id") : Int(values, "featureId");
            if (projectId is null && taskId is int task)
                projectId = tasks.GetValueOrDefault(task);
            if (projectId is null && featureId is int feature)
                projectId = features.GetValueOrDefault(feature);
            if (projectId is null && values.GetValueOrDefault("requestId") is Guid requestId)
                projectId = requests.GetValueOrDefault(requestId);
            if (type == "TaskEvidence" && values.GetValueOrDefault("workItemId") is Guid workItemId)
            {
                var parent = workItems.GetValueOrDefault(workItemId);
                taskId = parent?.TaskId;
                projectId = parent?.ProjectId;
            }
            return new(projectId ?? 0, taskId, relatedTaskId);
        }
    }

    private sealed record AuditContext(int ProjectId, int? TaskId, int? RelatedTaskId);
    private sealed record Pending(EntityEntry Entry, EntityState State, string Type, Dictionary<string, object?>? Before,
        Dictionary<string, object?>? After);
}
