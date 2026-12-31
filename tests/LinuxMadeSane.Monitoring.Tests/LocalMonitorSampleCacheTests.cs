// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models.Monitoring;
using LinuxMadeSane.Infrastructure.Services;
using Options = LinuxMadeSane.Core.Models.Monitoring.LocalSystemMonitorCaptureOptions;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class LocalMonitorSampleCacheTests
{
    private readonly Clock clock = new();

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 3)]
    [InlineData(50, 3)]
    public async Task StaggeredDashboardsCollectOncePerExactMode(int viewers, int expected)
    {
        Options[] modes = [Options.Overview, Options.Network, Options.Processes];
        int captures = 0;
        var cache = new LocalMonitorSampleCache(clock, (options, _) =>
        {
            captures++;
            return Task.FromResult(Sample(options));
        });

        // Replay the previous single-slot policy on the same requests, all within 350 ms.
        Options? prior = null;
        int priorCaptures = 0;
        for (int i = 0; i < viewers; i++)
        {
            var mode = modes[i % modes.Length];
            if (prior != mode) priorCaptures++;
            prior = mode;
            var sample = await cache.CaptureAsync(mode with { }, default);
            Assert.Equal(mode.IncludeListeningPorts, sample.ListeningPortOwnershipIsPrivileged);
            Assert.Equal(mode.IncludeSocketSummary ? 4 : 0, sample.TcpEstablishedConnectionCount);
            clock.Advance(5);
        }

        Assert.Equal(viewers, priorCaptures);
        Assert.Equal(expected, captures);
    }

    [Fact]
    public async Task ExpiryIsMeasuredFromCollectionAndReadsDoNotExtendIt()
    {
        var cache = new LocalMonitorSampleCache(clock, (options, _) =>
        {
            var sample = Sample(options);
            clock.Advance(100);
            return Task.FromResult(sample);
        });
        var first = await cache.CaptureAsync(Options.Overview, default);
        clock.Advance(249);
        Assert.Same(first, await cache.CaptureAsync(Options.Overview, default));
        clock.Advance(1);
        Assert.NotSame(first, await cache.CaptureAsync(Options.Overview, default));
    }

    [Fact]
    public async Task WallClockRollbackCannotResurrectAnExpiredSnapshot()
    {
        var cache = new LocalMonitorSampleCache(clock, (options, _) => Task.FromResult(Sample(options)));
        var first = await cache.CaptureAsync(Options.Network, default);
        clock.Advance(500);
        clock.AdjustUtc(-400);
        Assert.NotSame(first, await cache.CaptureAsync(Options.Network, default));
    }

    [Fact]
    public async Task CustomQueriesShareOnlyAnExactMatchAndCannotEvictDashboardSamples()
    {
        var cache = new LocalMonitorSampleCache(clock, (options, _) => Task.FromResult(Sample(options)));
        var overview = await cache.CaptureAsync(Options.Overview, default);
        var ports = new Options(IncludeListeningPorts: true);
        var first = await cache.CaptureAsync(ports, default);
        Assert.Same(first, await cache.CaptureAsync(new(IncludeListeningPorts: true), default));
        var io = await cache.CaptureAsync(new Options(IncludeProcessIo: true), default);
        Assert.False(io.ListeningPortOwnershipIsPrivileged);
        Assert.NotSame(first, await cache.CaptureAsync(ports, default));
        Assert.Same(overview, await cache.CaptureAsync(Options.Overview, default));
    }

    [Fact]
    public async Task ConcurrentMissesShareAResultAndOneCancelledWaiterDoesNotCancelOthers()
    {
        int reads = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new LocalMonitorSampleCache(clock, async (options, token) =>
        {
            reads++;
            if (options == Options.Processes) await release.Task.WaitAsync(token);
            return Sample(options);
        });
        var overview = await cache.CaptureAsync(Options.Overview, default);
        var viewers = Enumerable.Range(0, 50).Select(_ => cache.CaptureAsync(Options.Processes, default)).ToArray();
        using var stop = new CancellationTokenSource();
        var cancelled = cache.CaptureAsync(Options.Processes, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.CaptureAsync(Options.Overview, stop.Token));
        Assert.Same(overview, await cache.CaptureAsync(Options.Overview, default).WaitAsync(TimeSpan.FromSeconds(2)));
        release.SetResult();
        var results = await Task.WhenAll(viewers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task CancelledCollectorDoesNotPublishEvenWhenUnderlyingReadCompletes()
    {
        using var stop = new CancellationTokenSource();
        int attempts = 0;
        var cache = new LocalMonitorSampleCache(clock, (options, _) =>
        {
            if (++attempts == 1) stop.Cancel();
            return Task.FromResult(Sample(options));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.CaptureAsync(Options.Processes, stop.Token));
        var result = await cache.CaptureAsync(Options.Processes, default);
        Assert.Same(result, await cache.CaptureAsync(Options.Processes, default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task FailureDoesNotPublishAResultOrPoisonTheGate()
    {
        int attempts = 0;
        var cache = new LocalMonitorSampleCache(clock, (options, _) =>
            ++attempts == 1 ? throw new IOException("fixture") : Task.FromResult(Sample(options)));
        await Assert.ThrowsAsync<IOException>(() => cache.CaptureAsync(Options.Overview, default));
        var result = await cache.CaptureAsync(Options.Overview, default);
        Assert.Same(result, await cache.CaptureAsync(Options.Overview, default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task SummaryCannotReplaceManualSnapshotWithinTheSameWindow()
    {
        var calls = 0;
        var cache = new LocalMonitorSampleCache(clock, (options, _) =>
        {
            calls++;
            return Task.FromResult(Sample(options));
        });
        var summary = Options.Overview with { TopCpuOnly = true };
        var brief = await cache.CaptureAsync(summary, default);
        var full = await cache.CaptureAsync(Options.Overview, default);
        Assert.NotSame(full, brief);
        Assert.Same(brief, await cache.CaptureAsync(summary, default));
        Assert.Same(full, await cache.CaptureAsync(Options.Overview, default));
        Assert.Equal(2, calls);
    }

    private LocalSystemMonitorSnapshot Sample(Options mode) => new(
        "fixture", "Linux", "fixture", clock.GetUtcNow(), 1, TimeSpan.Zero, 1,
        new(0, 0, 0, 0, 0), new(0, 0, 0), new(0, 0, 0, 0, 0, 0), new(0, 0, 0),
        0, 0, 0, mode.IncludeSocketSummary ? 4 : 0, mode.IncludeListeningPorts, [], [], []);

    private sealed class Clock : TimeProvider
    {
        private long milliseconds, adjustment;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(milliseconds + adjustment);
        public void Advance(long ms) => milliseconds += ms;
        public void AdjustUtc(long ms) => adjustment += ms;
    }
}
