// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Web.Components.Workspace;
using LinuxMadeSane.Web.Components.Ui;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Web.Workspace;

internal static class WorkspaceEndpoints
{
    private const string Scheme = WorkspaceAccess.Scheme;
    private const string AcceptPath = "/_lms/workspace/accept";
    private static readonly HashSet<string> Assets = new(StringComparer.Ordinal)
    {
        "/app.css", "/LinuxMadeSane.Web.styles.css", "/styles/consumer-workspace.css", "/styles/theme.css", "/styles/ui.css", "/styles/remote-desktop.css", "/scripts/theme.js",
        "/scripts/remote-desktop-disconnected.js", "/scripts/remote-desktop-viewer.js", "/scripts/remote-desktop-clipboard.js", "/scripts/remote-desktop-launch.js",
        "/scripts/consumer-workspace.js", "/scripts/passkeys.js", "/favicon.png"
    };
    internal static void AddWorkspace(this IServiceCollection services)
    {
        services.AddScoped<WorkspaceAccess>();
        services.AddKeyedScoped<PasskeyAuthenticationService>(Scheme, (sp, _) =>
            new(sp.GetRequiredKeyedService<ISecurityUserStore>(Scheme), sp.GetRequiredKeyedService<ISecurityPasskeyStore>(Scheme),
                sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), sp.GetRequiredService<ILogger<PasskeyAuthenticationService>>(), Scheme));
        services.AddAuthentication().AddCookie(Scheme, o =>
        {
            o.Cookie.Name = "__Host-lms-workspace";
            o.Cookie.Path = "/";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.None; // Preserve concurrent resource sessions on Portal top-level POST handoffs.
            o.SlidingExpiration = false;
            o.Events.OnValidatePrincipal = async ctx =>
            {
                var access = ctx.HttpContext.RequestServices.GetRequiredService<WorkspaceAccess>();
                if (ctx.Principal is null || !await access.ValidAsync(WorkspaceAccess.Session(ctx.Principal),
                        WorkspaceAccess.Subject(ctx.Principal), ctx.HttpContext.RequestAborted)) ctx.RejectPrincipal();
            };
        });
    }
    internal sealed class ConsumerEndpoint;
    internal static bool OnHost(HttpContext c) => c.Items.ContainsKey(typeof(WorkspaceEndpoints));
    internal static async Task IsolateAsync(HttpContext c, RequestDelegate next)
    {
        var origin = WorkspaceAccess.Origin(c.RequestServices.GetRequiredService<IConfiguration>());
        var path = c.Request.Path;
        if (origin == null || !string.Equals(origin.Host.TrimEnd('.'), c.Request.Host.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWithSegments("/apps")) { c.Response.StatusCode = 404; return; }
            await next(c); return;
        }
        if (!WorkspaceAccess.MatchesOrigin(c.Request, origin)) { c.Response.StatusCode = 403; return; }
        // This origin is reserved. No trusted-network, SSH-tunnel, Blazor admin
        // circuit or anonymous setup exception is allowed to select its surface.
        c.Items[typeof(WorkspaceEndpoints)] = true;
        if (path == "/") { c.Response.Redirect("/apps"); return; }
        if (!(c.GetEndpoint()?.Metadata.GetMetadata<ConsumerEndpoint>() != null || Assets.Contains(path.Value ?? "")))
        { c.Response.StatusCode = 404; return; }
        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers["Referrer-Policy"] = "same-origin";
        c.Response.Headers.XContentTypeOptions = "nosniff";
        c.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'self'; base-uri 'none'; object-src 'none'";
        if (path != "/apps/from-portal" && path.StartsWithSegments("/apps") && !HttpMethods.IsGet(c.Request.Method) &&
            !string.Equals(c.Request.Headers.Origin.ToString(), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        { c.Response.StatusCode = 403; return; }
        await next(c);
    }
    internal static async Task SetPrincipalAsync(HttpContext c, RequestDelegate next)
    {
        if (OnHost(c))
        {
            var result = await c.AuthenticateAsync(Scheme);
            c.User = result.Succeeded ? result.Principal! : new ClaimsPrincipal(new ClaimsIdentity());
            if (c.Request.Path.StartsWithSegments("/remote-desktop") && !result.Succeeded)
            { c.Response.StatusCode = 401; return; }
        }
        await next(c);
    }
    internal static void MapWorkspace(this WebApplication app)
    {
        var group = app.MapGroup("/apps").WithMetadata(new ConsumerEndpoint());
        group.MapGet("", async (HttpContext c, WorkspaceAccess access, WorkspaceDbContext db) =>
        {
            var user = WorkspaceAccess.Subject(c.User);
            if (access.Federated(c.User)) return new RazorComponentResult<WorkspaceLauncher>(new { PortalSession = true });
            var rows = user == Guid.Empty ? [] : await access.Assigned(user).OrderBy(r => r.Category).ThenBy(r => r.Name).ToArrayAsync(c.RequestAborted);
            var visits = user == Guid.Empty ? [] : await db.Visits.AsNoTracking().Where(v => v.UserId == user).ToArrayAsync(c.RequestAborted);
            if (user != Guid.Empty) await access.TouchAsync(WorkspaceAccess.Session(c.User), c.RequestAborted);
            return new RazorComponentResult<WorkspaceLauncher>(new { SignedIn = user != Guid.Empty, Resources = rows,
                Visits = visits, Error = c.Request.Query["error"] == "signin" ? "Sign-in failed. Check your email and authenticator code." : c.Request.Query["error"] == "reauth" ? "Sign in again to open this resource." : "" });
        });
        group.MapPost("/otp", async Task<IResult> (HttpContext c, IAntiforgery csrf, ISecretStore secrets) =>
        {
            if (!await csrf.IsRequestValidAsync(c)) return Results.BadRequest();
            var form = await c.Request.ReadFormAsync();
            var auth = new SecurityAuthenticationService(c.RequestServices.GetRequiredKeyedService<ISecurityUserStore>(Scheme), secrets);
            var db = c.RequestServices.GetRequiredService<WorkspaceDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(c.RequestAborted);
            var result = await auth.ValidateDomainOtpAsync(form["email"].ToString(), form["otp"].ToString(), c.Request.Host.Host, c.RequestAborted);
            if (!result.Succeeded || result.UserId is not Guid id) return Results.Redirect("/apps?error=signin");
            if (result.VerifiedOtpStep is not long step || await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO workspace_otp_steps (UserId,Step) VALUES ({id},{step})
                    ON CONFLICT(UserId) DO UPDATE SET Step=excluded.Step WHERE Step<excluded.Step
                    """,c.RequestAborted) != 1) return Results.Redirect("/apps?error=signin");
            await SignInAsync(c, id, result.Email!, "otp");
            await tx.CommitAsync(c.RequestAborted);
            return Results.Redirect("/apps");
        }).RequireRateLimiting("lms-auth-verify");
        group.MapPost("/passkey/{operation}/options", async Task<IResult> (string operation, HttpContext c) =>
        {
            var keys = c.RequestServices.GetRequiredKeyedService<PasskeyAuthenticationService>(Scheme);
            if (operation == "login") return Program.BuildPasskeyOptionsResponse(await keys.BuildLoginOptionsAsync(c.Request, c.RequestAborted));
            if (operation != "enrol" || !c.User.Identity!.IsAuthenticated || c.User.HasClaim("lms:workspace-source", "portal")) return Results.Unauthorized();
            return Program.BuildPasskeyOptionsResponse(await keys.BuildAuthenticatedRegistrationOptionsAsync(c.User,
                "LMS Workspace · " + c.Request.Host.Host, c.Request, c.RequestAborted));
        }).RequireRateLimiting("lms-auth-start");
        group.MapPost("/passkey/{operation}/complete", async Task<IResult> (string operation, HttpContext c) =>
        {
            var keys = c.RequestServices.GetRequiredKeyedService<PasskeyAuthenticationService>(Scheme);
            var (state, credential, error) = await Program.ReadPasskeyCeremonyRequestAsync(c);
            if (error != null) return Results.BadRequest();
            if (operation == "login")
            {
                await using var tx = await c.RequestServices.GetRequiredService<WorkspaceDbContext>().Database.BeginTransactionAsync(c.RequestAborted);
                var result = await keys.CompleteLoginAsync(state, credential, c.Request, c.RequestAborted);
                if (result.User == null || !result.Succeeded) return Results.Json(new { succeeded = false, message = "Passkey sign-in failed." });
                await SignInAsync(c, result.User.Id, result.User.Email, "passkey");
                await tx.CommitAsync(c.RequestAborted);
                return Results.Json(new { succeeded = true });
            }
            if (operation != "enrol" || !c.User.Identity!.IsAuthenticated || c.User.HasClaim("lms:workspace-source", "portal")) return Results.Unauthorized();
            var registered = await keys.CompleteRegistrationAsync(c.User, state, credential, c.Request, c.RequestAborted);
            return Results.Json(new { succeeded = registered.Succeeded, message = registered.Message });
        }).RequireRateLimiting("lms-auth-verify");
        group.MapPost("/from-portal", FromPortalAsync).RequireRateLimiting("lms-auth-verify");
        group.MapPost("/logout", async Task<IResult> (HttpContext c, IAntiforgery csrf, WorkspaceAccess access) =>
        {
            if (!await csrf.IsRequestValidAsync(c)) return Results.BadRequest();
            await access.LogoutAsync(WorkspaceAccess.Session(c.User), c.RequestAborted);
            await c.SignOutAsync(Scheme);
            return Results.Redirect("/apps");
        });
        group.MapPost("/{id:guid}/{action}", ResourceActionAsync);
        app.MapPost(AcceptPath, AcceptAsync).RequireRateLimiting("lms-auth-verify");
    }
    internal static bool Fresh(long when,long now) => when > 0 && when <= now + 30 && when >= now - 300;
    internal static async Task<bool> NeedsSignInAsync(HttpContext c,Guid resource)
    {
        if (!OnHost(c)) return false;
        var db = c.RequestServices.GetRequiredService<WorkspaceDbContext>();
        return (!long.TryParse(c.User.FindFirstValue("auth_time"),out var when) || !Fresh(when,DateTimeOffset.UtcNow.ToUnixTimeSeconds())) &&
            await db.Resources.AnyAsync(r => r.Id == resource && r.RequireFreshLogin,c.RequestAborted);
    }
    internal static async Task<IResult> PromptAsync(HttpContext c,WorkspaceAccess access)
    {
        if (access.Federated(c.User)) return Results.Problem("Sign in again from your organisation’s Workspace to open this resource.",statusCode:403);
        await access.LogoutAsync(WorkspaceAccess.Session(c.User),c.RequestAborted);
        await c.SignOutAsync(Scheme);
        return Results.Redirect("/apps?error=reauth");
    }
    private static async Task SignInAsync(HttpContext c, Guid id, string email, string method)
    {
        var access = c.RequestServices.GetRequiredService<WorkspaceAccess>();
        var session = await access.CreateLoginAsync(id, c.RequestAborted);
        await IssueCookieAsync(c, id, email, method, access.Now, session);
    }
    private static async Task IssueCookieAsync(HttpContext c, Guid id, string email, string method, long now, WorkspaceLogin session, string? appearance = null)
    {
        var identity = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, id.ToString()), new(ClaimTypes.Email, email),
            new("amr", method), new("auth_time", now.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(WorkspaceAccess.SessionClaim, session.Id.ToString("N"))], Scheme);
        if (method == "portal")
        {
            identity.AddClaim(new("lms:workspace-source","portal"));
            if (appearance != null) identity.AddClaim(new("lms:workspace-appearance", appearance));
        }
        await c.SignInAsync(Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties
            { ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(session.Expires) });
    }
    internal static string? ValidAppearance(string value)
    {
        if (value.Length > 64 || value.Split('/') is not [var palette, var mode, var size]) return null;
        return ThemePaletteOptionCatalog.Options.Any(p => p.Id == palette) && mode is ("auto" or "light" or "dark") &&
            int.TryParse(size, out var scale) && ThemeFontScaleOptionCatalog.Options.Any(s => s.Percent == scale)
            ? $"{palette}/{mode}/{scale}" : null;
    }

    private static async Task<IResult> FromPortalAsync(HttpContext c, WorkspaceAccess access, WorkspaceDbContext db)
    {
        var federation = c.RequestServices.GetService<LinuxMadeSane.Core.Abstractions.Portal.IWorkspaceFederation>();
        if (federation == null || !c.Request.HasFormContentType) return Results.StatusCode(403);
        var form = await c.Request.ReadFormAsync(c.RequestAborted);
        var origin = WorkspaceAccess.Origin(c.RequestServices.GetRequiredService<IConfiguration>())!;
        var lease = await federation.RedeemAsync(c.Request.Headers.Origin.ToString(), origin.GetLeftPart(UriPartial.Authority),
            form["grant"].ToString(), c.RequestAborted);
        if (lease == null || lease.Expires <= access.Now) return Results.StatusCode(403);
        var freshLease = Fresh(lease.AuthenticatedAt,access.Now);
        if (!await db.Resources.AnyAsync(r => r.Id == lease.ResourceId && r.Enabled && r.AllowPortal && (!r.RequireFreshLogin || freshLease), c.RequestAborted))
            return Results.StatusCode(403);
        var appearance = ValidAppearance(form["appearance"].ToString());
        var session = await access.AttachAsync(c.User, lease, c.RequestAborted);
        await IssueCookieAsync(c, lease.SubjectId, "", "portal", lease.AuthenticatedAt, session, appearance);
        if (await access.DesktopAsync(session.Id, lease.SubjectId, lease.ResourceId, c.RequestAborted) != null)
            return new RazorComponentResult<WorkspaceHandoff>(new { Appearance = appearance, Destination = "/remote-desktop/launch/" + lease.ResourceId });
        if (await access.ApplicationAsync(session.Id, lease.SubjectId, lease.ResourceId, c.RequestAborted) is not { } route)
            return Results.StatusCode(403);
        var grant = await access.GrantAsync(session.Id, lease.ResourceId, route.Hostname, c.RequestAborted);
        var destination = new UriBuilder(Uri.UriSchemeHttps, route.Hostname) { Path = AcceptPath }.Uri;
        return new RazorComponentResult<WorkspaceHandoff>(new { Appearance = appearance, Destination = destination.AbsoluteUri, Grant = grant });
    }
    private static async Task<IResult> ResourceActionAsync(Guid id, string action, HttpContext c, IAntiforgery csrf,
        WorkspaceAccess access, WorkspaceDbContext db, ILogger<WorkspaceAccess> log)
    {
        if (!await csrf.IsRequestValidAsync(c)) return Results.BadRequest();
        var user = WorkspaceAccess.Subject(c.User);
        var session = WorkspaceAccess.Session(c.User);
        var token = c.RequestAborted;
        var item = await access.Assigned(user).SingleOrDefaultAsync(r => r.Id == id, token);
        if (access.Federated(c.User) || item == null || !await access.ValidAsync(session, user, token))
        { log.LogWarning("Workspace denied resource {ResourceId} for {SubjectId}", id, user); return Results.NotFound(); }
        if (action == "favourite")
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO workspace_visits (UserId,ResourceId,Favourite) VALUES ({user},{id},1)
                ON CONFLICT(UserId,ResourceId) DO UPDATE SET Favourite = 1-Favourite
                """, token);
            return Results.Redirect("/apps");
        }
        if (action != "launch") return Results.NotFound();
        if (await NeedsSignInAsync(c,id)) return await PromptAsync(c,access);
        var desktop = item.Desktop && await access.DesktopAsync(session, user, id, token) != null;
        var route = desktop ? null : await access.ApplicationAsync(session, user, id, token);
        if (!desktop && route == null) return Results.Problem("This resource is unavailable.", statusCode:409);
        await access.TouchAsync(session, token);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workspace_visits (UserId,ResourceId,Favourite,LastOpenedUtc) VALUES ({user},{id},0,{DateTimeOffset.UtcNow})
            ON CONFLICT(UserId,ResourceId) DO UPDATE SET LastOpenedUtc=excluded.LastOpenedUtc
            """, token);
        c.RequestServices.GetService<NotificationEvents>()?.Count(Notice.WorkspaceOpened);
        log.LogInformation("Workspace launch of {ResourceId} by {SubjectId}", id, user);
        if (desktop) return Results.Redirect("/remote-desktop/launch/" + id);
        var destination = new UriBuilder(Uri.UriSchemeHttps, route!.Hostname) { Path = AcceptPath }.Uri;
        var grant = await access.GrantAsync(session, id, route.Hostname, token);
        c.Response.Headers["Referrer-Policy"] = "origin";
        return new RazorComponentResult<WorkspaceHandoff>(new { Destination = destination.AbsoluteUri, Grant = grant });
    }
    private static async Task<IResult> AcceptAsync(HttpContext c, WorkspaceAccess access, IDataProtectionProvider protection)
    {
        var origin = WorkspaceAccess.Origin(c.RequestServices.GetRequiredService<IConfiguration>());
        if (origin == null || !c.Request.IsHttps || !FromProxy(c) || !string.Equals(c.Request.Headers.Origin,
            origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) || !c.Request.HasFormContentType) return Results.StatusCode(403);
        var form = await c.Request.ReadFormAsync();
        var grant = await access.RedeemAsync(form["grant"].ToString(), c.Request.Host.Host, c.RequestAborted);
        if (grant == null || await access.UserForSessionAsync(grant.SessionId, c.RequestAborted) is not Guid user ||
            await access.ApplicationAsync(grant.SessionId, user, grant.ResourceId, c.RequestAborted) is not { } route ||
            !string.Equals(route.Hostname, c.Request.Host.Host, StringComparison.OrdinalIgnoreCase)) return Results.StatusCode(403);
        var protector = protection.CreateProtector("LMS.Workspace.Publication.v1", route.Hostname.ToLowerInvariant());
        c.Response.Cookies.Append(WorkspaceAccess.AppCookie, protector.Protect($"{grant.SessionId:N}/{grant.ResourceId:N}"),
            new CookieOptions { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
        c.Response.Headers.CacheControl = "no-store";
        return Results.Redirect("/");
    }
    private static bool FromProxy(HttpContext c) =>
        c.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is IPAddress address && IPAddress.IsLoopback(address);
    internal static async Task<(Guid? Resource, string? Email, string? ForwardedUser)> AppIdentityAsync(HttpContext c)
    {
        if (!FromProxy(c) || !c.Request.Cookies.TryGetValue(WorkspaceAccess.AppCookie, out var cookie)) return default;
        var host = c.Request.Host.Host.ToLowerInvariant();
        string[] parts;
        try { parts = c.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("LMS.Workspace.Publication.v1", host).Unprotect(cookie).Split('/'); }
        catch (CryptographicException) { return default; }
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0],"N",out var session) || !Guid.TryParseExact(parts[1],"N",out var resource)) return default;
        var access = c.RequestServices.GetRequiredService<WorkspaceAccess>();
        if (await access.UserForSessionAsync(session, c.RequestAborted) is not Guid user ||
            await access.ApplicationAsync(session, user, resource, c.RequestAborted) is not { } route ||
            !route.Hostname.Equals(host,StringComparison.OrdinalIgnoreCase)) return default;
        var account = await c.RequestServices.GetRequiredKeyedService<ISecurityUserStore>(Scheme).GetAsync(user, c.RequestAborted);
        var db = c.RequestServices.GetRequiredService<WorkspaceDbContext>();
        var external = await db.Set<WorkspaceRemoteLease>().AnyAsync(l => l.SessionId == session && l.ResourceId == resource,c.RequestAborted);
        if (!external && account?.IsEnabled != true) return default;
        var subject = external ? "portal:" + user.ToString("N") : account!.Email;
        var forward = await db.Resources.AnyAsync(r => r.Id == resource && r.ForwardIdentity,c.RequestAborted);
        return (resource, subject, forward ? subject : null);
    }
}
