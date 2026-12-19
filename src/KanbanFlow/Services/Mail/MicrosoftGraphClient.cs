using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// A Microsoft Graph call failed (KF-43). <see cref="Code"/> is Graph's error code, such as
/// <c>syncStateNotFound</c>; <see cref="RetryAfter"/> is the wait Graph asked for, when it asked.
/// </summary>
public sealed class GraphApiException(HttpStatusCode statusCode, string? code, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record GraphMailFolder(string Id, string DisplayName);

/// <summary>One entry of a delta page: an email in the folder, or one that left it (<see cref="Removed"/>).</summary>
public sealed record GraphMessageRef(string Id, string? ConversationId, string? InternetMessageId, string? WebLink, DateTime? ReceivedAtUtc,
    bool IsDraft, IReadOnlyList<string> Categories, bool Removed);

/// <summary>A page of a folder's delta round: either <see cref="NextLink"/> (more pages) or <see cref="DeltaLink"/> (the round is done).</summary>
public sealed record GraphDeltaPage(IReadOnlyList<GraphMessageRef> Messages, string? NextLink, string? DeltaLink);

/// <summary>
/// The read-only Microsoft Graph calls Microsoft 365 sync needs (KF-43): a folder, a page of the
/// folder's message delta, and one message's MIME source. Every call is a GET. Ids are immutable
/// (<c>Prefer: IdType="ImmutableId"</c>), so an email keeps its id when it moves between folders.
/// </summary>
public sealed class MicrosoftGraphClient(HttpClient http, Func<bool, CancellationToken, Task<string>> accessToken)
{
    /// <summary>Emails per delta page.</summary>
    public const int PageSize = 100;
    private const string DeltaSelect = "id,conversationId,internetMessageId,webLink,receivedDateTime,isDraft,categories";

    /// <summary>The first request of a folder's delta round. Later requests follow the links Graph returns.</summary>
    public static Uri InitialDeltaUri(string folder) =>
        new(MicrosoftMailOptions.GraphApiBase, $"mailFolders/{Uri.EscapeDataString(folder)}/messages/delta?$select={DeltaSelect}");

    public async Task<GraphMailFolder> GetFolderAsync(string folder, CancellationToken ct)
    {
        var dto = await GetJsonAsync<FolderDto>(new Uri(MicrosoftMailOptions.GraphApiBase,
            $"mailFolders/{Uri.EscapeDataString(folder)}?$select=id,displayName"), pageSize: false, ct);
        return new GraphMailFolder(dto.Id ?? folder, string.IsNullOrWhiteSpace(dto.DisplayName) ? folder : dto.DisplayName);
    }

    public async Task<GraphDeltaPage> GetDeltaPageAsync(Uri url, CancellationToken ct)
    {
        var page = await GetJsonAsync<DeltaPageDto>(RequireGraph(url), pageSize: true, ct);
        var messages = (page.Value ?? []).Where(m => !string.IsNullOrEmpty(m.Id)).Select(m => new GraphMessageRef(
            m.Id!,
            m.ConversationId,
            m.InternetMessageId,
            m.WebLink,
            DateTimeOffset.TryParse(m.ReceivedDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null,
            IsTrue(m.IsDraft),
            m.Categories ?? [],
            m.Removed is not null)).ToList();
        return new GraphDeltaPage(messages, page.NextLink, page.DeltaLink);
    }

    /// <summary>The email's MIME source (<c>GET /me/messages/{id}/$value</c>).</summary>
    public async Task<byte[]> GetMimeAsync(string messageId, CancellationToken ct)
    {
        using var response = await SendAsync(new Uri(MicrosoftMailOptions.GraphApiBase, $"messages/{Uri.EscapeDataString(messageId)}/$value"),
            pageSize: false, ct);
        var raw = await ReadBodyAsync(token => response.Content.ReadAsByteArrayAsync(token), ct);
        if (raw.Length == 0)
            throw new GraphApiException(HttpStatusCode.OK, "emptyMime", $"Microsoft 365 returned no content for message {messageId}.");
        return raw;
    }

    /// <summary>
    /// Refuses a link that does not point at Graph: the delta links come back from Graph and are kept
    /// in the account's sync state, and the bearer token must never go anywhere else.
    /// </summary>
    public static Uri RequireGraph(Uri url) => IsGraphUri(url) ? url
        : throw new MailSyncException("Microsoft 365 returned a link that does not point at Microsoft Graph. Try the sync again.");

    public static bool IsGraphUri(Uri? url) => url is { IsAbsoluteUri: true } && url.Scheme == Uri.UriSchemeHttps
        && string.Equals(url.Host, MicrosoftMailOptions.GraphApiBase.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How long a response body may take once its headers arrived. Responses are read with
    /// ResponseHeadersRead, which ends the HttpClient timeout at the headers, so the body needs its own.
    /// </summary>
    public static TimeSpan BodyTimeout { get; } = TimeSpan.FromSeconds(100);

    private static async Task<T> ReadBodyAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(BodyTimeout);
        try
        {
            return await read(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GraphApiException(HttpStatusCode.RequestTimeout, "bodyTimeout",
                $"Microsoft 365 stopped sending the response for {BodyTimeout.TotalSeconds:0} seconds.");
        }
    }

    private async Task<T> GetJsonAsync<T>(Uri url, bool pageSize, CancellationToken ct)
    {
        using var response = await SendAsync(url, pageSize, ct);
        var body = await ReadBodyAsync(token => response.Content.ReadAsStringAsync(token), ct);
        try
        {
            return JsonSerializer.Deserialize<T>(body)
                ?? throw new GraphApiException(response.StatusCode, "emptyResponse", "Microsoft 365 returned an empty response.");
        }
        catch (JsonException)
        {
            throw new GraphApiException(response.StatusCode, "invalidResponse", "Microsoft 365 returned a response that is not JSON.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, bool pageSize, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(attempt > 0, ct));
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
            if (pageSize) request.Headers.TryAddWithoutValidation("Prefer", $"odata.maxpagesize={PageSize}");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                continue; // The access token expired mid-sync: get a fresh one once.
            }
            if (response.IsSuccessStatusCode) return response;
            using (response)
                throw await ToExceptionAsync(response, ct);
        }
    }

    private static async Task<GraphApiException> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await ReadBodyAsync(token => response.Content.ReadAsStringAsync(token), ct);
        string? code = null;
        var message = $"Microsoft 365 returned {(int)response.StatusCode} {response.StatusCode}.";
        try
        {
            var error = JsonSerializer.Deserialize<ErrorEnvelopeDto>(body)?.Error;
            code = error?.Code;
            if (!string.IsNullOrWhiteSpace(error?.Message)) message = $"Microsoft 365 returned {(int)response.StatusCode}: {error.Message}";
        }
        catch (JsonException)
        {
            // Not a Graph error envelope; keep the status text.
        }
        TimeSpan? retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: TimeSpan delta } => delta,
            { Date: DateTimeOffset date } => date - DateTimeOffset.UtcNow,
            _ => null
        };
        return new GraphApiException(response.StatusCode, code, message, retryAfter is { } wait && wait < TimeSpan.Zero ? TimeSpan.Zero : retryAfter);
    }

    /// <summary>A Boolean property, also when it arrives as the text "true".</summary>
    private static bool IsTrue(JsonElement? value) => value is { } element && (element.ValueKind == JsonValueKind.True
        || (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out var parsed) && parsed));

    private sealed class FolderDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    }

    private sealed class DeltaPageDto
    {
        [JsonPropertyName("value")] public List<MessageDto>? Value { get; set; }
        [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; set; }
        [JsonPropertyName("@odata.deltaLink")] public string? DeltaLink { get; set; }
    }

    private sealed class MessageDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("conversationId")] public string? ConversationId { get; set; }
        [JsonPropertyName("internetMessageId")] public string? InternetMessageId { get; set; }
        [JsonPropertyName("webLink")] public string? WebLink { get; set; }
        [JsonPropertyName("receivedDateTime")] public string? ReceivedDateTime { get; set; }
        [JsonPropertyName("isDraft")] public JsonElement? IsDraft { get; set; }
        [JsonPropertyName("categories")] public List<string>? Categories { get; set; }
        [JsonPropertyName("@removed")] public JsonElement? Removed { get; set; }
    }

    private sealed class ErrorEnvelopeDto
    {
        [JsonPropertyName("error")] public ErrorDto? Error { get; set; }
    }

    private sealed class ErrorDto
    {
        [JsonPropertyName("code")] public string? Code { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}
