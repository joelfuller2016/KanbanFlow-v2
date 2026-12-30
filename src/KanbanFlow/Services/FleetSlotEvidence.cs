using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>What gave a slot its card. Only <see cref="Sent"/> can say on its own that there is none.</summary>
public enum FleetSlotSource
{
    Sent,
    Header,
    Text,
    Heartbeat,
    Claim,
    Lease
}

/// <summary>One dated statement about the card of one slot. Only a lease has an end.</summary>
public sealed record FleetSlotEvidence(DateTime At, FleetSlotSource Source, int? TaskId, DateTime? Until = null);

/// <summary>The card of one payload.</summary>
/// <param name="TaskId">The card that the lane itself sent last, while nothing newer replaced it.</param>
/// <param name="SentAt">When that card, or the statement that there is none, was sent.</param>
/// <param name="HolderTaskId">Otherwise the card that newer evidence had given the slot.</param>
public sealed record FleetSlotCard(
    int? TaskId = null, DateTime? SentAt = null, int? HolderTaskId = null, DateTime? HolderAt = null)
{
    /// <summary>When the slot changed to this card, or to none. Null when nothing shows that it ever had something else.</summary>
    public static DateTime? Started(IEnumerable<FleetSlotEvidence> evidence, int? card, DateTime until)
    {
        var known = evidence.Where(e => e.At <= until && e.At != DateTime.MinValue && e.Source != FleetSlotSource.Text)
            .OrderBy(e => e.At).ToArray();
        var before = Array.FindLastIndex(known, e => e.TaskId != card);
        return before < 0 ? null : before + 1 < known.Length ? known[before + 1].At : null;
    }

    /// <summary>
    /// The card a payload captured at this time belongs to: the newest statement up to then, in whatever order the
    /// statements arrived. A heartbeat or claim made while another card's lease held the slot is about another worker.
    /// A card that is only mentioned in text takes the sent card away but gives none, and never undoes a clear.
    /// </summary>
    public static FleetSlotCard At(IEnumerable<FleetSlotEvidence> evidence, DateTime capturedAt)
    {
        var known = evidence.Where(e => e.At <= capturedAt).ToArray();
        FleetSlotEvidence? Newest(Func<FleetSlotEvidence, bool> match) => known.Where(match).MaxBy(e => e.At);
        bool Overruled(FleetSlotEvidence e) => e.Source is FleetSlotSource.Heartbeat or FleetSlotSource.Claim
            && Newest(l => l.Source == FleetSlotSource.Lease && l.At <= e.At && (l.Until is null || l.Until > e.At)) is { } holder
            && holder.TaskId != e.TaskId;

        // Statements with one time stay in the order they arrived, and the last one counts.
        Array.Reverse(known);
        var sent = Newest(e => e.Source == FleetSlotSource.Sent);
        var other = Newest(e => e.Source is not (FleetSlotSource.Sent or FleetSlotSource.Text) && !Overruled(e));
        if (other is not null && (sent is null || other.At >= sent.At && other.TaskId != sent.TaskId))
            return new(HolderTaskId: other.TaskId, HolderAt: other.TaskId is null ? null : other.At);
        if (sent is null || sent.TaskId is not null
            && Newest(e => e.Source == FleetSlotSource.Text) is { } text && text.At >= sent.At && text.TaskId != sent.TaskId) return new();
        return new(sent.TaskId, sent.At == DateTime.MinValue ? null : sent.At);
    }
}

/// <summary>
/// Settles the stored previews of one machine from its dated evidence. It runs in the transaction of the write that adds
/// evidence, so the result depends on what was said and when, not on the order in which it arrived.
/// </summary>
internal sealed class FleetSlotLedger
{
    /// <summary>Old evidence goes after this time, except the newest of each kind for each slot, which still counts.</summary>
    private static readonly TimeSpan KeepEvidence = TimeSpan.FromMinutes(30);

    private readonly string machineId;
    private readonly DateTime now;
    private readonly List<FleetSlotEvent> events;
    private readonly List<FleetWorkPreview> rows;
    private readonly IReadOnlyList<FleetTaskLeaseView> activeLeases;
    private readonly IReadOnlyList<(string LaneId, FleetSlotEvidence Evidence)> given;
    private readonly IReadOnlyDictionary<int, int> cardProjects;

