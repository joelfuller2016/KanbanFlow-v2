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
    string? User);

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

public interface IGitHubReadClient
{
    Task<string> GetAsync(string url, CancellationToken ct);
}

public sealed class GitHubHttpReadClient(IHttpClientFactory httpClientFactory) : IGitHubReadClient
{
    public async Task<string> GetAsync(string url, CancellationToken ct)
    {
        var token = await ResolveTokenAsync(ct).ConfigureAwait(false);
        using var client = httpClientFactory.CreateClient(nameof(GitHubHttpReadClient));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
            throw new GitHubReadException("GitHub rate limit or permission error.", (int)response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new GitHubReadException($"GitHub API returned {(int)response.StatusCode}.", (int)response.StatusCode);
        return body;
    }

    private static async Task<string?> ResolveTokenAsync(CancellationToken ct)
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
}

public sealed class GitHubReadException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class GitHubReadCache(
    IGitHubReadClient client,
    FleetWorkerOptions options,
    TimeProvider clock,
    ILogger<GitHubReadCache> logger)
{
    private static readonly Regex OwnerRepo = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
    private readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> refreshGates = new(StringComparer.OrdinalIgnoreCase);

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
        var now = clock.GetUtcNow();
        if (TryFresh(key, now, out var freshHit))
            return freshHit;

        var gate = refreshGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = clock.GetUtcNow();
            if (TryFresh(key, now, out freshHit))
                return freshHit;

            cache.TryGetValue(key, out var existing);
            try
            {
                var fetched = await FetchAsync(key, now, ct).ConfigureAwait(false);
                if (!fetched.Complete)
                {
                    logger.LogWarning("GitHub cached read was incomplete for {Repo}: {Error}", key, fetched.Error);
                    if (existing is not null)
                        return existing.Snapshot with { Cache = Meta(existing, now, stale: true, error: fetched.Error) };

                    return fetched.Entry.Snapshot with
                    {
                        Cache = new GitHubCacheMeta(now, now, true, 0, fetched.Error)
                    };
                }

                cache[key] = fetched.Entry;
                return fetched.Entry.Snapshot;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var error = PublicError(ex);
                logger.LogWarning("GitHub cached read failed for {Repo}: {Error}", key, error);
                if (existing is not null)
                    return existing.Snapshot with { Cache = Meta(existing, now, stale: true, error: error) };

                var parts = key.Split('/');
                return new GitHubReadSnapshot(parts[0], parts[1],
                    new GitHubCacheMeta(now, now, true, 0, error), [], [], []);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal const int PullsPerPage = 50;
    internal const int ChecksPerPage = 50;
    internal const int FilesPerPage = 100;
    internal const int MaxPullPages = 20;
    internal const int MaxCheckPages = 20;
    internal const int MaxFilePages = 30;
    internal const string PaginationCapError = "GitHub pagination exceeded the safety cap.";

    private async Task<(IReadOnlyList<T> Items, bool Truncated)> FetchPagesAsync<T>(
        string firstPageUrl,
        int perPage,
        int maxPages,
        Func<string, IReadOnlyList<T>> parse,
        CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 1; page <= maxPages; page++)
        {
            var url = page == 1 ? firstPageUrl : firstPageUrl + "&page=" + page;
            var json = await client.GetAsync(url, ct).ConfigureAwait(false);
            var items = parse(json);
            all.AddRange(items);
            if (items.Count < perPage)
                return (all, false);
        }

        return (all, true);
    }

    private bool TryFresh(string key, DateTimeOffset now, out GitHubReadSnapshot snapshot)
    {
        if (cache.TryGetValue(key, out var existing) && existing.ExpiresAt > now)
        {
            snapshot = existing.Snapshot with { Cache = Meta(existing, now, stale: false, error: existing.Snapshot.Cache.Error) };
            return true;
        }

        snapshot = null!;
        return false;
    }

    private async Task<FetchResult> FetchAsync(string key, DateTimeOffset now, CancellationToken ct)
    {
        var parts = key.Split('/');
        var owner = parts[0];
        var repo = parts[1];
        var pullsPage = await FetchPagesAsync(
            $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls?state=open&per_page={PullsPerPage}",
            PullsPerPage, MaxPullPages, ParsePulls, ct).ConfigureAwait(false);

        var pulls = pullsPage.Items;
        var checks = new List<GitHubCheckSummary>();
        var locks = new List<GitHubPathLock>();
        string? partialError = pullsPage.Truncated ? PaginationCapError : null;
        foreach (var pull in pulls)
        {
            if (!string.IsNullOrWhiteSpace(pull.HeadSha))
            {
                try
                {
                    var checkPage = await FetchPagesAsync(
                        $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{Uri.EscapeDataString(pull.HeadSha)}/check-runs?per_page={ChecksPerPage}",
                        ChecksPerPage, MaxCheckPages, json => ParseChecks(json, pull.HeadSha), ct).ConfigureAwait(false);
                    checks.AddRange(checkPage.Items);
                    if (checkPage.Truncated)
                        partialError ??= PaginationCapError;
                }
                catch (Exception ex) when (ex is GitHubReadException or HttpRequestException or JsonException)
                {
                    partialError ??= PublicError(ex);
                    logger.LogWarning("GitHub check read failed for {Repo}#{Number}: {Error}", key, pull.Number, PublicError(ex));
                }
            }

            try
            {
                var filesPage = await FetchPagesAsync(
                    $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/pulls/{pull.Number}/files?per_page={FilesPerPage}",
                    FilesPerPage, MaxFilePages, json => ParseFiles(json, pull), ct).ConfigureAwait(false);
                locks.AddRange(filesPage.Items);
                if (filesPage.Truncated)
                    partialError ??= PaginationCapError;
            }
            catch (Exception ex) when (ex is GitHubReadException or HttpRequestException or JsonException)
            {
                partialError ??= PublicError(ex);
                logger.LogWarning("GitHub path-lock read failed for {Repo}#{Number}: {Error}", key, pull.Number, PublicError(ex));
            }
        }

        var expires = now + options.GitHubCacheTtl;
        var complete = partialError is null;
        var snapshot = new GitHubReadSnapshot(owner, repo,
            new GitHubCacheMeta(now, complete ? expires : now, !complete, 0, partialError),
            pulls, checks, locks);
        return new FetchResult(new CacheEntry(snapshot, now, complete ? expires : now), complete, partialError);
    }

    private static GitHubCacheMeta Meta(CacheEntry entry, DateTimeOffset now, bool stale, string? error) =>
        new(entry.CachedAt, entry.ExpiresAt, stale, Math.Max(0, (int)(now - entry.CachedAt).TotalSeconds), error);

    internal static IReadOnlyList<GitHubPullSummary> ParsePulls(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<GitHubPullSummary>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("number", out var numberEl) || !numberEl.TryGetInt32(out var number)) continue;
            var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? "" : "";
            var url = item.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
            var draft = item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
            string? headRef = null, sha = null, user = null;
            if (item.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object)
            {
                headRef = head.TryGetProperty("ref", out var refEl) ? refEl.GetString() : null;
                sha = head.TryGetProperty("sha", out var shaEl) ? shaEl.GetString() : null;
            }
            if (item.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
                user = userEl.TryGetProperty("login", out var loginEl) ? loginEl.GetString() : null;
            list.Add(new GitHubPullSummary(number, title, headRef, sha, url, draft, user));
        }
        return list;
    }

    internal static IReadOnlyList<GitHubCheckSummary> ParseChecks(string json, string sha)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("check_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<GitHubCheckSummary>();
        foreach (var run in runs.EnumerateArray())
        {
            var name = run.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "check" : "check";
            var status = run.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? "unknown" : "unknown";
            var conclusion = run.TryGetProperty("conclusion", out var concEl) && concEl.ValueKind == JsonValueKind.String
                ? concEl.GetString() : null;
            list.Add(new GitHubCheckSummary(name, status, conclusion, sha));
        }
        return list;
    }

    internal static IReadOnlyList<GitHubPathLock> ParseFiles(string json, GitHubPullSummary pull)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<GitHubPathLock>();
        foreach (var file in doc.RootElement.EnumerateArray())
        {
            var path = file.TryGetProperty("filename", out var nameEl) ? nameEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || path.Length > 500) continue;
            list.Add(new GitHubPathLock(path, pull.Number, pull.HeadRef, pull.User));
        }
        return list;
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

    private sealed record CacheEntry(GitHubReadSnapshot Snapshot, DateTimeOffset CachedAt, DateTimeOffset ExpiresAt);

    private sealed record FetchResult(CacheEntry Entry, bool Complete, string? Error);
}
