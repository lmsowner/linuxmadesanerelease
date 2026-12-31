// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models.Monitoring;

namespace LinuxMadeSane.Infrastructure.Services;

// One host per service. Never reuse an enriched sample for a different set of options.
internal sealed class LocalMonitorSampleCache(
    TimeProvider clock,
    Func<LocalSystemMonitorCaptureOptions, CancellationToken, Task<LocalSystemMonitorSnapshot>> capture)
{
    internal static readonly TimeSpan MinimumSampleSpacing = TimeSpan.FromMilliseconds(350);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Entry?[] slots = new Entry?[4];

    private sealed record Entry(LocalSystemMonitorCaptureOptions Options,
        LocalSystemMonitorSnapshot Snapshot, long StoredAt, TimeSpan Remaining);

    public async Task<LocalSystemMonitorSnapshot> CaptureAsync(
        LocalSystemMonitorCaptureOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        int index = options == LocalSystemMonitorCaptureOptions.Overview ? 0 :
            options == LocalSystemMonitorCaptureOptions.Network ? 1 :
            options == LocalSystemMonitorCaptureOptions.Processes ? 2 : 3;
        var cached = Volatile.Read(ref slots[index]);
        if (cached?.Options == options && IsFresh(cached)) return cached.Snapshot;

        // Serialize updates to the collector's rate baselines and socket ownership state.
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < slots.Length; i++)
            {
                var entry = Volatile.Read(ref slots[i]);
                if (entry is null) continue;
                if (!IsFresh(entry)) Volatile.Write(ref slots[i], null);
                else if (entry.Options == options) return entry.Snapshot;
            }

            var snapshot = await capture(options, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var storedAt = clock.GetTimestamp();
            var age = clock.GetUtcNow() - snapshot.CapturedAtUtc;
            if (age >= TimeSpan.Zero && age < MinimumSampleSpacing)
                Volatile.Write(ref slots[index], new Entry(options, snapshot, storedAt, MinimumSampleSpacing - age));
            return snapshot;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsFresh(Entry entry)
    {
        var age = clock.GetUtcNow() - entry.Snapshot.CapturedAtUtc;
        return age >= TimeSpan.Zero && age < MinimumSampleSpacing &&
            clock.GetElapsedTime(entry.StoredAt) < entry.Remaining;
    }
}
