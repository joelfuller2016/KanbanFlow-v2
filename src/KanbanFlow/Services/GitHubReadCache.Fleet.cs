using System.Text.Json;
using KanbanFlow.Models;

namespace KanbanFlow.Services;

internal sealed record GitHubFleetReview(long Id, string Login, string Verdict, string? Comment, bool Automated);
internal sealed record GitHubFleetPull(string HeadSha, string State, string? MergeSha, GitHubFleetReview? Review, string Checks);

public sealed partial class GitHubReadCache
{
    private const long LegacyStatusApp = 0;
    private sealed record RequiredCheck(string Name, long? App);
    private sealed record ObservedCheck(string Name, long? App, string Result);

    internal async Task<GitHubFleetPull> ReadFleetPullAsync(FleetPullLink link, CancellationToken ct)
    {
        await allowlist.EnsureApprovedAsync(link.Owner, link.Repo, ct);
        ThrowIfPullCooldown(clock.GetUtcNow());
        var credential = await client.ResolveCredentialAsync(ct);
        var budget = new RefreshBudget(Math.Max(1, options.GitHubMaxRequestsPerRefresh));
        var repository = $"https://api.github.com/repos/{Uri.EscapeDataString(link.Owner)}/{Uri.EscapeDataString(link.Repo)}";
        var pullUrl = $"{repository}/pulls/{link.Number}";
        async Task<string> Read(string url)
        {
            if (!budget.TryTake())
                throw new GitHubReadException(RequestBudgetError, 429);
            return await GetCachedAsync(url, credential, ct);
        }

        try
        {
            using var detail = JsonDocument.Parse(await Read(pullUrl));
            var pr = detail.RootElement;
            var head = pr.GetProperty("head").GetProperty("sha").GetString();
            if (!IsFullSha(head) || pr.GetProperty("number").GetInt32() != link.Number)
                throw new JsonException("Invalid PR identity.");
            var merged = pr.GetProperty("merged").ValueKind == JsonValueKind.True;
            var state = merged ? "merged" : pr.GetProperty("state").GetString() == "closed" ? "closed"
                : pr.GetProperty("draft").ValueKind == JsonValueKind.True ? "draft" : "open";
            var mergeSha = merged ? StringProperty(pr, "merge_commit_sha") : null;
            var reviews = await FetchPagesAsync($"{pullUrl}/reviews?per_page=100", 100, MaxPullPages, ReadArray, credential, budget, ct);
            if (reviews.Truncated)
                throw new GitHubReadException("GitHub reviews exceeded the page or request limit.", 422);
            var review = CurrentReview(reviews.Items, head!);
            string checks;
            try
            {
                checks = await RequiredChecksAsync(repository, head!, pr.GetProperty("base").GetProperty("ref").GetString()!,
                    Read, credential, budget, ct);
            }
            catch (Exception ex) when (ex is GitHubReadException readError && !IsGitHubCooldown(readError)
                || ex is JsonException or HttpRequestException)
            {
                // Unreadable branch protection must never look like a successful check.
                checks = "unknown";
            }
            return new(head!.ToLowerInvariant(), state, IsFullSha(mergeSha) ? mergeSha!.ToLowerInvariant() : null, review, checks);
        }
        catch (GitHubReadException ex) when (ex.Message != RequestBudgetError && IsGitHubCooldown(ex))
        {
            RememberPullCooldown(ex);
            throw;
        }
    }

    private static bool IsFullSha(string? sha) =>
        sha is { Length: 40 } && sha.All(Uri.IsHexDigit);

    private static string? StringProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static ParsedPage<JsonElement> ReadArray(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var items = doc.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        return new(items, items.Length);
    }

    internal static GitHubFleetReview? CurrentReview(IEnumerable<JsonElement> reviews, string head)
    {
        // The REST result is chronological. A comment doesn't supersede a formal verdict.
        var effective = new Dictionary<string, GitHubFleetReview>(StringComparer.OrdinalIgnoreCase);
        GitHubFleetReview? automatedComment = null;
        foreach (var row in reviews)
        {
            if (!row.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object
                || StringProperty(user, "login") is not string login) continue;
            var state = StringProperty(row, "state");
            var automated = login.Equals("copilot-pull-request-reviewer[bot]", StringComparison.OrdinalIgnoreCase)
                || login.Equals("chatgpt-codex-connector[bot]", StringComparison.OrdinalIgnoreCase)
                || (StringProperty(user, "type") == "Bot"
                    && (login.Contains("codex", StringComparison.OrdinalIgnoreCase) || login.Contains("copilot", StringComparison.OrdinalIgnoreCase)));
            if (state == "DISMISSED")
            {
                effective.Remove(login);
                continue;
            }
            var currentHead = string.Equals(StringProperty(row, "commit_id"), head, StringComparison.OrdinalIgnoreCase);
            var verdict = state switch
            {
                "APPROVED" when currentHead => FleetReviewVerdicts.Approved,
                "CHANGES_REQUESTED" => FleetReviewVerdicts.Changes,
                "COMMENTED" when currentHead && automated => FleetReviewVerdicts.Automated,
                _ => null
            };
            if (verdict is null)
            {
                if (state == "APPROVED") effective.Remove(login);
                continue;
            }
            var review = new GitHubFleetReview(row.GetProperty("id").GetInt64(), login, verdict, StringProperty(row, "body"), automated);
            if (verdict == FleetReviewVerdicts.Automated) automatedComment = review;
            else effective[login] = review;
        }
        return effective.Values.OrderByDescending(v => v.Verdict == FleetReviewVerdicts.Changes)
            .ThenByDescending(v => v.Id).FirstOrDefault() ?? automatedComment;
    }

