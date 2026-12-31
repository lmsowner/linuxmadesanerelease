// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.NativeWorkspace;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using LinuxMadeSane.Web.Workspace;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Net;

namespace LinuxMadeSane.Web.NativeWorkspace;
public static partial class Endpoints
{
    const string R=Wire.Root;
    sealed record Access(Guid Owner,string Binding,DateTimeOffset Revision,DateTimeOffset Expires);
    public static string? Origin(IConfiguration config){
        var value=config["ApplicationWorkspace:Origin"];
        if(string.IsNullOrWhiteSpace(value))return null;
        if(!Uri.TryCreate(value,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!string.IsNullOrEmpty(uri.UserInfo)||
            uri.GetLeftPart(UriPartial.Authority)!=value.TrimEnd('/'))throw new InvalidOperationException("Application Workspace needs an exact HTTPS origin.");
        return uri.GetLeftPart(UriPartial.Authority);
    }
    public static void UseApplicationAgent(this WebApplication app){
        if(Origin(app.Configuration) is not {} origin)return;
        app.UseWhen(c=>c.Request.Path==Wire.Agent,b=>{
            b.UseWebSockets();
            b.Run(c=>Transport.Agent(c,origin));
        });
    }
    static Access Session(HttpContext c)=>(Access)c.Items[typeof(Access)]!;
    static async ValueTask<object?> RequireSession(EndpointFilterInvocationContext args,EndpointFilterDelegate next){
        var failure = await AuthorizeAsync(args.HttpContext);
        if (failure is not null) return failure;
        return await next(args);
    }

    // Only the browser can use a second address. Agent handshakes and signed
    // invitations stay pinned to the configured HTTPS origin.
    internal static async ValueTask<bool> AllowsBrowserAsync(HttpContext c, string? origin)
    {
        var r = c.Request;
        if (origin == null || !r.IsHttps || WorkspaceEndpoints.OnHost(c)) return false;
        var browser = "https://" + r.Host;
        if ((c.WebSockets.IsWebSocketRequest || HttpMethods.IsPost(r.Method)) &&
            !browser.Equals(r.Headers.Origin.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
        if (origin.Equals(browser, StringComparison.OrdinalIgnoreCase)) return true;

        var configured = new Uri(origin);
        if (!configured.IdnHost.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
        if (IPAddress.TryParse(r.Host.Host.Trim('[', ']'), out _))
            return configured.Port == r.Host.Port && LanBrowserConnect.DirectListener(c) &&
                !r.Headers.ContainsKey("Forwarded") && !r.Headers.ContainsKey("X-Forwarded-For") &&
                !r.Headers.ContainsKey("X-Original-For");

        // Caddy sends the public Host to the local LMS listener. Neither a
        // forwarded hostname alone nor the proxy's trusted LAN identity suffices.
        if (r.Host.Port is not (null or 443) || !DirectLmsConnect.IsPublishedName(r.Host.Host) ||
            c.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is not IPAddress peer || !IPAddress.IsLoopback(peer) ||
            c.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local) ||
            c.Items[Program.OriginalRequestHostItemKey] is not HostString original || original != r.Host ||
            c.User.Identity?.IsAuthenticated != true || !c.User.HasClaim("lms:mfa", "true")) return false;

        var port = c.RequestServices.GetRequiredService<EdgeGatewayOptions>().LmsForwardAuthPort;
        if (c.Connection.LocalPort != port) return false;
        var routes = await c.RequestServices.GetRequiredService<IEdgeGatewayService>().ListRoutesAsync(c.RequestAborted);
        var name = DirectLmsConnect.SelectHost(routes, port, r.Host.Host);
        return name != null && routes.Any(route => route.Enabled && route.UsePublicHostHeader &&
            route.AuthMode == EdgeGatewayAuthMode.RequireMfa && route.Hostname.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // A direct LAN admission may use the host workspace. Keep it scoped here:
    // it is neither a desktop grant nor permission to publish web applications.
    internal static Guid WorkspaceOwner(HttpContext context) =>
        context.User.Identity?.IsAuthenticated != true && ManagementAccess.TrustedLan(context)
            ? Guid.Empty
            : RemoteDesktopEndpointExtensions.RequestUserId(context);

    static async Task<IResult?> AuthorizeAsync(HttpContext c){
        var r=c.Request;
        var config=c.RequestServices.GetRequiredService<IConfiguration>();
        var origin=Origin(config);
        c.Response.Headers.CacheControl="no-store";
        c.Response.Headers["Referrer-Policy"]="same-origin";
        c.Response.Headers.XContentTypeOptions="nosniff";
        c.Response.Headers.ContentSecurityPolicy="frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'";
        if (!await AllowsBrowserAsync(c, origin)) return Results.StatusCode(403);
        Guid id;
        try { id = WorkspaceOwner(c); }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }

        DateTimeOffset revision = default;
        DateTimeOffset expires;
        if (id == Guid.Empty)
        {
            if (HttpMethods.IsGet(r.Method) && (IsLauncher(r.Path) || r.Path == Download))
                RemoteDesktopEndpointExtensions.EnsureDesktopBinding(c);
            else if (string.IsNullOrEmpty(r.Cookies[RemoteDesktopEndpointExtensions.DesktopBindingCookie]))
                return Results.Unauthorized();
            expires = DateTimeOffset.UtcNow.Add(RemoteDesktopEndpointExtensions.TrustedDesktopLifetime);
        }
        else
        {
            var auth = await c.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (!auth.Succeeded || !Guid.TryParse(auth.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var account)
                || account != id || c.Items[typeof(Program.BrowserSessionWindow)] is not Program.BrowserSessionWindow ttl
                || ttl.ExpiresUtc <= DateTimeOffset.UtcNow) return Results.Unauthorized();
            var user = await c.RequestServices.GetRequiredService<ISecurityUserStore>().GetAsync(id,c.RequestAborted);
            if (user?.IsEnabled != true) return Results.StatusCode(403);
            revision = user.UpdatedAtUtc;
            expires = ttl.ExpiresUtc;
        }
        if(HttpMethods.IsPost(r.Method)){
            try{await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c);}
            catch(AntiforgeryValidationException){return Results.StatusCode(403);}
        }
        c.Items[typeof(Access)]=new Access(id,RemoteDesktopEndpointExtensions.CookieBinding(c),revision,expires);
        return null;
    }

    internal const string Client = "ApplicationWorkspace-win-x64.zip";
    const string Download = R + "/client/" + Client;
    internal static bool IsLauncher(PathString path) => path == R || path == R + "/";
    internal static LauncherData Launcher(HttpContext c) => (LauncherData)c.Items[typeof(LauncherData)]!;

    // With nosniff an empty response without a media type can become a file on phones.
    internal static IResult LauncherError(int status) => Results.Text(status switch
    {
        401 => "Your LMS session has ended. Sign in again to open Application Workspace.",
        403 => "Application Workspace is unavailable at this address. Open it using the HTTPS address configured for Workspace.",
        404 => "Application Workspace is not enabled on this LMS server.",
        _ => "Open Application Workspace from the LMS menu."
    }, "text/plain", Encoding.UTF8, status);

    public static void MapApplicationWorkspace(this WebApplication app){
        var origin = Origin(app.Configuration);
        var assets = Path.Combine(app.Environment.ContentRootPath, "Resources", "ApplicationWorkspace");
        var client = Path.Combine(assets, Client);

        // Authorize the routed LMS page before the layout starts the response.
        // Keep the request-specific data out of interactive component parameters.
        app.Use(async (c, next) => {
            if (!IsLauncher(c.Request.Path)) { await next(c); return; }
            if (origin is null) { await LauncherError(404).ExecuteAsync(c); return; }
            if (!HttpMethods.IsGet(c.Request.Method)) { await LauncherError(405).ExecuteAsync(c); return; }
            if (await AuthorizeAsync(c) is { } failure)
            {
                await LauncherError((failure as IStatusCodeHttpResult)?.StatusCode ?? 403).ExecuteAsync(c);
                return;
            }
            // The routed Blazor document uses <base href="/">, including during
            // enhanced navigation away from Workspace. Keep proxy documents isolated.
            c.Response.Headers.ContentSecurityPolicy =
                "frame-ancestors 'none'; base-uri 'self'; object-src 'none'; form-action 'self'";
            var access = Session(c);
            var registry = c.RequestServices.GetRequiredService<ApplicationDirectory>();
            var store = c.RequestServices.GetRequiredService<IRemoteDesktopConnectionStore>();
            var desktops = (await store.ListAsync(access.Owner, c.RequestAborted))
                .Where(x => x.OwnerUserId == access.Owner && x.Protocol == RemoteDesktopProtocol.Rdp && !x.Options.ManagedLmsDesktop && !x.Options.ReadOnly)
                .Select(x => new DesktopChoice(x.Id, x.Name, x.Hostname)).ToArray();
            var manage = c.Request.Query.ContainsKey("manage");
            var hosts = registry.List(access.Owner);
            c.Items[typeof(LauncherData)] = new LauncherData(manage, hosts,
                registry.Candidates(access.Owner, access.Binding), desktops, File.Exists(client) ? Download : null,
                AddHost: manage && c.Request.Query.ContainsKey("add"))
            {
                Web = await WebLauncherAsync(c, !manage && c.Request.Query.ContainsKey("web"))
            };
            await next(c);
        });
        if (origin is null) return;
        var group=app.MapGroup(R).AddEndpointFilter(RequireSession);
        if (app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(WebAppDirectory))) MapWebApps(group);
        group.MapGet("/client/" + Client, IResult () => File.Exists(client)
            ? Results.File(client, "application/zip", Client, enableRangeProcessing: true)
            : Results.NotFound());
        group.MapGet("/windows", (HttpContext c, ApplicationDirectory registry) => {
            var a = Session(c);
            return Results.Json(registry.Windows(a.Owner, a.Binding, a.Revision));
        });
        group.MapGet("/status",(HttpContext c,ApplicationDirectory registry)=>{
            var a=Session(c);
            return Results.Json(new{windows=registry.Windows(a.Owner,a.Binding,a.Revision),hosts=registry.List(a.Owner).Select(h=>new{h.Id,h.Shared,h.State,h.Error,h.ClientBuild,h.PendingBuild,
                items=h.Apps.Select(x=>new{x.App.Id,x.App.Running,x.App.CanElevate,x.App.CloseKey,available=x.App.Kind!="Unavailable" && x.App.Restriction==null})}),pending=registry.Candidates(a.Owner,a.Binding)});
        });
        group.MapPost("/pair",async Task<IResult>(HttpContext c,ApplicationDirectory registry,LocalInstanceIdentityService identity,IRemoteDesktopConnectionStore store)=>{
            var a=Session(c);var form=await c.Request.ReadFormAsync();
            Guid? desktop=null;
            if(!string.IsNullOrEmpty(form["desktop"])){
                if(!Guid.TryParse(form["desktop"],out var id)||await store.GetAsync(id,c.RequestAborted) is not {} saved||
                   saved.OwnerUserId!=a.Owner||saved.Protocol!=RemoteDesktopProtocol.Rdp||saved.Options.ManagedLmsDesktop)return Results.StatusCode(403);
                desktop=id;
            }
            var ce=await identity.GetOrCreateAsync(c.RequestAborted);
            var secret=Wire.Random();
            Guid host;
            try{host=registry.Invite(a.Owner,a.Binding,desktop,secret);}
            catch(InvalidOperationException){return Results.StatusCode(429);}
            var invitation=new Invitation(origin,host,ce.PublicKey,secret,app.Configuration["ApplicationWorkspace:CertificateSha256"]);
            return Results.Json(new{code=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(invitation)),host,instance=Wire.Fingerprint(ce.PublicKey),invitation.Certificate});
        });
        group.MapPost("/action",async Task<IResult>(HttpContext c,ApplicationDirectory registry)=>{
            var a=Session(c);var form=await c.Request.ReadFormAsync();
            if(!Guid.TryParse(form["host"],out var id))return Results.BadRequest();
            var action=form["op"].ToString();var item=form["item"].ToString();
            bool resume=action=="resume";
            if((resume || action=="open" && form["asAdmin"]!="true" && form["codec"].ToString() is ("stock" or "patched" or "png") && !string.IsNullOrEmpty(item))
                && registry.Resumable(a.Owner,id,resume?null:item) is {} agent){
                if(!await SessionResume.ResumeAsync(c,registry,agent,a.Owner,a.Binding,a.Revision,a.Expires,resume?null:item))
                    return Results.Text("Windows did not resume. Check the linked account in Hosts and try again.",statusCode:409);
                if(resume)return Results.Redirect(R+(form["manage"]=="true"?"?manage":""));
            }
            if(action=="force-close"){
                if(Guid.TryParse(form["instance"],out var key)&&registry.ForceClose(a.Owner,id,item,key) is {} pending){
                    try{
                        if(await pending.WaitAsync(TimeSpan.FromSeconds(7),c.RequestAborted))return Results.Redirect(R);
                    }catch(TimeoutException){}
                }
                return Results.Text("Could not verify closure. Refresh Workspace and check the application.",statusCode:409);
            }
            if(action=="open"){
                var visit=registry.Open(a.Owner,a.Binding,a.Revision,a.Expires,id,item,form["codec"].ToString(),form["asAdmin"]=="true");
                if(visit==null)return Results.Text("The application is unavailable. Refresh the host or check its session.",statusCode:409);
                return Results.Redirect($"{R}/viewer/{visit.Id}");
            }
            bool ok=action=="approve"?registry.Approve(a.Owner,a.Binding,id,item):registry.Change(a.Owner,id,action,item);
            if(!ok)return Results.Text("Access or host state changed. Refresh Application Workspace.",statusCode:409);
            return Results.Redirect(R+(action=="favourite"?"":"?manage"));
        });
        group.MapGet("/viewer/{id:guid}",async Task<IResult>(Guid id,HttpContext c,ApplicationDirectory registry,IAntiforgery antiforgery)=>{
            var a=Session(c);
            if(registry.Get(id,a.Owner,a.Binding,a.Revision) is not {} visit)return Results.NotFound();
            var token=WebUtility.HtmlEncode(antiforgery.GetAndStoreTokens(c).RequestToken);
            var html=await File.ReadAllTextAsync(Path.Combine(assets,"index.html"));
            var window = registry.Describe(visit);
            var metadata = $"<meta name='ce-view' data-admin='{(visit.AsAdmin ? 1 : 0)}' data-codec='{visit.Codec}' data-target='{window.Target}' " +
                $"data-label='{WebUtility.HtmlEncode(window.Name)}' data-machine='{WebUtility.HtmlEncode(window.Machine)}' content='{token}'>" +
                "<script src='/scripts/theme.js'></script><link rel='stylesheet' href='/styles/theme.css'>" +
                "<link rel='stylesheet' href='/styles/ui.css'><script defer src='/scripts/application-windows.js'></script>";
            return Results.Content(html.Replace("<title>", metadata + "<title>"), "text/html");
        });
        group.MapGet("/viewer/{file}",IResult(string file)=>file is "viewer.js" or "guac.js" or "worker.js" or "audio.js"?
            Results.File(Path.Combine(assets,file),"text/javascript"):Results.NotFound());
        group.MapPost("/viewer/{id:guid}/ticket",IResult(Guid id,HttpContext c,ApplicationDirectory registry)=>{
            var a=Session(c);
            var visit=registry.Get(id,a.Owner,a.Binding,a.Revision);
            if(visit==null)return Results.NotFound();
            return registry.Issue(visit) is {} value?Results.Text(value):Results.Conflict();
        });
        group.MapMethods("/viewer/{id:guid}/socket", [HttpMethods.Get, HttpMethods.Connect],async Task<IResult>(Guid id,HttpContext c,ApplicationDirectory registry)=>{
            var a=Session(c);
            if(registry.Get(id,a.Owner,a.Binding,a.Revision) is not {} visit)return Results.NotFound();
            await Transport.Browser(c,registry,visit);
            return Results.Empty;
        });
    }
}
public record DesktopChoice(Guid Id,string Name,string Hostname);

public sealed record LauncherData(bool Manage, HostCard[] Hosts, Candidate[] Candidates, DesktopChoice[] Desktops,
    string? WindowsClient, bool AddHost = false)
{
    internal WebLauncher Web { get; init; } = new();
}
