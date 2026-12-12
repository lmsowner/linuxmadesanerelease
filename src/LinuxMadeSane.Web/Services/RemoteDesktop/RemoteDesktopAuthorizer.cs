// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Security.Claims;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
namespace LinuxMadeSane.Web.Services.RemoteDesktop;
public sealed class RemoteDesktopAuthorizer(ISecurityUserStore users, IRemoteDesktopConnectionStore connections,
    IManagedHostStore hosts, LinuxMadeSaneDbContext db, ITrustedNetworkAccessService? networks = null, Workspace.WorkspaceAccess? workspace = null)
{
    public async Task<bool> ValidAsync(RemoteDesktopSession session, CancellationToken token = default)
    {
        if (session.Revoked.IsCancellationRequested || session.Expires <= DateTimeOffset.UtcNow) return false;
        var viewer = session.UserId;
        if (viewer == Guid.Empty)
        {
            if (networks is null || !System.Net.IPAddress.TryParse(session.TrustedRemoteAddress,out var address) ||
                !(await networks.EvaluateAsync(address,session.TrustedRequestHost,token)).IsTrusted) return false;
        }
        else if (session.WorkspaceSessionId is null)
        {
            var user = await users.GetAsync(viewer, token);
            if (user?.IsEnabled != true || user.UpdatedAtUtc != session.UserUpdatedAtUtc) return false;
        }
        var current = session.WorkspaceSessionId is { } login
            ? workspace == null ? null : await workspace.DesktopAsync(login, viewer, session.Connection.Id, token)
            : await connections.GetAccessibleAsync(session.Connection.Id, viewer, token);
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
