using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed class FleetProjectMemoryStore(IDbContextFactory<AppDbContext> factory)
{
    public async Task<IReadOnlyList<FleetMemoryNoteView>> ListAsync(
        int projectId, bool includeSuperseded = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireProjectAsync(db, projectId, ct);
        var query = db.FleetProjectMemoryNotes.AsNoTracking().Where(n => n.ProjectId == projectId);
        if (!includeSuperseded) query = query.Where(n => n.SupersededById == null);
        var rows = await query.OrderByDescending(n => n.UpdatedAt).ThenByDescending(n => n.Id).ToListAsync(ct);
        return rows.Select(ToView).ToArray();
    }

    public async Task<FleetMemoryNoteView> CreateAsync(int projectId, FleetMemoryWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var title = FleetCoordination.RequireText(write.Title, "Title", 200);
        var content = FleetCoordination.RequireAuthoredText(write.Content, "Content", 100_000);
        var author = FleetCoordination.Actor(write.Author, write.AgentName);
        var provider = FleetCoordination.NormalizeProvider(write.Provider);
        var tags = FleetCoordination.OptionalText(write.Tags, "Tags", 500);

        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireProjectAsync(db, projectId, ct);
        if (write.TaskId is int linkedTaskId)
        {
            var (taskProjectId, _) = await FleetCoordination.RequireTaskAsync(db, linkedTaskId, ct);
            if (taskProjectId != projectId)
                throw new ValidationException($"Task {linkedTaskId} does not belong to project {projectId}.");
        }
        FleetProjectMemoryNote? previous = null;
        if (write.SupersedesId is int previousId)
        {
            previous = await db.FleetProjectMemoryNotes
                .FirstOrDefaultAsync(n => n.Id == previousId && n.ProjectId == projectId, ct)
                ?? throw new KeyNotFoundException($"Memory note {previousId} was not found.");
            if (previous.SupersededById != null)
                throw new ValidationException($"Memory note {previousId} is already superseded.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var note = new FleetProjectMemoryNote
        {
            ProjectId = projectId,
            Title = title,
            Content = content,
            Author = author,
            Provider = provider,
            Tags = tags,
            TaskId = write.TaskId,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FleetProjectMemoryNotes.Add(note);
        await db.SaveChangesWithAuditAsync(author, ct);

        if (previous != null)
        {
            previous.SupersededById = note.Id;
            previous.UpdatedAt = now;
            await db.SaveChangesWithAuditAsync(author, ct);
        }

        await tx.CommitAsync(ct);
        return ToView(note);
    }

    public async Task DeleteAsync(int projectId, int noteId, string? actor = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireProjectAsync(db, projectId, ct);
        var note = await db.FleetProjectMemoryNotes
            .FirstOrDefaultAsync(n => n.Id == noteId && n.ProjectId == projectId, ct)
            ?? throw new KeyNotFoundException($"Memory note {noteId} was not found.");
        db.FleetProjectMemoryNotes.Remove(note);
        await db.SaveChangesWithAuditAsync(FleetCoordination.Actor(actor, null), ct);
    }

    private static FleetMemoryNoteView ToView(FleetProjectMemoryNote note) =>
        new(note.Id, note.ProjectId, note.Title, note.Content, note.Author, note.Provider,
            note.Tags, note.CreatedAt, note.UpdatedAt, note.SupersededById, note.TaskId);
}
