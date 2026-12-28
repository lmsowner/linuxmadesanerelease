// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Security.Claims;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services;

// Recorded on a new server circuit, never on navigation within an existing session or a reconnect.
public sealed class SecurityVisit(IHttpContextAccessor accessor) : CircuitHandler
{
    public IPAddress? LocalAddress { get; private set; }
    public IPAddress? SocketAddress { get; private set; }
    public IPAddress? RemoteAddress { get; private set; }
    public DateTimeOffset Opened { get; private set; } = DateTimeOffset.MinValue;
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var context = accessor.HttpContext;
        LocalAddress = context?.Connection.LocalIpAddress;
        RemoteAddress = context?.Connection.RemoteIpAddress;
        SocketAddress = context?.Items[Program.OriginalConnectionRemoteIpAddressItemKey] as IPAddress ?? RemoteAddress;
        Opened = DateTimeOffset.UtcNow;
        return Task.CompletedTask;
    }
}

public sealed record SecurityClient(string Address, Guid? Account, long SignedIn, DateTimeOffset Opened)
{
    public static SecurityClient Current(string address, ClaimsPrincipal? principal, SecurityVisit visit)
    {
        long.TryParse(principal?.FindFirstValue("auth_time"), out var signedIn);
        if (LmsAccountPairings.Account(principal) == null) signedIn = 0;
        var ip = visit.RemoteAddress ?? (IPAddress.TryParse(address, out var observed) ? observed : null);
        var client = (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString() ?? "";
        return new(client,
            principal?.Identity?.IsAuthenticated == true && Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var user)
                ? user : null, signedIn, visit.Opened);
    }
}

public sealed record SecurityTrial(Guid Id, SecurityStep Step, string Title, SecurityClient Owner, DateTimeOffset Applied,
    DateTimeOffset Deadline, string? SshUser, TrustedNetworkEntry? Rule)
{
    public bool SameClient(SecurityClient client) => client.Address.Length > 0 && client.Address == Owner.Address &&
        (Owner.Account == null || Owner.Account == client.Account);

    public string? VerificationProblem(SecurityClient client, DateTimeOffset now)
    {
        if (now >= Deadline) return "This test expired. Run Quick check again to verify rollback.";
        if (!SameClient(client) || client.Opened <= Applied)
            return "Open Quick check in a new private window on the same device. Keep this window open for recovery.";
        if (Step == SecurityStep.SignIn && (client.Account == null || client.SignedIn <= Applied.ToUnixTimeSeconds()))
            return "Sign in again with your LMS account, then return to Quick check.";
        return null;
    }
}

