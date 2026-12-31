// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

// Bounded per CE process. Keep only parsed results, never prompts, page bodies or provider settings.
internal sealed class OsDiscoveryCache(TimeProvider? clock = null)
{
    internal readonly record struct SearchKey(Guid Owner, OsProvider Provider, string QuestionHash,
        string Architecture, string Distribution, int Cpus, int MemoryTier, int DiskTier);

    internal readonly Lookups<SearchKey, OsSearch> Searches = new(clock ?? TimeProvider.System, 16, TimeSpan.FromHours(6));
    internal readonly Lookups<OsEditions.Index, OsEditions.Page> Publishers =
        new(clock ?? TimeProvider.System, 24, TimeSpan.FromMinutes(30));

    internal sealed class Lookups<TKey, TValue>(TimeProvider clock, int limit, TimeSpan ttl) where TKey : notnull
    {
        private readonly Lock gate = new();
        private readonly Dictionary<TKey, (DateTimeOffset Expires, TValue Value)> saved = [];
        private readonly Dictionary<TKey, Task<TValue>> active = [];

        internal bool TryRead(TKey key, out TValue value)
        {
            lock (gate)
            {
                if (saved.TryGetValue(key, out var hit) && hit.Expires > clock.GetUtcNow())
                {
                    value = hit.Value;
                    return true;
                }
                saved.Remove(key);
                value = default!;
                return false;
            }
        }

        internal Task<TValue>? InProgress(TKey key)
        {
            lock (gate) return active.GetValueOrDefault(key);
        }

        // Each reader can leave independently. One bounded operation owns its scope and timeout,
        // so reopening a tab can join the same request even after the first view is disposed.
        internal Task<TValue> GetAsync(TKey key, bool refresh, Func<CancellationToken, Task<TValue>> fetch,
            Func<TValue, bool> keep, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            TaskCompletionSource<TValue> pending;
            lock (gate)
            {
                if (!refresh && TryRead(key, out var hit)) return Task.FromResult(hit);
                if (active.TryGetValue(key, out var running)) return running.WaitAsync(token);
                if (active.Count >= limit) throw new InvalidOperationException("Too many lookups in progress.");
                pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                active.Add(key, pending.Task);
            }
            _ = CompleteAsync();
            return pending.Task.WaitAsync(token);

            async Task CompleteAsync()
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    var result = await fetch(timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                    lock (gate)
                    {
                        if (keep(result))
                        {
                            if (saved.Count >= limit && !saved.ContainsKey(key))
                                saved.Remove(saved.MinBy(pair => pair.Value.Expires).Key);
                            saved[key] = (clock.GetUtcNow() + ttl, result);
                        }
                        active.Remove(key);
                    }
                    pending.SetResult(result);
                }
                catch (Exception ex)
                {
                    lock (gate) active.Remove(key);
                    pending.SetException(ex);
                    _ = pending.Task.Exception; // All waiting pages may have closed.
                }
            }
        }
    }
}
