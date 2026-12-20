using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// A stand-in for the Microsoft identity platform's token endpoint and the Microsoft Graph mail API
/// (test double: test project only). Folders hold emails; a delta round lists a folder in pages and
/// ends with a delta link whose token is the change number it reached, so a later round returns only
/// what changed after it. Every request is recorded so tests can prove sync only reads.
/// </summary>
internal sealed class FakeMicrosoft : HttpMessageHandler
{
    public sealed record StoredMessage(string Folder, string ConversationId, string? InternetMessageId, byte[] Raw, DateTimeOffset Received,
        bool IsDraft, string[] Categories, long AddedAt);

    public const string GraphHost = "graph.microsoft.com";
    public const string LoginHost = "login.microsoftonline.com";

    public List<(HttpMethod Method, Uri Uri, string? Body, string? Authorization, string? Prefer)> Requests { get; } = [];
    public string ClientId { get; set; } = "client-id-ms";
    public string SignedInAs { get; set; } = "projects@example.com";
    public string? SignedInEmail { get; set; } = "projects@example.com";
    public string GrantedScope { get; set; } = "Mail.Read openid profile email";

    /// <summary>What /me returns; null mail or user principal name falls back to the signed-in identity.</summary>
    public string? MailboxMail { get; set; }
    public string? MailboxUserPrincipalName { get; set; }
    public List<string> MailboxProxyAddresses { get; } = [];

    /// <summary>/me answers 403, as Graph does without User.Read.</summary>
    public bool MailboxReadRefused { get; set; }
    public bool OmitRefreshTokenOnExchange { get; set; }
    public bool RefreshTokenRevoked { get; set; }
    public bool RotateRefreshTokens { get; set; } = true;

    /// <summary>Delta tokens issued before this change number are refused as expired (410, syncStateNotFound).</summary>
    public long ExpireTokensBefore { get; set; }
    public int PageSize { get; set; } = 2;
    public Dictionary<string, StoredMessage> Messages { get; } = new(StringComparer.Ordinal);

    /// <summary>Folder by well-known name: its display name, and the emails removed from it with the change number.</summary>
    public Dictionary<string, string> FolderNames { get; } = new(StringComparer.Ordinal) { ["inbox"] = "Inbox", ["sentitems"] = "Sent Items" };
    public List<(string Folder, string Id, long At)> Removed { get; } = [];

    /// <summary>Entries a round lists once more at its end, with these categories, as Graph may repeat an item within a round.</summary>
    public List<(string Id, string[] Categories)> RepeatAtEnd { get; } = [];

    /// <summary>Message ids whose MIME download fails with this status (every time with -1, or a number of times).</summary>
    public Dictionary<string, (HttpStatusCode Status, int Times)> MimeFailures { get; } = new(StringComparer.Ordinal);

    public List<string> RefreshTokensUsed { get; } = [];
    private long _change;
    private int _refreshCount;

    public void Add(string id, string folder, string conversationId, byte[] raw, string? internetMessageId, DateTimeOffset? received = null,
        bool isDraft = false, params string[] categories) =>
        Messages[id] = new StoredMessage(folder, conversationId, internetMessageId, raw, received ?? SampleMail.BaseDate, isDraft, categories, ++_change);

    public void Remove(string id)
    {
        var message = Messages[id];
        Messages.Remove(id);
        Removed.Add((message.Folder, id, ++_change));
    }

    public IEnumerable<(HttpMethod Method, Uri Uri, string? Prefer)> GraphRequests =>
        Requests.Where(r => r.Uri.Host == GraphHost).Select(r => (r.Method, r.Uri, r.Prefer));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var prefer = request.Headers.TryGetValues("Prefer", out var values) ? string.Join(", ", values) : null;
        Requests.Add((request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString(), prefer));
        var uri = request.RequestUri!;
        if (uri.Host == LoginHost) return Token(body ?? "");
        if (uri.Host != GraphHost) return Json(HttpStatusCode.NotFound, new { });
        if (request.Headers.Authorization?.Parameter is not { Length: > 0 })
            return Json(HttpStatusCode.Unauthorized, new { error = new { code = "InvalidAuthenticationToken", message = "no token" } });
        if (request.Method != HttpMethod.Get)
            return Json(HttpStatusCode.MethodNotAllowed, new { error = new { code = "notAllowed", message = "read only" } });

