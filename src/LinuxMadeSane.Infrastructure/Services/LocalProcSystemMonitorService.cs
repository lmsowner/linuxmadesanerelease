// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.Monitoring;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class LocalProcSystemMonitorService : ILocalSystemMonitorService
{
    private const int ScClockTicks = 2;
    private const int PrivilegedSocketOwnershipFailureTolerance = 1;
    private static readonly long ClockTicksPerSecond = ResolveClockTicksPerSecond();
    private static readonly string HostName = Dns.GetHostName();
    private static readonly string OperatingSystemName = ReadOperatingSystemName();
    private static readonly string KernelVersion =
        ReadTrimmedText("/proc/sys/kernel/osrelease") ?? RuntimeInformation.OSDescription;
    private readonly ILinuxCommandRunner? commandRunner;
    private readonly LocalMonitorSampleCache samples;
    // Manual and scheduled summaries share rate counters, never a partial result. Retain only counters from the last reading for each mode.
    private readonly Dictionary<LocalSystemMonitorCaptureOptions, RateBaseline> baselines = [];
    private PrivilegedSocketOwnership? lastSuccessfulPrivilegedSocketOwnership;
    private int consecutivePrivilegedSocketOwnershipFailures;

    public LocalProcSystemMonitorService(ILinuxCommandRunner? commandRunner = null)
    {
        this.commandRunner = commandRunner;
        samples = new(TimeProvider.System, CaptureFreshAsync);
    }

    public Task<LocalSystemMonitorSnapshot> CaptureAsync(CancellationToken cancellationToken = default) =>
        CaptureAsync(LocalSystemMonitorCaptureOptions.Overview, cancellationToken);

    public Task<LocalSystemMonitorSnapshot> CaptureAsync(
        LocalSystemMonitorCaptureOptions options,
        CancellationToken cancellationToken = default) =>
        samples.CaptureAsync(options, cancellationToken);

    private async Task<LocalSystemMonitorSnapshot> CaptureFreshAsync(
        LocalSystemMonitorCaptureOptions options, CancellationToken cancellationToken)
    {
        var rateMode = options.TopCpuOnly ? options with { TopCpuOnly = false } : options;
        if (!baselines.TryGetValue(rateMode, out var baseline) ||
            DateTimeOffset.UtcNow - baseline.CapturedAtUtc > TimeSpan.FromMinutes(5))
        {
            // The cold baseline retains counters only. No user names or command lines are consumed.
            var first = await ReadSampleAsync(options with
            {
                IncludeListeningPorts = false, IncludeSocketSummary = false, TopCpuOnly = true
            }, cancellationToken);
            baseline = RateBaseline.From(first);
            await Task.Delay(LocalMonitorSampleCache.MinimumSampleSpacing, cancellationToken);
        }

        var current = await ReadSampleAsync(options, cancellationToken);
        var snapshot = BuildSnapshot(current, baseline, options.TopCpuOnly);
        baselines[rateMode] = RateBaseline.From(current);
        return snapshot;
    }

    private async Task<RawSample> ReadSampleAsync(LocalSystemMonitorCaptureOptions options, CancellationToken token)
    {
        var ownership = options.IncludeListeningPorts ? await ReadPrivilegedSocketOwnershipAsync(token) : PrivilegedSocketOwnership.Unavailable;
        var io = options.IncludeProcessIo ? await ReadPrivilegedProcessIoAsync(token) : new Dictionary<int, ProcessIoCounters>();
        return await Task.Run(() => CaptureRawSample(options, ownership, io), token);
    }

    private sealed record ProcessRateCounters(long CpuTicks, long? ReadBytes, long? WriteBytes);
    private sealed record RateBaseline(DateTimeOffset CapturedAtUtc, CpuCounters Cpu,
        Dictionary<(int Pid, long Start), ProcessRateCounters> Processes,
        Dictionary<string, NetworkCounters> Interfaces, Dictionary<string, DiskCounters> Disks)
    {
        public static RateBaseline From(RawSample sample) => new(sample.CapturedAtUtc, sample.Cpu,
            sample.Processes.ToDictionary(p => (p.ProcessId, p.StartTimeTicks), p => new ProcessRateCounters(p.CpuTicks, p.ReadBytes, p.WriteBytes)),
            sample.NetworkInterfaces.ToDictionary(n => n.Name, StringComparer.Ordinal), sample.Disks.ToDictionary(d => d.Name, StringComparer.Ordinal));
    }

    private static RawSample CaptureRawSample(
        LocalSystemMonitorCaptureOptions options,
        PrivilegedSocketOwnership privilegedSocketOwnership,
        IReadOnlyDictionary<int, ProcessIoCounters> privilegedProcessIo)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Live system analysis requires the Linux /proc filesystem.");
        }

        var capturedAtUtc = DateTimeOffset.UtcNow;
        var users = options.TopCpuOnly ? null : ReadUserNames();
        var socketSnapshot = options.IncludeSocketSummary || options.IncludeListeningPorts
            ? ReadSocketSnapshot()
            : SocketSnapshot.Empty;
        return new RawSample(
            capturedAtUtc,
            ReadCpuCounters(),
            ReadLoad(),
            ReadMemoryCounters(),
            ReadRootFileSystem(),
            ReadUptime(),
            ReadProcesses(
                users,
                socketSnapshot.ListeningSockets,
                privilegedSocketOwnership,
                privilegedProcessIo,
                options.IncludeProcessIo,
                options.IncludeListeningPorts),
            options.IncludeNetworkInterfaces ? ReadNetworkInterfaces() : [],
            ReadDisks(),
            socketSnapshot.TcpEstablishedConnectionCount,
            privilegedSocketOwnership.IsAvailable);
    }

    private static LocalSystemMonitorSnapshot BuildSnapshot(RawSample current, RateBaseline previous, bool summary)
    {
        var elapsedSeconds = Math.Max(0.001, (current.CapturedAtUtc - previous.CapturedAtUtc).TotalSeconds);
        var cpu = BuildCpuMetric(current.Cpu, previous.Cpu);
        ProcessRateCounters? Prior(RawProcess row) =>
            previous.Processes.GetValueOrDefault((row.ProcessId, row.StartTimeTicks));
        // Rank raw counters before constructing display models or resolving identities.
        IEnumerable<RawProcess> selected = summary
            ? LocalSystemMonitorSnapshot.TopCpu(current.Processes, row =>
                (ProcessCpu(row, Prior(row), elapsedSeconds), row.ResidentMemoryBytes, row.ProcessId))
            : current.Processes.OrderBy(row => row.ProcessId);
        var processes = selected.Select(row => BuildProcessMetric(row, Prior(row), elapsedSeconds));
        var network = current.NetworkInterfaces
            .Select(item => BuildNetworkMetric(item, previous.Interfaces.GetValueOrDefault(item.Name), elapsedSeconds))
            .OrderBy(item => item.IsLoopback)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
        var disks = current.Disks
            .Select(item => BuildDiskMetric(item, previous.Disks.GetValueOrDefault(item.Name), elapsedSeconds))
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();

        return new LocalSystemMonitorSnapshot(
            HostName,
            OperatingSystemName,
            KernelVersion,
            current.CapturedAtUtc,
            elapsedSeconds,
            current.Uptime,
            Environment.ProcessorCount,
            cpu,
            current.Load,
            current.Memory,
            current.RootFileSystem,
            current.Processes.Count,
            current.Processes.Count(process => process.State == 'R'),
            current.Processes.Count(process => process.State == 'Z'),
            current.TcpEstablishedConnectionCount,
            current.ListeningPortOwnershipIsPrivileged,
            summary ? processes.Select(LoadIdentity(ReadUserNames())).ToArray() : processes.ToArray(),
            network,
            disks);
    }

    private static Func<LocalProcessMetric, LocalProcessMetric> LoadIdentity(IReadOnlyDictionary<int, string> users) =>
        row => ReadIdentity(row, "/proc/" + row.ProcessId.ToString(CultureInfo.InvariantCulture), users);

    internal static LocalProcessMetric ReadIdentity(LocalProcessMetric row, string directory, IReadOnlyDictionary<int, string> users)
    {
        try
        {
            var uid = ReadProcessUserId(directory);
            var command = ReadProcessCommandLine(directory, row.Name);
            // A process could exit and its PID be reused between ranking and display.
            if (TryReadProcessStat(directory, out var stat) && stat.Start == row.ProcessStartTimeTicks)
                return row with
                {
                    User = users.TryGetValue(uid, out var name) ? name : uid.ToString(CultureInfo.InvariantCulture),
                    CommandLine = command
                };
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return row;
    }

    internal static LocalCpuMetric BuildCpuMetric(CpuCounters current, CpuCounters? previous)
    {
        if (previous is null)
        {
            return new LocalCpuMetric(null, null, null, null, null);
        }

        var total = current.Total - previous.Value.Total;
        if (total <= 0)
        {
            return new LocalCpuMetric(null, null, null, null, null);
        }

        var idle = NonNegativeDelta(current.Idle, previous.Value.Idle);
        var ioWait = NonNegativeDelta(current.IoWait, previous.Value.IoWait);
        var user = NonNegativeDelta(current.User + current.Nice, previous.Value.User + previous.Value.Nice);
        var system = NonNegativeDelta(
            current.System + current.Irq + current.SoftIrq,
            previous.Value.System + previous.Value.Irq + previous.Value.SoftIrq);
        var steal = NonNegativeDelta(current.Steal, previous.Value.Steal);

        return new LocalCpuMetric(
            Percent(Math.Max(0, total - idle - ioWait), total),
            Percent(user, total),
            Percent(system, total),
            Percent(ioWait, total),
            Percent(steal, total));
    }

    private static double? ProcessCpu(RawProcess current, ProcessRateCounters? previous, double elapsedSeconds)
    {
        if (previous is null || current.CpuTicks < previous.CpuTicks || ClockTicksPerSecond <= 0) return null;
        return (current.CpuTicks - previous.CpuTicks) / (double)ClockTicksPerSecond / elapsedSeconds * 100d;
    }

    private static LocalProcessMetric BuildProcessMetric(
        RawProcess current,
        ProcessRateCounters? previous,
        double elapsedSeconds)
    {
        return new LocalProcessMetric(
            current.ProcessId,
            current.ParentProcessId,
            current.Name,
            current.User,
            MapProcessState(current.State),
            ProcessCpu(current, previous, elapsedSeconds),
            current.ResidentMemoryBytes,
            current.ThreadCount,
            Rate(current.ReadBytes, previous?.ReadBytes, elapsedSeconds),
            Rate(current.WriteBytes, previous?.WriteBytes, elapsedSeconds),
            current.ListeningPortsAccessible,
            current.ListeningPorts,
            current.CommandLine,
            current.StartTimeTicks);
    }

    private static LocalNetworkInterfaceMetric BuildNetworkMetric(
        NetworkCounters current,
        NetworkCounters? previous,
        double? elapsedSeconds) =>
        new(
            current.Name,
            current.Name.Equals("lo", StringComparison.Ordinal),
            Rate(current.ReceiveBytes, previous?.ReceiveBytes, elapsedSeconds),
            Rate(current.TransmitBytes, previous?.TransmitBytes, elapsedSeconds),
            Rate(current.ReceivePackets, previous?.ReceivePackets, elapsedSeconds),
            Rate(current.TransmitPackets, previous?.TransmitPackets, elapsedSeconds),
            current.ReceiveErrors,
            current.TransmitErrors,
            current.ReceiveDrops,
            current.TransmitDrops);

    private static LocalDiskMetric BuildDiskMetric(
        DiskCounters current,
        DiskCounters? previous,
        double? elapsedSeconds)
    {
        double? busyPercent = previous is null || !elapsedSeconds.HasValue
            ? null
            : Math.Clamp(
                NonNegativeDelta(current.IoMilliseconds, previous.IoMilliseconds) /
                (elapsedSeconds.Value * 1000d) * 100d,
                0d,
                100d);

        return new LocalDiskMetric(
            current.Name,
            SectorRate(current.ReadSectors, previous?.ReadSectors, elapsedSeconds),
            SectorRate(current.WrittenSectors, previous?.WrittenSectors, elapsedSeconds),
            Rate(current.Reads, previous?.Reads, elapsedSeconds),
            Rate(current.Writes, previous?.Writes, elapsedSeconds),
            busyPercent);
    }

    internal static CpuCounters ParseCpuCounters(string line)
    {
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 9 || !fields[0].Equals("cpu", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The aggregate /proc/stat CPU row is invalid.");
        }

        return new CpuCounters(
            ParseLong(fields[1]),
            ParseLong(fields[2]),
            ParseLong(fields[3]),
            ParseLong(fields[4]),
            ParseLong(fields[5]),
            ParseLong(fields[6]),
            ParseLong(fields[7]),
            ParseLong(fields[8]));
    }

    internal static NetworkCounters? ParseNetworkCounters(string line)
    {
        var separator = line.IndexOf(':');
        if (separator <= 0)
        {
            return null;
        }

        var name = line[..separator].Trim();
        var fields = line[(separator + 1)..]
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (string.IsNullOrWhiteSpace(name) || fields.Length < 16)
        {
            return null;
        }

        return new NetworkCounters(
            name,
            ParseLong(fields[0]),
            ParseLong(fields[1]),
            ParseLong(fields[2]),
            ParseLong(fields[3]),
            ParseLong(fields[8]),
            ParseLong(fields[9]),
            ParseLong(fields[10]),
            ParseLong(fields[11]));
    }

    internal static DiskCounters? ParseDiskCounters(string line)
    {
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 14)
        {
            return null;
        }

        var name = fields[2];
        if (!Directory.Exists($"/sys/block/{name}") ||
            name.StartsWith("loop", StringComparison.Ordinal) ||
            name.StartsWith("ram", StringComparison.Ordinal))
        {
            return null;
        }

        return new DiskCounters(
            name,
            ParseLong(fields[3]),
            ParseLong(fields[5]),
            ParseLong(fields[7]),
            ParseLong(fields[9]),
            ParseLong(fields[12]));
    }

    private static CpuCounters ReadCpuCounters()
    {
        using var reader = File.OpenText("/proc/stat");
        return ParseCpuCounters(reader.ReadLine() ?? string.Empty);
    }

    private static LocalLoadMetric ReadLoad()
    {
        var fields = (ReadTrimmedText("/proc/loadavg") ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return new LocalLoadMetric(
            ParseDouble(fields.ElementAtOrDefault(0)),
            ParseDouble(fields.ElementAtOrDefault(1)),
            ParseDouble(fields.ElementAtOrDefault(2)));
    }

    private static LocalMemoryMetric ReadMemoryCounters()
    {
        var values = File.ReadLines("/proc/meminfo")
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(
                parts => parts[0],
                parts => ParseLong(parts[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()) * 1024,
                StringComparer.Ordinal);
        var total = values.GetValueOrDefault("MemTotal");
        var available = values.GetValueOrDefault("MemAvailable");
        var cache = values.GetValueOrDefault("Cached") + values.GetValueOrDefault("SReclaimable");
        var swapTotal = values.GetValueOrDefault("SwapTotal");
        var swapFree = values.GetValueOrDefault("SwapFree");
        return new LocalMemoryMetric(
            total,
            Math.Max(0, total - available),
            available,
            cache,
            swapTotal,
            Math.Max(0, swapTotal - swapFree));
    }

    private static LocalFileSystemMetric ReadRootFileSystem()
    {
        try
        {
            var root = new DriveInfo("/");
            return new LocalFileSystemMetric(
                root.TotalSize,
                Math.Max(0, root.TotalSize - root.AvailableFreeSpace),
                root.AvailableFreeSpace);
        }
        catch
        {
            return new LocalFileSystemMetric(0, 0, 0);
        }
    }

    private static TimeSpan ReadUptime()
    {
        var value = (ReadTrimmedText("/proc/uptime") ?? "0")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return TimeSpan.FromSeconds(Math.Max(0, ParseDouble(value)));
    }

    private static IReadOnlyList<RawProcess> ReadProcesses(
        IReadOnlyDictionary<int, string>? users,
        IReadOnlyDictionary<long, LocalProcessListeningPortMetric> listeningSockets,
        PrivilegedSocketOwnership privilegedSocketOwnership,
        IReadOnlyDictionary<int, ProcessIoCounters> privilegedProcessIo,
        bool includeProcessIo,
        bool includeListeningPorts)
    {
        var processes = new List<RawProcess>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
            {
                continue;
            }

            try
            {
                if (!TryReadProcessStat(directory, out var stat)) continue;
                var name = stat.Name;
                var userId = users is null ? -1 : ReadProcessUserId(directory);
                var io = includeProcessIo
                    ? privilegedProcessIo.TryGetValue(processId, out var privilegedIo)
                        ? (privilegedIo.ReadBytes, privilegedIo.WriteBytes)
                        : ReadProcessIo(directory)
                    : ((long? ReadBytes, long? WriteBytes))(null, null);
                var commandLine = users is null ? name : ReadProcessCommandLine(directory, name);
                var processPorts = !includeListeningPorts
                    ? new ProcessPortReadResult(true, [])
                    : privilegedSocketOwnership.IsAvailable
                        ? ReadPrivilegedProcessListeningPorts(
                            processId,
                            listeningSockets,
                            privilegedSocketOwnership)
                        : ReadProcessListeningPorts(directory, listeningSockets);
                processes.Add(new RawProcess(
                    processId,
                    stat.Parent,
                    name,
                    users is null ? string.Empty : users.TryGetValue(userId, out var user) ? user : userId.ToString(CultureInfo.InvariantCulture),
                    stat.State, stat.CpuTicks, stat.Start, stat.Resident, stat.Threads,
                    io.ReadBytes,
                    io.WriteBytes,
                    processPorts.IsAccessible,
                    processPorts.Ports,
                    commandLine));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return processes;
    }

    private static IReadOnlyDictionary<int, string> ReadUserNames()
    {
        try
        {
            return File.ReadLines("/etc/passwd")
                .Select(line => line.Split(':'))
                .Where(parts => parts.Length > 2 && int.TryParse(parts[2], out _))
                .GroupBy(parts => int.Parse(parts[2], CultureInfo.InvariantCulture))
                .ToDictionary(group => group.Key, group => group.First()[0]);
        }
        catch
        {
            return new Dictionary<int, string>();
        }
    }

    internal readonly record struct ProcessStat(string Name, int Parent, char State, long CpuTicks,
        long Start, long Resident, int Threads);

    // procfs files report zero length. Avoid a StreamReader and dozens of field strings per PID.
    internal static bool TryReadProcessStat(string directory, out ProcessStat stat)
    {
        using var file = new FileStream(Path.Combine(directory, "stat"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
        Span<byte> buffer = stackalloc byte[4096];
        var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var text = buffer[..length];
        var open = text.IndexOf((byte)'(');
        var close = text.LastIndexOf((byte)')');
        stat = default;
        if (open < 0 || close <= open || close + 2 >= length) return false;

        var fields = text[(close + 2)..];
        Span<long> counters = stackalloc long[22];
        var state = (char)fields[0];
        for (var i = 0; i < 22; i++)
        {
            var end = fields.IndexOf((byte)' ');
            if (end <= 0) return false;
            if (i is 1 or 11 or 12 or 17 or 19 or 21 &&
                !long.TryParse(fields[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out counters[i]))
                return false;
            fields = fields[(end + 1)..];
        }
        stat = new(Encoding.UTF8.GetString(text[(open + 1)..close]), (int)counters[1], state,
            counters[11] + counters[12], counters[19], Math.Max(0, counters[21]) * Environment.SystemPageSize,
            (int)Math.Max(0, counters[17]));
        return true;
    }

    internal static int ReadProcessUserId(string directory)
    {
        using var file = new FileStream(Path.Combine(directory, "status"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
        Span<byte> buffer = stackalloc byte[1024];
        var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var offset = buffer[..length].IndexOf("\nUid:"u8);
        if (offset < 0) return -1;
        var field = buffer[(offset + 5)..length];
        while (!field.IsEmpty && field[0] is (byte)' ' or (byte)'\t') field = field[1..];
        var end = field.IndexOfAny((byte)' ', (byte)'\t', (byte)'\n');
        return end > 0 && int.TryParse(field[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            ? uid : -1;
    }

    private static (long? ReadBytes, long? WriteBytes) ReadProcessIo(string directory)
    {
        try
        {
            long? readBytes = null;
            long? writeBytes = null;
            foreach (var line in File.ReadLines(Path.Combine(directory, "io")))
            {
                if (line.StartsWith("read_bytes:", StringComparison.Ordinal))
                {
                    readBytes = ParseLong(line["read_bytes:".Length..]);
                }
                else if (line.StartsWith("write_bytes:", StringComparison.Ordinal))
                {
                    writeBytes = ParseLong(line["write_bytes:".Length..]);
                }
            }

            return (readBytes, writeBytes);
        }
        catch (IOException)
        {
            return (null, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    internal static string ReadProcessCommandLine(string directory, string fallback)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(directory, "cmdline"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            Span<byte> bytes = stackalloc byte[512];
            Span<char> decoded = stackalloc char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            Span<char> preview = stackalloc char[320];
            var decoder = Encoding.UTF8.GetDecoder();
            var length = 0;
            int read;
            do
            {
                read = stream.Read(bytes);
                var count = decoder.GetChars(bytes[..read], decoded, flush: read == 0);
                var text = decoded[..count];
                text.Replace('\0', ' ');
                if (length == 0) text = text.TrimStart();

                var take = Math.Min(preview.Length - length, text.Length);
                text[..take].CopyTo(preview[length..]);
                length += take;
                if (!text[take..].IsWhiteSpace())
                    return string.Concat(preview[..^3], "...");
            }
            while (read != 0);

            return length == 0 ? fallback : preview[..length].TrimEnd().ToString();
        }
        catch (IOException) { return fallback; }
        catch (UnauthorizedAccessException) { return fallback; }
    }

    private static IReadOnlyList<NetworkCounters> ReadNetworkInterfaces() =>
        File.ReadLines("/proc/net/dev")
            .Select(ParseNetworkCounters)
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();

    private static IReadOnlyList<DiskCounters> ReadDisks() =>
        File.ReadLines("/proc/diskstats")
            .Select(ParseDiskCounters)
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();

    // Processes and descriptors can disappear between listing the directory and reading a link.
    // Report coverage per process so a single inaccessible descriptor cannot discard the host sample.
    internal const string SocketOwnershipScript = """
        import os
        for pid in os.listdir("/proc"):
            if not pid.isdecimal():
                continue
            directory = "/proc/" + pid + "/fd"
            try:
                for fd in os.listdir(directory):
                    path = directory + "/" + fd
                    try:
                        target = os.readlink(path)
                    except (FileNotFoundError, ProcessLookupError):
                        continue
                    except OSError:
                        print("unavailable", pid, sep="\t")
                        continue
                    if target.startswith("socket:["):
                        print(path, target, sep="\t")
            except (FileNotFoundError, ProcessLookupError):
                continue
            except OSError:
                print("unavailable", pid, sep="\t")
        """;

    private async Task<PrivilegedSocketOwnership> ReadPrivilegedSocketOwnershipAsync(
        CancellationToken cancellationToken)
    {
        if (commandRunner is null)
        {
            return PrivilegedSocketOwnership.Unavailable;
        }

        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "/usr/bin/python3", ["-I", "-c", SocketOwnershipScript],
                RequiresSudo: true,
                Timeout: TimeSpan.FromSeconds(10),
                Description: "Read privileged process socket ownership"),
            dryRun: false,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            var ownership = new PrivilegedSocketOwnership(
                true,
                ParsePrivilegedSocketOwnership(result.StandardOutput, out var unavailable), unavailable);
            lastSuccessfulPrivilegedSocketOwnership = ownership;
            consecutivePrivilegedSocketOwnershipFailures = 0;
            return ownership;
        }

        consecutivePrivilegedSocketOwnershipFailures++;
        return lastSuccessfulPrivilegedSocketOwnership is not null &&
               consecutivePrivilegedSocketOwnershipFailures <= PrivilegedSocketOwnershipFailureTolerance
            ? lastSuccessfulPrivilegedSocketOwnership
            : PrivilegedSocketOwnership.Unavailable;
    }

    private async Task<IReadOnlyDictionary<int, ProcessIoCounters>> ReadPrivilegedProcessIoAsync(
        CancellationToken cancellationToken)
    {
        if (commandRunner is null)
        {
            return new Dictionary<int, ProcessIoCounters>();
        }

        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "find",
                [
                    "/proc", "-ignore_readdir_race", "-regextype", "posix-extended",
                    "-maxdepth", "2", "-regex", "/proc/[0-9]+/io", "-type", "f",
                    "-exec", "awk",
                    "FNR==1 { if (NR>1 && pid != \"\") print pid \"\\t\" read_bytes \"\\t\" write_bytes; pid=FILENAME; sub(\"^/proc/\", \"\", pid); sub(\"/io$\", \"\", pid); read_bytes=\"\"; write_bytes=\"\" } /^(read_bytes|write_bytes):/ { if ($1 == \"read_bytes:\") read_bytes=$2; else write_bytes=$2 } END { if (pid != \"\") print pid \"\\t\" read_bytes \"\\t\" write_bytes }",
                    "{}", "+"
                ],
                RequiresSudo: true,
                Timeout: TimeSpan.FromSeconds(10),
                Description: "Read privileged process disk I/O counters"),
            dryRun: false,
            cancellationToken);

        return result.ExitCode == 0
            ? ParsePrivilegedProcessIo(result.StandardOutput)
            : new Dictionary<int, ProcessIoCounters>();
    }

    internal static IReadOnlyDictionary<int, ProcessIoCounters> ParsePrivilegedProcessIo(string output)
    {
        var result = new Dictionary<int, ProcessIoCounters>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('\t', StringSplitOptions.TrimEntries);
            if (fields.Length == 3 &&
                int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) &&
                long.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var read) &&
                long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var write) &&
                pid > 0 && read >= 0 && write >= 0)
            {
                result[pid] = new ProcessIoCounters(read, write);
            }
        }

        return result;
    }

    internal static IReadOnlyDictionary<int, IReadOnlySet<long>> ParsePrivilegedSocketOwnership(string output, out HashSet<int> unavailable)
    {
        unavailable = [];
        var result = new Dictionary<int, HashSet<long>>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('\t', 2, StringSplitOptions.TrimEntries);
            if (fields.Length == 2 && fields[0] == "unavailable" && int.TryParse(fields[1], out var pid))
            {
                unavailable.Add(pid);
                continue;
            }
            if (fields.Length != 2 ||
                !TryParseProcessDescriptorPath(fields[0], out var processId) ||
                !TryParseSocketInode(fields[1], out var inode))
            {
                continue;
            }

            if (!result.TryGetValue(processId, out var processInodes))
            {
                processInodes = [];
                result.Add(processId, processInodes);
            }

            processInodes.Add(inode);
        }

        return result.ToDictionary(
            item => item.Key,
            item => (IReadOnlySet<long>)item.Value);
    }

    private static bool TryParseProcessDescriptorPath(string path, out int processId)
    {
        processId = 0;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 4 &&
               segments[0].Equals("proc", StringComparison.Ordinal) &&
               segments[2].Equals("fd", StringComparison.Ordinal) &&
               int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out processId) &&
               processId > 0 &&
               int.TryParse(segments[3], NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static SocketSnapshot ReadSocketSnapshot()
    {
        var interfaceNamesByAddress = ReadInterfaceNamesByAddress();
        var listeningSockets = new Dictionary<long, LocalProcessListeningPortMetric>();
        var establishedTcpConnections = 0;

        ReadSocketTable(
            "/proc/net/tcp",
            "TCP4",
            isIpv6: false,
            isTcp: true,
            interfaceNamesByAddress,
            listeningSockets,
            ref establishedTcpConnections);
        ReadSocketTable(
            "/proc/net/tcp6",
            "TCP6",
            isIpv6: true,
            isTcp: true,
            interfaceNamesByAddress,
            listeningSockets,
            ref establishedTcpConnections);
        ReadSocketTable(
            "/proc/net/udp",
            "UDP4",
            isIpv6: false,
            isTcp: false,
            interfaceNamesByAddress,
            listeningSockets,
            ref establishedTcpConnections);
        ReadSocketTable(
            "/proc/net/udp6",
            "UDP6",
            isIpv6: true,
            isTcp: false,
            interfaceNamesByAddress,
            listeningSockets,
            ref establishedTcpConnections);

        return new SocketSnapshot(listeningSockets, establishedTcpConnections);
    }

    private static void ReadSocketTable(
        string path,
        string protocol,
        bool isIpv6,
        bool isTcp,
        IReadOnlyDictionary<string, string> interfaceNamesByAddress,
        IDictionary<long, LocalProcessListeningPortMetric> listeningSockets,
        ref int establishedTcpConnections)
    {
        try
        {
            foreach (var line in File.ReadLines(path).Skip(1))
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (isTcp && fields.Length > 3 && fields[3].Equals("01", StringComparison.Ordinal))
                {
                    establishedTcpConnections++;
                }

                var socket = ParseListeningSocket(fields, protocol, isIpv6, isTcp);
                if (socket is null)
                {
                    continue;
                }

                listeningSockets.TryAdd(
                    socket.Inode,
                    new LocalProcessListeningPortMetric(
                        socket.Protocol,
                        socket.Address.ToString(),
                        socket.Port,
                        ResolveInterfaceName(socket.Address, interfaceNamesByAddress)));
            }
        }
        catch
        {
        }
    }

    internal static ListeningSocket? ParseListeningSocket(
        string line,
        string protocol,
        bool isIpv6,
        bool isTcp) =>
        ParseListeningSocket(
            line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
            protocol,
            isIpv6,
            isTcp);

    private static ListeningSocket? ParseListeningSocket(
        IReadOnlyList<string> fields,
        string protocol,
        bool isIpv6,
        bool isTcp)
    {
        if (fields.Count <= 9 ||
            (isTcp && !fields[3].Equals("0A", StringComparison.Ordinal)) ||
            (!isTcp && !fields[3].Equals("07", StringComparison.Ordinal)))
        {
            return null;
        }

        var localAddress = fields[1].Split(':', 2);
        if (localAddress.Length != 2 ||
            !int.TryParse(localAddress[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port) ||
            port is <= 0 or > 65535 ||
            !long.TryParse(fields[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var inode) ||
            inode <= 0)
        {
            return null;
        }

        var address = ParseProcNetworkAddress(localAddress[0], isIpv6);
        return address is null ? null : new ListeningSocket(inode, protocol, address, port);
    }

    private static IPAddress? ParseProcNetworkAddress(string value, bool isIpv6)
    {
        var expectedLength = isIpv6 ? 32 : 8;
        if (value.Length != expectedLength)
        {
            return null;
        }

        try
        {
            var source = Convert.FromHexString(value);
            if (!isIpv6)
            {
                Array.Reverse(source);
                return new IPAddress(source);
            }

            var address = new byte[16];
            for (var word = 0; word < 4; word++)
            {
                for (var index = 0; index < 4; index++)
                {
                    address[(word * 4) + index] = source[(word * 4) + (3 - index)];
                }
            }

            return new IPAddress(address);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, string> ReadInterfaceNamesByAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(networkInterface => networkInterface
                    .GetIPProperties()
                    .UnicastAddresses
                    .Select(address => new
                    {
                        Address = AddressKey(address.Address),
                        networkInterface.Name
                    }))
                .GroupBy(item => item.Address, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => string.Join(", ", group
                        .Select(item => item.Name)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(name => name, StringComparer.Ordinal)),
                    StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    internal static string ResolveInterfaceName(
        IPAddress address,
        IReadOnlyDictionary<string, string> interfaceNamesByAddress)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return "all interfaces";
        }

        if (IPAddress.IsLoopback(address))
        {
            return "lo";
        }

        return interfaceNamesByAddress.GetValueOrDefault(AddressKey(address), "specific address");
    }

    private static string AddressKey(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return Convert.ToHexString(normalized.GetAddressBytes());
    }

    private static ProcessPortReadResult ReadPrivilegedProcessListeningPorts(
        int processId,
        IReadOnlyDictionary<long, LocalProcessListeningPortMetric> listeningSockets,
        PrivilegedSocketOwnership ownership)
    {
        var accessible = !ownership.UnavailableProcessIds.Contains(processId);
        if (!ownership.SocketInodesByProcessId.TryGetValue(processId, out var socketInodes))
        {
            return new ProcessPortReadResult(accessible, []);
        }

        var ports = socketInodes
            .Where(listeningSockets.ContainsKey)
            .Select(inode => listeningSockets[inode])
            .Distinct()
            .OrderBy(port => port.Port)
            .ThenBy(port => port.Protocol, StringComparer.Ordinal)
            .ThenBy(port => port.Address, StringComparer.Ordinal)
            .ToArray();
        return new ProcessPortReadResult(accessible, ports);
    }

    private static ProcessPortReadResult ReadProcessListeningPorts(
        string processDirectory,
        IReadOnlyDictionary<long, LocalProcessListeningPortMetric> listeningSockets)
    {
        if (listeningSockets.Count == 0)
        {
            return new ProcessPortReadResult(true, []);
        }

        try
        {
            var socketInodes = new HashSet<long>();
            foreach (var descriptorPath in Directory.EnumerateFileSystemEntries(Path.Combine(processDirectory, "fd")))
            {
                string? target;
                try
                {
                    target = new FileInfo(descriptorPath).LinkTarget;
                }
                catch
                {
                    continue;
                }

                if (TryParseSocketInode(target, out var inode) && listeningSockets.ContainsKey(inode))
                {
                    socketInodes.Add(inode);
                }
            }

            var ports = socketInodes
                .Select(inode => listeningSockets[inode])
                .Distinct()
                .OrderBy(port => port.Port)
                .ThenBy(port => port.Protocol, StringComparer.Ordinal)
                .ThenBy(port => port.Address, StringComparer.Ordinal)
                .ToArray();
            return new ProcessPortReadResult(true, ports);
        }
        catch (IOException)
        {
            return new ProcessPortReadResult(false, []);
        }
        catch (UnauthorizedAccessException)
        {
            return new ProcessPortReadResult(false, []);
        }
    }

    internal static bool TryParseSocketInode(string? target, out long inode)
    {
        const string prefix = "socket:[";
        inode = 0;
        return target is not null &&
               target.StartsWith(prefix, StringComparison.Ordinal) &&
               target.EndsWith(']') &&
               long.TryParse(
                   target.AsSpan(prefix.Length, target.Length - prefix.Length - 1),
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out inode) &&
               inode > 0;
    }

    private static string ReadOperatingSystemName()
    {
        try
        {
            var line = File.ReadLines("/etc/os-release")
                .FirstOrDefault(item => item.StartsWith("PRETTY_NAME=", StringComparison.Ordinal));
            return line is null
                ? RuntimeInformation.OSDescription
                : line["PRETTY_NAME=".Length..].Trim().Trim('"');
        }
        catch
        {
            return RuntimeInformation.OSDescription;
        }
    }

    private static string? ReadTrimmedText(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string MapProcessState(char value) => value switch
    {
        'R' => "Running",
        'S' => "Sleeping",
        'D' => "Disk wait",
        'Z' => "Zombie",
        'T' or 't' => "Stopped",
        'I' => "Idle",
        'X' or 'x' => "Dead",
        _ => value.ToString()
    };

    private static double? SectorRate(long current, long? previous, double? elapsedSeconds)
    {
        var sectorsPerSecond = Rate(current, previous, elapsedSeconds);
        return sectorsPerSecond * 512d;
    }

    private static double? Rate(long? current, long? previous, double? elapsedSeconds)
    {
        if (!current.HasValue || !previous.HasValue || !elapsedSeconds.HasValue || elapsedSeconds <= 0)
        {
            return null;
        }

        var delta = current.Value - previous.Value;
        return delta < 0 ? null : delta / elapsedSeconds.Value;
    }

    private static long NonNegativeDelta(long current, long previous) =>
        Math.Max(0, current - previous);

    private static double Percent(long part, long total) =>
        total <= 0 ? 0 : Math.Clamp(part / (double)total * 100d, 0d, 100d);

    private static long ParseLong(string? value) =>
        long.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static double ParseDouble(string? value) =>
        double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static long ResolveClockTicksPerSecond()
    {
        try
        {
            var value = sysconf(ScClockTicks);
            return value > 0 ? value : 100;
        }
        catch
        {
            return 100;
        }
    }

    [DllImport("libc")]
    private static extern long sysconf(int name);

    internal readonly record struct CpuCounters(
        long User,
        long Nice,
        long System,
        long Idle,
        long IoWait,
        long Irq,
        long SoftIrq,
        long Steal)
    {
        public long Total => User + Nice + System + Idle + IoWait + Irq + SoftIrq + Steal;
    }

    internal sealed record NetworkCounters(
        string Name,
        long ReceiveBytes,
        long ReceivePackets,
        long ReceiveErrors,
        long ReceiveDrops,
        long TransmitBytes,
        long TransmitPackets,
        long TransmitErrors,
        long TransmitDrops);

    internal sealed record DiskCounters(
        string Name,
        long Reads,
        long ReadSectors,
        long Writes,
        long WrittenSectors,
        long IoMilliseconds);

    internal sealed record ListeningSocket(
        long Inode,
        string Protocol,
        IPAddress Address,
        int Port);

    private sealed record SocketSnapshot(
        IReadOnlyDictionary<long, LocalProcessListeningPortMetric> ListeningSockets,
        int TcpEstablishedConnectionCount)
    {
        public static SocketSnapshot Empty { get; } = new(
            new Dictionary<long, LocalProcessListeningPortMetric>(),
            0);
    }

    private sealed record PrivilegedSocketOwnership(
        bool IsAvailable,
        IReadOnlyDictionary<int, IReadOnlySet<long>> SocketInodesByProcessId,
        IReadOnlySet<int> UnavailableProcessIds)
    {
        public static PrivilegedSocketOwnership Unavailable { get; } = new(
            false,
            new Dictionary<int, IReadOnlySet<long>>(), new HashSet<int>());
    }

    internal readonly record struct ProcessIoCounters(long ReadBytes, long WriteBytes);

    private sealed record ProcessPortReadResult(
        bool IsAccessible,
        IReadOnlyList<LocalProcessListeningPortMetric> Ports);

    private sealed record RawProcess(
        int ProcessId,
        int ParentProcessId,
        string Name,
        string User,
        char State,
        long CpuTicks,
        long StartTimeTicks,
        long ResidentMemoryBytes,
        int ThreadCount,
        long? ReadBytes,
        long? WriteBytes,
        bool ListeningPortsAccessible,
        IReadOnlyList<LocalProcessListeningPortMetric> ListeningPorts,
        string CommandLine);

    private sealed record RawSample(
        DateTimeOffset CapturedAtUtc,
        CpuCounters Cpu,
        LocalLoadMetric Load,
        LocalMemoryMetric Memory,
        LocalFileSystemMetric RootFileSystem,
        TimeSpan Uptime,
        IReadOnlyList<RawProcess> Processes,
        IReadOnlyList<NetworkCounters> NetworkInterfaces,
        IReadOnlyList<DiskCounters> Disks,
        int TcpEstablishedConnectionCount,
        bool ListeningPortOwnershipIsPrivileged);
}
