// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using LinuxMadeSane.Web.Components.Pages;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;

namespace LinuxMadeSane.Web.Services;

internal static class PortalBrowserReview
{
    internal const string Page = "/portal-browser-approvals";

    // A forwarded HTTPS header or a named cookie carried over the Portal tunnel
    // cannot substitute for a separate direct connection to this host.
    internal static Guid? DirectReviewer(HttpContext context)
    {
        if (!context.Request.IsHttps || context.Features.Get<ITlsConnectionFeature>() == null ||
            context.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is not IPAddress peer ||
            IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer) ||
            !peer.Equals(context.Connection.RemoteIpAddress) || ManagementAccess.ExplicitSession(context) ||
            context.Request.Cookies.ContainsKey(RemoteLmsTunnelAccessService.CookieName))
            return null;
        return LmsAccountPairings.Account(context.User) is Guid id && id != Guid.Empty ? id : null;
    }

    internal static IResult Show(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
        if (DirectReviewer(context) is not { } actor)
            return Results.Text("Open this page directly over HTTPS from another device. Sign in with your LMS passkey or authenticator.",
                statusCode: StatusCodes.Status403Forbidden);
        return new RazorComponentResult<PortalBrowserApprovals>(new { Reviewer = actor });
    }

    internal static async Task<IResult> DecideAsync(HttpContext context, RemoteLmsTunnelAccessService access,
        IAntiforgery antiforgery, ILogger<RemoteLmsTunnelAccessService> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (DirectReviewer(context) is not { } actor || !access.IsReviewer(actor))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
            return Results.BadRequest("Reload the approval page and try again.");
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var action = form["decision"].ToString();
        if (action is not ("allow" or "deny") || !Guid.TryParse(form["review"], out var id))
            return Results.BadRequest("Choose a request and decision.");
        if (!access.Decide(actor, id, action == "allow"))
            return Results.Conflict("This request changed or expired. Reload the approval page.");
        logger.LogInformation("Local LMS reviewer {ActorId} selected {Decision} for Portal browser review {ReviewId}", actor, action, id);
        return Results.Redirect(Page);
    }
}
