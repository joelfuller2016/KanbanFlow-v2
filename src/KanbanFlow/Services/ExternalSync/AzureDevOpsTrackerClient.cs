using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Models;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Read-only Azure DevOps Boards client using Entra tokens from Azure CLI (<c>az</c>)
/// or an optional <c>KANBANFLOW_ADO_PAT</c> environment variable. Never sends outbound writes.
/// </summary>
public sealed partial class AzureDevOpsTrackerClient : IExternalTrackerClient
{
    private const string AzureDevOpsResourceId = "499b84ac-1321-427f-aa17-267ca6975798";
    private const string ApiVersion = "7.1";
    private const string CommentsApiVersion = "7.1-preview.4";
    private const int BatchSize = 200;
    private const int DetailFetchConcurrency = 4;

    private static readonly Regex ScriptOrStyleBlockRegex = new(
        @"<\s*(script|style)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ImgTagRegex = new(
        @"<\s*img\b([^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AnchorTagRegex = new(
        @"<\s*a\b([^>]*)>([\s\S]*?)<\s*/\s*a\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HrefAttrRegex = new(
        @"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AltAttrRegex = new(
        @"\balt\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AttachmentGuidRegex = new(
        @"/_apis/wit/attachments/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex InlineAttachmentUrlRegex = new(
        @"https?://[^\s\)""'<>]+/_apis/wit/attachments/([0-9a-fA-F-]{36})(?:[^\s\)""'<>]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex WorkItemUrlIdRegex = new(
        @"/_apis/wit/workItems/(\d+)(?:[/?#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex BreakTagRegex = new(
        @"<\s*br\s*/?\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex BlockEndTagRegex = new(
        @"<\s*/\s*(p|div|h[1-6]|tr|section|article|blockquote|pre|ul|ol|table)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ListItemOpenTagRegex = new(
        @"<\s*li\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AnyHtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ExcessiveNewlinesRegex = new(
        @"\n{3,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<AzureDevOpsTrackerClient> logger;

    public AzureDevOpsTrackerClient(
        IHttpClientFactory httpClientFactory,
        ILogger<AzureDevOpsTrackerClient> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
    }

    public ProjectSyncProvider Provider => ProjectSyncProvider.AzureDevOps;

    public async Task<IReadOnlyList<RemoteWorkItem>> FetchWorkItemsAsync(
        Project project,
        IReadOnlyCollection<int> trackedExternalNumbers,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(trackedExternalNumbers);

        var (orgUrl, orgSlug) = NormalizeOrganization(project.SyncOrganization);
        if (string.IsNullOrWhiteSpace(project.SyncProject))
            throw new ValidationException("Azure DevOps project name is required.");

        var adoProject = project.SyncProject.Trim();
        var authHeader = await ResolveAuthHeaderAsync(ct).ConfigureAwait(false);

        using var client = httpClientFactory.CreateClient(nameof(AzureDevOpsTrackerClient));
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var wiqlIds = await QueryWorkItemIdsAsync(client, authHeader, orgUrl, adoProject, project.SyncAssigneeFilter, ct).ConfigureAwait(false);
        var queryIdSet = wiqlIds.ToHashSet();
        var allIds = queryIdSet.Union(trackedExternalNumbers.Where(id => id > 0)).ToList();

        if (allIds.Count == 0)
            return [];

        var repoExternalId = $"ado:{orgSlug.ToLowerInvariant()}/{adoProject.ToLowerInvariant()}";
        var encodedProject = Uri.EscapeDataString(adoProject);
        var rawItems = new List<RawBatchWorkItem>(allIds.Count);

        foreach (var chunk in allIds.Chunk(BatchSize))
        {
            var payload = await FetchWorkItemsBatchPayloadAsync(client, authHeader, orgUrl, encodedProject, chunk, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("value", out var items) || items.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id) || id <= 0)
                    continue;
                if (!item.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
                    continue;

                var explicitAttachments = new List<RemoteAttachmentRef>();
                var relatedLinks = new List<RemoteRelatedLink>();
                ExtractRelations(item, orgUrl, encodedProject, explicitAttachments, relatedLinks);

                var rawDescription = ReadString(fields, "System.Description");
                var rawReproSteps = ReadString(fields, "Microsoft.VSTS.TCM.ReproSteps");
                var rawSystemInfo = ReadString(fields, "Microsoft.VSTS.TCM.SystemInfo");
                var rawAcceptanceCriteria = ReadString(fields, "Microsoft.VSTS.Common.AcceptanceCriteria");

                var metadata = new RemoteWorkItemMetadata(
                    Reason: ReadString(fields, "System.Reason"),
                    Severity: ReadString(fields, "Microsoft.VSTS.Common.Severity"),
                    BoardColumn: ReadString(fields, "System.BoardColumn"),
                    CreatedBy: ReadIdentity(fields, "System.CreatedBy"),
                    CreatedAtUtc: ReadUtcDateTime(fields, "System.CreatedDate"),
                    ChangedBy: ReadIdentity(fields, "System.ChangedBy"),
                    ActivatedBy: ReadIdentity(fields, "Microsoft.VSTS.Common.ActivatedBy"),
                    ActivatedAtUtc: ReadUtcDateTime(fields, "Microsoft.VSTS.Common.ActivatedDate"),
                    RawDescriptionHtml: rawDescription,
                    RawReproStepsHtml: rawReproSteps,
                    RawSystemInfoHtml: rawSystemInfo,
                    RawAcceptanceCriteriaHtml: rawAcceptanceCriteria);

                rawItems.Add(new RawBatchWorkItem(
                    Id: id,
                    Title: ReadString(fields, "System.Title") ?? $"Work Item #{id}",
                    WorkItemType: ReadString(fields, "System.WorkItemType"),
                    RemoteState: ReadString(fields, "System.State") ?? "New",
                    AreaPath: ReadString(fields, "System.AreaPath"),
                    IterationPath: ReadString(fields, "System.IterationPath"),
                    Tags: ReadString(fields, "System.Tags"),
                    Assignee: ReadIdentity(fields, "System.AssignedTo"),
                    PriorityValue: ReadInt(fields, "Microsoft.VSTS.Common.Priority"),
                    ChangedAtUtc: ReadUtcDateTime(fields, "System.ChangedDate"),
                    WebUrl: $"{orgUrl}/{encodedProject}/_workitems/edit/{id}",
                    Metadata: metadata,
                    ExplicitAttachments: explicitAttachments,
                    RelatedLinks: relatedLinks));
            }
        }

        // Pull comments and full revision history concurrently per work item.
        var results = new RemoteWorkItem[rawItems.Count];
        using var gate = new SemaphoreSlim(DetailFetchConcurrency);
        var tasks = new Task[rawItems.Count];
        for (var i = 0; i < rawItems.Count; i++)
        {
            var idx = i;
            var raw = rawItems[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var comments = await FetchCommentsAsync(client, authHeader, orgUrl, encodedProject, raw.Id, ct).ConfigureAwait(false);
                    var history = await FetchUpdatesAsync(client, authHeader, orgUrl, encodedProject, raw.Id, ct).ConfigureAwait(false);
                    var allAttachments = CollectAllAttachments(raw, comments, orgUrl);

                    var descriptionMarkdown = BuildFullTicketMarkdown(
                        id: raw.Id,
                        workItemType: raw.WorkItemType,
                        remoteState: raw.RemoteState,
                        areaPath: raw.AreaPath,
                        iterationPath: raw.IterationPath,
                        tags: raw.Tags,
                        webUrl: raw.WebUrl,
                        metadata: raw.Metadata,
                        relatedLinks: raw.RelatedLinks,
                        resolveImageUrl: null,
                        orgRootUrl: orgUrl);

                    results[idx] = new RemoteWorkItem(
                        Provider: ExternalProvider.AzureDevOps,
                        ExternalNumber: raw.Id,
                        ExternalNodeId: $"ado:{orgSlug.ToLowerInvariant()}/{adoProject.ToLowerInvariant()}:{raw.Id}",
                        RepositoryExternalId: repoExternalId,
                        RepositoryOwner: orgSlug,
                        RepositoryName: adoProject,
                        Title: raw.Title,
                        Description: descriptionMarkdown,
                        WorkItemType: raw.WorkItemType,
                        RemoteState: raw.RemoteState,
                        MappedStatus: MapAzureState(raw.RemoteState),
                        MappedPriority: MapAzurePriority(raw.PriorityValue),
                        Assignee: raw.Assignee,
                        AreaPath: raw.AreaPath,
                        IterationPath: raw.IterationPath,
                        Tags: raw.Tags,
                        WebUrl: raw.WebUrl,
                        ChangedAtUtc: raw.ChangedAtUtc,
                        MatchesQuery: queryIdSet.Contains(raw.Id),
                        Metadata: raw.Metadata,
                        Attachments: allAttachments,
                        RelatedLinks: raw.RelatedLinks,
                        Comments: comments,
                        History: history);
                }
                finally
                {
                    gate.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        logger.LogInformation(
            "Fetched {FetchedCount} Azure DevOps work items ({MatchedCount} matching query) from {Org}/{Project}",
            results.Length, queryIdSet.Count, orgSlug, adoProject);

        return results;
    }

    public async Task<DownloadedAttachmentContent?> DownloadAttachmentAsync(
        Project project,
        RemoteAttachmentRef attachment,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(attachment);

        if (string.IsNullOrWhiteSpace(attachment.SourceUrl))
            return null;

        var (orgUrl, _) = NormalizeOrganization(project.SyncOrganization);
        var normalizedUrl = NormalizeRemoteAttachmentUrl(attachment.SourceUrl, orgUrl);
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var orgHost = new Uri(orgUrl).Host;
        var isAdoHost = string.Equals(uri.Host, orgHost, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "dev.azure.com", StringComparison.OrdinalIgnoreCase);
        if (!isAdoHost)
        {
            logger.LogWarning("Skipping non-Azure DevOps attachment URL host {Host} for {FileName}", uri.Host, attachment.FileName);
            return null;
        }

        var downloadUri = EnsureDownloadQuery(uri);
        var authHeader = await ResolveAuthHeaderAsync(ct).ConfigureAwait(false);

        var client = httpClientFactory.CreateClient(nameof(AzureDevOpsTrackerClient));
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            request.Headers.Authorization = authHeader;
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Failed to download ADO attachment {AttachmentId} ({FileName}): HTTP {StatusCode}",
                    attachment.ExternalAttachmentId, attachment.FileName, (int)response.StatusCode);
                response.Dispose();
                client.Dispose();
                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType ?? attachment.ContentType;
            return new DownloadedAttachmentContent(
                content: stream,
                contentType: contentType,
                fileName: attachment.FileName,
                owner: new CompositeDisposable(response, client));
        }
        catch
        {
            response?.Dispose();
            client.Dispose();
            throw;
        }
    }

