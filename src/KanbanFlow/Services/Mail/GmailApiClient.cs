using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Mail;

/// <summary>A Gmail API call failed. <see cref="Reason"/> is Gmail's error reason, such as <c>rateLimitExceeded</c>.</summary>
public sealed class GmailApiException(HttpStatusCode statusCode, string? reason, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? Reason { get; } = reason;
}

public sealed record GmailProfile(string EmailAddress, string? HistoryId);
public sealed record GmailMessageRef(string Id, string? ThreadId);
public sealed record GmailMessagePage(IReadOnlyList<GmailMessageRef> Messages, string? NextPageToken);
public sealed record GmailHistoryPage(IReadOnlyList<GmailMessageRef> MessagesAdded, string? HistoryId, string? NextPageToken,
    IReadOnlyList<GmailLabelChange>? LabelChanges = null);

/// <summary>A message whose labels changed, with all its labels after the change.</summary>
public sealed record GmailLabelChange(string Id, IReadOnlyList<string> LabelIds);
public sealed record GmailLabel(string Id, string Name);
public sealed record GmailRawMessage(string Id, string? ThreadId, IReadOnlyList<string> LabelIds, DateTime? InternalDateUtc, byte[] Raw);

/// <summary>
/// The read-only Gmail REST calls sync needs (KF-37): profile, labels, message listing, history and
/// one message in raw RFC 822 form. It never calls a method that changes the mailbox.
/// </summary>
public sealed class GmailApiClient(HttpClient http, Func<bool, CancellationToken, Task<string>> accessToken)
{
    public async Task<GmailProfile> GetProfileAsync(CancellationToken ct)
    {
        var profile = await GetAsync<ProfileDto>("profile", ct);
        return new GmailProfile(profile.EmailAddress ?? "", profile.HistoryId);
    }

    public async Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(CancellationToken ct)
    {
        var labels = await GetAsync<LabelsDto>("labels", ct);
        return (labels.Labels ?? []).Where(l => l.Id is not null).Select(l => new GmailLabel(l.Id!, l.Name ?? l.Id!)).ToList();
    }

    public async Task<GmailMessagePage> ListMessagesAsync(string query, string? pageToken, CancellationToken ct)
    {
        var path = $"messages?maxResults=500&includeSpamTrash=true&q={Uri.EscapeDataString(query)}"
            + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
        var page = await GetAsync<MessageListDto>(path, ct);
        return new GmailMessagePage((page.Messages ?? []).Where(m => m.Id is not null).Select(m => new GmailMessageRef(m.Id!, m.ThreadId)).ToList(),
            page.NextPageToken);
    }

    public async Task<GmailHistoryPage> ListHistoryAsync(string startHistoryId, string? pageToken, CancellationToken ct)
    {
        var path = $"history?maxResults=500&historyTypes=messageAdded&historyTypes=labelAdded&historyTypes=labelRemoved&startHistoryId={Uri.EscapeDataString(startHistoryId)}"
            + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
        var page = await GetAsync<HistoryListDto>(path, ct);
        var added = (page.History ?? []).SelectMany(h => h.MessagesAdded ?? [])
            .Select(a => a.Message).OfType<MessageRefDto>().Where(m => m.Id is not null)
            .Select(m => new GmailMessageRef(m.Id!, m.ThreadId)).ToList();
        // Each label record carries the message's labels after the change; the last one per message wins.
        var labels = (page.History ?? []).SelectMany(h => (h.LabelsAdded ?? []).Concat(h.LabelsRemoved ?? []))
            .Select(l => l.Message).OfType<MessageRefDto>().Where(m => m.Id is not null && m.LabelIds is not null)
            .Select(m => new GmailLabelChange(m.Id!, m.LabelIds!)).ToList();
        return new GmailHistoryPage(added, page.HistoryId, page.NextPageToken, labels);
    }

