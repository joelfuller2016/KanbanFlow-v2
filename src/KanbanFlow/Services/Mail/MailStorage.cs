using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Keeps each email's original source and its attachments on disk (KF-37), under a <c>mail</c>
/// folder beside the task attachments. Files are named by the email's content hash, so the same
/// email is written once. The database stores only the relative paths.
/// </summary>
public sealed partial class MailStorage
{
    public MailStorage(string attachmentsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentsRoot);
        Root = Path.GetFullPath(Path.Combine(attachmentsRoot, "mail"));
    }

    public string Root { get; }

    public static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Writes the original source once and returns its relative path.</summary>
    public async Task<string> SaveRawAsync(string contentHash, byte[] raw, CancellationToken ct)
    {
        ValidateHash(contentHash);
        var relative = $"raw/{contentHash[..2]}/{contentHash}.eml";
        await WriteOnceAsync(relative, raw, ct);
        return relative;
    }

    /// <summary>Writes one attachment of an email and returns its relative path.</summary>
    public async Task<string> SaveAttachmentAsync(string contentHash, int index, string fileName, byte[] content, CancellationToken ct)
    {
        ValidateHash(contentHash);
        var relative = $"files/{contentHash}/{index}-{SafeFileName(fileName)}";
        await WriteOnceAsync(relative, content, ct);
        return relative;
    }

    /// <summary>Resolves a stored relative path, refusing anything outside the storage root.</summary>
    public string Resolve(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var full = Path.GetFullPath(Path.Combine(Root, relativePath));
        var rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The stored mail path is outside the mail storage folder.");
        return full;
    }

    public bool Exists(string relativePath) => File.Exists(Resolve(relativePath));

    public Stream OpenRead(string relativePath) =>
        new FileStream(Resolve(relativePath), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

    public Task<byte[]> ReadAllBytesAsync(string relativePath, CancellationToken ct) =>
        File.ReadAllBytesAsync(Resolve(relativePath), ct);

    /// <summary>Removes an email's original source and attachment folder; missing files are ignored.</summary>
    public void DeleteMessageFiles(string contentHash, string? rawPath)
    {
        ValidateHash(contentHash);
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            var raw = Resolve(rawPath);
            if (File.Exists(raw)) File.Delete(raw);
        }
        var folder = Resolve($"files/{contentHash}");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// An attachment's name as the email gives it, kept whole: only a folder part some mail programs add is dropped.
    /// The file on disk gets <see cref="SafeFileName"/> instead, so the stored name is never shortened or rewritten.
    /// </summary>
    public static string AttachmentName(string? name)
    {
        var bare = Path.GetFileName((name ?? "").Replace('\\', '/')).Trim();
        return bare.Length == 0 ? "attachment" : bare;
    }

    /// <summary>
    /// A file name safe on Windows and Linux, keeping the extension: at most 120 characters and 150 bytes in UTF-8.
    /// Linux allows 255 bytes in a name and the write adds a temporary suffix, so a name of non-Latin characters,
    /// which take two to four bytes each, is also held to its bytes. The cut falls between whole characters.
    /// </summary>
    public static string SafeFileName(string? name)
    {
        var cleaned = UnsafeFileNameCharacters().Replace(Path.GetFileName(name ?? ""), "_").Trim(' ', '.');
        if (cleaned.Length == 0) cleaned = "attachment";
        if (cleaned.Length <= MaxNameCharacters && Encoding.UTF8.GetByteCount(cleaned) <= MaxNameBytes) return cleaned;
        var extension = Path.GetExtension(cleaned);
        if (extension.Length > 20) extension = "";
        var stem = Fit(cleaned[..^extension.Length], MaxNameCharacters - extension.Length,
            MaxNameBytes - Encoding.UTF8.GetByteCount(extension)).TrimEnd(' ', '.');
        return (stem.Length == 0 ? "attachment" : stem) + extension;
    }

    private const int MaxNameCharacters = 120;
    private const int MaxNameBytes = 150;

    /// <summary>The longest start of <paramref name="text"/> within both limits, cut between whole characters.</summary>
    private static string Fit(string text, int maxCharacters, int maxBytes)
    {
        var kept = new StringBuilder();
        var bytes = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var size = Encoding.UTF8.GetByteCount(element);
            if (kept.Length + element.Length > maxCharacters || bytes + size > maxBytes) break;
            kept.Append(element);
            bytes += size;
        }
        return kept.ToString();
    }

    private async Task WriteOnceAsync(string relative, byte[] content, CancellationToken ct)
    {
        var full = Resolve(relative);
        if (File.Exists(full)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, content, ct);
            try
            {
                File.Move(temp, full, overwrite: false);
            }
            catch (IOException) when (File.Exists(full))
            {
                // Another writer stored the same content first; the bytes are identical by hash.
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void ValidateHash(string contentHash)
    {
        if (contentHash.Length != 64 || !HexHash().IsMatch(contentHash))
            throw new ArgumentException("A content hash is 64 lower-case hex characters.", nameof(contentHash));
    }

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1f]")]
    private static partial Regex UnsafeFileNameCharacters();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex HexHash();
}
