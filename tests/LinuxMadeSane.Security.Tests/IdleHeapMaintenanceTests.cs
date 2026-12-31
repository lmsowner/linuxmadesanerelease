// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using static LinuxMadeSane.Web.Services.IdleHeapMaintenance;

namespace LinuxMadeSane.Tests.Security;

public class IdleHeapMaintenanceTests
{
    private static readonly Sample Waste = new(TimeSpan.Zero, 0, 110 * MiB, 90 * MiB, 27 * MiB);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    [Fact]
    public void RequiresTwoQuietSamplesAndGrowthAfterCooldown()
    {
        var policy = new Policy();
        bool Tick(int tick, Sample sample) => policy.ShouldCompact(Waste, sample, Interval, Interval * tick);
        Assert.False(Tick(1, Waste));
        Assert.False(Tick(2, Waste with { Cpu = TimeSpan.FromSeconds(1) }));
        Assert.False(Tick(3, Waste));
        Assert.False(Tick(4, Waste with { Allocated = 46 * MiB }));
        Assert.False(Tick(5, Waste));
        Assert.True(Tick(6, Waste));
        policy.Completed(90 * MiB);
        Assert.False(Tick(24, Waste with { Committed = 130 * MiB }));
        Assert.False(Tick(25, Waste with { Committed = 130 * MiB }));
        Assert.False(Tick(26, Waste));
        Assert.False(Tick(27, Waste));
        Assert.False(Tick(28, Waste with { Committed = 130 * MiB }));
        Assert.True(Tick(29, Waste with { Committed = 130 * MiB }));
    }

    [Fact]
    public void ExpiredSessionNeedsQuietGrowthAndRespectsCooldown()
    {
        var policy = new Policy();
        var sample = Waste with { Fragmented = 0, Committed = 96 * MiB };
        bool Tick(int tick, bool retired = true) =>
            policy.ShouldCompact(sample, sample, Interval, tick * Interval, retired);
        Assert.False(Tick(1, false));
        Assert.False(Tick(2, false));
        Assert.False(Tick(3));
        Assert.False(Tick(4, false));
        Assert.False(Tick(5));
        Assert.True(Tick(6));
        policy.Completed(81 * MiB);
        Assert.False(Tick(25));
        Assert.False(Tick(26));
        Assert.False(Tick(27));
        sample = sample with { Committed = 97 * MiB };
        Assert.False(Tick(28));
        Assert.True(Tick(29));
    }

    [Fact]
    public async Task ConnectionLossDoesNotRequestCollection()
    {
        var handler = new LinuxMadeSane.Web.Services.CircuitRetirement();
        await handler.OnConnectionDownAsync(null!, default);
        Assert.False(handler.Pending(GC.CollectionCount(GC.MaxGeneration)));
        var epoch = GC.CollectionCount(GC.MaxGeneration);
        await handler.OnCircuitClosedAsync(null!, default);
        Assert.Contains(Enumerable.Range(epoch, GC.CollectionCount(GC.MaxGeneration) - epoch + 1), handler.Pending);
        Assert.False(handler.Pending(GC.CollectionCount(GC.MaxGeneration) + 1));
    }

    [Fact]
    public void SkipsSmallHealthyOrVeryLargeHeapsAndSuspendedTimers()
    {
        foreach (var sample in new[] {
            Waste with { Committed = 70 * MiB, Heap = 62 * MiB },
            Waste with { Fragmented = 12 * MiB },
            Waste with { Heap = 103 * MiB, Fragmented = 17 * MiB },
            Waste with { Committed = 320 * MiB, Heap = 275 * MiB } })
        {
            var policy = new Policy();
            for (int i = 1; i <= 5; i++)
                Assert.False(policy.ShouldCompact(sample, sample, Interval, Interval * i));
        }
        var suspended = new Policy();
        for (int i = 1; i <= 3; i++)
            Assert.False(suspended.ShouldCompact(Waste, Waste, Interval * 3, Interval * i * 3));
    }
}
