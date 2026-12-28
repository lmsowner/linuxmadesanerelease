// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using LinuxMadeSane.Application.Contracts.Security;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed partial class LocalUfwFirewallService
{
    public Task<FirewallTrialViewModel> StartListenerTrialAsync(IReadOnlyCollection<FirewallListeningPortViewModel> selected,
        string source, bool quickCheck, CancellationToken token)
    {
        var requested = selected.Distinct().ToArray();
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidOperationException("Choose which clients may connect.");
        var from = NormalizeAddressOrCidr(source, "source");
        return StartTrialAsync(quickCheck ? "Quick check firewall test" : "Allow listening ports",
            $"{requested.Length} listener rules from {from}. Existing rules are preserved.",
            async (status, ct) =>
            {
                var rules = ListenerRules(status, requested, from, quickCheck);
                if (quickCheck && status.IncomingPolicy is not ("deny" or "reject"))
                    await RunRequiredUfwAsync(["default", "deny", "incoming"], "Deny unmatched incoming connections", ct);
                foreach (var args in rules)
                    await RunRequiredUfwAsync(args, "Allow selected listener", ct);
                if (!status.IsActive)
                    await RunRequiredUfwAsync(["--force", "enable"], "Enable UFW with reviewed listeners", ct);
                var live = await ReadStatusAsync(ct);
                if (!live.IsActive || !string.IsNullOrWhiteSpace(live.Warning) ||
                    quickCheck && live.IncomingPolicy is not ("deny" or "reject"))
                    throw new InvalidOperationException("Cannot verify the new firewall policy. Check the Firewall tab.");
            }, token, quickCheck);
    }

    internal static IReadOnlyList<IReadOnlyList<string>> ListenerRules(FirewallStatusViewModel status,
        FirewallListeningPortViewModel[] requested, string from, bool quickCheck)
    {
        if (!string.IsNullOrWhiteSpace(status.Warning) || (!quickCheck && (!status.IsActive || requested.Length == 0)) ||
            (!status.IsActive && requested.Length == 0 && !status.Rules.Any(r => r.IsEnabled)))
            throw new InvalidOperationException("Check UFW status and select at least one safe management listener.");
        var rules = new List<IReadOnlyList<string>>();
        foreach (var listener in requested)
        {
            if (listener.Port is < 1 or > 65535 || listener.Protocol is not ("tcp" or "udp") || !status.ListeningPorts.Contains(listener))
                throw new InvalidOperationException("A selected listener has changed. Refresh the list before continuing.");
            var destination = NormalizeAddressOrCidr(listener.Destination, "destination");
            if (destination != "any" && from != "any" &&
                IPAddress.Parse(from.Split('/')[0]).AddressFamily != IPAddress.Parse(destination).AddressFamily)
                throw new InvalidOperationException("Choose a source and listeners in the same IP family.");
            rules.Add(BuildAllowArguments(listener.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                listener.Protocol == "tcp" ? FirewallProtocol.Tcp : FirewallProtocol.Udp, from, destination,
                $"LMS imported {listener.Protocol}/{listener.Port}"));
        }
        return rules;
    }
}
