using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Models.Mail;

namespace KanbanFlow.Services.Mail;

/// <summary>What an email is, and the details shown for meeting invites and shared files (KF-37).</summary>
public sealed record MailClassification(MailKind Kind, string? ActorName, string? ActorVia, string? DetailsJson);

/// <summary>
/// Sorts an email into email, meeting invite, shared-file notice or notification. These are the
/// rules of the Communication view prototype's builder: a calendar part or a calendar sender or
/// subject is a meeting; a Google Drive share sender or a "shared with you" subject is a shared
/// file; a no-reply sender or a "Name (via App)" sender is a notification.
/// </summary>
public static partial class MailClassifier
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static MailClassification Classify(ParsedMail mail)
    {
        ArgumentNullException.ThrowIfNull(mail);
        var fromName = mail.From?.Name ?? "";
        var fromAddress = mail.From?.Address ?? "";
        var via = Via().Match(fromName);
        // An unquoted "Name (via App)" is an RFC 5322 comment, which the parser drops from the
        // display name; read the raw header for it then.
        if (!via.Success && mail.FromHeader is { } header) via = ViaInHeader().Match(header.Trim());
        string? actorName = via.Success ? via.Groups[1].Value.Trim() : null;
        string? actorVia = via.Success ? via.Groups[2].Value.Trim() : null;
        var text = mail.TextBody ?? "";

        if (mail.CalendarText is not null
            || (mail.SenderAddress ?? "").Contains("calendar-notification@google.com", StringComparison.OrdinalIgnoreCase)
            || MeetingSubject().IsMatch(mail.Subject))
        {
            var meeting = mail.CalendarText is null ? null : ParseCalendar(mail.CalendarText);
            return new(MailKind.Meeting, actorName, actorVia, meeting is null ? null : JsonSerializer.Serialize(meeting, Json));
        }

        var googleShare = ShareSubject().Match(mail.Subject);
        var namedShare = NamedShareSubject().Match(mail.Subject);
        if (ShareSender().IsMatch(fromAddress) || googleShare.Success || namedShare.Success)
        {
            var link = SharedLink().Match(text + "\n" + (mail.HtmlBody ?? ""));
            var share = new SharedFileDetails(
                googleShare.Success ? googleShare.Groups[2].Value : namedShare.Success ? namedShare.Groups[2].Value : mail.Subject,
                googleShare.Success ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(googleShare.Groups[1].Value.ToLowerInvariant()) : "Item",
                link.Success ? WebUtilityDecode(link.Value) : null,
                actorVia ?? AppFor(link.Success ? link.Value : null));
            if (actorName is null && namedShare.Success) actorName = namedShare.Groups[1].Value.Trim();
            return new(MailKind.FileShare, actorName, actorVia, JsonSerializer.Serialize(share, Json));
        }

        if (NoReply().IsMatch(fromAddress) || actorName is not null)
            return new(MailKind.Notification, actorName, actorVia, null);

        return new(MailKind.Email, null, null, null);
    }

    /// <summary>
    /// A no-reply, notification, share-notice or bounce address (KF-39). Mail from one is never from a
    /// person of its own; a notice sent for someone resolves to the person behind it instead.
    /// </summary>
    public static bool IsAutomatedAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var trimmed = address.Trim();
        return NoReply().IsMatch(trimmed) || ShareSender().IsMatch(trimmed)
            || trimmed.StartsWith("postmaster@", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The first event of an iCalendar text: title, start, end, organizer, guests, meeting link, location.</summary>
    public static MeetingDetails? ParseCalendar(string calendarText)
    {
        var unfolded = Folding().Replace(calendarText, "");
        string? title = null, organizer = null, organizerAddress = null, link = null, location = null;
        MeetingTime? start = null, end = null;
        var guests = new List<string>();
        var inside = false;
        foreach (var rawLine in unfolded.Replace("\r", "").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line == "BEGIN:VEVENT") { inside = true; continue; }
            if (line == "END:VEVENT") break;
            if (!inside) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon];
            var value = line[(colon + 1)..].Replace("\\n", "\n").Replace("\\,", ",").Replace("\\;", ";");
            var parts = key.Split(';');
            var name = parts[0].ToUpperInvariant();
            var parameters = parts.Skip(1).Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].Trim('"'), StringComparer.OrdinalIgnoreCase);
            switch (name)
            {
                case "SUMMARY": title = value; break;
                case "DTSTART": start = ParseTime(value, parameters.GetValueOrDefault("TZID")); break;
                case "DTEND": end = ParseTime(value, parameters.GetValueOrDefault("TZID")); break;
                case "X-GOOGLE-CONFERENCE": link = value; break;
                case "LOCATION": location = string.IsNullOrWhiteSpace(value) ? null : value; break;
                case "ORGANIZER":
                    organizer = parameters.GetValueOrDefault("CN") ?? StripMailto(value);
                    organizerAddress = StripMailto(value).Contains('@') ? StripMailto(value).Trim().ToLowerInvariant() : null;
                    break;
                case "ATTENDEE": guests.Add(parameters.GetValueOrDefault("CN") ?? StripMailto(value)); break;
            }
        }
        if (title is null && start is null && organizer is null) return null;
        return new MeetingDetails(title, start, end, organizer, guests, link ?? MeetingLinkIn(location), location, organizerAddress);
    }

    private static MeetingTime ParseTime(string value, string? timeZoneId)
    {
        if (value.EndsWith('Z') && DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
            return new MeetingTime(utc, null, null);
        if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new MeetingTime(null, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), timeZoneId);
        if (value.Length >= 15 && DateTime.TryParseExact(value[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            if (timeZoneId is not null)
            {
                try
                {
                    var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                    return new MeetingTime(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone),
                        local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), timeZoneId);
                }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
                {
                    // Unknown zone name: keep the local time and the zone label as written.
                }
            }
            return new MeetingTime(null, local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), timeZoneId);
        }
        return new MeetingTime(null, value, timeZoneId);
    }

    private static string StripMailto(string value) =>
        value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;

    private static string? MeetingLinkIn(string? text) =>
        text is null ? null : MeetingLink().Match(text) is { Success: true } m ? m.Value : null;

    private static string WebUtilityDecode(string url) => System.Net.WebUtility.HtmlDecode(url);

    private static string? AppFor(string? url)
    {
        if (url is null) return null;
        if (url.Contains("docs.google.com/spreadsheets", StringComparison.OrdinalIgnoreCase)) return "Google Sheets";
        if (url.Contains("docs.google.com/document", StringComparison.OrdinalIgnoreCase)) return "Google Docs";
        if (url.Contains("docs.google.com/presentation", StringComparison.OrdinalIgnoreCase)) return "Google Slides";
        if (url.Contains("drive.google.com", StringComparison.OrdinalIgnoreCase)) return "Google Drive";
        if (url.Contains("sharepoint.com", StringComparison.OrdinalIgnoreCase)) return "SharePoint";
        if (url.Contains("onedrive.live.com", StringComparison.OrdinalIgnoreCase) || url.Contains("1drv.ms", StringComparison.OrdinalIgnoreCase)) return "OneDrive";
        return null;
    }

    [GeneratedRegex(@"^(.*?)\s*\(via ([^)]+)\)\s*$")]
    private static partial Regex Via();

    [GeneratedRegex(@"^""?(.*?)\s*\(via ([^)]+)\)""?\s*<")]
    private static partial Regex ViaInHeader();

    [GeneratedRegex(@"^(updated )?invitation:|^canceled event|^cancelled event", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingSubject();

    [GeneratedRegex(@"^drive-shares(-dm)?-noreply@google\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex ShareSender();

    [GeneratedRegex(@"^(document|spreadsheet|folder|presentation|file|form|drawing|item|video)s? shared with you:\s*""?(.+?)""?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ShareSubject();

    [GeneratedRegex(@"^(.+?) (?:has )?shared (?:the (?:file|folder) )?[""“']?(.+?)[""”']? with you\.?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedShareSubject();

    [GeneratedRegex(@"(^|[._-])(no-?reply|do-?not-?reply|notifications?|mailer-daemon)@|^msonlineservicesteam@", RegexOptions.IgnoreCase)]
    private static partial Regex NoReply();

    [GeneratedRegex(@"https://(?:(?:docs|drive)\.google\.com|[a-z0-9-]+\.sharepoint\.com|onedrive\.live\.com|1drv\.ms)/[^\s<>""')]+", RegexOptions.IgnoreCase)]
    private static partial Regex SharedLink();

    [GeneratedRegex(@"https://[^\s<>""']+")]
    private static partial Regex MeetingLink();

    [GeneratedRegex(@"\r?\n[ \t]")]
    private static partial Regex Folding();
}

public sealed record MeetingTime(DateTime? Utc, string? Local, string? TimeZone);

public sealed record MeetingDetails(string? Title, MeetingTime? Start, MeetingTime? End, string? Organizer,
    IReadOnlyList<string> Guests, string? Link, string? Location, string? OrganizerAddress = null);

public sealed record SharedFileDetails(string Title, string Type, string? Url, string? App);
