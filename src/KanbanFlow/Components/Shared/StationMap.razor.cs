using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using static KanbanFlow.Services.StationLogic;

namespace KanbanFlow.Components.Shared;

public partial class StationMap : IDisposable
{
    [Parameter] public int ProjectId { get; set; }
    [Parameter] public IReadOnlyList<TaskItem> Tasks { get; set; } = [];
    [Parameter] public EventCallback<int> OnOpenTask { get; set; }
    [Parameter] public EventCallback<string> OnTrace { get; set; }
    [CascadingParameter] public TeamMapState? Team { get; set; }
    [CascadingParameter] public StationSession? Session { get; set; }

    private TeamSnapshot? Feed => Team?.Snapshot.ProjectId == 51 ? Team.Snapshot : null;
    private IReadOnlyList<TeamMachine> Nodes => Feed?.Machines ?? [];
    private StationPlan Plan => Session?.Plan ?? StationPlan.Empty;
    private StationConfig Config(TeamMachine m) => Plan.Configs.GetValueOrDefault(m.Key) ?? new(m.Key);
    private TeamTicketInfo? Turn(int id) => Feed?.Tickets.GetValueOrDefault(id);
    private string? Parent(int id) => ObservedKey(Turn(id)?.Pc, Nodes, Plan);
    private string? Reservation(int id) => Plan.Placements.GetValueOrDefault(id);
    private int Reserved(TeamMachine m) => Plan.Placements.Values.Count(k => Same(m.Key, k));
    private int Busy(TeamMachine m) => Tasks.Count(t => Turn(t.Id) is { Recent: true, State: "running" or "working" } && Same(Parent(t.Id), m.Key));
    private static string Size(double? gb) => gb is null ? "—" : $"{gb:0.#} GB";
    private static string When(DateTimeOffset? at) => at?.UtcDateTime.ToString("HH:mm:ss 'UTC'") ?? "No sample";
    private static string Display(string? key) => key is { Length: > 3 } ? key[3..] : "Unplaced";
    private static bool LaneBusy(FleetLane lane) => lane.State is "working" or "finishing";
    private static string Health(TeamMachine m) => m.IsVm ? m.Power ?? "Unknown" :
        m.Reachable switch { true => "Online", false => "Offline", _ => "Unknown" };
    private static string Light(TeamMachine m) => Ready(m) ? "green" : Down(m) ? "red" : "yellow";
    private readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource lifetime = new();
    private string type = "All";
    private bool Frozen => Session?.Available != true || writing || pending != null;
    private string? selected, message;
    private string alias = "";
    private bool manual, writing, failed;
    // HTML select values are strings. A boolean binder expects checkbox events.
    private string SlotMode
    {
        get => manual ? "manual" : "estimate";
        set => manual = value == "manual";
    }
    private int? limit;
    private int editedVersion, ticket;
    private string? ticketFrom;
    private long ticketRevision;
    private sealed record Check(StationConfig Original, DateTimeOffset Started, DateTimeOffset? Mark, DateTimeOffset? Sample);
    private Check? pending;

    private void Fold(string key)
    {
        if (!collapsed.Remove(key)) collapsed.Add(key);
    }

    private void Inspect(TeamMachine? m)
    {
        if (pending != null || writing) return;
        selected = m?.Key;
        ticket = 0;
        ticketFrom = message = null;
        if (m == null) return;
        var saved = Config(m);
        alias = saved.Alias ?? "";
        manual = saved.ManualSlots.HasValue;
        limit = saved.ManualSlots ?? saved.Recommendation ?? Estimate(m, Busy(m));
        editedVersion = saved.Version;
    }

    private void SelectTicket(ChangeEventArgs e)
    {
        int.TryParse(e.Value?.ToString(), out ticket);
        ticketFrom = Reservation(ticket);
        ticketRevision = Plan.Revision(ticket);
        message = null;
    }

    private void Notice(string text, bool error = false) { failed = error; message = text; }

