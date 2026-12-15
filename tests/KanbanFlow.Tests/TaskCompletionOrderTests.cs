using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class TaskCompletionOrderTests
{
    [Fact]
    public void EnsureTaskCompletionOrderColumn_AddsColumnToLegacyTableAndIsIdempotent()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE Tasks (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    FeatureId INTEGER NOT NULL,
                    Name TEXT NOT NULL,
                    Status INTEGER NOT NULL,
                    Priority INTEGER NOT NULL,
                    SortOrder REAL NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();
        }

        Assert.False(HasColumn(connection, "Tasks", "CompletionOrder"));

        SchemaPatcher.EnsureTaskCompletionOrderColumn(connection);
        Assert.True(HasColumn(connection, "Tasks", "CompletionOrder"));

        // Second call must be a clean no-op.
        SchemaPatcher.EnsureTaskCompletionOrderColumn(connection);
        Assert.True(HasColumn(connection, "Tasks", "CompletionOrder"));
    }

    [Fact]
    public void OrderProject_EnforcesPrerequisitesAheadOfBlockedTasksAndPrefersExplicitCompletionOrder()
    {
        var featureA = new Feature { Id = 1, Name = "Phase 1", SortOrder = 1 };
        var featureB = new Feature { Id = 2, Name = "Phase 2", SortOrder = 2 };

        var t1 = new TaskItem { Id = 1, FeatureId = 1, Feature = featureA, Name = "Prereq", SortOrder = 10, CompletionOrder = 5 };
        var t2 = new TaskItem { Id = 2, FeatureId = 1, Feature = featureA, Name = "Blocked", SortOrder = 1, CompletionOrder = 1 };
        var t3 = new TaskItem { Id = 3, FeatureId = 2, Feature = featureB, Name = "ExplicitSecond", SortOrder = 99, CompletionOrder = 2 };
        var t4 = new TaskItem { Id = 4, FeatureId = 2, Feature = featureB, Name = "AutoFallback", SortOrder = 0, CompletionOrder = null };

        t2.Dependencies.Add(new TaskDependency { Id = 1, TaskItemId = 2, DependsOnTaskItemId = 1, DependsOnTaskItem = t1 });

        var ordered = TaskCompletionOrdering.OrderProject([t4, t2, t3, t1]);
        Assert.Equal([3, 1, 2, 4], ordered.Select(t => t.Id).ToArray());

        var ranks = TaskCompletionOrdering.ComputeRanks([t4, t2, t3, t1]);
        Assert.True(ranks[t1.Id] < ranks[t2.Id]);
    }

    [Fact]
    public void OrderProject_HandlesDependencyCycleWithoutDroppingTasks()
    {
        var feature = new Feature { Id = 1, Name = "Phase", SortOrder = 1 };
        var a = new TaskItem { Id = 1, FeatureId = 1, Feature = feature, Name = "A", SortOrder = 1, CompletionOrder = 2 };
        var b = new TaskItem { Id = 2, FeatureId = 1, Feature = feature, Name = "B", SortOrder = 2, CompletionOrder = 1 };
        var c = new TaskItem { Id = 3, FeatureId = 1, Feature = feature, Name = "Independent", SortOrder = 3, CompletionOrder = 3 };

        a.Dependencies.Add(new TaskDependency { TaskItemId = 1, DependsOnTaskItemId = 2, DependsOnTaskItem = b });
        b.Dependencies.Add(new TaskDependency { TaskItemId = 2, DependsOnTaskItemId = 1, DependsOnTaskItem = a });

        var ordered = TaskCompletionOrdering.OrderProject([c, b, a]);
        Assert.Equal([3, 2, 1], ordered.Select(t => t.Id).ToArray());
    }

    [Fact]
    public async Task MoveInOutlineByCompletionOrder_UpdatesCompletionOrderWithoutMutatingBoardSortOrder()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        int featureId;
        int taskAId, taskBId, taskCId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Decoupled Ordering" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;

            var feature = new Feature { ProjectId = projectId, Name = "Phase 1", SortOrder = 1 };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            featureId = feature.Id;

            var a = new TaskItem { FeatureId = featureId, Name = "A", Status = WorkStatus.Todo, SortOrder = 10, CompletionOrder = 1 };
            var b = new TaskItem { FeatureId = featureId, Name = "B", Status = WorkStatus.Todo, SortOrder = 20, CompletionOrder = 2 };
            var c = new TaskItem { FeatureId = featureId, Name = "C", Status = WorkStatus.Todo, SortOrder = 30, CompletionOrder = 3 };
            db.Tasks.AddRange(a, b, c);
            await db.SaveChangesAsync();
            taskAId = a.Id;
            taskBId = b.Id;
            taskCId = c.Id;
        }

        var service = new TaskService(factory);

        // Move C before B in completion order; board SortOrder must stay 10, 20, 30.
        await service.MoveInOutlineByCompletionOrderAsync(taskCId, featureId, taskBId, "tester");

        await using (var db = factory.CreateDbContext())
        {
            var tasks = await db.Tasks.AsNoTracking().Include(t => t.Feature).Include(t => t.Dependencies).ToListAsync();
            var byId = tasks.ToDictionary(t => t.Id);

            Assert.Equal(10, byId[taskAId].SortOrder);
            Assert.Equal(20, byId[taskBId].SortOrder);
            Assert.Equal(30, byId[taskCId].SortOrder);
            Assert.Equal(1.5d, byId[taskCId].CompletionOrder);

            var completionIds = TaskCompletionOrdering.OrderProject(tasks).Select(t => t.Id).ToArray();
            Assert.Equal([taskAId, taskCId, taskBId], completionIds);
        }

        // Now drag C on the Kanban board before A; CompletionOrder must remain 1.5!
        await service.MoveOnBoardAsync(taskCId, WorkStatus.Todo, projectId, taskAId, "tester");

        await using (var db = factory.CreateDbContext())
        {
            var tasks = await db.Tasks.AsNoTracking().Include(t => t.Feature).Include(t => t.Dependencies).ToListAsync();
            var byId = tasks.ToDictionary(t => t.Id);

            Assert.Equal(1.5d, byId[taskCId].CompletionOrder);
            Assert.Equal([taskCId, taskAId, taskBId], TaskOrdering.Order(tasks).Select(t => t.Id).ToArray());
            Assert.Equal([taskAId, taskCId, taskBId], TaskCompletionOrdering.OrderProject(tasks).Select(t => t.Id).ToArray());
        }
    }

    [Fact]
    public async Task MoveInOutlineByCompletionOrder_CrossFeatureMoveUpdatesFeatureAndCompletionOrder()
    {
        using var factory = new SqliteTestFactory();
        int sourceFeatureId, destFeatureId, anchorId, movedId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Cross Feature" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();

            var f1 = new Feature { ProjectId = project.Id, Name = "F1", SortOrder = 1 };
            var f2 = new Feature { ProjectId = project.Id, Name = "F2", SortOrder = 2 };
            db.Features.AddRange(f1, f2);
            await db.SaveChangesAsync();
            sourceFeatureId = f1.Id;
            destFeatureId = f2.Id;

            var t1 = new TaskItem { FeatureId = f1.Id, Name = "Moved", Status = WorkStatus.Todo, SortOrder = 5, CompletionOrder = 1 };
            var t2 = new TaskItem { FeatureId = f2.Id, Name = "Anchor", Status = WorkStatus.Todo, SortOrder = 99, CompletionOrder = 10 };
            db.Tasks.AddRange(t1, t2);
            await db.SaveChangesAsync();
            movedId = t1.Id;
            anchorId = t2.Id;
        }

        var service = new TaskService(factory);
        var updated = await service.MoveInOutlineByCompletionOrderAsync(movedId, destFeatureId, anchorId, "tester");

        Assert.Equal(destFeatureId, updated.FeatureId);
        Assert.Equal(5, updated.SortOrder);
        Assert.True(updated.CompletionOrder < 10);
    }

    [Fact]
    public async Task UpdateAsync_SetsClearsAndValidatesCompletionOrder()
    {
        using var factory = new SqliteTestFactory();
        int taskId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Update CompletionOrder" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            var feature = new Feature { ProjectId = project.Id, Name = "F1", SortOrder = 1 };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            var task = new TaskItem { FeatureId = feature.Id, Name = "Item", SortOrder = 7 };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        var service = new TaskService(factory);

        var set = await service.UpdateAsync(taskId, new TaskUpdate(CompletionOrder: 4.5d), "tester");
        Assert.Equal(4.5d, set.CompletionOrder);
        Assert.Equal(7d, set.SortOrder);

        var cleared = await service.UpdateAsync(taskId, new TaskUpdate(ClearCompletionOrder: true), "tester");
        Assert.Null(cleared.CompletionOrder);
        Assert.Equal(7d, cleared.SortOrder);

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.UpdateAsync(taskId, new TaskUpdate(CompletionOrder: double.NaN), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.UpdateAsync(taskId, new TaskUpdate(CompletionOrder: double.PositiveInfinity), "tester"));
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
