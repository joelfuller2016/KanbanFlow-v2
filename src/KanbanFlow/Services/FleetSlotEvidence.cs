using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// What a statement about a slot is. Only <see cref="Sent"/> can say on its own that there is no card. An
/// <see cref="Output"/> names no card, and <see cref="Stopped"/> says that the lane ended its work.
/// </summary>
public enum FleetSlotSource
{
    Sent,
    Header,
    Text,
    Heartbeat,
    Claim,
    Lease,
    Output,
    Stopped
}

/// <summary>
/// When a statement reached the hub. Among statements of one time the last to arrive counts, so every comparison of two
/// times that can be equal goes by this too.
/// </summary>
public readonly record struct FleetSlotArrival(DateTime ReceivedAt, int EventId) : IComparable<FleetSlotArrival>
{
    public int CompareTo(FleetSlotArrival other) =>
        ReceivedAt != other.ReceivedAt ? ReceivedAt.CompareTo(other.ReceivedAt) : EventId.CompareTo(other.EventId);

    /// <summary>True when the first statement counts after the second. Without both arrivals two equal times have no order.</summary>
    public static bool IsAfter(DateTime at, FleetSlotArrival? arrival, DateTime otherAt, FleetSlotArrival? other) =>
        at != otherAt ? at > otherAt : arrival is { } mine && other is { } theirs && mine.CompareTo(theirs) > 0;
}

/// <summary>One dated statement about one slot. Only a lease and a claim that was made again have an end.</summary>
public sealed record FleetSlotEvidence(DateTime At, FleetSlotSource Source, int? TaskId, DateTime? Until = null)
{
    /// <summary>The project and lane name that a preview gave. They tell one lane without a card from the next.</summary>
    public int? ProjectId { get; init; }
    public string? LaneName { get; init; }

    /// <summary>The stored event, or 0. It keeps two runs apart that begin at the same time.</summary>
    public int Id { get; init; }
}

/// <summary>The card of a slot at one time.</summary>
/// <param name="TaskId">The card that the lane itself sent last, while nothing newer replaced it.</param>
/// <param name="SentAt">When that card, or the statement that there is none, was sent.</param>
/// <param name="HolderTaskId">Otherwise the card that newer evidence had given the slot.</param>
public sealed record FleetSlotCard(
    int? TaskId = null, DateTime? SentAt = null, int? HolderTaskId = null, DateTime? HolderAt = null)
{
    /// <summary>True when the lane said that it has no card. Without a card or this, the card is not known.</summary>
    public bool Cleared { get; init; }

    /// <summary>When the present run began or was first seen. Null when nothing dates it.</summary>
    public DateTime? Since { get; init; }

    /// <summary>The project that a lane without a card gave for its present run.</summary>
    public int? ProjectId { get; init; }

    /// <summary>What began the present run. It stays the same for the whole run and differs for the next one, also at one time.</summary>
    public string? RunKey { get; init; }

    public int? Card => TaskId ?? HolderTaskId;

    /// <summary>The card that the evidence gives the slot at this time. See <see cref="FleetSlotHistory"/>.</summary>
    public static FleetSlotCard At(IEnumerable<FleetSlotEvidence> evidence, DateTime until) => FleetSlotHistory.Of(evidence).At(until);
}

/// <summary>
/// The card, project and run of one slot over time. It follows every statement in the order of the times they describe,
/// whatever the order in which they arrived. Statements with one time count in the order of the list, so the last one wins.
/// <list type="bullet">
/// <item>A lease holds the slot from its start to its end. When it ends its card goes, unless the lane stated it itself.</item>
/// <item>A lease that starts at the time of another statement comes before it, so what the lane says then still counts.</item>
/// <item>A heartbeat or claim made while another card's lease held the slot is about another worker.</item>
/// <item>A lease or claim starts a new run even of the same card. A heartbeat or preview of that card only confirms it.</item>
/// <item>A stop ends the run. Whatever comes next starts another one, also with the same card. Only a lease still holds its card.</item>
/// <item>A claim ends when its card is claimed again for the slot, also when that may mean another machine of the name.</item>
/// <item>A card that is only mentioned in text takes a stated card away but gives none, and never undoes a clear.</item>
/// <item>A run without a card keeps the project that its lane gave. Another lane name or project there is another run.</item>
/// </list>
/// </summary>
public sealed class FleetSlotHistory
{
    /// <summary>One boundary: the start of a statement, or the end of a lease or claim.</summary>
    internal readonly record struct Step(DateTime At, bool Ends, FleetSlotEvidence Evidence);

    /// <summary>All that the next statement depends on, besides the open leases. The source is null while no card is known.</summary>
    /// <param name="Ended">True after a stop, until something shows that the lane runs again.</param>
    internal readonly record struct State(
        FleetSlotSource? Source, int? Card, DateTime Stated, DateTime Since, DateTime RunAt, int RunId, int? ProjectId, string? LaneName, bool Ended);

    private readonly List<(DateTime At, State State)> states = [];

    internal State StateAt(DateTime until)
    {
        for (var i = states.Count - 1; i >= 0; i--)
            if (states[i].At <= until) return states[i].State;
        return default;
    }

    public FleetSlotCard At(DateTime until)
    {
        var now = StateAt(until);
        static DateTime? Known(DateTime at) => at == DateTime.MinValue ? null : at;
        var card = now.Source is null ? new FleetSlotCard()
            : now.Source == FleetSlotSource.Sent || now.Card is null ? new(now.Card, Known(now.Stated))
            : new(HolderTaskId: now.Card, HolderAt: Known(now.Stated));
        return card with
        {
            Cleared = now.Source is not null && now.Card is null, Since = Known(now.Since), ProjectId = now.Card is null ? now.ProjectId : null,
            RunKey = now.RunAt == default && now.RunId == 0 ? null : FormattableString.Invariant($"{now.RunAt.Ticks:x}-{now.RunId}")
        };
    }

    public static FleetSlotHistory Of(IEnumerable<FleetSlotEvidence> evidence) => Of(Dated(evidence));

    /// <summary>The boundaries of these statements in the order in which they count.</summary>
    internal static Step[] Dated(IEnumerable<FleetSlotEvidence> evidence) =>
        [.. evidence.Where(e => !(e.Until <= e.At))
            .SelectMany(e => e.Until is DateTime end ? new[] { new Step(e.At, false, e), new Step(end, true, e) } : [new Step(e.At, false, e)])
            .OrderBy(s => s.At).ThenBy(s => s.Ends ? 0 : s.Evidence.Source == FleetSlotSource.Lease ? 1 : 2)
            .ThenBy(s => s.Evidence.Source == FleetSlotSource.Lease ? s.Evidence.TaskId : 0)];

