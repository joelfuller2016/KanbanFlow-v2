using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

public sealed class FleetMcpToolsTests
{
    [Fact]
    public async Task NativeToolsReadAndWriteMemoryHandoffsAndLeases()
    {
        using var db = new SqliteTestFactory();
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "MCP fleet", Feature = feature };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
        }

        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            var memory = new FleetProjectMemoryStore(db);
            var leases = new FleetLeaseStore(db, TimeProvider.System, new FleetAssignmentStore(db));
            var handoffs = new FleetHandoffStore(db, new TaskResourceService(db, new TaskAttachmentStorage(attachments)), new TaskService(db));

            var created = await FleetMcpTools.CreateProjectMemory(memory, 51, "Ports", "API listens on 5123", agentName: "codex-1", provider: "Codex");
            var listed = await FleetMcpTools.ListProjectMemory(memory, 51);
            Assert.Contains("notes", listed.ToString());
            var missingCard = await Assert.ThrowsAsync<McpException>(() =>
                FleetMcpTools.CreateProjectMemory(memory, 51, "Missing card", "No such task", agentName: "codex-1", taskId: 99999));
            Assert.Contains("99999", missingCard.Message);

            var lease = await FleetMcpTools.AcquireTaskLease(leases, taskId, "pc:Birch", "codex-1", "Codex", 30);
            Assert.Equal(taskId, lease.TaskId);
            var conflict = await Assert.ThrowsAsync<McpException>(() =>
                FleetMcpTools.AcquireTaskLease(leases, taskId, "pc:Cedar", "claude-1", "Claude", 30));
            Assert.Contains("leased", conflict.Message, StringComparison.OrdinalIgnoreCase);

            var handoff = await FleetMcpTools.CreateTaskHandoff(handoffs, taskId, "codex-1", "Native MCP tools work.",
                machineId: "pc:Birch", provider: "Codex", nextStep: "Release the lease.",
                prUrl: "https://github.com/joelfuller2016/KanbanFlow-v2/pull/703");
            Assert.Equal("Native MCP tools work.", handoff.Summary);

            await FleetMcpTools.ReleaseTaskLease(leases, taskId, "pc:Birch", "codex-1");
            var after = await FleetMcpTools.GetTaskLease(leases, taskId);
            Assert.Contains("active", after.ToString());

            var assignments = new FleetAssignmentStore(db);
            var reported = await FleetMcpTools.ReportFleetCapabilities(assignments, "pc:Birch",
                capabilities: [new("claude", "2.1", "ok", true), new("agy", Available: true)]);
            Assert.Contains(reported.Capabilities!, c => c.Name == "agy" && c.Available);

            var routing = new FleetRoutingService(db, assignments);
            var activity = new FleetCardActivityStore(db, leases, handoffs, routing);
            var bundle = await FleetMcpTools.GetTaskFleetActivity(activity, taskId);
            Assert.Equal(taskId, bundle.TaskId);
            Assert.Contains(bundle.PastLeases, l => l.EndReason == "released");
            var snapshot = await FleetMcpTools.GetTaskFleetRouting(routing, taskId);
            Assert.Equal(taskId, snapshot.Card.TaskId);

            await FleetMcpTools.DeleteProjectMemory(memory, 51, created.Id, "codex-1");
        }
        finally
        {
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }
}
