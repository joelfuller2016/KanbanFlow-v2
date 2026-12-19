using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace KanbanFlow.Services.Files;

/// <summary>A Google Drive file or folder.</summary>
public sealed record DriveItem(string Id, string Name, string MimeType, long? Size, DateTime? ModifiedAt, string? WebViewLink, bool IsFolder,
    bool IsGoogleNative);

/// <summary>A Google Drive call failed.</summary>
public sealed class GoogleDriveException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = status;
}

/// <summary>
/// The Google Drive API v3 calls the Files workspace uses (KF-41): who is signed in, one item's
/// details, a folder's children, download, export of Google Docs, Sheets and Slides, and upload.
/// It uses the REST API directly, with the same HttpClient and OAuth client as Gmail sync (KF-37).
/// A 401 refreshes the access token once; 429 and 5xx answers are retried up to three times.
/// </summary>
public sealed class GoogleDriveClient(HttpClient http, Func<bool, CancellationToken, Task<string>> accessToken, TimeSpan? retryBase = null)
{
    private const int MaxRetries = 3;
    private readonly TimeSpan _retryBase = retryBase ?? TimeSpan.FromSeconds(1);

    public const string Scope = "https://www.googleapis.com/auth/drive";
    public const string FolderMimeType = "application/vnd.google-apps.folder";
    private static readonly Uri Api = new("https://www.googleapis.com/drive/v3/");
    private static readonly Uri UploadApi = new("https://www.googleapis.com/upload/drive/v3/");
    private const string ItemFields = "id,name,mimeType,size,modifiedTime,webViewLink";

