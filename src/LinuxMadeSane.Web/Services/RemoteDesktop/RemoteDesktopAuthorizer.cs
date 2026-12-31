// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Security.Claims;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
namespace LinuxMadeSane.Web.Services.RemoteDesktop;
public sealed class RemoteDesktopAuthorizer(ISecurityUserStore users, IRemoteDesktopConnectionStore connections,
    IManagedHostStore hosts, LinuxMadeSaneDbContext db, ITrustedNetworkAccessService? networks = null, Workspace.WorkspaceAccess? workspace = null,
    NativeWorkspace.ApplicationDirectory? applications = null)
{
    internal static async Task<bool> ValidNetworkViewerAsync(ITrustedNetworkAccessService? networks,
        string? remoteAddress, string? requestHost, CancellationToken token) =>
        networks is not null && System.Net.IPAddress.TryParse(remoteAddress, out var address)
        && await networks.EvaluateAsync(address, requestHost, token) is
            { IsAllowed: true, IsTrusted: true, IsTrustedAccessEnabled: true,
              IsAuthenticationEnabled: false, RequiresAuthentication: false };

    internal static async Task<bool> ValidViewerAsync(
        ISecurityUserStore users, ITrustedNetworkAccessService? networks, Guid viewer,
        DateTimeOffset revision, string? remoteAddress, string? requestHost, CancellationToken token)
    {
        if (viewer == Guid.Empty)
            return await ValidNetworkViewerAsync(networks, remoteAddress, requestHost, token);

        var user = await users.GetAsync(viewer, token);
        return user?.IsEnabled == true && user.UpdatedAtUtc == revision;
    }

    public async Task<bool> ValidAsync(RemoteDesktopSession session, CancellationToken token = default)
    {
        if (session.Revoked.IsCancellationRequested || session.Expires <= DateTimeOffset.UtcNow) return false;
        var viewer = session.UserId;
        if ((viewer == Guid.Empty || session.WorkspaceSessionId is null) &&
            !await ValidViewerAsync(users, networks, viewer, session.UserUpdatedAtUtc,
                session.TrustedRemoteAddress, session.TrustedRequestHost, token)) return false;
        // Only the internal application pump can use the pairing owner's
        // connection. Recheck the viewer and specific publication on every bridge check.
        var connectionOwner = viewer;
        if (session.Application is { } app)
        {
            var desktop = session.Connection;
            if (session.WorkspaceSessionId.HasValue || desktop.Protocol != RemoteDesktopProtocol.Rdp ||
                desktop.Options.ManagedLmsDesktop || desktop.Options.ReadOnly ||
                applications?.CanResumeDesktop(app.Host, app.Item, viewer, desktop.Id, desktop.OwnerUserId) != true)
                return false;
            connectionOwner = desktop.OwnerUserId;
            if (connectionOwner != viewer && connectionOwner != Guid.Empty &&
                (await users.GetAsync(connectionOwner, token))?.IsEnabled != true) return false;
        }
        var current = session.WorkspaceSessionId is { } login
            ? workspace == null ? null : await workspace.DesktopAsync(login, viewer, session.Connection.Id, token)
            : await connections.GetAccessibleAsync(session.Connection.Id, connectionOwner, token);
        if (current is null || current != session.Connection ||
            current.HostId.HasValue && !LinuxMadeSane.Core.Models.Ai.AiLocalMachine.IsLocalMachine(current.HostId.Value) && await hosts.GetAsync(current.HostId.Value, token) is null) return false;
        if (session.WorkspaceSessionId.HasValue && (current.OwnerUserId == Guid.Empty || (await users.GetAsync(current.OwnerUserId,token))?.IsEnabled != true)) return false;
        if (current.Options.ManagedLmsDesktop)
            return session.ManagedTransport is { IsActive: true, ShareLease: not null };
        return await db.SavedConnectionCredentials.AsNoTracking().AnyAsync(c => c.Id == current.CredentialId &&
            c.Kind == RemoteDesktopConnections.CredentialKind(current.Protocol) && c.PasswordReference != null && db.ProtectedSecrets.Any(s => s.Reference == c.PasswordReference), token);

    }
    public static Guid UserId(ClaimsPrincipal principal) => principal.Identity?.IsAuthenticated == true &&
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : throw new UnauthorizedAccessException("An authenticated LMS session is required.");
}
