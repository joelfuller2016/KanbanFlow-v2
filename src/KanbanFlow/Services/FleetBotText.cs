using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

/// <summary>Turns bot-authored text into plain text. Markup is stripped and never stored as HTML.</summary>
public static class FleetBotText
{
    private static readonly Regex ScriptOrStyle = new(
        @"<(script|style)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Tags = new(
        @"<[^>]+>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string RequirePlain(string? value, string name, int maxLength)
    {
        var plain = ToPlain(value);
        if (string.IsNullOrWhiteSpace(plain))
            throw new ValidationException($"{name} is required.");
        if (plain.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        return plain;
    }

    public static string? OptionalPlain(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return RequirePlain(value, name, maxLength);
    }

    public static string Fit(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength) return value;
        if (maxLength <= 1) return value[..maxLength];
        return value[..(maxLength - 1)] + "…";
    }

    public static string ToPlain(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var withoutBlocks = ScriptOrStyle.Replace(value, "");
        var withoutTags = Tags.Replace(withoutBlocks, "");
        var decoded = WebUtility.HtmlDecode(withoutTags).Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal);
        var builder = new StringBuilder(decoded.Length);
        foreach (var ch in decoded)
        {
            if (ch is '\r') continue;
            if (char.IsControl(ch) && ch is not '\n' and not '\t') continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    public static IReadOnlyList<string> ParseDoneWhen(string? doneWhen)
    {
        if (string.IsNullOrWhiteSpace(doneWhen)) return [];
        var items = new List<string>();
        foreach (var raw in doneWhen.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = line[2..].Trim();
            else if (line.Length > 2 && char.IsDigit(line[0]) && line[1] is '.' or ')')
                line = line[2..].Trim();
            if (line.StartsWith("[ ]", StringComparison.Ordinal) || line.StartsWith("[x]", StringComparison.OrdinalIgnoreCase))
                line = line[3..].Trim();
            line = ToPlain(line);
            if (line.Length > 0) items.Add(line);
        }
        if (items.Count == 0)
        {
            var single = ToPlain(doneWhen);
            if (single.Length > 0) items.Add(single);
        }
        return items;
    }
}

public sealed class FleetRateLimitException(string message, TimeSpan remaining) : Exception(message)
{
    public long RetryAfterSeconds { get; } = (long)Math.Ceiling(remaining.TotalSeconds);
}
