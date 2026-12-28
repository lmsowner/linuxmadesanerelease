// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web;

internal static class LmsInterfaceMiddleware
{
    public static void UseLmsInterfaceAccess(this WebApplication app)
    {
        // Capture only the web listeners, before any additional AI endpoints.
        var ports = app.WebListenerUrls()
            .Concat(app.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(s => s["Url"]).OfType<string>())
            .Select(url => BindingAddress.Parse(url).Port).ToHashSet();
        var access = app.Services.GetRequiredService<LmsInterfaceAccess>();
        app.Use((HttpContext context, RequestDelegate next) => CheckAsync(context, next, ports, access));
    }

    internal static async Task CheckAsync(HttpContext context, RequestDelegate next, HashSet<int> ports, LmsInterfaceAccess access)
    {
        // Never use the Host header or a forwarded address to select a policy or a client.
        var socket = context.Connection;
        if (ports.Contains(socket.LocalPort) && socket.LocalIpAddress is { } local &&
            !await access.PermitsAsync(local, socket.RemoteIpAddress, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("LMS access is restricted on this interface.", context.RequestAborted);
            return;
        }
        await next(context);
    }
}
