using KanbanFlow.Models.Files;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>EF mappings for the Files workspace (KF-41). <see cref="ProjectFileSchema"/> creates the same tables on existing databases.</summary>
public static class ProjectFileModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProjectFileLocation>(e =>
        {
            e.ToTable("ProjectFileLocations");
            e.Property(l => l.Name).HasMaxLength(200);
            e.Property(l => l.RootReference).HasMaxLength(500);
            e.HasOne(l => l.Project).WithMany().HasForeignKey(l => l.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(l => l.ProjectId);
        });

        modelBuilder.Entity<ProjectFile>(e =>
        {
            e.ToTable("ProjectFiles");
            e.Property(f => f.Title).HasMaxLength(500);
            e.Property(f => f.SourceReference).HasMaxLength(2000);
            e.HasOne(f => f.Project).WithMany().HasForeignKey(f => f.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(f => f.FileLocation).WithMany().HasForeignKey(f => f.FileLocationId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(f => new { f.ProjectId, f.SourceKind, f.SourceReference }).IsUnique();
            e.HasIndex(f => f.MailMessageId);
        });
    }
}
