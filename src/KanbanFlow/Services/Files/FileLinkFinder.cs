using System.Net;
using System.Text.RegularExpressions;
using KanbanFlow.Models.Files;

namespace KanbanFlow.Services.Files;

/// <summary>A link to a cloud file or folder found in an email (KF-41).</summary>
public sealed record FoundFileLink(ProjectFileSource Kind, string Reference, string Url, string? Title, bool IsFolder);

/// <summary>
/// Finds links to Google and Microsoft files and folders in an email's text and HTML (KF-41). A
/// Google link is keyed by its file or folder id, so the same file linked two ways is found once; a
/// Microsoft link is keyed by its URL without the fragment and without the query parameters that only
/// track or choose a view (<see cref="MicrosoftViewParameters"/>). The rest of the query can name the
/// file, as in onedrive.live.com/?cid=...&amp;id=... or Doc.aspx?sourcedoc=..., so it stays in the key.
/// </summary>
public static partial class FileLinkFinder
{
    public static IReadOnlyList<FoundFileLink> Find(string? text, string? html)
    {
        var found = new Dictionary<string, FoundFileLink>(StringComparer.Ordinal);
        var anchorTexts = AnchorTexts(html);
        foreach (Match match in AnyUrl().Matches((text ?? "") + "\n" + (html ?? "")))
        {
            var url = WebUtility.HtmlDecode(match.Value).TrimEnd('.', ',', ')', ']', ';', '"', '\'');
            var link = Classify(url, anchorTexts.GetValueOrDefault(url));
            if (link is not null && !found.ContainsKey(link.Reference))
                found[link.Reference] = link;
        }
        return found.Values.ToList();
    }

    public static FoundFileLink? Classify(string url, string? title = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host is "docs.google.com" or "drive.google.com")
        {
            var id = GoogleFileId().Match(uri.AbsolutePath) is { Success: true } path ? path.Groups["id"].Value
                : GoogleQueryId().Match(uri.Query) is { Success: true } query ? query.Groups["id"].Value : null;
            if (id is null) return null;
            var isFolder = uri.AbsolutePath.Contains("/folders/", StringComparison.Ordinal);
            return new FoundFileLink(ProjectFileSource.GoogleLink, "google:" + id, url, NiceTitle(title, url), isFolder);
        }
        if (host.EndsWith(".sharepoint.com", StringComparison.Ordinal) || host is "onedrive.live.com" or "1drv.ms")
        {
            var normalized = $"https://{host}{uri.AbsolutePath}{MicrosoftIdentityQuery(host, uri.Query)}";
            var isFolder = uri.AbsolutePath.Contains("/:f:/", StringComparison.Ordinal);
            return new FoundFileLink(ProjectFileSource.MicrosoftLink, "microsoft:" + normalized, url, NiceTitle(title, url), isFolder);
        }
        return null;
    }

    /// <summary>
    /// Query parameters of SharePoint and OneDrive links that never pick the file: sharing and view
    /// options, sign-in hints and tracking. Any other parameter is kept in the key, so two files never
    /// share one; an unknown tracking parameter at worst lists the same file twice.
    /// </summary>
    public static readonly IReadOnlySet<string> MicrosoftViewParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "e", "at", "web", "action", "nav", "csf", "ct", "or", "ga", "xsdata", "sdata", "ovuser", "clickparams", "mobileredirect",
        "ithint", "authkey", "rtime", "sharingv2", "fromshare", "download", "login_hint", "email", "isspofile", "migratedtospo"
    };

    /// <summary>The query parameters that can name the file, sorted, as "?name=value&amp;...", or "" when there are none.</summary>
    private static string MicrosoftIdentityQuery(string host, string query)
    {
        if (string.IsNullOrEmpty(query) || query == "?") return "";
        var kept = new List<(string Name, string Value)>();
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var name = Uri.UnescapeDataString((separator < 0 ? pair : pair[..separator]).Replace('+', ' ')).Trim().ToLowerInvariant();
            var value = separator < 0 ? "" : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            if (name.Length == 0 || MicrosoftViewParameters.Contains(name) || name.StartsWith("wd", StringComparison.Ordinal)
                || name.StartsWith("utm_", StringComparison.Ordinal)) continue;
            // On SharePoint, cid is a correlation id; on onedrive.live.com it names the drive.
            if (name == "cid" && host != "onedrive.live.com") continue;
            kept.Add((name, value));
        }
        if (kept.Count == 0) return "";
        return "?" + string.Join('&', kept.OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{Uri.EscapeDataString(p.Name)}={Uri.EscapeDataString(p.Value)}"));
    }

    /// <summary>The Google file or folder id in a link, or null.</summary>
    public static string? GoogleId(string? reference) =>
        reference is not null && reference.StartsWith("google:", StringComparison.Ordinal) ? reference["google:".Length..] : null;

    private static string? NiceTitle(string? title, string url)
    {
        var trimmed = title?.Trim();
        // The link's text is kept whole: a long title is the title the email gave it. Text that only says where to click
        // ("here", "this link") names nothing, so the file gets the usual title until a check reads its real name.
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        return ClickWords.Contains(trimmed.TrimEnd('.', '!', ':').Trim()) ? null : trimmed;
    }

    private static readonly HashSet<string> ClickWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "here", "click here", "this", "this link", "link", "the link", "open", "open it", "view", "see here", "this file", "the file",
        "file", "this document", "the document", "document", "doc", "this doc", "the doc", "folder", "this folder", "the folder"
    };

    private static Dictionary<string, string> AnchorTexts(string? html)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(html)) return texts;
        foreach (Match match in Anchor().Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value);
            var inner = WebUtility.HtmlDecode(Tags().Replace(match.Groups["text"].Value, "")).Trim();
            if (inner.Length > 0) texts.TryAdd(href, inner);
        }
        return texts;
    }

    [GeneratedRegex(@"https://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex AnyUrl();

    [GeneratedRegex(@"/(?:d|folders|file/d)/(?<id>[A-Za-z0-9_-]{10,})")]
    private static partial Regex GoogleFileId();

    [GeneratedRegex(@"[?&]id=(?<id>[A-Za-z0-9_-]{10,})")]
    private static partial Regex GoogleQueryId();

    [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*[""'](?<href>[^""']+)[""'][^>]*>(?<text>[\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();
}
