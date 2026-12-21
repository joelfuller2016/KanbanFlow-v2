using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanFlow.Data;
using KanbanFlow.Models.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace KanbanFlow.Services.Mail;

/// <summary>Settings for AI reading of mail (KF-40).</summary>
public sealed record MailAiOptions(
    bool Enabled,
    double SuggestThreshold,
    int BatchSize,
    int MaxAttempts,
    TimeSpan RetryDelay,
    int BodyCharacterLimit,
    TimeSpan RereadWindow)
{
    public static MailAiOptions Default { get; } = new(true, 0.6, 10, 3, TimeSpan.FromMinutes(10), 8000, TimeSpan.FromDays(30));
}

/// <summary>What AI read in one email. Every list is present (possibly empty); ids refer to the projects and tasks offered.</summary>
public sealed record MailAiResult(
    string Summary,
    string? Kind,
    string? Importance,
    bool NeedsReply,
    string? NextStep,
    IReadOnlyList<MailAiPerson> People,
    IReadOnlyList<MailAiCompany> Companies,
    IReadOnlyList<MailAiRequest> Requests,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<MailAiDate> Dates,
    IReadOnlyList<MailAiFile> Files,
    IReadOnlyList<MailAiProjectSuggestion> Projects,
    IReadOnlyList<MailAiTaskSuggestion> Tasks);

public sealed record MailAiPerson(string? Name, string? Email, string? Role, string? Company);
public sealed record MailAiCompany(string? Name, string? Domain);
public sealed record MailAiRequest(string? From, string? To, string? What, string? Due);
public sealed record MailAiDate(string? What, string? When);
public sealed record MailAiFile(string? Title, string? Url);
public sealed record MailAiProjectSuggestion(int ProjectId, double Confidence, string? Evidence);
public sealed record MailAiTaskSuggestion(int TaskId, double Confidence, string? Evidence);

/// <summary>A conversation's running summary.</summary>
public sealed record MailAiConversationResult(string Summary, IReadOnlyList<string> OpenQuestions, IReadOnlyList<string> Decisions);

/// <summary>An insight as the API returns it: the parsed result (when done) and how it was made.</summary>
public sealed record MailInsightView(int Id, int? MessageId, int? ConversationId, string Status, int PromptVersion, string? Model,
    string? Summary, JsonElement? Result, string? Error, int Attempts, DateTime? NextAttemptAt, DateTime UpdatedAt)
{
    /// <summary>For an email's reading, the email's conversation, so a batch summarizes each conversation once. Not in the API.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ConversationIdOfMessage { get; init; }
}

public sealed record MailAiPromptView(int Version, string Text, string? Actor, DateTime CreatedAt);

public sealed record MailAiSettingsView(bool Enabled, double SuggestThreshold, int PromptVersion, int BatchSize, int MaxAttempts, int RereadWindowDays);

public interface IMailAiService
{
    MailAiSettingsView Settings(int promptVersion);
    Task<MailAiPromptView> GetPromptAsync(CancellationToken ct = default);

    /// <summary>Saves new instructions as the next prompt version. Mail read by an older version is read again within the re-read window.</summary>
    Task<MailAiPromptView> UpdatePromptAsync(string text, string? actor, CancellationToken ct = default);

    Task<MailInsightView?> GetMessageInsightAsync(int messageId, CancellationToken ct = default);
    Task<MailInsightView?> GetConversationInsightAsync(int conversationId, CancellationToken ct = default);

    /// <summary>Whether AI may read the email: an account with AI reading on holds it.</summary>
    Task<bool> CanReadMessageAsync(int messageId, CancellationToken ct = default);

    /// <summary>Reads one email now (and refreshes its conversation summary). With <paramref name="force"/>, reads it again even if nothing changed.</summary>
    Task<MailInsightView> ReadMessageAsync(int messageId, bool force, CancellationToken ct = default);

    Task<MailInsightView> SummarizeConversationAsync(int conversationId, CancellationToken ct = default);

    /// <summary>Reads up to <paramref name="max"/> waiting emails, newest first. Returns how many were read successfully.</summary>
    Task<MailAiBatchResult> ReadPendingAsync(int? max = null, CancellationToken ct = default);
}

public sealed record MailAiBatchResult(int Attempted, int Read, int Failed, bool ProviderUnavailable);

