using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services.Workflows;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record NeedsYouItem(int TaskId, int ProjectId, string ProjectName, string Title,
    string Reason, string ReasonKind, DateTime Since, string ActionLabel, string ActionUrl)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPullReview => ReasonKind == NeedsYouService.Review && ActionLabel == "Open PR";
}

public sealed record NeedsYouInbox(IReadOnlyList<NeedsYouItem> Items, Dictionary<string, int> CountsByKind)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int OwnerCount => Items.Count(i => i.ReasonKind is NeedsYouService.Stuck or NeedsYouService.Deploy or NeedsYouService.Review);

    // Null keeps the all-projects inbox. Counts are rebuilt so the page header matches the filter.
    public NeedsYouInbox ForProject(int? projectId)
    {
        if (projectId is not int id) return this;
        var items = Items.Where(i => i.ProjectId == id).ToArray();
        return new(items, NeedsYouService.Kinds.ToDictionary(kind => kind, kind => items.Count(i => i.ReasonKind == kind)));
    }

    public IReadOnlyList<(int ProjectId, string ProjectName, int Count)> ProjectsInUrgencyOrder(bool stuckOnly = false)
    {
        var source = stuckOnly ? Items.Where(i => i.ReasonKind == NeedsYouService.Stuck) : Items;
        return source.GroupBy(i => i.ProjectId)
            .Select(g => (g.Key, g.First().ProjectName, g.Count()))
            .ToArray();
    }
}

