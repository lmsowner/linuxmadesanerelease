// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using Microsoft.EntityFrameworkCore;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using System.Net;
using System.Net.Sockets;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Contracts;
namespace LinuxMadeSane.Web.Services.RemoteDesktop;

public sealed class RemoteDesktopConnections(IRemoteDesktopConnectionStore store, IManagedHostStore hosts,
    ISavedConnectionCredentialService credentials, ISavedCredentialAccessContext access,
    ISecurityUserStore users, RemoteDesktopSessionRegistry registry, LinuxMadeSane.Infrastructure.Persistence.LinuxMadeSaneDbContext db, RemoteDesktopDiscoveryJobs? discoveryJobs = null,
    IHostAdministrationContext? administration = null, RemoteDesktopTrustedAccess? trusted = null)
{
    public async Task<Guid> UserAsync(CancellationToken token = default)
    {
        var id = await access.GetAuthenticatedUserIdAsync(token);
        // LAN desktop ownership is separate from access to the general vault.
        if (id is null && administration is not null && await administration.GetAdministratorIdAsync(token) == Guid.Empty)
            return Guid.Empty;
        if (id is null || id != Guid.Empty && (await users.GetAsync(id.Value, token))?.IsEnabled != true)
            throw new UnauthorizedAccessException("LMS trusted access or an authenticated session is required.");
        return id.Value;
    }
    public async Task<IReadOnlyList<SavedConnectionCredentialSummary>> CredentialNamesAsync(CancellationToken token = default)
    {
        var user = await UserAsync(token);
        if (user != Guid.Empty) return await credentials.ListAsync(user, token);
        var entries = await db.SavedConnectionCredentials.AsNoTracking()
            .Where(c => c.UserId == Guid.Empty && (c.Kind == ConnectionCredentialKind.Rdp || c.Kind == ConnectionCredentialKind.Vnc))
            .OrderBy(c => c.Name).ToArrayAsync(token);
        return entries.Select(LinuxMadeSane.Infrastructure.Services.SavedConnectionCredentialService.Summary).ToArray();
    }

    public async Task<SavedConnectionCredentialSummary> SaveCredentialAsync(SavedConnectionCredentialEditor editor, CancellationToken token = default)
    {
        var user = await UserAsync(token);
        if (editor.Kind is not (ConnectionCredentialKind.Rdp or ConnectionCredentialKind.Vnc))
            throw new UnauthorizedAccessException("Choose a desktop login.");
        if (user != Guid.Empty) return await credentials.SaveAsync(user, editor, token);
        if (trusted is null || editor.StoredCredentialId is Guid id && !await db.SavedConnectionCredentials.AsNoTracking()
                .AnyAsync(c => c.Id == id && c.UserId == Guid.Empty && c.Kind == editor.Kind, token))
            throw new UnauthorizedAccessException("Choose a host-owned desktop login.");
        // Restrict the existing credential writer to this validated operation.
        using var write = trusted.Enter(user);
        return await credentials.SaveAsync(user, editor, token);
    }

    public async Task<IReadOnlyList<RemoteDesktopConnection>> ListAsync(CancellationToken token = default) => (await store.ListAsync(await UserAsync(token), token)).Where(connection => !connection.Options.ManagedLmsDesktop).ToArray();
    public async Task<(Guid[] Audience, IReadOnlyDictionary<Guid,string> Accounts)> SharingAsync(Guid id, CancellationToken token = default)
    {
        var owner = await RequireShareOwnerAsync(id, token);
        var audience = await db.Set<RemoteDesktopShareEntity>().AsNoTracking().Where(s => s.ConnectionId == id)
            .Select(s => s.AudienceId).ToArrayAsync(token);
        var accounts = await db.SecurityUsers.AsNoTracking().Where(u => u.IsEnabled && u.Id != owner)
            .OrderBy(u => u.Email).ToDictionaryAsync(u => u.Id, u => u.Email, token);
        return (audience, accounts);
    }

    private async Task<Guid> RequireShareOwnerAsync(Guid id, CancellationToken token)
    {
        var owner = await UserAsync(token);
        var connection = await store.GetAsync(id, token);
        if (connection is null || connection.OwnerUserId != owner || connection.Options.ManagedLmsDesktop)
            throw new UnauthorizedAccessException("Only the owner of a saved remote desktop can change sharing.");
        return owner;
    }

    public async Task SetSharingAsync(Guid id, IReadOnlyCollection<Guid> audience, CancellationToken token = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var owner = await RequireShareOwnerAsync(id, token);
        var selected = audience.Distinct().ToArray();
        var everyone = selected.Contains(Guid.Empty);
        if (everyone && selected.Length != 1 || !everyone && (selected.Contains(owner) ||
            await db.SecurityUsers.CountAsync(u => u.IsEnabled && selected.Contains(u.Id), token) != selected.Length))
            throw new InvalidOperationException("Choose enabled LMS accounts on this server.");
        var shares = db.Set<RemoteDesktopShareEntity>();
        await shares.Where(s => s.ConnectionId == id).ExecuteDeleteAsync(token);
        foreach (var user in selected)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO remote_desktop_shares (ConnectionId, AudienceId) VALUES ({id}, {user})", token);
        await transaction.CommitAsync(token);
        foreach (var session in registry.Active.Where(s => s.Connection.Id == id && s.UserId != owner &&
            !everyone && !selected.Contains(s.UserId))) registry.Revoke(session);
    }

    public async Task<RemoteDesktopConnection> SaveAsync(RemoteDesktopConnection item, CancellationToken token = default)
    {
        var user = await UserAsync(token);
        var old = await store.GetAsync(item.Id, token);
        if (old is not null && old.OwnerUserId != user) throw new UnauthorizedAccessException();
        if (old?.Options.ManagedLmsDesktop == true && (!item.Options.ManagedLmsDesktop || item.HostId != old.HostId))
            throw new InvalidOperationException("Use View desktop to manage this connection’s target.");
        if (item.Options.ManagedLmsDesktop && (old is null || !old.Options.ManagedLmsDesktop || item.HostId != old.HostId))
            throw new InvalidOperationException("Managed desktop access must be created using View desktop on its LMS host.");
        if (old?.Options.ManagedLmsDesktop == true && (item.Hostname != old.Hostname || item.Port != old.Port || item.Protocol != old.Protocol ||
            item.CredentialId != old.CredentialId || item.Options.ManagedDesktopSessionId != old.Options.ManagedDesktopSessionId))
            throw new InvalidOperationException("Use View desktop to manage this connection’s target.");
        Validate(item);
        var credential = (await CredentialNamesAsync(token)).FirstOrDefault(c => c.Id == item.CredentialId);
        if (!item.Options.ManagedLmsDesktop && (credential is null || !credential.HasPassword || credential.Kind != CredentialKind(item.Protocol)))
            throw new InvalidOperationException("Choose an existing target credential for this protocol. Missing restored credentials must be configured again.");
        RequireAppleUsername(item, credential?.Username);
        var inventory = await hosts.ListAsync(token);
        var associated = item.HostId.HasValue ? inventory.FirstOrDefault(h => h.Id == item.HostId) :
            inventory.FirstOrDefault(h => h.Hostname.TrimEnd('.').Equals(item.Hostname.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
        if (item.HostId.HasValue && associated is null) throw new InvalidOperationException("The associated LMS host no longer exists.");
        var saved = item with { OwnerUserId = user, Name = item.Name.Trim(), Hostname = item.Hostname.Trim().TrimEnd('.'),
            HostId = associated?.Id, Revision = (old?.Revision ?? 0) + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        await store.SaveAsync(saved, token);
        foreach (var session in registry.Active.Where(s => s.Connection.Id == saved.Id)) registry.Revoke(session);
        return saved;
    }
    public async Task<HashSet<Guid>> AvailableCredentialIdsAsync(CancellationToken token = default)
    {
        await UserAsync(token);
        return (await db.SavedConnectionCredentials.AsNoTracking().Where(c => c.PasswordReference != null &&
            db.ProtectedSecrets.Any(s => s.Reference == c.PasswordReference)).Select(c => c.Id).ToArrayAsync(token)).ToHashSet();
    }
    public async Task DeleteAsync(Guid id, CancellationToken token = default)
    {
        var user = await UserAsync(token); var item = await store.GetAsync(id, token);
        if (item is not null && item.OwnerUserId != user) throw new UnauthorizedAccessException();
        await store.DeleteAsync(id, token);
        foreach (var session in registry.Active.Where(s => s.Connection.Id == id)) registry.Revoke(session);
    }
    public async Task<string> TestAsync(RemoteDesktopConnection connection, CancellationToken token = default)
    {
        var user = await UserAsync(token); var saved = await store.GetAccessibleAsync(connection.Id, user, token);
        if (saved is null) throw new UnauthorizedAccessException();
        if (RequiresAppleAuth(saved)) return await AppleScreenSharing.TestAsync(await ResolveTargetAsync(saved.Hostname, token), saved.Port, token);
        return await ProbeAsync(saved.Hostname,saved.Port,saved.Protocol,token);
    }
    public async Task<string> TestDraftAsync(RemoteDesktopConnection draft,CancellationToken token=default)
    {
        var user=await UserAsync(token);
        var old=await store.GetAsync(draft.Id,token);
        if(old is not null && old.OwnerUserId!=user)throw new UnauthorizedAccessException();
        Validate(draft);
        var credential=(await CredentialNamesAsync(token)).FirstOrDefault(c=>c.Id==draft.CredentialId);
        if(credential is null || !credential.HasPassword || credential.Kind!=CredentialKind(draft.Protocol))throw new InvalidOperationException("Choose a saved credential for this protocol before testing the draft.");
        RequireAppleUsername(draft, credential.Username);
        if(draft.HostId is { } host && await hosts.GetAsync(host,token) is null)throw new InvalidOperationException("The associated LMS host no longer exists.");
        if (RequiresAppleAuth(draft)) return await AppleScreenSharing.TestAsync(await ResolveTargetAsync(draft.Hostname, token), draft.Port, token);
        return await ProbeAsync(draft.Hostname,draft.Port,draft.Protocol,token);
    }
    public async Task<string> TestCandidateAsync(RemoteDesktopCandidate candidate,CancellationToken token=default)
    {
        var user=await UserAsync(token);
        var approved=Enum.GetValues<LinuxMadeSane.Core.Enums.SshHostDiscoveryScope>()
            .SelectMany(scope=>discoveryJobs?.Snapshot(user,scope).Candidates ?? [])
            .FirstOrDefault(x=>x.Checked && x.Candidate.Hostname==candidate.Hostname && x.Candidate.Port==candidate.Port && x.Candidate.Protocol==candidate.Protocol)?.Candidate;
        if(approved is null)throw new InvalidOperationException("Rescan this candidate before testing it.");
        return await ProbeAsync(approved.Hostname,approved.Port,approved.Protocol,token);
    }
    private static async Task<string> ProbeAsync(string hostname,int port,RemoteDesktopProtocol protocol,CancellationToken token)
    {
        var target=await ResolveTargetAsync(hostname,token);
        var result=await LinuxMadeSane.Infrastructure.Services.SshHostDiscoveryService.ProbeRemoteDesktopAsync(target,port,"Connection test",token,protocol);
        if(result is null)throw new InvalidOperationException("The target is unreachable or its port is closed. Check its address, service and LAN/tailnet route.");
        return result.ProtocolIdentified ? "Protocol identified. The target port responds; Connect verifies its credentials and certificate policy." : "Open port candidate. The port responds but its protocol is not confirmed; no credentials were attempted.";
    }
    public static ConnectionCredentialKind CredentialKind(RemoteDesktopProtocol protocol) => protocol == RemoteDesktopProtocol.Rdp ? ConnectionCredentialKind.Rdp : ConnectionCredentialKind.Vnc;
    internal static bool RequiresAppleAuth(RemoteDesktopConnection c) =>
        c.Protocol == RemoteDesktopProtocol.Vnc && c.Options.VncProfile == VncCompatibility.AppleScreenSharing;
    internal static void RequireAppleUsername(RemoteDesktopConnection c, string? username)
    {
        if (RequiresAppleAuth(c) && string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("Choose Add Mac login and enter the Mac account username and password, or select a saved Mac login.");
    }
    public static void Validate(RemoteDesktopConnection c)
    {
        if (c.Id == Guid.Empty || string.IsNullOrWhiteSpace(c.Name) || c.Name.Length > 80 || c.Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(c.Hostname) || c.Hostname.Length > 255 || c.Hostname.Any(x => char.IsWhiteSpace(x) || char.IsControl(x) || x is '/' or '\\' or ':' or '@' or '?' or '#') && !IPAddress.TryParse(c.Hostname, out _) ||
            !Enum.IsDefined(c.Protocol) || c.Port is < 1 or > 65535 || c.CredentialId == Guid.Empty && !c.Options.ManagedLmsDesktop)
            throw new InvalidOperationException("Check the name, hostname/IP, protocol, port and credential reference.");
        var o = c.Options;
        if (o.ManagedLmsDesktop && (!c.HostId.HasValue || string.IsNullOrWhiteSpace(o.ManagedDesktopSessionId)))
            throw new InvalidOperationException("Open this host using View desktop to select its running screen.");
        if (!Enum.IsDefined(o.VncProfile) || o.ManagedLmsDesktop && RequiresAppleAuth(c))
            throw new InvalidOperationException("Choose a supported VNC compatibility profile.");
        if (!new[] { "nla", "tls", "rdp", "any" }.Contains(o.SecurityMode) || !new[] { "display-update", "reconnect" }.Contains(o.ResizeMethod) ||
            !new[] { "auto", "zrle", "hextile", "raw" }.Contains(o.VncEncoding) ||
            o.ColourDepth is not (8 or 16 or 24 or 32) || o.Width is < 320 or > 7680 || o.Height is < 240 or > 4320)
            throw new InvalidOperationException("Check the advanced remote desktop options.");
    }
    public static async Task<IPAddress> ResolveTargetAsync(string hostname, CancellationToken token)
    {
        var addresses = IPAddress.TryParse(hostname, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(hostname, token);
        if (addresses.Length == 0 || addresses.Any(a => !Allowed(a)))
            throw new InvalidOperationException("The target must resolve to a unicast LAN, tailnet or explicitly configured remote address. Loopback, link-local and metadata destinations are blocked.");
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
    }
    private static bool Allowed(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || a.IsIPv6LinkLocal || a.IsIPv6Multicast) return false;
        if (a.AddressFamily == AddressFamily.InterNetwork) { var b = a.GetAddressBytes(); return b[0] != 0 && b[0] < 224 && !(b[0] == 169 && b[1] == 254); }
        return true;
    }
}
