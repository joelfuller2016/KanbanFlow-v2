using System.Reflection;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public partial class FleetSlotEvidenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review12_A11_RenewedLeaseOwnsQueueDispatch(bool transfer)
    {
        using var world = await new Assigning().On();
        var slot = transfer ? "slot-B" : "slot-A";
        if (transfer) await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        else
        {
            await using var db = world.Factory.CreateDbContext();
            db.FleetWorkQueueItems.Add(new() { ProjectId = 29, TaskId = 322, Position = 4, QueuedBy = "owner", Status = "queued" });
            await db.SaveChangesAsync();
        }
        await world.Fails(15, slot, transfer ? "reassign" : "assign", async () =>
        {
            world.Clock.Time = At(39);
            await world.Leases.HeartbeatAsync(322, new("pc:Desk", slot, TtlSeconds: 400));
        });
        var item = await world.Item();
        Assert.Equal(("dispatched", slot, (int?)(await world.Lease())!.Id), (item.Status, item.DispatchedLaneId, item.DispatchedLeaseId));
        Assert.Null((await world.Services.Queue!.TryTakeMatchingAsync("pc:Desk", "slot-C", "codex", 29)).Item);
    }

    public class BeforeTaskWrite : DispatchProxy
    {
        public required ITaskService Tasks { get; set; }
        public required string Method { get; set; }
        public Func<Task>? Before { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == Method && Before is { } run)
            {
                Before = null;
                return Interleave(run, method, args);
            }
            return method.Invoke(Tasks, args);
        }
        private async Task<TaskItem> Interleave(Func<Task> run, MethodInfo method, object?[]? args)
        {
            await run();
            return await (Task<TaskItem>)method.Invoke(Tasks, args)!;
        }
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("worker")]
    [InlineData("assignee")]
    public async Task Review12_A12_A13_RestoreTheValuesActuallyOverwritten(string edit)
    {
        using var world = await new Assigning().On();
        var original = Assigning.Lane + "slot-A";
        await world.Assign(0);
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        if (edit == "worker") await worker.AcquireAsync(322, original, null, default);
        var proxy = DispatchProxy.Create<ITaskService, BeforeTaskWrite>();
        var hook = (BeforeTaskWrite)(object)proxy;
        hook.Tasks = world.Tasks;
        hook.Method = edit == "assignee" ? "AssignAsync" : "ReleaseAsync";
        hook.Before = async () =>
        {
            world.Clock.Time = At(32);
            if (edit == "worker") await worker.HeartbeatAsync(322, original, null, default);
            else await world.Tasks.AssignAsync(322, edit == "assignee" ? "independent" : original, "owner", claim: edit == "claim");
        };
        var svc = world.With(proxy, DispatchProxy.Create<ITaskResourceService, LinkThatFails>());
        await Assert.ThrowsAsync<IOException>(() => svc.ExecuteAsync(new(322, "pc:Desk", "codex", "slot-B", "test", "reassign", LaneRepo, null)));
        Assert.Null(hook.Before);
        var card = await world.Card();
        Assert.Equal(original, card.ClaimedBy);
        if (edit == "claim") Assert.Equal(At(32), card.ClaimedAt);
        if (edit == "worker") Assert.Equal(At(632), card.LeaseExpiresAt);
        if (edit == "assignee") Assert.Equal("independent", card.Assignee);
    }

    [Fact]
    public async Task Review12_A13_AssigneeRoundTripIsAnIndependentEdit()
    {
        using var world = await new Assigning().On();
        await world.Assign(0);
        await world.Fails(15, "slot-B", "reassign", async () =>
        {
            await world.Tasks.AssignAsync(322, "independent", "owner");
            await world.Tasks.AssignAsync(322, Assigning.Lane + "slot-B", "owner");
        });
        Assert.Equal(Assigning.Lane + "slot-B", (await world.Card()).Assignee);
    }

    public class SecondLinkFails : DispatchProxy
    {
        public required ITaskResourceService Links { get; set; }
        public required Func<Task> Edit { get; set; }
        private int adds;
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(ITaskResourceService.AddLinkAsync) && ++adds == 2
                ? Fail() : method.Invoke(Links, args);
        private async Task<TaskAttachment> Fail() { await Edit(); throw new IOException("Second link failed"); }
    }

    [Fact]
    public async Task Review12_A14_UserEditToCreatedLinkSurvives()
    {
        using var world = await new Assigning().On();
        await using var db = world.Factory.CreateDbContext();
        var real = new TaskResourceService(world.Factory, new TaskAttachmentStorage(Path.GetTempPath()));
        var proxy = DispatchProxy.Create<ITaskResourceService, SecondLinkFails>();
        var hook = (SecondLinkFails)(object)proxy;
        hook.Links = real;
        hook.Edit = async () => await real.UpdateAttachmentAsync((await db.TaskAttachments.AsNoTracking().SingleAsync()).Id, true, "review evidence", "owner");
        var svc = world.With(world.Tasks, proxy);
        await Assert.ThrowsAsync<IOException>(() => svc.ExecuteAsync(new(322, "pc:Desk", "codex", "slot-A", "test", "assign", LaneRepo, "https://github.com/acme/lane/issues/8")));
        var attachment = Assert.Single(await db.TaskAttachments.AsNoTracking().ToListAsync());
        Assert.Equal((true, "review evidence"), (attachment.IsInline, attachment.Comment));
    }

    [Fact]
    public async Task Review12_A15_AnEndedVmLeaseCannotIdentifyANewerPcClaim()
    {
        using var world = await (await new Assigning().On()).On("vm:Desk");
        await world.Leases.AcquireAsync(322, new("vm:Desk", "slot-A", "Codex"));
        world.Clock.Time = At(10);
        await world.Leases.ReleaseAsync(322, new("vm:Desk", "slot-A"));
        world.Clock.Time = At(40);
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        await worker.AcquireAsync(322, Assigning.Lane + "slot-A", null, default);
        await Assert.ThrowsAsync<TaskClaimConflictException>(() => world.Assign(41, machine: "vm:Desk"));
        Assert.Equal(At(640), (await world.Card()).LeaseExpiresAt);
        await worker.HeartbeatAsync(322, Assigning.Lane + "slot-A", null, default);
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("release")]
    [InlineData("transfer")]
    public async Task Review12_A15_AWorkerLeaseIsIndependentOfALiveNamesakeVm(string mode)
    {
        using var world = await (await new Assigning().On()).On("vm:Desk");
        await world.Leases.AcquireAsync(322, new("vm:Desk", "slot-A", "Codex"));
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        world.Clock.Time = At(40);
        await worker.AcquireAsync(322, Assigning.Lane + "slot-A", null, default);
        if (mode == "release") await world.Assign(41, machine: "vm:Desk", mode: mode);
        else await Assert.ThrowsAsync<TaskClaimConflictException>(() =>
            world.Assign(41, mode == "transfer" ? "slot-B" : "slot-A", mode, "vm:Desk"));
        Assert.Equal(At(640), (await world.Card()).LeaseExpiresAt);
        await worker.HeartbeatAsync(322, Assigning.Lane + "slot-A", null, default);
    }

    [Fact]
    public async Task Review12_A11_A12_RenewingBeforeTaskWritePreservesOutgoingWorker()
    {
        using var world = await new Assigning().On();
        await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        await worker.AcquireAsync(322, Assigning.Lane + "slot-A", null, default);
        var proxy = DispatchProxy.Create<ITaskService, BeforeTaskWrite>();
        var hook = (BeforeTaskWrite)(object)proxy;
        hook.Tasks = world.Tasks;
        hook.Method = "AssignAsync";
        hook.Before = async () =>
        {
            world.Clock.Time = At(39);
            await world.Leases.HeartbeatAsync(322, new("pc:Desk", "slot-B", TtlSeconds: 400));
            throw new IOException("Task assignment did not commit");
        };
        var svc = world.With(proxy, DispatchProxy.Create<ITaskResourceService, LinkThatFails>());
        await Assert.ThrowsAsync<IOException>(() => svc.ExecuteAsync(new(322, "pc:Desk", "codex", "slot-B", "test", "reassign", null, null)));
        Assert.Equal(("slot-B", "slot-B"), ((await world.Lease())?.LaneId, (await world.Item()).DispatchedLaneId));
        Assert.Equal(At(600), (await world.Card()).LeaseExpiresAt);
        await worker.HeartbeatAsync(322, Assigning.Lane + "slot-A", null, default);
    }

    [Fact]
    public async Task Review12_A16_FleetExpiryDuringMovePreservesWorkerLease()
    {
        var hook = new BeforeTheLease();
        using var world = await new Assigning(new SqliteFileTestFactory(hook)).On();
        await world.Assign(0);
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        await worker.AcquireAsync(322, Assigning.Lane + "slot-A", null, default);
        await world.Execute("CREATE TRIGGER fail_b BEFORE INSERT ON FleetTaskLeases WHEN NEW.LaneId='slot-B' BEGIN SELECT RAISE(ABORT, 'replacement failed'); END");
        hook.Then = () => { world.Clock.Time = At(130); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<Exception>(() => world.Assign(15, "slot-B", "reassign"));
        Assert.Null(hook.Then);
        Assert.Equal(At(600), (await world.Card()).LeaseExpiresAt);
        Assert.Equal(At(730), (await worker.HeartbeatAsync(322, Assigning.Lane + "slot-A", null, default)).LeaseExpiresAt);
    }

    [Fact]
    public async Task Review12_A17_ReviewCompletionDuringTransferRetainsHistory()
    {
        using var world = await new Assigning().On();
        await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        await world.Tasks.ChangeStatusAsync(322, WorkStatus.Review, "reviewer");
        await world.Fails(15, "slot-B", "reassign", async () =>
        {
            await world.Tasks.ChangeStatusAsync(322, WorkStatus.Done, "reviewer");
            await world.Services.Queue!.OnCardFinishedAsync(322);
        });
        Assert.Equal((WorkStatus.Done, null, "done"), ((await world.Card()).Status, (await world.Card()).ClaimedBy, (await world.Item()).Status));
        Assert.Null(await world.Lease());
        Assert.Equal(["slot-A transferred", "slot-B rolledBack"], await world.Ended());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Review12_B01_ReleasePreservesAnotherMachinesWorker(bool useAssignmentService)
    {
        using var world = await new Assigning().On();
        await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-A", "Codex"));
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        const string other = "OtherDesk · Codex · slot-A";
        await worker.AcquireAsync(322, other, null, default);
        if (useAssignmentService) await world.Assign(15, mode: "release");
        else await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-A", Reason: "aborted"));
        Assert.Equal(other, (await world.Card()).ClaimedBy);
        await worker.HeartbeatAsync(322, other, null, default);
    }

    [Fact]
    public async Task Review12_B05_UnsuccessfulClaimDoesNotPublishMilestone()
    {
        using var world = await new Assigning().On();
        await world.Fails(15);
        await using var db = world.Factory.CreateDbContext();
        Assert.Empty(await db.FleetCardEvents.Where(e => e.Kind == FleetCardEventKinds.Claimed).ToListAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("pc:Desk")]
    public async Task Review12_B01_LeaseReleaseRetryPreservesIndependentWorker(string? target)
    {
        using var world = await new Assigning().On();
        await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-A", "Codex"));
        await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-A"));
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new(), world.Clock);
        const string other = "OtherDesk · Codex · slot-A";
        var owned = await worker.AcquireAsync(322, other, null, default);
        var prior = (await world.Card()).Assignee;
        await world.Service.ExecuteAsync(new(322, target, "codex", "slot-A", "runner", "release", null, null));
        var card = await world.Card();
        Assert.Equal((other, owned.LeaseExpiresAt, prior), (card.ClaimedBy, card.LeaseExpiresAt, card.Assignee));
        await worker.HeartbeatAsync(322, other, null, default);
    }

    [Fact]
    public async Task Review12_B01_TypedPcLeaseRecognizesItsOwnTypedClaim()
    {
        using var world = await new Assigning().On();
        await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-A", "Codex"));
        await world.Tasks.AssignAsync(322, "pc:Desk · Codex · slot-A", "owner", claim: true);
        await world.Assign(15, mode: "release");
        Assert.Equal((null, null), ((await world.Card()).ClaimedBy, (await world.Card()).Assignee));
    }

    [Fact]
    public async Task Review12_B01_ReleasePreservesNewerAssignee()
    {
        using var world = await new Assigning().On();
        await world.Assign(0);
        var proxy = DispatchProxy.Create<ITaskService, BeforeTaskWrite>();
        var hook = (BeforeTaskWrite)(object)proxy;
        hook.Tasks = world.Tasks;
        hook.Method = "AssignAsync";
        hook.Before = async () => await world.Tasks.AssignAsync(322, "later owner", "owner");
        var svc = world.With(proxy, DispatchProxy.Create<ITaskResourceService, LinkThatFails>());
        var released = await svc.ExecuteAsync(new(322, "pc:Desk", "codex", "slot-A", "owner", "release", null, null));
        Assert.Equal("later owner", (await world.Card()).Assignee);
        Assert.Equal("later owner", released.Assignee);
    }
}
