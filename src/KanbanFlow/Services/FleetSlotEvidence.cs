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

/// <summary>One dated statement about the card of one slot. Only a lease and a claim that was made again have an end.</summary>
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

    /// <summary>The card that the evidence gives the slot at this time. See <see cref="FleetSlotHistory"/>.</summary>
    public static FleetSlotCard At(IEnumerable<FleetSlotEvidence> evidence, DateTime until) => FleetSlotHistory.Of(evidence).At(until);
}

/// <summary>
/// The card of one slot over time. It follows every statement in the order of the times they describe, whatever the order
/// in which they arrived. Statements with one time count in the order of the list, so the last one wins.
/// <list type="bullet">
/// <item>A lease holds the slot from its start to its end. When it ends its card goes, unless the lane stated it itself.</item>
/// <item>A lease that starts at the time of another statement comes before it, so what the lane says then still counts.</item>
/// <item>A heartbeat or claim made while another card's lease held the slot is about another worker.</item>
/// <item>A lease or claim starts a new run even of the same card. A heartbeat or preview of that card only confirms it.</item>
/// <item>A claim ends when its card is claimed again for the slot, also when that may mean another machine of the name.</item>
/// <item>A card that is only mentioned in text takes a stated card away but gives none, and never undoes a clear.</item>
/// </list>
/// </summary>
public sealed class FleetSlotHistory
{
    private readonly List<(DateTime At, FleetSlotCard Card)> steps = [];

    public FleetSlotCard At(DateTime until)
    {
        for (var i = steps.Count - 1; i >= 0; i--)
            if (steps[i].At <= until) return steps[i].Card;
        return new();
    }

    public static FleetSlotHistory Of(IEnumerable<FleetSlotEvidence> evidence)
    {
        var dated = evidence.Where(e => !(e.Until <= e.At)).SelectMany(e => e.Until is DateTime end
                ? new[] { (e.At, Ends: false, Evidence: e), (At: end, Ends: true, Evidence: e) } : [(e.At, false, e)])
            .OrderBy(s => s.At).ThenBy(s => s.Ends ? 0 : s.Evidence.Source == FleetSlotSource.Lease ? 1 : 2)
            .ThenBy(s => s.Evidence.Source == FleetSlotSource.Lease ? s.Evidence.TaskId : 0);
        var history = new FleetSlotHistory();
        var open = new List<FleetSlotEvidence>();
        // The source is null while nothing is known.
        (FleetSlotSource? Source, int? Card, DateTime Stated, DateTime Since) now = default;
        foreach (var (at, ends, item) in dated)
        {
            Follow(at, ends, item);
            history.steps.Add((at, Card()));
        }
        return history;

        void Set(FleetSlotSource source, int? card, DateTime at) => now = (source, card, at, at);

        void Follow(DateTime at, bool ends, FleetSlotEvidence item)
        {
            var same = now.Source is not null && now.Card == item.TaskId;
            var stated = now.Source is FleetSlotSource.Sent or FleetSlotSource.Header;
            if (ends)
            {
                open.Remove(item);
                // What the lane said about itself outlives the lease.
                if (!same || stated) return;
                if (open.LastOrDefault() is { } still) { if (still.TaskId != item.TaskId) Set(FleetSlotSource.Lease, still.TaskId, at); }
                else if (now.Source is FleetSlotSource.Lease or FleetSlotSource.Claim) now = default;
                return;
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
                    if (holder.TaskId != item.TaskId) break;
                    if (!same) Set(FleetSlotSource.Lease, item.TaskId, at);
                    else if (item.Source == FleetSlotSource.Claim) now.Since = at;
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
                    if (!stated || now.Card is null || same) break;
                    // The lane no longer stands for the card, but a lease on it still does.
                    if (open.LastOrDefault() is { } lease && lease.TaskId == now.Card) (now.Source, now.Stated) = (FleetSlotSource.Lease, lease.At);
                    else now = default;
                    break;
                case FleetSlotSource.Header when same:
                    // A first line that confirms the card is the lane's own word, whatever gave the card before.
                    if (now.Source != FleetSlotSource.Sent || item.TaskId is null) (now.Source, now.Stated) = (now.Source == FleetSlotSource.Sent ? FleetSlotSource.Sent : item.Source, at);
                    break;
                default:
                    if (!same) Set(item.Source, item.TaskId, at);
                    else if (now.Source == FleetSlotSource.Claim) now.Source = item.Source;
                    break;
            }
        }

        FleetSlotCard Card()
        {
            if (now.Source is not { } source) return new();
            DateTime? Known(DateTime at) => at == DateTime.MinValue ? null : at;
            return (source == FleetSlotSource.Sent || now.Card is null
                ? new FleetSlotCard(now.Card, Known(now.Stated)) : new(HolderTaskId: now.Card, HolderAt: Known(now.Stated)))
                with { Cleared = now.Card is null, Since = Known(now.Since) };
        }
    }
}

/// <summary>
/// Settles the stored previews of one machine from its dated evidence. It runs in the transaction of the write that adds
/// evidence, so the result depends on what was said and when, not on the order in which it arrived. The evidence is
/// indexed by slot and name once for each write.
/// </summary>
internal sealed class FleetSlotLedger
{
    /// <summary>Old evidence goes after this time, except what decides the card and name of an output that is still stored.</summary>
    private static readonly TimeSpan KeepEvidence = TimeSpan.FromMinutes(30);

