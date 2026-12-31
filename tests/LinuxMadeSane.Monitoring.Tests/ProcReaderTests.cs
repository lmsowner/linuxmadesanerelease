// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Core.Models.Monitoring;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class ProcReaderTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ce-proc-");
    public void Dispose() => root.Delete(true);

    [Fact]
    public void LinuxFieldsPreserveEmbeddedParenthesesUtf8AndLargeCounters()
    {
        var line = "777 (worker ) β) S 12 3 4 5 6 18446744073709551615 8 9 10 11 20000000001 42 14 15 16 17 13 19 43210000000 21 123 23 24\n";
        File.WriteAllText(Path.Combine(root.FullName, "stat"), line);
        Assert.True(LocalProcSystemMonitorService.TryReadProcessStat(root.FullName, out var stat));
        Assert.Equal("worker ) β", stat.Name);
        Assert.Equal(12, stat.Parent);
        Assert.Equal('S', stat.State);
        Assert.Equal(20000000043, stat.CpuTicks);
        Assert.Equal(43210000000, stat.Start);
        Assert.Equal(13, stat.Threads);
        Assert.Equal(123L * Environment.SystemPageSize, stat.Resident);
        File.WriteAllText(Path.Combine(root.FullName, "status"), "Name:\tworker\nUid:\t1024\t2048\t2048\t2048\n");
        Assert.Equal(1024, LocalProcSystemMonitorService.ReadProcessUserId(root.FullName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1 (exited) R 2 3")]
    [InlineData("1 (exited) S broken 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22")]
    public void PartialProcessReadsCannotInventCounters(string record)
    {
        File.WriteAllText(Path.Combine(root.FullName, "stat"), record);
        Assert.False(LocalProcSystemMonitorService.TryReadProcessStat(root.FullName, out _));
        File.WriteAllText(Path.Combine(root.FullName, "status"), "Name:\tUid: 0\nUid:\t123");
        Assert.Equal(-1, LocalProcSystemMonitorService.ReadProcessUserId(root.FullName));
    }

    [Fact]
    public void LiveLinuxProcfsHasExpectedProcessIdentity()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.True(LocalProcSystemMonitorService.TryReadProcessStat("/proc/self", out var stat));
        Assert.True(stat.Threads > 0);
        Assert.True(stat.Start > 0);
        Assert.True(LocalProcSystemMonitorService.ReadProcessUserId("/proc/self") >= 0);
    }

    private static LocalProcessMetric Row(int id) =>
        new(id, 1, "worker", "", "Running", 1, 100, 1, null, null, true, [], "worker", 99);

    [Fact]
    public void SummaryPreservesCpuMemoryAndPidOrdering()
    {
        var rows = Enumerable.Range(1, 40).Reverse().Select(Row).ToArray();
        rows[0] = rows[0] with { CpuPercent = 10 };
        rows[1] = rows[1] with { ResidentMemoryBytes = 200 };
        rows[^1] = rows[^1] with { CpuPercent = null };
        Assert.Equal(new[] {40,39,2,3,4,5,6,7,8,9}, LocalSystemMonitorSnapshot.TopCpu(rows).Select(p => p.ProcessId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(919)]
    [InlineData(10000)]
    public void BoundedSelectionMatchesFullSort(int count)
    {
        var random = new Random(71);
        var rows = Enumerable.Range(1, count).Select(id => Row(id) with
        {
            CpuPercent = id % 3 == 0 ? null : random.Next(4),
            ResidentMemoryBytes = random.Next(5)
        }).Reverse().ToArray();
        var expected = rows.OrderByDescending(p => p.CpuPercent ?? -1)
            .ThenByDescending(p => p.ResidentMemoryBytes).ThenBy(p => p.ProcessId).Take(10);
        Assert.Equal(expected, LocalSystemMonitorSnapshot.TopCpu(rows));
    }

    [Fact]
    public void DeferredIdentityRequiresTheSameProcessStartTime()
    {
        var row = Row(7);
        var users = new Dictionary<int, string> { [42] = "test" };
        File.WriteAllText(Path.Combine(root.FullName, "status"), "Name:\tworker\nUid:\t42\t42\t42\t42\n");
        File.WriteAllText(Path.Combine(root.FullName, "cmdline"), "worker\0demo\0");
        Assert.Same(row, LocalProcSystemMonitorService.ReadIdentity(row, root.FullName, users));
        File.WriteAllText(Path.Combine(root.FullName, "stat"),
            "7 (worker) S 1 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 99 21 22 23 24\n");
        var stale = row with { ProcessStartTimeTicks = 98 };
        Assert.Same(stale, LocalProcSystemMonitorService.ReadIdentity(stale, root.FullName, users));
        var current = LocalProcSystemMonitorService.ReadIdentity(row, root.FullName, users);
        Assert.Equal("test", current.User);
        Assert.Equal("worker demo", current.CommandLine);
    }
}
