using System.Text.Json;

namespace KanbanFlow.Models;

public sealed record PcDisk(string Name, long FreeBytes, long TotalBytes)
{
    public double Percent => 100d * (TotalBytes - FreeBytes) / TotalBytes;
}

public sealed record PcLane(string LaneId, int AgentProcesses);

public sealed record PcSnapshot(DateTimeOffset SampledAt, double? CpuPercent, long RamUsedBytes,
    long RamTotalBytes, PcDisk[] Disks, PcLane[] Lanes, int PollIntervalMs = 40000)
{
    public double RamPercent => 100d * RamUsedBytes / RamTotalBytes;

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true
    };

    internal static PcSnapshot? Parse(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } json) return null;
        static bool Valid(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64 && !name.Any(char.IsControl);
        try
        {
            var s = json.Deserialize<PcSnapshot>(Wire);
            if (s == null || s.SampledAt == default || s.PollIntervalMs is < 1 or > 600000 ||
                (s.CpuPercent is double cpu && (!double.IsFinite(cpu) || cpu is < 0 or > 100)) ||
                s.RamTotalBytes <= 0 || s.RamUsedBytes < 0 || s.RamUsedBytes > s.RamTotalBytes ||
                s.Disks is not { Length: <= 64 } || s.Lanes is not { Length: <= 32 } ||
                s.Disks.Any(d => d == null || !Valid(d.Name) || d.TotalBytes <= 0 || d.FreeBytes < 0 || d.FreeBytes > d.TotalBytes) ||
                s.Lanes.Any(l => l == null || !Valid(l.LaneId) || l.AgentProcesses is < 0 or > 256) ||
                s.Lanes.DistinctBy(l => l.LaneId, StringComparer.OrdinalIgnoreCase).Count() != s.Lanes.Length)
                return null;
            return s;
        }
        catch (JsonException) { return null; }
    }
}

// Keep the original PC timestamp even when the PC clock is ahead of the hub.
public sealed record StoredPcSnapshot(PcSnapshot Snapshot, DateTimeOffset EffectiveAt)
{
    public DateTimeOffset StaleAt => EffectiveAt.AddMilliseconds(2L * Snapshot.PollIntervalMs);

    public string StatusAt(DateTimeOffset now, TimeSpan offlineAfter) =>
        now - EffectiveAt > offlineAfter ? "offline" : now < StaleAt ? "online" : "not-reporting";
}

public sealed class FleetPcSample
{
    public required string MachineName { get; set; }
    public DateTime At { get; set; }
    public int PollIntervalMs { get; set; }
    public bool CpuMissing { get; set; }
    public double Cpu { get; set; }
    public double Ram { get; set; }
}

public sealed class FleetMachinePreference
{
    public required string MachineId { get; set; }
    public bool Retired { get; set; }
}
