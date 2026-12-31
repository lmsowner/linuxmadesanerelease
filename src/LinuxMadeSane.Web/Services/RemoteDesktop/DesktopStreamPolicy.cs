// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.RemoteDesktop;

// Both WebSocket directions must pass the new policy before relaying data.
// A failed check ends the relay. Never reuse the request DbContext across pumps.
internal sealed class DesktopStreamPolicy(TrustedNetworkAccessTrialService policy, long admittedRevision,
    IServiceScopeFactory scopes, RemoteDesktopSession session)
{
    private long validated = admittedRevision;

    public async ValueTask<bool> AllowedAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var current = policy.PolicyRevision;
            if (current == Interlocked.Read(ref validated)) return true;
            await using var scope = scopes.CreateAsyncScope();
            var networks = scope.ServiceProvider.GetRequiredService<ITrustedNetworkAccessService>();
            if (!await RemoteDesktopAuthorizer.ValidNetworkViewerAsync(networks,
                session.TrustedRemoteAddress, session.TrustedRequestHost, token)) return false;
            Interlocked.Exchange(ref validated, current);
        }
        return false;
    }
}
