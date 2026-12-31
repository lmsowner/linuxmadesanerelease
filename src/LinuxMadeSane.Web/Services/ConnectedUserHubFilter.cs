// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Security;
using Microsoft.AspNetCore.SignalR;

namespace LinuxMadeSane.Web.Services;

public sealed class ConnectedUserHubFilter(ConnectedUserRegistry registry, RemoteLmsTunnelAccessService tunnelAccess) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        // Hub invocations may run outside the HTTP middleware's execution context.
        if (!invocation.Context.Items.TryGetValue(typeof(PortalOperationGuard), out var marker) ||
            marker is not PortalOperationGuard guard)
            return await next(invocation);
        object? result = null;
        await guard.RunAsync(async () => { result = await next(invocation); });
        return result;
    }

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var httpContext = context.Context.GetHttpContext();
        // Keep the immutable server marker on the connection, including when a
        // transport clones the original HTTP context or detaches between polls.
        var guard = PortalOperationGuard.Current ?? httpContext?.Features.Get<PortalOperationGuard>() ??
            tunnelAccess.Restriction(httpContext?.Connection.RemoteIpAddress,
                httpContext?.Request.Cookies[RemoteLmsTunnelAccessService.CookieName]);
        if (guard is not null)
        {
            guard.CheckActive();
            context.Context.Items[typeof(PortalOperationGuard)] = guard;
        }
        registry.Connect(context.Context.ConnectionId, context.Context.User ?? new System.Security.Claims.ClaimsPrincipal(),
            ConnectedUserClientAddress.GetAddress(httpContext),
            tunnelAccess.GetPortalUserEmail(httpContext?.Connection.RemoteIpAddress,
                httpContext?.Request.Cookies[RemoteLmsTunnelAccessService.CookieName]));
        try
        {
            await next(context);
        }
        catch
        {
            registry.Disconnect(context.Context.ConnectionId);
            throw;
        }
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        registry.Disconnect(context.Context.ConnectionId);
        await next(context, exception);
    }
}
