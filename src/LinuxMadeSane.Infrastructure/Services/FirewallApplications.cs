// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Models.Caddy;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Infrastructure.Services;

// Display hints only. Never change a listener's identity or feed these names into UFW.
public sealed class FirewallApplications
{
    internal sealed record App(string Name, string Container, string? Address, int? Port);
    private sealed record Binding(string Description, IPAddress Address, int Port, string Protocol);
    private readonly List<Binding> bindings = [];
    private readonly (string Interface, IPAddress Address)[] addresses;

    public static async Task<FirewallApplications> ReadAsync(IServiceScopeFactory scopes, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<LinuxMadeSaneDbContext>();
        var apps = await (from app in db.HomeLabInstallations.AsNoTracking()
                          join route in db.CaddyProxyRoutes on app.CaddyRouteId equals route.Id into routes
                          from route in routes.DefaultIfEmpty()
                          select new App(app.DisplayName, app.ContainerName,
                              route == null ? null : route.SourceIp, route == null ? null : route.SourcePort))
                          .ToArrayAsync(token);
        IReadOnlyList<DockerContainerObservation> containers = [];
        try
        {
            containers = (await services.GetRequiredService<IDockerInventoryReader>().ReadInventoryAsync(token)).Containers;
        }
        catch (Exception) when (!token.IsCancellationRequested) { /* Caddy routes remain useful without Docker. */ }
        return new(apps, containers, NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => (n.Name, a.Address))).ToArray());
    }

    internal FirewallApplications(App[] apps, IReadOnlyList<DockerContainerObservation> containers,
        (string Interface, IPAddress Address)[] local)
    {
        addresses = local;
        foreach (var app in apps)
        {
            if (app.Port is not > 0 || app.Address == null) continue;
            IReadOnlyList<string> listeners;
            try { listeners = CaddyBindAddressFormatter.NormalizeMany(app.Address); }
            catch (InvalidOperationException) { continue; }
            foreach (var listener in listeners)
                if (IPAddress.TryParse(listener, out var address) && !IPAddress.IsLoopback(address))
                    bindings.Add(new($"Home Lab · {app.Name} via Caddy", address, app.Port.Value, "tcp"));
        }

        foreach (var container in containers.Where(c => c.Running))
        {
            var app = apps.FirstOrDefault(a => a.Container == container.Name);
            var label = app == null ? $"Docker · {container.Name}" : $"Home Lab · {app.Name} ({container.Name})";
            foreach (var port in container.Bindings)
                if (IPAddress.TryParse(port.Address, out var address) && !IPAddress.IsLoopback(address))
                    bindings.Add(new(label, address, port.HostPort, port.Protocol));
        }
    }

    private static bool Wildcard(IPAddress ip) => ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);

    public string Listener(FirewallListeningPortViewModel listener) =>
        string.Join(" · ", bindings.Where(b => b.Protocol == listener.Protocol && b.Port == listener.Port &&
            (listener.Destination == "any" ? Wildcard(b.Address) : b.Address.ToString() == listener.Destination))
            .Select(b => b.Description).Distinct());

    public string Rule(FirewallRuleViewModel rule)
    {
        // A configured (inactive) rule is a command, a numbered rule is UFW's formatted destination.
        var configured = rule.RawText.StartsWith("ufw ", StringComparison.OrdinalIgnoreCase);
        if (!configured && rule.Action is not ("ALLOW" or "ALLOW IN" or "DENY" or "DENY IN" or
            "REJECT" or "REJECT IN" or "LIMIT" or "LIMIT IN")) return "";
        var match = configured
            ? Regex.Match(rule.Destination.Split(" comment ",2)[0],
                @"^(?:allow|limit|reject|deny)(?: in)?(?: on (?<nic>\S+))?(?: proto (?<proto>tcp|udp))?(?: from (?<src>\S+))?(?: to (?<ip>\S+) port)? (?<port>\d{1,5}(?::\d{1,5})?)(?:/(?<proto>tcp|udp))?$")
            : Regex.Match(rule.Destination,
                @"^(?:(?<ip>\S+)\s+)?(?<port>\d{1,5}(?::\d{1,5})?)(?:/(?<proto>tcp|udp))?(?: on (?<nic>\S+))?$");
        if (!match.Success) return "";
        var range = match.Groups["port"].Value.Split(':');
        int low = int.Parse(range[0]), high = int.Parse(range[^1]);
        var proto = match.Groups["proto"].Value;
        var nic = match.Groups["nic"].Value;
        var ip = match.Groups["ip"].Value;
        IPNetwork? destination = null;
        if (ip is not ("" or "any" or "Anywhere"))
        {
            if (IPAddress.TryParse(ip, out var single)) destination = new IPNetwork(single, single.GetAddressBytes().Length * 8);
            else if (IPNetwork.TryParse(ip, out var subnet)) destination = subnet;
            else return "";
        }
        AddressFamily? family = configured ? null : rule.IsIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        if (configured && IPAddress.TryParse(match.Groups["src"].Value.Split('/')[0], out var source))
            family = source.AddressFamily;
        bool Applies(Binding b) => b.Port >= low && b.Port <= high && (proto == "" || proto == b.Protocol) &&
            (family == null || family == b.Address.AddressFamily) && addresses.Any(a =>
                (nic == "" || nic == a.Interface) && !IPAddress.IsLoopback(a.Address) &&
                a.Address.AddressFamily == b.Address.AddressFamily && (Wildcard(b.Address) || a.Address.Equals(b.Address)) &&
                (destination == null || destination.Value.Contains(a.Address)));
        return string.Join(" · ", bindings.Where(Applies).Select(b =>
            $"{b.Description} ({b.Port}/{b.Protocol})").Distinct());
    }
}