    private async Task<string> RequiredChecksAsync(string repository, string head, string branch, Func<string, Task<string>> read,
        string? credential, RefreshBudget budget, CancellationToken ct)
    {
        var branchPath = Uri.EscapeDataString(branch);
        var required = new HashSet<RequiredCheck>();
        try
        {
            using var protection = JsonDocument.Parse(await read(
                $"{repository}/branches/{branchPath}/protection/required_status_checks"));
            var policy = protection.RootElement;
            if (policy.ValueKind != JsonValueKind.Object || !policy.TryGetProperty("checks", out var checks)
                || checks.ValueKind != JsonValueKind.Array) return "unknown";
            foreach (var check in checks.EnumerateArray())
                required.Add(Check(check, "app_id"));
            // The contexts projection loses the app binding. Never infer an unrestricted
            // requirement from a context whose structured entry was omitted.
            if (policy.TryGetProperty("contexts", out var contexts) && (contexts.ValueKind != JsonValueKind.Array ||
                contexts.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String || !required.Any(r => r.Name == c.GetString()))))
                return "unknown";
        }
        catch (GitHubReadException ex) when (ex.StatusCode == 404)
        {
            // A branch without classic protection can still have ruleset requirements.
        }

        var rules = await FetchPagesAsync($"{repository}/rules/branches/{branchPath}?per_page=100",
            100, MaxCheckPages, ReadArray, credential, budget, ct);
        if (rules.Truncated) return "unknown";
        foreach (var rule in rules.Items)
        {
            if (StringProperty(rule, "type") == "workflows") return "unknown"; // Workflow identity is not a status context.
            if (StringProperty(rule, "type") != "required_status_checks") continue;
            foreach (var check in rule.GetProperty("parameters").GetProperty("required_status_checks").EnumerateArray())
                required.Add(Check(check, "integration_id"));
        }
        if (required.Count == 0) return "none";
        var runs = await FetchPagesAsync($"{repository}/commits/{head}/check-runs?filter=latest&per_page=100",
            100, MaxCheckPages, body =>
            {
                using var doc = JsonDocument.Parse(body);
                var values = doc.RootElement.GetProperty("check_runs").EnumerateArray().Select(run =>
                    new ObservedCheck(run.GetProperty("name").GetString()!,
                        run.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object ? AppId(app, "id") : null,
                        StringProperty(run, "status") == "completed" ? StringProperty(run, "conclusion") switch
                        {
                            "success" or "neutral" or "skipped" => "pass",
                            null => "pending",
                            _ => "fail"
                        } : "pending")).ToArray();
                return new ParsedPage<ObservedCheck>(values, values.Length);
            }, credential, budget, ct);
        var statuses = await FetchPagesAsync($"{repository}/commits/{head}/statuses?per_page=100",
            100, MaxCheckPages, ReadArray, credential, budget, ct);
        if (runs.Truncated || statuses.Truncated) return "unknown";
        // Commit status history is newest first. GitHub can require both a check-run
        // and a commit status when they use the same name.
        var observed = runs.Items.Concat(statuses.Items.DistinctBy(s => StringProperty(s, "context"))
            .Select(s => new ObservedCheck(s.GetProperty("context").GetString()!, LegacyStatusApp, StringProperty(s, "state") switch
            {
                "success" => "pass", "error" or "failure" => "fail", _ => "pending"
            }))).ToArray();
        var result = "pass";
        foreach (var requirement in required)
        {
            // REST commit statuses don't identify a positive GitHub App. A run alone
            // cannot settle a same-name status with an unverifiable producer.
            if (requirement.App > 0 && observed.Any(c => c.Name == requirement.Name && c.App == LegacyStatusApp))
                return "unknown";
            var matches = observed.Where(c => c.Name == requirement.Name && (requirement.App == null || c.App == requirement.App)).ToArray();
            if (matches.Any(c => c.Result == "fail")) return "fail";
            if (matches.Length == 0 || matches.Any(c => c.Result != "pass")) result = "pending";
        }
        return result;
    }

    private static RequiredCheck Check(JsonElement check, string appProperty)
    {
        if (check.ValueKind != JsonValueKind.Object || StringProperty(check, "context") is not { Length: > 0 } name)
            throw new JsonException("Missing required check context.");
        if (!check.TryGetProperty(appProperty, out var app) || app.ValueKind == JsonValueKind.Null)
            return new(name, null);
        if (app.ValueKind != JsonValueKind.Number || !app.TryGetInt64(out var id) || id < -1)
            throw new JsonException("Invalid required check app.");
        return new(name, id == -1 ? null : id);
    }

    private static long? AppId(JsonElement item, string property) =>
        item.TryGetProperty(property, out var app) && app.ValueKind == JsonValueKind.Number && app.TryGetInt64(out var id) && id > 0 ? id : null;
}
