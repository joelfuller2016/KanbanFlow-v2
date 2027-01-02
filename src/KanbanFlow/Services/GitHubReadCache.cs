using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Services.ExternalSync;

namespace KanbanFlow.Services;

public sealed record GitHubCacheMeta(
    DateTimeOffset CachedAt,
    DateTimeOffset ExpiresAt,
    bool Stale,
    int AgeSeconds,
    string? Error);

public sealed record GitHubPullSummary(
    int Number,
    string Title,
    string? HeadRef,
    string? HeadSha,
    string HtmlUrl,
    bool Draft,
    string? User,
    string State = "open");

public sealed record GitHubPullStatus(GitHubPullSummary Pull, string? Checks, string State)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FailedCheck { get; init; }
}

public sealed record GitHubCheckSummary(
    string Name,
    string Status,
    string? Conclusion,
    string? Sha);

public sealed record GitHubPathLock(
    string Path,
    int PullNumber,
    string? HeadRef,
    string? User);

public sealed record GitHubReadSnapshot(
    string Owner,
    string Repo,
    GitHubCacheMeta Cache,
    IReadOnlyList<GitHubPullSummary> Pulls,
    IReadOnlyList<GitHubCheckSummary> Checks,
    IReadOnlyList<GitHubPathLock> PathLocks);

public readonly record struct GitHubReadResponse(string Body, string? ETag, bool NotModified);

public interface IGitHubReadClient
{
    Task<string?> ResolveCredentialAsync(CancellationToken ct);
    Task<string> GetAsync(string url, string? credential, CancellationToken ct);

    async Task<GitHubReadResponse> GetConditionalAsync(
        string url, string? credential, string? etag, CancellationToken ct) =>
        new(await GetAsync(url, credential, ct).ConfigureAwait(false), null, false);
}

public sealed class GitHubHttpReadClient(IHttpClientFactory httpClientFactory) : IGitHubReadClient
{
    public async Task<string?> ResolveCredentialAsync(CancellationToken ct)
    {
        var env = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();
        try
        {
            var cli = await AzureDevOpsTrackerClient.RunCliCommandAsync(
                OperatingSystem.IsWindows() ? "cmd.exe" : "gh",
                OperatingSystem.IsWindows() ? "/d /s /c \"gh auth token\"" : "auth token",
                TimeSpan.FromSeconds(10),
                ct).ConfigureAwait(false);
            return cli.Succeeded && !string.IsNullOrWhiteSpace(cli.Stdout) ? cli.Stdout.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> GetAsync(string url, string? credential, CancellationToken ct)
    {
        using var client = httpClientFactory.CreateClient(nameof(GitHubHttpReadClient));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var result = await GetConditionalAsync(url, credential, null, ct).ConfigureAwait(false);
        return result.Body;
    }

    public async Task<GitHubReadResponse> GetConditionalAsync(
        string url, string? credential, string? etag, CancellationToken ct)
    {
        using var client = httpClientFactory.CreateClient(nameof(GitHubHttpReadClient));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(credential))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (!string.IsNullOrWhiteSpace(etag))
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        var responseEtag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified)
            return new("", responseEtag ?? etag, true);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
        {
            var rateLimited = IsRateLimited(response, body);
            throw new GitHubReadException(
                "GitHub rate limit or permission error.",
                (int)response.StatusCode,
                ReadCooldown(response, rateLimited),
                rateLimited);
        }
        if (!response.IsSuccessStatusCode)
            throw new GitHubReadException($"GitHub API returned {(int)response.StatusCode}.", (int)response.StatusCode, ReadRetryAfter(response));
        return new(body, responseEtag, false);
    }

    internal static readonly TimeSpan FallbackRateLimitCooldown = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxRateLimitCooldown = TimeSpan.FromHours(1);

