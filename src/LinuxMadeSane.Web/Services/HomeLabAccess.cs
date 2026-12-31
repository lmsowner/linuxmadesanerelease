// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Core.Enums;
using System.Net;
using System.Net.NetworkInformation;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Core.Models.Caddy;
using LinuxMadeSane.Core.Models.HomeLab;

namespace LinuxMadeSane.Web.Services;

public sealed record HomeLabAccess(string Network, IPEndPoint Endpoint, string? Url, bool? Listening)
{
    public static string? PublishedUrl(IEnumerable<HomeLabServiceEndpoint> endpoints,
        IReadOnlyList<EdgeGatewayRouteListItem> routes, string? entry)
    {
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Scope != HomeLabEndpointScope.Public || endpoint.EdgeGatewayRouteId is not Guid id ||
                !Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo.Length != 0 || !url.IsDefaultPort) continue;
            var route = routes.FirstOrDefault(r => r.Id == id && r.Enabled);
            if (route != null && route.Hostname.Trim().TrimEnd('.').Equals(url.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                return HomeLabBrowserUrl.Resolve(endpoint.Url, entry);
        }
        return null;
    }

    public static IPEndPoint[]? ReadListeners()
    {
        try { return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(); }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IEnumerable<HomeLabAccess> Describe(HomeLabWebListener listener, string? entry,
        IReadOnlyList<HomeLabRecipeListenInterface> interfaces, IPEndPoint[]? sockets = null)
    {
        if (listener.Port is < 1 or > 65535) yield break;
        IReadOnlyList<string> hosts;
        try { hosts = CaddyBindAddressFormatter.NormalizeMany(listener.Address); }
        catch (InvalidOperationException) { yield break; }
        foreach (var host in hosts)
        {
            if (!IPAddress.TryParse(host, out var binding)) continue;
            var wildcard = binding.Equals(IPAddress.Any) || binding.Equals(IPAddress.IPv6Any);
            IEnumerable<string> addresses = wildcard
                ? interfaces.Select(i => i.Address).Distinct()
                : new[] { host };
            foreach (var address in addresses)
            {
                if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != binding.AddressFamily && !(wildcard && listener.ViaCaddy)) continue;
                var adapter = interfaces.FirstOrDefault(i => i.Address == address);
                var local = IPAddress.IsLoopback(ip);
                var name = local ? "Server only" : adapter?.IsTailnet == true ? "Tailscale" : adapter?.InterfaceName ?? "Configured address";
                var endpoint = new IPEndPoint(ip, listener.Port);
                var listening = sockets?.Any(s => s.Port == endpoint.Port && s.Address.AddressFamily == ip.AddressFamily &&
                    (s.Address.Equals(ip) || s.Address.Equals(IPAddress.Any) || s.Address.Equals(IPAddress.IPv6Any)));
                var url = local || listening == false ? null : HomeLabBrowserUrl.Resolve($"http://{endpoint}", entry);
                yield return new(name, endpoint, url, listening);
            }
        }
    }
}
