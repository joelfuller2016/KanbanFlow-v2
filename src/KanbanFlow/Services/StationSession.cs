namespace KanbanFlow.Services;

// A single interactive project view owns its snapshot. Other viewers pick up
// committed changes on their next refresh. No store is needed for static HTML.
public sealed class StationSession(StationStore? store, Func<Task> changed, CancellationToken lifetime = default, int projectId = 51)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private StationPlan? snapshot;
    public StationPlan Plan => Available ? snapshot! : StationPlan.Empty;
    public bool Available => snapshot != null && !lifetime.IsCancellationRequested;

    public Task SaveAsync(StationConfig config) => WriteAsync(s => s.SaveAsync(config, projectId));
    public Task PlaceAsync(int ticketId, string? key, string? expectedKey) =>
        PlaceAsync(ticketId, key, expectedKey, Plan.Revision(ticketId));
    public Task PlaceAsync(int ticketId, string? key, string? expectedKey, long expectedRevision) =>
        WriteAsync(s => s.PlaceAsync(ticketId, key, expectedKey, expectedRevision, projectId));

    public async Task RefreshAsync()
    {
        if (store == null || lifetime.IsCancellationRequested) return;
        await gate.WaitAsync(lifetime);
        try
        {
            if (!lifetime.IsCancellationRequested) snapshot = await store.ReadAsync(projectId);
        }
        catch (Exception)
        {
            // Never offer stale reservations as available capacity. The next
            // periodic read can recover without interrupting Fleet polling.
            snapshot = null;
        }
        finally { gate.Release(); }
    }

    private async Task WriteAsync(Func<StationStore, Task<StationPlan>> write)
    {
        await gate.WaitAsync();
        try
        {
            if (store == null || !Available)
                throw new InvalidOperationException("Machine planning is unavailable. Reopen the map and try again.");
            snapshot = await write(store);
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            snapshot = null;
            throw new InvalidOperationException("Could not save the machine plan. Refresh before trying again.", ex);
        }
        finally { gate.Release(); }
        if (!lifetime.IsCancellationRequested) await changed();
    }
}
