namespace KanbanFlow.Models;

/// <summary>Latest PC worker heartbeat. One row per machine name.</summary>
public sealed class FleetPcHeartbeat
{
    public required string MachineName { get; set; }
    public double? CpuPercent { get; set; }
    public double? FreeRamGiB { get; set; }
    public double? FreeDiskGiB { get; set; }
    public int ClaudeProcesses { get; set; }
    public int CodexProcesses { get; set; }
    public string? WorktreeBranch { get; set; }
    public int? CardId { get; set; }
    public string? Actor { get; set; }
    public bool RateLimited { get; set; }
    public string? EngineStatus { get; set; }
    public DateTime ReceivedAt { get; set; }
}
