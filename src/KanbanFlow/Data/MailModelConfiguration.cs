using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>EF mappings for the mail tables (KF-37). <see cref="MailSchema"/> creates the same tables on existing databases.</summary>
public static class MailModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MailAccount>(e =>
        {
            e.ToTable("MailAccounts");
            e.Property(a => a.Address).HasMaxLength(320);
            e.Property(a => a.DisplayName).HasMaxLength(200);
            e.Property(a => a.AiReadingEnabled).HasDefaultValueSql("1").ValueGeneratedNever();
            e.HasIndex(a => a.Address).IsUnique();
        });

        modelBuilder.Entity<ProjectMailAccount>(e =>
        {
            e.ToTable("ProjectMailAccounts");
            e.HasOne(b => b.Project).WithMany().HasForeignKey(b => b.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(b => b.MailAccount).WithMany(a => a.ProjectBindings).HasForeignKey(b => b.MailAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(b => new { b.ProjectId, b.MailAccountId }).IsUnique();
            e.HasIndex(b => b.MailAccountId);
        });

        modelBuilder.Entity<MailConversation>(e =>
        {
            e.ToTable("MailConversations");
            e.HasIndex(c => c.LastMessageAt);
            e.HasIndex(c => c.SubjectKey);
        });

        modelBuilder.Entity<MailMessage>(e =>
        {
            e.ToTable("MailMessages");
            e.Property(m => m.MessageIdHeader).HasMaxLength(998);
            e.Property(m => m.ContentHash).HasMaxLength(64);
            e.Property(m => m.FromAddress).HasMaxLength(320);
            e.HasOne(m => m.Conversation).WithMany(c => c.Messages).HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(m => m.MessageIdHeader).IsUnique().HasFilter("\"MessageIdHeader\" IS NOT NULL");
            e.HasIndex(m => m.ContentHash);
            // An email without a Message-ID is one record per content hash, so two accounts importing it
            // at once cannot both insert it: the second write fails and the import's retry finds the first.
            e.HasIndex(m => m.ContentHash, "IX_MailMessages_ContentHash_NoMessageId").IsUnique().HasFilter("\"MessageIdHeader\" IS NULL");
            e.HasIndex(m => m.ConversationId);
            e.HasIndex(m => m.SentAt);
        });

        modelBuilder.Entity<MailMessageSource>(e =>
        {
            e.ToTable("MailMessageSources");
            e.Property(s => s.ProviderMessageId).HasMaxLength(256);
            e.Property(s => s.ProviderThreadId).HasMaxLength(256);
            e.HasOne(s => s.MailMessage).WithMany(m => m.Sources).HasForeignKey(s => s.MailMessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.MailAccount).WithMany().HasForeignKey(s => s.MailAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.MailAccountId, s.ProviderMessageId }).IsUnique();
            e.HasIndex(s => new { s.MailAccountId, s.ProviderThreadId });
            e.HasIndex(s => s.MailMessageId);
        });

        modelBuilder.Entity<MailLink>(e =>
        {
            e.ToTable("MailLinks");
            e.Property(l => l.Evidence).HasMaxLength(2000);
            e.HasOne(l => l.Project).WithMany().HasForeignKey(l => l.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.MailMessage).WithMany().HasForeignKey(l => l.MailMessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.MailConversation).WithMany().HasForeignKey(l => l.MailConversationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.Feature).WithMany().HasForeignKey(l => l.FeatureId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(l => l.TaskItem).WithMany().HasForeignKey(l => l.TaskItemId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(l => new { l.ProjectId, l.MailMessageId });
            e.HasIndex(l => new { l.ProjectId, l.MailConversationId });
            e.HasIndex(l => l.TaskItemId);
        });

        modelBuilder.Entity<MailInsight>(e =>
        {
            e.ToTable("MailInsights");
            e.Property(i => i.Summary).HasMaxLength(2000);
            e.HasOne(i => i.MailMessage).WithMany().HasForeignKey(i => i.MailMessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(i => i.MailConversation).WithMany().HasForeignKey(i => i.MailConversationId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(i => i.MailMessageId).IsUnique().HasFilter("\"MailMessageId\" IS NOT NULL");
            e.HasIndex(i => i.MailConversationId).IsUnique().HasFilter("\"MailConversationId\" IS NOT NULL");
            e.HasIndex(i => new { i.Status, i.NextAttemptAt });
        });

        modelBuilder.Entity<MailAiPrompt>(e =>
        {
            e.ToTable("MailAiPrompts");
            e.HasIndex(p => p.Version).IsUnique();
        });

        modelBuilder.Entity<MailAttachment>(e =>
        {
            e.ToTable("MailAttachments");
            e.Property(a => a.FileName).HasMaxLength(255);
            e.HasOne(a => a.MailMessage).WithMany(m => m.Attachments).HasForeignKey(a => a.MailMessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => a.MailMessageId);
        });
    }
}
