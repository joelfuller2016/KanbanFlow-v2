namespace KanbanFlow.Services;

// Share one refresh across map viewers without retaining a circuit's scoped inbox.
public sealed class FleetStuckCache(TimeProvider clock)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IReadOnlyDictionary<int, NeedsYouItem>? cards;
    private DateTimeOffset expires;

    public async Task<IReadOnlyDictionary<int, NeedsYouItem>> GetAsync(NeedsYouService inbox, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (cards != null && clock.GetUtcNow() < expires) return cards;

            cards = (await inbox.GetAsync(ct)).Items.Where(i => i.ReasonKind == NeedsYouService.Stuck)
                .ToDictionary(i => i.TaskId);
            expires = clock.GetUtcNow().AddSeconds(5);
            return cards;
        }
        finally
        {
            gate.Release();
        }
    }
}