    internal static FleetSlotHistory Of(IEnumerable<Step> dated)
    {
        var history = new FleetSlotHistory();
        var open = new List<FleetSlotEvidence>();
        State now = default;
        foreach (var (at, ends, item) in dated)
        {
            if (ends) End(at, item);
            else Follow(at, item);
            history.states.Add((at, now));
        }
        return history;

        bool Stands() => now.Source is FleetSlotSource.Sent or FleetSlotSource.Header;
        void Begin(FleetSlotSource source, int? card, DateTime at, int id) => now = new(source, card, at, at, at, id, null, null, false);
        void Restart(DateTime at, int id) => now = now with { Since = at, RunAt = at, RunId = id, Ended = false };
        // What the lane said about its project outlives the card.
        void Forget(DateTime at, int id) => now = new(null, null, default, default, at, id, now.ProjectId, now.LaneName, false);

        void End(DateTime at, FleetSlotEvidence item)
        {
            open.Remove(item);
            // What the lane said about itself outlives the lease.
            if (now.Source is null || now.Card != item.TaskId || Stands()) return;
            if (open.LastOrDefault() is { } still) { if (still.TaskId != item.TaskId) Begin(FleetSlotSource.Lease, still.TaskId, at, still.Id); }
            else if (now.Source is FleetSlotSource.Lease or FleetSlotSource.Claim) Forget(at, item.Id);
        }

        void Follow(DateTime at, FleetSlotEvidence item)
        {
            var same = !now.Ended && now.Source is not null && now.Card == item.TaskId;
            var stands = Stands();
            var holder = open.LastOrDefault();
            switch (item.Source)
            {
                case FleetSlotSource.Lease:
                    open.Add(item);
                    if (same && stands) Restart(at, item.Id);
                    else Begin(item.Source, item.TaskId, at, item.Id);
                    break;
                case FleetSlotSource.Claim or FleetSlotSource.Heartbeat when holder is not null:
                    // Work under a lease ends with it, so it counts as the lease's.
                    if (holder.TaskId != item.TaskId) break;
                    if (!same) Begin(FleetSlotSource.Lease, item.TaskId, at, item.Id);
                    else if (item.Source == FleetSlotSource.Claim) Restart(at, item.Id);
                    break;
                case FleetSlotSource.Claim:
                    if (same && stands) Restart(at, item.Id);
                    else Begin(item.Source, item.TaskId, at, item.Id);
                    break;
                case FleetSlotSource.Stopped:
                    if (now.Ended) break;
                    if (holder is not null && now.Source is not null && now.Card == holder.TaskId)
                        now = now with { Source = FleetSlotSource.Lease, Stated = holder.At, Ended = true };
                    // A lane that said it has no card has none after its work either.
                    else now = new(now.Card is null ? now.Source : null, null, now.Card is null ? now.Stated : default, at, at, item.Id, null, null, true);
                    break;
                case FleetSlotSource.Sent:
                    if (same) now = now with { Source = item.Source, Stated = at };
                    else Begin(item.Source, item.TaskId, at, item.Id);
                    break;
                case FleetSlotSource.Text:
                    if (!stands || now.Card is null || now.Card == item.TaskId) break;
                    // The lane no longer stands for the card, but a lease on it still does.
                    if (holder?.TaskId == now.Card) now = now with { Source = FleetSlotSource.Lease, Stated = holder!.At };
                    else Forget(at, item.Id);
                    break;
                case FleetSlotSource.Header when same:
                    // A first line that confirms the card is the lane's own word, whatever gave the card before.
                    if (now.Source != FleetSlotSource.Sent) now = now with { Source = item.Source, Stated = at };
                    else if (item.TaskId is null) now = now with { Stated = at };
                    break;
                case FleetSlotSource.Header or FleetSlotSource.Heartbeat:
                    if (!same) Begin(item.Source, item.TaskId, at, item.Id);
                    else if (now.Source == FleetSlotSource.Claim) now = now with { Source = item.Source };
                    break;
            }
            if (item.Source is FleetSlotSource.Sent or FleetSlotSource.Header or FleetSlotSource.Text or FleetSlotSource.Output) Show(at, item);
        }

        // What a preview says about its lane besides the card.
        void Show(DateTime at, FleetSlotEvidence item)
        {
            if (now.Ended) Restart(at, item.Id);
            var renamed = item.LaneName is not null && now.LaneName is not null && !StationLogic.Same(item.LaneName, now.LaneName);
            // Without a card nothing else shows that another lane took the slot.
            if (now.Card is null && (renamed || item.ProjectId is not null && now.ProjectId is not null && item.ProjectId != now.ProjectId)) Restart(at, item.Id);
            now = now with { ProjectId = item.ProjectId ?? (renamed ? null : now.ProjectId), LaneName = item.LaneName ?? now.LaneName };
        }
    }
}

/// <summary>
/// Settles the stored previews of one machine from its dated evidence. It runs in the transaction of the write that adds
/// evidence, so the result depends on what was said and when, not on the order in which it arrived. Every statement is
/// given to one slot once for each write, and every slot is replayed once.
/// </summary>
internal sealed class FleetSlotLedger
{
    /// <summary>Old evidence goes after this time, except what decides the card and name of an output that is still stored.</summary>
    private static readonly TimeSpan KeepEvidence = TimeSpan.FromMinutes(30);

    private readonly AppDbContext db;
    private readonly string machineId;
    private readonly DateTime now;
    private readonly DateTime cutoff;
    private readonly List<FleetSlotEvent> events;
    private readonly List<FleetWorkPreview> rows;
    private readonly IReadOnlyDictionary<int, int> cardProjects;
    private readonly Dictionary<FleetWorkPreview, FleetSlotAssociation> before = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FleetWorkPreview> withImage = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<string, Reports> reports;
    // The times at which each name was taken by a slot, oldest first.
    private readonly Dictionary<string, (string Slot, DateTime From, FleetSlotArrival? Arrival)[]> takers;
    // Everything said about each slot, in the order in which statements of one time count.
    private readonly Dictionary<string, Statement[]> statedOn;
    // Old statements under a name that no slot had, or that several had and nothing told apart.
    private readonly List<FleetSlotEvent> unplaced = [];

    /// <summary>One lease, heartbeat or claim, under the name it used for the lane.</summary>
    /// <param name="Inferred">True when the text it came from did not say whether it means the PC or a VM of that name.</param>
    /// <param name="Slot">The slot, when it is already known.</param>
    private sealed record Given(string LaneId, FleetSlotEvidence Evidence, bool Inferred = false, string? Slot = null, FleetSlotEvent? Event = null);

    /// <param name="Order">The place among all evidence, which decides between statements of one time.</param>
    private sealed record Statement(int Order, FleetSlotEvidence Evidence, bool Inferred, FleetSlotEvent? Event);

    private FleetSlotLedger(
        AppDbContext db, string machineId, DateTime now, List<FleetSlotEvent> events, List<FleetWorkPreview> rows,
        IReadOnlyList<Given> outside, IReadOnlyDictionary<int, int> cardProjects, IReadOnlyList<(int TaskId, string LaneId, DateTime At)> claimed)
    {
        (this.db, this.machineId, this.now, cutoff, this.events, this.rows, this.cardProjects) = (db, machineId, now, now - KeepEvidence, events, rows, cardProjects);
        foreach (var row in rows) before[row] = FleetSlotAssociation.Of(row);
        reports = By(events.Where(v => v.Kind == FleetSlotEventKinds.Preview), v => v.LaneId).ToDictionary(s => s.Key, s => new Reports(s.Value, cutoff), Same);
        takers = By(reports.SelectMany(slot => slot.Value.Names.OfType<FleetSlotEvent>()
                .DistinctBy(v => (v.LaneName, v.NamedSince)).Select(v => (Name: v.LaneName!, Slot: slot.Key,
                    From: v.NamedSince!.Value, Arrival: v.At == v.NamedSince ? ArrivalOf(v) : (FleetSlotArrival?)null))), t => t.Name)
            .ToDictionary(t => t.Key, t => t.Value.Select(v => (v.Slot, v.From, v.Arrival)).OrderBy(v => v.From).ToArray(), Same);
        statedOn = Place([.. events.Select(v => GivenBy(v, claimed)).OfType<Given>(), .. outside]);
    }

    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    private static FleetSlotArrival ArrivalOf(FleetSlotEvent item) => new(item.ReceivedAt, item.Id);

    private static Dictionary<string, T[]> By<T>(IEnumerable<T> items, Func<T, string> key) =>
        items.GroupBy(key, Same).ToDictionary(g => g.Key, g => g.ToArray(), Same);

    /// <summary>
    /// The previews of one slot, oldest first, with the name that the lane had at each. A slot that was silent for longer
    /// than a lane is shown starts anew, so a name from before that is not the name of what runs there now.
    /// </summary>
    private sealed class Reports
    {
        public FleetSlotEvent[] All { get; }

        /// <summary>For each preview the one that gave the lane its name by then, or null.</summary>
        public FleetSlotEvent?[] Names { get; }

        public Reports(FleetSlotEvent[] all, DateTime cutoff)
        {
            (All, Names) = (all, new FleetSlotEvent?[all.Length]);
            for (var i = 0; i < all.Length; i++)
            {
                var item = all[i];
                var previous = i > 0 ? all[i - 1] : null;
                // Previews from before the cutoff may be gone, and then what was known while they were there counts.
                var whole = previous?.At >= cutoff;
                var occupied = previous is not null && item.At - previous.At <= FleetLaneReportSet.KeepFor ? previous.OccupiedSince!.Value : item.At;
                if (item.OccupiedSince is DateTime known && !whole && known < occupied) occupied = known;
                if (item.OccupiedSince != occupied) item.OccupiedSince = occupied;
                var inherited = previous is not null && occupied <= previous.At ? Names[i - 1] : null;
                Names[i] = item.LaneName is null ? inherited : item;
                if (item.LaneName is null) continue;
                var since = inherited is null ? item.NamedSince is DateTime named && !whole && named >= occupied && named < item.At ? named : item.At
                    : !StationLogic.Same(inherited.LaneName, item.LaneName) ? item.At
                    : whole ? inherited.NamedSince!.Value : item.NamedSince ?? inherited.NamedSince!.Value;
                if (item.NamedSince != since) item.NamedSince = since;
            }
        }

