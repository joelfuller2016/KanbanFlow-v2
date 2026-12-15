using System.Text.RegularExpressions;

namespace KanbanFlow.Services.Exports;

public sealed record ParsedDescription(string? OverviewMarkdown, string? TechnicalDetailsMarkdown);

/// <summary>
/// Separates a card's Markdown description into a plain-English <see cref="ParsedDescription.OverviewMarkdown"/>
/// intended for leadership and readers, and an optional <see cref="ParsedDescription.TechnicalDetailsMarkdown"/>
/// containing technical settings, commands, and workflows.
/// </summary>
public static partial class ReportDescriptionParser
{
    private static readonly string[] OverviewHeaders =
    [
        "### Overview",
        "## Overview",
        "# Overview",
        "### Plain-English Overview",
        "## Plain-English Overview",
        "### Summary",
        "## Summary",
        "### Business Summary",
        "### Executive Summary",
        "- **Overview**",
        "- **Overview:**"
    ];

    private static readonly string[] StripableTechnicalHeaders =
    [
        "### Technical Details & Workflow",
        "## Technical Details & Workflow",
        "### Technical Details",
        "## Technical Details",
        "### Technical Process",
        "## Technical Process",
        "### Technical Explanation",
        "## Technical Explanation",
        "### Implementation Details",
        "## Implementation Details"
    ];

    private static readonly string[] LegacyTechnicalMarkers =
    [
        "- **Summary Metadata**",
        "- **Target Servers"
    ];

    public static ParsedDescription Split(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return new ParsedDescription(null, null);

        var normalized = markdown.Replace("\r\n", "\n").Trim();
        var lines = normalized.Split('\n');

        // Locate explicit overview header (at top of card) and first technical boundary below it.
        var overviewStartIdx = FindFirstMatchingLine(lines, 0, OverviewHeaders);
        var techBoundaryIdx = FindTechnicalBoundaryLine(lines, overviewStartIdx >= 0 ? overviewStartIdx + 1 : 0);

        if (overviewStartIdx >= 0)
        {
            var headerLevel = GetMarkdownHeadingLevel(lines[overviewStartIdx]);
            var contentStart = overviewStartIdx + 1;
            var contentEnd = techBoundaryIdx >= 0 ? techBoundaryIdx : FindNextHeadingOrStop(lines, contentStart, headerLevel);

            var overviewBody = JoinNonEmptyTrimmed(lines, contentStart, contentEnd);
            string? techBody = null;
            if (techBoundaryIdx >= 0)
            {
                techBody = ExtractTechnicalRemainder(lines, techBoundaryIdx);
            }
            else if (contentEnd < lines.Length)
            {
                techBody = JoinNonEmptyTrimmed(lines, contentEnd, lines.Length);
            }

            return new ParsedDescription(
                string.IsNullOrWhiteSpace(overviewBody) ? null : overviewBody,
                string.IsNullOrWhiteSpace(techBody) ? null : techBody);
        }

        // Case B: Prose/overview sits at the top before a technical boundary.
        var anyTechIdx = FindTechnicalBoundaryLine(lines, 0);
        if (anyTechIdx > 0)
        {
            var pre = JoinNonEmptyTrimmed(lines, 0, anyTechIdx);
            var tech = ExtractTechnicalRemainder(lines, anyTechIdx);
            if (!string.IsNullOrWhiteSpace(pre))
                return new ParsedDescription(pre, string.IsNullOrWhiteSpace(tech) ? null : tech);
        }

        // Case C: Legacy technical card starting directly at "- **Summary Metadata**" or "- **Target Servers".
        if (anyTechIdx == 0)
        {
            var whyMatters = ExtractLegacyWhyThisMatters(lines);
            return new ParsedDescription(whyMatters, normalized);
        }

        // Case D: Simple plain-English ticket with no technical sections.
        return new ParsedDescription(normalized, null);
    }

