using System.Text.Json;
using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

/// <summary>One detected CLI on a Fleet machine, reported at registration or heartbeat.</summary>
public sealed record FleetCliCapability(
    string Name, string DisplayName, string? Version, string? Status, bool Available);

public sealed record FleetCliCapabilityWrite(
    string? Name, string? Version = null, string? Status = null, bool? Available = null);

public sealed record FleetMachineHeartbeatWrite(
    string MachineId, string? DisplayName = null,
    IReadOnlyList<FleetCliCapabilityWrite>? Capabilities = null,
    IReadOnlyList<string>? Roles = null, string? PreferredCli = null);

public sealed record FleetCardRouting(
    int TaskId, int ProjectId, string AssignedRole, IReadOnlyList<string> RequiredCapabilities, string? PreferredCli);

public sealed record FleetMachineEligibility(
    string MachineId, bool Eligible, IReadOnlyList<string> Reasons,
    IReadOnlyList<FleetCliCapability> Capabilities, IReadOnlyList<string> Roles, string? PreferredCli);

/// <summary>Shared CLI, squad-role and card-routing normalization for Fleet Phase 3.</summary>
public static class FleetRouting
{
    public static readonly IReadOnlyList<string> KnownClis = ["claude", "codex", "agy"];
    public static readonly IReadOnlyList<string> KnownRoles = ["frontend", "backend", "qa", "infra", "deployer", "any"];
    public const string DefaultRole = "any";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex VersionPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex StatusPattern = new(@"\A[A-Za-z][A-Za-z0-9._-]{0,31}\z", RegexOptions.CultureInvariant);

    public static string DisplayName(string cli) => NormalizeCli(cli) switch
    {
        "claude" => "Claude",
        "codex" => "Codex",
        "agy" => "Antigravity/agy",
        var other => other
    };

