using KanbanFlow.Services.IdeaWorkspaces;
using KanbanFlow.Components.Workspaces;
using Microsoft.AspNetCore.WebUtilities;

namespace KanbanFlow.Components.Pages;

public partial class IdeaGallery : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    private IdeaWorkspacePage<IdeaWorkspaceSummary>? page;
    private readonly List<IdeaWorkspaceSummary> items = [];
    private string? query, kind, status, error;
    private bool showCreate, busy, interactiveReady;
    private string? activeQuery, activeKind, activeStatus;

    protected override Task OnInitializedAsync() => Reload();

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            interactiveReady = true;
            ApplyStartQuery();
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    private void ApplyStartQuery()
    {
        if (string.Equals(Start, "idea", StringComparison.OrdinalIgnoreCase))
        {
            showCreate = true;
            return;
        }

        var query = Navigation.ToAbsoluteUri(Navigation.Uri).Query;
        if (QueryHelpers.ParseQuery(query).TryGetValue("start", out var start)
            && string.Equals(start.ToString(), "idea", StringComparison.OrdinalIgnoreCase))
            showCreate = true;
    }

    private async Task Reload()
    {
        if (busy) return;
        busy = true;
        error = null;
        try
        {
            var requestedQuery = string.IsNullOrWhiteSpace(query) ? null : query;
            var requestedKind = string.IsNullOrEmpty(kind) ? null : kind;
            var requestedStatus = string.IsNullOrEmpty(status) ? null : status;
            var loaded = await Workspaces.ListAsync(requestedKind, requestedStatus, requestedQuery, ct: lifetime.Token);
            if (disposed) return;
            activeQuery = requestedQuery;
            activeKind = requestedKind;
            activeStatus = requestedStatus;
            page = loaded;
            items.Clear();
            items.AddRange(page.Items);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!disposed) error = ex.Message; }
        finally { busy = false; }
    }

    private async Task More()
    {
        if (busy || page?.NextCursor is null) return;
        busy = true;
        error = null;
        try
        {
            var loaded = await Workspaces.ListAsync(activeKind, activeStatus, activeQuery, page.NextCursor, ct: lifetime.Token);
            if (disposed) return;
            page = loaded;
            items.AddRange(page.Items);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!disposed) error = ex.Message; }
        finally { busy = false; }
    }

    private async Task Create(IdeaWorkspaceCreate request)
    {
        if (busy) return;
        busy = true;
        error = null;
        try
        {
            var created = await Workspaces.CreateAsync(request, lifetime.Token);
            if (!disposed) Navigation.NavigateTo(WorkspaceUiText.Url(created.WorkspaceId));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!disposed) error = ex.Message; }
        finally { busy = false; }
    }

    public void Dispose()
    {
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