        public int LastBy(DateTime at, FleetSlotArrival? arrival = null)
        {
            var (low, high) = (0, All.Length);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (All[middle].At > at) high = middle;
                else low = middle + 1;
            }
            var last = low - 1;
            while (last >= 0 && FleetSlotArrival.IsAfter(All[last].At, ArrivalOf(All[last]), at, arrival)) last--;
            return last;
        }

        public bool WasActive(DateTime at, FleetSlotArrival? arrival) => LastBy(at, arrival) is >= 0 and var last && at - All[last].At <= FleetLaneReportSet.KeepFor;
    }

    private static Given? GivenBy(FleetSlotEvent item, IReadOnlyList<(int TaskId, string LaneId, DateTime At)> claimed)
    {
        if (item.Kind == FleetSlotEventKinds.Preview) return new(item.LaneId, Stated(item), Slot: item.LaneId, Event: item);
        // A heartbeat that names no lane counts once it is known which one it is about.
        if (item.SlotId is null && string.IsNullOrWhiteSpace(item.LaneId)) return null;
        Given Said(FleetSlotSource source, DateTime? until = null) =>
            new(item.LaneId, new(item.At, source, item.TaskId, until) { Id = item.Id }, item.MachineInferred, item.SlotId, item);
        if (item.Kind != FleetSlotEventKinds.Claim) return Said(item.TaskId is null ? FleetSlotSource.Stopped : FleetSlotSource.Heartbeat);
        return Said(FleetSlotSource.Claim, claimed.Where(c => c.TaskId == item.TaskId && c.At > item.At && StationLogic.Same(c.LaneId, item.LaneId))
            .Select(c => (DateTime?)c.At).Min());
    }

    /// <summary>
    /// What one preview said about its lane. The id it sent outranks its first line, and that its other text. A card that
    /// has been deleted since still took the slot from the one before.
    /// </summary>
    private static FleetSlotEvidence Stated(FleetSlotEvent item) => (item switch
    {
        { TaskIdSent: true } => new FleetSlotEvidence(item.At, FleetSlotSource.Sent, item.TaskId),
        { HeaderSent: true } => new(item.At, FleetSlotSource.Header, item.HeaderTaskId),
        { TextTaskId: int text } => new(item.At, FleetSlotSource.Text, text),
        _ => new(item.At, FleetSlotSource.Output, null)
    }) with { Id = item.Id, ProjectId = item.ProjectId, LaneName = item.LaneName };

    /// <summary>Gives every statement to the one slot that it is about.</summary>
    private Dictionary<string, Statement[]> Place(Given[] given)
    {
        var placed = new Dictionary<string, List<Statement>>(Same);
        void Put(string slot, int order)
        {
            if (!placed.TryGetValue(slot, out var list)) placed[slot] = list = [];
            list.Add(new(order, given[order].Evidence, given[order].Inferred, given[order].Event));
        }

        var unsure = new List<(int Order, string[] Slots)>();
        for (var i = 0; i < given.Length; i++)
        {
            var slots = SlotsOf(given[i]);
            if (slots is [var only]) Put(only, i);
            else unsure.Add((i, slots));
        }
        // Where several slots had the name, the cards that they are known to have had by then tell which is meant.
        var known = new Dictionary<string, FleetSlotHistory>(Same);
        FleetSlotCard CardAt(string slot, DateTime at, int order)
        {
            var statements = placed.GetValueOrDefault(slot) ?? [];
            FleetSlotHistory history;
            if (statements.Any(s => s.Evidence.At == at && s.Order > order && s.Event is not null))
                history = FleetSlotHistory.Of(ThroughCapture(statements, at, order).Select(s => s.Evidence));
            else if (!known.TryGetValue(slot, out history!))
                known[slot] = history = FleetSlotHistory.Of(statements.Select(s => s.Evidence));
            return history.At(at) is { Card: int id } card && cardProjects.ContainsKey(id) ? card : new();
        }
        var decided = unsure.Select(u => (u.Order, Slot: Meant(u.Slots, given[u.Order], u.Order, CardAt))).ToArray();
        foreach (var (order, slot) in decided)
        {
            if (slot is not null) Put(slot, order);
            else if (given[order].Event is { } none) unplaced.Add(none);
        }
        return placed.ToDictionary(s => s.Key, s => s.Value.OrderBy(v => v.Order).ToArray(), Same);
    }

    /// <summary>The slots that a statement can be about. A name counts as the lanes used it at that time.</summary>
    private string[] SlotsOf(Given given)
    {
        if (given.Slot is not null) return [given.Slot];
        var (name, at) = (given.LaneId, given.Evidence.At);
        FleetSlotArrival? arrival = given.Event is null ? null : ArrivalOf(given.Event);
        // A slot of that id only blocks the name while it is in use. One that came later was not meant.
        if (reports.GetValueOrDefault(name)?.WasActive(at, arrival) == true || !takers.TryGetValue(name, out var users)) return [name];
        var found = users.Where(u => u.From <= at).Select(u => u.Slot).Distinct(Same).Where(slot =>
        {
            var own = reports[slot];
            return own.WasActive(at, arrival) && own.Names[own.LastBy(at, arrival)] is { } used
                && StationLogic.Same(used.LaneName, name) && !NameMovedOn(slot, used, at, arrival);
        }).ToArray();
        return found.Length == 0 ? [name] : found;
    }

    /// <summary>
    /// Which of the slots that shared a name a statement is about: the one on its card, else the one that is seen on that
    /// card later, else the only one without another card, else the only one that did not show another card since.
    /// Otherwise nothing tells, and it counts for none.
    /// </summary>
    private string? Meant(string[] slots, Given given, int order, Func<string, DateTime, int, FleetSlotCard> cardAt)
    {
        var said = given.Evidence;
        if (said.TaskId is not int card) return null;
        var on = slots.Where(s => cardAt(s, said.At, order).Card == card).ToArray();
        // Slots on one card and name are one lane that moved, and it is where it was seen last.
        if (on.Length > 0)
        {
            FleetSlotArrival? arrival = given.Event is null ? null : ArrivalOf(given.Event);
            return on.Select(s => (Slot: s, Report: reports[s].All[reports[s].LastBy(said.At, arrival)]))
                .OrderByDescending(s => s.Report.At).ThenByDescending(s => ArrivalOf(s.Report)).First().Slot;
        }
        var open = slots.Where(s => cardAt(s, said.At, order).Card is null).ToArray();
        if (open.Where(s => cardAt(s, now, int.MaxValue).Card == card).ToArray() is [var later]) return later;
        if (open.Where(s => cardAt(s, now, int.MaxValue).Card is null).ToArray() is [var free]) return free;
        return slots.Where(s => !(cardAt(s, now, int.MaxValue) is { Card: not null } since && (since.SentAt ?? since.HolderAt) > said.At)).ToArray() is [var left] ? left : null;
    }

    /// <summary>True when another slot had taken the name by then and this one had shown nothing since, so the lane moved there.</summary>
    private bool NameMovedOn(string slot, FleetSlotEvent name, DateTime by, FleetSlotArrival? arrival = null)
    {
        var own = reports[slot];
        var shown = own.All[own.LastBy(by, arrival)];
        // Two slots first observed under one name in the same capture have no preceding tenure
        // to take over. They stay candidates until card or worker evidence distinguishes them.
        return takers[name.LaneName!].Any(t => !StationLogic.Same(t.Slot, slot) && t.From > name.NamedSince
            && FleetSlotArrival.IsAfter(t.From, t.Arrival, shown.At, ArrivalOf(shown))
            && !FleetSlotArrival.IsAfter(t.From, t.Arrival, by, arrival));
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

        // The event of each row that did not name one yet.
        private readonly Dictionary<FleetWorkPreview, FleetSlotEvent> read = new(ReferenceEqualityComparer.Instance);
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
            select new LeaseRow(new FleetTaskLease
            {
                Id = lease.Id, TaskId = lease.TaskId, MachineId = lease.MachineId, LaneId = lease.LaneId, Provider = lease.Provider,
                TtlSeconds = lease.TtlSeconds, AcquiredAt = lease.AcquiredAt, HeartbeatAt = lease.HeartbeatAt, ExpiresAt = lease.ExpiresAt
            }, task.Feature.ProjectId);

        public IQueryable<FleetPcHeartbeat> BeatQuery
        {
            get
            {
                var name = FleetSlotId.IsVm(machineId) ? "" : FleetSlotId.Name(machineId).ToLowerInvariant();
                return db.FleetPcHeartbeats.AsNoTracking().Where(h => h.MachineName.ToLower() == name);
            }
        }

        private string Twin => "vm:" + FleetSlotId.Name(machineId);

        /// <summary>True when the machine registry has a VM of this PC's name, whether or not it has reported.</summary>
        public bool HasTwin(IEnumerable<string> registered) => registered.Any(id => FleetSlotId.SameMachine(id, Twin));

        /// <summary>One element when such a VM has a lease or a preview.</summary>
        public IQueryable<int> TwinQuery
        {
            get
            {
                var twin = Twin;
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

        private FleetSlotEvent? EventOf(FleetWorkPreview row) => Events.Where(v => IsOf(v, row)).MaxBy(v => v.Id);

        /// <summary>Notes on each row which event its output came with, once the new ones have been saved and have an id.</summary>
        public void LinkRows()
        {
            foreach (var row in Rows)
                if ((read.GetValueOrDefault(row) ?? EventOf(row))?.Id is int id) row.EventId = id;
        }

        // Everything that an event lacks may be in the text of its row, which an older version may not have read in full.
        private FleetWorkPreview[] Unread => [.. Rows.Where(r => EventOf(r) is not { HeaderSent: true, TextTaskId: not null, LaneName: not null, ProjectId: not null })];

        /// <summary>The existing cards among those named by the rows that <see cref="ReadRows"/> has to read.</summary>
        public IQueryable<CardOwner> UnreadCardQuery
        {
            get
            {
                var unread = Unread;
                return OwnersOf(db, unread.SelectMany(r => new[] { r.TaskId, EventOf(r)?.TaskId }), [.. unread.SelectMany(r => new[] { r.SummaryText, r.TerminalTail, r.DiffSummary })]);
            }
        }

        /// <summary>
        /// A row stored before there were events becomes evidence of its own slot. The event of a row that an older version
        /// read gets every field that this one finds in the text, and keeps what only it knew.
        /// </summary>
        /// <param name="cards">See <see cref="UnreadCardQuery"/>.</param>
        public void ReadRows(IEnumerable<CardOwner> cards)
        {
            var owners = cards.ToDictionary(c => c.Id, c => c.ProjectId);
            foreach (var row in Unread)
            {
                if (EventOf(row) is not { } own)
                {
                    var stored = FromRow(row, owners).ToArray();
                    Events.AddRange(stored);
                    read[row] = stored[^1];
                    continue;
                }
                CompleteEvent(own, row, owners);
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
            {
                if ((beat.LaneId ?? beat.WorktreeBranch) is not { Length: > 0 } lane) continue;
                var card = beat.CardId is int sent && owners.ContainsKey(sent) ? sent : FleetBoardComposer.LastCard(beat.EngineStatus, owners.ContainsKey);
                // Previous versions retained the separate physical address only on the latest PC heartbeat.
                var recorded = Events.Where(v => v.Kind == FleetSlotEventKinds.Heartbeat && v.At == beat.ReceivedAt
                    && StationLogic.Same(v.LaneId, lane) && v.TaskId == card).MaxBy(v => v.Id);
                if (recorded is not null) recorded.SlotId ??= beat.LaneId;
                else if (card is not null) outside.Add(new(lane, new(beat.ReceivedAt, FleetSlotSource.Heartbeat, card), Slot: beat.LaneId));
            }
            // An expired lease ended at its expiry, however late it was swept.
            outside.AddRange(Ended.Select(h => new Given(h.LaneId, new(h.AcquiredAt, FleetSlotSource.Lease, h.TaskId, h.EndedAt < h.ExpiresAt ? h.EndedAt : h.ExpiresAt))));
            return new(db, machineId, now, InOrder(Events), Rows, outside, owners,
                [.. claimed, .. Events.Where(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId is not null).Select(v => (v.TaskId!.Value, v.LaneId, v.At))]);
        }
    }

    /// <summary>
    /// Of statements with one time the last to arrive counts. Only the previews of one slot are different: while its clock
    /// runs ahead their times are cut to the arrival, and then the sender's own times still tell their order.
    /// </summary>
    private static List<FleetSlotEvent> InOrder(IEnumerable<FleetSlotEvent> events)
    {
        var ordered = new List<FleetSlotEvent>();
        foreach (var item in events.OrderBy(v => v.At).ThenBy(v => v.ReceivedAt).ThenBy(v => v.Id == 0 ? int.MaxValue : v.Id))
        {
            var at = ordered.Count;
            if (item.Kind == FleetSlotEventKinds.Preview)
                for (var i = ordered.Count - 1; i >= 0 && ordered[i].At == item.At; i--)
                    if (IsPreview(ordered[i], item.LaneId) && ordered[i].ReportedAt > item.ReportedAt) at = i;
            ordered.Insert(at, item);
        }
        return ordered;
    }

    private sealed record CardOwner(int Id, int ProjectId);

    /// <param name="incoming">The preview being written, or null to settle again after evidence was taken back.</param>
    public static async Task<FleetSlotLedger> LoadAsync(AppDbContext db, string machineId, FleetSlotEvent? incoming, DateTime now, CancellationToken ct)
    {
        // The images of a PC can be large, and nothing here needs them. Only a write that replaces one touches it.
        var stored = await db.FleetWorkPreviews.AsNoTracking().Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId)
            .Select(FleetWorkPreviewStore.WithoutImage).ToListAsync(ct);
        var from = new Sources(db, machineId, now) { Rows = [.. stored.Select(p => p.Row)] };
        db.FleetWorkPreviews.AttachRange(from.Rows);
        from.Events = await from.EventQuery.ToListAsync(ct);
        from.ReadRows(await from.UnreadCardQuery.ToListAsync(ct));
        from.Leases = await from.LeaseQuery.ToListAsync(ct);
        from.Beats = await from.BeatQuery.ToListAsync(ct);
        from.ReadClaims(await FleetWorkPreviewStore.SlotAssignmentsAsync(db, now, ct),
            from.HasTwin(await FleetAssignmentStore.RegisteredMachinesAsync(db, ct)) || (await from.TwinQuery.ToListAsync(ct)).Count > 0);
        if (incoming is not null)
        {
            incoming.At = Effective(incoming, now, from.Events);
            from.Events.Add(incoming);
        }
        // An event's id tells which run it began, so new ones get theirs before anything is settled.
        db.FleetSlotEvents.AddRange(from.Events.Where(v => v.Id == 0));
        await db.SaveChangesAsync(ct);
        from.LinkRows();
        from.Ended = await from.EndedQuery.ToListAsync(ct);
        var ledger = from.Ledger(await from.OwnerQuery.ToListAsync(ct));
        ledger.withImage.UnionWith(stored.Where(p => p.HasImage).Select(p => p.Row));
        return ledger;
    }

    /// <summary>True when the row had an image when it was read.</summary>
    public bool HadImage(FleetWorkPreview row) => withImage.Contains(row);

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
    /// Gives every row of the machine the card, run and lane name that the evidence supports, records the changes and drops
    /// evidence that no stored output needs any more. For one row it only does the first.
    /// </summary>
    public void Settle(FleetWorkPreview? only = null)
    {
        foreach (var row in only is null ? rows : [only])
        {
            var own = PreviewsOf(row.LaneId).LastOrDefault(v => IsOf(v, row));
            if (own is null) continue;
            NameRow(row);
            var said = statedOn[row.LaneId];
            var card = CardOf(row, own, said);
            var stated = said.Any(e => e.Inferred) ? CardOf(row, own, said.Where(e => !e.Inferred)) : card;
            (row.TaskIdSent, row.CardSince, row.RunProjectId, row.RunKey) = (own.TaskIdSent, card.Since, card.ProjectId, card.RunKey);
            (row.TaskId, row.TaskIdAt, row.TaskIdCleared, row.HolderTaskId, row.HolderAt) =
                (card.TaskId, card.SentAt, card.Cleared, card.HolderTaskId, card.HolderAt);
            // A claim of the same card still begins another run.
            row.HolderInferred = (stated.Card, stated.Cleared, stated.Since) != (card.Card, card.Cleared, card.Since);
            (row.StatedTaskId, row.StatedAt, row.StatedSince, row.StatedProjectId, row.StatedRunKey) = row.HolderInferred
                ? (stated.Card, stated.SentAt ?? stated.HolderAt, stated.Since, stated.ProjectId, stated.RunKey) : (null, null, null, null, null);
        }
        if (only is not null) return;
        Audit();
        Prune();
    }

    private FleetSlotCard CardOf(FleetWorkPreview row, FleetSlotEvent own, IEnumerable<Statement> said)
    {
        var order = statedOn[row.LaneId].First(s => ReferenceEquals(s.Event, own)).Order;
        var card = FleetSlotCard.At(ThroughCapture(said, row.CapturedAt, order).Select(e => e.Evidence), row.CapturedAt);
        // The id sent with this very output says what it is about, whatever else has the same time.
        if (own.TaskIdSent && (card.SentAt is null || card.TaskId != own.TaskId))
            card = FleetSlotCard.At([Stated(own)], own.At);
        // A deleted card leaves the lane's card unknown. It does not mean that the lane has none.
        return card.Card is int id && !cardProjects.ContainsKey(id) ? new() { RunKey = card.RunKey } : card;
    }

    // A parked capture can be replayed long after a same-tick handover. Events beyond the capture's
    // arrival boundary describe the next output. External lease intervals have their own boundaries.
    private static IEnumerable<Statement> ThroughCapture(IEnumerable<Statement> statements, DateTime at, int order) =>
        statements.Where(s => s.Evidence.At < at || s.Evidence.At == at && (s.Event is null || s.Order <= order));

    private FleetSlotEvent[] PreviewsOf(string slot) => reports.GetValueOrDefault(slot)?.All ?? [];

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
            db.ActivityEvents.AddRange(FleetSlotAssociation.Changed(row, [old], cardProjects, "fleet-preview", "FleetSlotCardChanged",
                $"Output of {row.MachineId}/{row.LaneId} moved from {old.Named} to {current.Named}", now));
        }
    }

    private void NameRow(FleetWorkPreview row)
    {
        var own = reports[row.LaneId];
        var name = own.LastBy(now) is >= 0 and var last ? own.Names[last] : null;
        var used = name is not null && !NameMovedOn(row.LaneId, name, now) && now - name.At <= FleetBoardComposer.ReservationWindow;
        (row.LaneName, row.LaneNameSince) = used ? (name!.LaneName, name.NamedSince) : (null, null);
    }

    /// <summary>
    /// Drops old evidence that decides nothing any more. Statements go only when a replay without them gives the slot the
    /// same state as before, at the capture of its stored output and from the cutoff on, and when they could not matter to
    /// one that is still to arrive.
    /// </summary>
    private void Prune()
    {
        bool Old(FleetSlotEvent? item) => item is { Id: not 0 } && item.At < cutoff;
        if (!events.Any(Old)) return;
        var needed = new HashSet<FleetSlotEvent>(ReferenceEqualityComparer.Instance);
        foreach (var (slot, own) in reports)
        {
            // The newest one from before the cutoff and the one that gave the name then are what later statements go by.
            if (own.LastBy(cutoff) is >= 0 and var last)
            {
                needed.Add(own.All[last]);
                if (own.Names[last] is { } name) needed.Add(name);
            }
            foreach (var row in rows.Where(r => StationLogic.Same(r.LaneId, slot))) needed.UnionWith(own.All.Where(v => IsOf(v, row)));
        }
        var gone = new HashSet<FleetSlotEvent>(unplaced.Concat(events.Where(v => v.SlotId is null && string.IsNullOrWhiteSpace(v.LaneId))).Where(Old),
            ReferenceEqualityComparer.Instance);
        foreach (var (slot, said) in statedOn)
        {
            if (!said.Any(s => Old(s.Event))) continue;
            var boundaries = rows.Where(r => StationLogic.Same(r.LaneId, slot) && r.CapturedAt <= cutoff)
                .Select(r => (At: r.CapturedAt, Order: said.Last(s => s.Event is not null && IsOf(s.Event, r)).Order))
                .Append((At: cutoff, Order: int.MaxValue)).ToArray();
            // Readers that know of a twin machine leave the inferred claims out, so their answer has to stay too.
            var readings = said.Any(s => s.Inferred) ? new[] { false, true } : [false];
            var kept = said.Where(s => s.Evidence.At <= cutoff).ToList();
            foreach (var typed in readings)
                foreach (var (at, order) in boundaries)
                    needed.UnionWith(LastWords(ThroughCapture(kept, at, order).Where(s => !(typed && s.Inferred))));
            FleetSlotHistory.State[] Decided() => [.. from typed in readings from boundary in boundaries
                select FleetSlotHistory.Of(ThroughCapture(kept, boundary.At, boundary.Order).Where(s => !(typed && s.Inferred))
                    .Select(s => s.Evidence)).StateAt(boundary.At)];
            var decided = Decided();
            Drop([.. kept.Where(s => Old(s.Event) && !needed.Contains(s.Event!))]);
            // The previews that tied a name to the slot can be gone now.
            foreach (var item in kept)
                if (Old(item.Event) && item.Event!.Kind != FleetSlotEventKinds.Preview && !StationLogic.Same(item.Event.LaneId, slot)) item.Event.SlotId = slot;

            // Nearly always all of them can go, so they are tried together, and only the half that matters is looked at further.
            void Drop(Statement[] items)
            {
                if (items.Length == 0) return;
                var all = kept;
                var going = items.ToHashSet<Statement>(ReferenceEqualityComparer.Instance);
                kept = [.. kept.Where(s => !going.Contains(s))];
                // An earlier claim of the card ends when a later one begins.
                if (!items.Any(i => i.Event!.Kind == FleetSlotEventKinds.Claim && kept.Any(s => s.Event is { Kind: FleetSlotEventKinds.Claim } other
                        && other.TaskId == i.Event.TaskId && other.At < i.Event.At && StationLogic.Same(other.LaneId, i.Event.LaneId)))
                    && Decided().SequenceEqual(decided))
                {
                    gone.UnionWith(items.Select(i => i.Event!));
                    return;
                }
                kept = all;
                if (items.Length == 1) return;
                Drop(items[..(items.Length / 2)]);
                Drop(items[(items.Length / 2)..]);
            }
        }
        db.FleetSlotEvents.RemoveRange(gone);
    }

    /// <summary>
    /// What still decides the slot when an older statement arrives late: the last word of every kind that sets or ends a card,
    /// the cards mentioned since, and the last project and lane name given. Without a later confirmation of the card, which
    /// changes nothing by itself, a delayed statement from before it would win.
    /// </summary>
    private static HashSet<FleetSlotEvent> LastWords(IEnumerable<Statement> said)
    {
        var dated = said.Where(s => s.Event is not null).OrderBy(s => s.Evidence.At).ThenBy(s => s.Order).ToArray();
        var setters = dated.Where(s => s.Evidence.Source is not (FleetSlotSource.Text or FleetSlotSource.Output)).ToArray();
        var previews = dated.Where(s => s.Event!.Kind == FleetSlotEventKinds.Preview).ToArray();
        return setters.GroupBy(s => s.Evidence.Source).Select(kind => kind.Last())
            .Concat(dated.SkipWhile(s => setters.Length > 0 && !ReferenceEquals(s, setters[^1])).Where(s => s.Evidence.Source == FleetSlotSource.Text)
                .GroupBy(s => s.Evidence.TaskId).Select(card => card.Last()))
            .Append(previews.LastOrDefault(s => s.Evidence.ProjectId is not null)).Append(previews.LastOrDefault(s => s.Evidence.LaneName is not null))
            .OfType<Statement>().Select(s => s.Event!).ToHashSet();
    }

    /// <summary>Reads what a preview's text says about its lane. New previews and rows from older versions both go through here.</summary>
    /// <param name="owners">The project of each existing card that the preview sends or its text names.</param>
    private static void State(FleetSlotEvent item, string? summary, string? terminal, string? diff, IReadOnlyDictionary<int, int> owners)
    {
        var stated = FleetLaneReportSet.StatedBy(item, summary, terminal, diff, owners);
        (item.LaneName, item.ProjectId, item.TextTaskId) = (stated.LaneName, stated.ProjectId, stated.TextTaskId);
        // A first line can name a card that does not exist. Then the other text tells, also about the project.
        item.HeaderSent = stated.HeaderSent && !(stated.TaskId is int card && !owners.ContainsKey(card));
        item.HeaderTaskId = item.HeaderSent ? stated.TaskId : null;
        if (stated.HeaderSent && !item.HeaderSent && item.TextTaskId is int text) item.ProjectId = owners[text];
    }

    private static void CompleteEvent(FleetSlotEvent own, FleetWorkPreview row, IReadOnlyDictionary<int, int> owners)
    {
        var known = (own.HeaderSent, own.HeaderTaskId, own.TextTaskId, own.LaneName, own.ProjectId);
        State(own, row.SummaryText, row.TerminalTail, row.DiffSummary, owners);
        // Keep earlier evidence about cards that have since been deleted.
        if (known.HeaderSent) (own.HeaderSent, own.HeaderTaskId) = (true, known.HeaderTaskId);
        (own.TextTaskId, own.LaneName, own.ProjectId) = (known.TextTaskId ?? own.TextTaskId, known.LaneName ?? own.LaneName, known.ProjectId ?? own.ProjectId);
    }

    /// <summary>The evidence of a preview that is about to be written.</summary>
    public static async Task<FleetSlotEvent> SampleAsync(
        AppDbContext db, FleetSlotEvent item, string? summary, string? terminal, string? diff, CancellationToken ct)
    {
        State(item, summary, terminal, diff, (await OwnersOf(db, [item.TaskId], summary, terminal, diff).ToListAsync(ct)).ToDictionary(c => c.Id, c => c.ProjectId));
        return item;
    }

    private static IQueryable<CardOwner> OwnersOf(AppDbContext db, IEnumerable<int?> cards, params string?[] texts)
    {
        var named = texts.SelectMany(FleetBoardComposer.CardNumbers).Concat(cards.OfType<int>()).Distinct().ToArray();
        return db.Tasks.AsNoTracking().Where(t => named.Contains(t.Id)).Select(t => new CardOwner(t.Id, t.Feature.ProjectId));
    }

    /// <summary>The cards named in these texts that exist.</summary>
    internal static IQueryable<int> ExistingCards(AppDbContext db, params string?[] texts)
    {
        var named = texts.SelectMany(FleetBoardComposer.CardNumbers).Distinct().ToArray();
        return db.Tasks.AsNoTracking().Where(t => named.Contains(t.Id)).Select(t => t.Id);
    }

    private static bool IsPreview(FleetSlotEvent item, string laneId) =>
        item.Kind == FleetSlotEventKinds.Preview && StationLogic.Same(item.LaneId, laneId);

    /// <summary>
    /// True for the event of the output that the row holds. A row from an older version does not name it. Then the arrival
    /// tells it from another write of the same capture time.
    /// </summary>
    private static bool IsOf(FleetSlotEvent item, FleetWorkPreview row) => IsPreview(item, row.LaneId) && (row.EventId is int id ? item.Id == id
        : item.At == row.CapturedAt && item.ReportedAt == (row.ReportedAt ?? row.CapturedAt) && item.ReceivedAt == row.UpdatedAt);

    private static IEnumerable<FleetSlotEvent> FromRow(FleetWorkPreview row, IReadOnlyDictionary<int, int> owners)
    {
        FleetSlotEvent Event(DateTime at) => new()
        {
            Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId, At = at, ReportedAt = at, ReceivedAt = row.UpdatedAt
        };
        DateTime Known(DateTime at) => at <= row.UpdatedAt ? at : row.UpdatedAt;
        var shown = Event(row.CapturedAt);
        shown.ReportedAt = row.ReportedAt ?? row.CapturedAt;
        // What the row says its card was decides whether its first line is about this work.
        if (row.TaskIdSent && (row.TaskId is not null || row.TaskIdCleared)) (shown.TaskIdSent, shown.TaskId) = (true, row.TaskId);
        State(shown, row.SummaryText, row.TerminalTail, row.DiffSummary, owners);
        shown.LaneName ??= row.LaneName;
        if (StationLogic.Same(shown.LaneName, row.LaneName)) shown.NamedSince = row.LaneNameSince;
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

    /// <summary>A stored preview, for telling which lane a heartbeat is about.</summary>
    /// <param name="Engine">The engine that the lane gives in its first line, else the one that its slot id stands for.</param>
    private sealed record Lane(string LaneId, string? LaneName, DateTime CapturedAt, FleetSlotArrival? Arrival, string? Engine, string? Branch)
    {
        public bool Is(string name) => StationLogic.Same(LaneId, name) || StationLogic.Same(LaneName, name);
    }

    /// <summary>
    /// Keeps what a heartbeat said about its lane, since the PC's next heartbeat replaces it. One with a card but no lane name is
    /// about the only lane that can be running. One without a card from a PC that runs nothing of an engine says that the lane
    /// stopped, or every lane of the engines counted at zero when it names none. The caller saves.
    /// </summary>
    /// <param name="laneId">The slot that the sender gave as such.</param>
    /// <param name="branch">What it gave as its worktree branch, which can be a lane name or a Git branch.</param>
    /// <param name="claude">The counted processes, or null when they were not counted. That is not the same as none.</param>
    public static async Task RememberHeartbeatAsync(
        AppDbContext db, string machineId, string? laneId, string? branch, int? cardId, string? engineStatus, int? claude, int? codex, DateTime now, CancellationToken ct)
    {
        var card = await CardOfAsync(db, cardId, engineStatus, ct);
        // A card id that does not exist says nothing about the lane.
        var idle = card is null && cardId is null && (claude == 0 || codex == 0);
        if (card is null && !idle) return;
        var since = now - FleetLaneReportSet.KeepFor;
        var rows = await db.FleetWorkPreviews.AsNoTracking().Where(p => EF.Functions.Collate(p.MachineId, "NOCASE") == machineId)
            .Select(FleetWorkPreviewStore.WithoutImage).ToListAsync(ct);
        var owners = (await OwnersOf(db, rows.Select(p => p.Row.TaskId)).ToListAsync(ct)).ToDictionary(c => c.Id, c => c.ProjectId);
        var lanes = rows.Select(p =>
        {
            // The first line is read as everywhere else, so one about other work gives no engine or branch.
            var report = FleetLaneReportSet.Parse(FleetLaneReportSet.Accepted(FleetWorkPreviewStore.ToView(p.Row, p.HasImage), id => owners.TryGetValue(id, out var owner) ? owner : null));
            return new Lane(p.Row.LaneId, p.Row.LaneName, p.Row.CapturedAt, p.Row.EventId is int id ? new(p.Row.UpdatedAt, id) : null,
                report?.Engine ?? FleetBoardComposer.ProcessEngine(p.Row.LaneId), report?.Branch);
        }).ToArray();
        void Add(string lane, string? slot, int? task) => db.FleetSlotEvents.Add(new()
        {
            Kind = FleetSlotEventKinds.Heartbeat, MachineId = machineId, LaneId = lane, SlotId = slot, TaskId = task, At = now, ReportedAt = now, ReceivedAt = now
        });
        // A Git branch names no lane, unless a lane is called like that.
        var laneName = laneId ?? (branch is not null && (lanes.Any(l => l.Is(branch))
            || !FleetLaneReportSet.IsBranchName(branch, lanes.Where(l => l.CapturedAt >= since).Select(l => l.Branch))) ? branch : null);
        var said = await db.FleetSlotEvents.AsNoTracking().Where(v => v.Kind != FleetSlotEventKinds.Preview && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId)
            .OrderBy(v => v.At).ThenBy(v => v.ReceivedAt).ThenBy(v => v.Id).ToListAsync(ct);
        var leases = await db.FleetTaskLeases.AsNoTracking().Where(l => EF.Functions.Collate(l.MachineId, "NOCASE") == machineId)
            .Select(l => new { l.LaneId, l.AcquiredAt }).ToListAsync(ct);
        string ResolveName(string name) => lanes.Any(l => StationLogic.Same(l.LaneId, name)) ? name
            : lanes.Where(l => StationLogic.Same(l.LaneName, name)).ToArray() is [var only] ? only.LaneId : name;
        string Address(FleetSlotEvent item) => item.SlotId ?? ResolveName(item.LaneId);
        var latest = said.GroupBy(Address, Same).ToDictionary(g => g.Key, g => g.Last(), Same);
        string? positive = null;
        string? workingEngine = null;
        if (card is not null)
        {
            var slot = laneId ?? (laneName is null ? OnlyLane() : null);
            Add(laneName ?? branch ?? "", slot, card);
            positive = slot ?? (laneName is null ? null : ResolveName(laneName));
            if (claude != 0 && codex != 0) return;
            workingEngine = lanes.FirstOrDefault(l => StationLogic.Same(l.LaneId, positive))?.Engine
                ?? (positive is null ? null : FleetBoardComposer.ProcessEngine(positive))
                ?? (claude > 0 && codex == 0 ? "Claude" : codex > 0 && claude == 0 ? "Codex" : null);
            // Some reporters send a working card with two zeros. Without an identified working engine
            // those counts cannot distinguish its active siblings from workers that actually stopped.
            if (workingEngine is null) return;
        }
        var addressed = laneId ?? (laneName is null ? null : ResolveName(laneName));
        // A named idle message can close just its named slot. A measured running engine plus a zero
        // for the other engine is PC-wide, including when the working lane omits its card.
        var stopping = card is null && addressed is not null && !(claude > 0 || codex > 0) ? [addressed]
            : latest.Where(l => l.Value.Kind == FleetSlotEventKinds.Heartbeat && l.Value.TaskId is not null && l.Key.Length > 0).Select(l => l.Key)
                .Concat(lanes.Where(l => l.CapturedAt >= since && l.Engine is not null).Select(l => l.LaneId))
                .Append(addressed).OfType<string>().Distinct(Same).ToArray();
        foreach (var lane in stopping)
        {
            if (StationLogic.Same(lane, positive)) continue;
            var row = lanes.FirstOrDefault(l => StationLogic.Same(l.LaneId, lane));
            var engine = row?.Engine ?? FleetBoardComposer.ProcessEngine(lane);
            if (card is not null && (engine is null || StationLogic.Same(engine, workingEngine))) continue;
            var ended = engine switch
            {
                "Claude" => claude == 0, "Codex" => codex == 0, null => claude == 0 && codex == 0,
                _ => false
            };
            if (!ended) continue;
            if (!IsStopped(lane, row)) Add(lane, lane, null);
        }

        bool IsStopped(string slot, Lane? row)
        {
            if (latest.GetValueOrDefault(slot) is not { Kind: FleetSlotEventKinds.Heartbeat, TaskId: null } stop) return false;
            return !(row is not null && FleetSlotArrival.IsAfter(row.CapturedAt, row.Arrival, stop.At, new(stop.ReceivedAt, stop.Id)))
                && !leases.Any(l => l.AcquiredAt > stop.At && StationLogic.Same(l.LaneId, slot));
        }

        string? OnlyLane()
        {
            if ((claude ?? 0) + (codex ?? 0) != 1) return null;
            var counted = claude == 1 ? "Claude" : "Codex";
            return lanes.Where(l => now - l.CapturedAt <= FleetBoardComposer.QuietAfter && (l.Engine is null || StationLogic.Same(l.Engine, counted))
                && !IsStopped(l.LaneId, l)).ToArray() is [var only] ? only.LaneId : null;
        }
    }

    /// <summary>
    /// Drops old evidence of a machine whose lanes send no previews, which otherwise do that. Only a replay tells what is
    /// still needed, so it waits until there is something to gain.
    /// </summary>
    public static async Task PruneHeartbeatsAsync(AppDbContext db, string machineId, DateTime now, CancellationToken ct)
    {
        var cutoff = now - KeepEvidence;
        var old = db.FleetSlotEvents.Where(v => EF.Functions.Collate(v.MachineId, "NOCASE") == machineId && v.At < cutoff);
        if (await old.CountAsync(ct) <= 8 + 4 * await old.Select(v => v.LaneId).Distinct().CountAsync(ct)) return;
        (await LoadAsync(db, machineId, null, now, ct)).Settle();
        await db.SaveChangesAsync(ct);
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
    /// <param name="claimedAt">The time of the claim that was taken back. The card's earlier claim, and one renewed since, are still true.</param>
    public static async Task ForgetClaimAsync(
        AppDbContext db, string machineId, string laneId, int taskId, int after, DateTime claimedAt, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.FleetSlotEvents.Where(v => v.Kind == FleetSlotEventKinds.Claim && v.TaskId == taskId && v.Id > after && v.At == claimedAt
            && EF.Functions.Collate(v.MachineId, "NOCASE") == machineId && EF.Functions.Collate(v.LaneId, "NOCASE") == laneId).ExecuteDeleteAsync(ct);
        (await LoadAsync(db, machineId, null, now, ct)).Settle();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Settles every stored output again from its evidence, as the next write on its machine would. A version that read the
    /// evidence differently can have left another card on one, and a quiet machine has no next write.
    /// <para>
    /// Older databases also compared slot ids by case, so one slot could have several rows. The one that a live write would
    /// have kept is the slot's output. What every row said about the slot becomes evidence before the others go. The caller
    /// has the transaction.
    /// </para>
    /// </summary>
    public static void SettleStored(AppDbContext db, DateTime now)
    {
        // Images are left out, since they can be large and do not change.
        var rows = db.FleetWorkPreviews.AsNoTracking().Select(p => new FleetWorkPreview
        {
            Id = p.Id, MachineId = p.MachineId, LaneId = p.LaneId, TaskId = p.TaskId, TaskIdSent = p.TaskIdSent, TaskIdAt = p.TaskIdAt,
            TaskIdCleared = p.TaskIdCleared, HolderTaskId = p.HolderTaskId, HolderAt = p.HolderAt, HolderInferred = p.HolderInferred,
            StatedTaskId = p.StatedTaskId, StatedAt = p.StatedAt, StatedSince = p.StatedSince, CardSince = p.CardSince, RunProjectId = p.RunProjectId, RunKey = p.RunKey,
            LaneName = p.LaneName, LaneNameSince = p.LaneNameSince, ReportedAt = p.ReportedAt, Kind = p.Kind, SummaryText = p.SummaryText,
            StatedProjectId = p.StatedProjectId, StatedRunKey = p.StatedRunKey, EventId = p.EventId,
            TerminalTail = p.TerminalTail, DiffSummary = p.DiffSummary, CapturedAt = p.CapturedAt, UpdatedAt = p.UpdatedAt
        }).ToArray();
        // What is stored was true when it arrived, so a hub clock that was set back does not make it the future.
        if (rows.Length > 0 && rows.Max(r => r.UpdatedAt) is var newest && newest > now) now = newest;
        foreach (var machine in rows.GroupBy(r => r.MachineId, StringComparer.OrdinalIgnoreCase))
        {
            var slots = machine.GroupBy(r => r.LaneId, StringComparer.OrdinalIgnoreCase).ToArray();
            var from = new Sources(db, machine.Key, now);
            from.Events = [.. from.EventQuery];
            var merged = new List<(FleetWorkPreview Keep, FleetWorkPreview[] Spellings, FleetSlotAssociation[] Old)>();
            foreach (var slot in slots)
            {
                if (slot.Count() == 1)
                {
                    from.Rows.Add(slot.First());
                    merged.Add((slot.First(), [slot.First()], [FleetSlotAssociation.Of(slot.First())]));
                    continue;
                }
                // Each row is written again in the order of arrival, so clocks that ran ahead count as they do for a live write.
                var added = new List<FleetSlotEvent>();
                var old = slot.Select(FleetSlotAssociation.Of).ToArray();
                FleetWorkPreview? keep = null;
                foreach (var row in slot.OrderBy(r => r.UpdatedAt).ThenBy(r => r.Id))
                {
                    row.ReportedAt ??= row.CapturedAt;
                    var known = from.Events.Where(v => IsOf(v, row)).MaxBy(v => v.Id);
                    var sample = new FleetSlotEvent
                    {
                        Kind = FleetSlotEventKinds.Preview, MachineId = row.MachineId, LaneId = row.LaneId,
                        ReportedAt = row.ReportedAt.Value, ReceivedAt = row.UpdatedAt
                    };
                    // Only what had arrived by then was known to the write.
                    sample.At = known?.At ?? Effective(sample, row.UpdatedAt, from.Events.Where(v => v.ReceivedAt <= row.UpdatedAt).Concat(added));
                    row.CapturedAt = sample.At;
                    var owners = OwnersOf(db, [row.TaskId, known?.TaskId], row.SummaryText, row.TerminalTail, row.DiffSummary)
                        .ToDictionary(c => c.Id, c => c.ProjectId);
                    if (known is null) added.AddRange(FromRow(row, owners));
                    else CompleteEvent(known, row, owners);
                    if (keep is null || !IsOlder(sample, keep)) keep = row;
                }
                from.Rows.Add(keep!);
                from.Events.AddRange(added);
                merged.Add((keep!, [.. slot], old));
            }
            from.ReadRows([.. from.UnreadCardQuery]);
            from.Leases = [.. from.LeaseQuery];
            from.Beats = [.. from.BeatQuery];
            from.ReadClaims(FleetWorkPreviewStore.SlotAssignments(db, now), from.HasTwin(FleetAssignmentStore.RegisteredMachines(db)) || from.TwinQuery.Any());
            // A claim can be gone from its card before the next preview, and it decides these outputs, so it stays like the rest.
            db.FleetSlotEvents.AddRange(from.Events.Where(v => v.Id == 0));
            db.SaveChanges();
            var stored = merged.ToDictionary(m => m.Keep, m => Settled(m.Keep));
            from.LinkRows();
            from.Ended = [.. from.EndedQuery];
            var ledger = from.Ledger([.. from.OwnerQuery]);

            foreach (var (keep, spellings, old) in merged)
            {
                ledger.Settle(keep);
                var gone = spellings.Where(r => r.Id != keep.Id).Select(r => r.Id).ToArray();
                if (gone.Length == 0 && stored[keep].Equals(Settled(keep))) continue;
                db.FleetWorkPreviews.Where(p => gone.Contains(p.Id)).ExecuteDelete();
                db.FleetWorkPreviews.Where(p => p.Id == keep.Id).ExecuteUpdate(s => s
                    .SetProperty(p => p.TaskId, keep.TaskId).SetProperty(p => p.TaskIdSent, keep.TaskIdSent).SetProperty(p => p.TaskIdAt, keep.TaskIdAt)
                    .SetProperty(p => p.TaskIdCleared, keep.TaskIdCleared).SetProperty(p => p.HolderTaskId, keep.HolderTaskId)
                    .SetProperty(p => p.HolderAt, keep.HolderAt).SetProperty(p => p.HolderInferred, keep.HolderInferred)
                    .SetProperty(p => p.StatedTaskId, keep.StatedTaskId).SetProperty(p => p.StatedAt, keep.StatedAt).SetProperty(p => p.StatedSince, keep.StatedSince)
                    .SetProperty(p => p.StatedProjectId, keep.StatedProjectId).SetProperty(p => p.StatedRunKey, keep.StatedRunKey).SetProperty(p => p.EventId, keep.EventId)
                    .SetProperty(p => p.RunProjectId, keep.RunProjectId).SetProperty(p => p.RunKey, keep.RunKey)
                    .SetProperty(p => p.CapturedAt, keep.CapturedAt).SetProperty(p => p.ReportedAt, keep.ReportedAt)
                    .SetProperty(p => p.CardSince, keep.CardSince).SetProperty(p => p.LaneName, keep.LaneName).SetProperty(p => p.LaneNameSince, keep.LaneNameSince));
                if (gone.Length > 0)
                    db.ActivityEvents.AddRange(FleetSlotAssociation.Changed(keep, old, ledger.cardProjects, "fleet-startup", "FleetSlotSpellingsMerged",
                        $"{spellings.Length} spellings of {keep.MachineId}/{keep.LaneId} became one slot with {FleetSlotAssociation.Of(keep).Named}", now));
                else if (old[0].Owner != FleetSlotAssociation.Of(keep).Owner)
                    db.ActivityEvents.AddRange(FleetSlotAssociation.Changed(keep, old, ledger.cardProjects, "fleet-startup", "FleetSlotCardChanged",
                        $"Output of {keep.MachineId}/{keep.LaneId} moved from {old[0].Named} to {FleetSlotAssociation.Of(keep).Named}", now));
            }
        }
        db.SaveChanges();
        db.ChangeTracker.Clear();

        static object Settled(FleetWorkPreview row) => (
            (row.TaskId, row.TaskIdSent, row.TaskIdAt, row.TaskIdCleared, row.HolderTaskId, row.HolderAt, row.HolderInferred),
            (row.StatedTaskId, row.StatedAt, row.StatedSince, row.StatedProjectId, row.StatedRunKey),
            (row.RunProjectId, row.RunKey, row.CardSince, row.LaneName, row.LaneNameSince, row.EventId));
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

    /// <summary>What is shown by a reader that knows of a machine of the same name, which the inferred claim may mean.</summary>
    private (int? Card, bool Cleared) Fallback => HolderInferred ? (StatedTaskId, StatedTaskId is null && StatedAt is not null) : (Card, Cleared);

    [JsonIgnore]
    public string Named => NameOf(Card, Cleared)
        + (Fallback != (Card, Cleared) ? $", or {NameOf(Fallback.Card, Fallback.Cleared)} if its claim means another machine" : "");

    /// <summary>Everything that decides whose output a reader shows.</summary>
    [JsonIgnore]
    public ((int? Card, bool Cleared) Shown, (int? Card, bool Cleared) Fallback) Owner => ((Card, Cleared), Fallback);

    private static string NameOf(int? card, bool cleared) => card is int id ? $"card #{id}" : cleared ? "no card" : "an unknown card";

    public static FleetSlotAssociation Of(FleetWorkPreview row) => new(row.Id, row.MachineId, row.LaneId, row.TaskId, row.TaskIdAt,
        row.TaskId is null && row.TaskIdCleared, row.HolderTaskId, row.HolderAt, row.CapturedAt, row.HolderInferred, row.StatedTaskId, row.StatedAt);

    /// <summary>
    /// One record for each card that a reader could see and now sees another one for, so the history of either card and of
    /// its project finds it. Several old rows that became one get a single record.
    /// </summary>
    public static IEnumerable<ActivityEvent> Changed(
        FleetWorkPreview row, IReadOnlyList<FleetSlotAssociation> old, IReadOnlyDictionary<int, int> cardProjects,
        string actor, string eventType, string message, DateTime now)
    {
        var current = Of(row);
        (int? Old, int? New)[] changes = old is [var only]
            ? [.. new[] { (Old: only.Owner.Shown, New: current.Owner.Shown), (Old: only.Owner.Fallback, New: current.Owner.Fallback) }
                .Where(c => c.Old != c.New).Select(c => (c.Old.Card, c.New.Card)).Distinct()]
            : [(old.SelectMany(o => new[] { o.Card, o.StatedTaskId }).FirstOrDefault(card => card is not null && card != current.Card), current.Card)];
        return changes.SelectMany(change => ProjectOf(change.Old) is int from && ProjectOf(change.New) is int to && from != to
            // Each project's history has its own card's side.
            ? new[] { Record(to, change.New, null), Record(from, change.Old, null) }
            : [Record(ProjectOf(change.New) ?? ProjectOf(change.Old) ?? 0, change.New ?? change.Old, change.New is null ? null : change.Old)]);

        int? ProjectOf(int? card) => card is int known && cardProjects.TryGetValue(known, out var owner) ? owner : null;

        ActivityEvent Record(int project, int? card, int? related)
        {
            return new()
            {
                ProjectId = project, EntityType = nameof(FleetWorkPreview), EntityId = row.Id, EntityKey = row.Id.ToString(CultureInfo.InvariantCulture),
                TaskId = card, RelatedTaskId = related, Actor = actor, EventType = eventType,
                BeforeJson = old.Count == 1 ? JsonSerializer.Serialize(old[0], Json) : JsonSerializer.Serialize(old, Json),
                AfterJson = JsonSerializer.Serialize(current, Json), Message = message, CreatedAt = now
            };
        }
    }
}
