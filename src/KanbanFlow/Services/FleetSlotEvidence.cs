using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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

/// <summary>The card of a slot at one time.</summary>
/// <param name="TaskId">The card that the lane itself sent last, while nothing newer replaced it.</param>
/// <param name="SentAt">When that card, or the statement that there is none, was sent.</param>
/// <param name="HolderTaskId">Otherwise the card that newer evidence had given the slot.</param>
public sealed record FleetSlotCard(
    int? TaskId = null, DateTime? SentAt = null, int? HolderTaskId = null, DateTime? HolderAt = null)
{
    /// <summary>True when the lane said that it has no card. Without a card or this, the card is not known.</summary>
    public bool Cleared { get; init; }

    /// <summary>When the present run began or was first seen. Null while the card is not known, or when nothing dates it.</summary>
    public DateTime? Since { get; init; }

    public int? Card => TaskId ?? HolderTaskId;

    /// <summary>
    /// Follows every statement in the order of the times they describe, whatever the order in which they arrived, and
    /// gives the card at the end. Statements with one time count in the order of the list, so the last one wins.
    /// <list type="bullet">
    /// <item>A lease holds the slot from its start to its end. When it ends its card goes, unless the lane stated it itself.</item>
    /// <item>A heartbeat or claim made while another card's lease held the slot is about another worker.</item>
    /// <item>A lease or claim starts a new run even of the same card. A heartbeat or preview of that card only confirms it.</item>
    /// <item>A card that is only mentioned in text takes a sent card away but gives none, and never undoes a clear.</item>
    /// </list>
    /// </summary>
    public static FleetSlotCard At(IEnumerable<FleetSlotEvidence> evidence, DateTime until)
    {
        var steps = evidence.Where(e => e.At <= until && !(e.Until <= e.At)).SelectMany(e => e.Until <= until
                ? new[] { (e.At, Ends: false, Evidence: e), (At: e.Until!.Value, Ends: true, Evidence: e) } : [(e.At, false, e)])
            .OrderBy(s => s.At).ThenBy(s => s.Ends ? 0 : s.Evidence.Source == FleetSlotSource.Lease ? 2 : 1)
            .ThenBy(s => s.Evidence.Source == FleetSlotSource.Lease ? s.Evidence.TaskId : 0);
        var open = new List<FleetSlotEvidence>();
        // The source is null while nothing is known.
        (FleetSlotSource? Source, int? Card, DateTime Stated, DateTime Since) now = default;
        void Set(FleetSlotSource source, int? card, DateTime at) => now = (source, card, at, at);

        foreach (var (at, ends, item) in steps)
        {
            var same = now.Source is not null && now.Card == item.TaskId;
            var stated = now.Source is FleetSlotSource.Sent or FleetSlotSource.Header;
            if (ends)
            {
                open.Remove(item);
                if (!same) continue;
                if (open.LastOrDefault() is { } still) { if (still.TaskId != item.TaskId) Set(FleetSlotSource.Lease, still.TaskId, at); }
                else if (now.Source is FleetSlotSource.Lease or FleetSlotSource.Claim) now = default;
                continue;
            }
            switch (item.Source)
            {
                case FleetSlotSource.Lease:
                    open.Add(item);
                    if (same && stated) now.Since = at;
                    else Set(item.Source, item.TaskId, at);
                    break;
                case FleetSlotSource.Claim or FleetSlotSource.Heartbeat when open.LastOrDefault() is { } holder:
                    // Work under a lease ends with it, so it counts as the lease's.
                    if (holder.TaskId == item.TaskId && !same) Set(FleetSlotSource.Lease, item.TaskId, at);
                    break;
                case FleetSlotSource.Claim:
                    if (same && stated) now.Since = at;
                    else Set(item.Source, item.TaskId, at);
                    break;
                case FleetSlotSource.Sent:
                    if (same) (now.Source, now.Stated) = (item.Source, at);
                    else Set(item.Source, item.TaskId, at);
                    break;
                case FleetSlotSource.Text:
                    if (now is { Source: FleetSlotSource.Sent, Card: not null } && !same) now = default;
                    break;
                default:
                    if (!same) Set(item.Source, item.TaskId, at);
                    else if (item.TaskId is null) now.Stated = at;
                    break;
            }
        }
        if (now.Source is not { } source) return new();
        DateTime? Known(DateTime at) => at == DateTime.MinValue ? null : at;
        return (source == FleetSlotSource.Sent || now.Card is null
            ? new FleetSlotCard(now.Card, Known(now.Stated)) : new(HolderTaskId: now.Card, HolderAt: Known(now.Stated)))
            with { Cleared = now.Card is null, Since = Known(now.Since) };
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

    private readonly AppDbContext db;
    private readonly string machineId;
    private readonly DateTime now;
    private readonly List<FleetSlotEvent> events;
    private readonly List<FleetWorkPreview> rows;
    private readonly IReadOnlyList<FleetTaskLeaseView> activeLeases;
    private readonly IReadOnlyList<Given> given;
    private readonly IReadOnlyDictionary<int, int> cardProjects;
    private readonly Dictionary<FleetWorkPreview, FleetSlotAssociation> before = new(ReferenceEqualityComparer.Instance);

    /// <summary>One lease, heartbeat or claim, under the name it used for the lane.</summary>
    /// <param name="Inferred">True when the text it came from did not say whether it means the PC or a VM of that name.</param>
    private sealed record Given(string LaneId, FleetSlotEvidence Evidence, bool Inferred = false);

    private FleetSlotLedger(
        AppDbContext db, string machineId, DateTime now, List<FleetSlotEvent> events, List<FleetWorkPreview> rows,
        IReadOnlyList<FleetTaskLeaseView> activeLeases, IReadOnlyList<Given> outside, IReadOnlyDictionary<int, int> cardProjects)
    {
        (this.db, this.machineId, this.now, this.events, this.rows) = (db, machineId, now, events, rows);
        (this.activeLeases, this.cardProjects) = (activeLeases, cardProjects);
        given = [.. events.Select(GivenBy).OfType<Given>(), .. outside];
        foreach (var row in rows) before[row] = FleetSlotAssociation.Of(row);
    }

    private static Given? GivenBy(FleetSlotEvent item) => item.Kind == FleetSlotEventKinds.Preview || item.TaskId is null ? null
        : new(item.LaneId, new(item.At, item.Kind == FleetSlotEventKinds.Claim ? FleetSlotSource.Claim : FleetSlotSource.Heartbeat, item.TaskId), item.MachineInferred);

    /// <param name="incoming">The preview being written, or null to settle again after evidence was taken back.</param>
    public static async Task<FleetSlotLedger> LoadAsync(AppDbContext db, string machineId, FleetSlotEvent? incoming, DateTime now, CancellationToken ct)
    {
        var rows = await db.FleetWorkPreviews.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId).ToListAsync(ct);
        var events = await db.FleetSlotEvents.Where(v => EF.Functions.Collate(v.MachineId, "NOCASE") == machineId).ToListAsync(ct);

        // A row stored before there were events becomes the first ones of its slot.
        foreach (var row in rows.Where(r => !events.Any(v => IsPreview(v, r.LaneId))).ToArray())
            events.AddRange(FromRow(row, await ExistingCards(db, row.SummaryText, row.TerminalTail, row.DiffSummary).ToHashSetAsync(ct)));

        var outside = new List<Given>();
        var active = new List<FleetTaskLeaseView>();
        foreach (var lease in await (
                     from lease in db.FleetTaskLeases.AsNoTracking()
                     join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
                     where EF.Functions.Collate(lease.MachineId, "NOCASE") == machineId
                     select new { lease, task.Feature.ProjectId }).ToListAsync(ct))
        {
            if (lease.lease.ExpiresAt > now) active.Add(FleetLeaseStore.ToView(lease.lease, lease.ProjectId));
            outside.Add(new(lease.lease.LaneId, new(lease.lease.AcquiredAt, FleetSlotSource.Lease, lease.lease.TaskId, lease.lease.ExpiresAt)));
        }

        // The PC's current heartbeat may be older than the events.
        if (!FleetSlotId.IsVm(machineId))
        {
            var name = FleetSlotId.Name(machineId).ToLowerInvariant();
            foreach (var beat in await db.FleetPcHeartbeats.AsNoTracking().Where(h => h.MachineName.ToLower() == name).ToListAsync(ct))
                if (!string.IsNullOrWhiteSpace(beat.WorktreeBranch) && await CardOfAsync(db, beat.CardId, beat.EngineStatus, ct) is int card
                    && !events.Any(v => v.Kind == FleetSlotEventKinds.Heartbeat && v.At == beat.ReceivedAt && StationLogic.Same(v.LaneId, beat.WorktreeBranch)))
                    outside.Add(new(beat.WorktreeBranch, new(beat.ReceivedAt, FleetSlotSource.Heartbeat, card)));
        }

        // A claim lives on its card and goes when the card moves on, so the ones seen now are kept as events.
        var twin = "vm:" + FleetSlotId.Name(machineId);
        var hasTwin = await db.FleetTaskLeases.AnyAsync(l => EF.Functions.Collate(l.MachineId, "NOCASE") == twin, ct)
            || await db.FleetWorkPreviews.AnyAsync(p => EF.Functions.Collate(p.MachineId, "NOCASE") == twin, ct);
        foreach (var claim in await FleetWorkPreviewStore.SlotAssignmentsAsync(db, now, ct))
        {
            // A bare name that a VM has too does not tell which of them the claim means. The store does not know every VM,
            // so a claim that it takes for this PC's stays marked, and a reader that does know them can leave it out.
            var inferred = !FleetSlotId.IsTyped(claim.MachineName);
            if (hasTwin && inferred) continue;
            if (!claim.StartKnown || claim.AssignedAt > now || !FleetSlotId.SameMachine(claim.MachineName, machineId)) continue;
            if (events.Any(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == claim.TaskId && v.At == claim.AssignedAt
                    && StationLogic.Same(v.LaneId, claim.LaneId) && (inferred || !v.MachineInferred))) continue;
            events.Add(new()
            {
                Kind = FleetSlotEventKinds.Claim, MachineId = machineId, LaneId = claim.LaneId, TaskId = claim.TaskId,
                At = claim.AssignedAt, ReportedAt = claim.AssignedAt, ReceivedAt = now, MachineInferred = inferred
            });
        }
        if (incoming is not null)
        {
            incoming.At = Effective(incoming, now, events);
            events.Add(incoming);
        }
        // Of statements with one time the last one counts, so the order in which they arrived settles a tie.
        events = [.. events.OrderBy(v => v.At).ThenBy(v => v.ReportedAt).ThenBy(v => v.Id == 0 ? int.MaxValue : v.Id)];

        // Every lease that still held the slot at the time of the oldest evidence matters. An expired one ended at its
        // expiry, however late it was swept. One that a failed assignment took back held nothing.
        var since = events.Select(v => v.At).Concat(outside.Select(g => g.Evidence.At)).DefaultIfEmpty(now).Min();
        foreach (var ended in await db.FleetTaskLeaseHistories.AsNoTracking()
                     .Where(h => EF.Functions.Collate(h.MachineId, "NOCASE") == machineId && h.EndedAt >= since
                         && h.EndReason != FleetLeaseStore.RolledBack).ToListAsync(ct))
            outside.Add(new(ended.LaneId, new(ended.AcquiredAt, FleetSlotSource.Lease, ended.TaskId,
                ended.EndedAt < ended.ExpiresAt ? ended.EndedAt : ended.ExpiresAt)));

        var ids = events.SelectMany(v => new[] { v.TaskId, v.HeaderTaskId, v.TextTaskId })
            .Concat(outside.Select(g => g.Evidence.TaskId)).Concat(rows.SelectMany(r => new[] { r.TaskId, r.HolderTaskId }))
            .OfType<int>().Distinct().ToArray();
        var owners = await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).Select(t => new { t.Id, t.Feature.ProjectId })
            .ToDictionaryAsync(t => t.Id, t => t.ProjectId, ct);

        var ledger = new FleetSlotLedger(db, machineId, now, events, rows, active, outside, owners);
        db.FleetSlotEvents.AddRange(events.Where(v => v.Id == 0));
        ledger.Prune();
        return ledger;
    }

    /// <summary>The row of a slot, whatever the case of its id.</summary>
    public FleetWorkPreview? RowOf(string laneId) => rows.FirstOrDefault(r => StationLogic.Same(r.LaneId, laneId));

    public void Add(FleetWorkPreview row) => rows.Add(row);

    /// <summary>
    /// A capture time is never later than the arrival. While a clock runs ahead its samples keep their own order, and once
    /// it is corrected nothing it said counts as newer than it was.
    /// </summary>
    private static DateTime Effective(FleetSlotEvent sample, DateTime now, IEnumerable<FleetSlotEvent> events)
    {
        var reported = sample.ReportedAt;
        if (reported <= now) return reported;
        // Each slot has a sender of its own, so another slot's clock says nothing about this one.
        var later = events.Where(v => IsPreview(v, sample.LaneId) && v.ReportedAt > v.ReceivedAt && v.ReportedAt >= reported)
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
            var evidence = EvidenceOn(row.LaneId).ToArray();
            var card = CardOf(row, own, evidence.Select(e => e.Evidence));
            var stated = evidence.Any(e => e.Inferred) ? CardOf(row, own, evidence.Where(e => !e.Inferred).Select(e => e.Evidence)) : card;
            (row.TaskIdSent, row.CardSince) = (own.TaskIdSent, card.Since);
            (row.TaskId, row.TaskIdAt, row.TaskIdCleared, row.HolderTaskId, row.HolderAt) =
                (card.TaskId, card.SentAt, card.Cleared, card.HolderTaskId, card.HolderAt);
            row.HolderInferred = (stated.Card, stated.Cleared) != (card.Card, card.Cleared);
            (row.StatedTaskId, row.StatedAt) = row.HolderInferred ? (stated.Card, stated.SentAt ?? stated.HolderAt) : (null, null);
        }
        Audit();
    }

    private FleetSlotCard CardOf(FleetWorkPreview row, FleetSlotEvent own, IEnumerable<FleetSlotEvidence> evidence)
    {
        var card = FleetSlotCard.At(evidence, row.CapturedAt);
        // The id sent with this very output says what it is about, whatever else has the same time.
        if (own.TaskIdSent && (card.SentAt is null || card.TaskId != own.TaskId))
            card = new(own.TaskId, own.At) { Cleared = own.TaskId is null, Since = own.At };
        // A deleted card leaves the lane's card unknown. It does not mean that the lane has none.
        return card.Card is int id && !cardProjects.ContainsKey(id) ? new() : card;
    }

    /// <summary>Everything said about one slot, in the order in which statements of one time count.</summary>
    private IEnumerable<(FleetSlotEvidence Evidence, bool Inferred)> EvidenceOn(string slot, bool byName = true)
    {
        // The events are the first of the given statements and in the same order.
        var next = 0;
        foreach (var item in events)
        {
            if (item.Kind == FleetSlotEventKinds.Preview)
            {
                if (StationLogic.Same(item.LaneId, slot) && Stated(item) is { } stated) yield return (stated, false);
            }
            else if (item.TaskId is not null && Use(given[next++]) is { } used) yield return used;
        }
        foreach (var other in given.Skip(next))
            if (Use(other) is { } used) yield return used;

        (FleetSlotEvidence, bool)? Use(Given item) =>
            StationLogic.Same(item.LaneId, slot) || byName && Means(slot, item.LaneId, item.Evidence) ? (item.Evidence, item.Inferred) : null;
    }

    /// <summary>
    /// Records each slot whose stored output now belongs to another card, in the transaction that changes it. The evidence
    /// for it is pruned later, so the record says what the old and new owner were. It holds none of the output.
    /// </summary>
    private void Audit()
    {
        foreach (var (row, old) in before)
        {
            var current = FleetSlotAssociation.Of(row);
            if (db.Entry(row).State == EntityState.Added || (old.Card, old.Cleared) == (current.Card, current.Cleared)) continue;
            db.ActivityEvents.Add(FleetSlotAssociation.Changed(row, [old], cardProjects, "fleet-preview", "FleetSlotCardChanged",
                $"Output of {row.MachineId}/{row.LaneId} moved from {old.Named} to {current.Named}", now));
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
        // A slot of that id only blocks the name around the time it was in use.
        if (StationLogic.Same(slot, name) || events.Any(v => IsPreview(v, name) && (v.At - evidence.At).Duration() <= FleetLaneReportSet.KeepFor)
            || NameAt(slot, evidence.At) is not { } own || !StationLogic.Same(own.LaneName, name)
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
        var card = FleetSlotCard.At(EvidenceOn(slot, byName: false).Select(e => e.Evidence), at);
        return card.Card is int id && cardProjects.ContainsKey(id) ? id : null;
    }

    private IEnumerable<string> Slots => events.Where(v => v.Kind == FleetSlotEventKinds.Preview).Select(v => v.LaneId)
        .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The last name a slot gave itself by then. When it had given none yet, its first one counts, unless another slot was
    /// using that name at the time.
    /// </summary>
    private FleetSlotEvent? NameAt(string slot, DateTime at)
    {
        var named = events.Where(v => IsPreview(v, slot) && v.LaneName is not null).ToArray();
        if (named.Where(v => v.At <= at).Reverse().MaxBy(v => v.At) is { } known) return known;
        var first = named.MinBy(v => v.At);
        return first is null || events.Any(v => v.Kind == FleetSlotEventKinds.Preview && !StationLogic.Same(v.LaneId, slot)
            && v.At <= at && StationLogic.Same(v.LaneName, first.LaneName)) ? null : first;
    }

    /// <summary>True when another slot had taken the name by then and this one had shown nothing since, so the lane moved there.</summary>
    private bool NameMovedOn(string slot, FleetSlotEvent name, DateTime by) => events.Any(v => v.Kind == FleetSlotEventKinds.Preview
        && !StationLogic.Same(v.LaneId, slot) && StationLogic.Same(v.LaneName, name.LaneName) && v.At > name.At && v.At <= by
        && !events.Any(before => IsPreview(before, v.LaneId) && before.At <= name.At && StationLogic.Same(before.LaneName, name.LaneName))
        && !events.Any(later => IsPreview(later, slot) && later.At >= v.At && later.At <= by));

    private void Prune()
    {
        var cutoff = now - KeepEvidence;
        var needed = new HashSet<FleetSlotEvent>(ReferenceEqualityComparer.Instance);
        foreach (var group in events.GroupBy(v => (v.Kind, Lane: v.LaneId.ToLowerInvariant())))
        {
            foreach (var match in new Func<FleetSlotEvent, bool>[]
                     { _ => true, v => v.TaskIdSent, v => v.HeaderSent, v => v.TextTaskId is not null, v => v.LaneName is not null })
                if (group.Where(match).Reverse().MaxBy(v => v.At) is { } newest) needed.Add(newest);
            if (RunStart(group.Where(v => Stated(v) is not null || GivenBy(v) is not null), v => Stated(v)?.TaskId ?? v.TaskId) is { } start) needed.Add(start);
        }
        db.FleetSlotEvents.RemoveRange(events.Where(v => v.Id != 0 && v.At < cutoff && !needed.Contains(v)));
    }

    /// <summary>The first statement of the newest unbroken series about one card, which dates the run that still goes on.</summary>
    private static FleetSlotEvent? RunStart(IEnumerable<FleetSlotEvent> items, Func<FleetSlotEvent, int?> card)
    {
        var dated = items.OrderBy(v => v.At).ToArray();
        return dated.Length == 0 ? null : dated[Array.FindLastIndex(dated, v => card(v) != card(dated[^1])) + 1];
    }

    /// <summary>Reads what a preview's text says about its lane. New previews and rows from older versions both go through here.</summary>
    /// <param name="existing">See <see cref="ExistingCards"/>.</param>
    internal static void State(FleetSlotEvent item, string? summary, string? terminal, string? diff, IReadOnlySet<int> existing)
    {
        var stated = FleetLaneReportSet.StatedBy(summary, terminal, item.ReportedAt);
        (item.HeaderSent, item.HeaderTaskId, item.LaneName) = (stated.HeaderSent, stated.TaskId, stated.LaneName);
        item.TextTaskId = FleetBoardComposer.CardInText(terminal, summary, diff, existing.Contains);
    }

    /// <summary>The cards named in these texts that exist.</summary>
    internal static IQueryable<int> ExistingCards(AppDbContext db, params string?[] texts)
    {
        var named = texts.SelectMany(FleetBoardComposer.CardNumbers).Distinct().ToArray();
        return db.Tasks.AsNoTracking().Where(t => named.Contains(t.Id)).Select(t => t.Id);
    }

    private static bool IsPreview(FleetSlotEvent item, string laneId) =>
        item.Kind == FleetSlotEventKinds.Preview && StationLogic.Same(item.LaneId, laneId);

    private static IEnumerable<FleetSlotEvent> FromRow(FleetWorkPreview row, IReadOnlySet<int> existing)
    {
        FleetSlotEvent Event(DateTime at) => new()
        {
            Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId, At = at, ReportedAt = at, ReceivedAt = row.UpdatedAt
        };
        DateTime Known(DateTime at) => at <= row.UpdatedAt ? at : row.UpdatedAt;
        var shown = Event(Known(row.CapturedAt));
        shown.ReportedAt = row.ReportedAt ?? row.CapturedAt;
        State(shown, row.SummaryText, row.TerminalTail, row.DiffSummary, existing);
        shown.LaneName ??= row.LaneName;
        if (row.HolderTaskId is int held && row.HolderAt is DateTime since)
        {
            var holder = Event(Known(since));
            (holder.Kind, holder.TaskId, holder.MachineInferred) = (FleetSlotEventKinds.Heartbeat, held, row.HolderInferred);
            yield return holder;
        }
        if (row.TaskId is not null || row.TaskIdCleared)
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
            .SelectMany(lane => lane.Except([lane.OrderBy(v => v.At).ThenBy(v => v.Id).Last(), RunStart(lane.OrderBy(v => v.Id), v => v.TaskId)!])));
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

    /// <summary>
    /// Takes back the claim of an assignment that failed, with every event that a preview made from it meanwhile, and settles
    /// the machine's previews without it.
    /// </summary>
    public static async Task ForgetClaimAsync(
        AppDbContext db, string machineId, string laneId, int taskId, DateTime since, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.FleetSlotEvents.Where(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == taskId && v.At >= since
            && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId && EF.Functions.Collate(v.LaneId, "NOCASE") == laneId).ExecuteDeleteAsync(ct);
        (await LoadAsync(db, machineId, null, now, ct)).Settle();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Older databases compared slot ids by case, so one slot could have several rows. The newest capture is the slot's
    /// output. What every row said about the slot becomes evidence before the others go, and settles the card of that output.
    /// The caller has the transaction.
    /// </summary>
    public static void MergeSpellings(AppDbContext db, DateTime now)
    {
        // Images are left out, since they can be large and do not change.
        var rows = db.FleetWorkPreviews.AsNoTracking().Select(p => new FleetWorkPreview
        {
            Id = p.Id, MachineId = p.MachineId, LaneId = p.LaneId, TaskId = p.TaskId, TaskIdSent = p.TaskIdSent, TaskIdAt = p.TaskIdAt,
            TaskIdCleared = p.TaskIdCleared, HolderTaskId = p.HolderTaskId, HolderAt = p.HolderAt, HolderInferred = p.HolderInferred,
            LaneName = p.LaneName, ReportedAt = p.ReportedAt, Kind = p.Kind, SummaryText = p.SummaryText, TerminalTail = p.TerminalTail,
            DiffSummary = p.DiffSummary, CapturedAt = p.CapturedAt, UpdatedAt = p.UpdatedAt
        }).ToArray();
        foreach (var slot in rows.GroupBy(r => (r.MachineId.ToLowerInvariant(), r.LaneId.ToLowerInvariant())).Where(g => g.Count() > 1))
        {
            var spellings = slot.OrderByDescending(r => r.CapturedAt).ThenByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Id).ToArray();
            var keep = spellings[0];
            var old = spellings.Select(FleetSlotAssociation.Of).ToArray();
            var events = spellings.Reverse()
                .SelectMany(r => FromRow(r, ExistingCards(db, r.SummaryText, r.TerminalTail, r.DiffSummary).ToHashSet())).OrderBy(v => v.At).ThenBy(v => v.ReportedAt).ToList();
            var ids = events.SelectMany(v => new[] { v.TaskId, v.HeaderTaskId, v.TextTaskId }).OfType<int>().Distinct().ToArray();
            var owners = db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).Select(t => new { t.Id, t.Feature.ProjectId })
                .ToDictionary(t => t.Id, t => t.ProjectId);
            var ledger = new FleetSlotLedger(db, keep.MachineId, keep.UpdatedAt, events, [keep], [], [], owners);
            // The merge gets one record for all spellings below.
            ledger.before.Clear();
            ledger.Settle();

            var gone = spellings.Skip(1).Select(r => r.Id).ToArray();
            db.FleetWorkPreviews.Where(p => gone.Contains(p.Id)).ExecuteDelete();
            db.FleetWorkPreviews.Where(p => p.Id == keep.Id).ExecuteUpdate(s => s
                .SetProperty(p => p.TaskId, keep.TaskId).SetProperty(p => p.TaskIdSent, keep.TaskIdSent).SetProperty(p => p.TaskIdAt, keep.TaskIdAt)
                .SetProperty(p => p.TaskIdCleared, keep.TaskIdCleared).SetProperty(p => p.HolderTaskId, keep.HolderTaskId)
                .SetProperty(p => p.HolderAt, keep.HolderAt).SetProperty(p => p.HolderInferred, keep.HolderInferred)
                .SetProperty(p => p.StatedTaskId, keep.StatedTaskId).SetProperty(p => p.StatedAt, keep.StatedAt)
                .SetProperty(p => p.CardSince, keep.CardSince).SetProperty(p => p.LaneName, keep.LaneName).SetProperty(p => p.LaneNameSince, keep.LaneNameSince));
            db.FleetSlotEvents.AddRange(events);
            db.ActivityEvents.Add(FleetSlotAssociation.Changed(keep, old, owners, "fleet-startup", "FleetSlotSpellingsMerged",
                $"{spellings.Length} spellings of {keep.MachineId}/{keep.LaneId} became one slot with {FleetSlotAssociation.Of(keep).Named}", now));
        }
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    /// <summary>The card of a heartbeat, when it exists. Its status text counts when no existing card id was sent.</summary>
    internal static async Task<int?> CardOfAsync(AppDbContext db, int? cardId, string? engineStatus, CancellationToken ct)
    {
        if (cardId is int id && await db.Tasks.AnyAsync(t => t.Id == id, ct)) return id;
        var existing = await ExistingCards(db, engineStatus).ToHashSetAsync(ct);
        return FleetBoardComposer.LastCard(engineStatus, existing.Contains);
    }
}

/// <summary>Which card one stored preview belonged to, for the activity record. It never holds the output.</summary>
internal sealed record FleetSlotAssociation(
    int Id, string MachineId, string LaneId, int? TaskId, DateTime? TaskIdAt, bool Cleared, int? HolderTaskId, DateTime? HolderAt, DateTime CapturedAt)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [JsonIgnore]
    public int? Card => TaskId ?? HolderTaskId;

    [JsonIgnore]
    public string Named => Card is int id ? $"card #{id}" : Cleared ? "no card" : "an unknown card";

    public static FleetSlotAssociation Of(FleetWorkPreview row) => new(row.Id, row.MachineId, row.LaneId, row.TaskId, row.TaskIdAt,
        row.TaskId is null && row.TaskIdCleared, row.HolderTaskId, row.HolderAt, row.CapturedAt);

    public static ActivityEvent Changed(
        FleetWorkPreview row, IReadOnlyList<FleetSlotAssociation> old, IReadOnlyDictionary<int, int> cardProjects,
        string actor, string eventType, string message, DateTime now)
    {
        var current = Of(row);
        var previous = old.Select(o => o.Card).FirstOrDefault(card => card is not null && card != current.Card);
        var project = new[] { current.Card, previous }.Select(card => card is int id && cardProjects.TryGetValue(id, out var owner) ? owner : 0)
            .FirstOrDefault(id => id != 0);
        return new()
        {
            ProjectId = project, EntityType = nameof(FleetWorkPreview), EntityId = row.Id, EntityKey = row.Id.ToString(CultureInfo.InvariantCulture),
            TaskId = current.Card ?? previous, RelatedTaskId = current.Card is null ? null : previous, Actor = actor, EventType = eventType,
            BeforeJson = old.Count == 1 ? JsonSerializer.Serialize(old[0], Json) : JsonSerializer.Serialize(old, Json),
            AfterJson = JsonSerializer.Serialize(current, Json), Message = message, CreatedAt = now
        };
    }
}
