// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Core.Abstractions;
using Microsoft.AspNetCore.Components.Authorization;

namespace LinuxMadeSane.Web.Services;

public sealed class SavedCredentialAccessContext(AuthenticationStateProvider authentication,
    ISecurityUserStore users, IHttpContextAccessor http, RemoteDesktop.RemoteDesktopTrustedAccess? bridge = null,
    IHostAdministrationContext? host = null) : ISavedCredentialAccessContext
{
    // Never recalculate administrator authority from a circuit's address. Remote
    // sessions and console recovery have separate middleware-verified credentials.
    private readonly bool explicitSession = ManagementAccess.ExplicitSession(http.HttpContext);

    public async Task<bool> HasDirectLanAdminAsync(CancellationToken token = default) =>
        !explicitSession && host is HostAdministrationContext circuit && await circuit.DirectLanAsync(token);

    public async Task<Guid?> GetInventoryActorAsync(CancellationToken token = default) =>
        await GetAuthenticatedUserIdAsync(token) ?? (await HasDirectLanAdminAsync(token) ? Guid.Empty : null);

    public async Task<Guid?> GetAuthenticatedUserIdAsync(CancellationToken token = default)
    {
        if (bridge?.User is { } bridgeUser) return bridgeUser == Guid.Empty || (await users.GetAsync(bridgeUser, token))?.IsEnabled == true ? bridgeUser : null;
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        if (principal.Identity?.IsAuthenticated == true)
        {
            if (ManagementAccess.UserId(principal) is not { } id) return null;
            var user = await users.GetAsync(id, token);
            return user?.IsEnabled == true ? id : null;
        }
        return explicitSession ? Guid.Empty : null;
    }
}