public sealed class NeedsYouService(IDbContextFactory<AppDbContext> factory, TimeProvider clock,
    IConfiguration configuration, GitHubReadCache? github = null, ClaimTtlSetting? claimTtl = null,
    FleetHeartbeatStore? heartbeats = null)
{
    public const string Stuck = "stuck", Review = "review", Deploy = "deploy", Blocked = "blocked", Stale = "stale";
    public static readonly IReadOnlyList<string> Kinds = [Stuck, Deploy, Review, Blocked, Stale];
    public const string PullReview = "The pull request needs your review.";
    public int StaleHours { get; } = configuration.GetValue<int?>("NeedsYou:StaleHours") is > 0 and var hours ? hours : 24;

    // The layout and page render together in a single static SSR request.
    private Task<NeedsYouInbox>? snapshot;
    public Task<NeedsYouInbox> PageSnapshotAsync() => snapshot ??= GetAsync();

    public async Task<NeedsYouInbox> GetAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(ct);
        var cards = await (
            from t in db.Tasks.AsNoTracking()
            where t.Status != WorkStatus.Done && !db.PlannedTasks.Any(w => w.TaskItemId == t.Id && w.Request.Archived)
            join pipeline in db.FleetCardPipelines on t.Id equals pipeline.TaskId into pipelines
            from p in pipelines.DefaultIfEmpty()
            where p == null || p.Stage != FleetPipelineStages.Done
            join lease in db.FleetTaskLeases on t.Id equals lease.TaskId into leases
            from l in leases.DefaultIfEmpty()
            let historyId = db.FleetTaskLeaseHistories.Where(h => h.TaskId == t.Id)
                .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id).Select(h => (int?)h.Id).FirstOrDefault()
            join history in db.FleetTaskLeaseHistories on historyId equals history.Id into histories
            from last in histories.DefaultIfEmpty()
            let handoffId = db.FleetTaskHandoffs.Where(h => h.TaskId == t.Id)
                .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id).Select(h => (int?)h.Id).FirstOrDefault()
            join handoff in db.FleetTaskHandoffs on handoffId equals handoff.Id into handoffs
            from packet in handoffs.DefaultIfEmpty()
            select new
            {
                t.Id, t.Name, t.Feature.ProjectId, ProjectName = t.Feature.Project.Name, t.Status, t.UpdatedAt,
                t.ClaimedBy, t.ClaimedAt, t.LeaseExpiresAt, t.WorkerBlocked,
                Dependency = t.Dependencies.Where(d => d.DependsOnTaskItem.Status != WorkStatus.Done)
                    .Min(d => (DateTime?)d.CreatedAt),
                p.Stage, p.QaPassed,
                PipelineAt = (DateTime?)p.UpdatedAt, Expiry = (DateTime?)l.ExpiresAt,
                last.EndReason, Ended = (DateTime?)last.EndedAt, Expired = (DateTime?)last.ExpiresAt,
                QaAt = db.FleetCardEvents.Where(e => e.TaskId == t.Id && e.Kind == FleetCardEventKinds.Qa)
                    .Max(e => (DateTime?)e.CreatedAt),
                DeployedAt = db.FleetCardEvents.Where(e => e.TaskId == t.Id && e.Kind == FleetCardEventKinds.Deployed)
                    .Max(e => (DateTime?)e.CreatedAt),
                PacketId = (int?)packet.Id, PacketStage = packet.Stage,
                packet.Outcome, PacketStatus = packet.Status, PacketAt = (DateTime?)packet.CreatedAt,
                Evidence = db.TaskEvidence.Where(e => e.WorkItem.TaskItemId == t.Id)
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => new { e.Id, e.Checks, e.CreatedAt, e.AcceptedAt }).FirstOrDefault(),
                Verification = db.TaskComments.Where(m => m.TaskItemId == t.Id && m.Type == CommentType.Verification
                        && !m.Text.StartsWith(TaskReadinessEvaluator.ReadinessOverrideCommentPrefix)
                        && !m.Text.StartsWith(TaskReadinessEvaluator.DoneOverrideCommentPrefix))
                    .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                    .Select(m => new { m.Id, m.Text, m.CreatedAt }).FirstOrDefault(),
                Mirror = (t.Description ?? "").Contains("**Open PR") ? t.Description : null,
                Handoffs = db.FleetTaskHandoffs
                    .Where(h => h.TaskId == t.Id && h.PrUrl != null && h.PrUrl.Contains("/pull/"))
                    .Select(h => new { Url = h.PrUrl!, At = h.CreatedAt, h.Id }).ToList(),
                Attachments = t.Attachments.Where(a => a.SourceUrl.Contains("/pull/"))
                    .Select(a => new { Url = a.SourceUrl, At = a.CreatedAt, a.Id }).ToList(),
                External = t.ExternalLinks.Where(a => a.State == ExternalLinkState.Active
                    && a.Url != null && a.Url.Contains("/pull/"))
                    .Select(a => new { Url = a.Url!, At = a.UpdatedAt, a.Id }).ToList()
            }).AsSplitQuery().ToListAsync(ct);

        var decisions = await FleetDecision.ReadAsync(db, github, ct, utcNow: now,
            heartbeats: heartbeats ?? new FleetHeartbeatStore(factory, clock, new FleetWorkerOptions()));
        var reports = cards.Where(c => c.Evidence != null)
            .ToDictionary(c => c.Evidence!.Id, c => ParseChecks(c.Evidence!.Checks));
        var current = await CurrentReportsAsync(db, cards.Where(c => c.Evidence != null &&
            (c.Status == WorkStatus.Review || reports[c.Evidence.Id].Failure != null || Failed(c.Outcome) || Failed(c.PacketStatus)))
            .Select(c => c.Evidence!.Id).ToArray(), ct);
        List<NeedsYouItem> items = [];
        foreach (var c in cards)
        {
            var decision = decisions.GetValueOrDefault(c.Id);
            void Add(string kind, string reason, DateTime? since = null, string? pr = null, string? source = null, string label = "Open card")
            {
                // Keep a single owner row even when a queue problem coincides with a failed check.
                if (decision?.QueueWarning != null)
                {
                    if (reason != decision.Next) reason = $"{decision.Next} · {reason}";
                    (pr, source, label) = (null, "#worker-bar", "Inspect worker");
                }
                items.Add(new(c.Id, c.ProjectId, c.ProjectName, c.Name, reason, kind,
                    DateTime.SpecifyKind(since ?? c.UpdatedAt, DateTimeKind.Utc),
                    pr == null ? label : "Open PR", pr ?? $"/project/{c.ProjectId}?task={c.Id}{source}"));
            }

            // One row per card. A failure takes precedence over a pending approval.
            var expiry = c.Expiry ?? c.LeaseExpiresAt;
            var unclaimed = expiry.HasValue ? expiry <= now :
                !ClaimPolicy.IsActiveClaim(c.ClaimedBy, c.ClaimedAt, now, claimTtl?.Value ?? ClaimPolicy.DefaultTtl);
            var candidates = c.External.Concat(c.Attachments).Concat(c.Handoffs)
                .OrderByDescending(link => link.At).ThenByDescending(link => link.Id)
                .Select(link => link.Url).Concat(MirroredDescription.PullRequestUrls(c.Mirror));
            var (pr, pull) = CurrentPull(decision?.PrUrl is { } selected ? [selected] : candidates);
            var evidence = c.Evidence is { } latest && current.Contains(latest.Id) ? latest : null;
            var report = evidence != null ? reports[evidence.Id] : default;
            var verification = c.Verification;
            // A workflow report also creates a verification comment. Don't resurrect a superseded report.
            if (evidence == null && c.Evidence != null && verification?.Text.StartsWith("Reported result for task #") == true)
                verification = null;
            // Acceptance covers verification through that decision, including the report's own comment.
            var needsReview = c.Status == WorkStatus.Review && (decision == null || decision.Primary == "review")
                && (evidence?.AcceptedAt is not { } acceptedAt
                    || verification != null && verification.CreatedAt > acceptedAt && PendingReview.IsMatch(verification.Text));
            var packetFailure = Failed(c.Outcome) ? $"outcome '{c.Outcome}'"
                : Failed(c.PacketStatus) ? $"status '{c.PacketStatus}'" : null;
            var qaAt = c.QaAt ?? c.PipelineAt;
            // Pipeline updates can be unrelated to QA. Prefer the event time, and only
            // fall back to the pipeline timestamp while it is still on the QA stage.
            var passedAt = new DateTime?[]
            {
                c.DeployedAt,
                c.QaPassed == true ? c.QaAt ?? (c.Stage == FleetWorkQueueStages.Qa ? c.PipelineAt : null) : null,
                packetFailure == null && (Passed(c.Outcome) || Passed(c.PacketStatus)) ? c.PacketAt : null,
                report.Passed ? c.Evidence!.CreatedAt : null
            }.Max();
            bool Unresolved(DateTime? at) => passedAt == null || at >= passedAt;
            static string PullPath(string url) => string.Concat(new Uri(url).Segments.Take(5)).TrimEnd('/');
            // Bot ownership applies only to the stage decision. Checks and lease failures are independent.
            if (decision is { Actor: FleetActor.Owner, StuckReason: not null, QueueWarning: null } && (decision.Stage == "deploy" || !(c.DeployedAt > qaAt)))
                Add(Stuck, decision.Next!, qaAt, source: "#fleet-status", label: decision.QaFailure ? "Inspect QA" : "Inspect PR link");
            else if (pull is { State: "open" or "draft", Checks: "fail" })
                Add(Stuck, $"Checks failed: PR #{pull.Pull.Number} · {pull.FailedCheck ?? "GitHub checks"}.",
                    pr: $"https://github.com{PullPath(pr!)}/checks");
            else if (report.Failure is { } failure && Unresolved(c.Evidence!.CreatedAt)
                && (packetFailure == null || c.Evidence.CreatedAt >= c.PacketAt))
                Add(Stuck, $"Checks failed: evidence ‘{Excerpt(failure)}’.", c.Evidence.CreatedAt, source: $"#evidence-{c.Evidence.Id}", label: "Inspect checks");
            else if (packetFailure != null && Unresolved(c.PacketAt))
                Add(Stuck, $"Checks failed: {c.PacketStage ?? "Fleet"} handoff #{c.PacketId} reported {packetFailure}.",
                    c.PacketAt, source: $"#handoff-{c.PacketId}", label: "Inspect handoff");
            else if (expiry <= now || (unclaimed && c.EndReason == "expired"))
                Add(Stuck, "The worker’s lease expired.", expiry ?? c.Expired, source: "#fleet-status", label: "Inspect worker");
            else if (unclaimed && FleetLeaseReleaseReasons.IsFailed(c.EndReason))
                Add(Stuck, "The worker released this card with an error.", c.Ended, source: "#fleet-status", label: "Inspect worker");
            else if (decision?.QueueWarning != null)
                Add(Stuck, decision.Next!, c.PipelineAt);
            else if (decision?.Primary == "approve")
                Add(Deploy, decision.Attention!,
                    c.PipelineAt, source: "#deploy-approval", label: "Review deploy");
            else if (decision is { Actor: FleetActor.Owner, FormalReviewPending: true })
                Add(Review, decision.Next!, c.PipelineAt, pr: decision.PrUrl);
            else if (decision?.Primary == "review")
                Add(Review, decision.Next!, pr: decision.PrUrl);
            else if (needsReview && (verification != null || evidence != null && report.Failure == null))
            {
                var useComment = verification != null && (evidence == null || verification.CreatedAt >= evidence.CreatedAt);
                var checks = useComment ? verification!.Text : evidence!.Checks;
                var at = useComment ? verification!.CreatedAt : evidence!.CreatedAt;
                var source = useComment ? $"#verification-{verification!.Id}" : $"#evidence-{evidence!.Id}";
                Add(Review, $"Waiting for your review/acceptance · {VerificationExcerpt(checks)}", at,
                    source: source, label: "Review checks");
            }
            else if (needsReview && pr != null)
                Add(Review, PullReview, pr: pr);
            else if (c.WorkerBlocked || c.Dependency != null)
                Add(Blocked, c.WorkerBlocked ? "The worker marked this card blocked." : "Waiting on an unfinished dependency.", c.Dependency);
            else if (c.Status == WorkStatus.InProgress && unclaimed && (now - c.UpdatedAt).TotalHours >= StaleHours)
                Add(Stale, "In progress without a claim.");
        }

        var sorted = items.OrderBy(i => i.ReasonKind switch
            {
                Stuck => 0, Deploy => 1, Review when !i.IsPullReview => 2, Review => 3, Blocked => 4, _ => 5
            })
            .ThenBy(i => i.Since).ThenBy(i => i.TaskId).ToArray();
        return new(sorted, Kinds.ToDictionary(kind => kind, kind => sorted.Count(i => i.ReasonKind == kind)));
    }

    private static async Task<HashSet<Guid>> CurrentReportsAsync(AppDbContext db, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var evidence = await db.TaskEvidence.AsNoTracking().Include(e => e.WorkItem)
            .Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        var snapshot = await WorkspaceService.TaskSnapshot.LoadAsync(db, evidence.Select(e => e.WorkItem.TaskItemId), ct);
        return evidence.Where(e => WorkspaceService.EvidenceMatches(e.WorkItem, e, snapshot.StateHash(e.WorkItem.TaskItemId)))
            .Select(e => e.Id).ToHashSet();
    }

    private (string? Url, GitHubPullStatus? Status) CurrentPull(IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (PrUrl(candidate) is not { } url) continue;
            var status = CachedPull(url);
            if (status?.State is not ("closed" or "merged")) return (url, status);
        }
        return (null, null);
    }

    private const RegexOptions TextOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex PendingReview = new(
        @"\b(?:(?:review|acceptance)\s+(?:is\s+)?pending|(?:pending|awaiting)\s+(?:human\s+|your\s+)?(?:review|acceptance))\b", TextOptions);
    private static readonly Regex Highlights = new(
        @"\b(?:[\d,]+(?: tests?)? passed|human (?:review|acceptance) (?:is )?pending|[^.;\r\n]{0,45}\bpassed on the final revision)\b", TextOptions);

    private static string VerificationExcerpt(string text)
    {
        var highlights = Highlights.Matches(text).Select(m => m.Value.Trim()).Distinct().TakeLast(2);
        var summary = string.Join(" · ", highlights);
        return Excerpt(summary.Length == 0 ? text : summary);
    }

    private static string Excerpt(string text)
    {
        var line = Regex.Replace(text, @"\s+", " ").Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    private static readonly Regex RunSubject = new(
        @"^(?:the\s+)?(?:all\b|(?:baseline|final|candidate|overall|full)\b|(?:rerun|tests|checks|suite)$)", TextOptions);
    private static readonly Regex RunQualifier = new(
        @"^\s+(?:on|for)\s+(?:the\s+)?(?:baseline|final|candidate|rerun)\b", TextOptions);

    private static readonly Regex Result = new(
        @"\b(?<baseline>expected baseline failure|baseline (?:checks? )?(?:failed|failure)|baseline\s*[·:=-]\s*expected-failure)\b|" +
        @"\b(?:(?:no|zero|0+|not|never)\s+(?:(?:skipped|errors?)\s+(?:or|and)\s+|[\p{L}-]{1,24}\s+)?(?:failed|passed|succeeded)\b" +
        @"|(?:failed|passed)\s*[:=]\s*0+\b|(?<failed>failed)\b|(?<passed>passed|succeeded)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Conjunction = new(
        @"^(?:but|and|then)\b\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Keep independent check results separate: "build failed; tests passed" is still a failure.
    // A zero failure count alone is not proof that a run passed.
    private static (string? Failure, bool Passed) ParseChecks(string checks)
    {
        if (Failed(checks)) return (checks.Trim(), false);
        if (Passed(checks)) return (null, true);
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? baselineFailure = null;
        var passed = false;
        foreach (var part in checks.Split([";", "\n", "\r", ", ", ". "],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            // Only a subsequent pass can retire a baseline. Other failed checks stay independent.
            var start = 0;
            var previousName = "";
            foreach (Match match in Result.Matches(part))
            {
                if (match.Groups["baseline"].Success)
                {
                    baselineFailure = part;
                    previousName = "baseline";
                    start = match.Index + match.Length;
                    continue;
                }
                var subject = part[start..match.Index].Trim(' ', '\t', ':', '-');
                var name = Conjunction.Replace(subject, "");
                // A shorthand rerun ("build failed then passed") inherits the preceding subject.
                if (name.Length == 0 && subject.Length > 0) name = previousName;
                start = match.Index + match.Length;
                previousName = name;
                if (!match.Groups["failed"].Success && !match.Groups["passed"].Success) continue;
                if (match.Groups["failed"].Success)
                {
                    failures[name] = part;
                }
                else
                {
                    // Equal summary counts ("1 failed, 1 passed") don't identify a rerun.
                    if (name.Any(char.IsLetter)) failures.Remove(name);
                    if (baselineFailure != null && (RunSubject.IsMatch(name) || RunQualifier.IsMatch(part.AsSpan(start))))
                        baselineFailure = null;
                    passed = true;
                }
            }
        }
        var failure = failures.Values.LastOrDefault() ?? baselineFailure;
        return (failure, passed && failure == null);
    }

    private static bool Passed(string? value) => value?.Trim().ToLowerInvariant() is
        "pass" or "passed" or "success" or "succeeded" or "checks passed" or "qa passed" or "deployed";

    private static bool Failed(string? value) => value?.Trim().ToLowerInvariant() is
        "fail" or "failed" or "failure" or "error" or "checks failed" or "checks-failed" or "qa failed";

    private GitHubPullStatus? CachedPull(string? url)
    {
        if (github == null || url == null) return null;
        var path = new Uri(url).AbsolutePath.Trim('/').Split('/');
        return path is [var owner, var repo, "pull", var id, ..] && int.TryParse(id, out var number)
            && github.TryGetFreshPull(owner, repo, number, out var status)
            ? status : null;
    }

    private static string? PrUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try { return FleetCoordination.NormalizeGitHubPrUrl(url); }
        catch (ValidationException) { return null; }
    }
}

public static class NeedsYouEndpoints
{
    public static void MapNeedsYou(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/needs-you", (NeedsYouService service, CancellationToken ct) => service.GetAsync(ct));
}
