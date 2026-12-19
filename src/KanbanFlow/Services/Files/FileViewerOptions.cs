using System.Globalization;

namespace KanbanFlow.Services.Files;

/// <summary>
/// File viewer settings (KF-42), read once at startup from the <c>FileViewer</c> configuration
/// section (environment variables <c>FileViewer__SofficePath</c> and so on).
/// </summary>
/// <param name="CacheDirectory">Where converted PDFs are kept, under the attachment storage root.</param>
/// <param name="SofficePath">
/// LibreOffice's <c>soffice</c> executable. Null finds it on PATH and in the usual install folders;
/// any value that is not an existing file (for example <c>off</c>) turns PowerPoint conversion off.
/// </param>
/// <param name="LargeFileWarningBytes">Files larger than this ask before they load in the browser.</param>
/// <param name="ConversionTimeout">How long one LibreOffice conversion may run before it is stopped.</param>
public sealed record FileViewerOptions(
    string CacheDirectory,
    string? SofficePath = null,
    long LargeFileWarningBytes = FileViewerOptions.DefaultLargeFileWarningBytes,
    TimeSpan? ConversionTimeout = null)
{
    public const string SectionName = "FileViewer";
    public const long DefaultLargeFileWarningBytes = 10L * 1024 * 1024;
    public static readonly TimeSpan DefaultConversionTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Most converted PDFs kept; the oldest are removed past this.</summary>
    public const int MaxCachedPdfs = 200;

    public TimeSpan EffectiveConversionTimeout => ConversionTimeout ?? DefaultConversionTimeout;

    /// <summary>Reads and validates the section, failing at startup on a malformed number.</summary>
    public static FileViewerOptions FromConfiguration(IConfiguration configuration, string attachmentsRoot)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentsRoot);
        var section = configuration.GetSection(SectionName);

        var largeFileBytes = DefaultLargeFileWarningBytes;
        var rawLarge = section["LargeFileWarningBytes"];
        if (!string.IsNullOrWhiteSpace(rawLarge)
            && (!long.TryParse(rawLarge, NumberStyles.None, CultureInfo.InvariantCulture, out largeFileBytes) || largeFileBytes <= 0))
        {
            throw new InvalidOperationException(
                $"{SectionName}:LargeFileWarningBytes must be a positive whole number of bytes; got '{rawLarge}'.");
        }

        TimeSpan? timeout = null;
        var rawTimeout = section["ConversionTimeoutSeconds"];
        if (!string.IsNullOrWhiteSpace(rawTimeout))
        {
            if (!int.TryParse(rawTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is < 5 or > 1800)
            {
                throw new InvalidOperationException(
                    $"{SectionName}:ConversionTimeoutSeconds must be a whole number from 5 to 1800; got '{rawTimeout}'.");
            }
            timeout = TimeSpan.FromSeconds(seconds);
        }

        var soffice = section["SofficePath"];
        return new FileViewerOptions(
            Path.Combine(attachmentsRoot, "viewer-cache"),
            string.IsNullOrWhiteSpace(soffice) ? null : soffice.Trim(),
            largeFileBytes,
            timeout);
    }
}
