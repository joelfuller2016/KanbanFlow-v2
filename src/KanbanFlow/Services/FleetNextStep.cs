using System.Globalization;

namespace KanbanFlow.Services;

/// <summary>Derives a bot's Next text and the orchestrator plan from role, phase and lease state.</summary>
public static class FleetNextStep
{
    public static readonly IReadOnlyList<string> Roles = ["build", "review", "qa", "deploy"];
    public static readonly IReadOnlyList<string> Phases =
        ["claimed", "brief-read", "working", "tests", "pr-opened", "handoff", "review", "qa", "merge", "deploy", "stalled"];

    private static readonly TimeSpan HeartbeatStale = TimeSpan.FromMinutes(2);

    public static string Role(string? role, string? phase = null, string? stage = null)
    {
        var value = (role ?? stage)?.Trim().ToLowerInvariant();
        return value switch
        {
            "review" or "reviewer" => "review",
            "qa" => "qa",
            "deploy" or "deployer" or "ship" => "deploy",
            "build" or "dev" or "frontend" or "backend" or "infra" or "any" => "build",
            _ => phase switch
            {
                "review" => "review",
                "qa" => "qa",
                "deploy" or "merge" => "deploy",
                _ => "build"
            }
        };
    }

    public static string? Next(string? role, string? phase, string? stage = null)
    {
        if (string.IsNullOrWhiteSpace(phase)) return null;
        var key = Role(role, phase, stage);
        return (key, phase) switch
        {
            ("build", "claimed") => "Read the brief",
            ("build", "brief-read") => "Start the work",
            ("build", "working") => "Run tests, then open a PR",
            ("build", "tests") => "Open the PR",
            ("build", "pr-opened") => "Hand off to review",
            ("build", "handoff") => "Wait for review",
            ("build", "review") => "Wait for the review result",
            ("build", "qa") => "Wait for QA",
            ("build", "merge") => "Wait for merge",
            ("build", "deploy") => "Wait for deploy",
            ("build", "stalled") => "Resume the current step",
            ("review", "claimed") => "Read the brief",
            ("review", "brief-read") => "Read the diff",
            ("review", "working") => "Finish the review",
            ("review", "tests") => "Finish the review",
            ("review", "pr-opened") => "Record the review",
            ("review", "handoff") => "Hand off to QA",
            ("review", "review") => "Approve it or send it back to Build with notes",
            ("review", "qa") => "Wait for QA",
            ("review", "merge") => "Wait for merge",
            ("review", "deploy") => "Wait for deploy",
            ("review", "stalled") => "Resume the review",
            ("qa", "claimed") => "Read the brief",
            ("qa", "brief-read") => "Open the TEST board",
            ("qa", "working") => "Run the QA checks",
            ("qa", "tests") => "Record the QA result",
            ("qa", "pr-opened") => "Continue QA",
            ("qa", "handoff") => "Hand off to Ship",
            ("qa", "review") => "Continue QA",
            ("qa", "qa") => "Pass it to Ship, or send it back with the failed step",
            ("qa", "merge") => "Wait for merge",
            ("qa", "deploy") => "Wait for deploy",
            ("qa", "stalled") => "Resume QA",
            ("deploy", "claimed") => "Read the brief",
            ("deploy", "brief-read") => "Start the deploy",
            ("deploy", "working") => "Wait for the Hub deploy to finish",
            ("deploy", "tests") => "Run the live checks",
            ("deploy", "pr-opened") => "Continue the deploy",
            ("deploy", "handoff") => "Finish shipping",
            ("deploy", "review") => "Continue the deploy",
            ("deploy", "qa") => "Continue the deploy",
            ("deploy", "merge") => "Deploy the merge",
            ("deploy", "deploy") => "Run the live checks on TEST",
            ("deploy", "stalled") => "Resume the deploy",
            _ => null
        };
    }

    public static string LocalClock(DateTime utc, TimeZoneInfo? zone = null)
    {
        var instant = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(instant, zone ?? TimeZoneInfo.Local);
        return local.ToString("h:mm tt", CultureInfo.InvariantCulture);
    }

    public static (string? Text, DateTime? At) Plan(
        DateTime nowUtc, DateTime? heartbeatAtUtc, DateTime? leaseExpiresAtUtc, int? taskId,
        bool pcOffline, bool stalled, int stallRetryCount, int maxStallRetries, TimeZoneInfo? zone = null)
    {
        if (leaseExpiresAtUtc is not DateTime expiry || taskId is not int id)
            return (null, null);
        var at = DateTime.SpecifyKind(expiry, DateTimeKind.Utc);
        var clock = LocalClock(at, zone);
        if (pcOffline)
            return ($"Moves #{id} to the next free bot at {clock}", at);
        var beat = heartbeatAtUtc is DateTime value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : (DateTime?)null;
        if (beat is null || nowUtc - beat > HeartbeatStale)
            return ($"Requeues at {clock}", at);
        if (!stalled) return (null, null);
        if (stallRetryCount < maxStallRetries)
            return ($"Retries at {clock}", at);
        return ($"Marks blocked at {clock}, asks orchestrator", at);
    }

    internal static bool PcOffline(FleetWorkerPresence? presence) =>
        presence is { Online: false, NotReporting: false };
}
