using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>Visual icon classification metadata for the Task-as-Folder explorer tree.</summary>
public sealed record TaskFolderIconInfo(string Kind, string Label, string BadgeText, string ColorHex);

/// <summary>
/// Pure, DB-free classifier returning distinct icons, accessible labels, extension badges, and
/// accent colors for root task folders, nested subtask folders, leaf subtasks, linked wiki docs,
/// web links, and attachment filetypes.
/// </summary>
public static class TaskFolderIcons
{
    public const string LinkContentType = "text/uri-list";

    public static TaskFolderIconInfo ForPhaseFolder(string? phaseColor = null) =>
        new(
            "phase-folder",
            "Phase folder",
            "PHASE",
            string.IsNullOrWhiteSpace(phaseColor) ? "#2563eb" : phaseColor);

    public static TaskFolderIconInfo ForTaskFolder(
        bool isRoot,
        bool isExpanded,
        bool hasChildren,
        bool isDone)
    {
        if (isRoot)
        {
            return new(
                isExpanded ? "task-folder-open" : "task-folder",
                "Task folder",
                "TASK",
                "#d97706");
        }

        var color = isDone ? "#16a34a" : "#2563eb";
        if (hasChildren)
        {
            return new(
                isExpanded ? "subtask-folder-open" : "subtask-folder",
                "Subtask folder",
                "SUB",
                color);
        }

        return new(
            "subtask-leaf",
            "Subtask",
            "STEP",
            isDone ? "#16a34a" : "#3b82f6");
    }

    public static TaskFolderIconInfo ForDocument() =>
        new("wiki-doc", "Documentation page", "DOC", "#6366f1");

    public static TaskFolderIconInfo ForAttachment(TaskAttachment? attachment) =>
        attachment is null
            ? new("file", "File attachment", "FILE", "#6b7280")
            : ForFile(attachment.FileName, attachment.ContentType, attachment.SourceUrl);

    public static TaskFolderIconInfo ForFile(string? fileName, string? contentType, string? sourceUrl = null)
    {
        var cleanMime = (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
        if (cleanMime == LinkContentType
            || (!string.IsNullOrWhiteSpace(sourceUrl)
                && string.IsNullOrWhiteSpace(Path.GetExtension(fileName ?? string.Empty))
                && cleanMime is "" or "application/octet-stream"
                && (sourceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || sourceUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))))
        {
            return new("link", "Web link", "LINK", "#0284c7");
        }

        var rawExt = Path.GetExtension((fileName ?? string.Empty).Trim()).TrimStart('.').ToLowerInvariant();
        var badge = rawExt.Length is > 0 and <= 5 ? rawExt.ToUpperInvariant() : null;

        if (rawExt == "pdf" || cleanMime == "application/pdf")
            return new("pdf", "PDF document", "PDF", "#dc2626");

        if (rawExt is "xlsx" or "xls" or "xlsm" or "csv" or "tsv" or "ods"
            || cleanMime == "text/csv"
            || cleanMime.Contains("spreadsheet", StringComparison.Ordinal)
            || cleanMime.Contains("excel", StringComparison.Ordinal))
        {
            return new("spreadsheet", "Spreadsheet", badge ?? "XLS", "#16a34a");
        }

        if (rawExt is "docx" or "doc" or "rtf" or "odt"
            || cleanMime.Contains("wordprocessing", StringComparison.Ordinal)
            || cleanMime.Contains("msword", StringComparison.Ordinal))
        {
            return new("word", "Word document", badge ?? "DOC", "#2563eb");
        }

        if (rawExt is "pptx" or "ppt" or "key" or "odp"
            || cleanMime.Contains("presentation", StringComparison.Ordinal)
            || cleanMime.Contains("powerpoint", StringComparison.Ordinal))
        {
            return new("presentation", "Presentation", badge ?? "PPT", "#ea580c");
        }

        if (rawExt is "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "svg" or "ico" or "tif" or "tiff"
            || cleanMime.StartsWith("image/", StringComparison.Ordinal))
        {
            return new("image", "Image", badge ?? "IMG", "#0d9488");
        }

        if (rawExt is "mp4" or "webm" or "mov" or "avi" or "mkv" or "m4v"
            || cleanMime.StartsWith("video/", StringComparison.Ordinal))
        {
            return new("video", "Video", badge ?? "VID", "#9333ea");
        }

        if (rawExt is "mp3" or "wav" or "ogg" or "m4a" or "flac" or "aac"
            || cleanMime.StartsWith("audio/", StringComparison.Ordinal))
        {
            return new("audio", "Audio", badge ?? "AUD", "#db2777");
        }

        if (rawExt is "cs" or "js" or "mjs" or "cjs" or "ts" or "tsx" or "jsx" or "py" or "sql"
                or "json" or "yaml" or "yml" or "xml" or "html" or "htm" or "css" or "scss"
                or "ps1" or "sh" or "bash" or "razor" or "csproj" or "sln" or "bicep" or "tf" or "config"
            || cleanMime is "application/json" or "text/javascript" or "application/javascript" or "application/xml" or "text/xml")
        {
            return new("code", "Code / Data file", badge ?? "CODE", "#475569");
        }

        if (rawExt is "md" or "markdown" or "txt" or "log"
            || cleanMime is "text/plain" or "text/markdown")
        {
            return new("markdown", "Text / Markdown", badge ?? "TXT", "#64748b");
        }

        if (rawExt is "zip" or "7z" or "tar" or "gz" or "tgz" or "rar"
            || cleanMime.Contains("zip", StringComparison.Ordinal)
            || cleanMime.Contains("compressed", StringComparison.Ordinal))
        {
            return new("archive", "Archive", badge ?? "ZIP", "#b45309");
        }

        return new("file", "File attachment", badge ?? "FILE", "#6b7280");
    }
}
