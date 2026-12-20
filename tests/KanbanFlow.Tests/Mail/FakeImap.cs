using KanbanFlow.Services.Mail;
using MimeKit;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// An IMAP mailbox for the sync tests (test double: test project only): INBOX and a Sent folder,
/// each with a UIDVALIDITY and messages by UID. <see cref="FakeImapMailClient"/> reads it and records
/// every call, so a test sees what sync asked for.
/// </summary>
internal sealed class FakeImapMailbox
{
    public sealed record Message(uint Uid, DateTime InternalDateUtc, byte[] Raw, string? MessageId);

    public sealed class Folder(string fullName, uint uidValidity)
    {
        public string FullName { get; set; } = fullName;
        public uint UidValidity { get; set; } = uidValidity;
        public uint NextUid { get; set; } = 1;
        public List<Message> Messages { get; } = [];
    }

    public string Password { get; set; } = "app-password-1";
    public bool Unreachable { get; set; }
    public Folder Inbox { get; } = new("INBOX", 1700000001);
    public Folder? Sent { get; set; } = new("Sent Items", 1700000002);
    public List<string> Calls { get; } = [];

    /// <summary>UIDs whose download fails (the connection drops).</summary>
    public HashSet<uint> FailingDownloads { get; } = [];

    /// <summary>Messages the server refuses with NO, as for a damaged message: only that message fails.</summary>
    public HashSet<uint> RefusedDownloads { get; } = [];

    /// <summary>UIDs deleted after they were listed: the download finds nothing.</summary>
    public HashSet<uint> DeletedAfterListing { get; } = [];

    public uint Add(Folder folder, byte[] raw, DateTimeOffset? delivered = null)
    {
        var uid = folder.NextUid++;
        string? messageId;
        using (var stream = new MemoryStream(raw)) messageId = MimeMessage.Load(stream).MessageId;
        folder.Messages.Add(new Message(uid, (delivered ?? SampleMail.BaseDate).UtcDateTime, raw, messageId));
        return uid;
    }

    /// <summary>The server rebuilt the folder: a new UIDVALIDITY and new UIDs for the same messages.</summary>
    public void Renumber(Folder folder)
    {
        folder.UidValidity++;
        var old = folder.Messages.ToList();
        folder.Messages.Clear();
        folder.NextUid = 100;
        foreach (var message in old) folder.Messages.Add(message with { Uid = folder.NextUid++ });
    }

    public Folder? ByName(string fullName) =>
        string.Equals(fullName, Inbox.FullName, StringComparison.Ordinal) ? Inbox
        : Sent is not null && string.Equals(fullName, Sent.FullName, StringComparison.Ordinal) ? Sent : null;
}

/// <summary>Reads a <see cref="FakeImapMailbox"/> (test double: test project only).</summary>
internal sealed class FakeImapMailClient(FakeImapMailbox mailbox) : IImapMailClient
{
    private FakeImapMailbox.Folder? _open;
    private bool _connected;

    public Task ConnectAsync(ImapConnectionSettings settings, string password, CancellationToken ct)
    {
        mailbox.Calls.Add($"connect {settings.Host}:{settings.Port} ssl={settings.UseSsl} user={settings.Username}");
        if (mailbox.Unreachable)
            throw new MailSyncException($"Could not connect to {settings.Host}:{settings.Port}. Check the server, the port and the SSL setting.");
        if (password != mailbox.Password)
            throw new MailSyncException($"{settings.Host} refused the sign-in for {settings.Username}. Check the username and the password; many providers need an app password.");
        _connected = true;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ImapFolderInfo>> ListSyncFoldersAsync(CancellationToken ct)
    {
        RequireConnected();
        mailbox.Calls.Add("folders");
        var folders = new List<ImapFolderInfo> { new("INBOX", mailbox.Inbox.FullName) };
        if (mailbox.Sent is { } sent) folders.Add(new ImapFolderInfo("SENT", sent.FullName));
        return Task.FromResult<IReadOnlyList<ImapFolderInfo>>(folders);
    }

    public Task<ImapOpenFolder> OpenReadOnlyAsync(string fullName, CancellationToken ct)
    {
        RequireConnected();
        mailbox.Calls.Add($"examine {fullName}");
        _open = mailbox.ByName(fullName) ?? throw new MailSyncException($"The IMAP folder {fullName} no longer exists. Sync again.");
        return Task.FromResult(new ImapOpenFolder(_open.FullName, _open.UidValidity, _open.Messages.Count));
    }

    public Task<IReadOnlyList<ImapMessageRef>> ListMessagesAsync(uint afterUid, DateTime? since, CancellationToken ct)
    {
        var folder = _open ?? throw new InvalidOperationException("Open a folder first.");
        mailbox.Calls.Add($"list {folder.FullName} after {afterUid}" + (since is DateTime s ? $" since {s:yyyy-MM-dd}" : ""));
        var found = folder.Messages.Where(m => m.Uid > afterUid && (since is not DateTime day || m.InternalDateUtc.Date >= day.Date.AddDays(-1)))
            .Select(m => new ImapMessageRef(m.Uid, m.InternalDateUtc, m.MessageId)).ToList();
        return Task.FromResult<IReadOnlyList<ImapMessageRef>>(found);
    }

    public Task<byte[]?> DownloadAsync(uint uid, CancellationToken ct)
    {
        var folder = _open ?? throw new InvalidOperationException("Open a folder first.");
        mailbox.Calls.Add($"download {folder.FullName} {uid}");
        if (mailbox.FailingDownloads.Contains(uid))
            throw new MailSyncException("The connection to imap.example.com failed during sync: connection reset.");
        if (mailbox.RefusedDownloads.Contains(uid))
            throw new ImapMessageUnreadableException(uid, $"The IMAP server refused message {uid}: message is damaged.");
        if (mailbox.DeletedAfterListing.Contains(uid)) return Task.FromResult<byte[]?>(null);
        return Task.FromResult(folder.Messages.FirstOrDefault(m => m.Uid == uid)?.Raw);
    }

    public ValueTask DisposeAsync()
    {
        mailbox.Calls.Add("logout");
        return ValueTask.CompletedTask;
    }

    private void RequireConnected()
    {
        if (!_connected) throw new InvalidOperationException("Connect first.");
    }
}

/// <summary>Hands out fake clients for one mailbox (test double: test project only).</summary>
internal sealed class FakeImapMailClientFactory(FakeImapMailbox mailbox) : IImapMailClientFactory
{
    public IImapMailClient Create() => new FakeImapMailClient(mailbox);
}
