using MimeKit;
using System.Text;
using System.Text.Json;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Mail;

public sealed class MailImportServiceTests
{
    private const string Me = "projects@example.com";

    [Fact]
    public async Task Import_KeepsEachEmailAsItsOwnRecordWithItsOriginalSource()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 sample");
        var raw = SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Project kickoff", "Can we meet on Thursday?",
            cc: "sam.patel@example.edu", messageId: "kickoff-1@example.edu", attachments: [("agenda.pdf", "application/pdf", pdf)]);

        var result = await kit.ImportAsync(account, raw);

        Assert.True(result.CreatedMessage);
        Assert.True(result.AddedSource);
        await using var db = kit.Db.CreateDbContext();
        var message = await db.MailMessages.Include(m => m.Attachments).Include(m => m.Sources).SingleAsync();
        Assert.Equal("kickoff-1@example.edu", message.MessageIdHeader);
        Assert.Equal("Project kickoff", message.Subject);
        Assert.Equal("jordan.ellis@example.edu", message.FromAddress);
        Assert.Equal("Jordan Ellis", message.FromName);
        Assert.Equal(SampleMail.BaseDate.UtcDateTime, message.SentAt);
        Assert.Equal(MailKind.Email, message.Kind);
        Assert.Contains("Can we meet on Thursday?", message.BodyText);
        Assert.Equal("Can we meet on Thursday?", message.Snippet);
        Assert.Equal("|jordan.ellis@example.edu|projects@example.com|sam.patel@example.edu|", message.ParticipantsKey);
        Assert.Contains("sam.patel@example.edu", message.CcJson);
        Assert.Equal(MailDirection.Inbound, Assert.Single(message.Sources).Direction);
        Assert.Equal(raw, await File.ReadAllBytesAsync(kit.Storage.Resolve(message.RawPath)));
        var attachment = Assert.Single(message.Attachments);
        Assert.Equal("agenda.pdf", attachment.FileName);
        Assert.Equal(1, message.AttachmentCount);
        Assert.Equal(pdf, await File.ReadAllBytesAsync(kit.Storage.Resolve(attachment.StoredPath)));
        Assert.NotNull(message.ConversationId);
    }

    [Fact]
    public async Task Import_KeepsAnAttachmentsWholeName_AndGivesOnlyTheFileOnDiskASafeName()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var name = "Admissions portal: transcript upload step requirements and acceptance notes for the January release, with registrar and finance sign-off?.pdf";
        Assert.True(name.Length > 120);
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "Long name", attachments: [(name, "application/pdf", Encoding.ASCII.GetBytes("%PDF-1.4"))]);

        await kit.ImportAsync(account, raw);

        await using var db = kit.Db.CreateDbContext();
        var attachment = await db.MailAttachments.SingleAsync();
        Assert.Equal(name, attachment.FileName);
        var onDisk = Path.GetFileName(attachment.StoredPath);
        Assert.True(onDisk.Length <= "0-".Length + 120, onDisk);
        Assert.DoesNotContain(':', onDisk);
        Assert.True(File.Exists(kit.Storage.Resolve(attachment.StoredPath)));
    }

    [Fact]
    public async Task Import_KeepsALongNonLatinAttachmentNameWhole_AndStoresTheFileUnderANameOfAtMost150Bytes()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var name = new string('\u65E5', 80) + ".pdf"; // 84 characters, 244 bytes in UTF-8
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "Long non-Latin name", attachments: [(name, "application/pdf", Encoding.ASCII.GetBytes("%PDF-1.4"))]);

        await kit.ImportAsync(account, raw);

        await using var db = kit.Db.CreateDbContext();
        var attachment = await db.MailAttachments.SingleAsync();
        Assert.Equal(name, attachment.FileName);
        var onDisk = Path.GetFileName(attachment.StoredPath);
        Assert.EndsWith(".pdf", onDisk);
        Assert.True(Encoding.UTF8.GetByteCount(onDisk) <= "0-".Length + 150, onDisk);
        Assert.True(File.Exists(kit.Storage.Resolve(attachment.StoredPath)));
    }

    [Fact]
    public async Task ImportingFilesUnderAnAccountThatExistsAlready_IsRefused_AndConnectsNoMailbox()
    {
        using var kit = new MailTestKit();
        var clientA = await kit.CreateProjectAsync("Client A");
        var clientB = await kit.CreateProjectAsync("Client B");
        var mailbox = await kit.CreateAccountAsync(Me, provider: MailProvider.Gmail);
        await kit.AddBindingAsync(clientA, mailbox, participants: "@client-a.com");
        await kit.ImportAsync(mailbox, SampleMail.Build("pat@client-a.com", Me, "Client A plan"));
        MailUploadFile File(string subject) => new($"{subject}.eml", new MemoryStream(SampleMail.Build("riley@client-b.com", Me, subject)));

        // Connecting the synced mailbox to Client B with all its mail would show Client A's mail there.
        var refused = await Assert.ThrowsAsync<ValidationException>(() => kit.Importer.ImportFilesAsync(clientB, Me, [File("For B")], "Alex Rivera"));

        Assert.Contains("already a mail account", refused.Message);
        Assert.Empty(await kit.Accounts.ListBindingsAsync(clientB));
        // A new mailbox address is still connected for the import, with all of its mail in the project.
        await kit.Importer.ImportFilesAsync(clientB, "archive@client-b.com", [File("Archived for B")], "Alex Rivera");
        Assert.True(Assert.Single(await kit.Accounts.ListBindingsAsync(clientB)).AllMailBelongsToProject);
    }

    [Fact]
    public async Task AnEmailImportedFromAFileAndThenSynced_KeepsOneSourceForTheAccount_WithTheProvidersIdAndLabels()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "Kickoff", messageId: "kickoff@example.edu");
        var fromFile = await kit.ImportAsync(account, raw);

        var synced = await kit.ImportAsync(account, raw, providerId: "gmail-1", threadId: "thread-1", labels: ["INBOX", "Clients/Alpha"]);
        var fileAgain = await kit.ImportAsync(account, raw); // the same file once more, after the sync

        Assert.Equal(fromFile.MessageId, synced.MessageId);
        Assert.False(synced.AddedSource);
        Assert.False(fileAgain.AddedSource);
        await using var db = kit.Db.CreateDbContext();
        var source = await db.MailMessageSources.SingleAsync();
        Assert.Equal("gmail-1", source.ProviderMessageId);
        Assert.Equal("thread-1", source.ProviderThreadId);
        Assert.Equal(",INBOX,Clients/Alpha,", source.Labels);
    }

    [Fact]
    public async Task TwoProviderCopiesOfOneEmail_StayTwoSources_AsTheSameEmailInTwoFoldersOfAMailbox()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me, provider: MailProvider.Imap);
        // Without a Message-ID, the IMAP sync cannot tell the copies apart before it reads them, so both come to the import.
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "No id", noMessageId: true);
        await kit.ImportAsync(account, raw, providerId: "me@imap.example.org:993/INBOX/7/41", labels: ["Inbox"]);

        var second = await kit.ImportAsync(account, raw, providerId: "me@imap.example.org:993/Archive/7/12", labels: ["Archive"]);

        Assert.True(second.AddedSource); // recorded, so a later sync knows this copy and does not download it again
        await using var db = kit.Db.CreateDbContext();
        Assert.Equal(2, await db.MailMessageSources.CountAsync());
    }

    [Fact]
    public async Task Import_KeepsAFileSentInlineWithANameAndNoContentId()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        // As Apple Mail sends a PDF placed in the text: inline, with a file name and no Content-ID.
        var message = MimeMessage.Load(new MemoryStream(SampleMail.Build("jordan.ellis@example.edu", Me, "Inline report", "See the report.")));
        var pdf = new MimePart("application", "pdf")
        {
            Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4"))),
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "report.pdf" },
            ContentTransferEncoding = ContentEncoding.Base64
        };
        var text = message.Body ?? throw new InvalidOperationException("The sample email has a body.");
        message.Body = new Multipart("mixed") { text, pdf };
        using var raw = new MemoryStream();
        message.WriteTo(raw);

        await kit.ImportAsync(account, raw.ToArray());

        await using var db = kit.Db.CreateDbContext();
        var attachment = await db.MailAttachments.SingleAsync();
        Assert.Equal("report.pdf", attachment.FileName);
        Assert.False(attachment.IsInline);
    }

    [Fact]
    public async Task Import_KeepsANamedInlineTextFile_AndLeavesOutOnlyTheBody()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        // A text file placed inline after the body, with a name and no Content-ID.
        var message = MimeMessage.Load(new MemoryStream(SampleMail.Build("jordan.ellis@example.edu", Me, "Inline notes", "See the notes.")));
        var text = message.Body ?? throw new InvalidOperationException("The sample email has a body.");
        var notes = new TextPart("plain") { Text = "Line one of the notes." };
        notes.ContentDisposition = new ContentDisposition(ContentDisposition.Inline) { FileName = "report.txt" };
        message.Body = new Multipart("mixed") { text, notes };
        using var raw = new MemoryStream();
        message.WriteTo(raw);

        await kit.ImportAsync(account, raw.ToArray());

        await using var db = kit.Db.CreateDbContext();
        Assert.Equal("report.txt", (await db.MailAttachments.SingleAsync()).FileName);
        Assert.Contains("See the notes.", (await db.MailMessages.SingleAsync()).BodyText);
    }

    [Fact]
    public async Task Import_StoresTheSameEmailOnceWhenTwoAccountsHoldIt()
    {
        using var kit = new MailTestKit();
        var first = await kit.CreateAccountAsync(Me);
        var second = await kit.CreateAccountAsync("owner@example.org");
        var original = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, owner@example.org", "Shared note", messageId: "shared-1@example.edu");
        // The second mailbox's copy differs in its delivery headers but is the same email.
        var copy = SampleMail.Build("jordan.ellis@example.edu", $"{Me}, owner@example.org", "Shared note", messageId: "shared-1@example.edu",
            extraHeaderName: "Delivered-To", extraHeaderValue: "owner@example.org");
        Assert.NotEqual(original, copy);

        var a = await kit.ImportAsync(first, original, "gmail-a");
        var b = await kit.ImportAsync(second, copy, "gmail-b");
        var again = await kit.ImportAsync(second, copy, "gmail-b");

        Assert.True(a.CreatedMessage);
        Assert.False(b.CreatedMessage);
        Assert.True(b.AddedSource);
        Assert.False(again.AddedSource);
        Assert.Equal(a.MessageId, b.MessageId);
        await using var db = kit.Db.CreateDbContext();
        Assert.Equal(1, await db.MailMessages.CountAsync());
        Assert.Equal(2, await db.MailMessageSources.CountAsync());
    }

    [Fact]
    public async Task Import_WithoutMessageId_DedupesByContent()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var raw = SampleMail.Build("jordan.ellis@example.edu", Me, "No id", noMessageId: true);

        var first = await kit.ImportAsync(account, raw);
        var second = await kit.ImportAsync(account, raw);

        Assert.True(first.CreatedMessage);
        Assert.False(second.AddedSource);
        await using var db = kit.Db.CreateDbContext();
        var message = await db.MailMessages.SingleAsync();
        Assert.Null(message.MessageIdHeader);
        Assert.Equal("import:" + message.ContentHash, (await db.MailMessageSources.SingleAsync()).ProviderMessageId);
    }

    [Theory]
    [InlineData(Me, null)]
    [InlineData("me.too@example.net", "me.too@example.net")]
    public async Task Import_MarksMailFromTheAccountOwnerAsOutbound(string from, string? alias)
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me, alias);
        await kit.ImportAsync(account, SampleMail.Build(from, "jordan.ellis@example.edu", "Reply"));

        await using var db = kit.Db.CreateDbContext();
        Assert.Equal(MailDirection.Outbound, (await db.MailMessageSources.SingleAsync()).Direction);
    }

    [Fact]
    public async Task Conversations_FollowReplyHeadersInEitherOrder()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var original = SampleMail.Build("jordan.ellis@example.edu", Me, "Budget", messageId: "budget-1@example.edu");
        var reply = SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Budget", messageId: "budget-2@example.com",
            inReplyTo: "budget-1@example.edu", references: ["budget-1@example.edu"], date: SampleMail.BaseDate.AddHours(2));
        var third = SampleMail.Build("jordan.ellis@example.edu", Me, "Re: Budget", messageId: "budget-3@example.edu",
            references: ["budget-1@example.edu", "budget-2@example.com"], date: SampleMail.BaseDate.AddHours(3));

        // The reply arrives first; the original joins it when it is imported later.
        var r2 = await kit.ImportAsync(account, reply);
        var r1 = await kit.ImportAsync(account, original);
        var r3 = await kit.ImportAsync(account, third);

        Assert.Equal(r2.ConversationId, r1.ConversationId);
        Assert.Equal(r2.ConversationId, r3.ConversationId);
        await using var db = kit.Db.CreateDbContext();
        var conversation = await db.MailConversations.SingleAsync();
        Assert.Equal(3, conversation.MessageCount);
        Assert.Equal("Budget", conversation.Subject);
        Assert.Equal(SampleMail.BaseDate.UtcDateTime, conversation.FirstMessageAt);
        Assert.Equal(SampleMail.BaseDate.AddHours(3).UtcDateTime, conversation.LastMessageAt);
    }

    [Fact]
    public async Task Conversations_UseTheProviderThreadId()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var a = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Files for review", messageId: "t-1@example.edu"),
            "g-1", "thread-9");
        var b = await kit.ImportAsync(account, SampleMail.Build("sam.patel@example.edu", Me, "Different subject entirely", messageId: "t-2@example.edu"),
            "g-2", "thread-9");

        Assert.Equal(a.ConversationId, b.ConversationId);
    }

    [Fact]
    public async Task Conversations_MatchSameSubjectOnlyWithASharedParticipantOtherThanTheOwner()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var first = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Weekly update"));
        var sameSender = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "RE: Weekly update",
            date: SampleMail.BaseDate.AddDays(1)));
        // Same subject, but the only address in common is the mailbox owner's: a different conversation.
        var stranger = await kit.ImportAsync(account, SampleMail.Build("taylor.brooks@example.org", Me, "Weekly update",
            date: SampleMail.BaseDate.AddDays(2)));

        Assert.Equal(first.ConversationId, sameSender.ConversationId);
        Assert.NotEqual(first.ConversationId, stranger.ConversationId);
    }

    [Fact]
    public async Task Conversations_MergeWhenAnEmailLinksTwoOfThem()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var left = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Alpha", messageId: "alpha@example.edu"));
        var right = await kit.ImportAsync(account, SampleMail.Build("sam.patel@example.edu", Me, "Beta", messageId: "beta@example.edu"));
        Assert.NotEqual(left.ConversationId, right.ConversationId);

        var bridge = await kit.ImportAsync(account, SampleMail.Build(Me, "jordan.ellis@example.edu", "Re: Alpha and Beta",
            references: ["alpha@example.edu", "beta@example.edu"], date: SampleMail.BaseDate.AddHours(1)));

        await using var db = kit.Db.CreateDbContext();
        var conversation = await db.MailConversations.SingleAsync();
        Assert.Equal(conversation.Id, bridge.ConversationId);
        Assert.Equal(Math.Min(left.ConversationId!.Value, right.ConversationId!.Value), conversation.Id);
        Assert.Equal(3, conversation.MessageCount);
        Assert.All(await db.MailMessages.ToListAsync(), m => Assert.Equal(conversation.Id, m.ConversationId));
    }

    [Fact]
    public async Task Kinds_MeetingInviteKeepsTheEventDetails()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("pat.lee@example.edu", Me, "Invitation: Kickoff @ Thu Dec 17",
            "You are invited.", calendar: SampleMail.Calendar()));

        await using var db = kit.Db.CreateDbContext();
        var message = await db.MailMessages.SingleAsync();
        Assert.Equal(MailKind.Meeting, message.Kind);
        using var details = JsonDocument.Parse(message.KindDetailsJson!);
        Assert.Equal("Kickoff", details.RootElement.GetProperty("title").GetString());
        Assert.Equal("Pat Lee", details.RootElement.GetProperty("organizer").GetString());
        Assert.Equal("https://meet.google.com/abc-defg-hij", details.RootElement.GetProperty("link").GetString());
        Assert.Equal("Sam Patel", details.RootElement.GetProperty("guests")[0].GetString());
        Assert.Equal(new DateTime(2026, 12, 17, 19, 0, 0, DateTimeKind.Utc),
            details.RootElement.GetProperty("start").GetProperty("utc").GetDateTime());
    }

    [Fact]
    public async Task Kinds_GoogleDriveShareNamesThePersonAndTheFile()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        // Mail the person sent earlier lets the share resolve to their address.
        await kit.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Hello there"));
        await kit.ImportAsync(account, SampleMail.Build("\"Morgan Diaz (via Google Sheets)\" <drive-shares-dm-noreply@google.com>", Me,
            "Spreadsheet shared with you: \"Ticket tracker\"",
            "Morgan Diaz shared a spreadsheet.\nOpen https://docs.google.com/spreadsheets/d/abc123/edit?usp=sharing", date: SampleMail.BaseDate.AddHours(1)));

        await using var db = kit.Db.CreateDbContext();
        var share = await db.MailMessages.SingleAsync(m => m.Kind == MailKind.FileShare);
        Assert.Equal("Morgan Diaz", share.ActorName);
        Assert.Equal("Google Sheets", share.ActorVia);
        Assert.Equal("m.diaz@example.edu", share.ActorAddress);
        using var details = JsonDocument.Parse(share.KindDetailsJson!);
        Assert.Equal("Ticket tracker", details.RootElement.GetProperty("title").GetString());
        Assert.Equal("Spreadsheet", details.RootElement.GetProperty("type").GetString());
        Assert.Equal("https://docs.google.com/spreadsheets/d/abc123/edit?usp=sharing", details.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public void Kinds_ReadAnUnquotedViaCommentFromTheRawHeader()
    {
        // Unquoted, "(via Google Docs)" is an RFC 5322 comment, which MimeKit drops from the name.
        var parsed = MailMessageParser.Parse(Encoding.ASCII.GetBytes(
            "From: Morgan Diaz (via Google Docs) <comments-noreply@docs.google.com>\r\nTo: projects@example.com\r\n"
            + "Subject: Comment on Plan\r\nDate: Tue, 01 Dec 2026 15:00:00 +0000\r\n\r\nA comment.\r\n"));

        var classification = MailClassifier.Classify(parsed);

        Assert.Equal(MailKind.Notification, classification.Kind);
        Assert.Equal("Morgan Diaz", classification.ActorName);
        Assert.Equal("Google Docs", classification.ActorVia);
    }

    [Fact]
    public async Task Kinds_NoReplySendersAreNotifications()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await kit.ImportAsync(account, SampleMail.Build("Account Team <no-reply@example.com>", Me, "Your account is ready"));

        await using var db = kit.Db.CreateDbContext();
        Assert.Equal(MailKind.Notification, (await db.MailMessages.SingleAsync()).Kind);
    }

    [Fact]
    public async Task Html_IsSanitizedAndInlineImagesAreKept()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", Me, "Logo",
            html: "<p onclick=\"steal()\">Hi <script>alert(1)</script><img src=\"cid:logo1\"><a href=\"javascript:alert(2)\">x</a></p>",
            inlineImages: [("logo1", "image/png", png)]));

        await using var db = kit.Db.CreateDbContext();
        var message = await db.MailMessages.Include(m => m.Attachments).SingleAsync();
        Assert.DoesNotContain("script", message.BodyHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", message.BodyHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", message.BodyHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cid:logo1", message.BodyHtml);
        var inline = Assert.Single(message.Attachments);
        Assert.True(inline.IsInline);
        Assert.Equal("logo1", inline.ContentId);
        Assert.Equal(0, message.AttachmentCount);
    }

    [Fact]
    public async Task ImportFiles_ReadsEmlAndMboxIntoAnImportOnlyAccountBoundToTheProject()
    {
        using var kit = new MailTestKit();
        var project = await kit.CreateProjectAsync();
        var one = SampleMail.Build("jordan.ellis@example.edu", Me, "First", messageId: "f1@example.edu");
        var two = SampleMail.Build("sam.patel@example.edu", Me, "Second", messageId: "f2@example.edu");
        var three = SampleMail.Build("pat.lee@example.edu", Me, "Third", messageId: "f3@example.edu");
        var mbox = new MemoryStream();
        foreach (var raw in new[] { two, three })
        {
            var envelope = Encoding.ASCII.GetBytes("From MAILER-DAEMON Thu Jan  1 00:00:00 2026\n");
            mbox.Write(envelope);
            mbox.Write(raw);
            mbox.Write("\n"u8);
        }
        mbox.Position = 0;

        var result = await kit.Importer.ImportFilesAsync(project, "Projects@Example.com",
        [
            new MailUploadFile("first.eml", new MemoryStream(one)),
            new MailUploadFile("rest.mbox", mbox),
            new MailUploadFile("notes.txt", new MemoryStream("not mail"u8.ToArray()))
        ], "test");

        Assert.Equal(3, result.Imported);
        Assert.Equal(0, result.AlreadyStored);
        Assert.Equal(1, result.Failed);
        Assert.Contains("notes.txt", Assert.Single(result.Errors));
        var bindings = await kit.Accounts.ListBindingsAsync(project);
        var binding = Assert.Single(bindings);
        Assert.Equal(Me, binding.Account.Address);
        Assert.Equal(nameof(MailProvider.ImportOnly), binding.Account.Provider);
        Assert.True(binding.AllMailBelongsToProject);
        Assert.Equal(3, binding.Account.MessageCount);

        var again = await kit.Importer.ImportFilesAsync(project, Me, [new MailUploadFile("first.eml", new MemoryStream(one))], "test");
        Assert.Equal(0, again.Imported);
        Assert.Equal(1, again.AlreadyStored);
    }

    [Fact]
    public async Task Import_RejectsAnEmptyEmail()
    {
        using var kit = new MailTestKit();
        var account = await kit.CreateAccountAsync(Me);
        await Assert.ThrowsAsync<ValidationException>(() => kit.ImportAsync(account, []));
    }
}
