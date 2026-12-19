using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// EF mappings for the people and companies directory (KF-39). <see cref="MailDirectorySchema"/> creates
/// the same tables on existing databases.
/// </summary>
public static class MailDirectoryModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Company>(e =>
        {
            e.ToTable("Companies");
            e.Property(c => c.Name).HasMaxLength(200);
            e.Property(c => c.NameKey).HasMaxLength(200);
            e.HasIndex(c => c.NameKey);
        });

        modelBuilder.Entity<Person>(e =>
        {
            e.ToTable("People");
            e.Property(p => p.Name).HasMaxLength(200);
            e.Property(p => p.NameKey).HasMaxLength(200);
            e.Property(p => p.Title).HasMaxLength(200);
            e.HasOne(p => p.Company).WithMany(c => c.People).HasForeignKey(p => p.CompanyId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(p => p.NameKey);
            e.HasIndex(p => p.CompanyId);
        });

        modelBuilder.Entity<PersonAddress>(e =>
        {
            e.ToTable("PersonAddresses");
            e.Property(a => a.Address).HasMaxLength(320);
            e.Property(a => a.Domain).HasMaxLength(255);
            e.HasOne(a => a.Person).WithMany(p => p.Addresses).HasForeignKey(a => a.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => a.Address).IsUnique();
            e.HasIndex(a => a.PersonId);
            e.HasIndex(a => a.Domain);
        });

        modelBuilder.Entity<MessageParticipant>(e =>
        {
            e.ToTable("MessageParticipants");
            e.Property(p => p.Address).HasMaxLength(320);
            e.Property(p => p.Name).HasMaxLength(320);
            e.Property(p => p.Via).HasMaxLength(100);
            e.HasOne(p => p.MailMessage).WithMany().HasForeignKey(p => p.MailMessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.Person).WithMany().HasForeignKey(p => p.PersonId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(p => new { p.MailMessageId, p.Role, p.Address }).IsUnique();
            e.HasIndex(p => p.PersonId);
        });

        modelBuilder.Entity<ProjectTie>(e =>
        {
            e.ToTable("ProjectTies", t => t.HasCheckConstraint("CK_ProjectTies_PersonOrCompany", "(\"PersonId\" IS NULL) <> (\"CompanyId\" IS NULL)"));
            e.HasOne(t => t.Project).WithMany().HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Person).WithMany().HasForeignKey(t => t.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Company).WithMany().HasForeignKey(t => t.CompanyId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(t => new { t.ProjectId, t.PersonId }).IsUnique().HasFilter("\"PersonId\" IS NOT NULL");
            e.HasIndex(t => new { t.ProjectId, t.CompanyId }).IsUnique().HasFilter("\"CompanyId\" IS NOT NULL");
            e.HasIndex(t => t.PersonId);
            e.HasIndex(t => t.CompanyId);
        });
    }
}
