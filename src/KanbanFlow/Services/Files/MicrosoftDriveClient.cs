using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace KanbanFlow.Services.Files;

/// <summary>A SharePoint or OneDrive file or folder.</summary>
public sealed record MicrosoftDriveItem(string DriveId, string Id, string Name, string? MimeType, long? Size, DateTime? ModifiedAt, string? WebUrl,
    bool IsFolder, string? DriveType)
{
    /// <summary>The location reference of a folder: <c>driveId/itemId</c>.</summary>
    public string Reference => $"{DriveId}/{Id}";
}

/// <summary>A Microsoft Graph files call failed.</summary>
public sealed class MicrosoftDriveException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = status;
}

/// <summary>
/// The Microsoft Graph calls the Files workspace uses for SharePoint and OneDrive (KF-41): the
/// signed-in user's drive, a sharing link's item, one item, a folder's children, download (with a
/// PDF form for Office files), upload and an embeddable preview. A 401 refreshes the access token
/// once; 429 and 503 answers wait for Retry-After (at most 30 seconds) and are retried up to three times.
/// Only links on graph.microsoft.com are followed with the token.
/// </summary>
public sealed class MicrosoftDriveClient(HttpClient http, Func<bool, CancellationToken, Task<string>> accessToken, TimeSpan? retryBase = null)
{
    public const string Scopes = "openid profile email offline_access https://graph.microsoft.com/Files.ReadWrite.All";
    private static readonly Uri Api = new("https://graph.microsoft.com/v1.0/");
    private const string ItemFields = "id,name,size,webUrl,lastModifiedDateTime,file,folder,parentReference";
    private const int MaxRetries = 3;
    private readonly TimeSpan _retryBase = retryBase ?? TimeSpan.FromSeconds(1);

