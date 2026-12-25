using KanbanFlow.Data;
using Microsoft.EntityFrameworkCore;
using System.Reflection;
using System.Text.Json;
using KanbanFlow.Components.Pages;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;

namespace KanbanFlow.Tests;

// Exercise the real component handlers with deferred dependencies, following the
// TaskDescriptionRenderingTests convention. These are not browser/rendering tests.
public sealed class ComponentLoadFailureTests
{
    [Fact]
    public async Task IdeaLoadFailure_IsRetainedInTheActiveDialog()
    {
        var ideas = new DeferredIdeas();
        await using var modal = new IdeaModal();
        Inject(modal, "IdeaSvc", ideas);
        Parameters(modal, (nameof(IdeaModal.IsOpen), true), (nameof(IdeaModal.EditIdeaId), 1));
        var load = InvokeAsync(modal, "OnParametersSetAsync");
        ideas.Reads[1].SetException(new InvalidOperationException("database unavailable"));
        await load;
        Assert.Equal("Load failed: database unavailable", Field(modal, "errorMessage"));
        Assert.Equal(false, Field(modal, "isLoading"));
        Assert.Null(Field(modal, "expectedWorkflowVersion"));
    }

    [Fact]
    public async Task SupersededIdeaFailure_DoesNotEscapeOrReplaceTheNewDialogState()
    {
        var ideas = new DeferredIdeas();
        await using var modal = new IdeaModal();
        Inject(modal, "IdeaSvc", ideas);
        Parameters(modal, (nameof(IdeaModal.IsOpen), true), (nameof(IdeaModal.EditIdeaId), 1));
        var oldLoad = InvokeAsync(modal, "OnParametersSetAsync");
        Parameters(modal, (nameof(IdeaModal.EditIdeaId), 2));
        var currentLoad = InvokeAsync(modal, "OnParametersSetAsync");
        Assert.True(ideas.Tokens[1].IsCancellationRequested);
        ideas.Reads[1].SetException(new InvalidOperationException("old failure"));
        await oldLoad;
        Assert.Null(Field(modal, "errorMessage"));
        Assert.Equal(true, Field(modal, "isLoading"));
        ideas.Reads[2].SetException(new InvalidOperationException("current failure"));
        await currentLoad;
        Assert.Equal("Load failed: current failure", Field(modal, "errorMessage"));
        Assert.Equal(false, Field(modal, "isLoading"));
    }