    private static bool IsRateLimited(HttpResponseMessage response, string body)
    {
        if (response.StatusCode == (HttpStatusCode)429)
            return true;
        if (ReadHeaderInt(response, "X-RateLimit-Remaining") == 0)
            return true;
        return body.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan? ReadCooldown(HttpResponseMessage response, bool rateLimited)
    {
        if (ReadRetryAfter(response) is TimeSpan retryAfter)
            return CapCooldown(retryAfter);
        if (!rateLimited)
            return null;
        if (ReadRateLimitReset(response) is TimeSpan untilReset)
            return untilReset;
        return FallbackRateLimitCooldown;
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
            return delta;
        if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                return wait;
        }

        return null;
    }

    private static TimeSpan? ReadRateLimitReset(HttpResponseMessage response)
    {
        if (ReadHeaderLong(response, "X-RateLimit-Reset") is not long epoch || epoch <= 0)
            return null;
        var wait = DateTimeOffset.FromUnixTimeSeconds(epoch) - DateTimeOffset.UtcNow;
        if (wait <= TimeSpan.Zero)
            return FallbackRateLimitCooldown;
        return CapCooldown(wait);
    }

    private static TimeSpan CapCooldown(TimeSpan wait) =>
        wait > MaxRateLimitCooldown ? MaxRateLimitCooldown : wait;

    private static int? ReadHeaderInt(HttpResponseMessage response, string name) =>
        ReadHeaderLong(response, name) is long value && value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : null;

    private static long? ReadHeaderLong(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues(name, out var values))
            return null;
        var raw = values.FirstOrDefault();
        return long.TryParse(raw, out var parsed) ? parsed : null;
    }
}

public sealed class GitHubReadException(string message, int statusCode, TimeSpan? retryAfter = null, bool rateLimited = false) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool RateLimited { get; } = rateLimited;
}

