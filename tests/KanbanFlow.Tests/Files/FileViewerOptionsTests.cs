using KanbanFlow.Services.Files;
using Microsoft.Extensions.Configuration;

namespace KanbanFlow.Tests.Files;

/// <summary>KF-42: the FileViewer configuration section, read once at startup.</summary>
public sealed class FileViewerOptionsTests
{
    private static readonly string AttachmentsRoot = Path.Combine(Path.GetTempPath(), "kf-viewer-options", "attachments");

    [Fact]
    public void Defaults_ApplyWhenTheSectionIsEmpty()
    {
        var options = FileViewerOptions.FromConfiguration(Configuration(), AttachmentsRoot);

        Assert.Equal(Path.Combine(AttachmentsRoot, "viewer-cache"), options.CacheDirectory);
        Assert.Null(options.SofficePath);
        Assert.Equal(10L * 1024 * 1024, options.LargeFileWarningBytes);
        Assert.Equal(TimeSpan.FromSeconds(120), options.EffectiveConversionTimeout);
    }

    [Fact]
    public void Values_AreReadFromTheFileViewerSection()
    {
        var options = FileViewerOptions.FromConfiguration(Configuration(
            ("FileViewer:SofficePath", "  /opt/libreoffice/program/soffice  "),
            ("FileViewer:LargeFileWarningBytes", "2048"),
            ("FileViewer:ConversionTimeoutSeconds", "30")), AttachmentsRoot);

        Assert.Equal("/opt/libreoffice/program/soffice", options.SofficePath);
        Assert.Equal(2048, options.LargeFileWarningBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), options.EffectiveConversionTimeout);
    }

    [Theory]
    [InlineData("FileViewer:LargeFileWarningBytes", "0")]
    [InlineData("FileViewer:LargeFileWarningBytes", "-5")]
    [InlineData("FileViewer:LargeFileWarningBytes", "ten")]
    [InlineData("FileViewer:ConversionTimeoutSeconds", "4")]
    [InlineData("FileViewer:ConversionTimeoutSeconds", "1801")]
    [InlineData("FileViewer:ConversionTimeoutSeconds", "1.5")]
    public void MalformedNumbers_FailAtStartup(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => FileViewerOptions.FromConfiguration(Configuration((key, value)), AttachmentsRoot));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains(value, error.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();
}
