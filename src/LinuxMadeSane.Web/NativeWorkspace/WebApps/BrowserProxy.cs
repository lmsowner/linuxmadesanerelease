// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.EdgeGateway;
using LinuxMadeSane.NativeWorkspace;
using LinuxMadeSane.Web.Components.Workspace;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using LinuxMadeSane.Web.Workspace;
using Microsoft.AspNetCore.Http.HttpResults;
using static LinuxMadeSane.Application.Services.EdgeGateway.EdgeGatewayCaddyfileGenerator;
using static LinuxMadeSane.Application.Services.EdgeGateway.EdgeGatewayRouteValidator;

namespace LinuxMadeSane.Web.NativeWorkspace;

// Only a dedicated Edge Gateway reverse proxy can receive a Workspace launch.
// Its public name and pinned backend are both part of the saved choice.
internal sealed record BrowserProxy(string Host, string Key, string Target)
{
    public static string TargetKey(WebOrigin origin) => Wire.Hash($"{origin.Uri.Scheme}|{origin.Target}|{origin.Uri.Port}");
    internal static BrowserProxy? From(EdgeGatewayRoute route, IEnumerable<string?> excluded, int[] reservedPorts)
    {
        if (!route.Enabled || route.AuthMode != EdgeGatewayAuthMode.ApplicationWorkspace ||
            excluded.Any(h => route.Hostname.Equals(h?.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) ||
            reservedPorts.Contains(route.TargetPort)) return null;
        try { ValidateRoute(route); }
        catch (InvalidOperationException) { return null; }
        var target = new WebOrigin(BuildTargetUrl(route), route.TargetHost);
        return new(route.Hostname, BrowserRouteKey(route), TargetKey(target));
    }
}

public static partial class Endpoints
{
    private static async Task<BrowserProxy[]> BrowserProxiesAsync(HttpContext c)
    {
        if (c.RequestServices.GetService<IEdgeGatewayStore>() is not { } store) return [];
        var config = c.RequestServices.GetRequiredService<IConfiguration>();
        var routes = await store.ListRoutesAsync(c.RequestAborted);
        var ports = ReservedPorts(c);
        var options = c.RequestServices.GetRequiredService<EdgeGatewayOptions>();
        Uri.TryCreate(options.PublicLoginBaseUrl, UriKind.Absolute, out var login);
        string?[] excluded = [c.Request.Host.Host, new Uri(Origin(config)!).Host, WorkspaceAccess.Origin(config)?.Host, login?.Host];
        return routes.Where(r => r.AuthMode == EdgeGatewayAuthMode.ApplicationWorkspace &&
                !routes.Any(other => other.Id != r.Id && other.Enabled &&
                    other.Hostname.TrimEnd('.').Equals(r.Hostname, StringComparison.OrdinalIgnoreCase)))
            .Select(r => BrowserProxy.From(r, excluded, ports)).OfType<BrowserProxy>().OrderBy(r => r.Host).ToArray();
    }

    private static async Task<BrowserProxy?> MatchBrowserAsync(HttpContext c, WebPublication app, string key)
    {
        if (app.Additional.Length > 0 || key.Length != 64) return null;
        return (await BrowserProxiesAsync(c)).FirstOrDefault(b =>
            b.Key == key && b.Target == BrowserProxy.TargetKey(app.Origin));
    }

    private static async Task<IResult> LaunchBrowserAsync(HttpContext c, WebAppDirectory directory,
        WebPublication app, BrowserProxy proxy)
    {
        var session = Session(c);
        if (await MatchBrowserAsync(c, app, proxy.Key) != proxy || c.Connection.RemoteIpAddress is not { } source)
            return Results.Text("This Browser Mode route has changed. Check the hostname and service in Web apps.", statusCode: 409);
        var origin = "https://" + c.Request.Host.ToUriComponent();
        var code = directory.IssueBrowser(app, session.Owner, session.Binding, session.Revision, origin,
            source.ToString(), session.Expires);
        if (code == null) return Results.Text("Refresh Workspace and open the app again.", statusCode: 409);
        var destination = "https://" + proxy.Host + BrowserAcceptPath;
        c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; " +
            "frame-ancestors 'none'; base-uri 'none'; form-action https://" + proxy.Host;
        c.Response.Headers["Referrer-Policy"] = "origin";
        AuditWeb(c, app.Id, "browser launch");
        return new RazorComponentResult<WorkspaceHandoff>(new { Destination = destination, Grant = code });
    }