    public static string ToPlainText(string? markdown, int maxChars = 0)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        var text = markdown.Replace("\r\n", "\n");
        text = MarkdownLinkRx().Replace(text, "$1");
        text = MarkdownHeadingRx().Replace(text, "");
        text = BulletPrefixRx().Replace(text, "");
        text = text.Replace("**", "").Replace("__", "").Replace("`", "");
        text = MultiSpaceRx().Replace(text, " ").Trim();

        if (maxChars > 0 && text.Length > maxChars)
        {
            var cut = text.LastIndexOf(' ', Math.Max(0, maxChars - 1));
            var take = cut > maxChars / 2 ? cut : maxChars - 1;
            return string.Concat(text.AsSpan(0, take), "…");
        }

        return text;
    }

    private static string? ExtractLegacyWhyThisMatters(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("- **Why This Step Matters**", StringComparison.OrdinalIgnoreCase))
                continue;

            var collected = new List<string>();
            for (var j = i + 1; j < lines.Length; j++)
            {
                var line = lines[j];
                var t = line.Trim();
                if (t.Length == 0)
                {
                    if (collected.Count > 0) break;
                    continue;
                }

                // Top-level bullet starts the next legacy section.
                if (line.StartsWith("- **", StringComparison.Ordinal))
                    break;

                if (t.StartsWith("- ", StringComparison.Ordinal))
                    collected.Add(ToPlainText(t[2..]));
                else
                    collected.Add(ToPlainText(t));
            }

            var joined = string.Join(" ", collected).Trim();
            return string.IsNullOrWhiteSpace(joined) ? null : joined;
        }

        return null;
    }

    private static string? ExtractTechnicalRemainder(string[] lines, int boundaryIdx)
    {
        if (boundaryIdx < 0 || boundaryIdx >= lines.Length)
            return null;

        var start = MatchesAnyHeader(lines[boundaryIdx], StripableTechnicalHeaders)
            ? boundaryIdx + 1
            : boundaryIdx;

        return JoinNonEmptyTrimmed(lines, start, lines.Length);
    }

    private static int FindFirstMatchingLine(string[] lines, int startIdx, string[] candidates)
    {
        for (var i = startIdx; i < lines.Length; i++)
        {
            if (MatchesAnyHeader(lines[i], candidates))
                return i;
        }

        return -1;
    }

    private static int FindTechnicalBoundaryLine(string[] lines, int startIdx)
    {
        for (var i = startIdx; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (MatchesAnyHeader(trimmed, StripableTechnicalHeaders))
                return i;

            foreach (var marker in LegacyTechnicalMarkers)
            {
                if (trimmed.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return -1;
    }

    private static int FindNextHeadingOrStop(string[] lines, int startIdx, int overviewLevel)
    {
        for (var i = startIdx; i < lines.Length; i++)
        {
            var lvl = GetMarkdownHeadingLevel(lines[i]);
            if (lvl > 0 && (overviewLevel <= 0 || lvl <= overviewLevel))
                return i;
        }

        return lines.Length;
    }

    private static bool MatchesAnyHeader(string line, string[] headers)
    {
        var trimmed = line.Trim();
        foreach (var h in headers)
        {
            if (string.Equals(trimmed, h, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static int GetMarkdownHeadingLevel(string line)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith('#'))
            return 0;

        var count = 0;
        while (count < trimmed.Length && trimmed[count] == '#')
            count++;

        return count is >= 1 and <= 6 && (count == trimmed.Length || char.IsWhiteSpace(trimmed[count]))
            ? count
            : 0;
    }

    private static string? JoinNonEmptyTrimmed(string[] lines, int startInclusive, int endExclusive)
    {
        if (startInclusive >= endExclusive)
            return null;

        var text = string.Join('\n', lines[startInclusive..endExclusive]).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLinkRx();

    [GeneratedRegex(@"(?m)^#{1,6}\s+")]
    private static partial Regex MarkdownHeadingRx();

    [GeneratedRegex(@"(?m)^\s*[-*]\s+")]
    private static partial Regex BulletPrefixRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRx();
}
