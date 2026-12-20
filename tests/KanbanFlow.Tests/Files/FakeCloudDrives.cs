using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using KanbanFlow.Tests.Mail;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// A stand-in for Google's token endpoint and the Drive API v3 calls the Files workspace makes
/// (test double: test project only).
/// </summary>
internal sealed class FakeGoogleDrive : HttpMessageHandler
{
    public sealed record Item(string Id, string Name, string MimeType, string? Parent, byte[] Content);

    public Dictionary<string, Item> Items { get; } = new(StringComparer.Ordinal);
    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];
    public string SignedInAs { get; set; } = "owner@example.com";
    public HashSet<string> Forbidden { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// More Google accounts: a sign-in with code C gets refresh token "drive-refresh-C"; this maps each
    /// such refresh token to the account's address. The code "code" signs in as <see cref="SignedInAs"/>.
    /// </summary>
    public Dictionary<string, string> Accounts { get; } = new(StringComparer.Ordinal);

    /// <summary>Files only one account can see (file id to that account's refresh token); Drive answers 404 to the others.</summary>
    public Dictionary<string, string> OnlyVisibleTo { get; } = new(StringComparer.Ordinal);

    /// <summary>Children per page of a folder listing; more pages follow with a nextPageToken.</summary>
    public int ListPageSize { get; set; } = int.MaxValue;

    /// <summary>When set, every listing page names this same next page token, as a broken listing would.</summary>
    public string? RepeatedPageToken { get; set; }

    /// <summary>Refresh tokens Google no longer accepts (invalid_grant).</summary>
    public HashSet<string> RevokedRefreshTokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Files whose requests fail with a network error, as when Google cannot be reached.</summary>
    public HashSet<string> Unreachable { get; } = new(StringComparer.Ordinal);

    /// <summary>Files that answer this many more times with Google's rate-limit 403 (reason rateLimitExceeded).</summary>
    public Dictionary<string, int> RateLimited { get; } = new(StringComparer.Ordinal);

    /// <summary>Uploads that came through a resumable session rather than one multipart request.</summary>
    public int ResumableUploads { get; private set; }
    private readonly Dictionary<string, (string Name, string? Parent)> _sessions = new(StringComparer.Ordinal);
    private int _next = 1;

    public Item Add(string id, string name, string mimeType, string? parent = null, string? content = null)
    {
        var item = new Item(id, name, mimeType, parent, Encoding.UTF8.GetBytes(content ?? $"content of {name}"));
        Items[id] = item;
        return item;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Add((request.Method, uri));
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (uri.Host == "oauth2.googleapis.com")
        {
            var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body ?? []));
            if (form["grant_type"] == "authorization_code")
            {
                var refreshToken = form["code"] == "code" ? "drive-refresh" : $"drive-refresh-{form["code"]}";
                return Json(new
                {
                    access_token = refreshToken == "drive-refresh" ? "drive-access" : $"access-for-{refreshToken}",
                    refresh_token = refreshToken,
                    expires_in = 3599,
                    scope = "https://www.googleapis.com/auth/drive"
                });
            }
            var refreshed = form["refresh_token"];
            if (refreshed is not null && RevokedRefreshTokens.Contains(refreshed))
                return Json(new { error = "invalid_grant", error_description = "Token has been expired or revoked." }, HttpStatusCode.BadRequest);
            return Json(new { access_token = refreshed == "drive-refresh" ? "drive-access-2" : $"access-for-{refreshed}", expires_in = 3599 });
        }
        var token = request.Headers.Authorization?.Parameter;
        var caller = token is "drive-access" or "drive-access-2" ? "drive-refresh"
            : token?.StartsWith("access-for-", StringComparison.Ordinal) == true ? token["access-for-".Length..] : null;
        if (caller is null) return Json(new { error = new { message = "no token" } }, HttpStatusCode.Unauthorized);
        var path = uri.AbsolutePath;
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (path == "/drive/v3/about")
            return Json(new { user = new { emailAddress = caller == "drive-refresh" ? SignedInAs : Accounts[caller] } });
        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Post && query["uploadType"] == "resumable")
        {
            using var json = JsonDocument.Parse(body ?? []);
            var session = $"session{_next++}";
            _sessions[session] = (json.RootElement.GetProperty("name").GetString()!, json.RootElement.GetProperty("parents")[0].GetString());
            var opened = new HttpResponseMessage(HttpStatusCode.OK);
            opened.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={session}");
            return opened;
        }
        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Put && query["upload_id"] is { } uploadId && _sessions.Remove(uploadId, out var pending))
        {
            ResumableUploads++;
            var created = new Item($"up{_next++}", pending.Name, request.Content?.Headers.ContentType?.MediaType ?? "application/octet-stream", pending.Parent, body ?? []);
            Items[created.Id] = created;
            return Json(ItemJson(created));
        }
        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Post)
        {
            var text = Encoding.UTF8.GetString(body ?? []);
            // The metadata part is one JSON line: {"name":...,"parents":[...]}.
            var metadata = text.Split("\r\n").First(line => line.StartsWith("{\"name\":", StringComparison.Ordinal));
            using var json = JsonDocument.Parse(metadata);
            var name = json.RootElement.GetProperty("name").GetString()!;
            var parent = json.RootElement.GetProperty("parents")[0].GetString();
            var created = Add($"up{_next++}", name, "application/octet-stream", parent, "uploaded");
            return Json(ItemJson(created));
        }
        if (path == "/drive/v3/files" && request.Method == HttpMethod.Get)
        {
            var parent = Regex.Match(query["q"] ?? "", "'([^']+)' in parents").Groups[1].Value;
            var children = Items.Values.Where(i => i.Parent == parent).ToList();
            var offset = int.TryParse(query["pageToken"], out var start) ? start : 0;
            var page = children.Skip(offset).Take(ListPageSize).Select(ItemJson).ToArray();
            var nextToken = RepeatedPageToken ?? (offset + ListPageSize < children.Count ? (offset + ListPageSize).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            return nextToken is null ? Json(new { files = page }) : Json(new { files = page, nextPageToken = nextToken });
        }
        var match = Regex.Match(path, "^/drive/v3/files/([^/]+)(/export)?$");
        if (!match.Success) return Json(new { error = new { message = "unknown route" } }, HttpStatusCode.NotFound);
        var id = Uri.UnescapeDataString(match.Groups[1].Value);
        if (Unreachable.Contains(id)) throw new HttpRequestException("The connection to Google was reset.");
        if (RateLimited.TryGetValue(id, out var left) && left > 0)
        {
            RateLimited[id] = left - 1;
            return Json(new { error = new { code = 403, message = "Rate Limit Exceeded", errors = new[] { new { reason = "rateLimitExceeded", domain = "usageLimits" } } } },
                HttpStatusCode.Forbidden);
        }
        if (Forbidden.Contains(id)) return Json(new { error = new { message = "The user does not have sufficient permissions." } }, HttpStatusCode.Forbidden);
        if (!Items.TryGetValue(id, out var item) || (OnlyVisibleTo.TryGetValue(id, out var owner) && owner != caller))
            return Json(new { error = new { message = $"File not found: {id}." } }, HttpStatusCode.NotFound);
        if (match.Groups[2].Success)
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"exported {item.Name} as {query["mimeType"]}")) };
        if (query["alt"] == "media") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(item.Content) };
        return Json(ItemJson(item));
    }

    private static object ItemJson(Item i) => new
    {
        id = i.Id,
        name = i.Name,
        mimeType = i.MimeType,
        size = i.MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) ? null : i.Content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
        modifiedTime = "2026-12-10T10:00:00Z",
        webViewLink = $"https://drive.google.com/file/d/{i.Id}/view"
    };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

