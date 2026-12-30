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
}

public sealed class FleetWorkPreviewStore(
    IDbContextFactory<AppDbContext> factory, TimeProvider clock)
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

        return await SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            // This takes the write lock before the stored row is read, so two writes cannot both think they are the newest.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (taskId is int id)
                await FleetCoordination.RequireTaskAsync(db, id, ct);

            var row = await db.FleetWorkPreviews
                .FirstOrDefaultAsync(p => p.MachineId == machineId && p.LaneId == laneId, ct);
            if (row is null)
            {
                row = new FleetWorkPreview { MachineId = machineId, LaneId = laneId, Kind = kind };
                db.FleetWorkPreviews.Add(row);
            }
            else if (IsOlder(captured, row, now))
            {
                // The slot has shown something newer since. A delayed sample changes neither its output nor its card.
                return ToView(row);
            }

            var sent = taskId is not null || write.TaskIdProvided;
            if (sent)
            {
                // A caller that sends taskId (even null) replaces the stored card, so a lane with no card
                // stops showing the card of the lane that used this slot before.
                (row.TaskId, row.TaskIdAt) = (taskId, captured);
            }
            else if (row.TaskId is int previous)
            {
                // Text that names another card is about that card, so the previous one no longer describes it.
                var named = FleetBoardComposer.CardInText(terminal, summary, diff);
                if (named is int other && other != previous && await db.Tasks.AnyAsync(t => t.Id == other, ct)
                    || await SlotGotOtherCardAsync(db, row, previous, summary, terminal, captured, now, ct))
                    (row.TaskId, row.TaskIdAt) = (null, null);
            }
            row.TaskIdSent = sent;
            row.Kind = kind;
            row.SummaryText = summary;
            row.TerminalTail = terminal;
            row.DiffSummary = diff;
            row.ContentType = contentType;
            row.ImageBytes = image;
            row.CapturedAt = captured;
            row.UpdatedAt = now;
            await db.SaveChangesWithAuditAsync("fleet-preview", ct);
            await transaction.CommitAsync(ct);
            return ToView(row);
        }, ct);
    }

    /// <summary>
    /// A row from a clock that runs ahead is no newer than its arrival. Otherwise correcting that clock would block the
    /// slot until the time of the row had passed.
    /// </summary>
    private static bool IsOlder(DateTime captured, FleetWorkPreview row, DateTime now) =>
        captured < (captured <= now && row.UpdatedAt < row.CapturedAt ? row.UpdatedAt : row.CapturedAt);

    /// <summary>
    /// True when a lease or heartbeat gave the slot another card after the stored one was sent and before this preview
    /// was captured. It may name the slot, or the lane that reports from it.
    /// </summary>
    private async Task<bool> SlotGotOtherCardAsync(
        AppDbContext db, FleetWorkPreview row, int previous, string? summary, string? terminal,
        DateTime captured, DateTime now, CancellationToken ct)
    {
        var (machineId, laneId) = (row.MachineId, row.LaneId);
        // Rows from before TaskIdAt do not say when their card was sent, so any evidence counts.
        var since = row.TaskIdAt ?? (row.TaskIdSent ? row.CapturedAt : DateTime.MinValue);
        var leases = (await (
            from lease in db.FleetTaskLeases.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
            where lease.MachineId == machineId && lease.ExpiresAt > now && lease.AcquiredAt <= captured
            select new { lease, task.Feature.ProjectId }).ToListAsync(ct))
            .Select(l => FleetLeaseStore.ToView(l.lease, l.ProjectId)).ToArray();
        var beats = (await HeartbeatsAsync(db, machineId, captured, now, ct)).Where(b => b.At >= since).ToArray();
        if (!leases.Any(l => l.TaskId != previous) && !beats.Any(b => b.Card != previous)) return false;

        Func<string, int, bool>? names = null;
        async Task<bool> MeansSlot(string? name, int card)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (StationLogic.Same(name, laneId)) return true;
            if (names is null)
            {
                var stored = (await db.FleetWorkPreviews.AsNoTracking().Where(p => p.MachineId == machineId)
                    .Select(p => new FleetWorkPreview
                    {
                        MachineId = p.MachineId, LaneId = p.LaneId, TaskId = p.TaskId, TaskIdSent = p.TaskIdSent, TaskIdAt = p.TaskIdAt,
                        Kind = p.Kind, SummaryText = p.SummaryText, TerminalTail = p.TerminalTail, CapturedAt = p.CapturedAt
                    }).ToListAsync(ct)).Select(ToView).ToArray();
                var incoming = ToView(new() { MachineId = machineId, LaneId = laneId, Kind = "terminal", SummaryText = summary, TerminalTail = terminal, CapturedAt = captured });
                var assignments = await SlotAssignmentsAsync(db, now, ct);
                var ids = stored.SelectMany(CardsOf).Append(card).Concat(beats.Select(b => b.Card)).Distinct().ToArray();
                var owners = await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id))
                    .Select(t => new { t.Id, t.Feature.ProjectId }).ToDictionaryAsync(t => t.Id, t => t.ProjectId, ct);
                names = FleetLaneReportSet.NamesOfSlot(incoming, stored, leases, assignments, owners, now);
            }
            return names(name, card);
        }

        var held = new List<FleetTaskLeaseView>();
        foreach (var lease in leases)
            if (await MeansSlot(lease.LaneId, lease.TaskId)) held.Add(lease);
        if (held.Any(l => l.TaskId == previous)) return false;
        if (held.Any(l => l.AcquiredAt >= since)) return true;
        foreach (var beat in beats)
            if (await MeansSlot(beat.Lane, beat.Card)) return beat.Card != previous;
        return false;
    }

    /// <summary>
    /// The lanes and existing cards of the fresh heartbeats received before the preview was captured, newest first, for
    /// senders that take no lease. Only PCs send heartbeats, so a VM of the same name is never meant.
    /// </summary>
    private static async Task<IReadOnlyList<(string? Lane, int Card, DateTime At)>> HeartbeatsAsync(
        AppDbContext db, string machineId, DateTime captured, DateTime now, CancellationToken ct)
    {
        if (!machineId.StartsWith("pc:", StringComparison.OrdinalIgnoreCase)) return [];
        var pc = machineId[3..].ToLowerInvariant();
        var cutoff = now - FleetBoardComposer.QuietAfter;
        var beats = await db.FleetPcHeartbeats.AsNoTracking()
            .Where(h => h.MachineName.ToLower() == pc && h.ReceivedAt >= cutoff && h.ReceivedAt <= captured)
            .OrderByDescending(h => h.ReceivedAt)
            .Select(h => new { h.WorktreeBranch, h.CardId, h.EngineStatus, h.ReceivedAt }).ToListAsync(ct);
        var found = new List<(string?, int, DateTime)>();
        foreach (var beat in beats)
        {
            foreach (var card in new[] { beat.CardId, FleetBoardComposer.ParseCardNumber(beat.EngineStatus) })
            {
                if (card is not int id || !await db.Tasks.AnyAsync(t => t.Id == id, ct)) continue;
                found.Add((beat.WorktreeBranch, id, beat.ReceivedAt));
                break;
            }
        }
        return found;
    }

    public async Task<FleetWorkPreviewView?> GetAsync(string key, CancellationToken ct = default)
    {
        var parsed = ParseKey(key);
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await FindAsync(db, parsed, ct);
        return row is null ? null : ToView(row);
    }

    public async Task<(FleetWorkPreviewView View, byte[] Bytes, string ContentType)?> GetImageAsync(
        string key, CancellationToken ct = default)
    {
        var parsed = ParseKey(key);
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await FindAsync(db, parsed, ct);
        if (row?.ImageBytes is not { Length: > 0 } bytes)
            return null;
        return (ToView(row), bytes, row.ContentType ?? "image/png");
    }

    public async Task<IReadOnlyList<FleetWorkPreviewView>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.FleetWorkPreviews.AsNoTracking().ToListAsync(ct);
        return rows.Select(ToView).ToArray();
    }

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
        new[] { preview.TaskId, FleetLaneReportSet.Parse(preview)?.TaskId, FleetBoardComposer.CardInText(preview) }.OfType<int>();

    /// <summary>A board input with everything needed to tell which project each lane works for. Links and memory are left empty.</summary>
    public async Task<FleetBoardInput> BoardInputAsync(
        Project project, IReadOnlyList<TaskItem> tasks, IReadOnlyList<TeamMachine> machines,
        IReadOnlyList<FleetTaskLeaseView> leases, IReadOnlyList<FleetWorkPreviewView> previews,
        IReadOnlyList<FleetAssignment> everyAssignment, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var enabled = everyAssignment.Where(a => a.Enabled).Select(a => (a.MachineId, a.ProjectId)).ToArray();
        return new(project, tasks, machines, leases, previews, new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, now)
        {
            CardProjects = await CardProjectsAsync(
                previews, FleetLaneReportSet.HeartbeatCards(machines).Concat(leases.Select(l => l.TaskId)), ct),
            SlotAssignments = await SlotAssignmentsAsync(now, ct),
            MachineProjects = FleetLaneReportSet.SingleProjectMachines(enabled),
            EnabledProjects = FleetLaneReportSet.ProjectsByMachine(enabled)
        };
    }

    /// <summary>The current card assignments of every project, so a slot shows only its newest.</summary>
    public Task<IReadOnlyList<FleetSlotAssignment>> SlotAssignmentsAsync(CancellationToken ct = default) =>
        SlotAssignmentsAsync(clock.GetUtcNow().UtcDateTime, ct);

    private async Task<IReadOnlyList<FleetSlotAssignment>> SlotAssignmentsAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await SlotAssignmentsAsync(db, now, ct);
    }

    private static async Task<IReadOnlyList<FleetSlotAssignment>> SlotAssignmentsAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var rows = await db.Tasks.AsNoTracking()
            .Where(t => t.Status != WorkStatus.Done
                && (t.Assignee != null && t.Assignee.Contains(" · ") || t.ClaimedBy != null && t.ClaimedBy.Contains(" · ")))
            .Select(t => new { t.Id, t.Status, t.Assignee, t.ClaimedBy, t.ClaimedAt, t.CreatedAt, t.UpdatedAt, t.Feature.ProjectId })
            .ToListAsync(ct);
        return rows.Select(t => FleetSlotAssignment.From(new TaskItem
        {
            Id = t.Id, Name = "", Status = t.Status, Assignee = t.Assignee, ClaimedBy = t.ClaimedBy,
            ClaimedAt = t.ClaimedAt, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt
        }, t.ProjectId, now)).OfType<FleetSlotAssignment>().ToArray();
    }

    public async Task<FleetWorkPreviewView?> FindForLaneAsync(string machineId, string laneId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.FleetWorkPreviews.AsNoTracking()
            .FirstOrDefaultAsync(p => p.MachineId == machineId && p.LaneId == laneId, ct);
        return row is null ? null : ToView(row);
    }

    public static string MakeKey(string machineId, string laneId) =>
        Uri.EscapeDataString(machineId) + "/" + Uri.EscapeDataString(laneId);

    private static async Task<FleetWorkPreview?> FindAsync(
        AppDbContext db, (string? MachineId, string? LaneId, int? TaskId) parsed, CancellationToken ct)
    {
        if (parsed.TaskId is int taskId)
        {
            return await db.FleetWorkPreviews.AsNoTracking()
                .Where(p => p.TaskId == taskId)
                .OrderByDescending(p => p.CapturedAt)
                .FirstOrDefaultAsync(ct);
        }

        return await db.FleetWorkPreviews.AsNoTracking()
            .FirstOrDefaultAsync(p => p.MachineId == parsed.MachineId && p.LaneId == parsed.LaneId, ct);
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

    private static FleetWorkPreviewView ToView(FleetWorkPreview row) =>
        new(row.Id, row.MachineId, row.LaneId, row.TaskId, row.Kind,
            row.SummaryText, row.TerminalTail,
            row.DiffSummary, row.ContentType, row.ImageBytes is { Length: > 0 }, row.CapturedAt,
            MakeKey(row.MachineId, row.LaneId)) { TaskIdSent = row.TaskIdSent, TaskIdAt = row.TaskIdAt };
}
