using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Ganss.Xss;
using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

namespace KanbanFlow.Services;

public sealed class MarkdownRenderer : IMarkdownRenderer
{
    /// <summary>
    /// The only attributes an <c>&lt;input&gt;</c> is allowed to keep. Markdig renders a task-list
    /// item as <c>&lt;input disabled="disabled" type="checkbox" /&gt;</c>, plus
    /// <c>checked="checked"</c> when ticked - that is the sole reason <c>input</c> is allow-listed
    /// at all, so it is also the whole set.
    /// </summary>
    private static readonly HashSet<string> TaskListCheckboxAttributes =
        new(StringComparer.OrdinalIgnoreCase) { "type", "disabled", "checked" };

    private static readonly string[] SourceLineAttributes = ["data-kf-line", "data-kf-line-end"];

    private static readonly HashSet<string> HeadingTags =
        new(StringComparer.OrdinalIgnoreCase) { "h1", "h2", "h3", "h4", "h5", "h6" };

    // Built-in window/DOM globals blocked so safe heading ids can never clobber globals on document/window.
    private static readonly HashSet<string> BlockedHeadingAnchorIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "window", "document", "location", "body", "head", "top", "self", "parent",
        "frames", "history", "navigator", "screen", "alert", "confirm", "prompt", "eval"
    };

    private static readonly Regex SafeHeadingAnchorRegex =
        new("^[a-z0-9][a-z0-9_-]{0,127}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly MarkdownPipeline _pipeline;
    private readonly MarkdownPipeline _wikiPipeline;
    private readonly HtmlSanitizer _sanitizer;
    private readonly HtmlSanitizer _previewSanitizer;
    private readonly HtmlSanitizer _wikiSanitizer;
    private readonly HtmlSanitizer _wikiPreviewSanitizer;

    public MarkdownRenderer()
    {
        _pipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .Build();

        _wikiPipeline = new MarkdownPipelineBuilder()
            .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
            .UseAdvancedExtensions()
            .Build();

        _sanitizer = CreateBaseSanitizer();
        _previewSanitizer = CreatePreviewSanitizer();
        _wikiSanitizer = CreateWikiSanitizer(includeSourceLines: false);
        _wikiPreviewSanitizer = CreateWikiSanitizer(includeSourceLines: true);
    }

    private static HtmlSanitizer CreateBaseSanitizer()
    {
        var sanitizer = new HtmlSanitizer();

        // Inline style remains available for benign emphasis and Markdig GenericAttributes, but
        // its property set is closed rather than inherited from HtmlSanitizer's broad defaults
        // (#381). Layout, positioning, sizing, stacking and transform properties let stored
        // Markdown cover the viewport or escape its panel, so only colour/text presentation
        // survives. Keep the attribute explicit so later default-attribute hardening cannot
        // silently strip the six permitted declarations along with the dangerous ones.
        sanitizer.AllowedAttributes.Add("style");
        sanitizer.AllowedCssProperties.Clear();
        foreach (var property in new[]
        {
            "color", "background-color",
            "font-weight", "font-style",
            "text-decoration", "text-align"
        })
        {
            sanitizer.AllowedCssProperties.Add(property);
        }

        sanitizer.AllowedTags.Clear();
        // Allow tags Markdig actually emits with UseAdvancedExtensions on. Notably:
        //   - <del> for strikethrough (~~text~~)
        //   - <input type="checkbox"> for task lists (scoped to that exact shape below)
        //   - <sup> for footnote refs
        // Missing tags here silently strip the rendered output even though Markdig produces it.
        foreach (var tag in new[]
        {
            "p", "h1", "h2", "h3", "h4", "h5", "h6",
            "a", "ul", "ol", "li",
            "code", "pre", "blockquote",
            "strong", "em", "del", "sup",
            "table", "thead", "tbody", "tr", "td", "th",
            "hr", "br", "img",
            "input"
        })
        {
            sanitizer.AllowedTags.Add(tag);
        }

        // Markdig task lists emit <input disabled="disabled" type="checkbox" /> (plus
        // checked="checked" when ticked), so those THREE attributes have to survive.
        //
        // They are deliberately REMOVED from AllowedAttributes (#340) rather than added to it. That
        // set is GLOBAL - the library offers no per-tag allow-list - so while they sit in it they
        // are permitted on every allowed element: <p type="submit"> and <a href=... checked> both
        // survived. Scoping is enforced separately, by the two handlers below.
        //
        // Remove, not just "stop adding": all three are already in HtmlSanitizer's DEFAULT
        // AllowedAttributes (95 entries in 9.1.974, measured), so the three Add() calls this
        // replaces were no-ops and deleting them alone would have changed nothing.
        sanitizer.AllowedAttributes.Remove("type");
        sanitizer.AllowedAttributes.Remove("disabled");
        sanitizer.AllowedAttributes.Remove("checked");

        sanitizer.RemovingAttribute += (_, e) =>
        {
            if (e.Tag.LocalName.Equals("input", StringComparison.OrdinalIgnoreCase)
                && TaskListCheckboxAttributes.Contains(e.Attribute.LocalName))
            {
                e.Cancel = true;
            }
        };

        // Closed-set guard on <input> itself (#340). PostProcessDom removes any non-disabled-checkbox
        // <input> and strips all non-whitelisted attributes on surviving checkboxes.
        sanitizer.PostProcessDom += (_, e) =>
        {
            foreach (var input in e.Document.QuerySelectorAll("input").ToList())
            {
                if (!IsTaskListCheckbox(input))
                {
                    input.Remove();
                    continue;
                }

                foreach (var attribute in input.Attributes
                             .Where(a => !TaskListCheckboxAttributes.Contains(a.LocalName))
                             .ToList())
                {
                    input.RemoveAttribute(attribute.NamespaceUri, attribute.LocalName);
                }
            }
        };

        return sanitizer;
    }

    private static HtmlSanitizer CreatePreviewSanitizer() =>
        ConfigurePreviewSourceLineSanitizer(CreateBaseSanitizer());

    private static HtmlSanitizer ConfigurePreviewSourceLineSanitizer(HtmlSanitizer sanitizer)
    {
        foreach (var attr in SourceLineAttributes)
            sanitizer.AllowedAttributes.Add(attr);

        sanitizer.PostProcessDom += (_, e) =>
        {
            foreach (var element in e.Document.All.ToList())
            {
                foreach (var attr in SourceLineAttributes)
                {
                    var val = element.GetAttribute(attr);
                    if (val is not null
                        && (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0))
                    {
                        element.RemoveAttribute(attr);
                    }
                }
            }
        };

        return sanitizer;
    }

    private static HtmlSanitizer CreateWikiSanitizer(bool includeSourceLines)
    {
        var sanitizer = CreateBaseSanitizer();
        // Keep id off AllowedAttributes so only heading elements (h1..h6) with safe slugs retain anchors.
        sanitizer.AllowedAttributes.Remove("id");

        sanitizer.RemovingAttribute += (_, e) =>
        {
            if (HeadingTags.Contains(e.Tag.LocalName)
                && e.Attribute.LocalName.Equals("id", StringComparison.OrdinalIgnoreCase)
                && IsSafeHeadingAnchorId(e.Attribute.Value))
            {
                e.Cancel = true;
            }
        };

        sanitizer.PostProcessDom += (_, e) =>
        {
            foreach (var element in e.Document.QuerySelectorAll("[id]").ToList())
            {
                if (!HeadingTags.Contains(element.LocalName) || !IsSafeHeadingAnchorId(element.GetAttribute("id")))
                    element.RemoveAttribute("id");
            }
        };

        return includeSourceLines ? ConfigurePreviewSourceLineSanitizer(sanitizer) : sanitizer;
    }

    private static bool IsSafeHeadingAnchorId(string? value) =>
        !string.IsNullOrEmpty(value)
        && SafeHeadingAnchorRegex.IsMatch(value)
        && !BlockedHeadingAnchorIds.Contains(value);

    /// <summary>
    /// True only for the shape Markdig emits for a task-list item: a checkbox that is disabled.
    /// Requiring <c>disabled</c> keeps an injected interactive checkbox out as well.
    /// </summary>
    private static bool IsTaskListCheckbox(IElement input) =>
        string.Equals(input.GetAttribute("type"), "checkbox", StringComparison.OrdinalIgnoreCase)
        && input.HasAttribute("disabled");

    public string RenderToSafeHtml(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return string.Empty;

        var html = Markdown.ToHtml(markdown, _pipeline);
        return _sanitizer.Sanitize(html);
    }

    public string RenderToSafeHtmlWithSourceLines(string? markdown) =>
        RenderWithSourceLines(markdown, _pipeline, _previewSanitizer);

    public string RenderToSafeHtmlForWiki(string? markdown, bool includeSourceLines = false)
    {
        if (string.IsNullOrEmpty(markdown))
            return string.Empty;

        if (includeSourceLines)
            return RenderWithSourceLines(markdown, _wikiPipeline, _wikiPreviewSanitizer);

        var html = Markdown.ToHtml(markdown, _wikiPipeline);
        return _wikiSanitizer.Sanitize(html);
    }

    private static string RenderWithSourceLines(string? markdown, MarkdownPipeline pipeline, HtmlSanitizer sanitizer)
    {
        if (string.IsNullOrEmpty(markdown))
            return string.Empty;

        var lineStarts = ComputeLineStarts(markdown);
        var document = Markdown.Parse(markdown, pipeline);

        foreach (var block in document.Descendants<Block>())
        {
            if (block is not (HeadingBlock or ParagraphBlock or ListItemBlock or FencedCodeBlock
                or CodeBlock or QuoteBlock or ThematicBreakBlock or TableRow))
            {
                continue;
            }

            var startLine = block.Line > 0 || block.Span.Start == 0
                ? block.Line + 1
                : GetOneBasedLine(lineStarts, block.Span.Start);
            var endOffset = Math.Clamp(block.Span.End, block.Span.Start, Math.Max(0, markdown.Length - 1));
            var endLine = Math.Max(startLine, GetOneBasedLine(lineStarts, endOffset));

            var attrs = block.GetAttributes();
            attrs.AddPropertyIfNotExist("data-kf-line", startLine.ToString(CultureInfo.InvariantCulture));
            attrs.AddPropertyIfNotExist("data-kf-line-end", endLine.ToString(CultureInfo.InvariantCulture));
        }

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer);
        pipeline.Setup(renderer);
        renderer.Render(document);
        writer.Flush();

        return sanitizer.Sanitize(writer.ToString());
    }

    private static List<int> ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                starts.Add(i + 1);
            }
            else if (ch == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return starts;
    }

    private static int GetOneBasedLine(List<int> lineStarts, int offset)
    {
        var idx = lineStarts.BinarySearch(offset);
        if (idx >= 0)
            return idx + 1;

        var preceding = (~idx) - 1;
        return Math.Max(1, preceding + 1);
    }
}
