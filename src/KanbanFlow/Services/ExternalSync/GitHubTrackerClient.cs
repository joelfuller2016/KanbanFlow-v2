using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using KanbanFlow.Models;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Read-only GitHub Issues client supporting public or authenticated (<c>GITHUB_TOKEN</c> / <c>gh auth token</c>)
/// repositories without modifying GitHub issues.
/// </summary>
public sealed class GitHubTrackerClient : IExternalTrackerClient
{
    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<GitHubTrackerClient> logger;

    public GitHubTrackerClient(
        IHttpClientFactory httpClientFactory,
        ILogger<GitHubTrackerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
    }

    public ProjectSyncProvider Provider => ProjectSyncProvider.GitHub;

    public async Task<IReadOnlyList<RemoteWorkItem>> FetchWorkItemsAsync(
        Project project,
        IReadOnlyCollection<int> trackedExternalNumbers,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(trackedExternalNumbers);

        var (owner, repo) = NormalizeRepository(project.SyncOrganization, project.SyncProject);
        var token = await ResolveTokenAsync(ct);

        using var client = httpClientFactory.CreateClient(nameof(GitHubTrackerClient));
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/1.0");
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        var assignee = string.IsNullOrWhiteSpace(project.SyncAssigneeFilter)
            ? null
            : project.SyncAssigneeFilter.Trim();
        if (string.Equals(assignee, "@Me", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new ValidationException("GitHub '@Me' assignee filter requires GITHUB_TOKEN or 'gh auth login', or enter a GitHub username explicitly.");
            assignee = await FetchAuthenticatedLoginAsync(client, token, ct);
        }

        var url = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/issues?state=all&per_page=100";
        if (!string.IsNullOrWhiteSpace(assignee))
            url += $"&assignee={Uri.EscapeDataString(assignee)}";

        var issueJson = await GetJsonStringAsync(client, url, token, ct);
        var results = new List<RemoteWorkItem>();
        var seenNumbers = new HashSet<int>();
        var repoExternalId = $"gh:{owner.ToLowerInvariant()}/{repo.ToLowerInvariant()}";

        using (var doc = JsonDocument.Parse(issueJson))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("pull_request", out _))
                        continue;

                    var mapped = MapIssueElement(item, owner, repo, repoExternalId, matchesQuery: true);
                    if (mapped is not null)
                    {
                        results.Add(mapped);
                        seenNumbers.Add(mapped.ExternalNumber);
                    }
                }
            }
        }

        // Refresh previously tracked issues that fell outside the filter (closed or reassigned).
        foreach (var number in trackedExternalNumbers.Where(n => n > 0 && !seenNumbers.Contains(n)))
        {
            var singleUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/issues/{number}";
            try
            {
                var singleJson = await GetJsonStringAsync(client, singleUrl, token, ct);
                using var doc = JsonDocument.Parse(singleJson);
                if (!doc.RootElement.TryGetProperty("pull_request", out _))
                {
                    var mapped = MapIssueElement(doc.RootElement, owner, repo, repoExternalId, matchesQuery: false);
                    if (mapped is not null)
                        results.Add(mapped);
                }
            }
            catch (InvalidOperationException ex)
            {
                logger.LogDebug(ex, "Skipping missing GitHub issue #{Number} during refresh.", number);
            }
        }

        logger.LogInformation("Fetched {Count} GitHub issues from {Owner}/{Repo}", results.Count, owner, repo);
        return results;
    }

    private static RemoteWorkItem? MapIssueElement(
        JsonElement item,
        string owner,
        string repo,
        string repoExternalId,
        bool matchesQuery)
    {
        if (!item.TryGetProperty("number", out var numProp) || !numProp.TryGetInt32(out var number) || number <= 0)
            return null;

        var title = ReadString(item, "title") ?? $"Issue #{number}";
        var state = ReadString(item, "state") ?? "open";
        var body = ReadString(item, "body");
        var htmlUrl = ReadString(item, "html_url") ?? $"https://github.com/{owner}/{repo}/issues/{number}";
        var nodeId = ReadString(item, "node_id") ?? $"gh:{owner.ToLowerInvariant()}/{repo.ToLowerInvariant()}:{number}";

        string? assignee = null;
        if (item.TryGetProperty("assignee", out var assigneeObj) && assigneeObj.ValueKind == JsonValueKind.Object)
            assignee = ReadString(assigneeObj, "login");

        var labelNames = new List<string>();
        if (item.TryGetProperty("labels", out var labelsProp) && labelsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var label in labelsProp.EnumerateArray())
            {
                var name = ReadString(label, "name");
                if (!string.IsNullOrWhiteSpace(name))
                    labelNames.Add(name.Trim());
            }
        }

        DateTime? updatedAt = null;
        var updatedText = ReadString(item, "updated_at");
        if (!string.IsNullOrWhiteSpace(updatedText)
            && DateTime.TryParse(updatedText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedUpdated))
        {
            updatedAt = parsedUpdated;
        }

        var tagsText = labelNames.Count > 0 ? string.Join("; ", labelNames) : null;
        var header = $"**GitHub:** [#{number}]({htmlUrl}) · **State:** {state}";
        if (tagsText is not null)
            header += $" · **Labels:** {tagsText}";

        var description = string.IsNullOrWhiteSpace(body)
            ? header
            : $"{header}\n\n{body.Trim()}";

        return new RemoteWorkItem(
            Provider: ExternalProvider.GitHub,
            ExternalNumber: number,
            ExternalNodeId: nodeId,
            RepositoryExternalId: repoExternalId,
            RepositoryOwner: owner,
            RepositoryName: repo,
            Title: title,
            Description: description,
            WorkItemType: "Issue",
            RemoteState: state,
            MappedStatus: string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase) ? WorkStatus.Done : WorkStatus.Todo,
            MappedPriority: MapPriorityFromLabels(labelNames),
            Assignee: assignee,
            AreaPath: labelNames.FirstOrDefault(),
            IterationPath: null,
            Tags: tagsText,
            WebUrl: htmlUrl,
            ChangedAtUtc: updatedAt,
            MatchesQuery: matchesQuery);
    }

    private static TaskPriority MapPriorityFromLabels(IReadOnlyList<string> labels)
    {
        foreach (var label in labels)
        {
            var lower = label.ToLowerInvariant();
            if (lower is "p0" or "critical" or "priority:critical" or "urgent")
                return TaskPriority.Critical;
            if (lower is "p1" or "high" or "priority:high")
                return TaskPriority.High;
            if (lower is "p3" or "low" or "priority:low")
                return TaskPriority.Low;
        }
        return TaskPriority.Medium;
    }

    private static (string Owner, string Repo) NormalizeRepository(string? ownerOrOrg, string? repoOrProject)
    {
        if (string.IsNullOrWhiteSpace(ownerOrOrg))
            throw new ValidationException("GitHub owner/organization is required.");
        if (string.IsNullOrWhiteSpace(repoOrProject))
            throw new ValidationException("GitHub repository name is required.");

        var owner = ownerOrOrg.Trim().Trim('/');
        if (owner.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(owner, UriKind.Absolute, out var ownerUri)
            && ownerUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            owner = ownerUri.AbsolutePath.Trim('/');
        }

        var repo = repoOrProject.Trim().Trim('/');
        if (repo.StartsWith($"{owner}/", StringComparison.OrdinalIgnoreCase))
            repo = repo[(owner.Length + 1)..];
        if (owner.Contains('/', StringComparison.Ordinal) || repo.Contains('/', StringComparison.Ordinal))
            throw new ValidationException("Specify GitHub owner and repository name separately without slashes.");

        return (owner, repo);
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
                ct);
            return cli.Succeeded && !string.IsNullOrWhiteSpace(cli.Stdout) ? cli.Stdout.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> FetchAuthenticatedLoginAsync(HttpClient client, string token, CancellationToken ct)
    {
        var userJson = await GetJsonStringAsync(client, "https://api.github.com/user", token, ct);
        using var doc = JsonDocument.Parse(userJson);
        var login = ReadString(doc.RootElement, "login");
        if (string.IsNullOrWhiteSpace(login))
            throw new InvalidOperationException("Unable to determine GitHub login from /user response.");
        return login;
    }

    private static async Task<string> GetJsonStringAsync(HttpClient client, string url, string? token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub API returned {(int)resp.StatusCode}: {body[..Math.Min(body.Length, 250)]}");

        return body;
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public Task<DownloadedAttachmentContent?> DownloadAttachmentAsync(
        Project project,
        RemoteAttachmentRef attachment,
        CancellationToken ct) =>
        Task.FromResult<DownloadedAttachmentContent?>(null);
}
