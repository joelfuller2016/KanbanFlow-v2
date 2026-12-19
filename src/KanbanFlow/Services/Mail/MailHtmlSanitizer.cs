using Ganss.Xss;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Cleans an email's HTML body before it is stored (KF-37): scripts, frames, forms and event
/// handlers are removed, and links may only use http, https, mailto, cid (inline images) and data.
/// The reader also shows the result in a sandboxed frame.
/// </summary>
public sealed class MailHtmlSanitizer
{
    private readonly HtmlSanitizer _sanitizer;

    public MailHtmlSanitizer()
    {
        _sanitizer = new HtmlSanitizer();
        foreach (var scheme in new[] { "mailto", "cid", "data" })
            _sanitizer.AllowedSchemes.Add(scheme);
        foreach (var tag in new[] { "form", "input", "button", "select", "option", "textarea", "fieldset", "legend", "label" })
            _sanitizer.AllowedTags.Remove(tag);
        _sanitizer.AllowDataAttributes = false;
    }

    public string? Sanitize(string? html) =>
        string.IsNullOrWhiteSpace(html) ? null : _sanitizer.Sanitize(html);
}
