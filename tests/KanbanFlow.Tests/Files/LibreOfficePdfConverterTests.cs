using KanbanFlow.Services.Files;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// KF-42: finding LibreOffice, and running the real converter against a stand-in <c>soffice</c>
/// script that behaves like LibreOffice's command line (it writes <c>input.pdf</c> into its working
/// directory, which the converter also passes as <c>--outdir</c>).
/// </summary>
public sealed class LibreOfficePdfConverterTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "kf-soffice-tests", Guid.NewGuid().ToString("N"));

    public LibreOfficePdfConverterTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Locator_UsesAConfiguredPath_AndTreatsAnyOtherValueAsOff()
    {
        var exists = new HashSet<string>(StringComparer.Ordinal) { "/opt/lo/soffice", "/usr/bin/soffice" };

        Assert.Equal("/opt/lo/soffice", SofficeLocator.Find("/opt/lo/soffice", _ => "/usr/bin", exists.Contains, isWindows: false));
        Assert.Equal("/opt/lo/soffice", SofficeLocator.Find("\"/opt/lo/soffice\"", _ => null, exists.Contains, isWindows: false));
        Assert.Null(SofficeLocator.Find("off", _ => "/usr/bin", exists.Contains, isWindows: false));
    }

    [Fact]
    public void Locator_SearchesPathThenTheUsualInstallFolders()
    {
        var onPath = Path.Combine("tools", "lo", "soffice");
        Assert.Equal(onPath, SofficeLocator.Find(null,
            name => name == "PATH" ? $"/nothing-here:{Path.Combine("tools", "lo")}" : null,
            path => path == onPath, isWindows: false));

        Assert.Equal("/usr/bin/soffice", SofficeLocator.Find(null, _ => null, path => path == "/usr/bin/soffice", isWindows: false));

        var windowsInstall = Path.Combine(@"C:\Program Files", "LibreOffice", "program", "soffice.exe");
        Assert.Equal(windowsInstall, SofficeLocator.Find(null,
            name => name == "ProgramFiles" ? @"C:\Program Files" : null,
            path => path == windowsInstall, isWindows: true));

        var windowsPath = Path.Combine(@"D:\LibreOffice\program", "soffice.exe");
        Assert.Equal(windowsPath, SofficeLocator.Find(null,
            name => name == "PATH" ? @"C:\Windows;""D:\LibreOffice\program""" : null,
            path => path == windowsPath, isWindows: true));

        Assert.Null(SofficeLocator.Find(null, _ => "/usr/local/bin", _ => false, isWindows: false));
    }

    [Fact]
    public async Task Convert_RunsSofficeHeadless_CachesTheResult_AndReusesItForIdenticalContent()
    {
        var soffice = WriteFakeSoffice(FakeSofficeBehavior.WritePdf);
        using var converter = Converter(soffice);
        var deck = WriteInput("deck.pptx", "slide content");
        var copy = WriteInput("copy-of-deck.pptx", "slide content");

        Assert.True(converter.IsAvailable);
        Assert.Equal(soffice, converter.ExecutablePath);

        var first = await converter.ConvertAsync(deck);
        Assert.False(first.FromCache);
        Assert.True(LibreOfficePdfConverter.IsPdf(first.PdfPath));
        Assert.StartsWith(Path.Combine(root, "cache", "pdf"), first.PdfPath, StringComparison.Ordinal);
        Assert.Equal(new FileInfo(first.PdfPath).Length, first.SizeBytes);

        var arguments = await File.ReadAllTextAsync(Path.Combine(root, "args.txt"));
        Assert.Contains("--headless", arguments, StringComparison.Ordinal);
        Assert.Contains("--convert-to pdf", arguments, StringComparison.Ordinal);
        Assert.Contains("--outdir", arguments, StringComparison.Ordinal);
        Assert.Contains("-env:UserInstallation=file:", arguments, StringComparison.Ordinal);
        Assert.Contains("input.pptx", arguments, StringComparison.Ordinal);

        var second = await converter.ConvertAsync(copy);
        Assert.True(second.FromCache);
        Assert.Equal(first.PdfPath, second.PdfPath);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "runs.txt")));

        var changed = WriteInput("deck-v2.pptx", "different slides");
        var third = await converter.ConvertAsync(changed);
        Assert.False(third.FromCache);
        Assert.NotEqual(first.PdfPath, third.PdfPath);
        Assert.Equal(2, (await File.ReadAllLinesAsync(Path.Combine(root, "runs.txt"))).Length);
    }

    [Fact]
    public async Task Convert_ReportsAFailure_WhenNoPdfIsProduced()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.FailWithoutOutput));

        var error = await Assert.ThrowsAsync<OfficeConversionFailedException>(() => converter.ConvertAsync(WriteInput("broken.pptx", "x")));

        Assert.Contains("did not produce a PDF", error.Message, StringComparison.Ordinal);
        Assert.Contains("exit code 3", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root, "cache", "pdf")) && Directory.EnumerateFiles(Path.Combine(root, "cache", "pdf"), "*.pdf").Any());
    }

    [Fact]
    public async Task Convert_StopsLibreOffice_AfterTheTimeout()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.Hang), TimeSpan.FromSeconds(2));
        var started = DateTime.UtcNow;

        var error = await Assert.ThrowsAsync<OfficeConversionFailedException>(() => converter.ConvertAsync(WriteInput("slow.pptx", "x")));

        Assert.Contains("did not finish", error.Message, StringComparison.Ordinal);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "the hung converter was not stopped at its timeout");
    }

    [Fact]
    public async Task Convert_ReportsALibreOfficeThatCannotStart_AsAFailedConversion()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.NotAProgram));

        var error = await Assert.ThrowsAsync<OfficeConversionFailedException>(() => converter.ConvertAsync(WriteInput("deck.pptx", "x")));

        Assert.Contains("Could not start LibreOffice", error.Message, StringComparison.Ordinal);
        Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException);
    }

    [Fact]
    public async Task Convert_ReportsAFileItCannotRead_AsAFailedConversion()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.WritePdf));
        var deck = WriteInput("locked.pptx", "slides");

        // Held without sharing, as another program can: reading it fails with a sharing violation.
        using var held = new FileStream(deck, FileMode.Open, FileAccess.Read, FileShare.None);
        var error = await Assert.ThrowsAsync<OfficeConversionFailedException>(() => converter.ConvertAsync(deck));

        Assert.Contains("could not read or write", error.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
    }

    [Fact]
    public async Task Convert_RemovesItsCopyInTheCache_WhenThePdfCannotBeMovedIntoPlace()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.WritePdf));
        var deck = WriteInput("deck.pptx", "slides to save");
        var cache = Path.Combine(root, "cache", "pdf");
        // A folder where the cached PDF goes: the copy into the cache works, and the move onto it fails.
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(deck)));
        Directory.CreateDirectory(Path.Combine(cache, hash + ".pdf"));

        var error = await Assert.ThrowsAsync<OfficeConversionFailedException>(() => converter.ConvertAsync(deck));

        Assert.Contains("could not read or write", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(cache, ".tmp-*"));
    }

    [Fact]
    public async Task Convert_PrunesCopiesAStoppedConversionLeftInTheCache_ButNotARecentOne()
    {
        using var converter = Converter(WriteFakeSoffice(FakeSofficeBehavior.WritePdf));
        var cache = Path.Combine(root, "cache", "pdf");
        Directory.CreateDirectory(cache);
        var stale = Path.Combine(cache, ".tmp-stale");
        var recent = Path.Combine(cache, ".tmp-recent");
        await File.WriteAllTextAsync(stale, "%PDF-1.4 partial");
        await File.WriteAllTextAsync(recent, "%PDF-1.4 partial");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));

        await converter.ConvertAsync(WriteInput("deck.pptx", "slides"));

        Assert.False(File.Exists(stale), "a copy left by a conversion that stopped an hour ago is pruned");
        Assert.True(File.Exists(recent), "a copy another conversion may still be moving is kept");
    }

    [Fact]
    public async Task Convert_WithoutLibreOffice_ReportsItIsUnavailable()
    {
        using var converter = Converter(Path.Combine(root, "no-such-soffice"));

        Assert.False(converter.IsAvailable);
        await Assert.ThrowsAsync<OfficeConversionUnavailableException>(() => converter.ConvertAsync(WriteInput("deck.pptx", "x")));
    }

    private LibreOfficePdfConverter Converter(string sofficePath, TimeSpan? timeout = null) =>
        new(new FileViewerOptions(Path.Combine(root, "cache"), sofficePath, ConversionTimeout: timeout ?? TimeSpan.FromSeconds(60)),
            NullLogger<LibreOfficePdfConverter>.Instance);

    private string WriteInput(string name, string content)
    {
        var path = Path.Combine(root, "inputs", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string WriteFakeSoffice(FakeSofficeBehavior behavior) => FakeSoffice.Write(root, behavior);
}
