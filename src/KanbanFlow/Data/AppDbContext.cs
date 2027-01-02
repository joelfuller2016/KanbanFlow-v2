using KanbanFlow.Models;
using KanbanFlow.Models.IdeaWorkspaces;
using KanbanFlow.Models.Files;
using KanbanFlow.Models.Mail;
using KanbanFlow.Models.Workflows;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options, IHttpContextAccessor? httpContext = null) : base(options)
    {
        var request = httpContext?.HttpContext?.Request;
        DefaultAuditActor = request?.Headers["X-KanbanFlow-Actor"].FirstOrDefault()?.Trim()
            is { Length: > 0 } actor ? actor : request?.Path.StartsWithSegments("/api") == true ? "api" : "System";
    }

    public string DefaultAuditActor { get; }

    public DbSet<WorkRequest> WorkRequests => Set<WorkRequest>();
    public DbSet<RequestMessage> RequestMessages => Set<RequestMessage>();
    public DbSet<BriefRevision> BriefRevisions => Set<BriefRevision>();
    public DbSet<PlanVersion> PlanVersions => Set<PlanVersion>();
    public DbSet<PlannedTask> PlannedTasks => Set<PlannedTask>();
    public DbSet<TaskEvidence> TaskEvidence => Set<TaskEvidence>();
    public DbSet<RequestResult> RequestResults => Set<RequestResult>();
    public DbSet<ProjectRepository> ProjectRepositories => Set<ProjectRepository>();
    public DbSet<WorkflowReceipt> WorkflowReceipts => Set<WorkflowReceipt>();

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Feature> Features => Set<Feature>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<Subtask> Subtasks => Set<Subtask>();
    public DbSet<AcceptanceCriterion> AcceptanceCriteria => Set<AcceptanceCriterion>();
    public DbSet<Requirement> Requirements => Set<Requirement>();
    public DbSet<TaskComment> TaskComments => Set<TaskComment>();
    public DbSet<TaskDependency> TaskDependencies => Set<TaskDependency>();
    public DbSet<ActivityEvent> ActivityEvents => Set<ActivityEvent>();
    public DbSet<Idea> Ideas => Set<Idea>();
    public DbSet<IdeaWorkspaceState> IdeaWorkspaceStates => Set<IdeaWorkspaceState>();
    public DbSet<IdeaWorkspaceReceipt> IdeaWorkspaceReceipts => Set<IdeaWorkspaceReceipt>();
    public DbSet<MemoryNode> MemoryNodes => Set<MemoryNode>();
    public DbSet<Observation> Observations => Set<Observation>();
    public DbSet<MemoryRelation> MemoryRelations => Set<MemoryRelation>();
    public DbSet<ExternalWorkItemLink> ExternalWorkItemLinks => Set<ExternalWorkItemLink>();
    public DbSet<ExternalWriteOperation> ExternalWriteOperations => Set<ExternalWriteOperation>();
    public DbSet<TaskAttachment> TaskAttachments => Set<TaskAttachment>();
    public DbSet<ProjectDocument> ProjectDocuments => Set<ProjectDocument>();
    public DbSet<TaskDocumentLink> TaskDocumentLinks => Set<TaskDocumentLink>();
    public DbSet<ProjectTimeOff> ProjectTimeOffEntries => Set<ProjectTimeOff>();
    public DbSet<MailAccount> MailAccounts => Set<MailAccount>();
    public DbSet<ProjectMailAccount> ProjectMailAccounts => Set<ProjectMailAccount>();
    public DbSet<MailConversation> MailConversations => Set<MailConversation>();
    public DbSet<MailMessage> MailMessages => Set<MailMessage>();
    public DbSet<MailMessageSource> MailMessageSources => Set<MailMessageSource>();
    public DbSet<MailAttachment> MailAttachments => Set<MailAttachment>();
    public DbSet<MailLink> MailLinks => Set<MailLink>();
    public DbSet<MailInsight> MailInsights => Set<MailInsight>();
    public DbSet<MailAiPrompt> MailAiPrompts => Set<MailAiPrompt>();
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<Person> People => Set<Person>();
    public DbSet<PersonAddress> PersonAddresses => Set<PersonAddress>();
    public DbSet<MessageParticipant> MessageParticipants => Set<MessageParticipant>();
    public DbSet<ProjectTie> ProjectTies => Set<ProjectTie>();
    public DbSet<ProjectFileLocation> ProjectFileLocations => Set<ProjectFileLocation>();
    public DbSet<ProjectFile> ProjectFiles => Set<ProjectFile>();
    public DbSet<FleetPcSample> FleetPcSamples => Set<FleetPcSample>();
    public DbSet<FleetMachinePreference> FleetMachinePreferences => Set<FleetMachinePreference>();
    public DbSet<FleetPcHeartbeat> FleetPcHeartbeats => Set<FleetPcHeartbeat>();
    public DbSet<FleetProjectMemoryNote> FleetProjectMemoryNotes => Set<FleetProjectMemoryNote>();
    public DbSet<FleetTaskHandoff> FleetTaskHandoffs => Set<FleetTaskHandoff>();
    public DbSet<FleetTaskLease> FleetTaskLeases => Set<FleetTaskLease>();
    public DbSet<FleetTaskLeaseHistory> FleetTaskLeaseHistories => Set<FleetTaskLeaseHistory>();
    public DbSet<FleetWorkPreview> FleetWorkPreviews => Set<FleetWorkPreview>();
    public DbSet<FleetWorkQueueItem> FleetWorkQueueItems => Set<FleetWorkQueueItem>();
    public DbSet<FleetCardBrief> FleetCardBriefs => Set<FleetCardBrief>();
    public DbSet<FleetCardPipeline> FleetCardPipelines => Set<FleetCardPipeline>();
    public DbSet<FleetCleanupItem> FleetCleanupItems => Set<FleetCleanupItem>();
    public DbSet<FleetPhaseEvent> FleetPhaseEvents => Set<FleetPhaseEvent>();
    public DbSet<FleetDeployment> FleetDeployments => Set<FleetDeployment>();
    public DbSet<FleetCardEvent> FleetCardEvents => Set<FleetCardEvent>();
    public DbSet<FleetCardChecklistItem> FleetCardChecklistItems => Set<FleetCardChecklistItem>();
    public DbSet<FleetLaneUpdateLimit> FleetLaneUpdateLimits => Set<FleetLaneUpdateLimit>();
    public DbSet<OrchestratorDecision> OrchestratorDecisions => Set<OrchestratorDecision>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        IdeaWorkspaceModelConfiguration.Configure(modelBuilder);
        WorkflowModelConfiguration.Configure(modelBuilder);
        MailModelConfiguration.Configure(modelBuilder);
        MailDirectoryModelConfiguration.Configure(modelBuilder);
        ProjectFileModelConfiguration.Configure(modelBuilder);
        modelBuilder.Entity<Project>(e =>
        {
            e.HasMany(p => p.Features).WithOne(f => f.Project).HasForeignKey(f => f.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.Documents).WithOne(d => d.Project).HasForeignKey(d => d.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.TimeOffEntries).WithOne(t => t.Project).HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.Property(p => p.SyncProvider).HasDefaultValueSql("0").ValueGeneratedNever();
            e.Property(p => p.SyncDirection).HasDefaultValueSql("0").ValueGeneratedNever();
            e.Property(p => p.SyncEnabled).HasDefaultValueSql("0").ValueGeneratedNever();
            e.Property(p => p.SyncIntervalHours).HasDefaultValueSql("24").ValueGeneratedNever();
            e.Property(p => p.IncludeWeekendsInForecast).HasDefaultValueSql("0").ValueGeneratedNever();
            e.Property(p => p.WorkingHoursPerDay).HasDefaultValueSql("8.0").ValueGeneratedNever();
            e.Property(p => p.WorkdayStartTime).HasDefaultValueSql("'08:00'").ValueGeneratedNever();
            e.Property(p => p.ExcludeUsHolidaysInForecast).HasDefaultValueSql("1").ValueGeneratedNever();
            e.Property(p => p.ReadinessPolicy).HasDefaultValue(ReadinessPolicy.Off).ValueGeneratedNever();
            e.Property(p => p.FleetQueueOnly).HasDefaultValue(true).ValueGeneratedNever();
            e.Property(p => p.FleetMaxInReview).HasDefaultValue(20).ValueGeneratedNever();
            e.Property(p => p.FleetMergedIsEnough).HasDefaultValue(false).ValueGeneratedNever();
            e.Property(p => p.FleetDefaultBranch).HasMaxLength(200);
            // KF-44: deleting an organization leaves its projects in place, unassigned. The
            // OrganizationSchema patcher adds the same column, reference and index to older databases.
            e.HasOne(p => p.Organization).WithMany(o => o.Projects).HasForeignKey(p => p.OrganizationId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(p => p.OrganizationId);
        });

        modelBuilder.Entity<Organization>(e =>
        {
            e.HasIndex(o => o.NameKey).IsUnique();
        });

        modelBuilder.Entity<ProjectTimeOff>(e =>
        {
            e.ToTable("ProjectTimeOffEntries");
            e.HasIndex(t => new { t.ProjectId, t.StartDate, t.EndDate });
        });

        modelBuilder.Entity<Feature>(e =>
        {
            e.HasMany(f => f.Tasks).WithOne(t => t.Feature).HasForeignKey(t => t.FeatureId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(f => f.ChildFeatures).WithOne(f => f.ParentFeature).HasForeignKey(f => f.ParentFeatureId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskItem>(e =>
        {
            e.Property(t => t.Impact).HasMaxLength(2000);
            e.Property(t => t.PlanApprovedBy).HasMaxLength(100);
            e.Property(t => t.CardType).HasMaxLength(Services.CardTypeCatalog.MaxNameLength);
            e.Property(t => t.AssignedRole).HasMaxLength(20);
            e.Property(t => t.PreferredCli).HasMaxLength(20);
            e.Property(t => t.RepositoryOverride).HasMaxLength(200);
            e.HasMany(t => t.ChildTasks).WithOne(t => t.ParentTask).HasForeignKey(t => t.ParentTaskId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(t => t.ParentTaskId);
            e.HasMany(t => t.Subtasks).WithOne(s => s.TaskItem).HasForeignKey(s => s.TaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.AcceptanceCriteria).WithOne(c => c.TaskItem).HasForeignKey(c => c.TaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Dependencies).WithOne(d => d.TaskItem).HasForeignKey(d => d.TaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.BlockingDependencies).WithOne(d => d.DependsOnTaskItem).HasForeignKey(d => d.DependsOnTaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.ExternalLinks).WithOne(l => l.Task).HasForeignKey(l => l.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Attachments).WithOne(a => a.TaskItem).HasForeignKey(a => a.TaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.DocumentLinks).WithOne(l => l.TaskItem).HasForeignKey(l => l.TaskItemId).OnDelete(DeleteBehavior.Cascade);
            e.Property(t => t.StallRetryCount).HasDefaultValue(0).ValueGeneratedNever();
            e.Property(t => t.WorkerBlocked).HasDefaultValue(false).ValueGeneratedNever();
            e.Property(t => t.LastWorkerLog);
        });

        modelBuilder.Entity<FleetPcSample>().HasKey(s => new { s.MachineName, s.At });
        modelBuilder.Entity<FleetPcSample>().HasIndex(s => s.At);
        modelBuilder.Entity<FleetMachinePreference>().HasKey(p => p.MachineId);
        modelBuilder.Entity<FleetMachinePreference>().Property(p => p.MachineId).UseCollation("NOCASE");
        modelBuilder.Entity<FleetPcHeartbeat>(e =>
        {
            e.ToTable("FleetPcHeartbeats");
            e.HasKey(h => h.MachineName);
            e.Property(h => h.MachineName).HasMaxLength(64);
            e.Property(h => h.WorktreeBranch).HasMaxLength(200);
            e.Property(h => h.Actor).HasMaxLength(200);
            e.Property(h => h.EngineStatus).HasMaxLength(80);
            e.Property(h => h.DiskLow).HasDefaultValue(false).ValueGeneratedNever();
        });

        modelBuilder.Entity<AcceptanceCriterion>(e =>
        {
            e.Property(c => c.PlanReference).HasMaxLength(64);
        });

        modelBuilder.Entity<TaskDocumentLink>(e =>
        {
            e.HasIndex(l => new { l.TaskItemId, l.ProjectDocumentId }).IsUnique();
            e.HasIndex(l => l.ProjectDocumentId);
            e.HasOne(l => l.ProjectDocument).WithMany().HasForeignKey(l => l.ProjectDocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TaskAttachment>(e =>
        {
            e.HasIndex(a => new { a.TaskItemId, a.ExternalAttachmentId }).IsUnique();
        });

        modelBuilder.Entity<ProjectDocument>(e =>
        {
            e.HasIndex(d => new { d.ProjectId, d.ParentDocumentId, d.SortOrder, d.Id });
            e.HasMany(d => d.ChildDocuments).WithOne(d => d.ParentDocument).HasForeignKey(d => d.ParentDocumentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExternalWorkItemLink>(e =>
        {
            e.Property(l => l.PullState).HasMaxLength(16);
            e.HasIndex(l => new { l.Provider, l.ExternalNodeId })
                .IsUnique()
                .HasFilter("\"ExternalNodeId\" IS NOT NULL AND \"Kind\" = 0");
            e.HasIndex(l => new { l.TaskId, l.Provider, l.Kind })
                .IsUnique()
                .HasDatabaseName("IX_ExternalWorkItemLinks_TaskId_Provider_Kind");
            e.HasIndex(l => new { l.Provider, l.RepositoryExternalId, l.ExternalNumber })
                .IsUnique()
                .HasFilter("\"State\" = 0 AND \"ExternalNumber\" IS NOT NULL AND \"Kind\" = 0");
        });

        modelBuilder.Entity<ExternalWriteOperation>(e =>
        {
            e.HasIndex(o => o.OperationId).IsUnique();
            // One journal for the lifetime of a task/provider pair. Failed operations are resumed,
            // never replaced with a second marker that could create a duplicate remote issue.
            e.HasIndex(o => new { o.TaskId, o.Provider }).IsUnique();
        });

        modelBuilder.Entity<Subtask>(e =>
        {
            e.HasMany(s => s.ChildSubtasks).WithOne(s => s.ParentSubtask).HasForeignKey(s => s.ParentSubtaskId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskComment>(e =>
        {
            e.HasOne(c => c.TaskItem).WithMany(t => t.Comments).HasForeignKey(c => c.TaskItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Requirement>(e =>
        {
            e.HasOne(r => r.Project).WithMany(p => p.Requirements).HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.Feature).WithMany().HasForeignKey(r => r.FeatureId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(r => r.TaskItem).WithMany().HasForeignKey(r => r.TaskItemId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TaskDependency>(e =>
        {
            e.HasIndex(d => new { d.TaskItemId, d.DependsOnTaskItemId }).IsUnique();
            e.HasOne(d => d.Project).WithMany(p => p.TaskDependencies).HasForeignKey(d => d.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ActivityEvent>(e =>
        {
            // Activity rows are an audit trail. Keep ProjectId as historical attribution,
            // but do not enforce a FK that would cascade-delete or block project deletion.
            e.Ignore(a => a.Project);
            e.HasIndex(a => new { a.ProjectId, a.CreatedAt });
            e.HasIndex(a => new { a.EntityType, a.EntityId, a.CreatedAt });
            e.HasIndex(a => new { a.EntityType, a.EntityKey, a.CreatedAt });
            e.HasIndex(a => new { a.TaskId, a.CreatedAt });
            e.HasIndex(a => new { a.RelatedTaskId, a.CreatedAt });
        });

        modelBuilder.Entity<Idea>(e =>
        {
            // Ideas are the pre-project inbox (#180). The promoted-project link is optional
            // and SetNull on delete, so removing a project never deletes its originating idea.
            e.HasOne(i => i.PromotedProject)
                .WithMany()
                .HasForeignKey(i => i.PromotedProjectId)
                .OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(i => new { i.Status, i.CreatedAt });
            // EF auto-indexes FK columns, but declare it explicitly so the model is
            // self-documenting and matches the EnsureIdeaTable patcher (IX_Ideas_PromotedProjectId).
            e.HasIndex(i => i.PromotedProjectId);
        });

        modelBuilder.Entity<MemoryNode>(e =>
        {
            // SupersededById is left a plain scalar (no self-FK) so a bi-temporal supersede
            // never risks a cascade on the prior row.
            // Primary recall path: filter by scope + scope key + type.
            e.HasIndex(m => new { m.Scope, m.ScopeKey, m.Type });
            // Walk the supersession chain / find replaced versions.
            e.HasIndex(m => m.SupersededById);
            // Page current project context directly in chronological order without a sort.
            e.HasIndex(m => new { m.Scope, m.ScopeKey, m.CreatedAt, m.Id })
                .HasDatabaseName("IX_MemoryNodes_CurrentProjectContext")
                .IsDescending(false, false, true, true)
                .HasFilter("ValidTo IS NULL AND SupersededById IS NULL");
        });

        modelBuilder.Entity<Observation>(e =>
        {
            // Detail rows cascade with their parent memory node.
            e.HasOne(o => o.MemoryNode).WithMany().HasForeignKey(o => o.MemoryNodeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MemoryRelation>(e =>
        {
            // No-FK discriminator edges (FromType/FromId → ToType/ToId), like ActivityEvent's audit
            // rows: an edge can point at memory nodes or existing card ids without cascade coupling.
            // Index both endpoints so edges are queryable from either side.
            e.HasIndex(r => new { r.FromType, r.FromId });
            e.HasIndex(r => new { r.ToType, r.ToId });
        });

        modelBuilder.Entity<FleetProjectMemoryNote>(e =>
        {
            e.HasIndex(n => new { n.ProjectId, n.UpdatedAt, n.Id });
            e.HasIndex(n => n.SupersededById);
            e.HasIndex(n => n.TaskId);
            e.HasOne<Project>().WithMany().HasForeignKey(n => n.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(n => n.TaskId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<FleetTaskHandoff>(e =>
        {
            e.HasIndex(h => new { h.TaskId, h.CreatedAt, h.Id });
            e.Property(h => h.WorktreePath).HasMaxLength(500);
            e.Property(h => h.DriveNotesUrl).HasMaxLength(500);
            e.Property(h => h.Stage).HasMaxLength(20);
            e.Property(h => h.Outcome).HasMaxLength(40);
            e.Property(h => h.Environment).HasMaxLength(40);
            e.Property(h => h.Packet).HasDefaultValue(false).ValueGeneratedNever();
            e.HasOne<TaskItem>().WithMany().HasForeignKey(h => h.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetTaskLease>(e =>
        {
            e.HasIndex(l => l.TaskId).IsUnique();
            e.HasIndex(l => new { l.MachineId, l.ExpiresAt });
            e.Property(l => l.ExpiresAt).IsConcurrencyToken();
            e.HasOne<TaskItem>().WithMany().HasForeignKey(l => l.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetTaskLeaseHistory>(e =>
        {
            e.HasIndex(h => new { h.TaskId, h.EndedAt, h.Id });
            e.HasOne<TaskItem>().WithMany().HasForeignKey(h => h.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetWorkPreview>(e =>
        {
            e.ToTable("FleetWorkPreviews");
            e.HasIndex(p => new { p.MachineId, p.LaneId }).IsUnique();
            e.HasIndex(p => p.TaskId);
            e.Property(p => p.MachineId).HasMaxLength(80);
            e.Property(p => p.LaneId).HasMaxLength(64);
            e.Property(p => p.Kind).HasMaxLength(20);
            e.Property(p => p.SummaryText).HasMaxLength(500);
            e.Property(p => p.ContentType).HasMaxLength(40);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(p => p.TaskId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<FleetWorkQueueItem>(e =>
        {
            e.ToTable("FleetWorkQueueItems");
            e.HasIndex(i => new { i.ProjectId, i.Status, i.Position, i.Id })
                .HasDatabaseName("IX_FleetWorkQueueItems_ProjectId_Status_Position");
            e.HasIndex(i => new { i.ProjectId, i.TaskId });
            e.HasIndex(i => new { i.ProjectId, i.TaskId })
                .IsUnique()
                .HasDatabaseName("IX_FleetWorkQueueItems_ProjectId_TaskId_Active")
                .HasFilter("Status IN ('queued', 'dispatched')");
            e.Property(i => i.QueuedBy).HasMaxLength(200);
            e.Property(i => i.Status).HasMaxLength(20);
            e.Property(i => i.TargetMachineId).HasMaxLength(80);
            e.Property(i => i.TargetEngine).HasMaxLength(20);
            e.Property(i => i.TargetLaneId).HasMaxLength(64);
            e.Property(i => i.Stage).HasMaxLength(20).HasDefaultValue(FleetWorkQueueStages.Build);
            e.Property(i => i.Role).HasMaxLength(20).HasDefaultValue(FleetWorkQueueRoles.Dev);
            e.HasOne<Project>().WithMany().HasForeignKey(i => i.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(i => i.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetCardBrief>(e =>
        {
            e.ToTable("FleetCardBriefs");
            e.HasKey(b => b.TaskId);
            e.Property(b => b.UpdatedBy).HasMaxLength(200);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(b => b.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetCardPipeline>(e =>
        {
            e.ToTable("FleetCardPipelines");
            e.HasKey(p => p.TaskId);
            e.Property(p => p.Stage).HasMaxLength(20);
            e.Property(p => p.PreferredMachineId).HasMaxLength(80);
            e.Property(p => p.WorktreePath).HasMaxLength(500);
            e.Property(p => p.Branch).HasMaxLength(200);
            e.Property(p => p.ReviewVerdict).HasMaxLength(20);
            e.Property(p => p.Reviewer).HasMaxLength(200);
            e.Property(p => p.QaEnvironment).HasMaxLength(40);
            e.Property(p => p.DeployApprovedBy).HasMaxLength(200);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(p => p.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Project>().WithMany().HasForeignKey(p => p.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetDeployment>(e =>
        {
            e.ToTable("FleetDeployments");
            e.HasIndex(d => new { d.TaskId, d.Environment, d.BuildId }).IsUnique();
            e.HasOne<TaskItem>().WithMany().HasForeignKey(d => d.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetCleanupItem>(e =>
        {
            e.ToTable("FleetCleanupItems");
            e.HasIndex(c => new { c.MachineId, c.ConsumedAt, c.Id });
            e.Property(c => c.MachineId).HasMaxLength(80);
            e.Property(c => c.WorktreePath).HasMaxLength(500);
            e.Property(c => c.Branch).HasMaxLength(200);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(c => c.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetPhaseEvent>(e =>
        {
            e.ToTable("FleetPhaseEvents");
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.MachineId).UseCollation("NOCASE");
            e.Property(x => x.LaneId).UseCollation("NOCASE");
            e.Property(x => x.Detail).HasMaxLength(500);
            e.Property(x => x.OccurredAt).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            e.Property(x => x.ReceivedAt).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            e.HasIndex(x => x.LeaseId);
            e.HasIndex(x => new { x.TaskId, x.MachineId, x.LaneId, x.Phase, x.OccurredAt })
                .IsUnique().HasDatabaseName("IX_FleetPhaseEvents_Report");
        });

        modelBuilder.Entity<FleetCardEvent>(e =>
        {
            e.ToTable("FleetCardEvents");
            e.HasIndex(v => new { v.TaskId, v.CreatedAt, v.Id });
            e.Property(v => v.Kind).HasMaxLength(40);
            e.Property(v => v.Actor).HasMaxLength(200);
            e.Property(v => v.MachineId).HasMaxLength(80);
            e.Property(v => v.LaneId).HasMaxLength(64);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(v => v.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetCardChecklistItem>(e =>
        {
            e.ToTable("FleetCardChecklistItems");
            e.HasIndex(v => new { v.TaskId, v.Position, v.Id });
            e.Property(v => v.DoneBy).HasMaxLength(200);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(v => v.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FleetLaneUpdateLimit>(e =>
        {
            e.ToTable("FleetLaneUpdateLimits");
            e.HasKey(v => v.LaneId);
            e.Property(v => v.LaneId).HasMaxLength(64);
        });

        modelBuilder.Entity<OrchestratorDecision>(e =>
        {
            e.ToTable("OrchestratorDecisions");
            e.Property(x => x.Summary).HasMaxLength(140);
            e.Property(x => x.Reversible).HasDefaultValue(false).ValueGeneratedNever();
            e.Property(x => x.Audience).HasDefaultValue("orchestrator").ValueGeneratedNever();
            e.Property(x => x.Status).HasDefaultValue("done").ValueGeneratedNever();
            e.Property(x => x.At).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            e.HasIndex(x => x.At).HasDatabaseName("IX_OrchestratorDecisions_At");
            e.HasIndex(x => new { x.TaskId, x.At }).HasDatabaseName("IX_OrchestratorDecisions_TaskId_At");
            e.HasIndex(x => new { x.Status, x.Audience }).HasDatabaseName("IX_OrchestratorDecisions_Status_Audience");
        });
    }
}