    private FleetSlotLedger(
        string machineId, DateTime now, List<FleetSlotEvent> events, List<FleetWorkPreview> rows,
        IReadOnlyList<FleetTaskLeaseView> activeLeases, IReadOnlyList<(string, FleetSlotEvidence)> given, IReadOnlyDictionary<int, int> cardProjects)
    {
        (this.machineId, this.now, this.events, this.rows) = (machineId, now, events, rows);
        (this.activeLeases, this.given, this.cardProjects) = (activeLeases, given, cardProjects);
    }

    public static async Task<FleetSlotLedger> LoadAsync(AppDbContext db, string machineId, FleetSlotEvent incoming, DateTime now, CancellationToken ct)
    {
        var rows = await db.FleetWorkPreviews.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId).ToListAsync(ct);
        var events = await db.FleetSlotEvents.Where(v => EF.Functions.Collate(v.MachineId, "NOCASE") == machineId).ToListAsync(ct);

        // A row stored before there were events becomes the first ones of its slot.
        foreach (var row in rows.Where(r => !events.Any(v => IsPreview(v, r.LaneId))))
            events.AddRange(FromRow(row));
        incoming.At = Effective(incoming.ReportedAt, now, events);
        events.Add(incoming);
        // Of statements with one time the last one counts, so the order in which they arrived settles a tie.
        events = [.. events.OrderBy(v => v.At).ThenBy(v => v.ReportedAt).ThenBy(v => v.Id == 0 ? int.MaxValue : v.Id)];

        var given = new List<(string, FleetSlotEvidence)>();
        var active = new List<FleetTaskLeaseView>();
        foreach (var lease in await (
                     from lease in db.FleetTaskLeases.AsNoTracking()
                     join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
                     where EF.Functions.Collate(lease.MachineId, "NOCASE") == machineId
                     select new { lease, task.Feature.ProjectId }).ToListAsync(ct))
        {
            if (lease.lease.ExpiresAt > now) active.Add(FleetLeaseStore.ToView(lease.lease, lease.ProjectId));
            given.Add((lease.lease.LaneId, new(lease.lease.AcquiredAt, FleetSlotSource.Lease, lease.lease.TaskId, lease.lease.ExpiresAt)));
        }
        var since = events.Min(v => v.At);
        foreach (var ended in await db.FleetTaskLeaseHistories.AsNoTracking()
                     .Where(h => EF.Functions.Collate(h.MachineId, "NOCASE") == machineId && h.EndedAt >= since).ToListAsync(ct))
            given.Add((ended.LaneId, new(ended.AcquiredAt, FleetSlotSource.Lease, ended.TaskId, ended.EndedAt)));

        // The PC's current heartbeat may be older than the events.
        if (!FleetSlotId.IsVm(machineId))
        {
            var name = FleetSlotId.Name(machineId).ToLowerInvariant();
            foreach (var beat in await db.FleetPcHeartbeats.AsNoTracking().Where(h => h.MachineName.ToLower() == name).ToListAsync(ct))
                if (!string.IsNullOrWhiteSpace(beat.WorktreeBranch) && await CardOfAsync(db, beat.CardId, beat.EngineStatus, ct) is int card)
                    given.Add((beat.WorktreeBranch, new(beat.ReceivedAt, FleetSlotSource.Heartbeat, card)));
        }

        // A claim lives on its card and goes when the card moves on, so the ones seen now are kept as events.
        var twin = "vm:" + FleetSlotId.Name(machineId);
        var hasTwin = await db.FleetTaskLeases.AnyAsync(l => EF.Functions.Collate(l.MachineId, "NOCASE") == twin, ct)
            || await db.FleetWorkPreviews.AnyAsync(p => EF.Functions.Collate(p.MachineId, "NOCASE") == twin, ct);
        foreach (var claim in await FleetWorkPreviewStore.SlotAssignmentsAsync(db, now, ct))
        {
            // A bare name that a VM has too does not tell which of them the claim means.
            if (hasTwin && !FleetSlotId.IsTyped(claim.MachineName)) continue;
            if (!claim.StartKnown || claim.AssignedAt > now || !FleetSlotId.SameMachine(claim.MachineName, machineId)) continue;
            if (events.Any(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == claim.TaskId && v.At == claim.AssignedAt
                    && StationLogic.Same(v.LaneId, claim.LaneId))) continue;
            events.Add(new()
            {
                Kind = FleetSlotEventKinds.Claim, MachineId = machineId, LaneId = claim.LaneId, TaskId = claim.TaskId,
                At = claim.AssignedAt, ReportedAt = claim.AssignedAt, ReceivedAt = now
            });
        }
        foreach (var item in events.Where(v => v.Kind != FleetSlotEventKinds.Preview && v.TaskId is not null))
            given.Add((item.LaneId, new(item.At,
                item.Kind == FleetSlotEventKinds.Claim ? FleetSlotSource.Claim : FleetSlotSource.Heartbeat, item.TaskId)));

