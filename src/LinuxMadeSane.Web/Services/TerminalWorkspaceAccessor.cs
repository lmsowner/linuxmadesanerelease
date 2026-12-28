// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace LinuxMadeSane.Web.Services;

public sealed class TerminalWorkspaceAccessor
{
    public const string CookieName = "lms.terminal.workspace";
    public const string HttpContextItemKey = "LmsTerminalWorkspaceId";

    private readonly string workspace;
    private readonly string owner;

    // Cache only the identifiers. Blazor callbacks may no longer have a request.
    public TerminalWorkspaceAccessor(IHttpContextAccessor httpContextAccessor, RemoteLmsTunnelAccessService? tunnels = null)
    {
        var context = httpContextAccessor.HttpContext;
        var browser = BrowserId(context);
        var subject = context?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var portalUser = tunnels?.GetPortalUserEmail(context?.Connection.RemoteIpAddress,
            context?.Request.Cookies[RemoteLmsTunnelAccessService.CookieName]);
        if (context?.User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(subject))
        {
            owner = "user-" + Scope(subject);
            workspace = $"{owner}:{browser}";
        }
        else
        {
            // Trusted access has no local account. Keep this browser isolated and
            // partition its validated Portal sessions further by the reported user.
            var scope = string.IsNullOrWhiteSpace(portalUser) ? "" : "portal-" + Scope(portalUser.Trim().ToLowerInvariant()) + ":";
            workspace = scope + browser;
            owner = "browser-" + workspace;
        }
    }

    public string GetWorkspaceId() => workspace;
    public string GetTmuxOwner() => owner;

    private static string Scope(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string BrowserId(HttpContext? context)
    {
        if (context?.Items[HttpContextItemKey] is string workspaceId && !string.IsNullOrWhiteSpace(workspaceId))
        {
            return workspaceId;
        }

        if (context?.Request.Cookies.TryGetValue(CookieName, out var cookieValue) == true &&
            !string.IsNullOrWhiteSpace(cookieValue))
        {
            return cookieValue;
        }

        return Guid.NewGuid().ToString("N");
    }
}
