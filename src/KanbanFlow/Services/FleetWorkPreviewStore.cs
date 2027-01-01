using System.Linq.Expressions;
using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetWorkPreviewWrite(
    string? MachineId,
    string? LaneId,
    int? TaskId,
    string? Kind,
    string? SummaryText,
    string? TerminalTail,
    string? DiffSummary,
    string? ContentType,
    byte[]? ImageBytes,
    DateTimeOffset? CapturedAt,
    bool TaskIdProvided = false);

public sealed record FleetWorkPreviewView(
    int Id, string MachineId, string LaneId, int? TaskId, string Kind,
    string? SummaryText, string? TerminalTail, string? DiffSummary,
    string? ContentType, bool HasImage, DateTime CapturedAt, string Key)
{
    /// <summary>
    /// True when the sender gave <see cref="TaskId"/> with this very preview. Otherwise the card was kept from an
    /// earlier update and may belong to the slot's previous lane. Used for placement only, so the API does not return it.
    /// </summary>
    [JsonIgnore]
    public bool TaskIdSent { get; init; }

    /// <summary>When the card, or the statement that there is none, was last sent. Null when that is not known.</summary>
    [JsonIgnore]
    public DateTime? TaskIdAt { get; init; }

    /// <summary>True when the sender said that the lane has no card, and nothing has replaced that since.</summary>
    [JsonIgnore]
    public bool CardCleared => TaskId is null && (TaskIdSent || TaskIdAt is not null);

    /// <summary>The card that a lease, claim, heartbeat or earlier header had given the slot when this was captured.</summary>
    [JsonIgnore]
    public int? HolderId { get; init; }

    [JsonIgnore]
    public DateTime? HolderAt { get; init; }

    /// <summary>
    /// True when this card comes from a claim that does not say whether it means the PC or a VM of its name. Where both
    /// exist it tells nothing, and <see cref="StatedTaskId"/> is what is known without it.
    /// </summary>
    [JsonIgnore]
    public bool HolderInferred { get; init; }

    [JsonIgnore]
    public int? StatedTaskId { get; init; }

    /// <summary>With no <see cref="StatedTaskId"/> this is when the lane said that it has none.</summary>
    [JsonIgnore]
    public DateTime? StatedAt { get; init; }

    /// <summary>When the run known without that claim began.</summary>
    [JsonIgnore]
    public DateTime? StatedSince { get; init; }

    /// <summary>The project that the lane gave for that run. See <see cref="RunProjectId"/>.</summary>
    [JsonIgnore]
    public int? StatedProjectId { get; init; }

    internal string? StatedRevision { get; init; }

    /// <summary>When this output reached the hub. It tells the order of what has the same time.</summary>
    [JsonIgnore]
    public FleetSlotArrival? Arrival { get; init; }

    /// <summary>What is known without a claim that may mean another machine of this name.</summary>
    internal FleetWorkPreviewView WithoutInferredClaim() => !HolderInferred ? this : this with
    {
        TaskId = StatedTaskId, TaskIdAt = StatedAt, TaskIdSent = TaskIdSent && TaskId == StatedTaskId, HolderId = null, HolderAt = null,
        CardSince = StatedSince, RunProjectId = StatedProjectId, HolderInferred = false, Revision = StatedRevision ?? Revision
    };

    /// <summary>The project that a lane without a card gave for its present run, which this preview may leave out.</summary>
    [JsonIgnore]
    public int? RunProjectId { get; init; }

    /// <summary>
    /// True when the first line is about other work, so nothing in it counts for this. It is still part of the output that
    /// people see.
    /// </summary>
    [JsonIgnore]
    public bool FirstLineRejected { get; init; }

    /// <summary>The terminal text that says something about this work.</summary>
    [JsonIgnore]
    public string? OwnTail => !FirstLineRejected || TerminalTail is null ? TerminalTail
        : TerminalTail.IndexOf('\n') is >= 0 and var end ? TerminalTail[(end + 1)..] : null;

    /// <summary>When the slot changed to this card, so older facts about the slot are about earlier work. Null when not known.</summary>
    [JsonIgnore]
    public DateTime? CardSince { get; init; }

    /// <summary>True when only the text names the card. That places the output, but does not outrank a heartbeat about the slot.</summary>
    [JsonIgnore]
    public bool CardFromText { get; init; }

    /// <summary>The name the lane in this slot last gave itself, which this preview may leave out.</summary>
    [JsonIgnore]
    public string? LaneName { get; init; }

    [JsonIgnore]
    public DateTime? LaneNameSince { get; init; }

    /// <summary>Changes with the stored output and with its card. An image address carries it, so it never shows a later owner's image.</summary>
    [JsonIgnore]
    public string? Revision { get; init; }

    /// <summary>The address of the image, bound to this output and its card.</summary>
    [JsonIgnore]
    public string ImageSrc => "/api/fleet/work-preview/" + string.Join("/", Key.Split('/').Select(Uri.EscapeDataString)) + "?v="
        + (Revision ?? new DateTimeOffset(DateTime.SpecifyKind(CapturedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds().ToString());
}

public sealed class FleetWorkPreviewStore(
    IDbContextFactory<AppDbContext> factory, TimeProvider clock, IDiscoveredVms? discovered = null)
{
    public const int MaxImageBytes = 256 * 1024;
    public const int MaxTextChars = 8_000;
    public static readonly IReadOnlyList<string> KnownKinds = ["screenshot", "terminal", "diff", "text"];
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/webp", "image/jpeg", "image/jpg"
    };

    public const string InvalidTaskIdMessage =
        "taskId must be a positive integer. Send null (or an empty form field) to clear the card, or omit it to keep the stored card.";

    public const string FutureCaptureMessage =
        "capturedAt is more than 5 minutes in the future. Check the sender's clock, or omit it to use the server time.";

    public async Task<FleetWorkPreviewView> UpsertAsync(FleetWorkPreviewWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.TaskId is <= 0)
            throw new ValidationException(InvalidTaskIdMessage);
        var machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId ?? "");
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);
        var kind = NormalizeKind(write.Kind);
        var summary = FleetCoordination.OptionalText(write.SummaryText, "summaryText", 500);
        var terminal = BoundText(write.TerminalTail, "terminalTail");
        var diff = BoundText(write.DiffSummary, "diffSummary");
        var image = write.ImageBytes;
        string? contentType = null;
        if (image is { Length: > 0 })
        {
            if (image.Length > MaxImageBytes)
                throw new ValidationException($"Preview image must be at most {MaxImageBytes} bytes.");
            contentType = NormalizeContentType(write.ContentType, image);
        }
        else
        {
            image = null;
        }

        if (image is null && string.IsNullOrWhiteSpace(terminal) && string.IsNullOrWhiteSpace(diff)
            && string.IsNullOrWhiteSpace(summary))
        {
            throw new ValidationException("Send a preview image, terminal tail, diff summary, or summary text.");
        }

        var captured = (write.CapturedAt ?? clock.GetUtcNow()).UtcDateTime;
        var now = clock.GetUtcNow().UtcDateTime;
        // Readers ignore a preview from the future, so storing it would only destroy the lane's last good one.
        if (captured - now > FleetLaneReportSet.ClockSkew)
            throw new ValidationException(FutureCaptureMessage);
        var taskId = write.TaskId;

        var stored = await SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            // This takes the write lock before the stored row is read, so two writes cannot both think they are the newest.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (taskId is int id)
                await FleetCoordination.RequireTaskAsync(db, id, ct);

            var sample = new FleetSlotEvent
            {
                Kind = FleetSlotEventKinds.Preview, MachineId = machineId, LaneId = laneId, ReportedAt = captured, ReceivedAt = now,
                // A caller that sends taskId, even as null, says which card the lane has from this capture on.
                TaskIdSent = taskId is not null || write.TaskIdProvided, TaskId = taskId
            };
            await FleetSlotLedger.SampleAsync(db, sample, summary, terminal, diff, ct);
            // A delayed sample does not change the newer output, but what it says about the slot still counts from its own time.
            var ledger = await FleetSlotLedger.LoadAsync(db, machineId, sample, now, ct);
            var replaced = false;
            var row = ledger.RowOf(laneId);
            if (row is null)
            {
                row = new FleetWorkPreview { MachineId = machineId, LaneId = laneId, Kind = kind };
                db.FleetWorkPreviews.Add(row);
                ledger.Add(row);
                Replace(row);
            }
            else if (!FleetSlotLedger.IsOlder(sample, row))
            {
                Replace(row);
            }
            ledger.Settle();
            await db.SaveChangesWithAuditAsync("fleet-preview", ct);
            var hasImage = replaced ? image is not null : ledger.HadImage(row);
            await transaction.CommitAsync(ct);
            return new StoredPreview(row, hasImage);

            void Replace(FleetWorkPreview target)
            {
                target.Kind = kind;
                target.SummaryText = summary;
                target.TerminalTail = terminal;
                target.DiffSummary = diff;
                target.ContentType = contentType;
                target.ImageBytes = image;
                // The stored image was not read, so nothing else shows that this changes it.
                if (db.Entry(target).State != EntityState.Added) db.Entry(target).Property(p => p.ImageBytes).IsModified = true;
                replaced = true;
                target.EventId = sample.Id;
                target.CapturedAt = sample.At;
                target.ReportedAt = sample.ReportedAt;
                target.UpdatedAt = now;
                target.WriteCount++;
            }
        }, ct);
        await using var read = await factory.CreateDbContextAsync(ct);
        return (await ToViewsAsync(read, [stored], ct))[0];
    }

    public async Task<FleetWorkPreviewView?> GetAsync(string key, CancellationToken ct = default)
    {
        var parsed = ParseKey(key);
        await using var db = await factory.CreateDbContextAsync(ct);
        return await FindAsync(db, parsed, ct);
    }

    public async Task<(FleetWorkPreviewView View, byte[] Bytes, string ContentType)?> GetImageAsync(
        string key, string? revision = null, CancellationToken ct = default)
    {
        var parsed = ParseKey(key);
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await FindAsync(db, parsed, ct) is not { HasImage: true } found)
            return null;
        // The slot can have been written since, so the view is the one of the very row that has these bytes.
        var row = await db.FleetWorkPreviews.AsNoTracking().FirstOrDefaultAsync(p => p.Id == found.Id, ct);
        if (row?.ImageBytes is not { Length: > 0 } bytes)
            return null;
        var view = (await ToViewsAsync(db, [new(row, true)], ct))[0];
        // Only the latest output is stored, so an older address has nothing left to show.
        if (parsed.TaskId is int task && CardOf(view) != task || !string.IsNullOrEmpty(revision) && view.Revision != revision)
            return null;
        return (view, bytes, row.ContentType ?? "image/png");
    }

    public async Task<IReadOnlyList<FleetWorkPreviewView>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await ToViewsAsync(db, await db.FleetWorkPreviews.AsNoTracking().Select(WithoutImage).ToListAsync(ct), ct);
    }

    /// <summary>A stored preview without the bytes of its image, which only the request for that image reads.</summary>
    internal sealed record StoredPreview(FleetWorkPreview Row, bool HasImage);

    internal static readonly Expression<Func<FleetWorkPreview, StoredPreview>> WithoutImage = p => new(
        new FleetWorkPreview
        {
            Id = p.Id, MachineId = p.MachineId, LaneId = p.LaneId, TaskId = p.TaskId, TaskIdSent = p.TaskIdSent,
            TaskIdAt = p.TaskIdAt, TaskIdCleared = p.TaskIdCleared, HolderTaskId = p.HolderTaskId, HolderAt = p.HolderAt, HolderInferred = p.HolderInferred,
            StatedTaskId = p.StatedTaskId, StatedAt = p.StatedAt, StatedSince = p.StatedSince, StatedProjectId = p.StatedProjectId, StatedRunKey = p.StatedRunKey,
            EventId = p.EventId, CardSince = p.CardSince, RunProjectId = p.RunProjectId,
            RunKey = p.RunKey, LaneName = p.LaneName, LaneNameSince = p.LaneNameSince, ReportedAt = p.ReportedAt, Kind = p.Kind,
            SummaryText = p.SummaryText, TerminalTail = p.TerminalTail, DiffSummary = p.DiffSummary, ContentType = p.ContentType, CapturedAt = p.CapturedAt,
            UpdatedAt = p.UpdatedAt, WriteCount = p.WriteCount
            // An empty image is stored as none. Asking for the length instead would make EF read the bytes.
        }, p.ImageBytes != null);

    /// <summary>
    /// The rows as readers see them. Only <see cref="FleetWorkPreview.TaskId"/> has a foreign key, so the cards that other
    /// evidence gave the slot are checked here. One that is gone leaves the lane's card unknown. A card from a claim that may
    /// mean a VM is left out as soon as the hub knows such a VM, so the view, its revision and the lookup by card agree. While
    /// it knows none the mark stays, since a page can still have seen the VM itself.
    /// </summary>
    private async Task<IReadOnlyList<FleetWorkPreviewView>> ToViewsAsync(
        AppDbContext db, IReadOnlyList<StoredPreview> rows, CancellationToken ct)
    {
        var ids = rows.SelectMany(r => new[] { r.Row.HolderTaskId, r.Row.StatedTaskId }).OfType<int>().Distinct().ToArray();
        var known = ids.Length == 0 ? [] : (await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).Select(t => t.Id).ToListAsync(ct)).ToHashSet();
        var vms = rows.Any(r => r.Row.HolderInferred) ? await VmNamesAsync(db, ct) : null;
        return rows.Select(row =>
        {
            var view = ToView(row.Row, row.HasImage);
            if (view.StatedTaskId is int stated && !known.Contains(stated))
                view = view with { StatedTaskId = null, StatedAt = null, StatedSince = null, StatedProjectId = null,
                    StatedRevision = RevisionOf(row.Row, null, stated: true) };
            if (view.HolderId is int holder && !known.Contains(holder))
                view = view with { HolderId = null, HolderAt = null, CardSince = null, Revision = RevisionOf(row.Row, view.TaskId) };
            return view.HolderInferred && (vms is null || vms.Contains(FleetSlotId.Name(view.MachineId))) ? view.WithoutInferredClaim() : view;
        }).ToArray();
    }

    /// <summary>The name of every VM that was discovered, is registered or assigned to a project, or has a lease or a preview.</summary>
    private async Task<HashSet<string>?> VmNamesAsync(AppDbContext db, CancellationToken ct)
    {
        if (discovered is not null && !await discovered.EnsureInventoryAsync(ct)) return null;
        var used = await db.FleetTaskLeases.Select(l => l.MachineId).Union(db.FleetWorkPreviews.Select(p => p.MachineId)).ToListAsync(ct);
        return used.Concat(await FleetAssignmentStore.RegisteredMachinesAsync(db, ct)).Where(FleetSlotId.IsVm).Select(FleetSlotId.Name)
            .Concat(discovered?.Names ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static int? CardOf(FleetWorkPreviewView view) => view.TaskId ?? view.HolderId;

    /// <summary>The project of every card named by these previews or ids. Cards that no longer exist are left out.</summary>
    public async Task<IReadOnlyDictionary<int, int>> CardProjectsAsync(
        IEnumerable<FleetWorkPreviewView> previews, IEnumerable<int> otherCardIds, CancellationToken ct = default)
    {
        var ids = previews.SelectMany(CardsOf).Concat(otherCardIds).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<int, int>();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Feature.ProjectId })
            .ToDictionaryAsync(t => t.Id, t => t.ProjectId, ct);
    }

    private static IEnumerable<int> CardsOf(FleetWorkPreviewView preview) =>
        new[] { preview.TaskId, preview.HolderId, preview.StatedTaskId, FleetLaneReportSet.Parse(preview)?.TaskId }.OfType<int>()
            .Concat(new[] { preview.TerminalTail, preview.SummaryText, preview.DiffSummary }.SelectMany(FleetBoardComposer.CardNumbers));

    /// <summary>A board input with everything needed to tell which project each lane works for. Links and memory are left empty.</summary>
    public async Task<FleetBoardInput> BoardInputAsync(
        Project project, IReadOnlyList<TaskItem> tasks, IReadOnlyList<TeamMachine> machines,
        IReadOnlyList<FleetTaskLeaseView> leases, IReadOnlyList<FleetWorkPreviewView> previews,
        IReadOnlyList<FleetAssignment> everyAssignment, CancellationToken ct = default)
    {
        discovered?.ObserveInventory(machines);
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(ct);
        var enabled = everyAssignment.Where(a => a.Enabled).Select(a => (a.MachineId, a.ProjectId)).ToArray();
        return new(project, tasks, machines, leases, previews, new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, now)
        {
            CardProjects = await CardProjectsAsync(
                previews, FleetLaneReportSet.HeartbeatCards(machines).Concat(leases.Select(l => l.TaskId)), ct),
            SlotAssignments = await SlotAssignmentsAsync(now, ct),
            MachineProjects = FleetLaneReportSet.SingleProjectMachines(enabled),
            EnabledProjects = FleetLaneReportSet.ProjectsByMachine(enabled),
            KnownMachines = [.. await FleetAssignmentStore.RegisteredMachinesAsync(db, ct), .. everyAssignment.Select(a => a.MachineId)]
        };
    }

    /// <summary>Every current lane of the whole fleet with its project, from the same evidence as <see cref="BoardInputAsync"/>.</summary>
    public async Task<IReadOnlyList<FleetPlacedLane>> PlacedLanesAsync(
        IReadOnlyList<TeamMachine> machines, IReadOnlyList<FleetTaskLeaseView> leases,
        IEnumerable<(string MachineId, int ProjectId)> enabledAssignments, CancellationToken ct = default)
    {
        discovered?.ObserveInventory(machines);
        var now = clock.GetUtcNow().UtcDateTime;
        var previews = await ListAsync(ct);
        var enabled = enabledAssignments.ToArray();
        await using var db = await factory.CreateDbContextAsync(ct);
        var lanes = FleetLaneReportSet.Place(previews, leases,
            await CardProjectsAsync(previews, FleetLaneReportSet.HeartbeatCards(machines).Concat(leases.Select(l => l.TaskId)), ct),
            FleetLaneReportSet.SingleProjectMachines(enabled), now, machines, await SlotAssignmentsAsync(now, ct),
            [.. await FleetAssignmentStore.RegisteredMachinesAsync(db, ct), .. enabled.Select(a => a.MachineId)]);
        // The boards know the links of their own cards. Here only the cards whose lane does not settle its own address are read.
        var cards = lanes.Where(l => l.Report is { PullNumber: not null, PullUrl: null }).Select(l => l.Report.TaskId).OfType<int>().Distinct().ToArray();
        if (cards.Length == 0) return lanes;
        var links = (await db.ExternalWorkItemLinks.AsNoTracking().Where(l => cards.Contains(l.TaskId) && l.State == ExternalLinkState.Active)
                .Select(l => new { l.TaskId, Url = l.Url ?? "" }).ToListAsync(ct))
            .Concat(await db.TaskAttachments.AsNoTracking().Where(a => cards.Contains(a.TaskItemId) && a.SourceUrl != "")
                .Select(a => new { TaskId = a.TaskItemId, Url = a.SourceUrl }).ToListAsync(ct))
            .Concat(await db.FleetTaskHandoffs.AsNoTracking().Where(h => cards.Contains(h.TaskId) && h.PrUrl != null)
                .Select(h => new { h.TaskId, Url = h.PrUrl! }).ToListAsync(ct))
            .Concat((await db.Tasks.AsNoTracking().Where(t => cards.Contains(t.Id)).Select(t => new { t.Id, t.Description }).ToListAsync(ct))
                .SelectMany(t => MirroredDescription.PullRequestUrls(t.Description), (t, url) => new { TaskId = t.Id, Url = url }))
            .ToLookup(l => l.TaskId, l => l.Url);
        return [.. lanes.Select(l => l.Report is { PullNumber: not null, PullUrl: null, TaskId: int card }
            ? l with { Report = l.Report with { PullUrl = FleetLaneReportSet.PullUrlOf(l.Report.PullNumber, null, l.Report.PullUrls, links[card]) } } : l)];
    }

    /// <summary>The current card assignments of every project, so a slot shows only its newest.</summary>
    private async Task<IReadOnlyList<FleetSlotAssignment>> SlotAssignmentsAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await SlotAssignmentsAsync(db, now, ct);
    }

    internal static async Task<IReadOnlyList<FleetSlotAssignment>> SlotAssignmentsAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var found = Assigned(await ClaimQuery(db).ToListAsync(ct), now);
        if (found.All(a => FleetSlotId.IsTyped(a.MachineName))) return found;
        var ids = found.Select(a => a.TaskId).ToArray();
        return WithMachine(found, await TypedClaimQuery(db, ids).ToListAsync(ct), await TypedLeaseQuery(db, ids, now).ToListAsync(ct));
    }

    /// <summary>The same for the startup patcher, which does not run asynchronously.</summary>
    internal static IReadOnlyList<FleetSlotAssignment> SlotAssignments(AppDbContext db, DateTime now)
    {
        var found = Assigned([.. ClaimQuery(db)], now);
        var ids = found.Select(a => a.TaskId).ToArray();
        return WithMachine(found, [.. TypedClaimQuery(db, ids)], [.. TypedLeaseQuery(db, ids, now)]);
    }

    private sealed record ClaimRow(
        int Id, WorkStatus Status, string? Assignee, string? ClaimedBy, DateTime? ClaimedAt, DateTime CreatedAt, DateTime UpdatedAt, int ProjectId);

    /// <summary>A claim or lease that says which machine it means.</summary>
    private sealed record TypedSlot(int TaskId, string MachineId, string LaneId, DateTime At);

    private static IQueryable<ClaimRow> ClaimQuery(AppDbContext db) => db.Tasks.AsNoTracking()
        .Where(t => t.Status != WorkStatus.Done
            && (t.Assignee != null && t.Assignee.Contains(" · ") || t.ClaimedBy != null && t.ClaimedBy.Contains(" · ")))
        .Select(t => new ClaimRow(t.Id, t.Status, t.Assignee, t.ClaimedBy, t.ClaimedAt, t.CreatedAt, t.UpdatedAt, t.Feature.ProjectId));

    private static IQueryable<TypedSlot> TypedClaimQuery(AppDbContext db, int[] ids) => db.FleetSlotEvents.AsNoTracking()
        .Where(v => v.Kind == FleetSlotEventKinds.Claim && !v.MachineInferred && v.TaskId != null && ids.Contains(v.TaskId.Value))
        .Select(v => new TypedSlot(v.TaskId!.Value, v.MachineId, v.LaneId, v.At));

    private static IQueryable<TypedSlot> TypedLeaseQuery(AppDbContext db, int[] ids, DateTime now) => db.FleetTaskLeases.AsNoTracking()
        .Where(l => ids.Contains(l.TaskId) && l.ExpiresAt > now).Select(l => new TypedSlot(l.TaskId, l.MachineId, l.LaneId, l.AcquiredAt));

    private static FleetSlotAssignment[] Assigned(IEnumerable<ClaimRow> rows, DateTime now) =>
        rows.Select(t => FleetSlotAssignment.From(new TaskItem
        {
            Id = t.Id, Name = "", Status = t.Status, Assignee = t.Assignee, ClaimedBy = t.ClaimedBy,
            ClaimedAt = t.ClaimedAt, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt
        }, t.ProjectId, now)).OfType<FleetSlotAssignment>().ToArray();

    /// <summary>
    /// The text of a claim may leave out whether it means a PC or a VM. The event of that same claim knows, and so does a lease
    /// that holds the card there now. An earlier claim of the card can have meant the other machine.
    /// </summary>
    private static IReadOnlyList<FleetSlotAssignment> WithMachine(
        IReadOnlyList<FleetSlotAssignment> found, IReadOnlyList<TypedSlot> claims, IReadOnlyList<TypedSlot> leases) =>
        found.Select(a => FleetSlotId.IsTyped(a.MachineName) ? a
            : claims.Where(v => a.StartKnown && v.At == a.AssignedAt).Concat(leases).FirstOrDefault(v => v.TaskId == a.TaskId
                && StationLogic.Same(v.LaneId, a.LaneId) && StationLogic.Same(FleetSlotId.Name(v.MachineId), a.MachineName)) is { } known
            ? a with { MachineName = known.MachineId } : a).ToArray();

    public async Task<FleetWorkPreviewView?> FindForLaneAsync(string machineId, string laneId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await FindAsync(db, (machineId, laneId, null), ct);
    }

    public static string MakeKey(string machineId, string laneId) =>
        Uri.EscapeDataString(machineId) + "/" + Uri.EscapeDataString(laneId);

    /// <summary>The preview of a slot, or the newest one whose output is the card's as every view settles it.</summary>
    private async Task<FleetWorkPreviewView?> FindAsync(
        AppDbContext db, (string? MachineId, string? LaneId, int? TaskId) parsed, CancellationToken ct)
    {
        var rows = db.FleetWorkPreviews.AsNoTracking();
        if (parsed.TaskId is int taskId)
        {
            var possible = await rows.Where(p => p.TaskId == taskId || p.HolderTaskId == taskId || p.StatedTaskId == taskId)
                .OrderByDescending(p => p.CapturedAt).ThenByDescending(p => p.UpdatedAt)
                .ThenByDescending(p => p.EventId).ThenByDescending(p => p.Id).Select(WithoutImage).ToListAsync(ct);
            return (await ToViewsAsync(db, possible, ct)).FirstOrDefault(p => CardOf(p) == taskId);
        }

        var row = await rows.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == parsed.MachineId
            && EF.Functions.Collate(p.LaneId, "NOCASE") == parsed.LaneId).Select(WithoutImage).FirstOrDefaultAsync(ct);
        return row is null ? null : (await ToViewsAsync(db, [row], ct))[0];
    }

    private static (string? MachineId, string? LaneId, int? TaskId) ParseKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ValidationException("Preview key is required.");
        var decoded = Uri.UnescapeDataString(key.Trim());
        if (decoded.StartsWith("task:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(decoded[5..], out var taskId) && taskId > 0)
            return (null, null, taskId);
        if (int.TryParse(decoded, out taskId) && taskId > 0)
            return (null, null, taskId);

        var slash = decoded.IndexOf('/');
        if (slash <= 0 || slash == decoded.Length - 1)
            throw new ValidationException("Preview key must be machineId/laneId or a task id.");
        return (FleetAssignmentStore.NormalizeMachineId(decoded[..slash]),
            FleetCoordination.NormalizeLaneId(decoded[(slash + 1)..]), null);
    }

    private static string NormalizeKind(string? kind)
    {
        var value = string.IsNullOrWhiteSpace(kind) ? "text" : kind.Trim().ToLowerInvariant();
        if (!KnownKinds.Contains(value, StringComparer.Ordinal))
            throw new ValidationException("kind must be screenshot, terminal, diff, or text.");
        return value;
    }

    private static string NormalizeContentType(string? contentType, byte[] image)
    {
        var type = string.IsNullOrWhiteSpace(contentType) ? Sniff(image) : contentType.Trim();
        if (string.Equals(type, "image/jpg", StringComparison.OrdinalIgnoreCase))
            type = "image/jpeg";
        if (!ImageTypes.Contains(type))
            throw new ValidationException("Preview image must be PNG, WebP, or JPEG.");
        return type;
    }

    private static string Sniff(byte[] image)
    {
        if (image.Length >= 8 && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47)
            return "image/png";
        if (image.Length >= 3 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF)
            return "image/jpeg";
        if (image.Length >= 12 && image[0] == (byte)'R' && image[1] == (byte)'I' && image[2] == (byte)'F' && image[3] == (byte)'F'
            && image[8] == (byte)'W' && image[9] == (byte)'E' && image[10] == (byte)'B' && image[11] == (byte)'P')
            return "image/webp";
        throw new ValidationException("Preview image must be PNG, WebP, or JPEG.");
    }

    private static string? BoundText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > MaxTextChars)
            throw new ValidationException($"{name} must be at most {MaxTextChars} characters.");
        return value;
    }

    internal static FleetWorkPreviewView ToView(FleetWorkPreview row, bool hasImage)
    {
        // Deleting the card also leaves the id empty. That does not say that the lane has none.
        var known = row.TaskId is not null || row.TaskIdCleared;
        return new(row.Id, row.MachineId, row.LaneId, row.TaskId, row.Kind,
            row.SummaryText, row.TerminalTail,
            row.DiffSummary, row.ContentType, hasImage, row.CapturedAt,
            MakeKey(row.MachineId, row.LaneId))
        {
            TaskIdSent = known && row.TaskIdSent, TaskIdAt = known ? row.TaskIdAt : null, HolderId = row.HolderTaskId, HolderAt = row.HolderAt,
            HolderInferred = row.HolderInferred, StatedTaskId = row.StatedTaskId, StatedAt = row.StatedAt, StatedSince = row.StatedSince, RunProjectId = row.RunProjectId,
            StatedProjectId = row.StatedProjectId, Arrival = row.EventId is int id ? new(row.UpdatedAt, id) : null, LaneName = row.LaneName, LaneNameSince = row.LaneNameSince, CardSince = row.CardSince,
            Revision = RevisionOf(row, row.TaskId ?? row.HolderTaskId),
            StatedRevision = row.HolderInferred ? RevisionOf(row, row.StatedTaskId, stated: true) : null
        };
    }

    /// <summary>
    /// The run before the dot, so a page knows when the slot changed hands, and the write after it. Times can repeat, so the
    /// run gives what began it and the write is counted. The row id keeps a slot that was stored anew apart.
    /// </summary>
    private static string RevisionOf(FleetWorkPreview row, int? card, bool stated = false)
    {
        var (run, since) = stated ? (row.StatedRunKey, row.StatedSince) : (row.RunKey, row.CardSince);
        return FormattableString.Invariant($"{card ?? 0}-{run ?? (since?.Ticks ?? 0).ToString("x")}.{row.Id}-{row.WriteCount}");
    }

    /// <summary>The run that an image address belongs to. Images of one run may stand in for each other while the next one loads.</summary>
    public static string RunOf(string? imageSrc) =>
        imageSrc?.IndexOf("?v=", StringComparison.Ordinal) is int at and >= 0 ? imageSrc[..at] + "|" + imageSrc[(at + 3)..].Split('.')[0] : imageSrc ?? "";
}
