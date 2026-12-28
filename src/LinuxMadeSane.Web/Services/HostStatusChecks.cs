// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

internal static class HostStatusChecks
{
    // Leave headroom for credential lookup, shell setup and recording the result.
    // The SSH and HTTPS transports still enforce their own connection timeouts.
    internal static readonly TimeSpan OverallLimit = TimeSpan.FromSeconds(24);

    internal static bool CanCache(HostConnectionTestResult result) =>
        result.Status is not (ConnectionTestStatus.TimedOut or ConnectionTestStatus.NotRun);

    internal static async Task RefreshAsync<T>(IEnumerable<T> hosts,
        Func<T, Task> refresh, CancellationToken token)
    {
        using var slots = new SemaphoreSlim(4);
        await Task.WhenAll(hosts.Select(async host =>
        {
            await slots.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                await refresh(host);
            }
            finally { slots.Release(); }
        }));
    }

    internal static async Task<HostConnectionTestResult> RunAsync(
        Func<CancellationToken, Task<HostConnectionTestResult>> probe, bool management,
        CancellationToken token, TimeSpan? limit = null)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probeToken = deadline.Token;
        var operation = Task.Run(() => probe(probeToken), probeToken);
        try
        {
            return await operation.WaitAsync(limit ?? OverallLimit, token);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            deadline.Cancel();
            _ = ObserveAsync(operation);
            token.ThrowIfCancellationRequested();
            if (management && (ex.InnerException is TimeoutException || ex is TimeoutException && operation.IsFaulted))
                return new(ConnectionTestStatus.TimedOut, "The HTTPS management connection timed out.", null, DateTimeOffset.UtcNow);

            return new(ConnectionTestStatus.NotRun,
                management ? "Management check incomplete. Refresh to retry." : "Host check incomplete. Refresh to retry.",
                null, DateTimeOffset.UtcNow);
        }
    }

    private static async Task ObserveAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { /* The caller has already stopped waiting. */ }
    }
}
