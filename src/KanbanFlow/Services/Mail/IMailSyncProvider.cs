using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// One mail provider's read-only sync (KF-43): Gmail, Microsoft 365 or IMAP. <see cref="MailSyncService"/>
/// picks the provider by <see cref="MailAccount.Provider"/>. Every provider stores mail only through
/// <see cref="IMailImportService.ImportAsync"/>, so records, conversations and filters behave the same
/// however mail arrives. A provider returns the new cursor instead of saving it, so the cursor moves
/// only when the whole sync succeeded.
/// </summary>
public interface IMailSyncProvider
{
    MailProvider Provider { get; }

    /// <summary>
    /// Downloads what is new in the account. Throws <see cref="MailSyncException"/> (or the provider's
    /// own API exception) when the sync cannot finish; mail already stored stays.
    /// </summary>
    Task<MailSyncOutcome> SyncAsync(MailAccount account, DateTime? earliestStartDate, CancellationToken ct);
}

/// <summary>Helpers the Microsoft 365 and IMAP providers share (KF-43).</summary>
internal static class MailSyncKit
{
    /// <summary>A Message-ID as <see cref="MailMessage.MessageIdHeader"/> stores it: trimmed, without angle brackets; null when empty.</summary>
    public static string? NormalizeMessageId(string? messageId)
    {
        var trimmed = messageId?.Trim().TrimStart('<').TrimEnd('>').Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// What the account already holds: its provider message ids, and the Message-IDs of its emails.
    /// A provider skips an email the account already holds under another id (the same email in Inbox
    /// and Sent, or a folder whose UIDVALIDITY changed), so the account keeps one copy of it.
    /// </summary>
    public static async Task<(HashSet<string> ProviderIds, HashSet<string> MessageIds)> HeldAsync(
        IDbContextFactory<AppDbContext> dbFactory, int accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.MailMessageSources.AsNoTracking().Where(s => s.MailAccountId == accountId)
            .Select(s => new { s.ProviderMessageId, s.MailMessage.MessageIdHeader }).ToListAsync(ct);
        return (rows.Select(r => r.ProviderMessageId).ToHashSet(StringComparer.Ordinal),
            rows.Select(r => r.MessageIdHeader).OfType<string>().ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The sync summary, in the words the Gmail provider uses.</summary>
    public static string Summary(bool incremental, int downloaded, int alreadyStored, int gone, int skipped, int unreadable, string providerName) =>
        $"{(incremental ? "Checked new mail" : "Listed all mail")}: {downloaded} downloaded, {alreadyStored} already stored"
        + (gone > 0 ? $", {gone} removed from {providerName} during sync" : "")
        + (skipped > 0 ? $", {skipped} drafts or before the start date skipped" : "")
        + (unreadable > 0 ? $", {unreadable} could not be read and were skipped" : "") + ".";
}