/// <summary>
/// A stand-in for the Microsoft identity platform's token endpoint and the Graph files calls of
/// SharePoint and OneDrive locations (test double: test project only).
/// </summary>
internal sealed class FakeMicrosoftDrive : HttpMessageHandler
{
    public sealed record Item(string DriveId, string Id, string Name, string? MimeType, string? Parent, bool IsFolder, byte[] Content);

    public const string ClientId = "files-client";
    public Dictionary<string, Item> Items { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Shares { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> DriveTypes { get; } = new(StringComparer.Ordinal) { ["site-drive"] = "documentLibrary", ["me-drive"] = "business" };
    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];
    public string? GrantedScope { get; set; } = "openid profile email offline_access https://graph.microsoft.com/Files.ReadWrite.All";

    /// <summary>The scope each token request named, in order: the sign-in's code exchange, then each refresh.</summary>
    public List<string?> TokenScopes { get; } = [];
    private int _refreshes;
    private int _next = 1;

    public Item Add(string driveId, string id, string name, string? parent, bool folder = false, string? mime = null, string? content = null)
    {
        var item = new Item(driveId, id, name, folder ? null : mime ?? "application/octet-stream", parent, folder,
            Encoding.UTF8.GetBytes(content ?? $"content of {name}"));
        Items[$"{driveId}/{id}"] = item;
        return item;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Add((request.Method, uri));
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (uri.Host == "login.microsoftonline.com")
        {
            var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body ?? []));
            TokenScopes.Add(form["scope"]);
            var refresh = form["grant_type"] == "refresh_token" ? $"ms-refresh-{++_refreshes}" : "ms-refresh-0";
            return Json(new
            {
                access_token = "ms-access",
                refresh_token = refresh,
                expires_in = 3599,
                scope = GrantedScope,
                id_token = FakeMicrosoft.IdToken(new Dictionary<string, string?> { ["aud"] = ClientId, ["email"] = "pat@contoso.example" })
            });
        }
        if (request.Headers.Authorization?.Parameter != "ms-access") return Json(new { error = new { message = "no token" } }, HttpStatusCode.Unauthorized);
        var path = uri.AbsolutePath.Replace("/v1.0/", "/", StringComparison.Ordinal);
        if (path == "/me/drive") return Json(new { id = "me-drive", driveType = DriveTypes["me-drive"] });
        if (path == "/me/drive/root") return Json(ItemJson(Items["me-drive/root"]));
        var share = Regex.Match(path, "^/shares/([^/]+)/driveItem$");
        if (share.Success)
        {
            var url = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(share.Groups[1].Value[2..].Replace('_', '/').Replace('-', '+'))));
            return Shares.TryGetValue(url, out var key) && Items.TryGetValue(key, out var shared)
                ? Json(ItemJson(shared))
                : Json(new { error = new { message = "The sharing link no longer exists." } }, HttpStatusCode.NotFound);
        }
        var drive = Regex.Match(path, "^/drives/([^/]+)$");
        if (drive.Success) return Json(new { id = drive.Groups[1].Value, driveType = DriveTypes.GetValueOrDefault(drive.Groups[1].Value, "business") });
        var upload = Regex.Match(path, "^/drives/([^/]+)/items/([^/:]+):/(.+):/content$");
        if (upload.Success && request.Method == HttpMethod.Put)
        {
            var created = Add(upload.Groups[1].Value, $"up{_next++}", Uri.UnescapeDataString(upload.Groups[3].Value), upload.Groups[2].Value,
                content: Encoding.UTF8.GetString(body ?? []));
            return Json(ItemJson(created));
        }
        var item = Regex.Match(path, "^/drives/([^/]+)/items/([^/]+)(/children|/content|/preview)?$");
        if (!item.Success) return Json(new { error = new { message = "unknown route" } }, HttpStatusCode.NotFound);
        var keyOf = $"{item.Groups[1].Value}/{Uri.UnescapeDataString(item.Groups[2].Value)}";
        if (!Items.TryGetValue(keyOf, out var found)) return Json(new { error = new { message = "Item not found." } }, HttpStatusCode.NotFound);
        return item.Groups[3].Value switch
        {
            "/children" => Json(new { value = Items.Values.Where(i => i.DriveId == found.DriveId && i.Parent == found.Id).Select(ItemJson).ToArray() }),
            "/content" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(HttpUtility.ParseQueryString(uri.Query)["format"] == "pdf"
                    ? Encoding.UTF8.GetBytes($"pdf of {found.Name}") : found.Content)
            },
            "/preview" => Json(new { getUrl = $"https://contoso.sharepoint.com/preview/{found.Id}" }),
            _ => Json(ItemJson(found))
        };
    }

    private static string Pad(string base64) => base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');

    private static object ItemJson(Item i) => i.IsFolder
        ? new { id = i.Id, name = i.Name, webUrl = $"https://contoso.sharepoint.com/{i.Name}", lastModifiedDateTime = "2026-12-10T10:00:00Z",
            folder = new { childCount = 0 }, parentReference = new { driveId = i.DriveId } }
        : (object)new { id = i.Id, name = i.Name, size = i.Content.Length, webUrl = $"https://contoso.sharepoint.com/{i.Name}",
            lastModifiedDateTime = "2026-12-10T10:00:00Z", file = new { mimeType = i.MimeType }, parentReference = new { driveId = i.DriveId } };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

/// <summary>Sends each request to the double for its host (test double: test project only).</summary>
internal sealed class RoutingHandler(FakeGoogleDrive google, FakeMicrosoftDrive microsoft) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _google = new(google);
    private readonly HttpMessageInvoker _microsoft = new(microsoft);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.RequestUri!.Host is "login.microsoftonline.com" or "graph.microsoft.com"
            ? _microsoft.SendAsync(request, cancellationToken)
            : _google.SendAsync(request, cancellationToken);
}
