using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services.Workflows;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record NeedsYouItem(int TaskId, int ProjectId, string ProjectName, string Title,
    string Reason, string ReasonKind, DateTime Since, string ActionLabel, string ActionUrl);

public sealed record NeedsYouInbox(IReadOnlyList<NeedsYouItem> Items, Dictionary<string, int> CountsByKind)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int OwnerCount => Items.Count(i => i.ReasonKind is NeedsYouService.Stuck or NeedsYouService.Deploy or NeedsYouService.Review);
}

public sealed class NeedsYouService(IDbContextFactory<AppDbContext> factory, TimeProvider clock,
    IConfiguration configuration, GitHubReadCache? github = null, ClaimTtlSetting? claimTtl = null)
{
    public const string Stuck = "stuck", Review = "review", Deploy = "deploy", Blocked = "blocked", Stale = "stale";
    public static readonly IReadOnlyList<string> Kinds = [Stuck, Review, Deploy, Blocked, Stale];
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
                p.Stage, Reviewed = (bool?)p.ReviewRecorded, p.ReviewVerdict, p.Reviewer, p.QaPassed, Approved = (bool?)p.DeployApproved,
                PipelineAt = (DateTime?)p.UpdatedAt, Expiry = (DateTime?)l.ExpiresAt,
                p.LastHandoffId,
                ReviewAt = db.FleetCardEvents.Where(e => e.TaskId == t.Id && e.Kind == FleetCardEventKinds.Review)
                    .Max(e => (DateTime?)e.CreatedAt),
                last.EndReason, Ended = (DateTime?)last.EndedAt, Expired = (DateTime?)last.ExpiresAt,
                QaAt = db.FleetCardEvents.Where(e => e.TaskId == t.Id && e.Kind == FleetCardEventKinds.Qa)
                    .Max(e => (DateTime?)e.CreatedAt),
                DeployedAt = db.FleetCardEvents.Where(e => e.TaskId == t.Id && e.Kind == FleetCardEventKinds.Deployed)
                    .Max(e => (DateTime?)e.CreatedAt),
                p.QaEnvironment, PacketId = (int?)packet.Id, PacketStage = packet.Stage,
                packet.Outcome, PacketStatus = packet.Status, PacketAt = (DateTime?)packet.CreatedAt,
                Evidence = db.TaskEvidence.Where(e => e.WorkItem.TaskItemId == t.Id)
                    .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => new { e.Id, e.Checks, e.CreatedAt }).FirstOrDefault(),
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

        var reports = cards.Where(c => c.Evidence != null)
            .ToDictionary(c => c.Evidence!.Id, c => ParseChecks(c.Evidence!.Checks));
        var current = await CurrentReportsAsync(db, cards.Where(c => c.Evidence != null &&
            (reports[c.Evidence.Id].Failure != null || Failed(c.Outcome) || Failed(c.PacketStatus)))
            .Select(c => c.Evidence!.Id).ToArray(), ct);
        List<NeedsYouItem> items = [];
        foreach (var c in cards)
        {
            void Add(string kind, string reason, DateTime? since = null, string? pr = null, string? source = null) =>
                items.Add(new(c.Id, c.ProjectId, c.ProjectName, c.Name, reason, kind,
                    DateTime.SpecifyKind(since ?? c.UpdatedAt, DateTimeKind.Utc),
                    pr == null ? "Open card" : "Open PR", pr ?? $"/project/{c.ProjectId}?task={c.Id}{source}"));

            // One row per card. A failure takes precedence over a pending approval.
            var expiry = c.Expiry ?? c.LeaseExpiresAt;
            var unclaimed = expiry.HasValue ? expiry <= now :
                !ClaimPolicy.IsActiveClaim(c.ClaimedBy, c.ClaimedAt, now, claimTtl?.Value ?? ClaimPolicy.DefaultTtl);
            var candidates = c.External.Concat(c.Attachments).Concat(c.Handoffs)
                .OrderByDescending(link => link.At).ThenByDescending(link => link.Id)
                .Select(link => link.Url).Concat(MirroredDescription.PullRequestUrls(c.Mirror));
            var (pr, pull) = CurrentPull(candidates);
            var report = c.Evidence is { } evidence && current.Contains(evidence.Id) ? reports[evidence.Id] : default;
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
            bool HumanApproved(string selected)
            {
                if (c.Reviewed != true || c.ReviewVerdict != FleetReviewVerdicts.Approved
                    || string.IsNullOrWhiteSpace(c.Reviewer) || FleetHandoffPipelineService.IsBotActor(c.Reviewer))
                    return false;

                // Later packets can move LastHandoffId without clearing the card-wide approval.
                var reviewed = c.Handoffs.Where(h => h.At <= (c.ReviewAt ?? c.PipelineAt))
                    .OrderByDescending(h => c.ReviewAt == null && h.Id == c.LastHandoffId)
                    .ThenByDescending(h => h.At).ThenByDescending(h => h.Id)
                    .Select(h => PrUrl(h.Url)).FirstOrDefault(url => url != null);
                return reviewed != null && PullPath(reviewed).Equals(PullPath(selected), StringComparison.OrdinalIgnoreCase);
            }
            if (c.QaPassed == false && !(c.DeployedAt > qaAt))
                Add(Stuck, $"QA failed on {c.QaEnvironment ?? "TEST"}.", qaAt);
            else if (pull is { State: "open" or "draft", Checks: "fail" })
                Add(Stuck, $"Checks failed: PR #{pull.Pull.Number} · {pull.FailedCheck ?? "GitHub checks"}.",
                    pr: $"https://github.com{PullPath(pr!)}/checks");
            else if (report.Failure is { } failure && Unresolved(c.Evidence!.CreatedAt)
                && (packetFailure == null || c.Evidence.CreatedAt >= c.PacketAt))
                Add(Stuck, $"Checks failed: evidence ‘{failure}’.", c.Evidence.CreatedAt, source: $"#evidence-{c.Evidence.Id}");
            else if (packetFailure != null && Unresolved(c.PacketAt))
                Add(Stuck, $"Checks failed: {c.PacketStage ?? "Fleet"} handoff #{c.PacketId} reported {packetFailure}.",
                    c.PacketAt, source: $"#handoff-{c.PacketId}");
            else if (expiry <= now || (unclaimed && c.EndReason == "expired"))
                Add(Stuck, "The worker’s lease expired.", expiry ?? c.Expired);
            else if (unclaimed && FleetLeaseReleaseReasons.IsFailed(c.EndReason))
                Add(Stuck, "The worker released this card with an error.", c.Ended);
            else if (c.Stage == FleetWorkQueueStages.Deploy && c.Approved != true)
                Add(Deploy, "Ready for deploy approval.", c.PipelineAt);
            else if (c.Status == WorkStatus.Review && c.Stage != FleetWorkQueueStages.Deploy
                && pr != null && !HumanApproved(pr))
                Add(Review, "The pull request needs your review.", pr: pr);
            else if (c.WorkerBlocked || c.Dependency != null)
                Add(Blocked, c.WorkerBlocked ? "The worker marked this card blocked." : "Waiting on an unfinished dependency.", c.Dependency);
            else if (c.Status == WorkStatus.InProgress && unclaimed && (now - c.UpdatedAt).TotalHours >= StaleHours)
                Add(Stale, "In progress without a claim.");
        }

        var sorted = items.OrderBy(i => i.ReasonKind switch { Stuck => 0, Review or Deploy => 1, Blocked => 2, _ => 3 })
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
            if (status?.State != "closed") return (url, status);
        }
        return (null, null);
    }

    private static readonly Regex Result = new(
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
        var passed = false;
        foreach (var part in checks.Split([";", "\n", "\r", ", ", ". "],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var start = 0;
            var previousName = "";
            foreach (Match match in Result.Matches(part))
            {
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
                    passed = true;
                }
            }
        }
        return (failures.Values.LastOrDefault(), passed && failures.Count == 0);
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
