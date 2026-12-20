using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace KanbanFlow.Services.Mail;

public sealed record ParsedMailAddress(string? Name, string Address);

public sealed record ParsedMailAttachment(string FileName, string? ContentType, string? ContentId, bool IsInline, byte[] Content);

/// <summary>The fields KanbanFlow keeps from one email (KF-37).</summary>
public sealed record ParsedMail(
    string? MessageId,
    string? InReplyTo,
    IReadOnlyList<string> References,
    string Subject,
    ParsedMailAddress? From,
    string? SenderAddress,
    IReadOnlyList<ParsedMailAddress> To,
    IReadOnlyList<ParsedMailAddress> Cc,
    IReadOnlyList<ParsedMailAddress> ReplyTo,
    DateTime? SentAtUtc,
    string? TextBody,
    string? HtmlBody,
    IReadOnlyList<ParsedMailAttachment> Attachments,
    string? CalendarText,
    string? FromHeader = null,
    IReadOnlyList<ParsedMailAddress>? Bcc = null)
{
    /// <summary>
    /// Every sender and recipient address, lower case and distinct. Bcc is included when the email
    /// carries it (the sender's own copy of sent mail), so participant rules match it too.
    /// </summary>
    public IEnumerable<string> ParticipantAddresses =>
        new[] { From }.OfType<ParsedMailAddress>().Concat(To).Concat(Cc).Concat(Bcc ?? [])
            .Select(a => a.Address).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Reads an RFC 5322 email with MimeKit (KF-37).</summary>
public static partial class MailMessageParser
{
    public static ParsedMail Parse(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        using var stream = new MemoryStream(raw, writable: false);
        MimeMessage message;
        try
        {
            message = MimeMessage.Load(stream);
        }
        catch (FormatException ex)
        {
            throw new ValidationException($"The email could not be read: {ex.Message}");
        }
        return Parse(message);
    }

    public static ParsedMail Parse(MimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var attachments = new List<ParsedMailAttachment>();
        string? calendar = null;
        var bodies = BodyTextParts(message);
        foreach (var part in message.BodyParts)
        {
            if (part is TextPart text && text.ContentType.IsMimeType("text", "calendar"))
            {
                calendar ??= text.Text;
                if (!text.IsAttachment) continue;
            }

            if (part is MessagePart attachedEmail)
            {
                using var buffer = new MemoryStream();
                attachedEmail.Message?.WriteTo(buffer);
                var name = attachedEmail.ContentDisposition?.FileName
                    ?? (string.IsNullOrWhiteSpace(attachedEmail.Message?.Subject) ? "attached-email" : attachedEmail.Message!.Subject) + ".eml";
                attachments.Add(new(name, "message/rfc822", null, false, buffer.ToArray()));
                continue;
            }

            if (part is not MimePart mime) continue;
            var contentId = string.IsNullOrWhiteSpace(mime.ContentId) ? null : mime.ContentId.Trim('<', '>');
            var isInlineMedia = contentId is not null && !mime.ContentType.IsMimeType("text", "*") && !mime.IsAttachment;
            // Some mailers, Apple Mail among them, send a file inline with a name and no Content-ID. It is still an
            // attachment, a named text or HTML file too; only the parts the email's own text and HTML bodies come from
            // are left out.
            var isNamedFile = !string.IsNullOrWhiteSpace(mime.FileName) && !bodies.Contains(mime);
            if (!mime.IsAttachment && !isInlineMedia && !isNamedFile) continue;
            if (mime.Content is null) continue;
            using var content = new MemoryStream();
            mime.Content.DecodeTo(content);
            var fileName = mime.FileName;
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = (contentId ?? "attachment") + ExtensionFor(mime.ContentType.MimeType);
            attachments.Add(new(fileName, mime.ContentType.MimeType, contentId, isInlineMedia, content.ToArray()));
        }

        var html = message.HtmlBody;
        var textBody = message.TextBody;
        if (string.IsNullOrWhiteSpace(textBody) && !string.IsNullOrWhiteSpace(html))
            textBody = HtmlToText(html);

        return new ParsedMail(
            NormalizeMessageId(message.MessageId),
            NormalizeMessageId(message.InReplyTo),
            message.References.Select(NormalizeMessageId).OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
            message.Subject ?? "",
            message.From.Mailboxes.Select(ToAddress).FirstOrDefault(),
            message.Sender?.Address is { Length: > 0 } sender ? sender.Trim().ToLowerInvariant() : null,
            message.To.Mailboxes.Select(ToAddress).ToList(),
            message.Cc.Mailboxes.Select(ToAddress).ToList(),
            message.ReplyTo.Mailboxes.Select(ToAddress).ToList(),
            message.Date == DateTimeOffset.MinValue ? null : message.Date.UtcDateTime,
            textBody,
            string.IsNullOrWhiteSpace(html) ? null : html,
            attachments,
            calendar,
            message.Headers[HeaderId.From],
            message.Bcc.Mailboxes.Select(ToAddress).ToList());
    }

    /// <summary>A Message-ID without angle brackets or surrounding space; null when blank.</summary>
    public static string? NormalizeMessageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim().Trim('<', '>').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>The subject without Re:/Fwd: prefixes, lower case, single spaced.</summary>
    public static string SubjectKey(string? subject) =>
        Whitespace().Replace(SubjectPrefix().Replace(subject ?? "", ""), " ").Trim().ToLowerInvariant();

    /// <summary>Plain text from an HTML body: block tags become line breaks, scripts and styles are dropped.</summary>
    public static string HtmlToText(string html)
    {
        var withoutHidden = HiddenBlocks().Replace(html, " ");
        var withBreaks = BlockBreaks().Replace(withoutHidden, "\n");
        var withoutTags = Tags().Replace(withBreaks, "");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        var lines = decoded.Replace("\r", "").Split('\n').Select(l => Whitespace().Replace(l, " ").Trim());
        var builder = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                if (++blank > 1 || builder.Length == 0) continue;
            }
            else blank = 0;
            builder.Append(line).Append('\n');
        }
        return builder.ToString().Trim();
    }

    /// <summary>The first 200 characters of the new text in an email, without quoted earlier mail.</summary>
    public static string Snippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Replace("\r", "").Split('\n');
        var quote = QuoteStart(lines);
        var fresh = string.Join(' ', quote is int at ? lines.Take(at) : lines);
        var collapsed = Whitespace().Replace(fresh, " ").Trim();
        if (collapsed.Length == 0) collapsed = Whitespace().Replace(string.Join(' ', lines), " ").Trim();
        return collapsed.Length <= 200 ? collapsed : collapsed[..200].TrimEnd() + "...";
    }

    /// <summary>
    /// An email's own text, for reading it: quoted lines ("&gt;") and the "On ... wrote:" line that introduces
    /// them are left out, but text written between or after quoted passages (an inline reply) stays. An
    /// Outlook-style or forwarded original ("-----Original Message-----", or From: followed by Sent: or
    /// Date:) ends the text, as nothing after it is new. When nothing of its own is left, the whole body is
    /// kept, as the boundaries were not certain.
    /// </summary>
    public static string WithoutQuotedText(string? body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var lines = body.Replace("\r", "").Split('\n');
        var kept = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (OriginalMessage().IsMatch(line)
                || (HeaderFrom().IsMatch(line) && lines.Skip(i + 1).Take(3).Any(next => HeaderNext().IsMatch(next.Trim()))))
                break;
            if (line.StartsWith('>') || Wrote().IsMatch(line)) continue;
            // "On <date>, <name>" with "wrote:" on the next line.
            if (line.StartsWith("On ", StringComparison.Ordinal) && i + 1 < lines.Length && lines[i + 1].Trim().EndsWith("wrote:", StringComparison.Ordinal))
            {
                i++;
                continue;
            }
            kept.Add(lines[i]);
        }
        var own = string.Join('\n', kept).Trim();
        return own.Length > 0 ? own : body;
    }

    /// <summary>The index of the first line of quoted earlier mail in a reply, if any.</summary>
    public static int? QuoteStart(IReadOnlyList<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (Wrote().IsMatch(line) || OriginalMessage().IsMatch(line)) return i;
            if (line.StartsWith("On ", StringComparison.Ordinal) && i + 1 < lines.Count && lines[i + 1].Trim().EndsWith("wrote:", StringComparison.Ordinal))
                return i;
            if (HeaderFrom().IsMatch(line) && lines.Skip(i + 1).Take(3).Any(next => HeaderNext().IsMatch(next.Trim())))
                return i;
            if (line.StartsWith('>') && i > 0) return i;
        }
        return null;
    }

    private static ParsedMailAddress ToAddress(MailboxAddress mailbox) =>
        new(string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name.Trim().Trim('"'), mailbox.Address.Trim().ToLowerInvariant());

    /// <summary>
    /// The text parts the email's text and HTML bodies come from, as MimeKit picks them: the first part of each type that
    /// is not an attachment and holds that body's text.
    /// </summary>
    private static HashSet<MimeEntity> BodyTextParts(MimeMessage message)
    {
        var parts = new HashSet<MimeEntity>(ReferenceEqualityComparer.Instance);
        foreach (var (subtype, body) in new[] { ("plain", message.TextBody), ("html", message.HtmlBody) })
        {
            if (body is null) continue;
            if (message.BodyParts.OfType<TextPart>().FirstOrDefault(p => !p.IsAttachment && p.ContentType.IsMimeType("text", subtype) && p.Text == body)
                is { } part)
                parts.Add(part);
        }
        return parts;
    }

    private static string ExtensionFor(string mimeType) => mimeType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "application/pdf" => ".pdf",
        "text/calendar" => ".ics",
        _ => ""
    };

    [GeneratedRegex(@"^\s*((re|fw|fwd|aw|wg)\s*(\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex SubjectPrefix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<(script|style|head|title)\b[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenBlocks();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/tr|/h[1-6]|/blockquote|/table|/ul|/ol|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreaks();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"^On\b.*\bwrote:\s*$")]
    private static partial Regex Wrote();

    [GeneratedRegex(@"^-{2,}\s*Original Message\s*-{2,}\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginalMessage();

    [GeneratedRegex(@"^\*?From:\*?\s", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderFrom();

    [GeneratedRegex(@"^\*?(Sent|Date):\*?\s", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderNext();
}
