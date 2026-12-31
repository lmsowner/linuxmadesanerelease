// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Models.Monitoring;

public sealed record LocalSystemMonitorCaptureOptions(
    bool IncludeProcessIo = false,
    bool IncludeListeningPorts = false,
    bool IncludeNetworkInterfaces = false,
    bool IncludeSocketSummary = false)
{
    // The scheduled summary needs process counts and rate history for all PIDs,
    // but only displays identity and command lines for the ten busiest.
    public bool TopCpuOnly { get; init; }
    public static LocalSystemMonitorCaptureOptions Overview { get; } = new();

    public static LocalSystemMonitorCaptureOptions Network { get; } = new(
        IncludeNetworkInterfaces: true,
        IncludeSocketSummary: true);

    public static LocalSystemMonitorCaptureOptions Processes { get; } = new(
        IncludeProcessIo: true,
        IncludeListeningPorts: true,
        IncludeNetworkInterfaces: true,
        IncludeSocketSummary: true);
}

public sealed record LocalSystemMonitorSnapshot(
    string HostName,
    string OperatingSystem,
    string KernelVersion,
    DateTimeOffset CapturedAtUtc,
    double? SampleDurationSeconds,
    TimeSpan Uptime,
    int LogicalProcessorCount,
    LocalCpuMetric Cpu,
    LocalLoadMetric Load,
    LocalMemoryMetric Memory,
    LocalFileSystemMetric RootFileSystem,
    int ProcessCount,
    int RunningProcessCount,
    int ZombieProcessCount,
    int TcpEstablishedConnectionCount,
    bool ListeningPortOwnershipIsPrivileged,
    IReadOnlyList<LocalProcessMetric> Processes,
    IReadOnlyList<LocalNetworkInterfaceMetric> NetworkInterfaces,
    IReadOnlyList<LocalDiskMetric> Disks)
{
    public static IEnumerable<LocalProcessMetric> TopCpu(IEnumerable<LocalProcessMetric> processes) =>
        TopCpu(processes, row => (row.CpuPercent, row.ResidentMemoryBytes, row.ProcessId));

    // Keep only the ten best rows. PID breaks ties deterministically across samples.
    public static T[] TopCpu<T>(IEnumerable<T> processes, Func<T, (double? Cpu, long Resident, int Pid)> values)
    {
        var best = new PriorityQueue<T, (double Cpu, long Resident, int ReversePid)>(10);
        foreach (var row in processes)
        {
            var (cpu, resident, pid) = values(row);
            var rank = (cpu ?? -1, resident, -pid);
            if (best.Count < 10) best.Enqueue(row, rank);
            else best.EnqueueDequeue(row, rank);
        }
        var result = new T[best.Count];
        for (var i = result.Length - 1; i >= 0; i--) result[i] = best.Dequeue();
        return result;
    }
}

public sealed record LocalCpuMetric(
    double? UsagePercent,
    double? UserPercent,
    double? SystemPercent,
    double? IoWaitPercent,
    double? StealPercent);

public sealed record LocalLoadMetric(
    double OneMinute,
    double FiveMinutes,
    double FifteenMinutes);

public sealed record LocalMemoryMetric(
    long TotalBytes,
    long UsedBytes,
    long AvailableBytes,
    long CacheBytes,
    long SwapTotalBytes,
    long SwapUsedBytes);

public sealed record LocalFileSystemMetric(
    long TotalBytes,
    long UsedBytes,
    long AvailableBytes);

public sealed record LocalProcessMetric(
    int ProcessId,
    int ParentProcessId,
    string Name,
    string User,
    string State,
    double? CpuPercent,
    long ResidentMemoryBytes,
    int ThreadCount,
    double? ReadBytesPerSecond,
    double? WriteBytesPerSecond,
    bool ListeningPortsAccessible,
    IReadOnlyList<LocalProcessListeningPortMetric> ListeningPorts,
    string CommandLine,
    long ProcessStartTimeTicks);

public sealed record LocalProcessListeningPortMetric(
    string Protocol,
    string Address,
    int Port,
    string InterfaceName);

public sealed record LocalNetworkInterfaceMetric(
    string Name,
    bool IsLoopback,
    double? ReceiveBytesPerSecond,
    double? TransmitBytesPerSecond,
    double? ReceivePacketsPerSecond,
    double? TransmitPacketsPerSecond,
    long ReceiveErrors,
    long TransmitErrors,
    long ReceiveDrops,
    long TransmitDrops);

public sealed record LocalDiskMetric(
    string Name,
    double? ReadBytesPerSecond,
    double? WriteBytesPerSecond,
    double? ReadsPerSecond,
    double? WritesPerSecond,
    double? BusyPercent);
