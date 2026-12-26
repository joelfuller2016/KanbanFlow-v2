namespace KanbanFlow.Services;

public sealed class FleetWorkerOptions
{
    public const string DefaultAzureSubscriptionId = "0f9f9e58-df30-420b-b802-3bc0493508ac";

    public string AzureSubscriptionId { get; init; } = DefaultAzureSubscriptionId;
    public bool AzureVmDiscoveryEnabled { get; init; } = true;
    public TimeSpan AzurePollInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HeartbeatOfflineAfter { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromMinutes(10);
    public bool LeaseSweeperEnabled { get; init; } = true;
    public TimeSpan LeaseSweepInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxStallRetries { get; init; } = 2;
    public TimeSpan GitHubCacheTtl { get; init; } = TimeSpan.FromSeconds(60);
    public bool CompactDashboardEnabled { get; init; }

    public static FleetWorkerOptions FromConfiguration(IConfiguration config, Func<string, string?> env)
    {
        var subscription = FirstNonBlank(
            config["Azure:SubscriptionId"],
            env("AZURE_SUBSCRIPTION_ID"),
            DefaultAzureSubscriptionId)!;

        return new FleetWorkerOptions
        {
            AzureSubscriptionId = subscription.Trim(),
            AzureVmDiscoveryEnabled = config.GetValue("Azure:VmDiscoveryEnabled", true)
                && !string.Equals(env("KANBANFLOW_AZURE_DISCOVERY"), "off", StringComparison.OrdinalIgnoreCase),
            AzurePollInterval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Azure:PollSeconds", 60), 15, 600)),
            HeartbeatOfflineAfter = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Fleet:HeartbeatOfflineSeconds", 90), 30, 600)),
            LeaseTtl = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Fleet:LeaseTtlMinutes", 10), 1, 120)),
            LeaseSweeperEnabled = config.GetValue("Fleet:LeaseSweeperEnabled", true),
            GitHubCacheTtl = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("GitHub:CacheSeconds", 60), 5, 600)),
            CompactDashboardEnabled = config.GetValue("Fleet:CompactDashboard", false)
        };
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
