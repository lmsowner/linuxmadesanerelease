// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.NativeWorkspace;
using LinuxMadeSane.Web.Components.Workspace;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using Microsoft.AspNetCore.Http.HttpResults;

namespace LinuxMadeSane.Web.NativeWorkspace;

// Rendered only after Workspace authorizes management. Contains no credential or browser ticket.
public sealed record WebPickerAccess(Guid Owner, DateTimeOffset Revision, DateTimeOffset Expires,
    string? Address, string Host, int[] ReservedPorts);

internal sealed record WebLauncher
{
    public bool Manage { get; init; }
    public bool CanPublish { get; init; }
    public bool Installed { get; init; }
    public bool ChooseApprover { get; init; }
    public IReadOnlyDictionary<Guid, string> Approvers { get; init; } = new Dictionary<Guid, string>();
    public WebPublication[] Apps { get; init; } = [];
    public BrowserProxy[] Proxies { get; init; } = [];
    public WebPickerAccess? Picker { get; init; }
    public string? Error { get; init; }
}

public static partial class Endpoints
{
    private static readonly object DirectNetworkAccess = new();

    // A display preference only. Keep it separate from short-lived grants and tickets.
    internal static string WebWindowSizeKey(HttpContext c, Guid app) =>
        "lms.workspace.size." + Wire.Hash($"{Session(c).Owner:N}/{app:N}");

    internal static bool AllowsDirectManagement(TrustedNetworkAccessResult rule) =>
        rule is { IsTrusted: true, IsAllowed: true, IsTrustedAccessEnabled: true, IsAuthenticationEnabled: false, RequiresAuthentication: false };

    // Record the original rule before overrides. Require final direct LAN admission as well.
    internal static void RecordDirectNetworkAccess(HttpContext c, TrustedNetworkAccessResult rule)
    {
        if (AllowsDirectManagement(rule) &&
            LanBrowserConnect.DirectListener(c) && !c.Request.Headers.ContainsKey("Forwarded") &&
            !c.Request.Headers.ContainsKey("X-Forwarded-For") && !c.Request.Headers.ContainsKey("X-Original-For") &&
            !c.Request.Cookies.ContainsKey(RemoteLmsTunnelAccessService.CookieName))
            c.Items[DirectNetworkAccess] = true;
    }

    internal static bool HasDirectNetworkAccess(HttpContext c) =>
        c.Items[DirectNetworkAccess] is true && ManagementAccess.TrustedLan(c) &&
        !ManagementAccess.Delegated(c) && !ManagementAccess.ExplicitSession(c);

    private static bool CanPublish(HttpContext c) =>
        HasDirectNetworkAccess(c) ||
        Session(c).Owner != Guid.Empty && EdgeGatewayService.IsMfaOrPasskeySatisfied(c.User);

    private static async Task<WebChoice[]> ChoicesAsync(HttpContext c)
    {
        var discovered = await c.RequestServices.GetRequiredService<ILocalHttpServiceDiscoveryService>()
            .GetCachedAsync(c.RequestAborted);
        return WebOrigin.Choices(discovered, ReservedPorts(c)).ToArray();
    }