public sealed partial class GitHubReadCache(
    IGitHubReadClient client,
    FleetWorkerOptions options,
    TimeProvider clock,
    ILogger<GitHubReadCache> logger,
    IGitHubRepoAllowlist allowlist)
{
    private static readonly Regex OwnerRepo = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
    private readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UrlCacheEntry> urlCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PullCacheEntry> pullCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object pullCooldownLock = new();
    private DateTimeOffset pullCooldownUntil;
    private string? pullCooldownError;
    private int pullCooldownStatus = 429;
    private TimeSpan? pullCooldownRetryAfter;
    private readonly Dictionary<string, GateSlot> refreshGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gateLock = new();
    private readonly SemaphoreSlim refreshConcurrency = new(
        Math.Max(1, options.GitHubMaxConcurrentRefreshes),
        Math.Max(1, options.GitHubMaxConcurrentRefreshes));

    internal int RefreshGateCount
    {
        get { lock (gateLock) return refreshGates.Count; }
    }

    public Task<GitHubReadSnapshot> GetSnapshotAsync(string owner, string repo, CancellationToken ct) =>
        GetOrRefreshAsync(owner, repo, ct);

    public async Task<GitHubReadSnapshot> GetPullsAsync(string owner, string repo, CancellationToken ct) =>
        await GetOrRefreshAsync(owner, repo, ct).ConfigureAwait(false);

    public async Task<GitHubReadSnapshot> GetChecksAsync(string owner, string repo, string? sha, CancellationToken ct)
    {
        var snapshot = await GetOrRefreshAsync(owner, repo, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sha))
            return snapshot;
        var filtered = snapshot.Checks.Where(c => string.Equals(c.Sha, sha, StringComparison.OrdinalIgnoreCase)).ToArray();
        return snapshot with { Checks = filtered };
    }

    public async Task<GitHubReadSnapshot> GetPathLocksAsync(string owner, string repo, CancellationToken ct) =>
        await GetOrRefreshAsync(owner, repo, ct).ConfigureAwait(false);

    private async Task<GitHubReadSnapshot> GetOrRefreshAsync(string owner, string repo, CancellationToken ct)
    {
        var key = Normalize(owner, repo);
        await allowlist.EnsureApprovedAsync(owner, repo, ct).ConfigureAwait(false);

        var now = clock.GetUtcNow();
        if (TryFresh(key, now, out var freshHit))
            return freshHit;

        GateSlot slot;
        try
        {
            slot = RentGate(key);
        }
        catch (GitHubReadException ex)
        {
            var parts = key.Split('/');
            return new GitHubReadSnapshot(parts[0], parts[1],
                new GitHubCacheMeta(now, now, true, 0, PublicError(ex)), [], [], []);
        }

        try
        {
            await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                now = clock.GetUtcNow();
                if (TryFresh(key, now, out freshHit))
                    return freshHit;

                cache.TryGetValue(key, out var existing);
                await refreshConcurrency.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    try
                    {
                        var fetched = await FetchAsync(key, ct).ConfigureAwait(false);
                        // Stamp cache times after the wait and fetch. A slow refresh must not
                        // store an already-expired TTL or a cooldown that ends immediately.
                        now = clock.GetUtcNow();
                        if (!fetched.Complete)
                        {
                            logger.LogWarning("GitHub cached read was incomplete for {Repo}: {Error}", key, fetched.Error);
                            var incompleteBackoff = FailureBackoff();
                            if (existing is not null && !existing.Negative)
                                return RetainStaleWithBackoff(key, existing, now, fetched.Error, incompleteBackoff);

                            StoreNegative(key, fetched.Entry.Snapshot, now, fetched.Error, incompleteBackoff);
                            return fetched.Entry.Snapshot with
                            {
                                Cache = new GitHubCacheMeta(now, now + incompleteBackoff, true, 0, fetched.Error)
                            };
                        }

                        var stored = StampComplete(fetched.Entry.Snapshot, now);
                        cache[key] = stored;
                        return stored.Snapshot;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var error = PublicError(ex);
                        logger.LogWarning("GitHub cached read failed for {Repo}: {Error}", key, error);
                        now = clock.GetUtcNow();
                        var retryAfter = RetryDelay(ex);
                        if (existing is not null && !existing.Negative)
                            return RetainStaleWithBackoff(key, existing, now, error, retryAfter);

                        var parts = key.Split('/');
                        var failed = new GitHubReadSnapshot(parts[0], parts[1],
                            new GitHubCacheMeta(now, now + retryAfter, true, 0, error), [], [], []);
                        StoreNegative(key, failed, now, error, retryAfter);
                        return failed;
                    }
                }
                finally
                {
                    refreshConcurrency.Release();
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            ReturnGate(key, slot);
        }
    }

    internal const int PullsPerPage = 50;
    internal const int ChecksPerPage = 50;
    internal const int FilesPerPage = 100;
    internal const int MaxPullPages = 20;
    internal const int MaxCheckPages = 20;
    internal const int MaxFilePages = 30;
    internal const int MaxConsecutiveComponentErrors = 3;
    internal const string PaginationCapError = "GitHub pagination exceeded the safety cap.";
    internal const string RequestBudgetError = "GitHub refresh exceeded the request budget.";
    internal const string ComponentErrorCapError = "GitHub refresh stopped after repeated component errors.";
    internal static readonly TimeSpan FailureBackoffDelay = TimeSpan.FromSeconds(60);

    internal readonly record struct ParsedPage<T>(IReadOnlyList<T> Items, int RawCount);

    private async Task<(IReadOnlyList<T> Items, bool Truncated, bool BudgetHit)> FetchPagesAsync<T>(
        string firstPageUrl,
        int perPage,
        int maxPages,
        Func<string, ParsedPage<T>> parse,
        string? credential,
        RefreshBudget budget,
        CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 1; page <= maxPages; page++)
        {
            if (!budget.TryTake())
                return (all, true, true);

            var url = page == 1 ? firstPageUrl : firstPageUrl + "&page=" + page;
            var json = await GetCachedAsync(url, credential, ct).ConfigureAwait(false);
            var parsed = parse(json);
            all.AddRange(parsed.Items);
            // A filtered item must not look like the last page. GitHub's page size is the raw array length.
            if (parsed.RawCount < perPage)
                return (all, false, false);
        }

        return (all, true, false);
    }

    private bool TryFresh(string key, DateTimeOffset now, out GitHubReadSnapshot snapshot)
    {
        if (cache.TryGetValue(key, out var existing) && existing.ExpiresAt > now)
        {
            snapshot = existing.Snapshot with
            {
                Cache = Meta(existing, now, stale: existing.Negative || existing.Snapshot.Cache.Stale, error: existing.Snapshot.Cache.Error)
            };
            return true;
        }

        snapshot = null!;
        return false;
    }

    private async Task<FetchResult> FetchAsync(string key, CancellationToken ct)
    {
        var credential = await client.ResolveCredentialAsync(ct).ConfigureAwait(false);
        var budget = new RefreshBudget(Math.Max(1, options.GitHubMaxRequestsPerRefresh));
        var parts = key.Split('/');
        var owner = parts[0];
        var repo = parts[1];
        var pullsPage = await FetchPagesAsync(
            $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls?state=open&per_page={PullsPerPage}",
            PullsPerPage, MaxPullPages, ParsePulls, credential, budget, ct).ConfigureAwait(false);

        var pulls = pullsPage.Items;
        var checks = new List<GitHubCheckSummary>();
        var locks = new List<GitHubPathLock>();
        string? partialError = pullsPage.BudgetHit ? RequestBudgetError
            : pullsPage.Truncated ? PaginationCapError : null;
        var componentErrors = 0;
        foreach (var pull in pulls)
        {
            if (budget.Exhausted)
            {
                partialError ??= RequestBudgetError;
                break;
            }

            if (!string.IsNullOrWhiteSpace(pull.HeadSha))
            {
                try
                {
                    var checkPage = await FetchPagesAsync(
                        $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(pull.HeadSha)}/check-runs?per_page={ChecksPerPage}",
                        ChecksPerPage, MaxCheckPages, json => ParseChecks(json, pull.HeadSha), credential, budget, ct).ConfigureAwait(false);
                    checks.AddRange(checkPage.Items);
                    if (checkPage.BudgetHit)
                        partialError ??= RequestBudgetError;
                    else if (checkPage.Truncated)
                        partialError ??= PaginationCapError;
                }
                catch (GitHubReadException ex) when (IsGitHubCooldown(ex))
                {
                    throw;
                }
                catch (Exception ex) when (ex is GitHubReadException or HttpRequestException or JsonException)
                {
                    partialError ??= PublicError(ex);
                    logger.LogWarning("GitHub check read failed for {Repo}#{Number}: {Error}", key, pull.Number, PublicError(ex));
                    if (ShouldStopComponentLoop(ex, ref componentErrors))
                    {
                        partialError ??= ComponentErrorCapError;
                        break;
                    }
                }
            }

            if (budget.Exhausted)
            {
                partialError ??= RequestBudgetError;
                break;
            }

            try
            {
                var filesPage = await FetchPagesAsync(
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/{pull.Number}/files?per_page={FilesPerPage}",
                    FilesPerPage, MaxFilePages, json => ParseFiles(json, pull), credential, budget, ct).ConfigureAwait(false);
                locks.AddRange(filesPage.Items);
                if (filesPage.BudgetHit)
                    partialError ??= RequestBudgetError;
                else if (filesPage.Truncated)
                    partialError ??= PaginationCapError;
            }
            catch (GitHubReadException ex) when (IsGitHubCooldown(ex))
            {
                throw;
            }
            catch (Exception ex) when (ex is GitHubReadException or HttpRequestException or JsonException)
            {
                partialError ??= PublicError(ex);
                logger.LogWarning("GitHub path-lock read failed for {Repo}#{Number}: {Error}", key, pull.Number, PublicError(ex));
                if (ShouldStopComponentLoop(ex, ref componentErrors))
                {
                    partialError ??= ComponentErrorCapError;
                    break;
                }
            }
        }

        var complete = partialError is null;
        var snapshot = new GitHubReadSnapshot(owner, repo,
            new GitHubCacheMeta(default, default, !complete, 0, partialError),
            pulls, checks, locks);
        return new FetchResult(new CacheEntry(snapshot, default, default, Negative: false), complete, partialError);
    }

    public Task<GitHubPullStatus> GetPullAsync(string owner, string repo, int number, CancellationToken ct) =>
        GetPullAsync(owner, repo, number, new RefreshBudget(Math.Max(1, options.GitHubMaxRequestsPerRefresh)), ct);

    /// <summary>Returns a still-fresh cached pull status. Never contacts GitHub.</summary>
    public bool TryGetFreshPull(string owner, string repo, int number, out GitHubPullStatus? status)
    {
        status = null;
        var key = Normalize(owner, repo) + "#" + number;
        if (!pullCache.TryGetValue(key, out var hit) || hit.ExpiresAt <= clock.GetUtcNow())
            return false;
        status = hit.Status;
        return true;
    }

    // Display fallback only. Dispatch and check gates still require fresh observations.
    internal string? LastKnownPullState(FleetPullLink link)
    {
        var key = Normalize(link.Owner, link.Repo);
        if (pullCache.TryGetValue(key + "#" + link.Number, out var hit)) return hit.Status.State;
        return cache.TryGetValue(key, out var entry)
            ? entry.Snapshot.Pulls.FirstOrDefault(p => p.Number == link.Number)?.State : null;
    }

    /// <summary>Refreshes one pull in the background. Failures stay in the cache path.</summary>
    public void RefreshPullInBackground(string owner, string repo, int number)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await GetPullAsync(owner, repo, number, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug("Background GitHub pull refresh for {Owner}/{Repo}#{Number} did not finish: {Error}",
                    owner, repo, number, PublicError(ex));
            }
        });
    }

    public async Task<IReadOnlyDictionary<int, GitHubPullStatus>> GetPullStatusesAsync(
        string owner, string repo, IEnumerable<int> numbers, CancellationToken ct)
    {
        var result = new Dictionary<int, GitHubPullStatus>();
        var budget = new RefreshBudget(Math.Max(1, options.GitHubMaxRequestsPerRefresh));
        foreach (var number in numbers.Where(n => n > 0).Distinct())
        {
            try
            {
                result[number] = await GetPullAsync(owner, repo, number, budget, ct).ConfigureAwait(false);
            }
            catch (GitHubReadException ex) when (ex.Message == RequestBudgetError)
            {
                break;
            }
            catch (GitHubReadException ex) when (IsGitHubCooldown(ex))
            {
                logger.LogWarning("GitHub pull reads paused for {Owner}/{Repo} after a rate-limit response: {Error}",
                    owner, repo, PublicError(ex));
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("GitHub pull {Owner}/{Repo}#{Number} was skipped: {Error}", owner, repo, number, PublicError(ex));
            }
        }
        return result;
    }

    private async Task<GitHubPullStatus> GetPullAsync(
        string owner, string repo, int number, RefreshBudget budget, CancellationToken ct)
    {
        await allowlist.EnsureApprovedAsync(owner, repo, ct).ConfigureAwait(false);
        var key = Normalize(owner, repo) + "#" + number;
        var now = clock.GetUtcNow();
        if (pullCache.TryGetValue(key, out var hit) && hit.ExpiresAt > now)
            return hit.Status;
        ThrowIfPullCooldown(now);

        try
        {
            var credential = await client.ResolveCredentialAsync(ct).ConfigureAwait(false);
            if (!budget.TryTake())
                throw new GitHubReadException(RequestBudgetError, 429);
            var pullUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/{number}";
            var json = await GetCachedAsync(pullUrl, credential, ct).ConfigureAwait(false);
            var pull = ParsePull(json);
            string? checks = null;
            string? failedCheck = null;
            if (!string.IsNullOrWhiteSpace(pull.HeadSha))
            {
                var checkPage = await FetchPagesAsync(
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(pull.HeadSha)}/check-runs?per_page={ChecksPerPage}",
                    ChecksPerPage, MaxCheckPages, body => ParseChecks(body, pull.HeadSha), credential, budget, ct).ConfigureAwait(false);
                var runs = checkPage.Items;
                if (runs.FirstOrDefault(c => c.Conclusion is "failure" or "cancelled" or "timed_out" or "action_required") is { } failed)
                {
                    failedCheck = failed.Name;
                    checks = "fail";
                }
                else if (checkPage.Truncated || checkPage.BudgetHit)
                    checks = null;
                else if (runs.Count > 0 && runs.All(c => c.Conclusion is "success" or "neutral" or "skipped"))
                    checks = "pass";
                else if (runs.Count > 0)
                    checks = "pending";
            }

            var state = pull.State is "closed" or "merged"
                ? pull.State
                : pull.Draft ? "draft" : "open";
            var status = new GitHubPullStatus(pull, checks, state) { FailedCheck = failedCheck };
            pullCache[key] = new PullCacheEntry(status, now + options.GitHubCacheTtl);
            return status;
        }
        catch (GitHubReadException ex) when (ex.Message != RequestBudgetError && IsGitHubCooldown(ex))
        {
            RememberPullCooldown(ex);
            throw;
        }
    }

    private void ThrowIfPullCooldown(DateTimeOffset now)
    {
        lock (pullCooldownLock)
        {
            if (pullCooldownUntil <= now)
                return;
            throw new GitHubReadException(
                pullCooldownError ?? "GitHub rate limit or permission error.",
                pullCooldownStatus,
                pullCooldownRetryAfter ?? (pullCooldownUntil - now),
                rateLimited: true);
        }
    }

    private void RememberPullCooldown(GitHubReadException ex)
    {
        var delay = RetryDelay(ex);
        lock (pullCooldownLock)
        {
            pullCooldownUntil = clock.GetUtcNow() + delay;
            pullCooldownError = PublicError(ex);
            pullCooldownStatus = ex.StatusCode == 0 ? 429 : ex.StatusCode;
            pullCooldownRetryAfter = delay;
        }
    }

    private async Task<string> GetCachedAsync(string url, string? credential, CancellationToken ct)
    {
        urlCache.TryGetValue(url, out var cached);
        var response = await client.GetConditionalAsync(url, credential, cached?.ETag, ct).ConfigureAwait(false);
        if (response.NotModified && cached is not null)
            return cached.Body;
        if (response.NotModified)
        {
            response = await client.GetConditionalAsync(url, credential, null, ct).ConfigureAwait(false);
            if (response.NotModified)
                throw new GitHubReadException("GitHub returned 304 without a cached body.", 304);
        }
        urlCache[url] = new UrlCacheEntry(response.Body, response.ETag ?? cached?.ETag);
        return response.Body;
    }

    private CacheEntry StampComplete(GitHubReadSnapshot snapshot, DateTimeOffset now)
    {
        var expires = now + options.GitHubCacheTtl;
        var stamped = snapshot with { Cache = new GitHubCacheMeta(now, expires, false, 0, null) };
        return new CacheEntry(stamped, now, expires, Negative: false);
    }

    private GitHubReadSnapshot RetainStaleWithBackoff(
        string key, CacheEntry existing, DateTimeOffset now, string? error, TimeSpan retryAfter)
    {
        var retryAt = now + retryAfter;
        var stale = existing.Snapshot with { Cache = Meta(existing, now, stale: true, error: error) with { ExpiresAt = retryAt } };
        cache[key] = existing with { Snapshot = stale, ExpiresAt = retryAt };
        return stale;
    }

    private void StoreNegative(string key, GitHubReadSnapshot snapshot, DateTimeOffset now, string? error, TimeSpan retryAfter)
    {
        var expires = now + retryAfter;
        var stored = snapshot with { Cache = new GitHubCacheMeta(now, expires, true, 0, error) };
        cache[key] = new CacheEntry(stored, now, expires, Negative: true);
    }

    private TimeSpan RetryDelay(Exception ex)
    {
        if (ex is GitHubReadException { RetryAfter: TimeSpan retry } && retry > TimeSpan.Zero)
            return retry > GitHubHttpReadClient.MaxRateLimitCooldown
                ? GitHubHttpReadClient.MaxRateLimitCooldown
                : retry;
        if (ex is GitHubReadException limited && IsGitHubCooldown(limited))
            return GitHubHttpReadClient.FallbackRateLimitCooldown;
        return FailureBackoff();
    }

    private TimeSpan FailureBackoff() =>
        options.GitHubNegativeCacheTtl > FailureBackoffDelay
            ? options.GitHubNegativeCacheTtl
            : FailureBackoffDelay;

    private static bool ShouldStopComponentLoop(Exception ex, ref int componentErrors)
    {
        componentErrors++;
        return IsFatalComponentError(ex) || componentErrors >= MaxConsecutiveComponentErrors;
    }

    private static bool IsFatalComponentError(Exception ex) =>
        ex is GitHubReadException { StatusCode: 401 or 403 };

    private static bool IsGitHubCooldown(GitHubReadException ex) =>
        ex.RateLimited
        || ex.StatusCode == 429
        || ex.RetryAfter is TimeSpan retry && retry > TimeSpan.Zero;

    private GateSlot RentGate(string key)
    {
        lock (gateLock)
        {
            EvictIdleGatesUnlocked();
            if (!refreshGates.TryGetValue(key, out var slot))
            {
                if (refreshGates.Count >= Math.Max(1, options.GitHubMaxRefreshGates))
                    throw new GitHubReadException("GitHub refresh capacity is busy.", 503);
                slot = new GateSlot();
                refreshGates[key] = slot;
            }

            slot.Refs++;
            slot.LastUsed = clock.GetUtcNow();
            return slot;
        }
    }

    private void ReturnGate(string key, GateSlot slot)
    {
        lock (gateLock)
        {
            slot.Refs--;
            slot.LastUsed = clock.GetUtcNow();
            if (slot.Refs == 0
                && refreshGates.TryGetValue(key, out var current)
                && ReferenceEquals(current, slot))
            {
                refreshGates.Remove(key);
                slot.Gate.Dispose();
            }
        }
    }

    private void EvictIdleGatesUnlocked()
    {
        foreach (var pair in refreshGates.ToArray())
        {
            if (pair.Value.Refs != 0)
                continue;
            refreshGates.Remove(pair.Key);
            pair.Value.Gate.Dispose();
        }
    }

    private static GitHubCacheMeta Meta(CacheEntry entry, DateTimeOffset now, bool stale, string? error) =>
        new(entry.CachedAt, entry.ExpiresAt, stale, Math.Max(0, (int)(now - entry.CachedAt).TotalSeconds), error);

    internal static ParsedPage<GitHubPullSummary> ParsePulls(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return new([], 0);
        var list = new List<GitHubPullSummary>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("number", out var numberEl) || !numberEl.TryGetInt32(out var number)) continue;
            var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? "" : "";
            var url = item.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
            var draft = item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
            var state = item.TryGetProperty("state", out var stateEl) ? stateEl.GetString() ?? "open" : "open";
            string? headRef = null, sha = null, user = null;
            if (item.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object)
            {
                headRef = head.TryGetProperty("ref", out var refEl) ? refEl.GetString() : null;
                sha = head.TryGetProperty("sha", out var shaEl) ? shaEl.GetString() : null;
            }
            if (item.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
                user = userEl.TryGetProperty("login", out var loginEl) ? loginEl.GetString() : null;
            list.Add(new GitHubPullSummary(number, title, headRef, sha, url, draft, user, state));
        }
        return new(list, doc.RootElement.GetArrayLength());
    }

    internal static GitHubPullSummary ParsePull(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement;
        var number = item.TryGetProperty("number", out var numberEl) && numberEl.TryGetInt32(out var parsed) ? parsed : 0;
        var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? "" : "";
        var url = item.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
        var draft = item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
        var state = item.TryGetProperty("state", out var stateEl) ? stateEl.GetString() ?? "open" : "open";
        string? headRef = null, sha = null, user = null;
        if (item.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object)
        {
            headRef = head.TryGetProperty("ref", out var refEl) ? refEl.GetString() : null;
            sha = head.TryGetProperty("sha", out var shaEl) ? shaEl.GetString() : null;
        }
        if (item.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
            user = userEl.TryGetProperty("login", out var loginEl) ? loginEl.GetString() : null;
        if (item.TryGetProperty("merged", out var merged) && merged.ValueKind == JsonValueKind.True
            || item.TryGetProperty("merged_at", out var mergedAt) && mergedAt.ValueKind == JsonValueKind.String)
            state = "merged";
        return new GitHubPullSummary(number, title, headRef, sha, url, draft, user, state);
    }

    internal static ParsedPage<GitHubCheckSummary> ParseChecks(string json, string sha)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("check_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return new([], 0);
        var list = new List<GitHubCheckSummary>();
        foreach (var run in runs.EnumerateArray())
        {
            var name = run.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "check" : "check";
            var status = run.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? "unknown" : "unknown";
            var conclusion = run.TryGetProperty("conclusion", out var concEl) && concEl.ValueKind == JsonValueKind.String
                ? concEl.GetString() : null;
            list.Add(new GitHubCheckSummary(name, status, conclusion, sha));
        }
        return new(list, runs.GetArrayLength());
    }

    internal static ParsedPage<GitHubPathLock> ParseFiles(string json, GitHubPullSummary pull)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return new([], 0);
        var list = new List<GitHubPathLock>();
        foreach (var file in doc.RootElement.EnumerateArray())
        {
            var path = file.TryGetProperty("filename", out var nameEl) ? nameEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(path)) continue;
            list.Add(new GitHubPathLock(path, pull.Number, pull.HeadRef, pull.User));
        }
        return new(list, doc.RootElement.GetArrayLength());
    }

    private static string Normalize(string owner, string repo)
    {
        var key = $"{owner?.Trim()}/{repo?.Trim()}";
        if (!OwnerRepo.IsMatch(key))
            throw new ValidationException("owner and repo must be GitHub names without slashes.");
        return key;
    }

    private static string PublicError(Exception ex) => ex switch
    {
        GitHubReadException gh => gh.Message,
        ValidationException v => v.Message,
        JsonException => "GitHub returned unreadable JSON.",
        HttpRequestException => "GitHub could not be reached.",
        _ => "GitHub read failed."
    };

    private sealed record CacheEntry(GitHubReadSnapshot Snapshot, DateTimeOffset CachedAt, DateTimeOffset ExpiresAt, bool Negative);
    private sealed record UrlCacheEntry(string Body, string? ETag);
    private sealed record PullCacheEntry(GitHubPullStatus Status, DateTimeOffset ExpiresAt);

    private sealed record FetchResult(CacheEntry Entry, bool Complete, string? Error);

    private sealed class GateSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Refs;
        public DateTimeOffset LastUsed;
    }

    private sealed class RefreshBudget(int limit)
    {
        public int Remaining { get; private set; } = limit;
        public bool Exhausted => Remaining <= 0;

        public bool TryTake()
        {
            if (Remaining <= 0)
                return false;
            Remaining--;
            return true;
        }
    }
}