    private readonly AppDbContext db;
    private readonly string machineId;
    private readonly DateTime now;
    private readonly List<FleetSlotEvent> events;
    private readonly List<FleetWorkPreview> rows;
    private readonly IReadOnlyList<FleetTaskLeaseView> activeLeases;
    private readonly IReadOnlyDictionary<int, int> cardProjects;
    private readonly Dictionary<FleetWorkPreview, FleetSlotAssociation> before = new(ReferenceEqualityComparer.Instance);

    // The previews of each slot, oldest first.
    private readonly Dictionary<string, FleetSlotEvent[]> previewsOn;
    // The previews that gave a lane name, by that name, oldest first.
    private readonly Dictionary<string, FleetSlotEvent[]> uses;
    private readonly Dictionary<string, Statement[]> statedBy;
    private readonly Dictionary<string, Statement[]> givenUnder;
    private readonly Dictionary<string, FleetSlotHistory> ownHistories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One lease, heartbeat or claim, under the name it used for the lane.</summary>
    /// <param name="Inferred">True when the text it came from did not say whether it means the PC or a VM of that name.</param>
    private sealed record Given(string LaneId, FleetSlotEvidence Evidence, bool Inferred = false);

    /// <param name="Order">The place among all evidence, which decides between statements of one time.</param>
    private sealed record Statement(int Order, string LaneId, FleetSlotEvidence Evidence, bool Inferred);

    private FleetSlotLedger(
        AppDbContext db, string machineId, DateTime now, List<FleetSlotEvent> events, List<FleetWorkPreview> rows,
        IReadOnlyList<FleetTaskLeaseView> activeLeases, IReadOnlyList<Given> outside, IReadOnlyDictionary<int, int> cardProjects,
        IReadOnlyList<(int TaskId, string LaneId, DateTime At)> claimed)
    {
        (this.db, this.machineId, this.now, this.events, this.rows) = (db, machineId, now, events, rows);
        (this.activeLeases, this.cardProjects) = (activeLeases, cardProjects);
        static Dictionary<string, T[]> By<T>(IEnumerable<T> items, Func<T, string> key) =>
            items.GroupBy(key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var previews = events.Where(v => v.Kind == FleetSlotEventKinds.Preview).ToArray();
        previewsOn = By(previews, v => v.LaneId);
        uses = By(previews.Where(v => v.LaneName is not null), v => v.LaneName!);
        statedBy = By(events.Select((v, i) => v.Kind == FleetSlotEventKinds.Preview && Stated(v) is { } said ? new Statement(i, v.LaneId, said, false) : null)
            .OfType<Statement>(), s => s.LaneId);
        givenUnder = By(events.Select((v, i) => (Item: GivenBy(v, claimed), Order: i)).Concat(outside.Select((g, i) => (Item: (Given?)g, Order: events.Count + i)))
            .Where(g => g.Item is not null).Select(g => new Statement(g.Order, g.Item!.LaneId, g.Item.Evidence, g.Item.Inferred)), s => s.LaneId);
        foreach (var row in rows) before[row] = FleetSlotAssociation.Of(row);
    }

    private static Given? GivenBy(FleetSlotEvent item, IReadOnlyList<(int TaskId, string LaneId, DateTime At)> claimed)
    {
        if (item.Kind == FleetSlotEventKinds.Preview || item.TaskId is null) return null;
        if (item.Kind != FleetSlotEventKinds.Claim) return new(item.LaneId, new(item.At, FleetSlotSource.Heartbeat, item.TaskId), item.MachineInferred);
        var next = claimed.Where(c => c.TaskId == item.TaskId && c.At > item.At && StationLogic.Same(c.LaneId, item.LaneId)).Select(c => (DateTime?)c.At).Min();
        return new(item.LaneId, new(item.At, FleetSlotSource.Claim, item.TaskId, next), item.MachineInferred);
    }

    private sealed record LeaseRow(FleetTaskLease Lease, int ProjectId);

    /// <summary>
    /// What a ledger is made of. A write reads it asynchronously and the startup patcher does not, so only the queries and
    /// what follows from them are here.
    /// </summary>
    private sealed class Sources(AppDbContext db, string machineId, DateTime now)
    {
        public List<FleetWorkPreview> Rows { get; set; } = [];
        public List<FleetSlotEvent> Events { get; set; } = [];
        public List<LeaseRow> Leases { get; set; } = [];
        public List<FleetPcHeartbeat> Beats { get; set; } = [];
        public List<FleetTaskLeaseHistory> Ended { get; set; } = [];

        // Every known claim of a slot of this machine's name, also one that may mean the VM.
        private readonly List<(int TaskId, string LaneId, DateTime At)> claimed = [];

        public IQueryable<FleetSlotEvent> EventQuery => db.FleetSlotEvents.Where(v => EF.Functions.Collate(v.MachineId, "NOCASE") == machineId);

        public IQueryable<LeaseRow> LeaseQuery =>
            from lease in db.FleetTaskLeases.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
            where EF.Functions.Collate(lease.MachineId, "NOCASE") == machineId
            select new LeaseRow(lease, task.Feature.ProjectId);

        public IQueryable<FleetPcHeartbeat> BeatQuery
        {
            get
            {
                var name = FleetSlotId.IsVm(machineId) ? "" : FleetSlotId.Name(machineId).ToLowerInvariant();
                return db.FleetPcHeartbeats.AsNoTracking().Where(h => h.MachineName.ToLower() == name);
            }
        }

        /// <summary>One element when there is a VM of this PC's name.</summary>
        public IQueryable<int> TwinQuery
        {
            get
            {
                var twin = "vm:" + FleetSlotId.Name(machineId);
                return db.FleetTaskLeases.Where(l => EF.Functions.Collate(l.MachineId, "NOCASE") == twin).Select(_ => 1)
                    .Concat(db.FleetWorkPreviews.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == twin).Select(_ => 1)).Take(1);
            }
        }

        /// <summary>
        /// Every lease that still held the slot at the time of the oldest evidence matters. One that a failed assignment took
        /// back held nothing.
        /// </summary>
        public IQueryable<FleetTaskLeaseHistory> EndedQuery
        {
            get
            {
                var since = Events.Select(v => v.At).Concat(Leases.Select(l => l.Lease.AcquiredAt)).Concat(Beats.Select(b => b.ReceivedAt))
                    .Concat(Rows.Select(r => r.CapturedAt)).DefaultIfEmpty(now).Min();
                return db.FleetTaskLeaseHistories.AsNoTracking().Where(h => EF.Functions.Collate(h.MachineId, "NOCASE") == machineId
                    && h.EndedAt >= since && h.EndReason != FleetLeaseStore.RolledBack);
            }
        }

        public IQueryable<CardOwner> OwnerQuery
        {
            get
            {
                var ids = Events.SelectMany(v => new[] { v.TaskId, v.HeaderTaskId, v.TextTaskId })
                    .Concat(Rows.SelectMany(r => new[] { r.TaskId, r.HolderTaskId, r.StatedTaskId }))
                    .Concat(Beats.SelectMany(b => FleetBoardComposer.CardNumbers(b.EngineStatus).Select(id => (int?)id).Prepend(b.CardId)))
                    .Concat(Leases.Select(l => (int?)l.Lease.TaskId)).Concat(Ended.Select(h => (int?)h.TaskId)).OfType<int>().Distinct().ToArray();
                return db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).Select(t => new CardOwner(t.Id, t.Feature.ProjectId));
            }
        }

