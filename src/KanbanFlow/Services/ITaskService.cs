using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>Card fields a claim, assignment or release can replace in its transaction.</summary>
public sealed record TaskAssignmentState(string? Assignee, WorkStatus Status, string? ClaimedBy, DateTime? ClaimedAt, DateTime? LeaseExpiresAt)
{
    internal static TaskAssignmentState Of(TaskItem task) => new(task.Assignee, task.Status, task.ClaimedBy, task.ClaimedAt, task.LeaseExpiresAt);

    internal bool MatchesClaim(TaskItem task) =>
        (ClaimedBy, ClaimedAt, LeaseExpiresAt) == (task.ClaimedBy, task.ClaimedAt, task.LeaseExpiresAt);

    internal void RequireSameClaim(TaskItem task)
    {
        if (!MatchesClaim(task))
            throw new TaskClaimConflictException(task.Id, task.ClaimedBy ?? "", task.ClaimedAt);
    }
}

/// <summary>
/// Audit-aware task mutations. Both the REST API endpoints and the Blazor UI
/// components MUST go through this service so that every change produces an
/// <see cref="ActivityEvent"/> row and a corresponding <see cref="TaskComment"/>
/// where appropriate. Issue #88 ("UI mutations bypass shared validation/audit")
/// is closed by routing every mutation through here.
/// </summary>
public interface ITaskService
{
    /// <summary>
    /// Change a task's status. Idempotent for same-status calls. Sets
    /// <see cref="TaskItem.CompletedAt"/> when transitioning to/from Done.
    /// Writes a <see cref="CommentType.StatusChange"/> comment and a
    /// <c>TaskStatusChanged</c> activity event.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="newStatus">Desired status.</param>
    /// <param name="actor">
    /// Free-text actor label (e.g. "User", agent name). Used for the comment
    /// author and the activity event's Actor field. <c>null</c> is permitted
    /// and falls back to "System" for the comment author.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated task entity.</returns>
    /// <param name="overrideReason">
    /// When non-blank, permits a transition to <see cref="WorkStatus.Done"/> that the
    /// Definition-of-Done gate would otherwise refuse, and records why. The override is audited:
    /// it writes a <see cref="CommentType.Verification"/> comment and a
    /// <c>TaskDoneOverridden</c> activity event atomically with the status change. Whitespace is
    /// treated as absent. This is the <em>only</em> path that accepts an override — board drags,
    /// the done-toggle and field updates refuse instead, because none of them can carry a reason.
    /// </param>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="DefinitionOfDoneNotMetException">
    /// The task is moving to <see cref="WorkStatus.Done"/> with unmet acceptance criteria and no
    /// override reason was supplied.
    /// </exception>
    Task<TaskItem> ChangeStatusAsync(int taskId, WorkStatus newStatus, string? actor, CancellationToken ct = default, string? overrideReason = null);

    /// <summary>
    /// Overload accepting <paramref name="reason"/> before <paramref name="ct"/> for
    /// callers bypassing either the Definition-of-Ready or Definition-of-Done gate.
    /// </summary>
    Task<TaskItem> ChangeStatusAsync(int taskId, WorkStatus newStatus, string? actor, string? reason, CancellationToken ct = default);