/// <summary>
/// AI reading of mail (KF-40), ported from job-email-tracker's analyzer and video-review's
/// schema-checked results. It uses KanbanFlow's <see cref="ILlmClient"/>: each email is read once per
/// prompt version into a validated JSON result, a conversation keeps a running summary, and project
/// and task suggestions become suggested links that a person verifies. A person's choice is never
/// overwritten: an email or conversation that already has a user link, a verified link or a
/// rejection in a project gets no AI suggestion there.
/// </summary>
public sealed class MailAiService(
    IDbContextFactory<AppDbContext> dbFactory,
    ILlmClient llm,
    IMailLinkService links,
    IMailQueryService queries,
    IMailDirectoryMatcher directory,
    MailAiOptions options,
    TimeProvider time,
    ILogger<MailAiService> logger) : IMailAiService
{
    public const string AiActor = "KanbanFlow AI";

    public const string DefaultPrompt = """
        You read one email for a project-management app. Reply with only a JSON object and no other text.
        The object has these fields:
        - "summary": one or two plain sentences on what the email says and what it wants.
        - "kind": one of "request", "update", "question", "answer", "meeting", "file", "notification", "other".
        - "importance": "high", "normal" or "low".
        - "needsReply": true when the email asks a mailbox owner, named on a "Mailbox owner" line, for an answer or an action that is still open. An owner who sent the email is not asked by it.
        - "nextStep": the sensible next step for the owner on the "Mailbox owner" line in one short sentence, or null.
        - "people": [{"name", "email", "role", "company"}] for the people the email involves; give role and company only when the email states them.
        - "companies": [{"name", "domain"}].
        - "requests": [{"from", "to", "what", "due"}] for each thing someone asks someone to do; "due" is YYYY-MM-DD or null.
        - "decisions": ["..."] for anything decided, one short sentence each.
        - "dates": [{"what", "when"}] for dates and meetings mentioned; "when" is ISO 8601 when known, otherwise the words used.
        - "files": [{"title", "url"}] for documents, files or links to them.
        - "projects": [{"projectId", "confidence", "evidence"}] for the listed projects this email belongs to; confidence is from 0 to 1 and evidence is one sentence.
        - "tasks": [{"taskId", "confidence", "evidence"}] for the listed tasks this email is about.
        Use only project and task ids from the lists given. Do not add facts the email does not contain.
        """;

    public const string ConversationPrompt = """
        You summarize an email conversation for a project log. Reply with only a JSON object and no other text:
        {"summary": "two to four plain sentences: what the conversation is about, what was asked and decided, and what is still open",
         "openQuestions": ["..."], "decisions": ["..."]}
        Do not add facts the emails do not contain.
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true
    };

    public MailAiSettingsView Settings(int promptVersion) => new(options.Enabled, options.SuggestThreshold, promptVersion, options.BatchSize,
        options.MaxAttempts, (int)options.RereadWindow.TotalDays);

    public async Task<MailAiPromptView> GetPromptAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var prompt = await CurrentPromptAsync(db, ct);
        return new MailAiPromptView(prompt.Version, prompt.Text, prompt.Actor, prompt.CreatedAt);
    }

    public async Task<MailAiPromptView> UpdatePromptAsync(string text, string? actor, CancellationToken ct = default)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) throw new ValidationException("The instructions are empty.");
        if (trimmed.Length > 20000) throw new ValidationException("The instructions are at most 20000 characters.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var current = await CurrentPromptAsync(db, ct);
        if (string.Equals(current.Text, trimmed, StringComparison.Ordinal))
            return new MailAiPromptView(current.Version, current.Text, current.Actor, current.CreatedAt);
        var next = new MailAiPrompt { Version = current.Version + 1, Text = trimmed, Actor = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            CreatedAt = time.GetUtcNow().UtcDateTime };
        db.MailAiPrompts.Add(next);
        await db.SaveChangesAsync(ct);
        return new MailAiPromptView(next.Version, next.Text, next.Actor, next.CreatedAt);
    }

    public async Task<bool> CanReadMessageAsync(int messageId, CancellationToken ct = default)
    {
        if (!options.Enabled) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.MailMessages.AnyAsync(m => m.Id == messageId && m.Sources.Any(s => s.MailAccount.AiReadingEnabled), ct);
    }

    /// <summary>Said when <c>Mail:AiReadingEnabled</c> is off: then no email reaches the model, by hand or in the background.</summary>
    internal const string AiReadingOffEverywhere = "AI reading is switched off for this KanbanFlow (Mail:AiReadingEnabled).";

    public async Task<MailInsightView?> GetMessageInsightAsync(int messageId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.MailMessages.AnyAsync(m => m.Id == messageId, ct)) throw new MailMessageNotFoundException(messageId);
        var insight = await db.MailInsights.AsNoTracking().FirstOrDefaultAsync(i => i.MailMessageId == messageId, ct);
        return insight is null ? null : ToView(insight);
    }

    public async Task<MailInsightView?> GetConversationInsightAsync(int conversationId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.MailConversations.AnyAsync(c => c.Id == conversationId, ct)) throw new MailConversationNotFoundException(conversationId);
        var insight = await db.MailInsights.AsNoTracking().FirstOrDefaultAsync(i => i.MailConversationId == conversationId, ct);
        return insight is null ? null : ToView(insight);
    }

    public async Task<MailInsightView> ReadMessageAsync(int messageId, bool force, CancellationToken ct = default)
    {
        var (insight, _) = await ReadCoreAsync(messageId, force, ct);
        return insight;
    }

    public async Task<MailAiBatchResult> ReadPendingAsync(int? max = null, CancellationToken ct = default)
    {
        if (!options.Enabled) return new MailAiBatchResult(0, 0, 0, false);
        var take = Math.Clamp(max ?? options.BatchSize, 1, 100);
        List<int> ids;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var version = (await CurrentPromptAsync(db, ct)).Version;
            var now = time.GetUtcNow().UtcDateTime;
            var rereadAfter = now - options.RereadWindow;
            var maxAttempts = options.MaxAttempts;
            ids = await db.MailMessages.AsNoTracking()
                .Where(m => m.Kind != MailKind.Notification && m.Sources.Any(s => s.MailAccount.AiReadingEnabled))
                .Where(m => !db.MailInsights.Any(i => i.MailMessageId == m.Id
                    && ((i.Status == MailInsightStatus.Done && (i.PromptVersion >= version || m.SentAt < rereadAfter))
                        || (i.Status == MailInsightStatus.Failed && (i.PromptVersion >= version || m.SentAt < rereadAfter)
                            && (i.Attempts >= maxAttempts || (i.NextAttemptAt != null && i.NextAttemptAt > now))))))
                .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id)
                .Select(m => m.Id).Take(take).ToListAsync(ct);
        }

        int read = 0, failed = 0;
        var unavailable = false;
        var conversations = new HashSet<int>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            MailInsightView insight;
            bool providerDown;
            try
            {
                (insight, providerDown) = await ReadCoreAsync(id, force: false, ct, summarize: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One email that cannot be read now (its account switched AI reading off since it was chosen, it was removed,
                // or anything else) must not end the pass: it is counted as failed, and the next one is read.
                failed++;
                logger.Log(ex is ValidationException or MailMessageNotFoundException ? LogLevel.Information : LogLevel.Warning, ex,
                    "[mail-ai] Email {MessageId} was not read in this pass.", id);
                continue;
            }
            if (insight.Status == nameof(MailInsightStatus.Done))
            {
                read++;
                if (insight.ConversationIdOfMessage is int conversation)
                {
                    conversations.Add(conversation);
                    // Saved now, so the summary is not lost if the pass stops (a shutdown, a cancel) before the summaries
                    // run: a later pass finds it due. Written at the end of this pass, it is cleared again.
                    await PostponeSummariesAsync([conversation], conversations, ct);
                }
            }
            else failed++;
            if (providerDown)
            {
                unavailable = true;
                break; // The model is unreachable; the background job waits before the next pass.
            }
        }
        // Summaries come last, so a conversation's summary uses the readings of all its emails read now
        // (newest first above), not the short snippets of those read later in the same pass. Then the
        // summaries that failed before and are due again are retried, without reading their emails again.
        if (unavailable)
        {
            // The model went down while reading: the conversations of the emails read before it wait for the
            // next pass, as those emails are not read again.
            await PostponeSummariesAsync(conversations, conversations, ct);
        }
        else
        {
            var due = await DueConversationSummariesAsync(take, ct);
            var queue = conversations.Concat(due.Where(c => !conversations.Contains(c))).ToList();
            for (var i = 0; i < queue.Count; i++)
            {
                try
                {
                    if ((await SummarizeCoreAsync(queue[i], ct)).ProviderDown)
                    {
                        unavailable = true;
                        // The model is unreachable: the summaries not tried yet wait for the next pass.
                        await PostponeSummariesAsync(queue.Skip(i + 1), conversations, ct);
                        break;
                    }
                }
                catch (Exception ex) when (ex is ValidationException or MailConversationNotFoundException)
                {
                    logger.LogInformation(ex, "[mail-ai] Conversation {ConversationId} was not summarized.", queue[i]);
                }
            }
        }
        return new MailAiBatchResult(ids.Count, read, failed, unavailable);
    }

    /// <summary>
    /// Keeps summaries the pass could not run for the next one: a conversation without a summary gets a
    /// Pending one, and an existing summary stays as it is with a time to be written again. Neither counts
    /// as a failed attempt. A conversation in <paramref name="withNewEmail"/> had an email read in this pass,
    /// which is new work for its summary, so that summary's attempts start again.
    /// </summary>
    private async Task PostponeSummariesAsync(IEnumerable<int> conversationIds, IReadOnlySet<int> withNewEmail, CancellationToken ct)
    {
        var ids = conversationIds.Distinct().ToList();
        // A summary another reader stores meanwhile makes the insert of its Pending one, and with it the whole
        // save, fail. The next try finds that summary and postpones it like the others, so no conversation's
        // wait is lost. Each failed try settles one conversation, which bounds the tries.
        for (var tries = 0; ids.Count > 0; tries++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var now = time.GetUtcNow().UtcDateTime;
            var at = now + options.RetryDelay;
            // A conversation removed meanwhile (with its account) needs no summary.
            ids = await db.MailConversations.Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
            var existing = await db.MailInsights.Where(i => i.MailConversationId != null && ids.Contains(i.MailConversationId.Value)).ToListAsync(ct);
            foreach (var insight in existing)
            {
                insight.NextAttemptAt = at;
                insight.UpdatedAt = now;
                if (withNewEmail.Contains(insight.MailConversationId!.Value)) insight.Attempts = 0;
            }
            foreach (var id in ids.Except(existing.Select(i => i.MailConversationId!.Value)))
                db.MailInsights.Add(new MailInsight { MailConversationId = id, Status = MailInsightStatus.Pending, NextAttemptAt = at, CreatedAt = now, UpdatedAt = now });
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (tries < ids.Count && ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
            {
                logger.LogInformation(ex, "[mail-ai] A postponed conversation summary was stored by another reader first; postponing again.");
            }
        }
    }

    /// <summary>
    /// Conversations whose summary is due again: failed with fewer attempts than the limit, or postponed
    /// while the model was down (<see cref="PostponeSummariesAsync"/>), the wait over, and with an email in
    /// the conversation that an account with AI reading on holds. A written summary has no next attempt.
    /// </summary>
    private async Task<List<int>> DueConversationSummariesAsync(int take, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var maxAttempts = options.MaxAttempts;
        return await db.MailInsights.AsNoTracking()
            .Where(i => i.MailConversationId != null && i.NextAttemptAt != null && i.NextAttemptAt <= now
                && (i.Status != MailInsightStatus.Failed || i.Attempts < maxAttempts)
                && db.MailMessages.Any(m => m.ConversationId == i.MailConversationId && m.Sources.Any(s => s.MailAccount.AiReadingEnabled)))
            .OrderBy(i => i.NextAttemptAt).ThenBy(i => i.Id)
            .Select(i => i.MailConversationId!.Value).Take(take).ToListAsync(ct);
    }

    public async Task<MailInsightView> SummarizeConversationAsync(int conversationId, CancellationToken ct = default) =>
        (await SummarizeCoreAsync(conversationId, ct)).Insight;

    private async Task<(MailInsightView Insight, bool ProviderDown)> SummarizeCoreAsync(int conversationId, CancellationToken ct)
    {
        if (!options.Enabled) throw new ValidationException(AiReadingOffEverywhere);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conversation = await db.MailConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new MailConversationNotFoundException(conversationId);
        var version = (await CurrentPromptAsync(db, ct)).Version;
        var (emails, inputText) = await ConversationInputAsync(db, conversation, ct);
        var inputHash = Hash(inputText);
        if (emails == 0) throw new ValidationException("AI reading is switched off for every account that holds this conversation.");
        var insight = await db.MailInsights.FirstOrDefaultAsync(i => i.MailConversationId == conversationId, ct);
        var isNew = insight is null;
        if (insight is null)
        {
            insight = new MailInsight { MailConversationId = conversationId, CreatedAt = time.GetUtcNow().UtcDateTime };
            db.MailInsights.Add(insight);
        }
        // New input (a new email, or a new reading of one) is new work: the attempts start again.
        if (insight.InputHash != inputHash) insight.Attempts = 0;

        var (ok, json, model, error, providerDown) = await CompleteJsonAsync(ConversationPrompt, inputText, ValidateConversation, ct);
        // An account can switch AI reading off, and an email can come, while the model writes. The answer is kept only if
        // the conversation's input is still the one sent, checked in the transaction that saves it: a switch-off saved
        // first is seen here, and one saved after clears the summary saved now.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (Hash((await ConversationInputAsync(db, conversation, ct)).Text) != inputHash)
        {
            // The answer is dropped, and the summary is due again, to be written from the input as it now is.
            var now = time.GetUtcNow().UtcDateTime;
            insight.NextAttemptAt = now;
            insight.UpdatedAt = now;
            logger.LogInformation("[mail-ai] Conversation {ConversationId} changed while its summary was written; it is written again.", conversationId);
        }
        else
        {
            var summary = ok ? JsonSerializer.Deserialize<MailAiConversationResult>(json!, Json)! : null;
            if (summary is not null)
                summary = summary with { OpenQuestions = summary.OpenQuestions ?? [], Decisions = summary.Decisions ?? [] };
            Record(insight, version, model, inputHash, ok, summary is null ? null : JsonSerializer.Serialize(summary, Json), summary?.Summary, error, providerDown);
        }
        if (!await TrySaveAsync(db, isNew, ct))
        {
            await transaction.RollbackAsync(ct);
            return (ToView(await StoredInsightAsync(i => i.MailConversationId == conversationId, ct)), providerDown);
        }
        await transaction.CommitAsync(ct);
        return (ToView(insight), providerDown);
    }

    /// <summary>
    /// The text a conversation's summary is written from: its subject, then its last 30 emails that an account with AI
    /// reading on holds, each by its stored reading or a short snippet, and how many such emails it has. An email only
    /// an AI-off account holds never reaches the model, not even through its conversation.
    /// </summary>
    private static async Task<(int Emails, string Text)> ConversationInputAsync(AppDbContext db, MailConversation conversation, CancellationToken ct)
    {
        var messages = await db.MailMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversation.Id && m.Sources.Any(s => s.MailAccount.AiReadingEnabled))
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.SentAt, m.FromName, m.FromAddress, m.ActorName, m.Subject, m.Snippet, m.BodyText })
            .ToListAsync(ct);
        var summaries = await db.MailInsights.AsNoTracking()
            .Where(i => i.MailMessageId != null && i.Summary != null && i.MailMessage!.ConversationId == conversation.Id)
            .ToDictionaryAsync(i => i.MailMessageId!.Value, i => i.Summary, ct);

        var input = new StringBuilder();
        input.AppendLine($"Subject: {conversation.Subject}");
        foreach (var message in messages.TakeLast(30))
        {
            var text = summaries.GetValueOrDefault(message.Id) ?? Trim(MailMessageParser.Snippet(message.BodyText), 600);
            input.AppendLine($"- {message.SentAt:yyyy-MM-dd HH:mm} UTC, {message.ActorName ?? message.FromName ?? message.FromAddress}: {text}");
        }
        return (messages.Count, input.ToString());
    }

    private async Task<(MailInsightView Insight, bool ProviderDown)> ReadCoreAsync(int messageId, bool force, CancellationToken ct,
        bool summarize = true)
    {
        if (!options.Enabled) throw new ValidationException(AiReadingOffEverywhere);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var message = await db.MailMessages.AsNoTracking().Include(m => m.Sources).ThenInclude(s => s.MailAccount)
            .FirstOrDefaultAsync(m => m.Id == messageId, ct) ?? throw new MailMessageNotFoundException(messageId);
        // The off switch keeps an account's mail away from the model, a read asked for by hand included.
        if (!message.Sources.Any(s => s.MailAccount.AiReadingEnabled))
            throw new ValidationException("AI reading is switched off for every account that holds this email.");
        var prompt = await CurrentPromptAsync(db, ct);
        var candidates = await CandidatesAsync(db, message, ct);
        string? conversationSummary = message.ConversationId is int conversationId
            ? await db.MailInsights.AsNoTracking().Where(i => i.MailConversationId == conversationId && i.Summary != null)
                .Select(i => i.Summary).FirstOrDefaultAsync(ct)
            : null;
        var input = BuildInput(message, candidates, conversationSummary);
        // The hash covers the mailbox owners, the email, the projects offered and the prompt version, not the
        // conversation summary: that summary is rewritten after each read, and an unchanged email is not read again.
        var hash = Hash(prompt.Version + "\n" + BuildInput(message, candidates, null));

        var insight = await db.MailInsights.FirstOrDefaultAsync(i => i.MailMessageId == messageId, ct);
        if (!force && insight is { Status: MailInsightStatus.Done } && insight.InputHash == hash && insight.PromptVersion == prompt.Version)
            return (ToView(insight), false);
        var isNew = insight is null;
        if (insight is null)
        {
            insight = new MailInsight { MailMessageId = messageId, CreatedAt = time.GetUtcNow().UtcDateTime };
            db.MailInsights.Add(insight);
        }
        // A forced read, or new instructions, start the attempts again.
        if (force || insight.PromptVersion < prompt.Version) insight.Attempts = 0;

        var (ok, json, model, error, providerDown) = await CompleteJsonAsync(prompt.Text, input, r => Validate(r, candidates), ct);
        MailAiResult? result = ok ? Normalize(JsonSerializer.Deserialize<MailAiResult>(json!, Json)!) : null;
        // An account can switch AI reading off, and the projects offered can change, while the model reads. The answer is
        // kept only if the email is still readable and its input still the one sent, checked in the transaction that
        // saves it: a switch-off saved first is seen here, and the answer is dropped without a trace.
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            if (!await IsStillTheInputAsync(db, messageId, prompt.Version, hash, conversationSummary, ct))
            {
                await transaction.RollbackAsync(ct);
                logger.LogInformation("[mail-ai] Email {MessageId} changed while the model read it; its reading is dropped.", messageId);
                return (ToView(insight) with { ConversationIdOfMessage = message.ConversationId }, providerDown);
            }
            Record(insight, prompt.Version, model, hash, ok, result is null ? null : JsonSerializer.Serialize(result, Json), result?.Summary, error, providerDown);
            if (!await TrySaveAsync(db, isNew, ct))
            {
                await transaction.RollbackAsync(ct);
                return (ToView(await StoredInsightAsync(i => i.MailMessageId == messageId, ct)) with { ConversationIdOfMessage = message.ConversationId }, providerDown);
            }
            await transaction.CommitAsync(ct);
        }

        if (result is not null)
        {
            await ApplySuggestionsAsync(message, result, candidates, ct);
            try
            {
                // KF-39: the people the model found fill the directory's blanks, second to the rules.
                await directory.ApplyAiFindingsAsync(message.Id, result.People ?? [], ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "[mail-ai] The people found in email {MessageId} were not added to the directory.", message.Id);
            }
            if (summarize && message.ConversationId is int conversation && await IsLatestInConversationAsync(db, message, ct))
            {
                try
                {
                    await SummarizeConversationAsync(conversation, ct);
                }
                catch (Exception ex) when (ex is ValidationException or MailConversationNotFoundException)
                {
                    logger.LogInformation(ex, "[mail-ai] Conversation {ConversationId} was not summarized.", conversation);
                }
            }
        }
        return (ToView(insight) with { ConversationIdOfMessage = message.ConversationId }, providerDown);
    }

    /// <summary>
    /// Whether an email is still held by an account with AI reading on, its input, with the projects offered now, is
    /// still the one whose hash is <paramref name="hash"/>, and the conversation summary sent with it still stands. An
    /// account that switches AI reading off clears the summaries that carried its mail, and a reading written with such
    /// a summary would carry that mail on.
    /// </summary>
    private async Task<bool> IsStillTheInputAsync(AppDbContext db, int messageId, int promptVersion, string hash, string? conversationSummary,
        CancellationToken ct)
    {
        var message = await db.MailMessages.AsNoTracking().Include(m => m.Sources).ThenInclude(s => s.MailAccount)
            .FirstOrDefaultAsync(m => m.Id == messageId, ct);
        if (message is null || !message.Sources.Any(s => s.MailAccount.AiReadingEnabled)) return false;
        var summaryNow = message.ConversationId is int conversationId
            ? await db.MailInsights.AsNoTracking().Where(i => i.MailConversationId == conversationId && i.Summary != null)
                .Select(i => i.Summary).FirstOrDefaultAsync(ct)
            : null;
        if (!string.Equals(summaryNow, conversationSummary, StringComparison.Ordinal)) return false;
        return Hash(promptVersion + "\n" + BuildInput(message, await CandidatesAsync(db, message, ct), null)) == hash;
    }

    /// <summary>
    /// Saves a reading. When another reader (the background job, or Read with AI) stored the first
    /// reading of the same email or conversation meanwhile, the unique index refuses the second one,
    /// and that stored reading stands.
    /// </summary>
    private static async Task<bool> TrySaveAsync(AppDbContext db, bool isNew, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (isNew && ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
        {
            return false;
        }
    }

    private async Task<MailInsight> StoredInsightAsync(System.Linq.Expressions.Expression<Func<MailInsight, bool>> which, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.MailInsights.AsNoTracking().FirstAsync(which, ct);
    }

    private void Record(MailInsight insight, int version, string? model, string hash, bool ok, string? json, string? summary, string? error,
        bool providerDown = false)
    {
        var now = time.GetUtcNow().UtcDateTime;
        insight.PromptVersion = version;
        insight.Model = model;
        insight.InputHash = hash;
        insight.UpdatedAt = now;
        if (ok)
        {
            insight.Status = MailInsightStatus.Done;
            insight.ResultJson = json;
            insight.Summary = summary;
            insight.Error = null;
            insight.Attempts = 0;
            insight.NextAttemptAt = null;
        }
        else
        {
            insight.Status = MailInsightStatus.Failed;
            insight.Error = error;
            if (providerDown)
            {
                // An unreachable model says nothing about this input: no attempt is used up, and the next pass, which
                // the background job holds back while the model stays down, tries it again.
                insight.NextAttemptAt = now;
            }
            else
            {
                insight.Attempts++;
                insight.NextAttemptAt = now + options.RetryDelay * insight.Attempts;
            }
        }
    }

    /// <summary>
    /// Calls the model, checks the reply against the schema, and on a bad reply asks once more with
    /// the problem stated. Provider errors never throw (the ILlmClient contract); they come back as a failure.
    /// </summary>
    private async Task<(bool Ok, string? Json, string? Model, string? Error, bool ProviderDown)> CompleteJsonAsync(string system, string user,
        Func<string, string?> validate, CancellationToken ct)
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, system), new(ChatRole.User, user) };
        var callOptions = new LlmCompleteOptions(Temperature: 0.1f, MaxOutputTokens: 1600);
        string? lastError = null;
        string? model = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reply = await llm.CompleteAsync(messages, callOptions, ct);
            model = reply.Model ?? model;
            if (!reply.Ok)
                return (false, null, model, reply.Error ?? "The model did not answer.", reply.ProviderUnavailable);
            var json = ExtractJsonObject(reply.Text);
            var problem = json is null ? "The reply holds no JSON object." : validate(json);
            if (problem is null) return (true, json, model, null, false);
            lastError = problem;
            messages.Add(new ChatMessage(ChatRole.Assistant, reply.Text ?? ""));
            messages.Add(new ChatMessage(ChatRole.User, $"That reply does not match the requested JSON: {problem} Reply again with only the corrected JSON object."));
        }
        return (false, null, model, "The model's reply did not match the schema: " + lastError, false);
    }

    internal static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    /// <summary>Null when the result is usable; otherwise what is wrong with it.</summary>
    internal static string? Validate(string json, Candidates candidates)
    {
        MailAiResult? result;
        try
        {
            result = JsonSerializer.Deserialize<MailAiResult>(json, Json);
        }
        catch (JsonException ex)
        {
            return "It is not valid JSON for the schema (" + ex.Message + ")";
        }
        if (result is null || string.IsNullOrWhiteSpace(result.Summary)) return "\"summary\" is missing.";
        if (result.Summary.Length > 2000) return "\"summary\" is longer than 2000 characters.";
        if (HasEmptyEntry(result.People) || HasEmptyEntry(result.Companies) || HasEmptyEntry(result.Requests) || HasEmptyEntry(result.Decisions)
            || HasEmptyEntry(result.Dates) || HasEmptyEntry(result.Files) || HasEmptyEntry(result.Projects) || HasEmptyEntry(result.Tasks))
            return "A list holds an empty (null) entry.";
        if ((result.Projects ?? []).Any(p => p.Evidence?.Length > MaxEvidenceLength) || (result.Tasks ?? []).Any(t => t.Evidence?.Length > MaxEvidenceLength))
            return $"An evidence is longer than {MaxEvidenceLength} characters.";
        foreach (var project in result.Projects ?? [])
        {
            if (!candidates.Projects.ContainsKey(project.ProjectId)) return $"projectId {project.ProjectId} is not one of the listed projects.";
            if (project.Confidence is < 0 or > 1 || double.IsNaN(project.Confidence)) return "A project confidence is outside 0 to 1.";
        }
        foreach (var task in result.Tasks ?? [])
        {
            if (!candidates.TaskProjects.ContainsKey(task.TaskId)) return $"taskId {task.TaskId} is not one of the listed tasks.";
            if (task.Confidence is < 0 or > 1 || double.IsNaN(task.Confidence)) return "A task confidence is outside 0 to 1.";
        }
        return null;
    }

    /// <summary>The longest evidence a suggested link keeps; a longer one fails validation instead of being cut.</summary>
    public const int MaxEvidenceLength = 2000;

    private static bool HasEmptyEntry<T>(IReadOnlyList<T>? list) => list is not null && list.Any(entry => entry is null);

    private static string? ValidateConversation(string json)
    {
        try
        {
            var result = JsonSerializer.Deserialize<MailAiConversationResult>(json, Json);
            if (result is null || string.IsNullOrWhiteSpace(result.Summary)) return "\"summary\" is missing.";
            return result.Summary.Length > 2000 ? "\"summary\" is longer than 2000 characters." : null;
        }
        catch (JsonException ex)
        {
            return "It is not valid JSON for the schema (" + ex.Message + ")";
        }
    }

    internal sealed record Candidates(IReadOnlyDictionary<int, string> Projects, IReadOnlyDictionary<int, int> TaskProjects, string Text);

    /// <summary>The projects whose accounts hold the email, with their open tasks, offered to the model.</summary>
    private static async Task<Candidates> CandidatesAsync(AppDbContext db, MailMessage message, CancellationToken ct)
    {
        // Only the projects of accounts with AI reading on are offered: an account switched off keeps its projects away too.
        var accountIds = message.Sources.Where(s => s.MailAccount.AiReadingEnabled).Select(s => s.MailAccountId).ToList();
        var projects = await db.ProjectMailAccounts.AsNoTracking().Where(b => accountIds.Contains(b.MailAccountId))
            .Select(b => new { b.Project.Id, b.Project.Name, b.Project.Description }).Distinct().ToListAsync(ct);
        var projectIds = projects.Select(p => p.Id).ToList();
        var tasks = await db.Tasks.AsNoTracking()
            .Where(t => projectIds.Contains(t.Feature.ProjectId) && t.Status != Models.WorkStatus.Done)
            .OrderByDescending(t => t.UpdatedAt).Select(t => new { t.Id, t.Name, t.Feature.ProjectId }).Take(200).ToListAsync(ct);
        var text = new StringBuilder();
        foreach (var project in projects.OrderBy(p => p.Id))
        {
            text.AppendLine($"Project {project.Id}: {project.Name}" + (string.IsNullOrWhiteSpace(project.Description) ? "" : $" — {Trim(project.Description, 300)}"));
            foreach (var task in tasks.Where(t => t.ProjectId == project.Id).Take(50))
                text.AppendLine($"  Task {task.Id}: {Trim(task.Name, 160)}");
        }
        return new Candidates(projects.ToDictionary(p => p.Id, p => p.Name), tasks.ToDictionary(t => t.Id, t => t.ProjectId), text.ToString());
    }

    private string BuildInput(MailMessage message, Candidates candidates, string? conversationSummary)
    {
        // Quoted earlier mail is left out, but an answer written after a quoted question stays.
        var body = MailMessageParser.WithoutQuotedText(message.BodyText);
        var input = new StringBuilder();
        // Every owner once and always in the same order, so an unchanged email keeps its hash.
        foreach (var account in message.Sources.Select(s => s.MailAccount).Where(a => a.AiReadingEnabled).DistinctBy(a => a.Id).OrderBy(a => a.Id))
            input.AppendLine(OwnerLine(account, message.FromAddress));
        input.AppendLine();
        input.AppendLine("Email:");
        input.AppendLine($"From: {message.FromName} <{message.FromAddress}>" + (message.ActorName is null ? "" : $" (on behalf of {message.ActorName} via {message.ActorVia})"));
        input.AppendLine($"To: {Participants(message.ToJson)}");
        if (message.CcJson != "[]") input.AppendLine($"Cc: {Participants(message.CcJson)}");
        input.AppendLine($"Date: {message.SentAt:yyyy-MM-dd HH:mm} UTC");
        input.AppendLine($"Subject: {message.Subject}");
        input.AppendLine($"Kind: {message.Kind}");
        if (message.KindDetailsJson is not null) input.AppendLine($"Details: {Trim(message.KindDetailsJson, 1500)}");
        input.AppendLine();
        input.AppendLine(Trim(body.Trim(), options.BodyCharacterLimit));
        if (!string.IsNullOrWhiteSpace(conversationSummary))
        {
            input.AppendLine();
            input.AppendLine("The conversation so far: " + conversationSummary);
        }
        input.AppendLine();
        input.AppendLine(candidates.Projects.Count == 0 ? "No projects are listed." : "Projects and their open tasks:");
        input.Append(candidates.Text);
        return input.ToString();
    }

    /// <summary>
    /// Names the owner of a mailbox that holds the email, by its address and other own addresses, and says when that owner
    /// sent the email, so that what an owner asks of others is not taken as asked of the owner.
    /// </summary>
    private static string OwnerLine(MailAccount account, string? sender)
    {
        var others = MailAddressing.SplitList(account.OwnAddresses).Where(a => a != account.Address).ToList();
        return $"Mailbox owner: {account.Address}" + (others.Count == 0 ? "" : $" (also {string.Join(", ", others)})")
            + (sender is not null && MailAddressing.OwnAddresses(account).Contains(sender) ? ", who sent this email" : "");
    }

    /// <summary>
    /// Suggested links from the result, never over a person's own decision in that project: the link
    /// service checks for one in the same transaction that saves the suggestion.
    /// </summary>
    private async Task ApplySuggestionsAsync(MailMessage message, MailAiResult result, Candidates candidates, CancellationToken ct)
    {
        foreach (var project in (result.Projects ?? []).Where(p => p.Confidence >= options.SuggestThreshold))
            await SuggestAsync(project.ProjectId, message.Id, null, project.Confidence, project.Evidence, ct, unlessVerified: true);
        foreach (var task in (result.Tasks ?? []).Where(t => t.Confidence >= options.SuggestThreshold))
            await SuggestAsync(candidates.TaskProjects[task.TaskId], message.Id, task.TaskId, task.Confidence, task.Evidence, ct);
    }

    private async Task SuggestAsync(int projectId, int messageId, int? taskId, double confidence, string? evidence, CancellationToken ct,
        bool unlessVerified = false)
    {
        try
        {
            // Already in the project by a rule: nothing to suggest.
            if (unlessVerified && (await queries.GetMessageAsync(messageId, ct, projectId)).Summary.Link is { State: "Verified" }) return;
            await links.SuggestLinkAsync(projectId, new MailLinkInput(MessageId: messageId, TaskId: taskId, State: nameof(MailLinkState.Suggested),
                Source: nameof(MailLinkSource.Ai), Confidence: Math.Round(confidence, 2), Evidence: string.IsNullOrWhiteSpace(evidence) ? null : evidence.Trim()), AiActor, ct);
        }
        catch (Exception ex) when (ex is ValidationException or ProjectNotFoundException or TaskNotFoundException or FeatureNotFoundException
            or MailMessageNotFoundException)
        {
            // A target the rules refuse, or a project, task or email removed since the reading: the other suggestions still go in.
            logger.LogInformation(ex, "[mail-ai] Suggestion for email {MessageId} in project {ProjectId} was not saved.", messageId, projectId);
        }
    }

    /// <summary>Every list present, so readers never meet a missing field.</summary>
    internal static MailAiResult Normalize(MailAiResult result) => result with
    {
        People = result.People ?? [],
        Companies = result.Companies ?? [],
        Requests = result.Requests ?? [],
        Decisions = result.Decisions ?? [],
        Dates = result.Dates ?? [],
        Files = result.Files ?? [],
        Projects = result.Projects ?? [],
        Tasks = result.Tasks ?? []
    };

    private static async Task<bool> IsLatestInConversationAsync(AppDbContext db, MailMessage message, CancellationToken ct) =>
        !await db.MailMessages.AnyAsync(o => o.ConversationId == message.ConversationId
            && (o.SentAt > message.SentAt || (o.SentAt == message.SentAt && o.Id > message.Id)), ct);

    private static async Task<MailAiPrompt> CurrentPromptAsync(AppDbContext db, CancellationToken ct) =>
        await db.MailAiPrompts.AsNoTracking().OrderByDescending(p => p.Version).FirstOrDefaultAsync(ct)
        ?? new MailAiPrompt { Version = 1, Text = DefaultPrompt.Trim(), Actor = null, CreatedAt = DateTime.UnixEpoch };

    private static MailInsightView ToView(MailInsight insight)
    {
        JsonElement? result = null;
        if (!string.IsNullOrWhiteSpace(insight.ResultJson))
        {
            using var document = JsonDocument.Parse(insight.ResultJson);
            result = document.RootElement.Clone();
        }
        return new MailInsightView(insight.Id, insight.MailMessageId, insight.MailConversationId, insight.Status.ToString(), insight.PromptVersion,
            insight.Model, insight.Summary, result, insight.Error, insight.Attempts, insight.NextAttemptAt, insight.UpdatedAt);
    }

    private static string Participants(string json) =>
        string.Join(", ", MailQueryService.ReadParticipants(json).Select(p => p.Name is null ? p.Address : $"{p.Name} <{p.Address}>"));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Trim(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "...";
}