        private FleetSlotEvent? EventOf(FleetWorkPreview row) => Events.FirstOrDefault(v => IsOf(v, row));

        private static bool IsIncomplete(FleetSlotEvent item) => item is { TaskIdSent: false, HeaderSent: false, TextTaskId: null };

        /// <summary>The existing cards among those named by the rows that <see cref="ReadRows"/> has to read.</summary>
        public IQueryable<int> UnreadCardQuery => ExistingCards(db, [.. Rows.Where(r => EventOf(r) is not { } own || IsIncomplete(own))
            .SelectMany(r => new[] { r.SummaryText, r.TerminalTail, r.DiffSummary })]);

        /// <summary>A row stored before there were events, or converted by a version that did not read all of it, becomes evidence of its own slot.</summary>
        /// <param name="existing">See <see cref="UnreadCardQuery"/>.</param>
        public void ReadRows(IReadOnlySet<int> existing)
        {
            foreach (var row in Rows)
            {
                if (EventOf(row) is not { } own) Events.AddRange(FromRow(row, existing));
                else if (IsIncomplete(own))
                {
                    var name = own.LaneName;
                    State(own, row.SummaryText, row.TerminalTail, row.DiffSummary, existing);
                    own.LaneName ??= name;
                }
            }
        }

        /// <summary>A claim lives on its card and goes when the card moves on, so the ones seen now are kept as events.</summary>
        public void ReadClaims(IEnumerable<FleetSlotAssignment> claims, bool hasTwin)
        {
            foreach (var claim in claims)
            {
                // A bare name that a VM has too does not tell which of them the claim means. The store does not know every VM,
                // so a claim that it takes for this PC's stays marked, and a reader that does know them can leave it out.
                var inferred = !FleetSlotId.IsTyped(claim.MachineName);
                if (!claim.StartKnown || claim.AssignedAt > now || !FleetSlotId.SameMachine(claim.MachineName, machineId)) continue;
                claimed.Add((claim.TaskId, claim.LaneId, claim.AssignedAt));
                if (hasTwin && inferred) continue;
                if (Events.Any(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == claim.TaskId && v.At == claim.AssignedAt
                        && StationLogic.Same(v.LaneId, claim.LaneId) && (inferred || !v.MachineInferred))) continue;
                Events.Add(new()
                {
                    Kind = FleetSlotEventKinds.Claim, MachineId = machineId, LaneId = claim.LaneId, TaskId = claim.TaskId,
                    At = claim.AssignedAt, ReportedAt = claim.AssignedAt, ReceivedAt = now, MachineInferred = inferred
                });
            }
        }