    private static async Task<bool> EligibleEventServiceAsync(HttpContext c, WebOrigin service, CancellationToken ct)
    {
        var ip = IPAddress.Parse(service.Target);
        var local = IPAddress.IsLoopback(ip) || NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip));
        var services = await c.RequestServices.GetRequiredService<ILocalHttpServiceDiscoveryService>().GetCachedAsync(ct);
        return service.EligibleEventService(services, ReservedPorts(c), local);
    }

    private static int[] ReservedPorts(HttpContext c) =>
        [c.RequestServices.GetRequiredService<EdgeGatewayOptions>().LmsForwardAuthPort,
         new Uri(Origin(c.RequestServices.GetRequiredService<IConfiguration>())!).Port];

    // Gateway hostnames are optional. A route-store error must never select an
    // alternative for an existing dedicated launch, whose own check stays strict.
    private static async Task<BrowserProxy[]> OptionalProxiesAsync(HttpContext c)
    {
        try { return await BrowserProxiesAsync(c); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !c.RequestAborted.IsCancellationRequested)
        {
            c.RequestServices.GetRequiredService<ILogger<WebAppDirectory>>().LogWarning(
                "Workspace dedicated hostnames unavailable ({Reason})", ex.GetType().Name);
            return [];
        }
    }

    private static async Task<WebLauncher> WebLauncherAsync(HttpContext c, bool manage)
    {
        var result = new WebLauncher { Manage = manage, CanPublish = CanPublish(c) };
        try
        {
            if (c.Request.Query.ContainsKey("manage") || c.RequestServices.GetService<WebAppDirectory>() is not { } apps)
                return result;
            result = result with { Apps = apps.List() };
            if (manage || result.Apps.Length != 0)
                result = result with { Installed = c.RequestServices.GetRequiredService<WebWindow>().Installed };
            if (manage && result.CanPublish)
            {
                var access = Session(c);
                result = result with { Proxies = await OptionalProxiesAsync(c), Picker = new(access.Owner, access.Revision, access.Expires,
                    c.Connection.RemoteIpAddress?.ToString(), c.Request.Host.Host, ReservedPorts(c)) };
                if (access.Owner == Guid.Empty)
                {
                    var users = await c.RequestServices.GetRequiredService<ISecurityUserStore>().ListAsync(c.RequestAborted);
                    result = result with
                    {
                        ChooseApprover = true,
                        Approvers = users.Where(WebApprovalSource.CanApprove).OrderBy(u => u.Email)
                            .ToDictionary(u => u.Id, u => u.Email)
                    };
                }
            }
            return result;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            c.RequestServices.GetRequiredService<ILogger<WebAppDirectory>>().LogWarning(
                "Web app catalogue unavailable ({Reason})", e.GetType().Name);
            return result with { Error = "Web apps could not be loaded. Refresh to try again." };
        }
    }

    private static void MapWebApps(RouteGroupBuilder group)
    {
        var web = group.MapGroup("/web");
        web.MapGet("/frame", WebProxyWindow.Frame);
        web.MapPost("/discover", async Task<IResult> (HttpContext c, HttpServiceDiscoveryCoordinator discovery) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            var request = new LocalHttpServiceDiscoveryRequest(true, form.ContainsKey("lan"),
                form.ContainsKey("tailnet"), form.ContainsKey("docker"));
            return discovery.TryStartScan(request) ? Results.Accepted() : Results.Conflict();
        });
        web.MapGet("/discovery", IResult (HttpContext c, HttpServiceDiscoveryCoordinator discovery) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var status = discovery.GetStatus();
            return Results.Json(new { status.IsActive, status.ProbedCount, status.TotalProbeCount, failed = status.Error.Length > 0 });
        });
        web.MapPost("/publish", async Task<IResult> (HttpContext c, WebAppDirectory directory) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            var item = WebPublication.Create(Session(c).Owner, await ChoicesAsync(c), form["source"].ToString(),
                form["name"].ToString(), form["entry"].ToString(), form["policy"].ToString(), form.Keys.Where(k => k.StartsWith("also-", StringComparison.Ordinal)).Select(k => k[5..]));
            if (item == null) return Results.Text("Check the selected service, name and entry path. Refresh if discovery has changed.", statusCode: 400);
            if (item.Mode == EdgeGatewayAuthMode.TemporaryIpApproval && item.Publisher == Guid.Empty)
            {
                if (!Guid.TryParse(form["approver"], out var approver) ||
                    await c.RequestServices.GetRequiredService<ISecurityUserStore>().GetAsync(approver, c.RequestAborted) is not { } user ||
                    !WebApprovalSource.CanApprove(user))
                    return Results.Text("Choose an enabled LMS account to receive IP approval requests.", statusCode: 400);
                item = item with { ApprovalUserId = approver };
            }
            if (form["browser"].ToString() == "local")
            {
                if (!item.CanProxy(ReservedPorts(c))) return InvalidTarget();
                item = item with { LocalProxy = true };
            }
            else if (form["browser"].ToString() is { Length: > 0 } key)
            {
                if (await MatchBrowserAsync(c, item, key) is not { } proxy) return InvalidProxy();
                item = item with { Browser = proxy };
            }
            if (!directory.Change(item, false)) return Results.Text("Choose a unique name and an unused route, or remove an unused web app.", statusCode: 409);
            AuditWeb(c, item.Id, "published");
            return Results.NoContent();
        });
        static IResult InvalidTarget() => Results.Text("Browser Mode requires a private service outside the LMS management ports.", statusCode: 400);
        static IResult InvalidProxy() => Results.Text("Choose a matching Application Workspace route. For additional services use the LMS address.", statusCode: 400);

        // Check on demand so a newly configured route is usable without reloading the launcher.
        web.MapGet("/{id:guid}/mode", async Task<IResult> (Guid id, HttpContext c, WebAppDirectory directory, WebWindow window) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var apps = directory.List();
            if (apps.FirstOrDefault(x => x.Id == id) is not { } app) return Results.NotFound();
            if (app.OpeningKey != null)
                return window.Installed ? Results.Json(new { previous = app.OpeningKey, key = "" }) :
                    Results.Json(new { message = "Compatibility Mode needs Docker. Check Docker entries on this server.", setup = "/home-lab/apps" });
            if (!app.CanProxy(ReservedPorts(c))) return InvalidTarget();
            var matches = app.Additional.Length == 0
                ? (await OptionalProxiesAsync(c)).Where(p => p.Target == BrowserProxy.TargetKey(app.Origin)
                    && !apps.Any(other => other.Browser?.Host == p.Host)).ToArray()
                : [];
            var route = matches.Length == 1 ? matches[0] : null;
            return Results.Json(new { previous = "", key = "local", route = route?.Key, host = route?.Host,
                setup = matches.Length == 0 && app.Additional.Length == 0 ? directory.DraftLink(id) : null });
        });
        web.MapPost("/{id:guid}/mode", async Task<IResult> (Guid id, HttpContext c, WebAppDirectory directory, WebWindow window) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            if (directory.List().FirstOrDefault(x => x.Id == id) is not { } item) return Results.NotFound();
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            if (form["browser"].Count != 1 || form["previous"].Count != 1 || form["previous"].ToString() != (item.OpeningKey ?? ""))
                return Results.Text("This app changed. Refresh before saving.", statusCode: 409);
            var key = form["browser"].ToString();
            var local = key == "local";
            if (local && !item.CanProxy(ReservedPorts(c))) return InvalidTarget();
            BrowserProxy? proxy = null;
            if (!local && key.Length != 0)
            {
                proxy = await MatchBrowserAsync(c, item, key);
                if (proxy == null) return InvalidProxy();
            }
            if (key.Length == 0 && !window.Installed) return Results.Text("Compatibility Mode needs Docker. Check Docker entries on this server.", statusCode: 409);
            if (key == (item.OpeningKey ?? "")) return Results.NoContent();
            if (!directory.SetBrowser(item, proxy, local))
                return Results.Text("Refresh and select an unused Browser Mode route.", statusCode: 409);
            AuditWeb(c, id, key.Length == 0 ? "switched to Compatibility Mode" : "switched to Browser Mode");
            return Results.NoContent();
        });
        web.MapPost("/{id:guid}/event-service", async Task<IResult> (Guid id, HttpContext c, WebAppDirectory directory) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var a = Session(c);
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            var secret = form["offer"].ToString();
            if (directory.List().FirstOrDefault(x => x.Id == id) is not { } app ||
                !app.AcceptsSession(c.User) ||
                !await WebApprovalSource.GrantValidAsync(c.RequestServices, app, c.Connection.RemoteIpAddress?.ToString(), c.RequestAborted) ||
                directory.PendingService(app, a.Binding, a.Revision, secret) is not { } service ||
                app.EventService(service.Uri, ReservedPorts(c)) != service ||
                !await EligibleEventServiceAsync(c, service, c.RequestAborted) ||
                !directory.AllowService(app, a.Binding, a.Revision, secret, service))
                return Results.Conflict();
            AuditWeb(c, id, "allowed an additional service for live updates");
            return Results.NoContent();
        });
        web.MapPost("/{id:guid}/remove-service", async Task<IResult> (Guid id, HttpContext c, WebAppDirectory directory) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            if (directory.List().FirstOrDefault(x => x.Id == id) is not { } app ||
                !directory.RemoveService(app, form["service"].ToString())) return Results.NotFound();
            AuditWeb(c, id, "removed an additional service");
            return Results.NoContent();
        });
        web.MapPost("/{id:guid}/remove", IResult (Guid id, HttpContext c, WebAppDirectory directory) =>
        {
            if (!CanPublish(c)) return Results.StatusCode(403);
            if (directory.List().FirstOrDefault(x => x.Id == id) is not { } item || !directory.Change(item, true))
                return Results.NotFound();
            AuditWeb(c, id, "unpublished");
            return Results.NoContent();
        });
        web.MapPost("/{id:guid}/open", async Task<IResult> (Guid id, HttpContext c, WebAppDirectory directory, WebWindow browser) =>
        {
            var a = Session(c);
            if (directory.List().FirstOrDefault(x => x.Id == id) is not { } item)
                return Results.Text("This web app is no longer published.", statusCode: 404);
            if (!item.AcceptsSession(c.User))
            {
                AuditWeb(c, id, "sign-in required");
                return Results.Redirect("/login?returnUrl=%2Fapplication-workspace");
            }
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            if (form.TryGetValue("opening", out var expected) &&
                expected.ToString() != item.OpeningMode)
                return Results.Text("The opening mode changed. Refresh Workspace and open the app again.", statusCode: 409);
            if (item.Mode == EdgeGatewayAuthMode.TemporaryIpApproval &&
                await WebApprovalSource.CheckAsync(c, item) is { } pending)
            {
                AuditWeb(c, id, "IP approval required");
                return Results.Text(pending, statusCode: 403);
            }
            if (item.Browser is { } proxy) return await LaunchBrowserAsync(c, directory, item, proxy);
            if (item.LocalProxy && !item.CanProxy(ReservedPorts(c))) return InvalidTarget();
            if (!item.LocalProxy && !browser.Installed) return Results.Text("Compatibility Mode needs Docker. Check Docker entries on this server.", statusCode: 503);
            var ticket = directory.Issue(item, a.Binding, a.Revision);
            if (ticket == null) return Results.Text("Wait a moment and open the web app again.", statusCode: 409);
            c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self'; connect-src 'self' wss://" +
                c.Request.Host + $"; frame-ancestors 'none'; form-action https://{c.Request.Host}/application-workspace/web/{id}/open; base-uri 'none'";
            if (item.LocalProxy)
            {
                c.Response.Headers["Referrer-Policy"] = "no-referrer";
                c.Response.Headers.ContentSecurityPolicy = WebProxyWindow.ShellPolicy(c.Request.Host);
                return new RazorComponentResult<WebProxyViewer>(new { Id = id, Ticket = ticket, Name = item.Name });
            }
            // Chromium sends Origin: null on a form POST under no-referrer. Keep
            // the same-origin launch check intact when reopening after approval.
            c.Response.Headers["Referrer-Policy"] = "same-origin";
            return new RazorComponentResult<WebAppViewer>(new
            {
                Id = id, Ticket = ticket, Name = item.Name, Origin = item.Origin.Address, SizeKey = WebWindowSizeKey(c, id)
            });
        });
        web.MapMethods("/{id:guid}/socket", [HttpMethods.Get, HttpMethods.Connect], OpenWebSocketAsync);
    }

    private static void AuditWeb(HttpContext c, Guid id, string action) =>
        c.RequestServices.GetRequiredService<ILogger<WebAppDirectory>>().LogInformation(
            "Workspace web app {WebAppId} {Action} by {Viewer}", id, action, Session(c).Owner);

    private static async Task<IResult> OpenWebSocketAsync(Guid id, HttpContext c, WebAppDirectory directory, WebWindow browser)
    {
        var a = Session(c);
        if (!c.WebSockets.IsWebSocketRequest || c.WebSockets.WebSocketRequestedProtocols is not ["lms-web", var ticket] ||
            ticket.Length != 64 || directory.List().FirstOrDefault(x => x.Id == id) is not { } app || !app.AcceptsSession(c.User) ||
            !await WebApprovalSource.GrantValidAsync(c.RequestServices, app, c.Connection.RemoteIpAddress?.ToString(), c.RequestAborted) ||
            app.LocalProxy && !app.CanProxy(ReservedPorts(c)) ||
            directory.Redeem(id, a.Binding, a.Revision, ticket, c.Connection.RemoteIpAddress?.ToString(), c.Request.Host.Host)
                is not { } window) return Results.StatusCode(403);

        var parked = false;
        try
        {
            using var socket = await c.WebSockets.AcceptWebSocketAsync("lms-web");
            var shutdown = c.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, window.Stop.Token, shutdown);
            if (a.Expires < window.Deadline) window.Deadline = a.Expires;
            var remaining = window.Deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return Results.Empty;
            stop.CancelAfter(remaining < TimeSpan.FromMinutes(60) ? remaining : TimeSpan.FromMinutes(60));
            var ct = stop.Token;
            var authorized = ViewerCheck(c.RequestServices.GetRequiredService<IServiceScopeFactory>(), a, window);
            async Task CheckAccess()
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(4000, ct);
                        if (!await authorized(ct))
                        {
                            await window.Stop.CancelAsync();
                            break;
                        }
                    }
                }
                finally { await stop.CancelAsync(); }
            }
            c.RequestServices.GetService<NotificationEvents>()?.Count(Notice.WorkspaceOpened);
            AuditWeb(c, id, window.Browser == null ? "opened" : "resumed");
            var monitor = CheckAccess();
            try
            {
                if (window.App.LocalProxy) await WebProxyWindow.RunAsync(window.App, socket, ct);
                else
                {
                    var publisher = CanPublish(c);
                    async Task<string?> OfferAsync(WebOrigin service, CancellationToken token)
                    {
                        if (!publisher || !await EligibleEventServiceAsync(c, service, token)) return null;
                        return directory.OfferService(window, service);
                    }
                    window.Browser ??= browser.CreateSession();
                    if (await window.Browser.RunAsync(window.App, socket, ReservedPorts(c), OfferAsync, ct))
                        parked = directory.Park(window, authorized, shutdown);
                }
            }
            finally
            {
                await stop.CancelAsync();
                try { await monitor; } catch (OperationCanceledException) { }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (e is not (OperationCanceledException or WebSocketException))
            {
                c.RequestServices.GetService<NotificationEvents>()?.Count(Notice.WorkspaceFailed);
                AuditWeb(c, id, $"ended ({e.GetType().Name})");
            }
        }
        finally
        {
            if (!parked)
            {
                directory.End(window);
                if (window.Browser != null) await window.Browser.DisposeAsync();
            }
            c.RequestServices.GetService<NotificationEvents>()?.Count(Notice.WorkspaceClosed);
            AuditWeb(c, id, parked ? "detached" : "closed");
        }
        return Results.Empty;
    }

    private static Func<CancellationToken, Task<bool>> ViewerCheck(IServiceScopeFactory factory, Access a, WebAppDirectory.Window window)
        => async ct =>
        {
            await using var scope = factory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await WebApprovalSource.GrantValidAsync(services, window.App, window.ClientAddress, ct) &&
                await RemoteDesktopAuthorizer.ValidViewerAsync(services.GetRequiredService<ISecurityUserStore>(),
                    services.GetService<ITrustedNetworkAccessService>(), a.Owner, a.Revision, window.ClientAddress, window.ClientHost!, ct);
        };
}
