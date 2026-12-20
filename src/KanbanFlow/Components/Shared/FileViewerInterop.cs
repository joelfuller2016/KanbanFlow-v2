using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace KanbanFlow.Components.Shared;

/// <summary>
/// Calls <c>FileViewer.razor.js</c>, which renders a file into an element Blazor does not manage.
/// Only small options cross the interop boundary; the module fetches the file bytes itself.
/// </summary>
internal sealed class FileViewerInterop(IJSRuntime js) : IAsyncDisposable
{
    private const string ModulePath = "./Components/Shared/FileViewer.razor.js";
    private Task<IJSObjectReference>? moduleTask;
    private bool disposed;

    public async ValueTask RenderAsync(ElementReference host, object options, CancellationToken ct = default)
    {
        if (disposed) return;
        moduleTask ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
        var module = await moduleTask.WaitAsync(ct);
        if (!disposed) await module.InvokeVoidAsync("render", ct, host, options);
    }

    public async ValueTask ClearAsync(ElementReference host)
    {
        if (disposed || moduleTask is not { IsCompletedSuccessfully: true }) return;
        try { await moduleTask.Result.InvokeVoidAsync("dispose", host); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        var pending = moduleTask;
        if (pending is null) return;

        // An unresolved import during page unload must not stall circuit disposal (see ProjectOutlineInterop).
        if (!pending.IsCompleted)
        {
            _ = pending.ContinueWith(
                static async t =>
                {
                    if (!t.IsCompletedSuccessfully) return;
                    try { await t.Result.DisposeAsync(); }
                    catch { }
                },
                TaskScheduler.Default);
            return;
        }

        if (!pending.IsCompletedSuccessfully) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        try { await pending.Result.DisposeAsync().AsTask().WaitAsync(cts.Token); }
        catch (OperationCanceledException) { }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }
}