    public static string NormalizeCli(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ValidationException("CLI capability name is required.");
        var trimmed = name.Trim();
        if (trimmed.Equals("claude", StringComparison.OrdinalIgnoreCase)) return "claude";
        if (trimmed.Equals("codex", StringComparison.OrdinalIgnoreCase)) return "codex";
        if (trimmed.Equals("agy", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("antigravity", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("antigravity/agy", StringComparison.OrdinalIgnoreCase))
            return "agy";
        throw new ValidationException("CLI capabilities must be Claude, Codex, or Antigravity/agy.");
    }

    public static string? OptionalCli(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return NormalizeCli(name);
    }

    public static string NormalizeRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return DefaultRole;
        var trimmed = role.Trim().ToLowerInvariant();
        if (!KnownRoles.Contains(trimmed, StringComparer.Ordinal))
            throw new ValidationException("Squad role must be frontend, backend, qa, infra, deployer, or any.");
        return trimmed;
    }

    public static IReadOnlyList<string> NormalizeRoles(IReadOnlyList<string>? roles, bool emptyMeansAny = true)
    {
        if (roles == null || roles.Count == 0) return emptyMeansAny ? [DefaultRole] : [];
        var result = new List<string>();
        foreach (var raw in roles)
        {
            var role = NormalizeRole(raw);
            if (!result.Contains(role, StringComparer.Ordinal)) result.Add(role);
        }
        if (result.Contains(DefaultRole, StringComparer.Ordinal) && result.Count > 1)
            return [DefaultRole];
        return result;
    }

    public static IReadOnlyList<string> NormalizeRequiredCapabilities(IReadOnlyList<string>? capabilities)
    {
        if (capabilities == null || capabilities.Count == 0) return [];
        var result = new List<string>();
        foreach (var raw in capabilities)
        {
            var cli = NormalizeCli(raw);
            if (!result.Contains(cli, StringComparer.Ordinal)) result.Add(cli);
        }
        return result;
    }

    public static IReadOnlyList<FleetCliCapability> NormalizeCapabilities(IReadOnlyList<FleetCliCapabilityWrite>? capabilities)
    {
        if (capabilities == null) return [];
        var result = new List<FleetCliCapability>();
        foreach (var row in capabilities)
        {
            var name = NormalizeCli(row.Name);
            var version = OptionalToken(row.Version, "CLI version", VersionPattern, 64);
            var status = OptionalToken(row.Status, "CLI status", StatusPattern, 32);
            var available = row.Available ?? !string.Equals(status, "missing", StringComparison.OrdinalIgnoreCase);
            var existing = result.FindIndex(c => c.Name == name);
            var capability = new FleetCliCapability(name, DisplayName(name), version, status, available);
            if (existing >= 0) result[existing] = capability;
            else result.Add(capability);
        }
        return result;
    }

    public static string SerializeCapabilities(IReadOnlyList<FleetCliCapability> capabilities) =>
        JsonSerializer.Serialize(capabilities.Select(c => new
        {
            name = c.Name,
            version = c.Version,
            status = c.Status,
            available = c.Available
        }), Json);

    public static IReadOnlyList<FleetCliCapability> ParseCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var parsed = JsonSerializer.Deserialize<FleetCliCapabilityWrite[]>(json, Json);
            return NormalizeCapabilities(parsed);
        }
        catch (Exception ex) when (ex is JsonException or ValidationException)
        {
            return [];
        }
    }

    public static string SerializeList(IReadOnlyList<string> values) => JsonSerializer.Serialize(values, Json);

    public static IReadOnlyList<string> ParseRoles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [DefaultRole];
        try
        {
            return NormalizeRoles(JsonSerializer.Deserialize<string[]>(json, Json));
        }
        catch (Exception ex) when (ex is JsonException or ValidationException)
        {
            return [DefaultRole];
        }
    }

    public static IReadOnlyList<string> ParseRequiredCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return NormalizeRequiredCapabilities(JsonSerializer.Deserialize<string[]>(json, Json));
        }
        catch (Exception ex) when (ex is JsonException or ValidationException)
        {
            return [];
        }
    }

    public static FleetMachineEligibility Evaluate(
        string machineId,
        IReadOnlyList<FleetCliCapability> capabilities,
        IReadOnlyList<string> machineRoles,
        IReadOnlyList<string> assignmentRoles,
        string? machinePreferredCli,
        FleetCardRouting card)
    {
        var reasons = new List<string>();
        var roles = MergeRoles(machineRoles, assignmentRoles);
        var requiredRole = NormalizeRole(card.AssignedRole);
        if (requiredRole != DefaultRole
            && !roles.Contains(DefaultRole, StringComparer.Ordinal)
            && !roles.Contains(requiredRole, StringComparer.Ordinal))
        {
            reasons.Add($"Machine roles [{string.Join(", ", roles)}] do not include {requiredRole}.");
        }

        // Machines that have never reported CLI capabilities stay eligible so existing
        // Phase 1/2 runners keep claiming cards until they send a capability heartbeat.
        if (capabilities.Count > 0)
        {
            foreach (var required in card.RequiredCapabilities)
            {
                var match = capabilities.FirstOrDefault(c => c.Name == required);
                if (match == null || !match.Available)
                    reasons.Add($"{DisplayName(required)} is required and is not available on this machine.");
            }
        }

        return new(machineId, reasons.Count == 0, reasons, capabilities, roles, machinePreferredCli);
    }

    public static IReadOnlyList<string> MergeRoles(IReadOnlyList<string> machineRoles, IReadOnlyList<string> assignmentRoles)
    {
        var machine = DistinctRoles(machineRoles);
        var assignment = DistinctRoles(assignmentRoles);
        var machineWild = IsWildcard(machine);
        var assignmentWild = IsWildcard(assignment);

        // Unreported machine roles default to ["any"]. That wildcard must not swallow an
        // explicit project assignment such as qa; the assignment is the narrower constraint.
        if (machineWild && assignmentWild) return [DefaultRole];
        if (machineWild) return assignment;
        if (assignmentWild) return machine;

        return machine.Where(role => assignment.Contains(role, StringComparer.Ordinal)).ToArray();
    }

    private static IReadOnlyList<string> DistinctRoles(IReadOnlyList<string> roles)
    {
        var result = new List<string>();
        foreach (var role in roles)
        {
            var normalized = NormalizeRole(role);
            if (!result.Contains(normalized, StringComparer.Ordinal)) result.Add(normalized);
        }
        return result;
    }

    private static bool IsWildcard(IReadOnlyList<string> roles) =>
        roles.Count == 0 || roles.Contains(DefaultRole, StringComparer.Ordinal);

    public static bool TagsReferenceTask(string? tags, int taskId)
    {
        if (string.IsNullOrWhiteSpace(tags) || taskId <= 0) return false;
        foreach (var part in tags.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals($"task:{taskId}", StringComparison.OrdinalIgnoreCase)
                || part.Equals($"card:{taskId}", StringComparison.OrdinalIgnoreCase)
                || part.Equals($"#{taskId}", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? OptionalToken(string? value, string name, Regex pattern, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ValidationException($"{name} must be at most {maxLength} characters.");
        if (!pattern.IsMatch(trimmed))
            throw new ValidationException($"{name} contains unsupported characters.");
        return trimmed;
    }
}