    // Intercept only Caddy's two control requests, before cookie authentication, the
    // trusted-network shortcut or any LMS middleware that issues an admin cookie.
    internal static async Task BrowserAccessAsync(HttpContext c, RequestDelegate next)
    {
        var accepting = c.Request.Path == BrowserAcceptPath;
        if (!accepting && c.Request.Path != BrowserCheckPath) { await next(c); return; }
        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        try { await AuthorizeBrowserAsync(c, accepting); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !c.Response.HasStarted)
        {
            c.RequestServices.GetRequiredService<ILogger<WebAppDirectory>>()
                .LogWarning("Workspace browser check failed ({Reason})", ex.GetType().Name);
            c.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    private static async Task AuthorizeBrowserAsync(HttpContext c, bool accepting)
    {
        var services = c.RequestServices;
        var request = c.Request;
        var ct = c.RequestAborted;
        if (!request.IsHttps || services.GetService<WebAppDirectory>() is not { } directory ||
            c.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is not IPAddress peer || !IPAddress.IsLoopback(peer) ||
            c.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local) ||
            c.Connection.LocalPort != services.GetRequiredService<EdgeGatewayOptions>().LmsForwardAuthPort ||
            request.Host.Port is not (null or 443) ||
            c.Items[Program.OriginalRequestHostItemKey] is not HostString host || host != request.Host ||
            !IPAddress.TryParse(request.Headers["X-LMS-Browser-IP"].ToString(), out var client) ||
            (accepting ? !HttpMethods.IsPost(request.Method) || !request.HasFormContentType ||
                request.ContentLength is 0 or > 1024 : !HttpMethods.IsGet(request.Method)))
        {
            c.Response.StatusCode = 403;
            return;
        }

        if (accepting && c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()
            is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 1024;
        var secret = accepting ? (await request.ReadFormAsync(ct))["grant"].ToString() : request.Cookies[BrowserCookie];
        var address = client.ToString();
        var key = request.Headers["X-LMS-Browser-Route"].ToString();
        var grant = directory.FindBrowser(secret, host.Host, key, address,
            accepting ? request.Headers.Origin.ToString() : null);
        if (grant == null || !await CheckBrowserGrantAsync(services, grant, peer, address, ct) ||
            !directory.ConfirmBrowser(grant, secret!, address, out var cookie))
        {
            c.Response.StatusCode = 403;
            c.Response.ContentType = "text/plain; charset=utf-8";
            await c.Response.WriteAsync("Open this app from Application Workspace to start a new session.", ct);
            return;
        }
        if (cookie == null) { c.Response.StatusCode = 200; return; }
        c.Response.Cookies.Append(BrowserCookie, cookie, new CookieOptions
        {
            Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", Expires = grant.Expires
        });
        c.Response.StatusCode = StatusCodes.Status303SeeOther;
        c.Response.Headers.Location = new Uri("https://" + host.Host + grant.App.Entry).AbsoluteUri;
    }

    internal static async Task<bool> CheckBrowserGrantAsync(IServiceProvider services,
        WebAppDirectory.BrowserGrant grant, IPAddress peer, string address, CancellationToken ct)
    {
        var app = grant.App;
        if (app.Browser is not { } proxy || !IPAddress.TryParse(grant.Source, out var source)) return false;
        var host = new Uri(grant.Origin).Host;
        if (grant.Owner == Guid.Empty)
        {
            var networks = services.GetRequiredService<ITrustedNetworkAccessService>();
            if (!AllowsDirectManagement(await networks.EvaluateAsync(source, host, ct))) return false;
        }
        else if (!await RemoteDesktopAuthorizer.ValidViewerAsync(services.GetRequiredService<ISecurityUserStore>(),
            null, grant.Owner, grant.Revision, grant.Source, host, ct)) return false;
        if (app.Mode == EdgeGatewayAuthMode.TemporaryIpApproval &&
            (!source.MapToIPv6().Equals(IPAddress.Parse(address).MapToIPv6()) ||
             !await WebApprovalSource.GrantValidAsync(services, app, address, ct))) return false;
        // Re-evaluate current Edge hostname, backend, LAN and IP rules for every resource.
        var result = await services.GetRequiredService<IEdgeGatewayService>().EvaluateAuthAsync(
            new(proxy.Host, "https", "/", address, proxy.Host, peer, new(), BrowserRoute: proxy.Key), ct);
        return result.StatusCode == StatusCodes.Status200OK;
    }
}