    private async Task<string> FetchWorkItemsBatchPayloadAsync(
        HttpClient client,
        AuthenticationHeaderValue authHeader,
        string orgUrl,
        string encodedProject,
        int[] chunk,
        CancellationToken ct)
    {
        var batchUri = $"{orgUrl}/{encodedProject}/_apis/wit/workitemsbatch?api-version={ApiVersion}";
        using var request = new HttpRequestMessage(HttpMethod.Post, batchUri);
        request.Headers.Authorization = authHeader;
        request.Content = new StringContent(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["ids"] = chunk,
                ["$expand"] = "All",
                ["errorPolicy"] = "Omit"
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Azure DevOps workitemsbatch returned {(int)response.StatusCode}: {Truncate(payload, 300)}");
        }

        return payload;
    }

    private async Task<List<RemoteComment>> FetchCommentsAsync(
        HttpClient client,
        AuthenticationHeaderValue authHeader,
        string orgUrl,
        string encodedProject,
        int workItemId,
        CancellationToken ct)
    {
        var comments = new List<RemoteComment>();
        string? continuationToken = null;
        var pages = 0;

        do
        {
            var uri = $"{orgUrl}/{encodedProject}/_apis/wit/workItems/{workItemId}/comments?order=asc&api-version={CommentsApiVersion}";
            if (!string.IsNullOrWhiteSpace(continuationToken))
                uri += $"&continuationToken={Uri.EscapeDataString(continuationToken)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = authHeader;
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Azure DevOps comments endpoint returned {(int)response.StatusCode}: {Truncate(payload, 240)}");
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Could not load comments for ADO #{WorkItemId}: HTTP {StatusCode}", workItemId, (int)response.StatusCode);
                break;
            }

            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("comments", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in arr.EnumerateArray())
                {
                    if (entry.TryGetProperty("isDeleted", out var delProp)
                        && delProp.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    if (!entry.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var commentId) || commentId <= 0)
                        continue;

                    var author = ReadIdentity(entry, "createdBy") ?? "Azure DevOps";
                    var createdAt = ReadUtcDateTime(entry, "createdDate") ?? DateTime.UtcNow;
                    var rawText = ReadString(entry, "text") ?? string.Empty;
                    var renderedText = ReadString(entry, "renderedText");
                    var format = ReadString(entry, "format");
                    var isMarkdownFormat = string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase);

                    var rawHtmlForExtraction = string.IsNullOrWhiteSpace(renderedText) ? rawText : renderedText;
                    var markdown = isMarkdownFormat
                        ? ReplaceInlineAttachmentUrlsInMarkdown(rawText, orgUrl)
                        : ConvertHtmlToMarkdown(rawHtmlForExtraction, resolveImageUrl: null, orgRootUrl: orgUrl);

                    comments.Add(new RemoteComment(
                        ExternalCommentId: commentId,
                        Author: author,
                        CreatedAtUtc: createdAt,
                        BodyMarkdown: markdown,
                        BodyHtml: isMarkdownFormat ? null : rawHtmlForExtraction));
                }
            }

            continuationToken = ReadString(doc.RootElement, "continuationToken");
            pages++;
        }
        while (!string.IsNullOrWhiteSpace(continuationToken) && pages < 20);

        return comments;
    }

    private async Task<List<RemoteHistoryEntry>> FetchUpdatesAsync(
        HttpClient client,
        AuthenticationHeaderValue authHeader,
        string orgUrl,
        string encodedProject,
        int workItemId,
        CancellationToken ct)
    {
        var entries = new List<RemoteHistoryEntry>();
        var skip = 0;
        const int pageSize = 200;

        for (var page = 0; page < 20; page++)
        {
            var uri = $"{orgUrl}/{encodedProject}/_apis/wit/workItems/{workItemId}/updates?$top={pageSize}&$skip={skip}&api-version={ApiVersion}";
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = authHeader;
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Azure DevOps updates endpoint returned {(int)response.StatusCode}: {Truncate(payload, 240)}");
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Could not load history updates for ADO #{WorkItemId}: HTTP {StatusCode}", workItemId, (int)response.StatusCode);
                break;
            }

            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
                break;

            var count = arr.GetArrayLength();
            if (count == 0)
                break;

            foreach (var update in arr.EnumerateArray())
            {
                var parsed = ParseUpdateRevision(workItemId, update);
                if (parsed is not null)
                    entries.Add(parsed);
            }

            if (count < pageSize)
                break;

            skip += pageSize;
        }

        return entries;
    }

    internal static RemoteHistoryEntry? ParseUpdateRevision(int workItemId, JsonElement update)
    {
        if (!update.TryGetProperty("rev", out var revProp) || !revProp.TryGetInt32(out var rev) || rev <= 0)
            return null;

        var fieldsObj = update.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
        var hasFields = fieldsObj.ValueKind == JsonValueKind.Object;
        var hasRelations = update.TryGetProperty("relations", out var relObj) && relObj.ValueKind == JsonValueKind.Object;

        var before = new Dictionary<string, string?>(StringComparer.Ordinal);
        var after = new Dictionary<string, string?>(StringComparer.Ordinal);
        var summaryParts = new List<string>();

        if (hasFields)
        {
            ProcessMappedFieldDiff(fieldsObj, "System.State", "status", "adoState", "State",
                v => string.IsNullOrWhiteSpace(v) ? null : MapAzureState(v).ToString(), before, after, summaryParts);
            ProcessIdentityDiff(fieldsObj, "System.AssignedTo", "assignee", "Assignee", before, after, summaryParts);
            ProcessPriorityDiff(fieldsObj, "Microsoft.VSTS.Common.Priority", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "System.Title", "name", "Title", before, after, summaryParts, maxSummaryLength: 80);
            ProcessTextFieldDiff(fieldsObj, "System.BoardColumn", "boardColumn", "Column", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "System.AreaPath", "areaPath", "Area", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "System.IterationPath", "iterationPath", "Iteration", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "System.Tags", "tags", "Tags", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "Microsoft.VSTS.Common.Severity", "severity", "Severity", before, after, summaryParts);
            ProcessTextFieldDiff(fieldsObj, "System.Reason", "reason", "Reason", before, after, summaryParts);
            ProcessPresenceChange(fieldsObj, "System.Description", "Description", summaryParts);
            ProcessPresenceChange(fieldsObj, "Microsoft.VSTS.TCM.ReproSteps", "Repro Steps", summaryParts);
            ProcessPresenceChange(fieldsObj, "Microsoft.VSTS.TCM.SystemInfo", "System Info", summaryParts);
            ProcessPresenceChange(fieldsObj, "Microsoft.VSTS.Common.AcceptanceCriteria", "Acceptance Criteria", summaryParts);
        }

        if (hasRelations)
            ProcessRelationChanges(relObj, summaryParts);

        if (summaryParts.Count == 0)
            return null;

        var changedAt = ReadUtcDateTime(update, "revisedDate");
        if (hasFields && fieldsObj.TryGetProperty("System.ChangedDate", out var cdObj) && cdObj.ValueKind == JsonValueKind.Object)
        {
            var fieldChangedAt = ReadUtcDateTime(cdObj, "newValue");
            if (fieldChangedAt.HasValue && (changedAt is null || changedAt.Value.Year >= 9000))
                changedAt = fieldChangedAt.Value;
        }
        if (changedAt is null || changedAt.Value.Year >= 9000)
            changedAt = DateTime.UtcNow;

        var actor = ReadIdentity(update, "revisedBy");
        if (string.IsNullOrWhiteSpace(actor) && hasFields && fieldsObj.TryGetProperty("System.ChangedBy", out var cbObj) && cbObj.ValueKind == JsonValueKind.Object)
            actor = ExtractFieldIdentity(cbObj, "newValue");
        actor = string.IsNullOrWhiteSpace(actor) ? "Azure DevOps" : actor.Trim();

        var prefix = rev == 1 ? $"ADO rev #1 (Created)" : $"ADO rev #{rev}";
        var message = $"{prefix}: {string.Join("; ", summaryParts)}";

        var beforeJson = before.Count > 0 ? JsonSerializer.Serialize(before) : null;
        var afterJson = after.Count > 0 ? JsonSerializer.Serialize(after) : null;

        return new RemoteHistoryEntry(
            Revision: rev,
            EntityKey: $"ado:{workItemId}:rev:{rev}",
            Actor: actor,
            ChangedAtUtc: changedAt.Value,
            Message: message,
            BeforeJson: beforeJson,
            AfterJson: afterJson);
    }

    private static void ExtractRelations(
        JsonElement item,
        string orgUrl,
        string encodedProject,
        List<RemoteAttachmentRef> explicitAttachments,
        List<RemoteRelatedLink> relatedLinks)
    {
        if (!item.TryGetProperty("relations", out var rels) || rels.ValueKind != JsonValueKind.Array)
            return;

        foreach (var rel in rels.EnumerateArray())
        {
            var relType = ReadString(rel, "rel");
            var url = ReadString(rel, "url");
            if (string.IsNullOrWhiteSpace(relType) || string.IsNullOrWhiteSpace(url))
                continue;

            var attrs = rel.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
            var comment = attrs.ValueKind == JsonValueKind.Object ? ReadString(attrs, "comment") : null;

            if (string.Equals(relType, "AttachedFile", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = (attrs.ValueKind == JsonValueKind.Object ? ReadString(attrs, "name") : null)
                    ?? ExtractFileNameFromUrl(url)
                    ?? "attachment";
                long? sizeBytes = attrs.ValueKind == JsonValueKind.Object && attrs.TryGetProperty("resourceSize", out var sz) && sz.TryGetInt64(out var l)
                    ? l
                    : null;
                var guid = TryExtractAttachmentGuid(url) ?? BuildDeterministicIdFromUrl(url);
                explicitAttachments.Add(new RemoteAttachmentRef(
                    ExternalAttachmentId: guid,
                    SourceUrl: url,
                    FileName: fileName,
                    ContentType: TaskAttachmentStorage.GuessContentType(fileName),
                    SizeBytes: sizeBytes,
                    IsInline: false,
                    Comment: comment));
                continue;
            }

            var targetMatch = WorkItemUrlIdRegex.Match(url);
            if (targetMatch.Success && int.TryParse(targetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetId))
            {
                var label = MapRelationLabel(relType, attrs.ValueKind == JsonValueKind.Object ? ReadString(attrs, "name") : null);
                var targetUrl = $"{orgUrl}/{encodedProject}/_workitems/edit/{targetId}";
                relatedLinks.Add(new RemoteRelatedLink(label, targetId, targetUrl, comment));
            }
        }
    }

    private static List<RemoteAttachmentRef> CollectAllAttachments(
        RawBatchWorkItem raw,
        IReadOnlyList<RemoteComment> comments,
        string orgUrl)
    {
        var byExternalId = new Dictionary<string, RemoteAttachmentRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var att in raw.ExplicitAttachments)
            byExternalId[att.ExternalAttachmentId] = att;

        void AddInlineFromText(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return;

            foreach (var img in ExtractInlineAttachmentRefs(content, orgUrl))
            {
                if (!byExternalId.ContainsKey(img.ExternalAttachmentId))
                    byExternalId[img.ExternalAttachmentId] = img;
            }
        }

        AddInlineFromText(raw.Metadata.RawDescriptionHtml);
        AddInlineFromText(raw.Metadata.RawReproStepsHtml);
        AddInlineFromText(raw.Metadata.RawSystemInfoHtml);
        AddInlineFromText(raw.Metadata.RawAcceptanceCriteriaHtml);

        foreach (var comment in comments)
            AddInlineFromText(comment.BodyHtml ?? comment.BodyMarkdown);

        return [.. byExternalId.Values];
    }

    internal static List<RemoteAttachmentRef> ExtractInlineAttachmentRefs(string content, string orgRootUrl)
    {
        var list = new List<RemoteAttachmentRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in ImgTagRegex.Matches(content))
        {
            var attrs = match.Groups[1].Value;
            var rawSrc = ExtractAttr(SrcAttrRegex, attrs);
            if (string.IsNullOrWhiteSpace(rawSrc))
                continue;

            var decodedSrc = WebUtility.HtmlDecode(rawSrc).Trim();
            var absoluteSrc = NormalizeRemoteAttachmentUrl(decodedSrc, orgRootUrl);
            var guid = TryExtractAttachmentGuid(absoluteSrc);
            if (string.IsNullOrWhiteSpace(guid) || !seen.Add(guid))
                continue;

            var rawAlt = ExtractAttr(AltAttrRegex, attrs);
            var fileName = ExtractFileNameFromUrl(absoluteSrc)
                ?? (string.IsNullOrWhiteSpace(rawAlt) ? null : WebUtility.HtmlDecode(rawAlt).Trim())
                ?? $"image-{guid[..Math.Min(8, guid.Length)]}.png";

            list.Add(new RemoteAttachmentRef(
                ExternalAttachmentId: guid,
                SourceUrl: absoluteSrc,
                FileName: fileName,
                ContentType: TaskAttachmentStorage.GuessContentType(fileName),
                SizeBytes: null,
                IsInline: true));
        }

        foreach (Match match in InlineAttachmentUrlRegex.Matches(content))
        {
            var decodedUrl = WebUtility.HtmlDecode(match.Value).Trim().TrimEnd(')', ']', '"', '\'');
            var guid = match.Groups[1].Value;
            if (!seen.Add(guid))
                continue;

            var fileName = ExtractFileNameFromUrl(decodedUrl) ?? $"image-{guid[..Math.Min(8, guid.Length)]}.png";
            list.Add(new RemoteAttachmentRef(
                ExternalAttachmentId: guid,
                SourceUrl: decodedUrl,
                FileName: fileName,
                ContentType: TaskAttachmentStorage.GuessContentType(fileName),
                SizeBytes: null,
                IsInline: true));
        }

        return list;
    }

    /// <summary>Validates and normalizes an Azure DevOps organization name or URL into a canonical HTTPS root and org slug.</summary>
    public static (string OrgUrl, string OrgSlug) NormalizeOrganization(string? organization)
    {
        if (string.IsNullOrWhiteSpace(organization))
            throw new ValidationException("Azure DevOps organization URL or name is required.");

        var candidate = organization.Trim().TrimEnd('/');
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            if (candidate.Contains('/', StringComparison.Ordinal))
                throw new ValidationException("Specify only the Azure DevOps organization name or https://dev.azure.com/{org} URL.");
            candidate = $"https://dev.azure.com/{candidate}";
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("Azure DevOps organization URL must use HTTPS.");
        }

        if (string.Equals(uri.Host, "dev.azure.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 1)
                throw new ValidationException("Azure DevOps organization URL must be https://dev.azure.com/{organization}.");
            var slug = Uri.UnescapeDataString(segments[0]);
            return ($"https://dev.azure.com/{Uri.EscapeDataString(slug)}", slug);
        }

        if (uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            var slug = uri.Host.Split('.')[0];
            if (string.IsNullOrWhiteSpace(slug))
                throw new ValidationException("Invalid visualstudio.com Azure DevOps host.");
            return ($"https://{uri.Host}", slug);
        }

        throw new ValidationException("Azure DevOps organization host must be dev.azure.com or *.visualstudio.com.");
    }

    /// <summary>Maps an Azure DevOps board state string onto a local <see cref="WorkStatus"/> column.</summary>
    public static WorkStatus MapAzureState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return WorkStatus.Backlog;

        return state.Trim().ToLowerInvariant() switch
        {
            "new" or "proposed" or "to do" or "todo" or "approved" or "committed" or "open" => WorkStatus.Todo,
            "active" or "in progress" or "doing" => WorkStatus.InProgress,
            "resolved" or "in review" or "ready for qa" or "qa" or "testing" => WorkStatus.Review,
            "closed" or "done" or "completed" => WorkStatus.Done,
            _ => WorkStatus.Backlog
        };
    }

    /// <summary>Maps an Azure DevOps numeric priority (1–4) onto a local <see cref="TaskPriority"/>.</summary>
    public static TaskPriority MapAzurePriority(int? priority) => priority switch
    {
        1 => TaskPriority.Critical,
        2 => TaskPriority.High,
        3 => TaskPriority.Medium,
        4 => TaskPriority.Low,
        _ => TaskPriority.Medium
    };

    /// <summary>Converts HTML field markup from Azure DevOps work items into clean readable Markdown (preserving inline images and links).</summary>
    public static string CleanHtmlToMarkdown(string? html) =>
        ConvertHtmlToMarkdown(html, resolveImageUrl: null, orgRootUrl: null);

    /// <summary>
    /// Converts HTML markup from Azure DevOps fields or comments into Markdown, resolving inline images
    /// through <paramref name="resolveImageUrl"/> when supplied.
    /// </summary>
    public static string ConvertHtmlToMarkdown(
        string? html,
        Func<string?, string, string>? resolveImageUrl = null,
        string? orgRootUrl = null)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = ScriptOrStyleBlockRegex.Replace(html, string.Empty);

        // Preserve inline <img> screenshots first (before stripping HTML tags or wrapping anchors).
        text = ImgTagRegex.Replace(text, match =>
        {
            var attrs = match.Groups[1].Value;
            var rawSrc = ExtractAttr(SrcAttrRegex, attrs);
            if (string.IsNullOrWhiteSpace(rawSrc))
                return string.Empty;

            var decodedSrc = NormalizeRemoteAttachmentUrl(WebUtility.HtmlDecode(rawSrc).Trim(), orgRootUrl);
            var rawAlt = ExtractAttr(AltAttrRegex, attrs);
            var alt = string.IsNullOrWhiteSpace(rawAlt)
                ? (ExtractFileNameFromUrl(decodedSrc) ?? "image")
                : WebUtility.HtmlDecode(rawAlt).Trim();
            alt = alt.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);

            var guid = TryExtractAttachmentGuid(decodedSrc);
            var targetUrl = resolveImageUrl is not null
                ? resolveImageUrl(guid, decodedSrc)
                : guid is not null
                    ? $"ado-att://{guid}"
                    : decodedSrc;

            return string.IsNullOrWhiteSpace(targetUrl) ? string.Empty : $"\n\n![{alt}]({targetUrl})\n\n";
        });

        // Convert <a href="...">label</a> to Markdown links.
        text = AnchorTagRegex.Replace(text, match =>
        {
            var attrs = match.Groups[1].Value;
            var rawHref = ExtractAttr(HrefAttrRegex, attrs);
            var inner = AnyHtmlTagRegex.Replace(match.Groups[2].Value, string.Empty);
            inner = WebUtility.HtmlDecode(inner).Trim();
            if (inner.StartsWith("![", StringComparison.Ordinal))
                return $"\n\n{inner}\n\n";
            if (string.IsNullOrWhiteSpace(rawHref))
                return inner;

            var href = WebUtility.HtmlDecode(rawHref).Trim();
            if (!(href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("/", StringComparison.Ordinal)))
            {
                return inner;
            }

            if (string.IsNullOrWhiteSpace(inner))
                inner = href;
            return $"[{inner}]({href})";
        });

        text = BreakTagRegex.Replace(text, "\n");
        text = BlockEndTagRegex.Replace(text, "\n");
        text = ListItemOpenTagRegex.Replace(text, "\n- ");
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = AnyHtmlTagRegex.Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');

        var lines = text
            .Split('\n')
            .Select(line => line.TrimEnd());
        var joined = string.Join('\n', lines).Trim();
        return ExcessiveNewlinesRegex.Replace(joined, "\n\n");
    }

    public static string ReplaceInlineAttachmentUrlsInMarkdown(
        string markdown,
        string? orgRootUrl,
        Func<string?, string, string>? resolveImageUrl = null)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        return InlineAttachmentUrlRegex.Replace(markdown, match =>
        {
            var rawUrl = WebUtility.HtmlDecode(match.Value);
            var absolute = NormalizeRemoteAttachmentUrl(rawUrl, orgRootUrl);
            var guid = match.Groups[1].Value;
            return resolveImageUrl is not null
                ? resolveImageUrl(guid, absolute)
                : $"ado-att://{guid}";
        });
    }

    /// <summary>Formats a complete task description with Azure DevOps metadata header and cleaned HTML body sections.</summary>
    public static string BuildDescriptionMarkdown(
        int id,
        string? workItemType,
        string remoteState,
        string? areaPath,
        string? iterationPath,
        string? tags,
        string webUrl,
        string? rawDescription,
        string? rawReproSteps,
        string? rawAcceptanceCriteria)
    {
        return BuildFullTicketMarkdown(
            id: id,
            workItemType: workItemType,
            remoteState: remoteState,
            areaPath: areaPath,
            iterationPath: iterationPath,
            tags: tags,
            webUrl: webUrl,
            metadata: new RemoteWorkItemMetadata(
                RawDescriptionHtml: rawDescription,
                RawReproStepsHtml: rawReproSteps,
                RawAcceptanceCriteriaHtml: rawAcceptanceCriteria),
            relatedLinks: null,
            resolveImageUrl: null,
            orgRootUrl: null);
    }

    /// <summary>
    /// Formats a full Azure DevOps ticket description including board metadata, related links,
    /// and converted HTML sections with resolved attachment image URLs.
    /// </summary>
    public static string BuildFullTicketMarkdown(
        int id,
        string? workItemType,
        string remoteState,
        string? areaPath,
        string? iterationPath,
        string? tags,
        string webUrl,
        RemoteWorkItemMetadata? metadata,
        IReadOnlyList<RemoteRelatedLink>? relatedLinks = null,
        Func<string?, string, string>? resolveImageUrl = null,
        string? orgRootUrl = null)
    {
        var sb = new StringBuilder();
        var typeLabel = string.IsNullOrWhiteSpace(workItemType) ? "Work Item" : workItemType.Trim();
        sb.Append($"**Azure DevOps:** [#{id}]({webUrl}) ({typeLabel}) · **State:** {remoteState}");

        if (!string.IsNullOrWhiteSpace(metadata?.Reason))
            sb.Append($" · **Reason:** {metadata.Reason.Trim()}");
        if (!string.IsNullOrWhiteSpace(metadata?.Severity))
            sb.Append($" · **Severity:** {metadata.Severity.Trim()}");
        if (!string.IsNullOrWhiteSpace(metadata?.BoardColumn))
            sb.Append($" · **Column:** `{metadata.BoardColumn.Trim()}`");
        if (!string.IsNullOrWhiteSpace(areaPath))
            sb.Append($" · **Area:** `{areaPath.Trim()}`");
        if (!string.IsNullOrWhiteSpace(iterationPath))
            sb.Append($" · **Iteration:** `{iterationPath.Trim()}`");
        if (!string.IsNullOrWhiteSpace(tags))
            sb.Append($" · **Tags:** {tags.Trim()}");

        var auditBits = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(metadata?.CreatedBy) || metadata?.CreatedAtUtc is not null)
            auditBits.Add(FormatActorTimestamp("Created", metadata?.CreatedBy, metadata?.CreatedAtUtc));
        if (!string.IsNullOrWhiteSpace(metadata?.ActivatedBy) || metadata?.ActivatedAtUtc is not null)
            auditBits.Add(FormatActorTimestamp("Activated", metadata?.ActivatedBy, metadata?.ActivatedAtUtc));
        if (!string.IsNullOrWhiteSpace(metadata?.ChangedBy))
            auditBits.Add($"**Changed By:** {metadata.ChangedBy.Trim()}");

        if (auditBits.Count > 0)
        {
            sb.AppendLine();
            sb.Append(string.Join(" · ", auditBits));
        }

        if (relatedLinks is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("### Related Work Items");
            foreach (var link in relatedLinks)
            {
                sb.Append($"- **{link.RelationshipLabel}:** [#{link.TargetWorkItemId}]({link.TargetUrl})");
                if (!string.IsNullOrWhiteSpace(link.Comment))
                    sb.Append($" — {link.Comment.Trim()}");
                sb.AppendLine();
            }
        }

        var description = ConvertHtmlToMarkdown(metadata?.RawDescriptionHtml, resolveImageUrl, orgRootUrl);
        var reproSteps = ConvertHtmlToMarkdown(metadata?.RawReproStepsHtml, resolveImageUrl, orgRootUrl);
        var systemInfo = ConvertHtmlToMarkdown(metadata?.RawSystemInfoHtml, resolveImageUrl, orgRootUrl);
        var acceptance = ConvertHtmlToMarkdown(metadata?.RawAcceptanceCriteriaHtml, resolveImageUrl, orgRootUrl);

        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(description);
        }

        if (!string.IsNullOrWhiteSpace(reproSteps))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("### Repro Steps");
            sb.Append(reproSteps);
        }

        if (!string.IsNullOrWhiteSpace(systemInfo))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("### System Info");
            sb.Append(systemInfo);
        }

        if (!string.IsNullOrWhiteSpace(acceptance))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("### Acceptance Criteria");
            sb.Append(acceptance);
        }

        return sb.ToString();
    }

    private static string FormatActorTimestamp(string label, string? actor, DateTime? timestamp)
    {
        var who = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim();
        var when = timestamp?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return (who, when) switch
        {
            (not null, not null) => $"**{label}:** {who} ({when} UTC)",
            (not null, null) => $"**{label}:** {who}",
            (null, not null) => $"**{label}:** {when} UTC",
            _ => string.Empty
        };
    }

    private static async Task<List<int>> QueryWorkItemIdsAsync(
        HttpClient client,
        AuthenticationHeaderValue authHeader,
        string orgUrl,
        string adoProject,
        string? assigneeFilter,
        CancellationToken ct)
    {
        var escapedProject = EscapeWiqlLiteral(adoProject);
        var wiqlBuilder = new StringBuilder();
        wiqlBuilder.Append($"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{escapedProject}' AND [System.State] <> 'Removed'");

        if (!string.IsNullOrWhiteSpace(assigneeFilter))
        {
            var trimmedAssignee = assigneeFilter.Trim();
            if (string.Equals(trimmedAssignee, "@Me", StringComparison.OrdinalIgnoreCase))
            {
                wiqlBuilder.Append(" AND [System.AssignedTo] = @Me");
            }
            else
            {
                wiqlBuilder.Append($" AND [System.AssignedTo] CONTAINS '{EscapeWiqlLiteral(trimmedAssignee)}'");
            }
        }

        wiqlBuilder.Append(" ORDER BY [System.ChangedDate] DESC");

        var wiqlUri = $"{orgUrl}/{Uri.EscapeDataString(adoProject)}/_apis/wit/wiql?api-version={ApiVersion}";
        using var request = new HttpRequestMessage(HttpMethod.Post, wiqlUri);
        request.Headers.Authorization = authHeader;
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { query = wiqlBuilder.ToString() }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Azure DevOps WIQL query returned {(int)response.StatusCode}: {Truncate(payload, 300)}");
        }

        using var doc = JsonDocument.Parse(payload);
        if (!doc.RootElement.TryGetProperty("workItems", out var workItems) || workItems.ValueKind != JsonValueKind.Array)
            return [];

        var ids = new List<int>();
        foreach (var item in workItems.EnumerateArray())
        {
            if (item.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id) && id > 0)
                ids.Add(id);
        }

        return ids;
    }

    private static async Task<AuthenticationHeaderValue> ResolveAuthHeaderAsync(CancellationToken ct)
    {
        var pat = Environment.GetEnvironmentVariable("KANBANFLOW_ADO_PAT");
        if (!string.IsNullOrWhiteSpace(pat))
        {
            var encoded = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{pat.Trim()}"));
            return new AuthenticationHeaderValue("Basic", encoded);
        }

        var tokenResult = await RunCliCommandAsync(
            OperatingSystem.IsWindows() ? "cmd.exe" : "az",
            OperatingSystem.IsWindows()
                ? $"/d /s /c \"az account get-access-token --resource {AzureDevOpsResourceId} --query accessToken -o tsv\""
                : $"account get-access-token --resource {AzureDevOpsResourceId} --query accessToken -o tsv",
            TimeSpan.FromSeconds(20),
            ct).ConfigureAwait(false);

        if (!tokenResult.Succeeded || string.IsNullOrWhiteSpace(tokenResult.Stdout))
        {
            var detail = string.IsNullOrWhiteSpace(tokenResult.Stderr) ? tokenResult.Stdout : tokenResult.Stderr;
            throw new InvalidOperationException(
                $"Azure CLI login required (run 'az login') or set KANBANFLOW_ADO_PAT. {Truncate(detail, 240)}".Trim());
        }

        return new AuthenticationHeaderValue("Bearer", tokenResult.Stdout.Trim());
    }

    internal static async Task<(bool Succeeded, string Stdout, string Stderr)> RunCliCommandAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi);
        if (process is null)
            return (false, string.Empty, $"Failed to start '{fileName}'.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode == 0, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best-effort cleanup */ }
            if (ct.IsCancellationRequested)
                throw;
            return (false, string.Empty, $"Timed out waiting for '{fileName}'.");
        }
    }

    private static void ProcessMappedFieldDiff(
        JsonElement fieldsObj,
        string adoField,
        string displayKey,
        string extraKey,
        string label,
        Func<string?, string?> mapper,
        Dictionary<string, string?> before,
        Dictionary<string, string?> after,
        List<string> summaryParts)
    {
        if (!fieldsObj.TryGetProperty(adoField, out var diff) || diff.ValueKind != JsonValueKind.Object)
            return;

        var oldVal = ExtractScalarString(diff, "oldValue");
        var newVal = ExtractScalarString(diff, "newValue");
        if (string.Equals(oldVal, newVal, StringComparison.Ordinal))
            return;

        before[displayKey] = mapper(oldVal);
        after[displayKey] = mapper(newVal);
        before[extraKey] = oldVal;
        after[extraKey] = newVal;
        summaryParts.Add(FormatTransition(label, oldVal, newVal));
    }

    private static void ProcessPriorityDiff(
        JsonElement fieldsObj,
        string adoField,
        Dictionary<string, string?> before,
        Dictionary<string, string?> after,
        List<string> summaryParts)
    {
        if (!fieldsObj.TryGetProperty(adoField, out var diff) || diff.ValueKind != JsonValueKind.Object)
            return;

        var oldInt = ExtractScalarInt(diff, "oldValue");
        var newInt = ExtractScalarInt(diff, "newValue");
        if (oldInt == newInt)
            return;

        before["priority"] = oldInt.HasValue ? MapAzurePriority(oldInt).ToString() : null;
        after["priority"] = newInt.HasValue ? MapAzurePriority(newInt).ToString() : null;
        summaryParts.Add(FormatTransition("Priority", oldInt?.ToString(CultureInfo.InvariantCulture), newInt?.ToString(CultureInfo.InvariantCulture)));
    }

    private static void ProcessIdentityDiff(
        JsonElement fieldsObj,
        string adoField,
        string key,
        string label,
        Dictionary<string, string?> before,
        Dictionary<string, string?> after,
        List<string> summaryParts)
    {
        if (!fieldsObj.TryGetProperty(adoField, out var diff) || diff.ValueKind != JsonValueKind.Object)
            return;

        var oldVal = ExtractFieldIdentity(diff, "oldValue");
        var newVal = ExtractFieldIdentity(diff, "newValue");
        if (string.Equals(oldVal, newVal, StringComparison.Ordinal))
            return;

        before[key] = oldVal;
        after[key] = newVal;
        summaryParts.Add(FormatTransition(label, oldVal, newVal));
    }

    private static void ProcessTextFieldDiff(
        JsonElement fieldsObj,
        string adoField,
        string key,
        string label,
        Dictionary<string, string?> before,
        Dictionary<string, string?> after,
        List<string> summaryParts,
        int maxSummaryLength = 60)
    {
        if (!fieldsObj.TryGetProperty(adoField, out var diff) || diff.ValueKind != JsonValueKind.Object)
            return;

        var oldVal = ExtractScalarString(diff, "oldValue");
        var newVal = ExtractScalarString(diff, "newValue");
        if (string.Equals(oldVal, newVal, StringComparison.Ordinal))
            return;

        before[key] = oldVal;
        after[key] = newVal;
        summaryParts.Add(FormatTransition(label, Truncate(oldVal, maxSummaryLength), Truncate(newVal, maxSummaryLength)));
    }

    private static void ProcessPresenceChange(
        JsonElement fieldsObj,
        string adoField,
        string label,
        List<string> summaryParts)
    {
        if (!fieldsObj.TryGetProperty(adoField, out var diff) || diff.ValueKind != JsonValueKind.Object)
            return;

        var oldPresent = diff.TryGetProperty("oldValue", out var o) && o.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(o.GetString());
        var newPresent = diff.TryGetProperty("newValue", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString());
        if (!oldPresent && !newPresent)
            return;

        summaryParts.Add(oldPresent ? $"Updated {label}" : $"Added {label}");
    }

    private static void ProcessRelationChanges(JsonElement relObj, List<string> summaryParts)
    {
        if (relObj.TryGetProperty("added", out var added) && added.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in added.EnumerateArray())
            {
                var relType = ReadString(rel, "rel");
                var url = ReadString(rel, "url");
                if (string.Equals(relType, "AttachedFile", StringComparison.OrdinalIgnoreCase))
                {
                    var name = rel.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                        ? ReadString(attrs, "name")
                        : null;
                    summaryParts.Add($"Added attachment {name ?? "file"}");
                }
                else if (!string.IsNullOrWhiteSpace(url))
                {
                    var m = WorkItemUrlIdRegex.Match(url);
                    var label = MapRelationLabel(relType ?? "Related", null);
                    summaryParts.Add(m.Success ? $"Linked {label} #{m.Groups[1].Value}" : $"Added {label} link");
                }
            }
        }

        if (relObj.TryGetProperty("removed", out var removed) && removed.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in removed.EnumerateArray())
            {
                var relType = ReadString(rel, "rel");
                var url = ReadString(rel, "url");
                if (string.Equals(relType, "AttachedFile", StringComparison.OrdinalIgnoreCase))
                {
                    var name = rel.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                        ? ReadString(attrs, "name")
                        : null;
                    summaryParts.Add($"Removed attachment {name ?? "file"}");
                }
                else if (!string.IsNullOrWhiteSpace(url))
                {
                    var m = WorkItemUrlIdRegex.Match(url);
                    var label = MapRelationLabel(relType ?? "Related", null);
                    summaryParts.Add(m.Success ? $"Unlinked {label} #{m.Groups[1].Value}" : $"Removed {label} link");
                }
            }
        }
    }

    private static string FormatTransition(string label, string? oldVal, string? newVal) =>
        (string.IsNullOrWhiteSpace(oldVal), string.IsNullOrWhiteSpace(newVal)) switch
        {
            (true, false) => $"{label}: {newVal}",
            (false, true) => $"Cleared {label} (was {oldVal})",
            _ => $"{label} {oldVal} -> {newVal}"
        };

    private static string MapRelationLabel(string relType, string? explicitName)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName.Trim();

        return relType switch
        {
            "System.LinkTypes.Hierarchy-Reverse" => "Parent",
            "System.LinkTypes.Hierarchy-Forward" => "Child",
            "System.LinkTypes.Related" => "Related",
            "Microsoft.VSTS.Common.TestedBy-Reverse" => "Tested By",
            "Microsoft.VSTS.Common.TestedBy-Forward" => "Tests",
            "System.LinkTypes.Dependency-Forward" => "Successor",
            "System.LinkTypes.Dependency-Reverse" => "Predecessor",
            _ => relType.Split('.').LastOrDefault() ?? relType
        };
    }

    private static string? TryExtractAttachmentGuid(string url)
    {
        var m = AttachmentGuidRegex.Match(url);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static string BuildDeterministicIdFromUrl(string url)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(bytes[..16]).ToLowerInvariant();
    }

    private static string NormalizeRemoteAttachmentUrl(string url, string? orgRootUrl)
    {
        if (string.IsNullOrWhiteSpace(url))
            return url;

        if (url.StartsWith("/", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(orgRootUrl))
        {
            if (Uri.TryCreate(orgRootUrl, UriKind.Absolute, out var orgUri))
                return $"https://{orgUri.Host}{url}";
        }
        return url;
    }

    private static Uri EnsureDownloadQuery(Uri uri)
    {
        var text = uri.AbsoluteUri;
        if (text.Contains("download=true", StringComparison.OrdinalIgnoreCase))
            return uri;

        var sep = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        return new Uri($"{text}{sep}download=true&api-version={ApiVersion}");
    }

    private static string? ExtractAttr(Regex attrRegex, string attributesText)
    {
        var match = attrRegex.Match(attributesText);
        if (!match.Success)
            return null;

        for (var i = 1; i <= 3; i++)
        {
            if (match.Groups[i].Success)
                return match.Groups[i].Value;
        }
        return null;
    }

    private static string? ExtractFileNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0)
                    continue;
                var key = Uri.UnescapeDataString(pair[..eq]);
                if (string.Equals(key, "fileName", StringComparison.OrdinalIgnoreCase))
                {
                    var val = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                    if (!string.IsNullOrWhiteSpace(val))
                        return Path.GetFileName(val.Trim());
                }
            }
        }
        return null;
    }

    private static string EscapeWiqlLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static string? ReadString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static string? ExtractScalarString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? ExtractScalarInt(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
            return val;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static int? ReadInt(JsonElement obj, string propertyName) =>
        ExtractScalarInt(obj, propertyName);

    private static DateTime? ReadUtcDateTime(JsonElement obj, string propertyName)
    {
        var text = ReadString(obj, propertyName);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return DateTime.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var dt)
            ? dt
            : null;
    }

    private static string? ReadIdentity(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return null;

        return ReadIdentityElement(prop);
    }

    private static string? ExtractFieldIdentity(JsonElement diffObj, string propertyName)
    {
        if (!diffObj.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return null;

        return ReadIdentityElement(prop);
    }

    private static string? ReadIdentityElement(JsonElement prop)
    {
        if (prop.ValueKind == JsonValueKind.String)
            return string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim();

        if (prop.ValueKind == JsonValueKind.Object)
        {
            var displayName = ReadString(prop, "displayName");
            if (!string.IsNullOrWhiteSpace(displayName))
                return displayName.Trim();

            var name = ReadString(prop, "name");
            if (!string.IsNullOrWhiteSpace(name))
                return name.Trim();

            var uniqueName = ReadString(prop, "uniqueName");
            if (!string.IsNullOrWhiteSpace(uniqueName))
                return uniqueName.Trim();
        }

        return null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    private sealed record RawBatchWorkItem(
        int Id,
        string Title,
        string? WorkItemType,
        string RemoteState,
        string? AreaPath,
        string? IterationPath,
        string? Tags,
        string? Assignee,
        int? PriorityValue,
        DateTime? ChangedAtUtc,
        string WebUrl,
        RemoteWorkItemMetadata Metadata,
        IReadOnlyList<RemoteAttachmentRef> ExplicitAttachments,
        IReadOnlyList<RemoteRelatedLink> RelatedLinks);

    private sealed class CompositeDisposable(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
                item.Dispose();
        }
    }
}