        if (Uri.UnescapeDataString(uri.AbsolutePath) is "/v1.0/me" or "/v1.0/me/")
        {
            return MailboxReadRefused
                ? Json(HttpStatusCode.Forbidden, new { error = new { code = "Authorization_RequestDenied", message = "Insufficient privileges to complete the operation." } })
                : Json(HttpStatusCode.OK, new { mail = MailboxMail ?? SignedInEmail, userPrincipalName = MailboxUserPrincipalName ?? SignedInAs, proxyAddresses = MailboxProxyAddresses });
        }

        // Graph's own links name a folder as mailFolders('id'); the first request uses mailFolders/id.
        var path = System.Text.RegularExpressions.Regex.Replace(Uri.UnescapeDataString(uri.AbsolutePath).Replace("/v1.0/me/", ""),
            @"mailFolders\('([^']+)'\)", "mailFolders/$1");
        var query = HttpUtility.ParseQueryString(uri.Query);
        var parts = path.Split('/');
        if (parts is ["mailFolders", var folderName] && FolderNames.TryGetValue(folderName, out var displayName))
            return Json(HttpStatusCode.OK, new { id = "folder-" + folderName, displayName });
        if (parts is ["mailFolders", var deltaFolder, "messages", "delta"] && FolderNames.ContainsKey(deltaFolder))
            return Delta(deltaFolder, query, prefer);
        if (parts is ["messages", var id, "$value"])
        {
            if (MimeFailures.TryGetValue(id, out var failure) && failure.Times != 0)
            {
                if (failure.Times > 0) MimeFailures[id] = (failure.Status, failure.Times - 1);
                var failed = Json(failure.Status, new { error = new { code = failure.Status == HttpStatusCode.NotFound ? "ErrorItemNotFound" : "ApplicationThrottled", message = "failure" } });
                if (failure.Status == HttpStatusCode.TooManyRequests) failed.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return failed;
            }
            if (!Messages.TryGetValue(id, out var message))
                return Json(HttpStatusCode.NotFound, new { error = new { code = "ErrorItemNotFound", message = "The specified object was not found in the store." } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(message.Raw) };
        }
        return Json(HttpStatusCode.NotFound, new { error = new { code = "ResourceNotFound", message = path } });
    }