        var ids = events.SelectMany(v => new[] { v.TaskId, v.HeaderTaskId, v.TextTaskId }).OfType<int>()
            .Concat(given.Select(g => g.Item2.TaskId).OfType<int>()).Distinct().ToArray();
        var owners = await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).Select(t => new { t.Id, t.Feature.ProjectId })
            .ToDictionaryAsync(t => t.Id, t => t.ProjectId, ct);

        var ledger = new FleetSlotLedger(machineId, now, events, rows, active, given, owners);
        db.FleetSlotEvents.AddRange(events.Where(v => v.Id == 0));
        ledger.Prune(db);
        return ledger;
    }

    /// <summary>The row of a slot, whatever the case of its id.</summary>
    public FleetWorkPreview? RowOf(string laneId) => rows.FirstOrDefault(r => StationLogic.Same(r.LaneId, laneId));

    public void Add(FleetWorkPreview row) => rows.Add(row);

    /// <summary>
    /// A capture time is never later than the arrival. While a clock runs ahead its samples keep their own order, and once
    /// it is corrected nothing it said counts as newer than it was.
    /// </summary>
    private static DateTime Effective(DateTime reported, DateTime now, IEnumerable<FleetSlotEvent> events)
    {
        if (reported <= now) return reported;
        var later = events.Where(v => v.Kind == FleetSlotEventKinds.Preview && v.ReportedAt > v.ReceivedAt && v.ReportedAt >= reported)
            .Select(v => (DateTime?)v.At).Min();
        return later < now ? later.Value : now;
    }

    /// <summary>True when this sample is older than the slot's stored output.</summary>
    public static bool IsOlder(FleetSlotEvent sample, FleetWorkPreview row)
    {
        var at = row.CapturedAt <= row.UpdatedAt ? row.CapturedAt : row.UpdatedAt;
        return sample.At != at ? sample.At < at : sample.ReportedAt < (row.ReportedAt ?? row.CapturedAt);
    }

    /// <summary>Gives every row of the machine the card and lane name that the evidence supports.</summary>
    public void Settle()
    {
        foreach (var row in rows)
        {
            var own = events.LastOrDefault(v => IsPreview(v, row.LaneId) && v.At == row.CapturedAt && v.ReportedAt == (row.ReportedAt ?? row.CapturedAt));
            if (own is null) continue;
            row.LaneName = NameAt(row.LaneId, now) is { } name && !NameMovedOn(row.LaneId, name, now) && now - name.At <= FleetBoardComposer.ReservationWindow
                ? name.LaneName : null;
            var names = events.Where(v => IsPreview(v, row.LaneId) && v.LaneName is not null).ToArray();
            row.LaneNameSince = row.LaneName is null ? null
                : names.Skip(Array.FindLastIndex(names, v => !StationLogic.Same(v.LaneName, row.LaneName)) + 1).FirstOrDefault()?.At;
            row.TaskIdSent = own.TaskIdSent;
            var evidence = events.Where(v => IsPreview(v, row.LaneId)).Select(Stated).OfType<FleetSlotEvidence>()
                .Concat(given.Where(g => Means(row.LaneId, g.LaneId, g.Evidence)).Select(g => g.Evidence)).ToArray();
            var card = own.TaskIdSent ? new(own.TaskId, own.At) : FleetSlotCard.At(evidence, row.CapturedAt);
            row.CardSince = FleetSlotCard.Started(evidence, card.TaskId ?? card.HolderTaskId, row.CapturedAt);
            // A deleted card leaves the lane's card unknown. It does not mean that the lane has none.
            if (card.TaskId is int sent && !cardProjects.ContainsKey(sent) || card.HolderTaskId is int held && !cardProjects.ContainsKey(held)) card = new();
            (row.TaskId, row.TaskIdAt, row.HolderTaskId, row.HolderAt) = (card.TaskId, card.SentAt, card.HolderTaskId, card.HolderAt);
        }
    }

    /// <summary>What one preview said about its card. The id it sent outranks its first line, and that its other text.</summary>
    private FleetSlotEvidence? Stated(FleetSlotEvent item)
    {
        if (item.TaskIdSent) return new(item.At, FleetSlotSource.Sent, item.TaskId);
        if (item.HeaderSent && (item.HeaderTaskId is not int header || cardProjects.ContainsKey(header)))
            return new(item.At, FleetSlotSource.Header, item.HeaderTaskId);
        return item.TextTaskId is int text && cardProjects.ContainsKey(text) ? new(item.At, FleetSlotSource.Text, text) : null;
    }

    /// <summary>
    /// True when a lease, heartbeat or claim made under this name was about this slot. A name counts as the lanes used it at
    /// that time, and where two lanes had it the card decides, as on the boards.
    /// </summary>
    private bool Means(string slot, string name, FleetSlotEvidence evidence)
    {
        if (StationLogic.Same(slot, name)) return true;
        if (Slots.Any(s => StationLogic.Same(s, name)) || NameAt(slot, evidence.At) is not { } own || !StationLogic.Same(own.LaneName, name)
            || NameMovedOn(slot, own, evidence.At)) return false;

        FleetLaneReport Report(string laneId, string laneName, int? card) =>
            new(machineId, laneId, laneName, null, null, null, card, null, null, evidence.At, HasHeader: false);
        // The slot's own card speaks for it, but another one does not speak against it, since the question is what came next.
        var reports = new List<FleetLaneReport> { Report(slot, name, CardAt(slot, evidence.At) == evidence.TaskId ? evidence.TaskId : null) };
        foreach (var other in Slots.Where(s => !StationLogic.Same(s, slot)))
        {
            if (NameAt(other, evidence.At) is not { } used || NameMovedOn(other, used, evidence.At)) continue;
            // A slot without a card then can still show later that it was on something else.
            reports.Add(Report(other, used.LaneName!, CardAt(other, evidence.At) ?? CardAt(other, now)));
        }
        return FleetLaneReportSet.NameMeansFirst(reports, activeLeases, cardProjects, name, evidence.TaskId, now);
    }

    /// <summary>The existing card a slot had by then, from evidence that names the slot itself.</summary>
    private int? CardAt(string slot, DateTime at)
    {
        var card = FleetSlotCard.At(events.Where(v => IsPreview(v, slot)).Select(Stated).OfType<FleetSlotEvidence>()
            .Concat(given.Where(g => StationLogic.Same(g.LaneId, slot)).Select(g => g.Evidence)), at);
        return (card.TaskId ?? card.HolderTaskId) is int id && cardProjects.ContainsKey(id) ? id : null;
    }

    private IEnumerable<string> Slots => events.Where(v => v.Kind == FleetSlotEventKinds.Preview).Select(v => v.LaneId)
        .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The last name a slot gave itself by then, or the first one after when it had given none yet.</summary>
    private FleetSlotEvent? NameAt(string slot, DateTime at)
    {
        var named = events.Where(v => IsPreview(v, slot) && v.LaneName is not null).ToArray();
        return named.Where(v => v.At <= at).Reverse().MaxBy(v => v.At) ?? named.MinBy(v => v.At);
    }

    /// <summary>True when another slot had taken the name by then and this one had shown nothing since, so the lane moved there.</summary>
    private bool NameMovedOn(string slot, FleetSlotEvent name, DateTime by) => events.Any(v => v.Kind == FleetSlotEventKinds.Preview
        && !StationLogic.Same(v.LaneId, slot) && StationLogic.Same(v.LaneName, name.LaneName) && v.At > name.At && v.At <= by
        && !events.Any(before => IsPreview(before, v.LaneId) && before.At <= name.At && StationLogic.Same(before.LaneName, name.LaneName))
        && !events.Any(later => IsPreview(later, slot) && later.At >= v.At && later.At <= by));

    private void Prune(AppDbContext db)
    {
        var cutoff = now - KeepEvidence;
        var needed = new HashSet<FleetSlotEvent>(ReferenceEqualityComparer.Instance);
        foreach (var group in events.GroupBy(v => (v.Kind, Lane: v.LaneId.ToLowerInvariant())))
        foreach (var match in new Func<FleetSlotEvent, bool>[]
                 { _ => true, v => v.TaskIdSent, v => v.HeaderSent, v => v.TextTaskId is not null, v => v.LaneName is not null })
            if (group.Where(match).Reverse().MaxBy(v => v.At) is { } newest) needed.Add(newest);
        db.FleetSlotEvents.RemoveRange(events.Where(v => v.Id != 0 && v.At < cutoff && !needed.Contains(v)));
    }

    private static bool IsPreview(FleetSlotEvent item, string laneId) =>
        item.Kind == FleetSlotEventKinds.Preview && StationLogic.Same(item.LaneId, laneId);

    private static IEnumerable<FleetSlotEvent> FromRow(FleetWorkPreview row)
    {
        FleetSlotEvent Event(DateTime at) => new()
        {
            Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId, At = at, ReportedAt = at, ReceivedAt = row.UpdatedAt
        };
        DateTime Known(DateTime at) => at <= row.UpdatedAt ? at : row.UpdatedAt;
        var shown = Event(Known(row.CapturedAt));
        shown.ReportedAt = row.ReportedAt ?? row.CapturedAt;
        shown.LaneName = row.LaneName ?? FleetLaneReportSet.StatedBy(row.SummaryText, row.TerminalTail).LaneName;
        if (row.TaskId is not null || row.TaskIdAt is not null)
        {
            // Older rows do not say when their card was sent, so any dated evidence is newer.
            var at = Known(row.TaskIdAt ?? (row.TaskIdSent ? row.CapturedAt : DateTime.MinValue));
            var sent = at == shown.At ? shown : Event(at);
            (sent.TaskIdSent, sent.TaskId) = (true, row.TaskId);
            if (!ReferenceEquals(sent, shown)) yield return sent;
        }
        yield return shown;
    }

    /// <summary>Keeps what a heartbeat said about the lane it names. The caller saves.</summary>
    public static async Task RememberHeartbeatAsync(
        AppDbContext db, string machineId, string laneName, int? cardId, string? engineStatus, DateTime now, CancellationToken ct)
    {
        if (await CardOfAsync(db, cardId, engineStatus, ct) is not int card) return;
        db.FleetSlotEvents.Add(new()
        {
            Kind = FleetSlotEventKinds.Heartbeat, MachineId = machineId, LaneId = laneName, TaskId = card, At = now, ReportedAt = now, ReceivedAt = now
        });
        var cutoff = now - KeepEvidence;
        var old = await db.FleetSlotEvents.Where(v => v.Kind == FleetSlotEventKinds.Heartbeat && v.At < cutoff
            && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId).ToListAsync(ct);
        db.FleetSlotEvents.RemoveRange(old.GroupBy(v => v.LaneId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(lane => lane.OrderByDescending(v => v.At).Skip(1)));
    }

    /// <summary>Keeps a claim with its typed machine id, which the text on the card may leave out.</summary>
    public static async Task RememberClaimAsync(
        AppDbContext db, string machineId, string laneId, int taskId, DateTime claimedAt, DateTime now, CancellationToken ct)
    {
        db.FleetSlotEvents.Add(new()
        {
            Kind = FleetSlotEventKinds.Claim, MachineId = machineId, LaneId = laneId, TaskId = taskId,
            At = claimedAt, ReportedAt = claimedAt, ReceivedAt = now
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The card of a heartbeat, when it exists. Its status text counts when no existing card id was sent.</summary>
    internal static async Task<int?> CardOfAsync(AppDbContext db, int? cardId, string? engineStatus, CancellationToken ct)
    {
        foreach (var card in new[] { cardId, FleetBoardComposer.ParseCardNumber(engineStatus) })
            if (card is int id && await db.Tasks.AnyAsync(t => t.Id == id, ct)) return id;
        return null;
    }
}
