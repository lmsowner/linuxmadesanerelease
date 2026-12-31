// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal static class NetworkRanges
{
    internal static IEnumerable<string> Known(HostInventory host) =>
        host.Routes.Concat(host.DockerNetworks).Concat(host.Networks.SelectMany(n => n.Subnets));

    internal static bool Complete(HostInventory host) =>
        host.AddressInventoryComplete && Known(host).All(r => TryNetwork(r, out _));

    // Include host routes and Docker/VPN ranges. An unparseable entry or an
    // incomplete discovery must never turn into a claim that a range is free.
    internal static string? Suggest(HostInventory host)
    {
        if (!host.AddressInventoryComplete) return null;
        var ranges = new List<(uint First, uint Last)>();
        foreach (var text in Known(host))
        {
            if (!TryNetwork(text, out var route)) return null;
            if (route.BaseAddress.AddressFamily != AddressFamily.InterNetwork) continue;
            var first = BinaryPrimitives.ReadUInt32BigEndian(route.BaseAddress.GetAddressBytes());
            ranges.Add((first, first | (uint)((1UL << (32 - route.PrefixLength)) - 1)));
        }

        ranges.Sort();
        foreach (var block in new[] { "192.168.0.0/16", "172.16.0.0/12", "10.0.0.0/8" })
        {
            var pool = IPNetwork.Parse(block);
            var first = (ulong)BinaryPrimitives.ReadUInt32BigEndian(pool.BaseAddress.GetAddressBytes());
            var limit = first + (1UL << (32 - pool.PrefixLength));
            // Jump over a whole conflicting route instead of checking every /24.
            foreach (var range in ranges)
            {
                if (range.First >= first + 256) break;
                if (range.Last >= first) first = ((ulong)range.Last | 255) + 1;
                if (first >= limit) break;
            }
            if (first < limit) return $"{first >> 24}.{(first >> 16) & 255}.{(first >> 8) & 255}.0/24";
        }
        return null;
    }

    internal static bool Overlaps(string left, string right) =>
        TryNetwork(left, out var a) && TryNetwork(right, out var b) &&
        a.BaseAddress.AddressFamily == b.BaseAddress.AddressFamily &&
        (a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress));

    private static bool TryNetwork(string text, out IPNetwork network)
    {
        if (IPAddress.TryParse(text, out var address))
        {
            network = new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
            return true;
        }
        return IPNetwork.TryParse(text, out network);
    }
}
