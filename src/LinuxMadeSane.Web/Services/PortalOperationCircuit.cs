// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using LinuxMadeSane.Core.Security;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services;

// Scoped to one Blazor circuit. Retain the original server-side restriction, never
// a cookie, email or live HttpContext. Reconnecting cannot replace the approval.
internal sealed class PortalOperationCircuit(IHttpContextAccessor accessor) : CircuitHandler
{
    private readonly PortalOperationGuard? bound = PortalOperationGuard.Current ??
        accessor.HttpContext?.Features.Get<PortalOperationGuard>();

    public override int Order => int.MinValue;

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var incoming = PortalOperationGuard.Current ?? accessor.HttpContext?.Features.Get<PortalOperationGuard>();
        if (!ReferenceEquals(incoming, bound))
            throw new UnauthorizedAccessException("Start a new circuit when changing Portal sessions.");
        bound?.CheckActive();
        return Task.CompletedTask;
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) =>
        bound is null ? next : context => bound.RunAsync(() => next(context));

    internal static async Task RestrictRequestAsync(HttpContext context, RequestDelegate next)
    {
        const string cookie = RemoteLmsTunnelAccessService.CookieName;
        if (!context.Request.Cookies.TryGetValue(cookie, out var token))
        {
            await next(context);
            return;
        }

        var access = context.RequestServices.GetRequiredService<RemoteLmsTunnelAccessService>();
        if (!access.TryResolveTunnel(context.Connection.RemoteIpAddress, token, out var guard))
        {
            // The proxy may keep sending its cookie after local revocation, expiry
            // or restart. Never let that request fall back to another access policy.
            // A direct SSH browser clears its stale cookie and can sign in again.
            var peer = context.Items[Program.OriginalConnectionRemoteIpAddressItemKey] as IPAddress
                ?? context.Connection.RemoteIpAddress;
            if (peer is not null && IPAddress.IsLoopback(peer))
            {
                context.Response.Cookies.Delete(cookie, new CookieOptions { Path = "/", HttpOnly = true, Secure = context.Request.IsHttps });
                context.Response.Headers.CacheControl = "no-store";
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }
        if (guard is null)
        {
            await next(context);
            return;
        }

        context.Features.Set(guard);
        if (!AllowsBrowserRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        try { await guard.RunAsync(() => next(context)); }
        catch (UnauthorizedAccessException) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    // A browser approval is not permission to invoke other write APIs. Keep
    // Blazor transport available, with operation checks inside the circuit.
    private static bool AllowsBrowserRequest(HttpRequest request)
    {
        var path = request.Path;
        if (HttpMethods.IsPost(request.Method))
            return path == "/_blazor" || path == "/_blazor/negotiate" || path == "/_blazor/disconnect" ||
                   path == "/auth/session/activity" || path == "/auth/logout";
        if (HttpMethods.IsDelete(request.Method)) return path == "/_blazor";
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;

        // Some GET routes launch work, consume credentials or retrieve transfer capabilities.
        return !path.StartsWithSegments("/internal") && !path.StartsWithSegments("/on-demand-apps") &&
               !path.StartsWithSegments("/desktop-assistant") && !path.StartsWithSegments("/api/desktop-assistant") &&
               (!path.StartsWithSegments("/auth") || path == "/auth/session/activity");
    }
}
