// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.EdgeGateway;
using LinuxMadeSane.NativeWorkspace;

namespace LinuxMadeSane.Web.NativeWorkspace;

// This adapter only supplies an approval target. It never writes an Edge Gateway
// mapping, provisions DNS or changes access to the LMS hostname.
internal sealed class WebApprovalSource(WebAppDirectory apps, ISecurityUserStore users) : IWorkspaceApprovalSource
{
    internal static bool CanApprove(SecurityUser user) =>
        user.Id != Guid.Empty && user.IsEnabled && !string.IsNullOrWhiteSpace(user.Email);

    public async Task<EdgeGatewayRoute?> FindAsync(Guid id, string host, CancellationToken cancellationToken)
    {
        var app = apps.List().FirstOrDefault(x => x.Id == id && x.Mode == EdgeGatewayAuthMode.TemporaryIpApproval);
        if (app == null || await users.GetAsync(app.ApprovalUserId ?? app.Publisher, cancellationToken) is not { } approver ||
            !CanApprove(approver)) return null;

        return new(id, true, app.Name, host, "",
            app.Origin.Uri.Scheme == "https" ? EdgeGatewayTargetScheme.Https : EdgeGatewayTargetScheme.Http,
            app.Origin.Uri.Host, app.Origin.Uri.Port, Wire.Root, app.Mode, false, true, false, "", "", false, "",
            approver.Email, "", false, null, null, "", default, default, default, "");
    }

    internal static async Task<string?> CheckAsync(HttpContext c, WebPublication app)
    {
        var source = c.Connection.RemoteIpAddress;
        if (source == null || IPAddress.IsLoopback(source)) return "The original client IP is unavailable. Access was denied.";
        var host = c.Request.Host.ToUriComponent();
        var target = await c.RequestServices.GetRequiredService<IWorkspaceApprovalSource>().FindAsync(app.Id, host, c.RequestAborted);
        if (target == null) return "The approval account is no longer available.";
        var result = await c.RequestServices.GetRequiredService<IEdgeGatewayTemporaryIpApprovalService>()
            .EvaluateAsync(target, new(host, Wire.Root, $"https://{host}{Wire.Root}", source.ToString(), "",
                c.Request.Headers.UserAgent.ToString()), c.RequestAborted);
        return result.IsAllowed ? null : result.EmailSucceeded
            ? "Approval requested. After the recipient approves your IP address, reopen the app from Workspace."
            : "This IP address is not approved. Check with the publisher before retrying.";
    }

    // Viewing or refreshing a socket must never send email or prolong a grant.
    internal static async Task<bool> GrantValidAsync(IServiceProvider services, WebPublication app, string? address, CancellationToken ct)
    {
        if (app.Mode != EdgeGatewayAuthMode.TemporaryIpApproval) return true;
        if (!IPAddress.TryParse(address, out var source) || IPAddress.IsLoopback(source)) return false;
        var state = await services.GetRequiredService<IEdgeGatewayTemporaryIpApprovalStore>().LoadAsync(ct);
        var now = DateTimeOffset.UtcNow;
        bool Matches(Guid route, string ip) => route == app.Id && IPAddress.TryParse(ip, out var target) &&
            source.MapToIPv6().Equals(target.MapToIPv6());
        return !state.Requests.Any(r => r.BlockedUtc != null && Matches(r.RouteId, r.SourceIp)) &&
            state.Grants.Any(g => Matches(g.RouteId, g.SourceIp) && g.IdleExpiresAtUtc > now && g.ExpiresAtUtc > now);
    }
}
