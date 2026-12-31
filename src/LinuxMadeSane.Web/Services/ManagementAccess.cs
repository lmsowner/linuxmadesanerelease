// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Security.Claims;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Security;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

// Set only after validation of the corresponding installation, recovery or remote
// session. A NIC match, a loopback address and a browser ID cannot supply a grant.
internal enum ManagementGrant { Installation, Recovery, PairedMachine, Tunnel }

internal static class ManagementAccess
{
    internal static Guid? UserId(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true &&
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : null;

    internal static bool Named(ClaimsPrincipal? user) => UserId(user).HasValue;

    internal static bool CanEnrolPasskey(HttpContext? context, Guid target) =>
        target != Guid.Empty && (ConsoleRecovery(context) || UserId(context?.User) == target);

    internal static bool RequiresStatusCode(HttpRequest request) =>
        request.Path.StartsWithSegments("/_blazor") || request.Path.StartsWithSegments("/api") ||
        request.Headers.Upgrade.Count > 0 || HttpMethods.IsConnect(request.Method);

    internal static bool Delegated(HttpContext? context) =>
        context is null || context.Items[typeof(ManagementGrant)] is ManagementGrant.PairedMachine or ManagementGrant.Tunnel ||
        context.Features.Get<PortalOperationGuard>() != null || PortalOperationGuard.Current != null;

    internal static bool ExplicitSession(HttpContext? context) =>
        context?.Items[typeof(ManagementGrant)] is ManagementGrant.Installation or ManagementGrant.Recovery
            or ManagementGrant.PairedMachine or ManagementGrant.Tunnel;

    internal static bool ConsoleRecovery(HttpContext? context) =>
        context?.Items[typeof(ManagementGrant)] is ManagementGrant.Recovery &&
        context.User.Identity?.IsAuthenticated != true;

    // Only the original socket peer can use an enabled passwordless LAN rule.
    // Loopback also carries remote gateways and must retain independent authorisation.
    private static bool DirectLan(HttpContext context, TrustedNetworkAccessResult network)
    {
        if (network is not { IsAllowed: true, IsTrusted: true, IsTrustedAccessEnabled: true,
                IsAuthenticationEnabled: false, RequiresAuthentication: false } ||
            context.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is not IPAddress peer ||
            !peer.Equals(context.Connection.RemoteIpAddress) ||
            !IPAddress.TryParse(network.RemoteAddress, out var matched) ||
            !peer.MapToIPv6().Equals(matched.MapToIPv6()) ||
            IPAddress.IsLoopback(matched) || !LocalRequestTargetEvaluator.IsLocal(network.RemoteAddress) ||
            PortalOperationGuard.Current != null || context.Features.Get<PortalOperationGuard>() != null ||
            context.Request.Cookies.ContainsKey(RemoteLmsTunnelAccessService.CookieName))
            return false;

        return !context.Request.Headers.Keys.Any(name =>
            name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CF-Connecting-IP", StringComparison.OrdinalIgnoreCase));
    }

    internal static TrustedNetworkAccessResult ForManagement(TrustedNetworkAccessResult network, HttpContext context) =>
        (network.IsTrusted || network.IsAllowed && !network.RequiresAuthentication) && !DirectLan(context, network)
            ? network with
            {
                IsTrusted = false, IsTrustedAccessEnabled = false,
                RequiresAuthentication = network.IsAllowed, IsAuthenticationEnabled = network.IsAllowed
            }
            : network;

    private static readonly object LanAdmission = new();
    internal static bool TrustedLan(HttpContext? context) => context?.Items[LanAdmission] is true;

    internal static bool Admit(TrustedNetworkAccessResult network, HttpContext context)
    {
        context.Items.Remove(LanAdmission);
        if (!network.IsAllowed) return false;
        if (DirectLan(context, network)) context.Items[LanAdmission] = true;
        return TrustedLan(context) || Named(context.User);
    }
}
