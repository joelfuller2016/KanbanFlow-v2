using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// The mail services over a real in-memory SQLite database and a temporary storage folder. Every
/// service is the production class; only the clock and the folder are chosen by the test.
/// </summary>
internal sealed class MailTestKit : IDisposable
{
    public MailTestKit()
    {
        Root = Path.Combine(Path.GetTempPath(), "kf-mail-tests", Guid.NewGuid().ToString("N"));
        Storage = new MailStorage(Root);
        Accounts = new MailAccountService(Db, Storage);
        Matcher = new MailDirectoryMatcher(Db, new MailDirectoryRunLock(), TimeProvider.System, NullLogger<MailDirectoryMatcher>.Instance);
        Importer = new MailImportService(Db, Storage, new MailHtmlSanitizer(), Accounts, Matcher, TimeProvider.System);
        Queries = new MailQueryService(Db, Storage);
        Directory = new MailDirectoryService(Db, TimeProvider.System);
    }

    public SqliteTestFactory Db { get; } = new();
    public string Root { get; }
    public MailStorage Storage { get; }
    public MailAccountService Accounts { get; }
    public MailImportService Importer { get; }
    public MailQueryService Queries { get; }
    public MailDirectoryMatcher Matcher { get; }
    public MailDirectoryService Directory { get; }

    public async Task<int> CreateProjectAsync(string name = "Mail project")
    {
        await using var db = Db.CreateDbContext();
        var project = new Project { Name = name };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }

    public async Task<int> CreateAccountAsync(string address, string? ownAddresses = null, MailProvider provider = MailProvider.ImportOnly)
    {
        await using var db = Db.CreateDbContext();
        var account = new MailAccount { Address = address, OwnAddresses = ownAddresses, Provider = provider };
        db.MailAccounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    public async Task<int> AddBindingAsync(int projectId, int accountId, DateTime? startDate = null, string? labels = null,
        string? participants = null, bool allMail = false, bool? syncEnabled = null)
    {
        var binding = await Accounts.AddBindingAsync(projectId, new MailBindingInput(MailAccountId: accountId, Labels: labels, StartDate: startDate,
            ParticipantFilter: participants, AllMailBelongsToProject: allMail, SyncEnabled: syncEnabled), "test");
        return binding.Id;
    }

    public Task<MailImportResult> ImportAsync(int accountId, byte[] raw, string? providerId = null, string? threadId = null,
        IReadOnlyCollection<string>? labels = null) =>
        Importer.ImportAsync(new MailImportRequest(accountId, raw, providerId, threadId, labels));

    public void Dispose()
    {
        Db.Dispose();
        try
        {
            if (System.IO.Directory.Exists(Root)) System.IO.Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A file still open on a slow machine; the temp folder is cleaned up later.
        }
    }
}

/// <summary>Builds real RFC 5322 emails with MimeKit for the tests.</summary>
internal static class SampleMail
{
    public static readonly DateTimeOffset BaseDate = new(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);

    public static byte[] Build(
        string from,
        string to,
        string subject,
        string body = "Hello.",
        DateTimeOffset? date = null,
        string? messageId = null,
        bool noMessageId = false,
        string? inReplyTo = null,
        IEnumerable<string>? references = null,
        string? cc = null,
        string? html = null,
        IEnumerable<(string Name, string Type, byte[] Content)>? attachments = null,
        IEnumerable<(string ContentId, string Type, byte[] Content)>? inlineImages = null,
        string? calendar = null,
        string? sender = null,
        string? extraHeaderName = null,
        string? extraHeaderValue = null)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        foreach (var address in to.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            message.To.Add(MailboxAddress.Parse(address));
        if (cc is not null)
            foreach (var address in cc.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                message.Cc.Add(MailboxAddress.Parse(address));
        if (sender is not null) message.Sender = MailboxAddress.Parse(sender);
        message.Subject = subject;
        message.Date = date ?? BaseDate;
        if (messageId is not null) message.MessageId = messageId;
        if (inReplyTo is not null) message.InReplyTo = inReplyTo;
        foreach (var reference in references ?? []) message.References.Add(reference);
        if (extraHeaderName is not null) message.Headers.Add(extraHeaderName, extraHeaderValue ?? "");

        if (calendar is not null)
        {
            message.Body = new MultipartAlternative
            {
                new TextPart("plain") { Text = body },
                new TextPart("calendar") { Text = calendar }
            };
        }
        else
        {
            var builder = new BodyBuilder { TextBody = body, HtmlBody = html };
            foreach (var (name, type, content) in attachments ?? [])
                builder.Attachments.Add(name, content, ContentType.Parse(type));
            foreach (var (contentId, type, content) in inlineImages ?? [])
            {
                var image = builder.LinkedResources.Add(contentId + ".png", content, ContentType.Parse(type));
                image.ContentId = contentId;
            }
            message.Body = builder.ToMessageBody();
        }
        if (noMessageId) message.Headers.Remove(HeaderId.MessageId);

        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    public static string Calendar(string title = "Kickoff", string organizer = "Pat Lee", string guest = "Sam Patel") =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\n"
        + $"SUMMARY:{title}\r\n"
        + "DTSTART:20261217T190000Z\r\nDTEND:20261217T200000Z\r\n"
        + $"ORGANIZER;CN={organizer}:mailto:pat.lee@example.edu\r\n"
        + $"ATTENDEE;CN={guest};ROLE=REQ-PARTICIPANT:mailto:sam.patel@example.edu\r\n"
        + "X-GOOGLE-CONFERENCE:https://meet.google.com/abc-defg-hij\r\n"
        + "END:VEVENT\r\nEND:VCALENDAR\r\n";
}
