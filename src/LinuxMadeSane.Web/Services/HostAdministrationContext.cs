// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services;

// Instantiate at circuit creation, before a later event can lose HttpContext.
// Retain only the verified admission and the inputs needed to recheck policy.
internal sealed class HostAdministrationContext(IHttpContextAccessor http,
    AuthenticationStateProvider authentication, IServiceScopeFactory scopes)
    : CircuitHandler, IHostAdministrationContext
{
    private readonly Admission admission = Capture(http.HttpContext);

    private sealed record Admission(Guid? User, ManagementGrant? Grant, IPAddress? Peer, string? Host, bool Restricted);

    private static Admission Capture(HttpContext? context)
    {
        var lan = ManagementAccess.TrustedLan(context);
        return new(ManagementAccess.UserId(context?.User),
            context?.Items[typeof(ManagementGrant)] as ManagementGrant?,
            lan ? context!.Connection.RemoteIpAddress : null,
            lan ? context!.Request.Host.Host : null,
            ManagementAccess.Delegated(context));
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (Capture(http.HttpContext) != admission)
            throw new UnauthorizedAccessException("Start a new session when changing management access.");
        return Task.CompletedTask;
    }

    // This identifies the admission path only. Always recheck current authority as well.
    internal bool AdmittedDirectly => admission.Grant == null && admission.Peer != null;

    internal async Task<bool> DirectLanAsync(CancellationToken token) =>
        AdmittedDirectly && await GetAdministratorIdAsync(token) == Guid.Empty;

    public async Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default)
    {
        if (admission.Restricted || PortalOperationGuard.Current != null ||
            admission.Grant is ManagementGrant.PairedMachine or ManagementGrant.Tunnel) return null;

        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (admission.Grant == ManagementGrant.Installation)
            return user.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim) ? Guid.Empty : null;
        if (admission.Grant == ManagementGrant.Recovery && user.Identity?.IsAuthenticated != true)
            return Guid.Empty;

        await using var scope = scopes.CreateAsyncScope();
        if (user.Identity?.IsAuthenticated == true)
        {
            if (ManagementAccess.UserId(user) is not Guid id || admission.User != id) return null;
            var account = await scope.ServiceProvider.GetRequiredService<ISecurityUserStore>().GetAsync(id, token);
            return account?.IsEnabled == true ? id : null;
        }

        if (admission.User != null || admission.Peer is null) return null;
        var networks = scope.ServiceProvider.GetRequiredService<ITrustedNetworkAccessService>();
        var rule = await networks.EvaluateAsync(admission.Peer, admission.Host, token);
        return rule is { IsTrusted: true, IsAllowed: true, IsTrustedAccessEnabled: true,
            RequiresAuthentication: false, IsAuthenticationEnabled: false } ? Guid.Empty : null;
    }
}