    /// <summary>How each Google-native type is exported when saved as a copy.</summary>
    public static readonly IReadOnlyDictionary<string, (string MimeType, string Extension)> Exports = new Dictionary<string, (string, string)>
    {
        ["application/vnd.google-apps.document"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx"),
        ["application/vnd.google-apps.spreadsheet"] = ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx"),
        ["application/vnd.google-apps.presentation"] = ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx"),
        ["application/vnd.google-apps.drawing"] = ("application/pdf", ".pdf"),
    };

    public async Task<string> GetUserEmailAsync(CancellationToken ct)
    {
        using var document = await GetJsonAsync("about?fields=user(emailAddress)", ct);
        return document.RootElement.GetProperty("user").GetProperty("emailAddress").GetString() ?? "";
    }

    public async Task<DriveItem> GetItemAsync(string id, CancellationToken ct)
    {
        using var document = await GetJsonAsync($"files/{Uri.EscapeDataString(id)}?supportsAllDrives=true&fields={ItemFields}", ct);
        return ToItem(document.RootElement);
    }

    public async Task<IReadOnlyList<DriveItem>> ListChildrenAsync(string folderId, CancellationToken ct)
    {
        // Every page of the folder: a listing that cannot be completed fails rather than showing part of it.
        var items = new List<DriveItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            var q = Uri.EscapeDataString($"'{folderId.Replace("'", "")}' in parents and trashed = false");
            var path = $"files?q={q}&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true&orderBy=folder,name"
                + $"&fields=nextPageToken,files({ItemFields})" + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            using var document = await GetJsonAsync(path, ct);
            if (document.RootElement.TryGetProperty("files", out var files))
                items.AddRange(files.EnumerateArray().Select(ToItem));
            page = document.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
            if (page is not null && !seen.Add(page))
                throw new GoogleDriveException(HttpStatusCode.BadGateway, "Google Drive repeated a page of the folder listing, so it is incomplete. Try again.");
        } while (page is not null);
        return items;
    }

    /// <summary>
    /// The file's bytes: downloaded as is, or, for a Google Doc, Sheet, Slides or Drawing, exported to
    /// its Office format (or PDF when <paramref name="asPdf"/> is set). Google exports at most 10 MB.
    /// </summary>
    public async Task<(byte[] Content, string FileName, string MimeType)> DownloadAsync(DriveItem item, CancellationToken ct, bool asPdf = false)
    {
        if (item.IsFolder) throw new ValidationException($"'{item.Name}' is a folder, not a file.");
        if (item.IsGoogleNative)
        {
            if (!Exports.TryGetValue(item.MimeType, out var export))
                throw new ValidationException($"'{item.Name}' is a Google file type that cannot be exported ({item.MimeType}).");
            if (asPdf) export = ("application/pdf", ".pdf");
            var bytes = await GetBytesAsync($"files/{Uri.EscapeDataString(item.Id)}/export?mimeType={Uri.EscapeDataString(export.MimeType)}", ct);
            var name = item.Name.EndsWith(export.Extension, StringComparison.OrdinalIgnoreCase) ? item.Name : item.Name + export.Extension;
            return (bytes, name, export.MimeType);
        }
        return (await GetBytesAsync($"files/{Uri.EscapeDataString(item.Id)}?alt=media&supportsAllDrives=true", ct), item.Name, item.MimeType);
    }

    public async Task<DriveItem> UploadAsync(string folderId, string fileName, string? mimeType, byte[] content, CancellationToken ct)
    {
        var boundary = "kanbanflow-" + Guid.NewGuid().ToString("N");
        var metadata = JsonSerializer.Serialize(new { name = fileName, parents = new[] { folderId } });
        var body = new MemoryStream();
        void Write(string text) => body.Write(Encoding.UTF8.GetBytes(text));
        Write($"--{boundary}\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n{metadata}\r\n");
        Write($"--{boundary}\r\nContent-Type: {mimeType ?? "application/octet-stream"}\r\n\r\n");
        body.Write(content);
        Write($"\r\n--{boundary}--\r\n");
        var bytes = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(UploadApi, $"files?uploadType=multipart&supportsAllDrives=true&fields={ItemFields}"))
            {
                Content = new ByteArrayContent(body.ToArray())
            };
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");
            return request;
        }, ct);
        using var document = JsonDocument.Parse(bytes);
        return ToItem(document.RootElement);
    }

    private async Task<JsonDocument> GetJsonAsync(string relative, CancellationToken ct)
    {
        var bytes = await GetBytesAsync(relative, ct);
        return JsonDocument.Parse(bytes);
    }

    private Task<byte[]> GetBytesAsync(string relative, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(Api, relative)), ct);

    private async Task<byte[]> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var refreshed = false;
        for (var retry = 0; ; )
        {
            using var request = build();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(refreshed, ct));
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                refreshed = true;
                continue;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.IsSuccessStatusCode) return bytes;
            if (((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) && retry < MaxRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_retryBase.TotalMilliseconds * Math.Pow(2, retry++)), ct);
                continue;
            }
            throw Failure(response.StatusCode, Encoding.UTF8.GetString(bytes));
        }
    }

    private static GoogleDriveException Failure(HttpStatusCode status, string body)
    {
        var message = status switch
        {
            HttpStatusCode.NotFound => "Google Drive cannot find that file, or this account has no access to it.",
            HttpStatusCode.Forbidden => "This Google account has no access to that file.",
            _ => $"Google Drive returned {(int)status}."
        };
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var detail))
                message += " " + detail.GetString();
        }
        catch (JsonException)
        {
            // Not a Google error body.
        }
        return new GoogleDriveException(status, message);
    }

    private static DriveItem ToItem(JsonElement element)
    {
        var mime = element.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "" : "";
        long? size = element.TryGetProperty("size", out var s) && long.TryParse(s.GetString(), out var parsed) ? parsed : null;
        DateTime? modified = element.TryGetProperty("modifiedTime", out var t) && t.TryGetDateTime(out var at) ? at.ToUniversalTime() : null;
        return new DriveItem(element.GetProperty("id").GetString() ?? "", element.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "", mime, size,
            modified, element.TryGetProperty("webViewLink", out var w) ? w.GetString() : null, mime == FolderMimeType,
            mime.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) && mime != FolderMimeType);
    }
}
