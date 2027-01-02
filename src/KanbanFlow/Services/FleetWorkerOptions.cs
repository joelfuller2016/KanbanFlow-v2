namespace KanbanFlow.Services;

public sealed class FleetWorkerOptions
{
    public const string DefaultAzureSubscriptionId = "0f9f9e58-df30-420b-b802-3bc0493508ac";

    public string AzureSubscriptionId { get; init; } = DefaultAzureSubscriptionId;
    public bool AzureVmDiscoveryEnabled { get; init; } = true;
    public TimeSpan AzurePollInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HeartbeatOfflineAfter { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan SnapshotOfflineAfter { get; init; } = TimeSpan.FromMinutes(5);
    public int CpuWarningPercent { get; init; } = 90;
    public int RamWarningPercent { get; init; } = 90;
    public int DiskWarningPercent { get; init; } = 90;
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromMinutes(10);
    public bool LeaseSweeperEnabled { get; init; } = true;
    public TimeSpan LeaseSweepInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxStallRetries { get; init; } = 2;
    public TimeSpan GitHubCacheTtl { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan GitHubCardPollInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan GitHubNegativeCacheTtl { get; init; } = TimeSpan.FromSeconds(15);
    public int GitHubMaxConcurrentRefreshes { get; init; } = 2;
    public int GitHubMaxRequestsPerRefresh { get; init; } = 400;
    public int GitHubMaxRefreshGates { get; init; } = 64;
    public IReadOnlyList<string> GitHubAllowedRepositories { get; init; } = [];
    public bool CompactDashboardEnabled { get; init; }

    public static FleetWorkerOptions FromConfiguration(IConfiguration config, Func<string, string?> env)
    {
        var subscription = FirstNonBlank(
            config["Azure:SubscriptionId"],
            env("AZURE_SUBSCRIPTION_ID"),
            DefaultAzureSubscriptionId)!;
        var interval = Math.Clamp(config.GetValue("Fleet:HeartbeatIntervalSeconds", 30), 1, 600);
        var missed = Math.Clamp(config.GetValue("Fleet:MissedHeartbeatLimit", 3), 1, 60);
        var offlineSeconds = config.GetValue<int?>("Fleet:HeartbeatOfflineSeconds") is int legacyTimeout
            ? Math.Clamp(legacyTimeout, 30, 600)
            : interval * missed;

        return new FleetWorkerOptions
        {
            AzureSubscriptionId = subscription.Trim(),
            AzureVmDiscoveryEnabled = config.GetValue("Azure:VmDiscoveryEnabled", true)
                && !string.Equals(env("KANBANFLOW_AZURE_DISCOVERY"), "off", StringComparison.OrdinalIgnoreCase),
            AzurePollInterval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Azure:PollSeconds", 60), 15, 600)),
            HeartbeatOfflineAfter = TimeSpan.FromSeconds(offlineSeconds),
            SnapshotOfflineAfter = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Fleet:SnapshotOfflineSeconds", 300), 1, 86400)),
            CpuWarningPercent = Math.Clamp(config.GetValue("Fleet:CpuWarningPercent", 90), 0, 100),
            RamWarningPercent = Math.Clamp(config.GetValue("Fleet:RamWarningPercent", 90), 0, 100),
            DiskWarningPercent = Math.Clamp(config.GetValue("Fleet:DiskWarningPercent", 90), 0, 100),
            LeaseTtl = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Fleet:LeaseTtlMinutes", 10), 1, 120)),
            LeaseSweeperEnabled = config.GetValue("Fleet:LeaseSweeperEnabled", true),
            GitHubCacheTtl = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("GitHub:CacheSeconds", 60), 5, 600)),
            GitHubCardPollInterval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Fleet:GitHubPollSeconds", 60), 5, 3600)),
            GitHubNegativeCacheTtl = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("GitHub:NegativeCacheSeconds", 15), 5, 120)),
            GitHubMaxConcurrentRefreshes = Math.Clamp(config.GetValue("GitHub:MaxConcurrentRefreshes", 2), 1, 8),
            GitHubMaxRequestsPerRefresh = Math.Clamp(config.GetValue("GitHub:MaxRequestsPerRefresh", 400), 10, 2000),
            GitHubMaxRefreshGates = Math.Clamp(config.GetValue("GitHub:MaxRefreshGates", 64), 8, 256),
            GitHubAllowedRepositories = ReadAllowlist(config, env),
            CompactDashboardEnabled = config.GetValue("Fleet:CompactDashboard", false)
        };
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static IReadOnlyList<string> ReadAllowlist(IConfiguration config, Func<string, string?> env)
    {
        var values = new List<string>();
        foreach (var child in config.GetSection("GitHub:AllowedRepositories").GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
                values.Add(child.Value.Trim());
        }

        AddCsv(values, config["GitHub:AllowedRepositories"]);
        AddCsv(values, env("KANBANFLOW_GITHUB_ALLOWED_REPOS"));
        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AddCsv(List<string> values, string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv) || csv.Contains('[', StringComparison.Ordinal))
            return;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            values.Add(part);
    }
}
