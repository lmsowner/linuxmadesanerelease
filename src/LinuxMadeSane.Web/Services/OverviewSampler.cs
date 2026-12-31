// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Threading.Channels;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.Monitoring;
using Mode = LinuxMadeSane.Core.Models.Monitoring.LocalSystemMonitorCaptureOptions;
using Snapshot = LinuxMadeSane.Core.Models.Monitoring.LocalSystemMonitorSnapshot;

namespace LinuxMadeSane.Web.Services;

// One clock per local host. Initial and manual reads still use the exact-mode collector.
public sealed class OverviewSampler(ILocalSystemMonitorService monitor, TimeProvider clock)
{
    private readonly object gate = new();
    private readonly List<Subscription> subscriptions = [];
    private readonly long origin = clock.GetTimestamp();
    private ITimer? timer;
    private CancellationTokenSource? collecting;
    private TimeSpan Now => clock.GetElapsedTime(origin);

    public sealed class Subscription : IDisposable
    {
        internal readonly Channel<Snapshot?> Updates = Channel.CreateBounded<Snapshot?>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        public ChannelReader<Snapshot?> Reader => Updates.Reader;
        private readonly OverviewSampler owner;
        internal readonly Mode Mode;
        internal readonly int Seconds;
        internal long Due;
        internal Subscription(OverviewSampler owner, Mode mode, int seconds, long due) =>
            (this.owner, Mode, Seconds, Due) = (owner, mode, seconds, due);
        public void Dispose() => owner.Remove(this);
    }

    public Subscription Subscribe(Mode mode, int seconds)
    {
        if (mode != Mode.Overview && mode != Mode.Network && mode != Mode.Processes)
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (seconds is not (1 or 2 or 5 or 10 or 30)) throw new ArgumentOutOfRangeException(nameof(seconds));
        lock (gate)
        {
            var lease = new Subscription(this, mode, seconds, (long)Now.TotalSeconds + seconds);
            subscriptions.Add(lease);
            Schedule();
            return lease;
        }
    }

    private void Remove(Subscription lease)
    {
        lock (gate)
        {
            if (!subscriptions.Remove(lease)) return;
            lease.Updates.Writer.TryComplete();
            if (subscriptions.Count == 0)
            {
                timer?.Dispose();
                timer = null;
                if (collecting != null) _ = collecting.CancelAsync();
            }
            else Schedule();
        }
    }

    private void Schedule()
    {
        if (collecting != null || subscriptions.Count == 0) return;
        var delay = TimeSpan.FromSeconds(subscriptions.Min(s => s.Due)) - Now;
        if (delay < TimeSpan.FromMilliseconds(1)) delay = TimeSpan.FromMilliseconds(1);
        if (timer == null)
            timer = clock.CreateTimer(state => _ = TickAsync(), null, delay, Timeout.InfiniteTimeSpan);
        else timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    internal async Task TickAsync()
    {
        Subscription[] due;
        CancellationTokenSource stop;
        lock (gate)
        {
            if (collecting != null) return;
            long tick = (long)Now.TotalSeconds;
            due = subscriptions.Where(s => s.Due <= tick).ToArray();
            if (due.Length == 0) { Schedule(); return; }
            collecting = stop = new();
            foreach (var item in due) item.Due = tick + item.Seconds;
        }
        try
        {
            var mode = due.Any(s => s.Mode == Mode.Processes) ? Mode.Processes :
                due.Any(s => s.Mode == Mode.Network) ? Mode.Network : Mode.Overview;
            var request = mode == Mode.Processes ? mode : mode with { TopCpuOnly = true };
            var sample = await monitor.CaptureAsync(request, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            Snapshot? overview = null, network = null;
            foreach (var sub in due)
            {
                var value = sub.Mode == mode ? sample : sub.Mode == Mode.Network
                    ? (network ??= Project(sample, true)) : (overview ??= Project(sample, false));
                sub.Updates.Writer.TryWrite(value);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception)
        {
            // Do not forward privileged collector errors to less detailed views.
            foreach (var sub in due) sub.Updates.Writer.TryWrite(null);
        }
        finally
        {
            lock (gate)
            {
                collecting = null;
                stop.Dispose();
                Schedule();
            }
        }
    }

    private static Snapshot Project(Snapshot source, bool network) => source with
    {
        ListeningPortOwnershipIsPrivileged = false,
        TcpEstablishedConnectionCount = network ? source.TcpEstablishedConnectionCount : 0,
        NetworkInterfaces = network ? source.NetworkInterfaces : [],
        Processes = Snapshot.TopCpu(source.Processes).Select(p => p with
        {
            ListeningPortsAccessible = true, ListeningPorts = [],
            ReadBytesPerSecond = null, WriteBytesPerSecond = null
        }).ToArray()
    };
}
