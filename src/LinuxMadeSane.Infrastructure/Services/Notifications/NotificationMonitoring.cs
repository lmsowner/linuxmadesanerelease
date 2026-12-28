// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Globalization;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

internal sealed partial class NotificationState
{
    public long? CpuTotal { get; set; }
    public long CpuIdle { get; set; }
    public int BusyChecks { get; set; }
    public int LowMemoryChecks { get; set; }
    public bool? PortalOverdue { get; set; }
    public long? DockerUntil { get; set; }
    public HashSet<string> UnhealthyContainers { get; set; } = [];

    internal bool Watches(params Activity[] kinds) => kinds.Any(k => Settings.Rules[k] != MailRule.Off);

    private static readonly Activity[] DockerRules =
    [
        Activity.ContainerChanged, Activity.ContainerFailed, Activity.ContainerStarted, Activity.ContainerStopped,
        Activity.ContainerRestart, Activity.ContainerOom, Activity.ContainerUnhealthy, Activity.ContainerHealthy
    ];

    private void ResetObservations()
    {
        CpuTotal = null;
        CpuIdle = BusyChecks = LowMemoryChecks = 0;
        PortalOverdue = null;
        DockerUntil = null;
        UnhealthyContainers.Clear();
    }

    internal async Task ObserveAdditionalAsync(IServiceProvider provider, DateTimeOffset now, List<string> warnings, CancellationToken ct)
    {
        if (Watches(Activity.CpuPressure, Activity.MemoryPressure, Activity.PressureCleared) && OperatingSystem.IsLinux())
        {
            try
            {
                using var stat = File.OpenText("/proc/stat");
                var line = await stat.ReadLineAsync(ct) ?? throw new InvalidDataException();
                var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
                    .Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                var mem = await File.ReadAllLinesAsync("/proc/meminfo", ct);
                long Read(string key) => long.Parse(mem.First(l => l.StartsWith(key, StringComparison.Ordinal))
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);
                ObservePressure(values.Sum(), values[3] + values[4], 100d * Read("MemAvailable:") / Read("MemTotal:"), now);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                CpuTotal = null;
                warnings.Add("CPU or memory readings unavailable.");
            }
        }
        if (Watches(Activity.PortalLost, Activity.PortalRestored))
        {
            try
            {
                var contact = await provider.GetRequiredService<LinuxMadeSaneDbContext>().PortalConnectionSettings.AsNoTracking()
                    .Where(p => p.IsEnabled && p.PortalInstanceId != null).Select(p => p.LastHeartbeatAtUtc).FirstOrDefaultAsync(ct);
                ObserveHeartbeat(contact, now);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { warnings.Add("Portal heartbeat unavailable."); }
        }
        if (Watches(DockerRules) &&
            OperatingSystem.IsLinux() && File.Exists("/var/run/docker.sock"))
        {
            // Ask for a closed time window, never a long-running stream or an inspect of environment variables.
            var until = now.ToUnixTimeSeconds() - 1;
            var since = Math.Max(until - 300, DockerUntil ?? SinceUtc.ToUnixTimeSeconds() + 1);
            if (since >= until) return;
            try
            {
                var result = await provider.GetRequiredService<ILinuxCommandRunner>().RunAsync(
                    new("docker", ["events", "--since", since.ToString(CultureInfo.InvariantCulture),
                        "--until", until.ToString(CultureInfo.InvariantCulture), "--filter", "type=container",
                        "--format", "{{.TimeNano}}|{{.Action}}|{{.Actor.ID}}|{{index .Actor.Attributes \"exitCode\"}}"],
                        true, TimeSpan.FromSeconds(6), "Read recent Docker lifecycle events") { OutputTailCharacters = 65536 }, false, ct);
                if (result.ExitCode != 0) throw new InvalidOperationException();
                ObserveDocker(result.StandardOutput, since, until, now);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { warnings.Add("Recent Docker events unavailable."); }
        }
    }

    internal void ObservePressure(long total, long idle, double available, DateTimeOffset now)
    {
        if (CpuTotal is { } last && total > last && idle >= CpuIdle)
            BusyChecks = Check(BusyChecks, 100d * (idle - CpuIdle) / (total - last), Activity.CpuPressure, "CPU");
        CpuTotal = total;
        CpuIdle = idle;
        LowMemoryChecks = Check(LowMemoryChecks, available, Activity.MemoryPressure, "Memory");

        int Check(int streak, double free, Activity kind, string source)
        {
            if (streak >= 3)
            {
                if (free < 15) return 3;
                Record(Activity.PressureCleared, source, now);
                return 0;
            }
            if (free >= 10) return 0;
            if (streak == 2) Record(kind, source, now);
            return streak + 1;
        }
    }

    internal void ObserveHeartbeat(DateTimeOffset? last, DateTimeOffset now)
    {
        if (last is null) { PortalOverdue = null; return; }
        var overdue = now - last.Value >= TimeSpan.FromMinutes(3);
        if (overdue && PortalOverdue != true) Record(Activity.PortalLost, "No heartbeat for three minutes", now, PortalOverdue is null);
        if (!overdue && PortalOverdue == true) Record(Activity.PortalRestored, "", now);
        PortalOverdue = overdue;
    }

    internal void ObserveDocker(string text, long since, long until, DateTimeOffset now)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var row = line.Split('|');
            if (row.Length != 4 || !long.TryParse(row[0], out var nano) ||
                nano / 1_000_000_000 < Math.Max(since, DockerUntil ?? 0) || nano / 1_000_000_000 >= until ||
                row[2].Length is < 12 or > 64 || !row[2].All(char.IsAsciiHexDigit)) continue;
            var id = row[2][..12];
            switch (row[1])
            {
                case "create": case "destroy":
                    UnhealthyContainers.Remove(id);
                    Record(Activity.ContainerChanged, id, now); break;
                case "start": Record(Activity.ContainerStarted, id, now); break;
                case "stop": Record(Activity.ContainerStopped, id, now); break;
                case "restart": Record(Activity.ContainerRestart, id, now); break;
                case "oom": Record(Activity.ContainerOom, id, now); break;
                case "die" when int.TryParse(row[3], out var code) && code != 0:
                    Record(Activity.ContainerFailed, id, now); break;
                case "health_status: unhealthy":
                    if (UnhealthyContainers.Count < 1024) UnhealthyContainers.Add(id);
                    Record(Activity.ContainerUnhealthy, id, now); break;
                case "health_status: healthy" when UnhealthyContainers.Remove(id):
                    Record(Activity.ContainerHealthy, id, now); break;
            }
        }
        DockerUntil = until;
    }
}