    private HttpResponseMessage Delta(string folder, System.Collections.Specialized.NameValueCollection query, string? prefer)
    {
        // A round: $skiptoken = "<since>-<offset>-<until>" (more pages), $deltatoken = "<change>" (a finished round).
        long since = 0, until;
        var offset = 0;
        if (query["$deltatoken"] is { } deltaToken)
        {
            since = long.Parse(deltaToken);
            if (since < ExpireTokensBefore)
                return Json(HttpStatusCode.Gone, new { error = new { code = "syncStateNotFound", message = "The sync state generation is not found." } });
            until = _change;
        }
        else if (query["$skiptoken"] is { } skipToken)
        {
            var parts = skipToken.Split('-');
            (since, offset, until) = (long.Parse(parts[0]), int.Parse(parts[1]), long.Parse(parts[2]));
        }
        else
        {
            until = _change;
        }
        var size = prefer?.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("odata.maxpagesize=", StringComparison.Ordinal)) is { } setting
            ? Math.Min(PageSize, int.Parse(setting["odata.maxpagesize=".Length..]))
            : PageSize;
        var entries = Messages.Where(m => m.Value.Folder == folder && m.Value.AddedAt > since && m.Value.AddedAt <= until)
            .OrderBy(m => m.Value.AddedAt)
            .Select(m => (object)new
            {
                id = m.Key,
                conversationId = m.Value.ConversationId,
                internetMessageId = m.Value.InternetMessageId,
                webLink = $"https://outlook.office365.com/owa/?ItemID={Uri.EscapeDataString(m.Key)}&exvsurl=1&viewmodel=ReadMessageItem",
                receivedDateTime = m.Value.Received.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                isDraft = m.Value.IsDraft,
                categories = m.Value.Categories
            })
            .Concat(since == 0 ? [] : Removed.Where(r => r.Folder == folder && r.At > since && r.At <= until)
                .Select(r => (object)new Dictionary<string, object> { ["id"] = r.Id, ["@removed"] = new { reason = "deleted" } }))
            .Concat(RepeatAtEnd.Where(r => Messages.TryGetValue(r.Id, out var m) && m.Folder == folder).Select(r => (object)new
            {
                id = r.Id,
                conversationId = Messages[r.Id].ConversationId,
                internetMessageId = Messages[r.Id].InternetMessageId,
                webLink = $"https://outlook.office365.com/owa/?ItemID={Uri.EscapeDataString(r.Id)}&exvsurl=1&viewmodel=ReadMessageItem",
                receivedDateTime = Messages[r.Id].Received.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                isDraft = Messages[r.Id].IsDraft,
                categories = r.Categories
            }))
            .ToList();
        var page = entries.Skip(offset).Take(size).ToList();
        var basePath = $"https://{GraphHost}/v1.0/me/mailFolders('{folder}')/messages/delta";
        var link = offset + size < entries.Count
            ? new Dictionary<string, object> { ["@odata.nextLink"] = $"{basePath}?$skiptoken={since}-{offset + size}-{until}" }
            : new Dictionary<string, object> { ["@odata.deltaLink"] = $"{basePath}?$deltatoken={until}" };
        link["value"] = page;
        return Json(HttpStatusCode.OK, link);
    }

    private HttpResponseMessage Token(string body)
    {
        var form = HttpUtility.ParseQueryString(body);
        if (form["client_id"] != ClientId || string.IsNullOrEmpty(form["client_secret"]))
            return Json(HttpStatusCode.Unauthorized, new { error = "invalid_client", error_description = "AADSTS7000215: Invalid client secret provided.\r\nTrace ID: x" });
        if (form["grant_type"] == "refresh_token")
        {
            RefreshTokensUsed.Add(form["refresh_token"] ?? "");
            if (RefreshTokenRevoked)
                return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "AADSTS70008: The refresh token has expired.\r\nTrace ID: x" });
            _refreshCount++;
            return Json(HttpStatusCode.OK, new
            {
                access_token = $"ms-access-{_refreshCount}",
                refresh_token = RotateRefreshTokens ? $"ms-refresh-{_refreshCount + 1}" : form["refresh_token"],
                expires_in = 3599,
                scope = GrantedScope,
                token_type = "Bearer"
            });
        }
        if (form["grant_type"] == "authorization_code" && form["code"] == "good-code" && !string.IsNullOrEmpty(form["code_verifier"]))
        {
            var idToken = IdToken(new Dictionary<string, string?> { ["aud"] = ClientId, ["preferred_username"] = SignedInAs, ["email"] = SignedInEmail });
            return OmitRefreshTokenOnExchange
                ? Json(HttpStatusCode.OK, new { access_token = "ms-access-from-code", expires_in = 3599, scope = GrantedScope, id_token = idToken })
                : Json(HttpStatusCode.OK, new { access_token = "ms-access-from-code", refresh_token = "ms-refresh-1", expires_in = 3599, scope = GrantedScope, id_token = idToken });
        }
        return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "AADSTS70000: The provided authorization code is invalid.\r\nTrace ID: x" });
    }

    /// <summary>An unsigned ID token with the given claims, as the tests need only its payload.</summary>
    public static string IdToken(Dictionary<string, string?> claims)
    {
        static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Encode(JsonSerializer.Serialize(claims.Where(c => c.Value is not null)
            .ToDictionary(c => c.Key, c => c.Value))) + ".";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