// Each step owns exactly one existing rollback mechanism. Closing the browser never commits a change.
public sealed class SecurityTrials(IServiceScopeFactory scopes, LocalSshAdminService ssh, LocalUfwFirewallService ufw,
    TrustedNetworkAccessTrialService networks, LanIsolation isolation)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile SecurityTrial? pending;
    public SecurityTrial? Active => pending is { } t && DateTimeOffset.UtcNow < t.Deadline ? t : null;

    public async Task<SecurityTrial> StartAsync(SecurityRecommendation item, SecurityClient client, string user,
        DateTimeOffset since, FirewallListeningPortViewModel[] listeners, string source, Guid[] peers, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (!IPAddress.TryParse(client.Address, out var ip) || IPAddress.IsLoopback(ip) || client.Opened == DateTimeOffset.MinValue)
                throw new InvalidOperationException("Connect to this host directly from another device to test access.");
            if (Active != null || networks.GetActive() != null || (await ufw.GetStatusAsync(token)).ActiveTrial != null)
                throw new InvalidOperationException("Finish the current access test first.");
            var overview = await ssh.GetOverviewAsync(token);
            if (overview.ActiveTrial != null)
                throw new InvalidOperationException("Finish the SSH test first.");
            var verifySsh = item.Step is SecurityStep.Root or SecurityStep.Keys ||
                (item.Step is SecurityStep.Firewall or SecurityStep.Isolation && overview.IsServiceActive);
            if (verifySsh && (user == "root" || !overview.Users.Any(u => u.UserName == user)))
                throw new InvalidOperationException("Select a named administrator account for the SSH check.");
            if (verifySsh && item.Step is SecurityStep.Firewall or SecurityStep.Isolation)
                await ssh.VerifyClientLoginAsync(user, ip, since, false, token);
            Guid id;
            DateTimeOffset expires;
            TrustedNetworkEntry? original = null;
            switch (item.Step)
            {
                case SecurityStep.SignIn:
                    await using (var scope = scopes.CreateAsyncScope())
                    {
                        var services = scope.ServiceProvider;
                        if (!await services.GetRequiredService<InitialSetupAccessService>().HasUsableLoginAsync(token))
                            throw new InvalidOperationException("Set up a passkey or Authenticator for an enabled administrator first.");
                        var entries = await services.GetRequiredService<ITrustedNetworkStore>().ListAsync(token);
                        original = entries.SingleOrDefault(e => e.Id == item.RuleId && e.IsEnabled && !e.IsAuthenticationEnabled);
                        if (original == null || item.RuleAddress != original.AddressOrCidr)
                            throw new InvalidOperationException("The network rule has changed. Run Quick check again.");
                        var change = original with { IsAuthenticationEnabled = true, IsTrustedAccessEnabled = false };
                        var test = networks.Begin(entries.Select(e => e.Id == change.Id ? change : e).ToArray(), item.Title, TimeSpan.FromMinutes(2));
                        id = test.Id;
                        expires = test.ExpiresAtUtc;
                    }
                    break;
                case SecurityStep.Firewall:
                    var firewall = await ufw.StartListenerTrialAsync(listeners, source, true, token);
                    id = firewall.Id;
                    expires = firewall.ExpiresAtUtc;
                    break;
                case SecurityStep.Root:
                case SecurityStep.Keys:
                    var result = await ssh.StartQuickCheckAsync(user, ip, since, item.Step == SecurityStep.Keys, token);
                    id = result.Trial!.Id;
                    expires = result.Trial.ExpiresAtUtc;
                    break;
                case SecurityStep.Isolation:
                    id = Guid.NewGuid();
                    expires = await isolation.StartAsync(id, peers, token);
                    break;
                default: throw new InvalidOperationException("Choose a change to test.");
            }

            return pending = new(id, item.Step.Value, item.Title, client, DateTimeOffset.UtcNow, expires, verifySsh ? user : null, original);
        }
        finally { gate.Release(); }
    }

    public async Task FinishAsync(Guid id, SecurityClient client, bool keep, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var trial = Active;
            if (trial == null || trial.Id != id)
                throw new InvalidOperationException("That test is no longer active. Run Quick check again.");
            if (keep)
            {
                if (trial.VerificationProblem(client, DateTimeOffset.UtcNow) is { } problem)
                    throw new InvalidOperationException(problem);
                if (trial.SshUser is { } user)
                    await ssh.VerifyClientLoginAsync(user, IPAddress.Parse(client.Address), trial.Applied,
                        trial.Step == SecurityStep.Keys, token);
            }

            switch (trial.Step)
            {
                case SecurityStep.Root:
                case SecurityStep.Keys:
                    if (keep) await ssh.ConfirmQuickCheckAsync(id, token);
                    else await ssh.RevertTrialAsync(id, token);
                    break;
                case SecurityStep.Firewall:
                    if (keep) await ufw.ConfirmQuickCheckAsync(id, token);
                    else await ufw.RevertTrialAsync(id, token);
                    break;
                case SecurityStep.SignIn:
                    if (keep)
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var services = scope.ServiceProvider;
                        var rule = trial.Rule!;
                        if (await services.GetRequiredService<ITrustedNetworkStore>().GetAsync(rule.Id, token) != rule ||
                            networks.GetActive()?.Id != id)
                            throw new InvalidOperationException("The rule changed or the trial expired. Check access again.");
                        await services.GetRequiredService<ISecuritySettingsService>().SetTrustedNetworkAuthenticationEnabledAsync(rule.Id, true, token);
                    }
                    networks.End(id);
                    break;
                case SecurityStep.Isolation:
                    if (keep) await isolation.KeepAsync(id, trial.Deadline, token);
                    else await isolation.RemoveAsync(id, token);
                    break;
            }
            pending = null;
        }
        finally { gate.Release(); }
    }
}
