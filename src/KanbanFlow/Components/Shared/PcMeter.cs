using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Components.Shared;

public sealed record PcMeter(string Label, double? Percent, bool High)
{
    public static PcMeter[] Build(StoredPcSnapshot report, FleetPcSample[] history, FleetWorkerOptions options)
    {
        var s = report.Snapshot;
        var end = report.EffectiveAt.UtcDateTime;
        var cpu = s.CpuPercent is double current
            ? history.Where(p => !p.CpuMissing && p.At <= end && end - p.At < TimeSpan.FromMinutes(1))
                .Select(p => p.Cpu).DefaultIfEmpty(current).Average()
            : (double?)null;
        var disk = s.Disks.MaxBy(d => d.Percent);
        var meters = new List<PcMeter>
        {
            cpu is null ? new("CPU not measured yet", null, false)
                : new($"CPU {cpu:0}% · 1 min" + (cpu > options.CpuWarningPercent ? " high" : ""), cpu, cpu > options.CpuWarningPercent),
            new($"RAM {s.RamPercent:0}%" + (s.RamPercent > options.RamWarningPercent ? " · high" : ""),
                s.RamPercent, s.RamPercent > options.RamWarningPercent)
        };
        if (disk != null)
        {
            var high = disk.Percent > options.DiskWarningPercent;
            meters.Add(new($"Disk {disk.Percent:0}%" + (high ? $" · {disk.FreeBytes / 1e9:0.#} GB left" : ""), disk.Percent, high));
        }
        return meters.ToArray();
    }

    public static string Path(FleetPcSample[] points, DateTime now, bool cpu)
    {
        var path = new System.Text.StringBuilder();
        FleetPcSample? last = null;
        foreach (var p in points)
        {
            if (cpu && p.CpuMissing)
            {
                last = null;
                continue;
            }
            var gap = last == null || (p.At - last.At).TotalMilliseconds >= 2L * last.PollIntervalMs;
            var x = 360 - (now - p.At).TotalSeconds / 10;
            var y = 50 - (cpu ? p.Cpu : p.Ram) / 2;
            path.Append(FormattableString.Invariant($"{(gap ? 'M' : 'L')}{x:0.##},{y:0.##}h0.01 "));
            last = p;
        }
        return path.ToString();
    }
}