    /// <summary>
    /// Atomically move a task on the project board and place it immediately before a stable
    /// task identity in the destination status column. <paramref name="beforeTaskId"/> is
    /// <c>0</c> to append. The destination order is resolved from the complete persisted
    /// project/status scope, never from a rendered DOM index, so filtered boards are safe.
    /// A status change emits the same comment and activity event as
    /// <see cref="ChangeStatusAsync"/>; a same-status reorder remains non-audited.
    /// </summary>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="ValidationException">
    /// The status is undefined, the task is outside the project, or the anchor is invalid for
    /// the destination project/status scope.
    /// </exception>
    Task<TaskItem> MoveOnBoardAsync(
        int taskId,
        WorkStatus newStatus,
        int projectId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// Board move overload accepting an audited <paramref name="overrideReason"/> when starting work
    /// under an enforced Definition-of-Ready policy.
    /// </summary>
    Task<TaskItem> MoveOnBoardAsync(
        int taskId,
        WorkStatus newStatus,
        int projectId,
        int beforeTaskId,
        string? actor,
        string? overrideReason,
        CancellationToken ct = default);

    /// <summary>
    /// Toggle a task between Done and Todo. When transitioning to Done,
    /// cascade-marks all subtasks completed; when transitioning away from Done,
    /// cascade-unmarks them. Writes a status-change comment and activity event
    /// equivalent to <see cref="ChangeStatusAsync"/>.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="actor">Actor label; null falls back to "System".</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated task entity.</returns>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    Task<TaskItem> ToggleDoneAsync(int taskId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Create a new task under a feature. Validates <paramref name="dto"/> (name
    /// non-empty/&lt;= 500 chars, feature exists, status/priority are defined enum
    /// values). Computes <see cref="TaskItem.SortOrder"/> from existing siblings when
    /// not supplied and sets <see cref="TaskItem.CompletedAt"/> when created in the
    /// Done state. Writes a <see cref="CommentType.Created"/> comment and a
    /// <c>TaskCreated</c> activity event.
    /// </summary>
    /// <param name="dto">Create payload.</param>
    /// <param name="actor">Actor label; null falls back to "System" for the comment author.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The created task entity (with its database-assigned id).</returns>
    /// <exception cref="ValidationException">Name is empty/too long or an enum value is undefined.</exception>
    /// <exception cref="FeatureNotFoundException">The target feature does not exist.</exception>
    Task<TaskItem> CreateAsync(TaskCreate dto, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Reassign task to a different feature with project-boundary check. Closes #83.
    /// Writes a <see cref="CommentType.FeatureChange"/> comment and a
    /// <c>TaskFeatureChanged</c> activity event.
    /// </summary>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="FeatureNotFoundException">The target feature does not exist.</exception>
    /// <exception cref="CrossProjectReassignmentException">The target feature belongs to a different project.</exception>
    Task<TaskItem> ReassignToFeatureAsync(int taskId, int newFeatureId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Atomically move a task in the project outline and place it immediately before a stable
    /// task identity in the destination feature using board/outline <see cref="TaskItem.SortOrder"/>.
    /// <paramref name="beforeTaskId"/> is <c>0</c> to append.
    /// </summary>
    Task<TaskItem> MoveInOutlineAsync(
        int taskId,
        int newFeatureId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically move a task in the project outline's execution/completion order
    /// (<see cref="TaskItem.CompletionOrder"/>) without modifying board <see cref="TaskItem.SortOrder"/>.
    /// <paramref name="beforeTaskId"/> is <c>0</c> to append.
    /// </summary>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="FeatureNotFoundException">The destination feature does not exist.</exception>
    /// <exception cref="CrossProjectReassignmentException">The destination feature belongs to another project.</exception>
    /// <exception cref="ValidationException">The anchor is invalid for the destination feature.</exception>
    Task<TaskItem> MoveInOutlineByCompletionOrderAsync(
        int taskId,
        int newFeatureId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically move a task or nested subtask inside the Task-as-Folder tree: reorder among
    /// siblings under <paramref name="newParentTaskId"/> (placed immediately before
    /// <paramref name="beforeTaskId"/>, or appended when <c>0</c>), nest under another task, or
    /// promote to top-level when <paramref name="newParentTaskId"/> is <c>null</c>. Cycle-protected.
    /// </summary>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="ValidationException">Target parent is invalid, cross-project, or creates a cycle.</exception>
    Task<TaskItem> MoveChildTaskAsync(
        int taskId,
        int? newParentTaskId,
        int beforeTaskId,
        string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// Full task update with field-by-field audit diff. Idempotent when no field
    /// actually changes. Emits a <c>TaskStatusChanged</c> (+ StatusChange comment)
    /// and/or <c>TaskUpdated</c> (+ Note comment) activity event as appropriate.
    /// </summary>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="ValidationException">Name is empty/too long or an enum value is undefined.</exception>
    Task<TaskItem> UpdateAsync(int taskId, TaskUpdate dto, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Sets or clears the card's GitHub <c>owner/name</c> repository override.
    /// Blank or null clears the override so the project default is used.
    /// </summary>
    Task<TaskItem> SetRepositoryOverrideAsync(int taskId, string? repository, string? actor, CancellationToken ct = default);

    /// <summary>Updates only the description if its current UTF-8 SHA-256 matches the expected value.</summary>
    Task<bool> UpdateDescriptionIfCurrentAsync(int taskId, string? expectedSha256, string? description, string? actor,
        CancellationToken ct = default);

    /// <summary>Updates only the impact if its current UTF-8 SHA-256 matches the expected value.</summary>
    Task<bool> UpdateImpactIfCurrentAsync(int taskId, string? expectedSha256, string? impact, string? actor,
        CancellationToken ct = default);

    /// <summary>Updates only the plan if its current UTF-8 SHA-256 matches the expected value.</summary>
    Task<bool> UpdatePlanIfCurrentAsync(int taskId, string? expectedSha256, string? plan, string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// Approves the current non-empty <see cref="TaskItem.Plan"/> revision, setting
    /// <see cref="TaskItem.PlanApprovedBy"/> and <see cref="TaskItem.PlanApprovedAt"/> and emitting
    /// a <c>TaskPlanApproved</c> activity event.
    /// </summary>
    Task<TaskItem> ApprovePlanAsync(int taskId, string? actor, CancellationToken ct = default);

    /// <summary>Adds an acceptance criterion to a task and invalidates any prior plan approval.</summary>
    Task<AcceptanceCriterion> AddAcceptanceCriterionAsync(
        int taskId,
        string text,
        int? sortOrder = null,
        bool completed = false,
        string? planReference = null,
        string actor = "User",
        CancellationToken ct = default);

    /// <summary>
    /// Updates an acceptance criterion with strict partial-update and no-op semantics.
    /// Invalidates plan approval when text, order, or <c>planReference</c> changes (not on <c>completed</c> toggle alone).
    /// Pass <paramref name="taskId"/> as <c>0</c> when resolving solely by <paramref name="criterionId"/>.
    /// </summary>
    Task<AcceptanceCriterion> UpdateAcceptanceCriterionAsync(
        int taskId,
        int criterionId,
        string? text = null,
        bool? completed = null,
        int? sortOrder = null,
        string? planReference = null,
        bool clearPlanReference = false,
        string actor = "User",
        CancellationToken ct = default);

    /// <summary>
    /// Deletes an acceptance criterion and invalidates any prior plan approval.
    /// Pass <paramref name="taskId"/> as <c>0</c> when resolving solely by <paramref name="criterionId"/>.
    /// </summary>
    Task DeleteAcceptanceCriterionAsync(
        int taskId,
        int criterionId,
        string actor = "User",
        CancellationToken ct = default);

    /// <summary>
    /// Delete a task and cascade-clean its children. Subtasks are removed leaf-first
    /// to satisfy the self-referential <c>Subtask.ChildSubtasks</c> Restrict FK;
    /// acceptance criteria are removed explicitly; comments and both dependency
    /// directions are removed by EF cascade. Emits a <c>TaskDeleted</c> activity
    /// event <em>before</em> removal; the audit row survives the delete because
    /// <see cref="ActivityEvent"/> has no FK to the <see cref="TaskItem"/> entity
    /// (its <c>EntityId</c> is a plain int, not a foreign key). Note the event still
    /// carries the <c>ProjectId</c> for attribution. Closes the UI half of #88 for deletes.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="actor">
    /// Actor label. A blank/null actor is stored as <c>null</c> on the activity event
    /// (no "System" fallback there — only authored comments fall back to "System").
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    Task DeleteAsync(int taskId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Delete a project and its entire object graph (features, tasks, subtasks, acceptance
    /// criteria, comments, dependencies; requirement links are nulled), removing children in
    /// an FK-safe order so the self-referential <c>Subtask.ChildSubtasks</c> Restrict FK is
    /// not violated. Emits a <c>ProjectDeleted</c> activity event (snapshot <em>before</em>
    /// removal; the audit row survives because <see cref="ActivityEvent"/> has no FK to the
    /// project). Both the REST API and the Blazor UI route through here so project deletion is
    /// FK-safe and audited identically regardless of caller (fixes #155; down-payment on #149).
    /// </summary>
    /// <param name="projectId">Target project id.</param>
    /// <param name="actor">Actor label; null is stored as null on the activity event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ProjectNotFoundException">The project does not exist.</exception>
    Task DeleteProjectAsync(int projectId, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Claim a task for <paramref name="actor"/>. A re-claim by the SAME actor is the
    /// heartbeat: it renews <see cref="TaskItem.ClaimedAt"/> so a live holder keeps its lease
    /// (#443). A fresh renewal writes ClaimedAt only -- no activity event and no UpdatedAt
    /// bump -- so a frequent heartbeat cannot flood the timeline; renewing an already-EXPIRED
    /// claim additionally bumps UpdatedAt and emits <c>TaskClaimRenewed</c>. Emits
    /// <c>TaskClaimed</c> on a fresh claim, or <c>TaskClaimStolen</c> when taking over
    /// an expired claim from another holder. No comment (matches the REST endpoint).
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="actor">Claiming actor; required (non-blank).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="assignToActor">
    /// Controls assignee synchronization on claim: <c>null</c> (default) assigns <paramref name="actor"/>
    /// when the task is unassigned while preserving any pre-existing assignee; <c>true</c> always sets
    /// <see cref="TaskItem.Assignee"/> to <paramref name="actor"/>; <c>false</c> leaves
    /// <see cref="TaskItem.Assignee"/> untouched.
    /// </param>
    /// <returns>The updated task entity.</returns>
    /// <exception cref="ValidationException">Actor is blank (API maps to 422).</exception>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="TaskClaimConflictException">The task is already claimed by a different actor (API maps to 409).</exception>
    Task<TaskItem> ClaimAsync(int taskId, string actor, CancellationToken ct = default, bool? assignToActor = null);

    /// <summary>
    /// Throws <see cref="DefinitionOfReadyNotMetException"/> when starting this card would fail
    /// the project's Definition-of-Ready gate. Used before a worker lease commits a claim.
    /// </summary>
    Task EnsureReadyToStartAsync(int taskId, CancellationToken ct = default);

    /// <summary>
    /// Assign or unassign a task atomically, optionally claiming it for the assignee/actor and
    /// transitioning <c>Backlog</c>/<c>Todo</c> tasks to <see cref="WorkStatus.InProgress"/>.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="assignee">Person or AI session name, or null/whitespace to unassign.</param>
    /// <param name="actor">Audit actor label (optional; defaults to "System" on comments).</param>
    /// <param name="claim">When true, acquires/renews an active worker claim in the same transaction.</param>
    /// <param name="startWork">When true, moves Backlog/Todo tasks to <see cref="WorkStatus.InProgress"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated task entity.</returns>
    /// <exception cref="ValidationException">Assignee exceeds 200 chars or claim requested without a worker/actor.</exception>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="TaskClaimConflictException">Cannot claim because another actor holds a fresh claim.</exception>
    Task<TaskItem> AssignAsync(
        int taskId,
        string? assignee,
        string? actor,
        bool claim = false,
        bool startWork = false,
        CancellationToken ct = default);

    /// <summary>Returns the pre-write fields and the last activity ID of the committed assignment to its coordinator.</summary>
    Task<TaskItem> AssignAsync(int taskId, string? assignee, string? actor, bool claim, bool startWork,
        CancellationToken ct, Action<TaskAssignmentState, int> committed, TaskAssignmentState? expectedClaim = null);

    /// <summary>Changes only an assignee that has had no independent edit since it was read with the expected claim.</summary>
    Task<TaskItem> AssignAsync(int taskId, string? assignee, string? actor, TaskAssignmentState expected,
        int observedAtActivity, CancellationToken ct);

    /// <summary>
    /// Assignment overload accepting an audited <paramref name="overrideReason"/> when
    /// <paramref name="startWork"/> transitions the task into <see cref="WorkStatus.InProgress"/>.
    /// </summary>
    Task<TaskItem> AssignAsync(
        int taskId,
        string? assignee,
        string? actor,
        bool claim,
        bool startWork,
        string? overrideReason,
        CancellationToken ct = default);

    /// <summary>
    /// Release a task previously claimed by <paramref name="actor"/>. Clears
    /// <see cref="TaskItem.ClaimedBy"/>/<see cref="TaskItem.ClaimedAt"/> and emits a
    /// <c>TaskReleased</c> activity event. An already unclaimed task is returned without a write.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="actor">Releasing actor; required (non-blank).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated task entity.</returns>
    /// <exception cref="ValidationException">Actor is blank (API maps to 422).</exception>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="TaskClaimConflictException">The task is claimed by a different actor (API maps to 409).</exception>
    /// <exception cref="TaskClaimStateChangedException">The authorized release did not apply or claim data is incomplete (API maps to 409).</exception>
    Task<TaskItem> ReleaseAsync(int taskId, string actor, CancellationToken ct = default);

    /// <summary>Returns the exact claim released and its committed activity ID to its coordinator.</summary>
    Task<TaskItem> ReleaseAsync(int taskId, string actor, CancellationToken ct, Action<TaskAssignmentState, int>? committed,
        TaskAssignmentState? expectedClaim = null);

    /// <summary>
    /// Add a typed user comment to a task and emit a <c>TaskCommentAdded</c> activity
    /// event. Only user-facing <see cref="CommentType"/> values are accepted; system
    /// types (e.g. <see cref="CommentType.StatusChange"/>, <see cref="CommentType.Created"/>)
    /// are rejected. Use <see cref="IsUserCommentType"/> for the allowed set.
    /// </summary>
    /// <param name="taskId">Target task id.</param>
    /// <param name="text">Comment body; required (non-blank).</param>
    /// <param name="author">Comment author label; optional.</param>
    /// <param name="type">Comment type; must be a user-allowed value.</param>
    /// <param name="actor">Actor label for the activity event; optional.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The created comment entity.</returns>
    /// <exception cref="TaskNotFoundException">The task does not exist.</exception>
    /// <exception cref="ValidationException">Text is blank or the comment type is not user-allowed.</exception>
    Task<TaskComment> AddCommentAsync(int taskId, string text, string? author, CommentType type, string? actor, CancellationToken ct = default);

    /// <summary>
    /// Adds a complete GitHub source comment, or returns the complete copy already saved for the
    /// same task and GitHub node ID. Preserves older comments, including clipped imports.
    /// </summary>
    Task<(TaskComment Comment, bool Created)> ImportGitHubCommentAsync(
        int taskId, string githubCommentId, string text, string? author, CommentType type, string? actor, CancellationToken ct = default);

    /// <summary>
    /// True when <paramref name="type"/> is a comment type a user/agent is allowed to
    /// author directly (Note, Decision, Question, Blocked, Handoff, Verification,
    /// Comment). System-generated types (StatusChange, Created, FeatureChange, …) are
    /// excluded. Edge layers (REST/MCP) can use this to preserve the existing
    /// "allowed types" 422 body shape.
    /// </summary>
    bool IsUserCommentType(CommentType type);

    /// <summary>
    /// Atomically promotes legacy checklist <see cref="Subtask"/> items under a task (or all tasks
    /// in a project when <paramref name="taskId"/> is null) into full recursive
    /// <see cref="TaskItem"/> child tasks, preserving parent-child nesting, sort order, and
    /// completion status, then removes the migrated <see cref="Subtask"/> rows leaf-first.
    /// </summary>
    Task<int> PromoteSubtasksToChildTasksAsync(int projectId, int? taskId = null, string? actor = null, CancellationToken ct = default);
}

/// <summary>Create payload for <see cref="ITaskService.CreateAsync"/>. Status/Priority null → Backlog/Low.</summary>
public sealed record TaskCreate(
    int FeatureId,
    string Name,
    string? Description = null,
    WorkStatus? Status = null,
    TaskPriority? Priority = null,
    string? Assignee = null,
    double? SortOrder = null,
    double? CompletionOrder = null,
    int? ParentTaskId = null,
    int? StoryPoints = null,
    DateTime? CompletedAt = null,
    string? ExecutiveSummary = null,
    string? Impact = null,
    string? Plan = null,
    string? OverrideReason = null,
    string? SystemMapViewSlug = null,
    string? SystemMapNodeId = null,
    string? CardType = null,
    string? AssignedRole = null,
    IReadOnlyList<string>? RequiredCapabilities = null,
    string? PreferredCli = null);

/// <summary>
/// Update payload for <see cref="ITaskService.UpdateAsync"/>. Optional fields are
/// <c>null</c> for unchanged. <see cref="SortOrder"/> and <see cref="CompletionOrder"/> are
/// non-audited reorder concerns: they persist in the SAME transaction as audited fields (#190).
/// </summary>
public sealed record TaskUpdate(
    string? Name = null,
    string? Description = null,
    WorkStatus? Status = null,
    TaskPriority? Priority = null,
    string? Assignee = null,
    double? SortOrder = null,
    double? CompletionOrder = null,
    bool ClearCompletionOrder = false,
    int? ParentTaskId = null,
    bool ClearParentTask = false,
    int? StoryPoints = null,
    bool ClearStoryPoints = false,
    DateTime? CompletedAt = null,
    string? ExecutiveSummary = null,
    bool ClearExecutiveSummary = false,
    string? Impact = null,
    bool ClearImpact = false,
    string? Plan = null,
    bool ClearPlan = false,
    string? OverrideReason = null,
    string? SystemMapViewSlug = null,
    string? SystemMapNodeId = null,
    bool ClearSystemMapLink = false,
    string? CardType = null,
    string? AssignedRole = null,
    bool ClearAssignedRole = false,
    IReadOnlyList<string>? RequiredCapabilities = null,
    bool ClearRequiredCapabilities = false,
    string? PreferredCli = null,
    bool ClearPreferredCli = false);

public sealed class AcceptanceCriterionNotFoundException : Exception
{
    public int CriterionId { get; }

    public AcceptanceCriterionNotFoundException(int criterionId)
        : base($"Acceptance criterion {criterionId} not found.")
    {
        CriterionId = criterionId;
    }
}
