// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services;

// Closing runs after reconnect retention ends. Keep only the GC epoch, never
// a circuit, a user or a scoped service. A natural gen2 collection clears demand.
internal sealed class CircuitRetirement : CircuitHandler
{
    private int epoch = -1;
    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Volatile.Write(ref epoch, GC.CollectionCount(GC.MaxGeneration));
        return Task.CompletedTask;
    }

    internal bool Pending(int collectionCount) => Volatile.Read(ref epoch) == collectionCount;
}

internal sealed class IdleHeapMaintenance(ILogger<IdleHeapMaintenance> logger, CircuitRetirement retirement) : BackgroundService
{
    internal const long MiB = 1024 * 1024;
    internal readonly record struct Sample(TimeSpan Cpu, long Allocated, long Committed, long Heap, long Fragmented)
    {
        internal static Sample Read()
        {
            var info = GC.GetGCMemoryInfo();
            return new(Environment.CpuUsage.TotalTime, GC.GetTotalAllocatedBytes(), info.TotalCommittedBytes,
                info.HeapSizeBytes, info.FragmentedBytes);
        }
    }

    internal sealed class Policy
    {
        private int quiet;
        private TimeSpan next;
        private long lastCommit;

        internal bool ShouldCompact(Sample previous, Sample current, TimeSpan elapsed, TimeSpan uptime,
            bool retired = false)
        {
            // Recently expired component trees may still occupy unfragmented gen2 pages.
            var expiredGrowth = retired && current.Committed >= Math.Max(80 * MiB, lastCommit + 16 * MiB);
            var fragmented = current.Committed >= Math.Max(80 * MiB, lastCommit + 24 * MiB) &&
                current.Fragmented >= 16 * MiB &&
                current.Committed - current.Heap + current.Fragmented >= 32 * MiB;
            var seconds = elapsed.TotalSeconds;
            if (seconds is < 10 or > 30 || uptime < next ||
                (current.Cpu - previous.Cpu).TotalSeconds > seconds * .06 ||
                current.Allocated - previous.Allocated > seconds * 3 * MiB ||
                current.Heap > 256 * MiB || !(fragmented || expiredGrowth))
            {
                quiet = 0;
                return false;
            }
            if (++quiet < 2) return false;
            quiet = 0;
            next = uptime + TimeSpan.FromMinutes(5);
            lastCommit = current.Committed;
            return true;
        }

        internal void Completed(long committed) => lastCommit = committed;
    }

    // Only ask the allocator to release unused pages after a qualifying GC.
    // libc implementations without malloc_trim keep their own release policy.
    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int Trim(nuint pad);

    internal static void ReleaseNativePages()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { Trim(0); }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (GCSettings.IsServerGC) return;
        var policy = new Policy();
        var clock = Stopwatch.StartNew();
        var time = clock.Elapsed;
        var previous = Sample.Read();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = clock.Elapsed;
            var sample = Sample.Read();
            if (GCSettings.LatencyMode == GCLatencyMode.Interactive &&
                policy.ShouldCompact(previous, sample, now - time, now, retirement.Pending(GC.CollectionCount(GC.MaxGeneration))))
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                ReleaseNativePages();
                var after = Sample.Read();
                policy.Completed(after.Committed);
                logger.LogInformation("Quiet heap compaction took {Elapsed} ms, committed bytes {Before} to {After}",
                    (long)(clock.Elapsed - now).TotalMilliseconds, sample.Committed, after.Committed);
                sample = after;
            }
            previous = sample;
            time = now;
        }
    }
}