    private async Task Commit(Func<StationSession,Task> action, string success)
    {
        if (writing || Session?.Available != true) return;
        writing = true;
        try { await action(Session); Notice(success); }
        catch (InvalidOperationException ex) { Notice(ex.Message, true); }
        catch (OperationCanceledException) { Notice("The view changed. Reopen this machine.", true); }
        finally { writing = false; }
    }

    private async Task Save(TeamMachine m)
    {
        if (Frozen) return;
        if (manual && (limit is null or < 0 or > 32)) { Notice("Enter a limit from 0 to 32.", true); return; }
        var host = alias.Trim();
        if (host.Length != 0 && Nodes.Any(other => !other.IsVm && !Same(other.Key, m.Key) && Same(other.Name, host)))
        { Notice("Another PC already has that name.", true); return; }
        var measured = Estimate(m, Busy(m));
        if (!manual && measured == null) { Notice("No current estimate. Run diagnostics or set a manual limit.", true); return; }
        var previous = Config(m);
        var cfg = new StationConfig(m.Key, manual ? limit : null, measured ?? previous.Recommendation,
            measured != null ? m.SampleAt : previous.CheckedAt, host.Length == 0 ? null : host, editedVersion);
        await Commit(s => s.SaveAsync(cfg), $"Saved {cfg.Limit} planning slots for {m.Name}.");
        if (!failed) editedVersion = Config(m).Version;
    }

    private async Task Place(TeamMachine m, int id, bool remove)
    {
        if (Frozen || id <= 0 || !Tasks.Any(t => t.Id == id && t.Status != WorkStatus.Done)) return;
        var expected = remove ? m.Key : ticketFrom;
        var revision = remove ? Plan.Revision(id) : ticketRevision;
        await Commit(s => s.PlaceAsync(id, remove ? null : m.Key, expected, revision),
            remove ? $"Released #{id}." : $"Reserved a slot for #{id}. Awaiting GSD execution.");
        if (!failed) { ticket = 0; ticketFrom = null; collapsed.Remove(m.Key); }
    }

    private async Task Diagnose(TeamMachine m)
    {
        if (Frozen || Feed == null) return;
        if (Config(m).Version != editedVersion) { Notice("Settings changed. Reopen the machine.", true); return; }
        var request = new Check(Config(m), DateTimeOffset.UtcNow, Feed.ManualCheckAt, m.SampleAt);
        writing = true;
        Notice("Requesting a new Fleet sample…");
        int status;
        try { status = await TeamMapFeed.RequestCheckAsync(lifetime.Token); }
        catch (OperationCanceledException) { return; }
        finally { writing = false; }
        if (lifetime.IsCancellationRequested) return;
        if (status != 202)
        {
            pending = null;
            Notice(status == 429 ? "Fleet is already checking. Retry in 15 seconds." : "Fleet could not start the check.", true);
        }
        else
        {
            pending = request;
            Notice("Checking Fleet. Waiting for a newer sample…");
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (pending is not { } job || ProjectId != 51) return;
        if (DateTimeOffset.UtcNow - job.Started > TimeSpan.FromSeconds(150))
        {
            pending = null;
            Notice("No confirmed refresh in 150 seconds. Settings unchanged.", true);
            return;
        }
        var m = Nodes.FirstOrDefault(n => Same(job.Original.Key, n.Key));
        if (m == null || !NewMeasurement(job.Started, job.Mark, job.Sample, Feed?.ManualCheckAt, m.SampleAt)) return;
        pending = null;
        var measured = Estimate(m, Busy(m));
        if (measured == null)
        {
            Notice($"{m.Name} · {Health(m)}. No verified free resources. Limit unchanged.", true);
            return;
        }
        var updated = job.Original with { Recommendation = measured, CheckedAt = m.SampleAt };
        if (Session?.Available != true) { Notice("Configuration store unavailable.", true); return; }
        await Commit(s => s.SaveAsync(updated), $"Verified at {When(m.SampleAt)}. Estimate saved · {measured} slots." +
            (updated.ManualSlots.HasValue ? " Manual limit preserved." : ""));
        if (!failed) { editedVersion = Config(m).Version; if (!manual) limit = measured; }
    }

    public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
}
