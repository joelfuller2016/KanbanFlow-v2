using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetCardEventView(
    int Id, int TaskId, string Kind, string Actor, string? MachineId, string? LaneId,
    string Message, string? Detail, DateTime CreatedAt);

public sealed record FleetCardChecklistItemView(
    int Id, int Position, string Text, bool Done, string? DoneBy, DateTime? DoneAt);

public sealed record FleetCardBoardView(
    int TaskId, string Stage, string Status, string? Lane, string? MachineId, string? PrUrl,
    int CompletedCount, int ChecklistCount, string? LastStatus, DateTime? LastStatusAt, string? LastStatusActor,
    IReadOnlyList<FleetCardChecklistItemView> Checklist, IReadOnlyList<FleetCardEventView> Events)
{
    internal FleetStageState? Work { get; init; }
    public bool HasActiveLease { get; init; }
}

public sealed record FleetCardUpdateWrite(
    string? LaneId, string? MachineId, string? Actor, string? Note,
    IReadOnlyList<FleetChecklistTick>? Checklist = null,
    IReadOnlyList<FleetCommitWrite>? Commits = null,
    string? PrUrl = null);

public sealed record FleetChecklistTick(int? Index, string? Text, bool Done);

public sealed record FleetCommitWrite(string? Sha, string? Message);

