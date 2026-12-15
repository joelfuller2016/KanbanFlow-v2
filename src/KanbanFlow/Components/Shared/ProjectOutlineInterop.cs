using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace KanbanFlow.Components.Shared;

internal sealed class ProjectOutlineInterop(IJSRuntime js) : IAsyncDisposable
{
    private const string ModulePath = "./Components/Shared/ProjectOutline.razor.js";
    private const string RevealMethod = "revealSelection";
    private const string BindBoardLinkMethod = "bindBoardLink";
    private const string UnbindBoardLinkMethod = "unbindBoardLink";
    private Task<IJSObjectReference>? moduleTask;
    private ElementReference? boundItems;
    private bool disposed;

    public async ValueTask BindBoardLinkAsync(ElementReference items, CancellationToken ct = default)
    {
        if (disposed) return;
        moduleTask ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
        var module = await moduleTask.WaitAsync(ct);
        if (!disposed)
        {
            boundItems = items;
            await module.InvokeVoidAsync(BindBoardLinkMethod, ct, items);
        }
    }

    public async ValueTask RevealAsync(ElementReference items, int request, bool focus, CancellationToken ct = default)
    {
        if (disposed) return;
        moduleTask ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
        var module = await moduleTask.WaitAsync(ct);
        if (!disposed) await module.InvokeVoidAsync(RevealMethod, ct, items, request, focus);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        var pendingModuleTask = moduleTask;
        if (pendingModuleTask is null) return;

        // During page unload or enhanced navigation, awaiting an unresolved module import or
        // unawaited JS unbind can stall CircuitHost.DisposeAsync() and pin /_blazor/disconnect beacons.
        if (!pendingModuleTask.IsCompleted)
        {
            _ = pendingModuleTask.ContinueWith(
                static async t =>
                {
                    if (!t.IsCompletedSuccessfully) return;
                    try { await t.Result.DisposeAsync(); }
                    catch { }
                },
                TaskScheduler.Default);
            return;
        }

        if (!pendingModuleTask.IsCompletedSuccessfully) return;

        using var disposeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var module = pendingModuleTask.Result;
        if (boundItems is { } items)
        {
            try { await module.InvokeVoidAsync(UnbindBoardLinkMethod, disposeCts.Token, items); }
            catch (OperationCanceledException) { }
            catch (JSDisconnectedException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        try { await module.DisposeAsync().AsTask().WaitAsync(disposeCts.Token); }
        catch (OperationCanceledException) { }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }
}
