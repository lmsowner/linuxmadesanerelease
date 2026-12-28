// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

// Producers count typed outcomes only. Never queue an exception, user-entered name,
// credential, file path, command, URL or audit payload. One counter per rule bounds
// the work even when a busy gateway sees thousands of requests between checks.
public sealed class NotificationEvents
{
    private readonly object gate = new();
    private Guid revision;
    private HashSet<Activity> selected = [];
    private readonly Dictionary<Activity, int> counters = [];
    private volatile bool listening;
    internal bool Listening => listening;

    internal Guid Revision { get { lock (gate) return revision; } }

    internal void Publish(Guid expected, IEnumerable<Activity> changes)
    {
        lock (gate)
        {
            if (revision != expected) return;
            foreach (var kind in changes) Count(kind);
        }
    }

    internal void Configure(NotificationState state, bool verified, Guid? expected = null)
    {
        lock (gate)
        {
            if (expected.HasValue && revision != expected) return;
            if (!verified || !state.Settings.Enabled)
            {
                listening = false;
                selected.Clear();
                counters.Clear();
                revision = Guid.Empty;
                return;
            }
            if (revision == state.Revision && listening) return;
            counters.Clear();
            selected = state.Settings.Rules.Where(r => r.Value != MailRule.Off).Select(r => r.Key).ToHashSet();
            revision = state.Revision;
            listening = true;
        }
    }

    public void Count(Activity kind, int count = 1)
    {
        if (!listening || count <= 0) return;
        lock (gate)
        {
            if (selected.Contains(kind))
                counters[kind] = (int)Math.Min(int.MaxValue, (long)counters.GetValueOrDefault(kind) + count);
        }
    }

    internal Dictionary<Activity, int> Snapshot(Guid expected)
    {
        lock (gate) return revision == expected ? new(counters) : [];
    }

    internal void Acknowledge(Guid expected, Dictionary<Activity, int> batch)
    {
        lock (gate)
        {
            if (revision != expected) return;
            foreach (var (kind, count) in batch)
            {
                if (counters.GetValueOrDefault(kind) <= count) counters.Remove(kind);
                else counters[kind] -= count;
            }
        }
    }

    public async Task<T> TrackAsync<T>(Activity success, Activity failure, Func<Task<T>> action)
    {
        try
        {
            var result = await action();
            Count(success);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Count(failure);
            throw;
        }
    }

    public Task TrackAsync(Activity success, Activity failure, Func<Task> action) =>
        TrackAsync(success, failure, async () => { await action(); return true; });
}
