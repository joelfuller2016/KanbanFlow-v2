using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace KanbanFlow.Services.Mail;

/// <summary>A folder IMAP sync reads (KF-43): <see cref="Role"/> is <c>INBOX</c> or <c>SENT</c>.</summary>
public sealed record ImapFolderInfo(string Role, string FullName);

/// <summary>A folder opened read-only, with the UIDVALIDITY its UIDs belong to.</summary>
public sealed record ImapOpenFolder(string FullName, uint UidValidity, int Count);

/// <summary>One message in the open folder: its UID, internal (delivery) date and Message-ID.</summary>
public sealed record ImapMessageRef(uint Uid, DateTime? InternalDateUtc, string? MessageId);

/// <summary>
/// The read-only IMAP calls sync needs (KF-43). It has no call that changes a mailbox: folders open
/// read-only (EXAMINE) and messages download with <c>BODY.PEEK[]</c>, so the server sets no flag,
/// read or starred, and moves or deletes nothing. Failures the user has to act on, such as a wrong
/// password or an unreachable server, are <see cref="MailSyncException"/>s.
/// </summary>
public interface IImapMailClient : IAsyncDisposable
{
    Task ConnectAsync(ImapConnectionSettings settings, string password, CancellationToken ct);

    /// <summary>INBOX, and the Sent folder when the server has one (special-use <c>\Sent</c>, else a usual name).</summary>
    Task<IReadOnlyList<ImapFolderInfo>> ListSyncFoldersAsync(CancellationToken ct);

    /// <summary>Opens a folder read-only; the next calls read it.</summary>
    Task<ImapOpenFolder> OpenReadOnlyAsync(string fullName, CancellationToken ct);

    /// <summary>The open folder's messages with a UID above <paramref name="afterUid"/>, delivered on or after the day of <paramref name="since"/> when given.</summary>
    Task<IReadOnlyList<ImapMessageRef>> ListMessagesAsync(uint afterUid, DateTime? since, CancellationToken ct);

    /// <summary>
    /// The original source of one message in the open folder, or null when it was deleted. A server that refuses
    /// this one message throws <see cref="ImapMessageUnreadableException"/>; the connection can go on.
    /// </summary>
    Task<byte[]?> DownloadAsync(uint uid, CancellationToken ct);
}

/// <summary>The IMAP server refused one message (NO to its UID FETCH), for example a damaged one. Other messages can still be read.</summary>
public sealed class ImapMessageUnreadableException(uint uid, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public uint Uid { get; } = uid;
}

/// <summary>Makes one IMAP client per sync.</summary>
public interface IImapMailClientFactory
{
    IImapMailClient Create();
}

/// <summary>The MailKit IMAP client (KF-43).</summary>
public sealed class MailKitImapMailClientFactory : IImapMailClientFactory
{
    public IImapMailClient Create() => new MailKitImapMailClient();
}

/// <summary>
/// <see cref="IImapMailClient"/> over MailKit (KF-43), after job-email-tracker's <c>ImapScanner</c>:
/// folders open with <see cref="FolderAccess.ReadOnly"/>, and a message downloads with
/// <c>UID FETCH n (BODY.PEEK[])</c> (MailKit's <c>GetStreamAsync(uid, "")</c>), which returns the
/// original bytes and never sets <c>\Seen</c>.
/// </summary>
public sealed class MailKitImapMailClient : IImapMailClient
{
    /// <summary>Sent folder names to try when the server marks none as special-use <c>\Sent</c>.</summary>
    private static readonly string[] UsualSentNames = ["Sent", "Sent Items", "Sent Messages", "Sent Mail"];

    private readonly ImapClient _client = new() { Timeout = 60_000 };
    private ImapConnectionSettings? _settings;
    private IMailFolder? _open;

    public async Task ConnectAsync(ImapConnectionSettings settings, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        if (settings.IsLoopback)
        {
            // A local bridge (such as Proton Mail Bridge) uses a self-signed certificate, and its traffic never leaves this machine.
            _client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        }
        try
        {
            await _client.ConnectAsync(settings.Host, settings.Port, SocketOptionsFor(settings), ct);
            await _client.AuthenticateAsync(settings.Username, password, ct);
        }
        catch (AuthenticationException ex)
        {
            throw new MailSyncException($"{settings.Host} refused the sign-in for {settings.Username}. Check the username and the password; many providers need an app password.", ex);
        }
        catch (SslHandshakeException ex)
        {
            throw new MailSyncException($"A secure connection to {settings.Host}:{settings.Port} failed. Check the port and the SSL setting. ({FirstLine(ex.Message)})", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new MailSyncException($"{settings.Host}:{settings.Port} does not offer a secure connection (STARTTLS). Turn SSL on and use port 993. ({FirstLine(ex.Message)})", ex);
        }
        catch (ImapCommandException ex)
        {
            throw new MailSyncException($"{settings.Host} refused the connection: {FirstLine(ex.Message)}", ex);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            throw new MailSyncException($"Could not connect to {settings.Host}:{settings.Port}. Check the server, the port and the SSL setting. ({FirstLine(ex.Message)})", ex);
        }
    }

    /// <summary>
    /// SSL on: TLS from the first byte (port 993). SSL off: STARTTLS is required, except for a server on
    /// this machine, which may also be plain, so a password never crosses the network unencrypted.
    /// </summary>
    public static SecureSocketOptions SocketOptionsFor(ImapConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.UseSsl) return SecureSocketOptions.SslOnConnect;
        return settings.IsLoopback ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.StartTls;
    }

