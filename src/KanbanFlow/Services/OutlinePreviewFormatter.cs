using KanbanFlow.Services.Exports;

namespace KanbanFlow.Services;

/// <summary>
/// Builds compact plain-English preview excerpts for hover tooltips in the project Outline,
/// reusing <see cref="MirroredDescription"/> sync-header stripping and <see cref="ReportDescriptionParser"/>
/// overview extraction so technical detail blocks stay out of quick previews.
/// </summary>
public static class OutlinePreviewFormatter
{
    public const int DefaultMaxLength = 210;

    public static string BuildExcerpt(string? description, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(description) || maxLength <= 0)
            return string.Empty;

        var scanLimit = MirroredDescription.ScanChars;
        var bounded = description.Length > scanLimit
            ? description[..(char.IsHighSurrogate(description[scanLimit - 1]) ? scanLimit - 1 : scanLimit)]
            : description;

        var trimmedStart = bounded.TrimStart();
        if (trimmedStart.StartsWith("<!--", StringComparison.Ordinal)
            && trimmedStart.Contains("kanbanflow-sync", StringComparison.Ordinal))
        {
            // Delegate unclosed/edge mirror blocks to MirroredDescription's guarded Excerpt first.
            var syncBlock = MirroredDescription.SyncBlock(bounded);
            if (syncBlock is null)
                return string.Empty;

            var afterMirror = bounded[syncBlock.Length..].TrimStart();
            if (string.IsNullOrWhiteSpace(afterMirror))
                return string.Empty;

            var parsedMirrored = ReportDescriptionParser.Split(afterMirror);
            return ReportDescriptionParser.ToPlainText(parsedMirrored.OverviewMarkdown ?? afterMirror, maxLength);
        }

        var parsed = ReportDescriptionParser.Split(bounded);
        var source = parsed.OverviewMarkdown ?? bounded;
        return ReportDescriptionParser.ToPlainText(source, maxLength);
    }
}
