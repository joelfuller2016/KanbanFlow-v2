using System.Text;

namespace KanbanFlow.Services;

/// <summary>
/// UTF-8 helpers for Fleet heartbeat and work-preview text. Runners sometimes
/// post UTF-8 punctuation that was decoded as CP437 or Windows-1252.
/// </summary>
public static class FleetText
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly (string Broken, string Fixed)[] Mojibake =
    [
        ("ΓÇô", "–"),
        ("ΓÇö", "—"),
        ("ΓÇÖ", "’"),
        ("ΓÇ£", "“"),
        ("ΓÇ¥", "”"),
        ("ΓÇ˜", "‘"),
        ("ΓÇª", "…"),
        ("â€“", "–"),
        ("â€”", "—"),
        ("â€™", "’"),
        ("â€œ", "“"),
        ("â€\u009d", "”"),
        ("â€˜", "‘"),
        ("â€¦", "…"),
        ("â€¢", "•")
    ];

    public static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return StrictUtf8.GetString(bytes);
    }

    public static string? Repair(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var text = value;
        foreach (var (broken, repaired) in Mojibake)
            text = text.Replace(broken, repaired, StringComparison.Ordinal);
        return text;
    }
}