        public FleetSlotLedger Ledger(IReadOnlyList<CardOwner> cards)
        {
            var owners = cards.ToDictionary(c => c.Id, c => c.ProjectId);
            var outside = Leases.Select(l => new Given(l.Lease.LaneId, new(l.Lease.AcquiredAt, FleetSlotSource.Lease, l.Lease.TaskId, l.Lease.ExpiresAt))).ToList();
            // The PC's current heartbeat may be older than the events.
            foreach (var beat in Beats)
                if (!string.IsNullOrWhiteSpace(beat.WorktreeBranch)
                    && (beat.CardId is int sent && owners.ContainsKey(sent) ? sent : FleetBoardComposer.LastCard(beat.EngineStatus, owners.ContainsKey)) is int card
                    && !Events.Any(v => v.Kind == FleetSlotEventKinds.Heartbeat && v.At == beat.ReceivedAt && StationLogic.Same(v.LaneId, beat.WorktreeBranch)))
                    outside.Add(new(beat.WorktreeBranch, new(beat.ReceivedAt, FleetSlotSource.Heartbeat, card)));
            // An expired lease ended at its expiry, however late it was swept.
            outside.AddRange(Ended.Select(h => new Given(h.LaneId, new(h.AcquiredAt, FleetSlotSource.Lease, h.TaskId, h.EndedAt < h.ExpiresAt ? h.EndedAt : h.ExpiresAt))));
            // Of statements with one time the last one counts, so the order in which they arrived settles a tie.
            var ordered = Events.OrderBy(v => v.At).ThenBy(v => v.ReportedAt).ThenBy(v => v.Id == 0 ? int.MaxValue : v.Id).ToList();
            return new(db, machineId, now, ordered, Rows, [.. Leases.Where(l => l.Lease.ExpiresAt > now).Select(l => FleetLeaseStore.ToView(l.Lease, l.ProjectId))],
                outside, owners, [.. claimed, .. Events.Where(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId is not null).Select(v => (v.TaskId!.Value, v.LaneId, v.At))]);
        }
    }

    private sealed record CardOwner(int Id, int ProjectId);

    /// <param name="incoming">The preview being written, or null to settle again after evidence was taken back.</param>
    public static async Task<FleetSlotLedger> LoadAsync(AppDbContext db, string machineId, FleetSlotEvent? incoming, DateTime now, CancellationToken ct)
    {
        var from = new Sources(db, machineId, now)
        {
            Rows = await db.FleetWorkPreviews.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId).ToListAsync(ct)
        };
        from.Events = await from.EventQuery.ToListAsync(ct);
        from.ReadRows(await from.UnreadCardQuery.ToHashSetAsync(ct));
        from.Leases = await from.LeaseQuery.ToListAsync(ct);
        from.Beats = await from.BeatQuery.ToListAsync(ct);
        from.ReadClaims(await FleetWorkPreviewStore.SlotAssignmentsAsync(db, now, ct), (await from.TwinQuery.ToListAsync(ct)).Count > 0);
        if (incoming is not null)
        {
            incoming.At = Effective(incoming, now, from.Events);
            from.Events.Add(incoming);
        }
        from.Ended = await from.EndedQuery.ToListAsync(ct);
        var ledger = from.Ledger(await from.OwnerQuery.ToListAsync(ct));
        db.FleetSlotEvents.AddRange(ledger.events.Where(v => v.Id == 0));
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

    /// <summary>
    /// Gives every row of the machine the card and lane name that the evidence supports, records the changes and drops
    /// evidence that no stored output needs any more. For one row it only does the first.
    /// </summary>
    public void Settle(FleetWorkPreview? only = null)
    {
        foreach (var row in only is null ? rows : [only])
        {
            var own = PreviewsOf(row.LaneId).LastOrDefault(v => IsOf(v, row));
            if (own is null) continue;
            NameRow(row);
            var evidence = EvidenceOn(row.LaneId);
            var card = CardOf(row, own, evidence);
            var stated = evidence.Any(e => e.Inferred) ? CardOf(row, own, evidence.Where(e => !e.Inferred)) : card;
            // Without a card nothing else shows that another lane took the slot.
            var since = card.Card is null && LaneChanged(row.LaneId, row.CapturedAt) is { } changed && !(changed.At <= card.Since) ? changed.At : card.Since;
            (row.TaskIdSent, row.CardSince) = (own.TaskIdSent, since);
            (row.TaskId, row.TaskIdAt, row.TaskIdCleared, row.HolderTaskId, row.HolderAt) =
                (card.TaskId, card.SentAt, card.Cleared, card.HolderTaskId, card.HolderAt);
            row.HolderInferred = (stated.Card, stated.Cleared) != (card.Card, card.Cleared);
            (row.StatedTaskId, row.StatedAt) = row.HolderInferred ? (stated.Card, stated.SentAt ?? stated.HolderAt) : (null, null);
        }
        if (only is not null) return;
        Audit();
        Prune();
    }

    private FleetSlotCard CardOf(FleetWorkPreview row, FleetSlotEvent own, IEnumerable<Statement> evidence)
    {
        var card = FleetSlotCard.At(evidence.Select(e => e.Evidence), row.CapturedAt);
        // The id sent with this very output says what it is about, whatever else has the same time.
        if (own.TaskIdSent && (card.SentAt is null || card.TaskId != own.TaskId))
            card = new(own.TaskId, own.At) { Cleared = own.TaskId is null, Since = own.At };
        // A deleted card leaves the lane's card unknown. It does not mean that the lane has none.
        return card.Card is int id && !cardProjects.ContainsKey(id) ? new() : card;
    }

    private FleetSlotEvent[] PreviewsOf(string slot) => previewsOn.GetValueOrDefault(slot) ?? [];

    /// <summary>Everything said about one slot, in the order in which statements of one time count.</summary>
    private Statement[] EvidenceOn(string slot)
    {
        var aliases = PreviewsOf(slot).Select(v => v.LaneName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => !StationLogic.Same(name, slot))
            .SelectMany(name => (givenUnder.GetValueOrDefault(name) ?? []).Where(g => Means(slot, name, g.Evidence)));
        return [.. OwnEvidence(slot).Concat(aliases).OrderBy(s => s.Order)];
    }

    /// <summary>What names the slot itself.</summary>
    private IEnumerable<Statement> OwnEvidence(string slot) =>
        (statedBy.GetValueOrDefault(slot) ?? []).Concat(givenUnder.GetValueOrDefault(slot) ?? []);

    /// <summary>
    /// Records each slot whose stored output now belongs to another card, in the transaction that changes it. The evidence
    /// for it is pruned later, so the record says what the old and new owner were. It holds none of the output.
    /// </summary>
    private void Audit()
    {
        foreach (var (row, old) in before)
        {
            var current = FleetSlotAssociation.Of(row);
            if (db.Entry(row).State == EntityState.Added || old.Owner == current.Owner) continue;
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
        // A slot of that id only blocks the name while it is in use. One that came later was not meant.
        if (WasActive(name, evidence.At) || NameAt(slot, evidence.At) is not { } own || !StationLogic.Same(own.LaneName, name)
            || NameMovedOn(slot, own, evidence.At)) return false;

        FleetLaneReport Report(string laneId, int? card) =>
            new(machineId, laneId, name, null, null, null, card, null, null, evidence.At, HasHeader: false);
        // The slot's own card speaks for it, but another one does not speak against it, since the question is what came next.
        var reports = new List<FleetLaneReport> { Report(slot, CardAt(slot, evidence.At) == evidence.TaskId ? evidence.TaskId : null) };
        foreach (var other in uses[name].Select(v => v.LaneId).Distinct(StringComparer.OrdinalIgnoreCase).Where(s => !StationLogic.Same(s, slot)))
        {
            if (NameAt(other, evidence.At) is not { } used || !StationLogic.Same(used.LaneName, name) || NameMovedOn(other, used, evidence.At)) continue;
            // A slot without a card then can still show later that it was on something else.
            reports.Add(Report(other, CardAt(other, evidence.At) ?? CardAt(other, now)));
        }
        return reports.Count == 1 || FleetLaneReportSet.NameMeansFirst(reports, activeLeases, cardProjects, name, evidence.TaskId, now);
    }

    /// <summary>The existing card a slot had by then, from evidence that names the slot itself.</summary>
    private int? CardAt(string slot, DateTime at)
    {
        if (!ownHistories.TryGetValue(slot, out var history))
            ownHistories[slot] = history = FleetSlotHistory.Of(OwnEvidence(slot).OrderBy(s => s.Order).Select(s => s.Evidence));
        return history.At(at).Card is int id && cardProjects.ContainsKey(id) ? id : null;
    }

    private static int LastBy(FleetSlotEvent[] items, DateTime at)
    {
        var last = items.Length - 1;
        while (last >= 0 && items[last].At > at) last--;
        return last;
    }

    private bool WasActive(string slot, DateTime at) =>
        PreviewsOf(slot) is var own && LastBy(own, at) is >= 0 and var last && at - own[last].At <= FleetLaneReportSet.KeepFor;

    /// <summary>The name a slot had then: the last one it gave itself by then, while it was still reporting.</summary>
    private FleetSlotEvent? NameAt(string slot, DateTime at) => WasActive(slot, at) ? LastName(slot, at) : null;

    private FleetSlotEvent? LastName(string slot, DateTime at)
    {
        var own = PreviewsOf(slot);
        for (var i = LastBy(own, at); i >= 0; i--)
            if (own[i].LaneName is not null) return own[i];
        return null;
    }

    /// <summary>True when another slot had taken the name by then and this one had shown nothing since, so the lane moved there.</summary>
    private bool NameMovedOn(string slot, FleetSlotEvent name, DateTime by)
    {
        var used = uses[name.LaneName!];
        for (var i = LastBy(used, by); i >= 0 && used[i].At > name.At; i--)
        {
            var other = used[i];
            if (StationLogic.Same(other.LaneId, slot) || used.Any(v => v.At <= name.At && StationLogic.Same(v.LaneId, other.LaneId))) continue;
            var own = PreviewsOf(slot);
            if (LastBy(own, by) is var last && (last < 0 || own[last].At < other.At)) return true;
        }
        return false;
    }

    private void NameRow(FleetWorkPreview row)
    {
        var (oldName, oldSince) = (row.LaneName, row.LaneNameSince);
        row.LaneName = LastName(row.LaneId, now) is { } name && !NameMovedOn(row.LaneId, name, now) && now - name.At <= FleetBoardComposer.ReservationWindow
            ? name.LaneName : null;
        row.LaneNameSince = null;
        if (row.LaneName is null) return;

        // The name counts from its first use, or from when the slot came back after a silence that ended every lane in it.
        var cutoff = now - KeepEvidence;
        DateTime? since = null;
        FleetSlotEvent? previous = null;
        var began = false;
        foreach (var item in PreviewsOf(row.LaneId))
        {
            // Before the first of these the evidence can have gaps that the slot did not have.
            var resumed = previous is not null && item.At - FleetLaneReportSet.KeepFor >= cutoff && item.At - previous.At > FleetLaneReportSet.KeepFor;
            previous = item;
            if (item.LaneName is not null && !StationLogic.Same(item.LaneName, row.LaneName)) (since, began) = (null, true);
            else if (item.LaneName is not null && since is null) since = item.At;
            else if (since is not null && resumed) (since, began) = (item.At, true);
        }
        row.LaneNameSince = StationLogic.Same(oldName, row.LaneName) && oldSince < cutoff && !(began && since >= cutoff) ? oldSince : since;
    }

    /// <summary>The preview that first showed another lane name or project in the slot than the one before.</summary>
    private FleetSlotEvent? LaneChanged(string slot, DateTime by)
    {
        var own = PreviewsOf(slot);
        FleetSlotEvent? changed = null;
        string? name = null;
        int? project = null;
        foreach (var item in own.TakeWhile(v => v.At <= by))
        {
            if (item.LaneName is not null && name is not null && !StationLogic.Same(item.LaneName, name)
                || item.ProjectId is not null && project is not null && item.ProjectId != project) changed = item;
            (name, project) = (item.LaneName ?? name, item.ProjectId ?? project);
        }
        return changed;
    }

    /// <summary>
    /// Drops old evidence that decides nothing any more. For every output that is still stored, and for now, the newest
    /// evidence of each kind by then stays, with the start of the run it belongs to.
    /// </summary>
    private void Prune()
    {
        var cutoff = now - KeepEvidence;
        if (!events.Any(v => v.Id != 0 && v.At < cutoff)) return;
        var needed = new HashSet<FleetSlotEvent>(ReferenceEqualityComparer.Instance);
        var times = rows.Select(r => r.CapturedAt).Append(now).ToHashSet();
        foreach (var given in events.Where(v => v.Kind != FleetSlotEventKinds.Preview).GroupBy(v => (v.Kind, Lane: v.LaneId.ToLowerInvariant())))
            KeepGiven([.. given], times, needed);
        // The names and cards by which that evidence was placed stay too.
        times.UnionWith(needed.Select(v => v.At));
        foreach (var (slot, own) in previewsOn)
        {
            foreach (var time in times)
            {
                var last = LastBy(own, time);
                foreach (var kind in PreviewKinds)
                    for (var i = last; i >= 0; i--)
                        if (kind(own[i])) { needed.Add(own[i]); break; }
                if (RunStart(own.AsSpan(0, last + 1), v => Stated(v) is { } said ? (true, said.TaskId) : (false, null)) is { } start) needed.Add(start);
                if (LaneChanged(slot, time) is not { } changed) continue;
                needed.Add(changed);
                for (var i = Array.IndexOf(own, changed) - 1; i >= 0; i--)
                    if (own[i].LaneName is not null || own[i].ProjectId is not null) { needed.Add(own[i]); break; }
            }
        }
        db.FleetSlotEvents.RemoveRange(events.Where(v => v.Id != 0 && v.At < cutoff && !needed.Contains(v)));
    }

    private static readonly Func<FleetSlotEvent, bool>[] PreviewKinds =
        [_ => true, v => v.TaskIdSent, v => v.HeaderSent, v => v.TextTaskId is not null, v => v.LaneName is not null];

    private static void KeepGiven(FleetSlotEvent[] items, IEnumerable<DateTime> times, HashSet<FleetSlotEvent> needed)
    {
        foreach (var time in times)
        {
            var last = LastBy(items, time);
            if (last < 0) continue;
            needed.Add(items[last]);
            if (Array.FindLastIndex(items, last, v => v.TaskId is not null) is >= 0 and var card) needed.Add(items[card]);
            if (Array.FindLastIndex(items, last, v => v.TaskId is not null && !v.MachineInferred) is >= 0 and var typed) needed.Add(items[typed]);
            if (RunStart(items.AsSpan(0, last + 1), v => (v.TaskId is not null, v.TaskId)) is { } start) needed.Add(start);
        }
    }

    /// <summary>The first statement of the newest unbroken series about one card, which dates the run that still goes on.</summary>
    private static FleetSlotEvent? RunStart(ReadOnlySpan<FleetSlotEvent> items, Func<FleetSlotEvent, (bool Says, int? Card)> read)
    {
        FleetSlotEvent? start = null;
        int? shown = null;
        for (var i = items.Length - 1; i >= 0; i--)
        {
            var (says, card) = read(items[i]);
            if (!says) continue;
            if (start is not null && card != shown) break;
            (start, shown) = (items[i], card);
        }
        return start;
    }

    /// <summary>Reads what a preview's text says about its lane. New previews and rows from older versions both go through here.</summary>
    /// <param name="existing">See <see cref="ExistingCards"/>.</param>
    internal static void State(FleetSlotEvent item, string? summary, string? terminal, string? diff, IReadOnlySet<int> existing)
    {
        var stated = FleetLaneReportSet.StatedBy(summary, terminal, item.ReportedAt);
        (item.HeaderSent, item.HeaderTaskId, item.LaneName, item.ProjectId) = (stated.HeaderSent, stated.TaskId, stated.LaneName, stated.ProjectId);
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

    /// <summary>True for the event of the output that the row holds.</summary>
    private static bool IsOf(FleetSlotEvent item, FleetWorkPreview row) =>
        item.At == row.CapturedAt && item.ReportedAt == (row.ReportedAt ?? row.CapturedAt) && IsPreview(item, row.LaneId);

    private static IEnumerable<FleetSlotEvent> FromRow(FleetWorkPreview row, IReadOnlySet<int> existing)
    {
        FleetSlotEvent Event(DateTime at) => new()
        {
            Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId, At = at, ReportedAt = at, ReceivedAt = row.UpdatedAt
        };
        DateTime Known(DateTime at) => at <= row.UpdatedAt ? at : row.UpdatedAt;
        var shown = Event(row.CapturedAt);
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

    /// <summary>
    /// Keeps what a heartbeat said about the lane it names. One without a card from a PC that runs nothing says that the
    /// lane stopped, or every lane when it names none. The caller saves.
    /// </summary>
    public static async Task RememberHeartbeatAsync(
        AppDbContext db, string machineId, string? laneName, int? cardId, string? engineStatus, bool runsNothing, DateTime now, CancellationToken ct)
    {
        var card = laneName is null ? null : await CardOfAsync(db, cardId, engineStatus, ct);
        // A card id that does not exist says nothing about the lane.
        var stopped = card is null && runsNothing && cardId is null;
        if (card is null && !stopped) return;
        FleetSlotEvent Event(string lane) => new()
        {
            Kind = FleetSlotEventKinds.Heartbeat, MachineId = machineId, LaneId = lane, TaskId = card, At = now, ReportedAt = now, ReceivedAt = now
        };
        var lanes = (await db.FleetSlotEvents.Where(v => v.Kind == FleetSlotEventKinds.Heartbeat && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId)
                .OrderBy(v => v.At).ThenBy(v => v.Id).ToListAsync(ct))
            .GroupBy(v => v.LaneId, StringComparer.OrdinalIgnoreCase).Select(lane => lane.ToArray()).ToArray();
        // Only a lane that had a card can stop, and it stops once.
        if (stopped)
            db.FleetSlotEvents.AddRange(lanes.Where(l => l[^1].TaskId is not null && (laneName is null || StationLogic.Same(l[^1].LaneId, laneName)))
                .Select(l => Event(l[^1].LaneId)));
        else db.FleetSlotEvents.Add(Event(laneName!));

        var cutoff = now - KeepEvidence;
        if (!lanes.Any(l => l[0].At < cutoff)) return;
        var times = await db.FleetWorkPreviews.Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId).Select(p => p.CapturedAt).ToListAsync(ct);
        var needed = new HashSet<FleetSlotEvent>(ReferenceEqualityComparer.Instance);
        foreach (var lane in lanes) KeepGiven(lane, times.Append(now), needed);
        db.FleetSlotEvents.RemoveRange(lanes.SelectMany(l => l).Where(v => v.At < cutoff && !needed.Contains(v)));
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

    /// <summary>The newest event so far. Everything that an assignment leads to comes after it.</summary>
    public static async Task<int> LastEventAsync(AppDbContext db, CancellationToken ct) => await db.FleetSlotEvents.MaxAsync(v => (int?)v.Id, ct) ?? 0;

    /// <summary>
    /// Takes back the claim of an assignment that failed, with every event that a preview made from it meanwhile, and settles
    /// the machine's previews without it. Claims from before the assignment stay.
    /// </summary>
    /// <param name="after">The newest event from before the assignment. See <see cref="LastEventAsync"/>.</param>
    public static async Task ForgetClaimAsync(
        AppDbContext db, string machineId, string laneId, int taskId, int after, DateTime claimedBefore, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // A preview can also have noticed the card's earlier claim meanwhile, which is still true.
        await db.FleetSlotEvents.Where(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == taskId && v.Id > after && v.At > claimedBefore
            && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId && EF.Functions.Collate(v.LaneId, "NOCASE") == laneId).ExecuteDeleteAsync(ct);
        (await LoadAsync(db, machineId, null, now, ct)).Settle();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Older databases compared slot ids by case, so one slot could have several rows. The one that a live write would have
    /// kept is the slot's output. What every row said about the slot becomes evidence before the others go, and settles the
    /// card of that output together with the leases, claims and heartbeats of the machine. The caller has the transaction.
    /// </summary>
    public static void MergeSpellings(AppDbContext db, DateTime now)
    {
        // Images are left out, since they can be large and do not change.
        var rows = db.FleetWorkPreviews.AsNoTracking().Select(p => new FleetWorkPreview
        {
            Id = p.Id, MachineId = p.MachineId, LaneId = p.LaneId, TaskId = p.TaskId, TaskIdSent = p.TaskIdSent, TaskIdAt = p.TaskIdAt,
            TaskIdCleared = p.TaskIdCleared, HolderTaskId = p.HolderTaskId, HolderAt = p.HolderAt, HolderInferred = p.HolderInferred,
            StatedTaskId = p.StatedTaskId, StatedAt = p.StatedAt, CardSince = p.CardSince,
            LaneName = p.LaneName, LaneNameSince = p.LaneNameSince, ReportedAt = p.ReportedAt, Kind = p.Kind, SummaryText = p.SummaryText,
            TerminalTail = p.TerminalTail, DiffSummary = p.DiffSummary, CapturedAt = p.CapturedAt, UpdatedAt = p.UpdatedAt
        }).ToArray();
        foreach (var machine in rows.GroupBy(r => r.MachineId, StringComparer.OrdinalIgnoreCase))
        {
            var slots = machine.GroupBy(r => r.LaneId, StringComparer.OrdinalIgnoreCase).ToArray();
            if (slots.All(s => s.Count() == 1)) continue;
            var from = new Sources(db, machine.Key, now);
            from.Events = [.. from.EventQuery.AsNoTracking()];
            var merged = new List<(FleetWorkPreview Keep, FleetWorkPreview[] Spellings, FleetSlotAssociation[] Old, List<FleetSlotEvent> Events)>();
            foreach (var slot in slots)
            {
                if (slot.Count() == 1)
                {
                    from.Rows.Add(slot.First());
                    continue;
                }
                // Each row is written again in the order of arrival, so clocks that ran ahead count as they do for a live write.
                var added = new List<FleetSlotEvent>();
                var old = slot.Select(FleetSlotAssociation.Of).ToArray();
                FleetWorkPreview? keep = null;
                foreach (var row in slot.OrderBy(r => r.UpdatedAt).ThenBy(r => r.Id))
                {
                    row.ReportedAt ??= row.CapturedAt;
                    var known = from.Events.FirstOrDefault(v => IsOf(v, row));
                    var sample = new FleetSlotEvent
                    {
                        Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId,
                        ReportedAt = row.ReportedAt.Value, ReceivedAt = row.UpdatedAt
                    };
                    sample.At = known?.At ?? Effective(sample, row.UpdatedAt, added);
                    row.CapturedAt = sample.At;
                    if (known is null) added.AddRange(FromRow(row, ExistingCards(db, row.SummaryText, row.TerminalTail, row.DiffSummary).ToHashSet()));
                    if (keep is null || !IsOlder(sample, keep)) keep = row;
                }
                from.Rows.Add(keep!);
                from.Events.AddRange(added);
                merged.Add((keep!, [.. slot], old, added));
            }
            from.ReadRows(from.UnreadCardQuery.ToHashSet());
            from.Leases = [.. from.LeaseQuery];
            from.Beats = [.. from.BeatQuery];
            var before = from.Events.Count;
            from.ReadClaims(FleetWorkPreviewStore.SlotAssignments(db, now), from.TwinQuery.Any());
            var claims = from.Events.Skip(before).ToArray();
            from.Ended = [.. from.EndedQuery];
            var ledger = from.Ledger([.. from.OwnerQuery]);
            // The merge gets one record for all spellings below.
            ledger.before.Clear();

            foreach (var (keep, spellings, old, added) in merged)
            {
                ledger.Settle(keep);
                var gone = spellings.Where(r => r.Id != keep.Id).Select(r => r.Id).ToArray();
                db.FleetWorkPreviews.Where(p => gone.Contains(p.Id)).ExecuteDelete();
                db.FleetWorkPreviews.Where(p => p.Id == keep.Id).ExecuteUpdate(s => s
                    .SetProperty(p => p.TaskId, keep.TaskId).SetProperty(p => p.TaskIdSent, keep.TaskIdSent).SetProperty(p => p.TaskIdAt, keep.TaskIdAt)
                    .SetProperty(p => p.TaskIdCleared, keep.TaskIdCleared).SetProperty(p => p.HolderTaskId, keep.HolderTaskId)
                    .SetProperty(p => p.HolderAt, keep.HolderAt).SetProperty(p => p.HolderInferred, keep.HolderInferred)
                    .SetProperty(p => p.StatedTaskId, keep.StatedTaskId).SetProperty(p => p.StatedAt, keep.StatedAt)
                    .SetProperty(p => p.CapturedAt, keep.CapturedAt).SetProperty(p => p.ReportedAt, keep.ReportedAt)
                    .SetProperty(p => p.CardSince, keep.CardSince).SetProperty(p => p.LaneName, keep.LaneName).SetProperty(p => p.LaneNameSince, keep.LaneNameSince));
                db.FleetSlotEvents.AddRange(added);
                db.ActivityEvents.Add(FleetSlotAssociation.Changed(keep, old, ledger.cardProjects, "fleet-startup", "FleetSlotSpellingsMerged",
                    $"{spellings.Length} spellings of {keep.MachineId}/{keep.LaneId} became one slot with {FleetSlotAssociation.Of(keep).Named}", now));
            }
            // A claim can be gone from its card before the next preview, and it decided these outputs.
            db.FleetSlotEvents.AddRange(claims);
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
    int Id, string MachineId, string LaneId, int? TaskId, DateTime? TaskIdAt, bool Cleared, int? HolderTaskId, DateTime? HolderAt, DateTime CapturedAt,
    bool HolderInferred = false, int? StatedTaskId = null, DateTime? StatedAt = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [JsonIgnore]
    public int? Card => TaskId ?? HolderTaskId;

    [JsonIgnore]
    public string Named => NameOf(Card, Cleared) + (HolderInferred ? $", or {NameOf(StatedTaskId, StatedAt is not null)} if its claim means another machine" : "");

    /// <summary>Everything that decides whose output a reader shows. The fallback counts too, since readers that know of a twin machine show it.</summary>
    [JsonIgnore]
    public (int? Card, bool Cleared, bool Inferred, int? Stated, bool StatedNone) Owner =>
        (Card, Cleared, HolderInferred, StatedTaskId, StatedTaskId is null && StatedAt is not null);

    private static string NameOf(int? card, bool cleared) => card is int id ? $"card #{id}" : cleared ? "no card" : "an unknown card";

    public static FleetSlotAssociation Of(FleetWorkPreview row) => new(row.Id, row.MachineId, row.LaneId, row.TaskId, row.TaskIdAt,
        row.TaskId is null && row.TaskIdCleared, row.HolderTaskId, row.HolderAt, row.CapturedAt, row.HolderInferred, row.StatedTaskId, row.StatedAt);

    public static ActivityEvent Changed(
        FleetWorkPreview row, IReadOnlyList<FleetSlotAssociation> old, IReadOnlyDictionary<int, int> cardProjects,
        string actor, string eventType, string message, DateTime now)
    {
        var current = Of(row);
        var previous = old.SelectMany(o => new[] { o.Card, o.StatedTaskId }).FirstOrDefault(card => card is not null && card != current.Card);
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