    [Fact]
    public async Task ReplacedAiRequest_CannotClearLoadingOrPublishAnOldError()
    {
        using var factory = new SqliteTestFactory();
        var deferred = new DeferredDatabase();
        await using var view = CreateView(deferred);
        var oldLoad = InvokeAsync(view, "ShowProjectContextAsync");
        var currentLoad = InvokeAsync(view, "ShowProjectContextAsync");
        Assert.True(deferred.Requests[0].Token.IsCancellationRequested);
        Assert.Equal(2, deferred.Requests.Count);
        deferred.Requests[0].Response.SetException(new InvalidOperationException("old database failure"));
        await oldLoad;
        Assert.Null(Field(view, "aiPanelError"));
        Assert.Equal(true, Field(view, "aiLoading"));
        deferred.Requests[1].Response.SetResult(ProjectResponse(factory, "current project"));
        await currentLoad;
        Assert.Equal(false, Field(view, "aiLoading"));
        var context = JsonSerializer.SerializeToElement(Field(view, "aiContext"));
        Assert.Equal("current project", context.GetProperty("Project").GetProperty("Name").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingOrDisposingAiPanel_CancelsAndDiscardsLateResponses(bool dispose)
    {
        using var factory = new SqliteTestFactory();
        var deferred = new DeferredDatabase();
        var view = CreateView(deferred);
        try
        {
            var load = InvokeAsync(view, "ShowProjectContextAsync");
            if (dispose) await view.DisposeAsync();
            else Invoke(view, "CloseAiPanel");
            Assert.True(deferred.Requests[0].Token.IsCancellationRequested);
            deferred.Requests[0].Response.SetResult(ProjectResponse(factory, "obsolete project"));
            await load;
            Assert.Null(Field(view, "aiContext"));
            Assert.Null(Field(view, "aiPanelError"));
            Assert.Equal(false, Field(view, "aiLoading"));
        }
        finally { if (!dispose) await view.DisposeAsync(); }
    }

    [Fact]
    public async Task BoardPanels_ScopeQueriesAndRejectBlockedReviewOrClaimedWork()
    {
        using var factory = new SqliteTestFactory();
        using var seed = factory.CreateDbContext();
        var feature = new Feature
        {
            Name = "Board",
            Project = new Project { Id = 1, Name = "First", ReadinessPolicy = ReadinessPolicy.Warn }
        };
        TaskItem ReadyTask(string name, WorkStatus status = WorkStatus.Todo) => new()
        {
            Feature = feature, Name = name, Status = status,
            Impact = "Complete the integration", Plan = "Check the real output", StoryPoints = 3,
            AcceptanceCriteria = [new AcceptanceCriterion { Text = "Verified by a test" }]
        };

        var next = ReadyTask("Available");
        var blocked = ReadyTask("Waiting");
        var review = ReadyTask("Still reviewing", WorkStatus.Review);
        var claimed = ReadyTask("Claimed");
        claimed.ClaimedBy = "worker";
        claimed.ClaimedAt = DateTime.UtcNow;
        var elsewhere = ReadyTask("Elsewhere");
        elsewhere.Feature = new Feature { Name = "Second", Project = new Project { Id = 2, Name = "Second" } };
        elsewhere.Assignee = "outside";
        seed.Tasks.AddRange(next, blocked, review, claimed, elsewhere);
        await seed.SaveChangesAsync();
        await new TaskDependencyService(factory).CreateAsync(
            new TaskDependencyCreate(blocked.Id, review.Id, TaskDependencyType.DependsOn));

        // There is no HTTP client in this host. Exercise the actual board handlers.
        await using var view = CreateView(factory);
        await InvokeAsync(view, "ShowProjectContextAsync");
        Assert.Null(Field(view, "aiPanelError"));
        var context = JsonSerializer.SerializeToElement(Field(view, "aiContext"));
        Assert.Equal(4, context.GetProperty("Summary").GetProperty("TaskCount").GetInt32());
        await InvokeAsync(view, "ShowActiveWorkAsync");
        Assert.Null(Field(view, "aiPanelError"));
        var snapshot = Assert.IsType<ActiveWorkSnapshot>(Field(view, "aiActiveWork"));
        Assert.Equal("worker", Assert.Single(snapshot.Workers).Worker);

        async Task<string[]> Recommendations()
        {
            await InvokeAsync(view, "ShowNextTasksAsync");
            Assert.Null(Field(view, "aiPanelError"));
            return JsonSerializer.SerializeToElement(Field(view, "aiNextTasks"))
                .EnumerateArray().Select(item => item.GetProperty("Name").GetString()!).ToArray();
        }
        Assert.Equal(new[] { "Available" }, await Recommendations());
        var service = new TaskService(factory);
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.ChangeStatusAsync(blocked.Id, WorkStatus.InProgress, "User"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.AssignAsync(blocked.Id, "bot", "User", claim: true, startWork: true));
        using (var read = factory.CreateDbContext())
        {
            var task = await read.Tasks.AsNoTracking().Include(t => t.AcceptanceCriteria)
                .Include(t => t.Dependencies).ThenInclude(d => d.DependsOnTaskItem)
                .SingleAsync(t => t.Id == blocked.Id);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.Null(task.ClaimedBy);
            Assert.Null(task.Assignee);
            var readiness = TaskReadinessEvaluator.EvaluateProject(ReadinessPolicy.Warn, [task])[task.Id];
            Assert.False(readiness.IsReady);
            Assert.Contains("dependencies", readiness.Missing);
        }

        review.Status = WorkStatus.Done;
        await seed.SaveChangesAsync();
        Assert.Equal(new[] { "Available", "Waiting" }, (await Recommendations()).Order().ToArray());
        var started = await service.ChangeStatusAsync(blocked.Id, WorkStatus.InProgress, "User");
        Assert.Equal(WorkStatus.InProgress, started.Status);
    }

    private static ProjectView CreateView(IDbContextFactory<AppDbContext> factory)
    {
        var view = new ProjectView();
        Parameters(view, (nameof(ProjectView.Id), 1));
        Inject(view, "DbFactory", factory);
        Inject(view, "ClaimTtlSetting", new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        return view;
    }

    private static AppDbContext ProjectResponse(SqliteTestFactory factory, string name)
    {
        using var db = factory.CreateDbContext();
        db.Projects.Add(new Project { Id = 1, Name = name });
        db.SaveChanges();
        return factory.CreateDbContext();
    }

    private static void Parameters(object component, params (string Name, object? Value)[] values) =>
        ParameterView.FromDictionary(values.ToDictionary(v => v.Name, v => v.Value)).SetParameterProperties(component);

    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object? Invoke(object component, string name) => component.GetType().GetMethod(name, Members)!.Invoke(component, null);
    private static Task InvokeAsync(object component, string name) => Assert.IsAssignableFrom<Task>(Invoke(component, name));
    private static object? Field(object component, string name) => component.GetType().GetField(name, Members)!.GetValue(component);
    private static void Inject(object component, string name, object value) => component.GetType().GetProperty(name, Members)!.SetValue(component, value);

    private sealed class DeferredDatabase : IDbContextFactory<AppDbContext>
    {
        public List<(CancellationToken Token, TaskCompletionSource<AppDbContext> Response)> Requests { get; } = [];
        public AppDbContext CreateDbContext() => throw new NotSupportedException();
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            var response = new TaskCompletionSource<AppDbContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Add((cancellationToken, response));
            // Intentionally ignore cancellation to reproduce a dependency completing late.
            return response.Task;
        }
    }

    private sealed class DeferredIdeas : IIdeaService
    {
        public Dictionary<int, TaskCompletionSource<Idea?>> Reads { get; } = [];
        public Dictionary<int, CancellationToken> Tokens { get; } = [];
        public Task<Idea?> GetByIdAsync(int ideaId, CancellationToken ct = default)
        {
            Tokens[ideaId] = ct;
            Reads[ideaId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Reads[ideaId].Task;
        }
        public Task<Idea> CreateAsync(IdeaCreate dto, string? actor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Idea>> ListAsync(IdeaStatus? status = null, string? tag = null, string? search = null, int limit = 100, int offset = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Idea> UpdateAsync(int ideaId, IdeaUpdate dto, string? actor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(int ideaId, string? actor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IdeaPromoteResult> PromoteAsync(int ideaId, string? actor, int? existingProjectId = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