    /// <summary>Office types Graph turns into PDF with <c>?format=pdf</c>.</summary>
    public static readonly IReadOnlySet<string> PdfConvertible = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".dot", ".dotx", ".odt", ".rtf", ".xls", ".xlsx", ".xlsm", ".ods", ".ppt", ".pptx", ".pps", ".ppsx", ".odp"
    };

    /// <summary>Graph's id for a sharing link: <c>u!</c> and the link in unpadded base64url.</summary>
    public static string ShareId(string url) =>
        "u!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url)).TrimEnd('=').Replace('/', '_').Replace('+', '-');

    public async Task<MicrosoftDriveItem> GetMyDriveRootAsync(CancellationToken ct)
    {
        using var drive = await GetJsonAsync("me/drive?$select=id,driveType", ct);
        var driveType = drive.RootElement.TryGetProperty("driveType", out var t) ? t.GetString() : null;
        using var root = await GetJsonAsync($"me/drive/root?$select={ItemFields}", ct);
        return ToItem(root.RootElement, driveType);
    }

    public async Task<MicrosoftDriveItem> ResolveShareAsync(string url, CancellationToken ct)
    {
        using var document = await GetJsonAsync($"shares/{ShareId(url)}/driveItem?$select={ItemFields}", ct);
        var item = ToItem(document.RootElement, null);
        using var drive = await GetJsonAsync($"drives/{Uri.EscapeDataString(item.DriveId)}?$select=id,driveType", ct);
        return item with { DriveType = drive.RootElement.TryGetProperty("driveType", out var t) ? t.GetString() : null };
    }

    public async Task<MicrosoftDriveItem> GetItemAsync(string driveId, string itemId, CancellationToken ct)
    {
        using var document = await GetJsonAsync($"{ItemPath(driveId, itemId)}?$select={ItemFields}", ct);
        return ToItem(document.RootElement, null);
    }

    public async Task<IReadOnlyList<MicrosoftDriveItem>> ListChildrenAsync(string driveId, string itemId, CancellationToken ct)
    {
        // Every page of the folder: a listing that cannot be completed fails rather than showing part of it.
        var items = new List<MicrosoftDriveItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = $"{ItemPath(driveId, itemId)}/children?$top=200&$select={ItemFields}";
        while (next is not null)
        {
            if (!seen.Add(next))
                throw new MicrosoftDriveException(HttpStatusCode.BadGateway, "Microsoft repeated a page of the folder listing, so it is incomplete. Try again.");
            using var document = await GetJsonAsync(next, ct);
            if (document.RootElement.TryGetProperty("value", out var value))
                items.AddRange(value.EnumerateArray().Select(e => ToItem(e, null)));
            next = null;
            if (document.RootElement.TryGetProperty("@odata.nextLink", out var link) && link.GetString() is { } url)
            {
                // The token goes only to Graph itself.
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Host != Api.Host)
                    throw new MicrosoftDriveException(HttpStatusCode.BadGateway, "Microsoft sent the next page of the folder listing from another server, so it is incomplete.");
                next = url;
            }
        }
        return items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The file's bytes, or its PDF form when <paramref name="asPdf"/> is set (Office types only).</summary>
    public async Task<(byte[] Content, string FileName, string MimeType)> DownloadAsync(MicrosoftDriveItem item, CancellationToken ct, bool asPdf = false)
    {
        if (item.IsFolder) throw new ValidationException($"'{item.Name}' is a folder, not a file.");
        if (asPdf && !PdfConvertible.Contains(Path.GetExtension(item.Name)))
            throw new ValidationException($"'{item.Name}' has no PDF form.");
        var bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
            new Uri(Api, $"{ItemPath(item.DriveId, item.Id)}/content" + (asPdf ? "?format=pdf" : ""))), ct);
        return asPdf
            ? (bytes, Path.ChangeExtension(item.Name, ".pdf"), "application/pdf")
            : (bytes, item.Name, item.MimeType ?? "application/octet-stream");
    }

    /// <summary>Uploads a file into a folder; a name already there gets a number added (Graph's rename behavior).</summary>
    public async Task<MicrosoftDriveItem> UploadAsync(string driveId, string folderId, string fileName, string? mimeType, byte[] content,
        CancellationToken ct)
    {
        var bytes = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, new Uri(Api,
                $"{ItemPath(driveId, folderId)}:/{Uri.EscapeDataString(fileName)}:/content?@microsoft.graph.conflictBehavior=rename"))
            {
                Content = new ByteArrayContent(content)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
            return request;
        }, ct);
        using var document = JsonDocument.Parse(bytes);
        return ToItem(document.RootElement, null);
    }

    /// <summary>A short-lived page that shows the file, for an iframe (Graph's preview).</summary>
    public async Task<string?> PreviewUrlAsync(string driveId, string itemId, CancellationToken ct)
    {
        var bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(Api, $"{ItemPath(driveId, itemId)}/preview"))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        }, ct);
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.TryGetProperty("getUrl", out var url) ? url.GetString() : null;
    }

    private static string ItemPath(string driveId, string itemId) => $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}";

    private async Task<JsonDocument> GetJsonAsync(string relativeOrAbsolute, CancellationToken ct)
    {
        var uri = Uri.TryCreate(relativeOrAbsolute, UriKind.Absolute, out var absolute) ? absolute : new Uri(Api, relativeOrAbsolute);
        var bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), ct);
        return JsonDocument.Parse(bytes);
    }

    private async Task<byte[]> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var refreshed = false;
        for (var retry = 0; ; )
        {
            using var request = build();
            if (request.RequestUri?.Host != Api.Host) throw new InvalidOperationException("Only Microsoft Graph is called with the sign-in.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(refreshed, ct));
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                refreshed = true;
                continue;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.IsSuccessStatusCode) return bytes;
            if ((response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable || (int)response.StatusCode >= 500)
                && retry < MaxRetries)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMilliseconds(_retryBase.TotalMilliseconds * Math.Pow(2, retry));
                retry++;
                await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, ct);
                continue;
            }
            throw Failure(response.StatusCode, Encoding.UTF8.GetString(bytes));
        }
    }

    private static MicrosoftDriveException Failure(HttpStatusCode status, string body)
    {
        var message = status switch
        {
            HttpStatusCode.NotFound => "Microsoft cannot find that file, or this account has no access to it.",
            HttpStatusCode.Forbidden => "This Microsoft account has no access to that file.",
            _ => $"Microsoft Graph returned {(int)status}."
        };
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var detail))
                message += " " + detail.GetString();
        }
        catch (JsonException)
        {
            // Not a Graph error body.
        }
        return new MicrosoftDriveException(status, message);
    }

    private static MicrosoftDriveItem ToItem(JsonElement element, string? driveType)
    {
        var parent = element.TryGetProperty("parentReference", out var p) ? p : default;
        var driveId = parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty("driveId", out var d) ? d.GetString() ?? "" : "";
        var mime = element.TryGetProperty("file", out var file) && file.TryGetProperty("mimeType", out var m) ? m.GetString() : null;
        long? size = element.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : null;
        DateTime? modified = element.TryGetProperty("lastModifiedDateTime", out var t) && t.TryGetDateTime(out var at) ? at.ToUniversalTime() : null;
        return new MicrosoftDriveItem(driveId, element.GetProperty("id").GetString() ?? "", element.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            mime, size, modified, element.TryGetProperty("webUrl", out var w) ? w.GetString() : null, element.TryGetProperty("folder", out _), driveType);
    }
}