/// <summary>
/// Writes Fleet card milestones and bot status updates. Heartbeats are not recorded.
/// </summary>
public sealed class FleetCardEventStore(
    IDbContextFactory<AppDbContext> factory,
    TimeProvider clock,
    ITaskService tasks, GitHubReadCache? github = null, FleetHeartbeatStore? heartbeats = null)
{
    public const int StatusNoteMaxLength = 500;
    public static readonly TimeSpan UpdateInterval = TimeSpan.FromMinutes(1);

    public async Task RecordAsync(
        int taskId, string kind, string actor, string message,
        string? machineId = null, string? laneId = null, string? detail = null,
        CancellationToken ct = default)
    {
        var plain = FleetBotText.Fit(FleetBotText.RequirePlain(message, "Event message", int.MaxValue), 2_000);
        var who = string.IsNullOrWhiteSpace(actor) ? "fleet" : actor.Trim();
        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        db.FleetCardEvents.Add(new FleetCardEvent
        {
            TaskId = taskId,
            Kind = kind,
            Actor = who.Length > 200 ? who[..200] : who,
            MachineId = machineId,
            LaneId = laneId,
            Message = plain,
            Detail = string.IsNullOrWhiteSpace(detail) ? null : FleetBotText.Fit(FleetBotText.ToPlain(detail), 2_000),
            CreatedAt = clock.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesWithAuditAsync(who, ct);
    }

    public async Task TryRecordAsync(
        int taskId, string kind, string actor, string message,
        string? machineId = null, string? laneId = null, string? detail = null,
        CancellationToken ct = default)
    {
        try { await RecordAsync(taskId, kind, actor, message, machineId, laneId, detail, ct); }
        catch (TaskNotFoundException) { }
    }

    public async Task SyncChecklistFromBriefAsync(int taskId, string doneWhen, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await TrackChecklistAsync(db, taskId, doneWhen, ct);
        await db.SaveChangesWithAuditAsync("fleet-brief", ct);
    }

    internal static async Task TrackChecklistAsync(AppDbContext db, int taskId, string doneWhen, CancellationToken ct)
    {
        var items = FleetBotText.ParseDoneWhen(doneWhen);
        var existing = await db.FleetCardChecklistItems.Where(i => i.TaskId == taskId).ToListAsync(ct);
        var kept = new HashSet<int>();
        for (var i = 0; i < items.Count; i++)
        {
            var text = items[i];
            var row = existing.FirstOrDefault(e => string.Equals(e.Text, text, StringComparison.Ordinal));
            if (row is null)
            {
                db.FleetCardChecklistItems.Add(new FleetCardChecklistItem
                {
                    TaskId = taskId,
                    Position = i,
                    Text = text
                });
            }
            else
            {
                row.Position = i;
                kept.Add(row.Id);
            }
        }
        foreach (var row in existing.Where(e => !kept.Contains(e.Id) && items.All(t => !string.Equals(t, e.Text, StringComparison.Ordinal))))
            db.FleetCardChecklistItems.Remove(row);
    }

    public Task<IReadOnlyDictionary<int, string>> MergedPullLabelsAsync(
        IReadOnlyCollection<int> doneTaskIds, CancellationToken ct = default) =>
        FleetCardPull.MergedLabelsAsync(factory, github, doneTaskIds, ct);

    public Task<string?> MergedPullLabelAsync(int taskId, WorkStatus status, CancellationToken ct = default) =>
        FleetCardPull.MergedLabelAsync(factory, github, taskId, status, ct);

    public async Task<FleetCardBoardView> GetBoardAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var taskStatus = await db.Tasks.Where(t => t.Id == taskId)
            .Select(t => (WorkStatus?)t.Status).SingleOrDefaultAsync(ct) ?? throw new TaskNotFoundException(taskId);
        var pipeline = await db.FleetCardPipelines.AsNoTracking().FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        var latest = await db.FleetWorkQueueItems.AsNoTracking().Where(i => i.TaskId == taskId)
            .OrderByDescending(i => i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched)
            .ThenByDescending(i => i.Id).FirstOrDefaultAsync(ct);
        var queue = FleetWorkQueueStatuses.IsActive(latest?.Status) ? latest : null;
        var lease = await db.FleetTaskLeases.AsNoTracking().FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        var packet = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => h.TaskId == taskId && h.Packet)
            .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        var checklist = await db.FleetCardChecklistItems.AsNoTracking()
            .Where(i => i.TaskId == taskId)
            .OrderBy(i => i.Position).ThenBy(i => i.Id)
            .ToListAsync(ct);
        var events = await db.FleetCardEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync(ct);
        var phases = await db.FleetPhaseEvents.AsNoTracking().Where(e => e.TaskId == taskId).ToListAsync(ct);
        var repo = await FleetRepoResolver.ResolveForTaskAsync(db, taskId, ct);
        var last = events.LastOrDefault(e => e.Kind == FleetCardEventKinds.Status) ?? events.LastOrDefault();
        var active = lease?.ExpiresAt > clock.GetUtcNow().UtcDateTime ? lease : null;
        var phase = active == null ? null : phases
            .Where(e => e.LeaseId == active.Id && e.OccurredAt >= active.AcquiredAt)
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).FirstOrDefault()?.Phase;
        var stage = taskStatus == WorkStatus.Done ? FleetPipelineStages.Done : pipeline?.Stage;
        var latestStatus = taskStatus == WorkStatus.Done ? FleetWorkQueueStatuses.Done : latest?.Status;
        var work = FleetStageState.Resolve(stage, queue?.Stage, latestStatus,
            active?.LaneId, active?.MachineId, phase);
        if (work != null && (pipeline != null || queue?.Status == "queued"))
            work = work with { Decision = (await FleetDecision.ReadAsync(db, github, ct, taskId, utcNow: clock.GetUtcNow().UtcDateTime,
                heartbeats: heartbeats ?? new FleetHeartbeatStore(factory, clock, new FleetWorkerOptions()))).GetValueOrDefault(taskId) };
        var status = taskStatus == WorkStatus.Done ? FleetWorkQueueStatuses.Done : queue?.Status
            ?? (string.Equals(stage, FleetPipelineStages.Done, StringComparison.OrdinalIgnoreCase) ? FleetWorkQueueStatuses.Done : "");
        return new(
            taskId,
            stage ?? "",
            status,
            lease?.LaneId ?? queue?.DispatchedLaneId,
            lease?.MachineId ?? queue?.DispatchedMachineId ?? pipeline?.PreferredMachineId,
            work?.Decision?.PrUrl ?? packet?.PrUrl,
            checklist.Count(i => i.Done),
            checklist.Count,
            last is null ? null : FleetQaResult.Display(last.Kind, last.Message, repo),
            last?.CreatedAt,
            last?.Actor,
            checklist.Select(i => new FleetCardChecklistItemView(i.Id, i.Position, i.Text, i.Done, i.DoneBy, i.DoneAt)).ToArray(),
            events.Select(e => ToView(e, repo)).Concat(phases.Select(e => new FleetCardEventView(
                -e.Id, taskId, "phase", $"{e.LaneId} on {e.MachineId}", e.MachineId, e.LaneId,
                string.Join(" · ", new[] { FleetPhaseEventStore.Label(e.Phase), e.Reason, e.Detail }
                    .Where(s => !string.IsNullOrWhiteSpace(s))), e.Detail, e.OccurredAt)))
                .OrderBy(e => e.CreatedAt).ThenBy(e => Math.Abs(e.Id)).ToArray())
        {
            HasActiveLease = active != null, Work = work
        };
    }

    public async Task<IReadOnlyDictionary<int, FleetCardEventView>> LatestStatusByTaskAsync(
        IReadOnlyCollection<int> taskIds, CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return new Dictionary<int, FleetCardEventView>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.FleetCardEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.TaskId) && e.Kind == FleetCardEventKinds.Status)
            .ToListAsync(ct);
        return rows
            .GroupBy(e => e.TaskId)
            .ToDictionary(g => g.Key, g => ToView(g.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).First()));
    }

    internal static async Task<Dictionary<int, string>> LatestStatusMessagesAsync(
        AppDbContext db, int[] taskIds, CancellationToken ct)
    {
        if (taskIds.Length == 0) return [];
        var latestIds = db.FleetCardEvents
            .Where(e => taskIds.Contains(e.TaskId) && e.Kind == FleetCardEventKinds.Status)
            .GroupBy(e => e.TaskId).Select(g => g.Max(e => e.Id));
        return await db.FleetCardEvents.AsNoTracking().Where(e => latestIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.TaskId, e => e.Message, ct);
    }

    public async Task<FleetCardBoardView> PostUpdateAsync(int taskId, FleetCardUpdateWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);
        var actor = string.IsNullOrWhiteSpace(write.Actor) ? laneId : write.Actor.Trim();
        string? machineId = null;
        if (!string.IsNullOrWhiteSpace(write.MachineId))
            machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var note = FleetBotText.RequirePlain(write.Note, "Status note", StatusNoteMaxLength);

        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var limit = await db.FleetLaneUpdateLimits.FirstOrDefaultAsync(l => l.LaneId == laneId, ct);
        if (limit != null && now - limit.LastUpdateAt < UpdateInterval)
            throw new FleetRateLimitException($"Lane {laneId} can post one status update per minute.",
                limit.LastUpdateAt + UpdateInterval - now);
        if (limit is null)
        {
            db.FleetLaneUpdateLimits.Add(new FleetLaneUpdateLimit { LaneId = laneId, LastUpdateAt = now });
        }
        else
        {
            limit.LastUpdateAt = now;
        }

        if (write.Checklist is { Count: > 0 })
            await ApplyChecklistAsync(db, taskId, write.Checklist, actor, now, ct);

        db.FleetCardEvents.Add(new FleetCardEvent
        {
            TaskId = taskId,
            Kind = FleetCardEventKinds.Status,
            Actor = actor,
            MachineId = machineId,
            LaneId = laneId,
            Message = note,
            CreatedAt = now
        });

        if (!string.IsNullOrWhiteSpace(write.PrUrl))
        {
            var pr = FleetCoordination.NormalizeGitHubPrUrl(write.PrUrl);
            var already = await db.FleetCardEvents.AsNoTracking()
                .AnyAsync(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.PrOpened && e.Detail == pr, ct);
            if (!already)
            {
                db.FleetCardEvents.Add(new FleetCardEvent
                {
                    TaskId = taskId,
                    Kind = FleetCardEventKinds.PrOpened,
                    Actor = actor,
                    MachineId = machineId,
                    LaneId = laneId,
                    Message = FleetBotText.RequirePlain($"PR opened: {pr}", "PR event", 2_000),
                    Detail = pr,
                    CreatedAt = now
                });
            }
        }

        if (write.Commits is { Count: > 0 })
        {
            foreach (var commit in write.Commits)
            {
                var sha = FleetCoordination.RequireText(commit.Sha, "Commit SHA", 40);
                if (sha.Length < 7 || sha.Any(ch => !Uri.IsHexDigit(ch)))
                    throw new ValidationException("Commit SHA must be 7 to 40 hex characters.");
                var shortSha = sha.Length > 7 ? sha[..7] : sha;
                var message = FleetBotText.RequirePlain(commit.Message, "Commit message", 200);
                db.FleetCardEvents.Add(new FleetCardEvent
                {
                    TaskId = taskId,
                    Kind = FleetCardEventKinds.Commit,
                    Actor = actor,
                    MachineId = machineId,
                    LaneId = laneId,
                    Message = $"{shortSha} {message}",
                    Detail = sha.ToLowerInvariant(),
                    CreatedAt = now
                });
            }
        }

        await db.SaveChangesWithAuditAsync(actor, ct);
        await tasks.AddCommentAsync(taskId, note, actor, CommentType.Note, actor, ct);
        return await GetBoardAsync(taskId, ct);
    }

    public async Task RecordPrOpenedAsync(int taskId, string? prUrl, string actor, string? machineId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prUrl)) return;
        await using var db = await factory.CreateDbContextAsync(ct);
        var already = await db.FleetCardEvents.AsNoTracking()
            .AnyAsync(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.PrOpened && e.Detail == prUrl, ct);
        if (already) return;
        await RecordAsync(taskId, FleetCardEventKinds.PrOpened, actor, $"PR opened: {prUrl}", machineId, null, prUrl, ct);
    }

    private static async Task ApplyChecklistAsync(
        AppDbContext db, int taskId, IReadOnlyList<FleetChecklistTick> ticks, string actor, DateTime now, CancellationToken ct)
    {
        var items = await db.FleetCardChecklistItems.Where(i => i.TaskId == taskId).OrderBy(i => i.Position).ToListAsync(ct);
        if (items.Count == 0)
            throw new ValidationException("This card has no done-when checklist yet. Save the brief first.");
        foreach (var tick in ticks)
        {
            FleetCardChecklistItem? item = null;
            if (tick.Index is int index)
                item = items.FirstOrDefault(i => i.Position == index);
            if (item is null && !string.IsNullOrWhiteSpace(tick.Text))
            {
                var text = FleetBotText.ToPlain(tick.Text);
                item = items.FirstOrDefault(i => string.Equals(i.Text, text, StringComparison.OrdinalIgnoreCase));
            }
            if (item is null)
                throw new ValidationException("Checklist tick must name an existing done-when item by index or text.");
            item.Done = tick.Done;
            item.DoneBy = tick.Done ? actor : null;
            item.DoneAt = tick.Done ? now : null;
        }
    }

    private static FleetCardEventView ToView(FleetCardEvent row, string? repo = null) =>
        new(row.Id, row.TaskId, row.Kind, row.Actor, row.MachineId, row.LaneId,
            FleetQaResult.Display(row.Kind, row.Message, repo), row.Detail, row.CreatedAt);
}