    public async Task<IReadOnlyList<ImapFolderInfo>> ListSyncFoldersAsync(CancellationToken ct) => await Guard(async () =>
    {
        var inbox = _client.Inbox ?? throw new MailSyncException("The IMAP server did not provide an inbox.");
        var folders = new List<ImapFolderInfo> { new("INBOX", inbox.FullName) };
        var sent = await FindSentFolderAsync(inbox, ct);
        if (sent is not null && !string.Equals(sent.FullName, inbox.FullName, StringComparison.OrdinalIgnoreCase))
            folders.Add(new ImapFolderInfo("SENT", sent.FullName));
        return (IReadOnlyList<ImapFolderInfo>)folders;
    });

    public async Task<ImapOpenFolder> OpenReadOnlyAsync(string fullName, CancellationToken ct) => await Guard(async () =>
    {
        var folder = string.Equals(fullName, _client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)
            ? _client.Inbox
            : await _client.GetFolderAsync(fullName, ct);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        _open = folder;
        return new ImapOpenFolder(folder.FullName, folder.UidValidity, folder.Count);
    });

    public async Task<IReadOnlyList<ImapMessageRef>> ListMessagesAsync(uint afterUid, DateTime? since, CancellationToken ct) => await Guard(async () =>
    {
        var folder = _open ?? throw new InvalidOperationException("Open a folder first.");
        SearchQuery query = SearchQuery.Uids(new UniqueIdRange(new UniqueId(afterUid + 1), UniqueId.MaxValue));
        // SINCE compares days only, in the server's time zone; the exact time is checked after listing.
        if (since is DateTime start) query = query.And(SearchQuery.DeliveredAfter(start.Date.AddDays(-1)));
        // A range above the highest UID still matches the last message (RFC 3501, 6.4.8), so filter again.
        var uids = (await folder.SearchAsync(query, ct)).Where(u => u.Id > afterUid).ToList();
        var messages = new List<ImapMessageRef>(uids.Count);
        foreach (var batch in uids.Chunk(500))
        {
            var summaries = await folder.FetchAsync(batch, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate
                | MessageSummaryItems.Envelope), ct);
            messages.AddRange(summaries.Select(s => new ImapMessageRef(s.UniqueId.Id, s.InternalDate?.UtcDateTime, s.Envelope?.MessageId)));
        }
        return (IReadOnlyList<ImapMessageRef>)messages;
    });

    public async Task<byte[]?> DownloadAsync(uint uid, CancellationToken ct) => await Guard(async () =>
    {
        var folder = _open ?? throw new InvalidOperationException("Open a folder first.");
        try
        {
            await using var stream = await folder.GetStreamAsync(new UniqueId(uid), "", ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            return buffer.ToArray();
        }
        catch (MessageNotFoundException)
        {
            return null; // Deleted after it was listed.
        }
        catch (ImapCommandException ex) when (ex.Response == ImapCommandResponse.No)
        {
            // The server refused this message only; Guard would turn the refusal into a failure of the whole sync.
            throw new ImapMessageUnreadableException(uid, $"The IMAP server refused message {uid}: {FirstLine(ex.Message)}", ex);
        }
    });

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected) await _client.DisconnectAsync(true);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            // Logging out is a courtesy; the connection closes either way.
        }
        _client.Dispose();
    }

    private async Task<IMailFolder?> FindSentFolderAsync(IMailFolder inbox, CancellationToken ct)
    {
        try
        {
            if (_client.GetFolder(SpecialFolder.Sent) is { } special) return special;
        }
        catch (NotSupportedException)
        {
            // The server has neither SPECIAL-USE nor XLIST; look for the usual names below.
        }
        var candidates = new List<IMailFolder>();
        if (_client.PersonalNamespaces.FirstOrDefault() is { } personal)
            candidates.AddRange(await _client.GetFolder(personal).GetSubfoldersAsync(false, ct));
        // Some servers keep every folder below INBOX (INBOX.Sent).
        candidates.AddRange(await inbox.GetSubfoldersAsync(false, ct));
        return UsualSentNames.Select(name => candidates.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(f => f is not null);
    }

    /// <summary>Runs one call and turns a dropped connection or a protocol failure into a message for the user.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ImapCommandException ex)
        {
            throw new MailSyncException($"The IMAP server refused a request: {FirstLine(ex.Message)}", ex);
        }
        catch (FolderNotFoundException ex)
        {
            throw new MailSyncException($"The IMAP folder {ex.FolderName} no longer exists. Sync again.", ex);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            throw new MailSyncException($"The connection to {_settings?.Host ?? "the IMAP server"} failed during sync: {FirstLine(ex.Message)}", ex);
        }
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is SocketException or IOException or TimeoutException or ImapProtocolException or ServiceNotConnectedException
            or ServiceNotAuthenticatedException;

    private static string FirstLine(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;
}
