// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services;

// Only applies to the signed management check. Navigation, dashboards, streams and login
// endpoints have separate policies. Do not allocate persistent state for successful requests.
internal sealed class ManagementCheckLimits(TimeProvider clock) : IDisposable
{
    private sealed class History
    {
        public Queue<long> Failures { get; } = new();
        public long? BlockedAt { get; set; }
    }

    private readonly object gate = new();
    private readonly Dictionary<IPAddress, int> inFlight = [];
    private readonly MemoryCache history = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private int total;

    internal bool TryEnter(IPAddress address)
    {
        lock (gate)
        {
            int current = inFlight.GetValueOrDefault(address);
            if (total >= 64 || current >= 12) return false;
            if (history.TryGetValue<History>(address, out var entry) && entry?.BlockedAt is long start &&
                clock.GetElapsedTime(start) < Window) return false;
            inFlight[address] = current + 1;
            total++;
            return true;
        }
    }

    internal void Exit(IPAddress address, bool failed)
    {
        lock (gate)
        {
            if (--inFlight[address] == 0) inFlight.Remove(address);
            total--;
            if (!failed) return;
            var now = clock.GetTimestamp();
            var entry = history.Get<History>(address) ?? new History();
            if (entry.BlockedAt is long start && clock.GetElapsedTime(start, now) < Window) return;
            while (entry.Failures.TryPeek(out var oldest) && clock.GetElapsedTime(oldest, now) >= Window)
                entry.Failures.Dequeue();
            entry.Failures.Enqueue(now);
            if (entry.Failures.Count >= 20)
            {
                entry.BlockedAt = now;
                entry.Failures.Clear();
            }
            history.Set(address, entry, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Window));
        }
    }

    public void Dispose() => history.Dispose();
}