    public async Task<GmailRawMessage> GetRawMessageAsync(string id, CancellationToken ct)
    {
        var message = await GetAsync<RawMessageDto>($"messages/{Uri.EscapeDataString(id)}?format=raw", ct);
        if (string.IsNullOrEmpty(message.Raw))
            throw new GmailApiException(HttpStatusCode.OK, "emptyRaw", $"Gmail returned no content for message {id}.");
        DateTime? internalDate = long.TryParse(message.InternalDate, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
        return new GmailRawMessage(message.Id ?? id, message.ThreadId, message.LabelIds ?? [], internalDate, DecodeBase64Url(message.Raw));
    }

    public static byte[] DecodeBase64Url(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
        return Convert.FromBase64String(normalized);
    }

    private async Task<T> GetAsync<T>(string relative, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(GoogleMailOptions.GmailApiBase, relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(attempt > 0, ct));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                continue; // The access token expired mid-sync: get a fresh one once.
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw ToException(response.StatusCode, body);
            return JsonSerializer.Deserialize<T>(body)
                ?? throw new GmailApiException(response.StatusCode, "emptyResponse", "Gmail returned an empty response.");
        }
    }

    private static GmailApiException ToException(HttpStatusCode status, string body)
    {
        string? reason = null;
        var message = $"Gmail returned {(int)status} {status}.";
        try
        {
            var error = JsonSerializer.Deserialize<ErrorEnvelopeDto>(body)?.Error;
            reason = error?.Errors?.FirstOrDefault()?.Reason ?? error?.Status;
            if (!string.IsNullOrWhiteSpace(error?.Message)) message = $"Gmail returned {(int)status}: {error.Message}";
        }
        catch (JsonException)
        {
            // Not a Google error envelope; keep the status text.
        }
        return new GmailApiException(status, reason, message);
    }

    private sealed class ProfileDto
    {
        [JsonPropertyName("emailAddress")] public string? EmailAddress { get; set; }
        [JsonPropertyName("historyId")] public string? HistoryId { get; set; }
    }

    private sealed class LabelsDto
    {
        [JsonPropertyName("labels")] public List<LabelDto>? Labels { get; set; }
    }

    private sealed class LabelDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    private sealed class MessageListDto
    {
        [JsonPropertyName("messages")] public List<MessageRefDto>? Messages { get; set; }
        [JsonPropertyName("nextPageToken")] public string? NextPageToken { get; set; }
    }

    private sealed class MessageRefDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("threadId")] public string? ThreadId { get; set; }
        [JsonPropertyName("labelIds")] public List<string>? LabelIds { get; set; }
    }

    private sealed class HistoryListDto
    {
        [JsonPropertyName("history")] public List<HistoryDto>? History { get; set; }
        [JsonPropertyName("historyId")] public string? HistoryId { get; set; }
        [JsonPropertyName("nextPageToken")] public string? NextPageToken { get; set; }
    }

    private sealed class HistoryDto
    {
        [JsonPropertyName("messagesAdded")] public List<HistoryMessageDto>? MessagesAdded { get; set; }
        [JsonPropertyName("labelsAdded")] public List<HistoryMessageDto>? LabelsAdded { get; set; }
        [JsonPropertyName("labelsRemoved")] public List<HistoryMessageDto>? LabelsRemoved { get; set; }
    }

    private sealed class HistoryMessageDto
    {
        [JsonPropertyName("message")] public MessageRefDto? Message { get; set; }
    }

    private sealed class RawMessageDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("threadId")] public string? ThreadId { get; set; }
        [JsonPropertyName("labelIds")] public List<string>? LabelIds { get; set; }
        [JsonPropertyName("internalDate")] public string? InternalDate { get; set; }
        [JsonPropertyName("raw")] public string? Raw { get; set; }
    }

    private sealed class ErrorEnvelopeDto
    {
        [JsonPropertyName("error")] public ErrorDto? Error { get; set; }
    }

    private sealed class ErrorDto
    {
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("errors")] public List<ErrorItemDto>? Errors { get; set; }
    }

    private sealed class ErrorItemDto
    {
        [JsonPropertyName("reason")] public string? Reason { get; set; }
    }
}
