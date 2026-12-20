using System.Net.Mail;
using KanbanFlow.Models.Mail;

namespace KanbanFlow.Services.Mail;

/// <summary>Address and label helpers shared by import, sync and the project mail filters (KF-37).</summary>
public static class MailAddressing
{
    private static readonly char[] ListSeparators = [',', ';', '\n', '\r', ' ', '\t'];

    /// <summary>A valid single email address, trimmed and lower case.</summary>
    public static string NormalizeAddress(string? address)
    {
        var trimmed = (address ?? "").Trim().Trim('<', '>').Trim().ToLowerInvariant();
        if (trimmed.Length is 0 or > 320 || trimmed.Contains(' ') || !MailAddress.TryCreate(trimmed, out var parsed)
            || !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException($"'{address}' is not a valid email address.");
        return trimmed;
    }

    /// <summary>Splits a comma, semicolon or line separated list into trimmed, lower-case, distinct entries.</summary>
    public static IReadOnlyList<string> SplitList(string? list) =>
        (list ?? "").Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The account's own addresses: its address plus its aliases.</summary>
    public static HashSet<string> OwnAddresses(MailAccount account) =>
        new(new[] { account.Address }.Concat(SplitList(account.OwnAddresses)), StringComparer.OrdinalIgnoreCase);

    /// <summary>Own addresses, validated and joined one per line for storage; null when empty.</summary>
    public static string? NormalizeOwnAddresses(string? list)
    {
        var entries = SplitList(list).Select(NormalizeAddress).Distinct(StringComparer.Ordinal).ToList();
        return entries.Count == 0 ? null : string.Join('\n', entries);
    }

    /// <summary>
    /// A participant filter: entries are full addresses or <c>@domain</c> (a bare domain gets the @).
    /// Stored one per line; null when empty.
    /// </summary>
    public static string? NormalizeParticipantFilter(string? list)
    {
        var entries = new List<string>();
        foreach (var entry in SplitList(list))
        {
            if (entry.StartsWith('@'))
            {
                var domain = entry[1..];
                if (domain.Length == 0 || domain.Contains('@') || !domain.Contains('.'))
                    throw new ValidationException($"'{entry}' is not a valid domain filter. Use @example.com.");
                entries.Add(entry);
            }
            else if (entry.Contains('@')) entries.Add(NormalizeAddress(entry));
            else if (entry.Contains('.')) entries.Add("@" + entry);
            else throw new ValidationException($"'{entry}' is neither an email address nor a domain.");
        }
        var distinct = entries.Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count == 0 ? null : string.Join('\n', distinct);
    }

    /// <summary>Labels or folder names, trimmed and distinct, stored comma separated; null when empty.</summary>
    public static string? NormalizeLabels(string? list)
    {
        var entries = (list ?? "").Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return entries.Count == 0 ? null : string.Join(',', entries);
    }

    /// <summary>
    /// Labels as stored on a source: <c>,A,B,</c>, so one label matches with a plain substring test. A comma in a label's
    /// name, and any run of spaces, becomes one space. The case is kept for display; rules match it in any case
    /// (<see cref="LabelRuleKey"/>).
    /// </summary>
    public static string? LabelsKey(IEnumerable<string>? labels)
    {
        var entries = (labels ?? []).Select(LabelText).Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return entries.Count == 0 ? null : "," + string.Join(',', entries) + ",";
    }

    /// <summary>
    /// What a binding's label rule looks for in a stored labels key in lower case: <c>,label,</c>, spaced as
    /// <see cref="LabelsKey"/> spaces it, with its letters A to Z in lower case, as SQLite's <c>lower()</c> folds them.
    /// So "Inbox" matches Gmail's INBOX, and "Client Acme" a label named "Client, Acme".
    /// </summary>
    public static string LabelRuleKey(string label)
    {
        var text = LabelText(label);
        return "," + string.Create(text.Length, text, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++) span[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + 32) : source[i];
        }) + ",";
    }

    private static string LabelText(string label) =>
        string.Join(' ', label.Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static IReadOnlyList<string> LabelsFromKey(string? key) =>
        (key ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Every participant address as <c>|a|b|</c>.</summary>
    public static string ParticipantsKey(IEnumerable<string> addresses)
    {
        var distinct = addresses.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return distinct.Count == 0 ? "|" : "|" + string.Join('|', distinct) + "|";
    }
}
