using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetMemoryNoteView(
    int Id, int ProjectId, string Title, string Content, string Author, string? Provider,
    string? Tags, DateTime CreatedAt, DateTime UpdatedAt, int? SupersededById, int? TaskId = null);

public sealed record FleetMemoryWrite(
    string Title, string Content, string? Author = null, string? AgentName = null,
    string? Provider = null, string? Tags = null, int? SupersedesId = null, int? TaskId = null);

public sealed record FleetHandoffView(
    int Id, int TaskId, string? MachineId, string AgentName, string? Provider, string Summary,
    string? NextStep, string? Branch, string? PrUrl, string? IssueUrl, string? Status, DateTime CreatedAt,
    string? WorktreePath = null, string? TestsRun = null, string? WhatsLeft = null, string? Risks = null,
    string? HowToVerify = null, string? DriveNotesUrl = null, string? Stage = null, string? Outcome = null,
    string? Environment = null, bool Packet = false);

public sealed record FleetHandoffWrite(
    string? MachineId, string AgentName, string? Provider, string Summary, string? NextStep,
    string? Branch, string? PrUrl, string? IssueUrl, string? Status,
    string? WorktreePath = null, string? TestsRun = null, string? WhatsLeft = null, string? Risks = null,
    string? HowToVerify = null, string? DriveNotesUrl = null, string? Stage = null, string? Outcome = null,
    string? Environment = null, bool Packet = false);

public sealed record FleetLeaseWrite(
    string MachineId, string LaneId, string? Provider = null, int? TtlSeconds = null, bool RateLimited = false,
    bool Rollback = false, bool Transfer = false, bool Advance = false, string? Reason = null, int? LeaseId = null)
{
    public bool FailedRelease => FleetLeaseReleaseReasons.IsFailed(Reason) || Rollback;
}

/// <summary>Shared helpers for fleet memory, handoff and lease writes.</summary>
public static class FleetCoordination
{
    public const int DefaultLeaseTtlSeconds = 120;
    public const int MinLeaseTtlSeconds = 15;
    public const int MaxLeaseTtlSeconds = 3600;
    public static readonly IReadOnlyList<string> KnownProviders = ["Claude", "Codex", "GSD"];

    private static readonly Regex GitHubWorkItem = new(
        @"\Ahttps://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/(?:pull|issues)/\d+(?:[/?#].*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string RequireText(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ValidationException($"{name} is required.");
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        return trimmed;
    }

    /// <summary>Require non-blank authored text while keeping the original Markdown whitespace.</summary>
    public static string RequireAuthoredText(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ValidationException($"{name} is required.");
        if (value.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        return value;
    }

    public static string? OptionalText(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        return trimmed;
    }

    /// <summary>Keep authored optional Markdown, treating blank values as absent.</summary>
    public static string? OptionalAuthoredText(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        return value;
    }

    public static string? NormalizeProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return null;
        var match = KnownProviders.FirstOrDefault(p => p.Equals(provider.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new ValidationException("Provider must be Claude, Codex, or GSD.");
        return match;
    }

    public static string NormalizeLaneId(string? laneId)
    {
        var value = RequireText(laneId, "Lane id", 64);
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}\z"))
            throw new ValidationException("Lane id must start with a letter or digit and use letters, digits, '.', '_', ':' or '-'.");
        return value;
    }

    public static int NormalizeTtl(int? ttlSeconds)
    {
        var ttl = ttlSeconds ?? DefaultLeaseTtlSeconds;
        if (ttl is < MinLeaseTtlSeconds or > MaxLeaseTtlSeconds)
            throw new ValidationException($"Lease TTL must be between {MinLeaseTtlSeconds} and {MaxLeaseTtlSeconds} seconds.");
        return ttl;
    }

    public static string? NormalizeGitHubUrl(string? url, string name)
    {
        var value = OptionalText(url, name, 500);
        if (value == null) return null;
        if (!GitHubWorkItem.IsMatch(value))
            throw new ValidationException($"{name} must be a GitHub pull request or issue URL.");
        return value;
    }

    public static string NormalizeGitHubPrUrl(string? url, string name = "PR URL")
    {
        var value = RequireText(url, name, 500);
        if (!GitHubWorkItem.IsMatch(value) || value.Contains("/issues/", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException($"{name} must be a GitHub pull request URL.");
        return value;
    }

    public static string? NormalizeDriveNotesUrl(string? url)
    {
        var value = OptionalText(url, "Drive notes URL", 500);
        if (value == null) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
            throw new ValidationException("Drive notes URL must be an https URL.");
        return value;
    }

    public static string Actor(string? author, string? agentName, string fallback = "api")
    {
        var value = OptionalText(author, "Author", 200) ?? OptionalText(agentName, "Agent name", 200);
        return value ?? fallback;
    }

    public static async Task<(int ProjectId, string Name)> RequireTaskAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var row = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Feature.ProjectId, t.Name })
            .FirstOrDefaultAsync(ct);
        if (row == null) throw new TaskNotFoundException(taskId);
        return (row.ProjectId, row.Name);
    }

    public static async Task RequireProjectAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new ValidationException($"Project {projectId} was not found.");
    }
}

/// <summary>Release reasons that return a dispatched card to the queue instead of completing it.</summary>
public static class FleetLeaseReleaseReasons
{
    public static bool IsFailed(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        var value = reason.Trim().ToLowerInvariant();
        return value is "failed" or "failure" or "rollback" or "rolled-back" or "error";
    }
}
