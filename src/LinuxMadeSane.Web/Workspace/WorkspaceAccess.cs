// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions.Portal;
using System.Security.Claims;
using System.Security.Cryptography;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Web.Workspace;

public sealed class WorkspaceAccess(WorkspaceDbContext db, IRemoteDesktopConnectionStore desktops,
    IEdgeGatewayStore routes, IConfiguration configuration, TimeProvider clock, IWorkspaceFederation? federation = null)
{
    public const string Scheme = "Workspace";
    public const string AppCookie = "__Host-lms-publication";
    public const string SessionClaim = "lms:session-id";
    public long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    public static Uri? Origin(IConfiguration configuration)
    {
        if (!Uri.TryCreate(configuration["Workspace:Origin"], UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" ||
            origin.Fragment.Length != 0) return null;
        return origin;
    }
    public static bool MatchesOrigin(HttpRequest request, Uri origin) =>
        request.IsHttps && string.Equals(request.Host.ToUriComponent(), origin.Authority, StringComparison.OrdinalIgnoreCase);
    public static Guid Subject(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
    public static Guid Session(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(SessionClaim), out var id) ? id : Guid.Empty;
    private int Minutes(string setting, int fallback, int max) =>
        Math.Clamp(configuration.GetValue("Workspace:" + setting, fallback), 1, max);
    public async Task<WorkspaceLogin> CreateLoginAsync(Guid user, CancellationToken token)
    {
        long now = Now;
        await db.Set<WorkspaceLogin>().Where(s => s.Expires <= now || s.IdleUntil <= now).ExecuteDeleteAsync(token);
        var session = new WorkspaceLogin { Id = Guid.NewGuid(), UserId = user,
            Expires = now + 60L * Minutes("MaximumMinutes", 480, 1440),
            IdleUntil = now + 60L * Minutes("IdleMinutes", 30, 1440) };
        db.Add(session);
        await db.SaveChangesAsync(token);
        return session;
    }
    private IQueryable<WorkspaceLogin> Live(Guid session) => db.Set<WorkspaceLogin>().Where(s =>
        s.Id == session && s.Expires > Now && s.IdleUntil > Now &&
        (db.Set<SecurityUserEntity>().Any(u => u.Id == s.UserId && u.IsEnabled) || db.Set<WorkspaceRemoteLease>().Any(l => l.SessionId == s.Id)));
    public Task<bool> ValidAsync(Guid session, Guid user, CancellationToken token) =>
        Live(session).AnyAsync(s => s.UserId == user, token);
    public async Task TouchAsync(Guid session, CancellationToken token)
    {
        var until = Now + 60L * Minutes("IdleMinutes", 30, 1440);
        await Live(session).ExecuteUpdateAsync(s => s.SetProperty(x => x.IdleUntil, until), token);
    }
    public Task LogoutAsync(Guid session, CancellationToken token) =>
        db.Set<WorkspaceLogin>().Where(s => s.Id == session).ExecuteDeleteAsync(token);
    public IQueryable<WorkspaceResource> Assigned(Guid user) => db.Resources.AsNoTracking().Where(r => r.Enabled &&
        db.Set<SecurityUserEntity>().Any(u => u.Id == user && u.IsEnabled) &&
        db.Assignments.Any(a => a.ResourceId == r.Id &&
            ((!a.IsGroup && a.SubjectId == user) || (a.IsGroup && db.Members.Any(m => m.UserId == user && m.GroupId == a.SubjectId)))));
    public bool Federated(ClaimsPrincipal principal) => principal.HasClaim("lms:workspace-source", "portal");
    public async Task<WorkspaceLogin> AttachAsync(ClaimsPrincipal principal, WorkspaceLease lease, CancellationToken token)
    {
        if (!await db.Resources.AnyAsync(r => r.Id == lease.ResourceId && r.Enabled && r.AllowPortal, token))
            throw new UnauthorizedAccessException();
        var login = Federated(principal) && Subject(principal) == lease.SubjectId
            ? await Live(Session(principal)).SingleOrDefaultAsync(token) : null;
        login ??= await CreateLoginAsync(lease.SubjectId, token);
        db.Add(new WorkspaceRemoteLease { Id = lease.Id, SessionId = login.Id, ResourceId = lease.ResourceId,
            OrganizationId = lease.OrganizationId, InstanceId = lease.InstanceId });
        await db.SaveChangesAsync(token);
        return login;
    }
    private async Task<bool> PublishedAsync(Guid session, Guid user, Guid resource, bool desktop, CancellationToken token)
    {
        if (!await ValidAsync(session, user, token)) return false;
        var leases = db.Set<WorkspaceRemoteLease>().AsNoTracking().Where(l => l.SessionId == session);
        if (!await leases.AnyAsync(token))
            return await Assigned(user).AnyAsync(r => r.Id == resource && r.Desktop == desktop, token);
        if (federation == null || !await db.Resources.AnyAsync(r => r.Id == resource && r.Enabled && r.AllowPortal && r.Desktop == desktop, token)) return false;
        foreach (var lease in await leases.Where(l => l.ResourceId == resource).ToListAsync(token))
            if (await federation.ActiveAsync(lease.Id, lease.OrganizationId, lease.InstanceId, user, resource, token)) return true;
        return false;
    }
    public async Task<RemoteDesktopConnection?> DesktopAsync(Guid session, Guid user, Guid resource, CancellationToken token)
    {
        if (!await PublishedAsync(session, user, resource, true, token)) return null;
        var connection = await desktops.GetAsync(resource, token);
        return connection is { Options.ManagedLmsDesktop: false } ? connection : null;
    }
    public async Task<LinuxMadeSane.Core.Models.EdgeGateway.EdgeGatewayRoute?> ApplicationAsync(Guid session, Guid user, Guid resource, CancellationToken token)
    {
        if (!await PublishedAsync(session, user, resource, false, token)) return null;
        var route = await routes.GetRouteAsync(resource, token);
        return route is { Enabled: true, AuthMode: LinuxMadeSane.Core.Enums.EdgeGatewayAuthMode.Workspace } ? route : null;
    }
    public async Task<string> GrantAsync(Guid session, Guid resource, string host, CancellationToken token)
    {
        var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await db.Set<WorkspaceGrant>().Where(g => g.Expires <= Now).ExecuteDeleteAsync(token);
        db.Add(new WorkspaceGrant { Hash = Hash(value), SessionId = session, ResourceId = resource,
            Host = host.ToLowerInvariant(), Expires = Now + 30 });
        await db.SaveChangesAsync(token);
        return value;
    }
    public async Task<WorkspaceGrant?> RedeemAsync(string value, string host, CancellationToken token)
    {
        if (value.Length != 64 || !value.All(char.IsAsciiHexDigit)) return null;
        var query = db.Set<WorkspaceGrant>().Where(g => g.Hash == Hash(value) && g.Host == host.ToLowerInvariant() && g.Expires > Now);
        var grant = await query.AsNoTracking().SingleOrDefaultAsync(token);
        return grant != null && await query.ExecuteDeleteAsync(token) == 1 ? grant : null;
    }
    public Task<Guid?> UserForSessionAsync(Guid session, CancellationToken token) =>
        Live(session).Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(token);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}
