// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed class EdgeGatewayGuestLease(ILinuxCommandRunner runner) : IEdgeGatewayGuestLease
{
    // A browser loads many assets concurrently. Share only the running read,
    // never cache a completed decision or let one caller cancel another's read.
    private readonly Dictionary<Guid, Task<string[]>> reads = [];

    public async Task<bool> MatchesAsync(Guid guest, string address, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<string[]> read;
        TaskCompletionSource<string[]>? source = null;
        lock (reads)
        {
            if (!reads.TryGetValue(guest, out var pending))
            {
                if (reads.Count >= 4) return false;
                source = new(TaskCreationOptions.RunContinuationsAsynchronously);
                reads.Add(guest, read = source.Task);
            }
            else read = pending;
        }
        if (source != null) _ = CheckAsync(guest, source);
        return (await read.WaitAsync(token)).Contains(address);
    }

    private async Task CheckAsync(Guid guest, TaskCompletionSource<string[]> completion)
    {
        string[] addresses = [];
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            addresses = await GuestConnections.ManagedLeasesAsync(runner, guest, timeout.Token);
        }
        catch (Exception) { /* Missing permission, timeout or unknown lease denies this request. */ }
        finally
        {
            lock (reads) reads.Remove(guest);
            completion.SetResult(addresses);
        }
    }
}
