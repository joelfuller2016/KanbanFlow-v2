using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// A stand-in for Google's token endpoint and the Gmail REST API (test double: test project only).
/// It records every request so tests can prove sync only reads.
/// </summary>
internal sealed class FakeGoogle : HttpMessageHandler
{
    public sealed record StoredMessage(string ThreadId, string[] Labels, byte[] Raw, DateTimeOffset InternalDate);

    public List<(HttpMethod Method, Uri Uri, string? Body, string? Authorization)> Requests { get; } = [];
    public string ProfileEmail { get; set; } = "projects@example.com";
    public string ProfileHistoryId { get; set; } = "500";
    public string NextHistoryId { get; set; } = "600";
    public bool HistoryExpired { get; set; }
    public List<string> HistoryAdded { get; } = [];

    /// <summary>Label changes the history reports: the message and all its labels after the change.</summary>
    public List<(string Id, string[] Labels)> HistoryLabelChanges { get; } = [];
    public bool RefreshTokenRevoked { get; set; }
    public bool OmitRefreshTokenOnExchange { get; set; }
    public int PageSize { get; set; } = 2;
    public Dictionary<string, StoredMessage> Messages { get; } = new(StringComparer.Ordinal);
    public List<string> ListOrder { get; } = [];

    /// <summary>Message ids whose raw download fails with this status (every time, or a number of times).</summary>
    public Dictionary<string, (HttpStatusCode Status, int Times)> RawFailures { get; } = new(StringComparer.Ordinal);

    /// <summary>Called when a listing request arrives; a test can block here to hold a sync open.</summary>
    public Func<Task>? OnList { get; set; }

    public void Add(string id, string threadId, byte[] raw, DateTimeOffset? internalDate = null, params string[] labels)
    {
        Messages[id] = new StoredMessage(threadId, labels.Length == 0 ? ["INBOX"] : labels, raw, internalDate ?? SampleMail.BaseDate);
        ListOrder.Add(id);
    }

    public IEnumerable<(HttpMethod Method, Uri Uri)> GmailRequests =>
        Requests.Where(r => r.Uri.Host == "gmail.googleapis.com").Select(r => (r.Method, r.Uri));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
        var uri = request.RequestUri!;
        if (uri.Host == "oauth2.googleapis.com") return Token(body ?? "");
        if (uri.Host != "gmail.googleapis.com") return Json(HttpStatusCode.NotFound, new { });
        if (request.Headers.Authorization?.Parameter is not { Length: > 0 })
            return Json(HttpStatusCode.Unauthorized, new { error = new { message = "no token" } });

        var path = uri.AbsolutePath.Replace("/gmail/v1/users/me/", "");
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (path == "profile") return Json(HttpStatusCode.OK, new { emailAddress = ProfileEmail, historyId = ProfileHistoryId });
        if (path == "labels")
            return Json(HttpStatusCode.OK, new { labels = new[] { new { id = "INBOX", name = "INBOX" }, new { id = "SENT", name = "SENT" }, new { id = "Label_7", name = "Clients/Alpha" } } });
        if (path == "messages")
        {
            if (OnList is not null) await OnList();
            var start = int.TryParse(query["pageToken"], out var token) ? token : 0;
            var page = ListOrder.Skip(start).Take(PageSize).Select(id => new { id, threadId = Messages[id].ThreadId }).ToArray();
            var next = start + PageSize < ListOrder.Count ? (start + PageSize).ToString() : null;
            return Json(HttpStatusCode.OK, new { messages = page, nextPageToken = next, resultSizeEstimate = ListOrder.Count });
        }
        if (path == "history")
        {
            if (HistoryExpired)
                return Json(HttpStatusCode.NotFound, new { error = new { code = 404, message = "Requested entity was not found.", status = "NOT_FOUND" } });
            var added = HistoryAdded.Select(id => (object)new { messagesAdded = new[] { new { message = new { id, threadId = Messages.TryGetValue(id, out var m) ? m.ThreadId : "t" } } } });
            var relabeled = HistoryLabelChanges.Select(c => (object)new
            {
                labelsAdded = new[] { new { message = new { id = c.Id, threadId = Messages.TryGetValue(c.Id, out var m) ? m.ThreadId : "t", labelIds = c.Labels }, labelIds = c.Labels } }
            });
            return Json(HttpStatusCode.OK, new { history = added.Concat(relabeled).ToArray(), historyId = NextHistoryId });
        }
        if (path.StartsWith("messages/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["messages/".Length..]);
            if (RawFailures.TryGetValue(id, out var failure) && failure.Times != 0)
            {
                if (failure.Times > 0) RawFailures[id] = (failure.Status, failure.Times - 1);
                return Json(failure.Status, new { error = new { code = (int)failure.Status, message = "failure", errors = new[] { new { reason = failure.Status == HttpStatusCode.Forbidden ? "rateLimitExceeded" : "backendError" } } } });
            }
            if (!Messages.TryGetValue(id, out var message))
                return Json(HttpStatusCode.NotFound, new { error = new { code = 404, message = "Not Found" } });
            var raw = Convert.ToBase64String(message.Raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return Json(HttpStatusCode.OK, new { id, threadId = message.ThreadId, labelIds = message.Labels,
                internalDate = message.InternalDate.ToUnixTimeMilliseconds().ToString(), raw });
        }
        return Json(HttpStatusCode.NotFound, new { });
    }

    private HttpResponseMessage Token(string body)
    {
        var form = HttpUtility.ParseQueryString(body);
        if (form["grant_type"] == "refresh_token")
            return RefreshTokenRevoked
                ? Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "Token has been expired or revoked." })
                : Json(HttpStatusCode.OK, new { access_token = "access-from-refresh", expires_in = 3599, token_type = "Bearer" });
        if (form["grant_type"] == "authorization_code" && form["code"] == "good-code")
            return OmitRefreshTokenOnExchange
                ? Json(HttpStatusCode.OK, new { access_token = "access-from-code", expires_in = 3599, scope = "https://www.googleapis.com/auth/gmail.readonly" })
                : Json(HttpStatusCode.OK, new { access_token = "access-from-code", refresh_token = "refresh-xyz", expires_in = 3599,
                    scope = "https://www.googleapis.com/auth/gmail.readonly" });
        return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "Bad code." });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

/// <summary>Hands every named client the same fake handler (test double: test project only).</summary>
internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
