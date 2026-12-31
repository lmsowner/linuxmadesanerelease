// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Web.Services;
using Mode = LinuxMadeSane.Core.Models.Monitoring.LocalSystemMonitorCaptureOptions;
using Snapshot = LinuxMadeSane.Core.Models.Monitoring.LocalSystemMonitorSnapshot;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class OverviewSamplerTests
{
    private sealed class FakeClock : TimeProvider
    {
        public long Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
        public int Timers;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timers++;
            return new TimerStub(this);
        }
        private sealed class TimerStub(FakeClock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => clock.Timers--;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private sealed class Probe : ILocalSystemMonitorService
    {
        public readonly List<Mode> Calls = [];
        public bool Block, Fail;
        public Task<Snapshot> CaptureAsync(CancellationToken token) => CaptureAsync(Mode.Overview, token);
        public async Task<Snapshot> CaptureAsync(Mode mode, CancellationToken token)
        {
            Calls.Add(mode);
            if (Block) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (Fail) throw new IOException("private fixture error");
            return new("test", "Linux", "fixture", DateTimeOffset.UnixEpoch.AddSeconds(Calls.Count), 1, TimeSpan.Zero, 1,
                new(0, 0, 0, 0, 0), new(0, 0, 0), new(0, 0, 0, 0, 0, 0), new(0, 0, 0),
                1, 0, 0, mode.IncludeSocketSummary ? 3 : 0, mode.IncludeListeningPorts,
                [new(7, 1, "name", "user", "Running", 0, 0, 1, mode.IncludeProcessIo ? 42 : null,
                    mode.IncludeProcessIo ? 7 : null, true,
                    mode.IncludeListeningPorts ? [new("TCP", "test", 1234, "lo")] : [], "test", 1)],
                mode.IncludeNetworkInterfaces ? [new("lo",true,1,1,1,1,0,0,0,0)] : [], []);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task StaggeredViewersShareOneReadAndReceiveOnlyRequestedFields(int viewers)
    {
        var clock = new FakeClock();
        var probe = new Probe();
        var sampler = new OverviewSampler(probe, clock);
        Mode[] modes = [Mode.Overview, Mode.Network, Mode.Processes];
        List<OverviewSampler.Subscription> leases = [];
        for (int i = 0; i < viewers; i++)
        {
            clock.Ms += 17;
            leases.Add(sampler.Subscribe(modes[i%3], 2));
        }
        Assert.Equal(1, clock.Timers);
        clock.Ms = 2000;
        await sampler.TickAsync();
        Assert.Equal(viewers == 1 ? Mode.Overview with { TopCpuOnly = true } : Mode.Processes, Assert.Single(probe.Calls));
        clock.Ms = 4000;
        await sampler.TickAsync();
        Assert.Equal(2, probe.Calls.Count);
        foreach (var lease in leases)
        {
            Assert.True(lease.Reader.TryRead(out var sample));
            Assert.NotNull(sample);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(2), sample.CapturedAtUtc);
            Assert.False(lease.Reader.TryRead(out _));
            Assert.Equal(lease.Mode.IncludeListeningPorts, sample.ListeningPortOwnershipIsPrivileged);
            Assert.Equal(lease.Mode.IncludeSocketSummary ? 3 : 0, sample.TcpEstablishedConnectionCount);
            Assert.Equal(lease.Mode.IncludeNetworkInterfaces, sample.NetworkInterfaces.Any());
            var row = Assert.Single(sample.Processes);
            Assert.Equal(lease.Mode.IncludeListeningPorts, row.ListeningPorts.Any());
            Assert.Equal(lease.Mode.IncludeProcessIo, row.ReadBytesPerSecond.HasValue);
            Assert.Equal(lease.Mode.IncludeProcessIo, row.WriteBytesPerSecond.HasValue);
            lease.Dispose();
        }
        Assert.Equal(0, clock.Timers);
        clock.Ms += 5000;
        await sampler.TickAsync();
        Assert.Equal(2, probe.Calls.Count);
    }

    [Fact]
    public async Task ManualModeAndDisconnectReleaseTheLastLeaseAndCancelTheRead()
    {
        var clock = new FakeClock();
        var probe = new Probe { Block = true };
        var sampler = new OverviewSampler(probe, clock);
        var pref = new OverviewRefreshPreference();
        OverviewSampler.Subscription? lease = null;
        Task Update()
        {
            lease?.Dispose();
            lease = pref.Connected && pref.PresetIndex > 0 ?
                sampler.Subscribe(Mode.Overview, OverviewRefreshPreference.IntervalsSeconds[pref.PresetIndex]) : null;
            return Task.CompletedTask;
        }
        pref.Changed += Update;
        await Update();
        clock.Ms = 2000;
        var pending = sampler.TickAsync();
        await sampler.TickAsync();
        Assert.Single(probe.Calls);
        await pref.OnConnectionDownAsync(null!, default);
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, clock.Timers);
        await pref.OnConnectionUpAsync(null!, default);
        Assert.Equal(1, clock.Timers);
        await pref.SetAsync(0);
        Assert.Equal(0, clock.Timers);
        Assert.Throws<ArgumentOutOfRangeException>(() => sampler.Subscribe(Mode.Overview, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sampler.Subscribe(new(IncludeProcessIo:true), 1));
    }

    [Fact]
    public async Task OptionalWorkOnlyRunsWhenDueAndFailuresRecover()
    {
        var clock = new FakeClock();
        var probe = new Probe { Fail = true };
        var sampler = new OverviewSampler(probe, clock);
        using var brief = sampler.Subscribe(Mode.Overview, 1);
        using var detail = sampler.Subscribe(Mode.Processes, 5);
        clock.Ms = 1000;
        await sampler.TickAsync();
        Assert.True(brief.Reader.TryRead(out var failure));
        Assert.Null(failure);
        probe.Fail = false;
        clock.Ms = 5000;
        await sampler.TickAsync();
        Assert.True(detail.Reader.TryRead(out var sample));
        Assert.NotNull(sample);
        clock.Ms = 6000;
        await sampler.TickAsync();
        var summary = Mode.Overview with { TopCpuOnly = true };
        Assert.Equal(new[]{summary, Mode.Processes, summary}, probe.Calls);
    }
}
