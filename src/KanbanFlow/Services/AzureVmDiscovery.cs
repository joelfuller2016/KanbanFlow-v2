using System.Diagnostics;
using System.Text.Json;

namespace KanbanFlow.Services;

public sealed record AzureVmDiscoverySnapshot(
    DateTimeOffset? At,
    IReadOnlyList<TeamMachine> Machines,
    string? Warning)
{
    public static AzureVmDiscoverySnapshot Empty { get; } = new(null, [], null);
}

/// <summary>The VMs that the hub has found without a lease, a report or a registration of theirs.</summary>
public interface IDiscoveredVms
{
    IReadOnlyCollection<string> Names { get; }
}

/// <summary>
/// Polls Azure VM inventory through the Azure CLI already signed in on the host.
/// Credentials are never read, stored or logged. Failures become a warning and leave Fleet usable.
/// </summary>
public sealed class AzureVmDiscovery(FleetWorkerOptions options, ILogger<AzureVmDiscovery> logger) : IDiscoveredVms
{
    public IReadOnlyCollection<string> Names => [.. Current.Machines.Select(m => m.Name)];

    private readonly object gate = new();
    private AzureVmDiscoverySnapshot snapshot = AzureVmDiscoverySnapshot.Empty;

    public AzureVmDiscoverySnapshot Current
    {
        get { lock (gate) return snapshot; }
    }

    internal void ReplaceSnapshot(AzureVmDiscoverySnapshot next) => Store(next);

    public async Task<AzureVmDiscoverySnapshot> RefreshAsync(CancellationToken ct)
    {
        if (!options.AzureVmDiscoveryEnabled)
        {
            var disabled = new AzureVmDiscoverySnapshot(DateTimeOffset.UtcNow, [], null);
            Store(disabled);
            return disabled;
        }

        try
        {
            var json = await RunAzAsync(options.AzureSubscriptionId, ct).ConfigureAwait(false);
            var machines = Parse(json, DateTimeOffset.UtcNow);
            var next = new AzureVmDiscoverySnapshot(DateTimeOffset.UtcNow, machines, null);
            Store(next);
            return next;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var warning = FriendlyWarning(ex);
            logger.LogWarning("Azure VM discovery failed: {Warning}", warning);
            AzureVmDiscoverySnapshot previous;
            lock (gate) previous = snapshot;
            var next = previous with { Warning = warning, At = previous.At ?? DateTimeOffset.UtcNow };
            Store(next);
            return next;
        }
    }

    public static IReadOnlyList<TeamMachine> Parse(string json, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var machines = new List<TeamMachine>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var name = ReadString(row, "name");
            if (string.IsNullOrWhiteSpace(name) || name.Length > 64) continue;
            var power = NormalizePower(ReadString(row, "powerState") ?? ReadNestedPower(row));
            machines.Add(new TeamMachine(name.Trim(), power == "running" ? true : power is null ? null : false)
            {
                IsVm = true,
                Power = power,
                SampleAt = at
            });
        }
        return machines;
    }

    private void Store(AzureVmDiscoverySnapshot next)
    {
        lock (gate) snapshot = next;
    }

    private static async Task<string> RunAzAsync(string subscriptionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subscriptionId) || subscriptionId.IndexOfAny([' ', '"', '\'', ';', '&', '|']) >= 0)
            throw new InvalidOperationException("Azure subscription id is missing or invalid.");

        var start = CreateAzStartInfo(subscriptionId, OperatingSystem.IsWindows());

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new InvalidOperationException("Azure CLI could not be started.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            throw new TimeoutException("Azure CLI VM list timed out.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(SanitizeCliError(stderr, process.ExitCode));
        return stdout;
    }

    /// <summary>
    /// Builds the Azure CLI process start info. Windows cannot launch <c>az.cmd</c> with
    /// <see cref="ProcessStartInfo.UseShellExecute"/> false, so that host runs
    /// <c>cmd.exe /d /s /c</c> with a quoted command. The subscription id is already
    /// rejected when it contains spaces or shell metacharacters.
    /// </summary>
    internal static ProcessStartInfo CreateAzStartInfo(string subscriptionId, bool windows)
    {
        var start = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (windows)
        {
            start.FileName = "cmd.exe";
            start.Arguments = $"/d /s /c \"az vm list -d --subscription {subscriptionId} -o json\"";
            return start;
        }

        start.FileName = "az";
        start.ArgumentList.Add("vm");
        start.ArgumentList.Add("list");
        start.ArgumentList.Add("-d");
        start.ArgumentList.Add("--subscription");
        start.ArgumentList.Add(subscriptionId);
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("json");
        return start;
    }

    private static string FriendlyWarning(Exception ex) => ex switch
    {
        TimeoutException => "Azure VM discovery timed out.",
        System.ComponentModel.Win32Exception => "Azure CLI is unavailable.",
        InvalidOperationException io when io.Message.Contains("subscription", StringComparison.OrdinalIgnoreCase)
            => "Azure subscription is not configured correctly.",
        InvalidOperationException io when io.Message.Contains("login", StringComparison.OrdinalIgnoreCase)
            || io.Message.Contains("auth", StringComparison.OrdinalIgnoreCase)
            => "Azure CLI is not signed in.",
        InvalidOperationException io => Truncate(io.Message, 180),
        JsonException => "Azure VM inventory could not be parsed.",
        _ => "Azure VM discovery failed."
    };

    private static string SanitizeCliError(string stderr, int exitCode)
    {
        var text = string.IsNullOrWhiteSpace(stderr) ? $"Azure CLI exited {exitCode}." : stderr.Trim();
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        if (text.Contains("az login", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AADSTS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Please run", StringComparison.OrdinalIgnoreCase))
            return "Azure CLI is not signed in.";
        if (text.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No such file", StringComparison.OrdinalIgnoreCase))
            return "Azure CLI is unavailable.";
        return Truncate(text, 180);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static string? ReadString(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadNestedPower(JsonElement row)
    {
        if (!row.TryGetProperty("instanceView", out var view) || view.ValueKind != JsonValueKind.Object)
            return null;
        if (!view.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var status in statuses.EnumerateArray())
        {
            var code = ReadString(status, "code");
            if (code != null && code.StartsWith("PowerState/", StringComparison.OrdinalIgnoreCase))
                return code;
        }
        return null;
    }

    internal static string? NormalizePower(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        if (value.StartsWith("PowerState/", StringComparison.OrdinalIgnoreCase))
            value = value["PowerState/".Length..];
        if (value.StartsWith("VM ", StringComparison.OrdinalIgnoreCase))
            value = value[3..];
        value = value.Trim().ToLowerInvariant();
        return value is "running" or "starting" or "stopping" or "stopped" or "deallocating"
            or "deallocated" or "hibernated" or "hibernating" ? value : null;
    }
}

public sealed class AzureVmDiscoveryHostedService(
    AzureVmDiscovery discovery,
    FleetWorkerOptions options,
    ILogger<AzureVmDiscoveryHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.AzureVmDiscoveryEnabled)
        {
            logger.LogInformation("[fleet] Azure VM discovery disabled.");
            return;
        }

        try
        {
            await discovery.RefreshAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(options.AzurePollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await discovery.RefreshAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
