// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal sealed partial class InventoryReader
{
    internal static XElement? Xml(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(output), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreWhitespace = true,
                XmlResolver = null,
                MaxCharactersInDocument = 256 * 1024
            });
            return XElement.Load(reader);
        }
        catch (XmlException) { return null; }
    }

    private static string[] Ids(string? raw, out bool complete)
    {
        var rows = Lines(raw);
        var ids = rows.Where(s => Guid.TryParseExact(s, "D", out var id) && id != Guid.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEntries).ToArray();
        complete = raw != null && rows.Length == ids.Length;
        return ids;
    }

    private async Task<GuestInfo[]> Guests(string list)
    {
        var ids = Ids(list, out guestsComplete);
        if (ids.Length == 0) return [];
        var autostart = Ids(await Virsh("list", "--all", "--autostart", "--uuid"), out var autostartKnown);
        if (!autostartKnown) warnings.Add("Automatic startup settings could not be checked.");
        var results = new List<GuestInfo>();
        var agentBudget = TimeSpan.FromSeconds(1);
        foreach (var id in ids)
        {
            var domain = Xml(await Virsh("dumpxml", id));
            if (domain?.Name != "domain" || !Guid.TryParse(domain.Element("uuid")?.Value, out var uuid)
                || uuid != Guid.Parse(id) || domain.Element("name")?.Value is not { Length: > 0 } name)
            {
                guestsComplete = false;
                continue;
            }
            var stats = Lines(await Virsh("domstats", "--raw", "--state", "--block", id));
            var state = Value(stats, "state.state=") switch
            {
                "1" => "running", "2" => "blocked", "3" => "paused", "4" => "shutting down",
                "5" => "shut off", "6" => "crashed", "7" => "suspended", _ => "unknown"
            };
            var metadata = domain.Element("metadata");
            var owner = metadata?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1"));
            var os = owner?.Attribute("os")?.Value ?? metadata?.Descendants(XName.Get("os", "http://libosinfo.org/xmlns/libvirt/domain/1.0"))
                .FirstOrDefault()?.Attribute("id")?.Value;
            var memory = domain.Element("memory");
            var ram = Number(memory?.Value);
            var mib = (string?)memory?.Attribute("unit") switch
            {
                "B" or "bytes" => ram / (1 << 20),
                "MiB" or "M" => ram,
                "GiB" or "G" when ram <= long.MaxValue / 1024 => ram * 1024,
                null or "KiB" or "k" => ram / 1024,
                _ => 0
            };
            var vcpus = Number(domain.Element("vcpu")?.Value);
            if (mib is <= 0 or > int.MaxValue || vcpus is <= 0 or > 65536 || state == "unknown")
                guestsComplete = false;
            var devices = domain.Element("devices");
            var disks = devices?.Elements("disk").Where(d => (string?)d.Attribute("device") == "disk")
                .Select(d => (string?)d.Element("target")?.Attribute("dev")).ToHashSet() ?? [];
            var remaining = new HashSet<string?>(disks);
            long capacity = 0, used = 0;
            for (int i = 0; i < Math.Min(MaxEntries, Number(Value(stats, "block.count="))); i++)
            {
                var size = Number(Value(stats, $"block.{i}.capacity="));
                if (size == 0 || Value(stats, $"block.{i}.name=") is not { } target || !remaining.Remove(target)) continue;
                capacity += size / (1 << 20);
                used += Number(Value(stats, $"block.{i}.allocation=")) / (1 << 20);
            }
            if (remaining.Count != 0)
            {
                foreach (var row in Lines(await Virsh("domblkinfo", id, "--all")).Select(Fields))
                {
                    if (row.Length < 4 || Number(row[1]) == 0 || !remaining.Remove(row[0])) continue;
                    capacity += Number(row[1]) / (1 << 20);
                    used += Number(row[2]) / (1 << 20);
                }
                if (remaining.Count != 0) warnings.Add("Some virtual disk sizes could not be measured.");
            }
            var networks = devices?.Elements("interface").Select(n => n.Element("source"))
                .Select(s => s?.Attribute("network") ?? s?.Attribute("bridge") ?? s?.Attribute("dev"))
                .OfType<XAttribute>().Select(a => a.Value).Distinct().ToArray() ?? [];
            string[] addresses = [];
            if (state == "running")
            {
                var agent = devices?.Elements("channel").Any(c =>
                    (string?)c.Element("target")?.Attribute("name") == "org.qemu.guest_agent.0" &&
                    (string?)c.Element("target")?.Attribute("state") == "connected") == true;
                if (owner != null && agent && agentBudget > TimeSpan.FromMilliseconds(100))
                {
                    // libvirt rejects even read-only guest agent enquiries on a read-only connection.
                    // Limit the exception to one fixed query on managed guests and bound the whole refresh.
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var info = await runner.RunAsync(new LinuxMadeSane.Core.Models.RdpOptimizer.LinuxCommandRequest("virsh",
                        ["--connect", "qemu:///system", "domifaddr", id, "--source", "agent"], true,
                        agentBudget, "Check managed guest addresses") { OutputTailCharacters = 16384 }, false, token);
                    agentBudget -= System.Diagnostics.Stopwatch.GetElapsedTime(started);
                    if (info is { ExitCode: 0, StreamingOutputTruncated: false }) addresses = Addresses(info.StandardOutput);
                }
                if (addresses.Length == 0) addresses = Addresses(await Virsh("domifaddr", id, "--source", "lease"));
            }
            var media = owner == null ? null : GuestMedia.Read(domain);
            // Some installers eject the live disc but leave it mounted for the next boot.
            if (state == "running" && media is { File: null })
                media = GuestMedia.Read(Xml(await Virsh("dumpxml", id, "--inactive")));
            results.Add(new(uuid, name, state, os ?? "Unknown", (int)Math.Min(vcpus, 65536),
                Math.Min(mib, int.MaxValue), (capacity + 1023) / 1024, used / 1024, addresses, networks,
                autostart.Contains(id, StringComparer.OrdinalIgnoreCase), owner != null) {
                    Instance = int.TryParse((string?)domain.Attribute("id"), out var instance) ? instance : 0,
                    FirmwareStart = GuestLifecycle.StartedWithMenu(domain),
                    Uefi = (string?)domain.Element("os")?.Attribute("firmware") == "efi" ||
                        (string?)domain.Element("os")?.Element("loader")?.Attribute("type") == "pflash",
                    Adapters = ReadAdapters(domain), Media = media
                });
        }
        return results.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static GuestAdapter[] ReadAdapters(XElement domain) =>
        domain.Element("devices")?.Elements("interface").Select(n =>
        {
            var source = n.Element("source");
            return new GuestAdapter((string?)source?.Attribute("network") ?? (string?)source?.Attribute("bridge") ??
                (string?)source?.Attribute("dev") ?? (string?)n.Attribute("type") ?? "Unknown",
                (string?)n.Element("model")?.Attribute("type") ?? "Default",
                (string?)n.Element("mac")?.Attribute("address") ?? "Unknown",
                (string?)n.Element("link")?.Attribute("state") == "down");
        }).ToArray() ?? [];

    private static string[] Addresses(string? text) => Lines(text).Select(Fields)
        .Where(row => row.Length >= 2 && row[^2] is "ipv4" or "ipv6")
        .Select(row => row[^1].Split('/')[0])
        .Where(value => IPAddress.TryParse(value, out var ip) && !IPAddress.IsLoopback(ip)
            && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any))
        .Distinct().Take(64).ToArray();

    private async Task<NetworkInfo[]> Networks()
    {
        var ids = Ids(await Virsh("net-list", "--all", "--uuid"), out var complete);
        var active = Ids(await Virsh("net-list", "--uuid"), out var activeKnown);
        if (!complete || !activeKnown) routesComplete = false;
        var result = new List<NetworkInfo>();
        foreach (var id in ids)
        {
            var net = Xml(await Virsh("net-dumpxml", id));
            if (net?.Name != "network" || net.Element("name")?.Value is not { Length: > 0 } name
                || !Guid.TryParse(net.Element("uuid")?.Value, out var networkId) || networkId != Guid.Parse(id))
            {
                routesComplete = false;
                continue;
            }
            var subnets = new List<string>();
            foreach (var ip in net.Elements("ip").Concat(net.Elements("route")))
            {
                var address = (string?)ip.Attribute("address");
                var prefix = (string?)ip.Attribute("prefix");
                if (prefix == null && IPAddress.TryParse((string?)ip.Attribute("netmask"), out var mask))
                    prefix = mask.GetAddressBytes().Sum(b => BitOperations.PopCount((uint)b)).ToString();
                if (address == null || prefix == null) { routesComplete = false; continue; }
                try { subnets.Add(Cidr($"{address}/{prefix}")); }
                catch (FormatException) { routesComplete = false; }
            }
            var mode = net.Element("forward") is { } forward ? (string?)forward.Attribute("mode") ?? "nat" : "No forwarding";
            var uplink = NetworkPlanner.ManagedUplink(net, networkId);
            var internalLan = NetworkPlanner.ManagedInternal(net, networkId);
            result.Add(new(name, mode, subnets.ToArray(), (string?)net.Element("bridge")?.Attribute("name") ?? "",
                active.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                Id = networkId,
                InternalLan = internalLan, Uplink = uplink,
                Reservations = net.Elements("ip").Elements("dhcp").Elements("host")
                    .Where(h => h.Attribute("mac") != null && h.Attribute("ip") != null)
                    .GroupBy(h => h.Attribute("mac")!.Value, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() == 1).Take(MaxEntries)
                    .ToDictionary(group => group.Key, group => group.Single().Attribute("ip")!.Value, StringComparer.OrdinalIgnoreCase),
                Managed = internalLan || uplink != null || NetworkPlanner.ManagedNat(net, networkId) || NetworkPlanner.ManagedLan(net, networkId) ||
                    (string?)net.Element("bridge")?.Attribute("name") == $"lmsp{networkId:N}"[..14],
                Gateways = net.Elements("ip").Attributes("address").Select(a => a.Value).ToArray(),
                DhcpRanges = net.Elements("ip").Elements("dhcp").Elements("range")
                    .Select(r => $"{r.Attribute("start")?.Value} – {r.Attribute("end")?.Value}").ToArray()
            });
        }
        return result.ToArray();
    }

    private async Task<PoolInfo[]> Pools()
    {
        var ids = Ids(await Virsh("pool-list", "--all", "--uuid"), out var complete);
        var active = Ids(await Virsh("pool-list", "--uuid"), out var activeKnown);
        var results = new List<PoolInfo>();
        foreach (var id in ids)
        {
            var pool = Xml(await Virsh("pool-dumpxml", id));
            if (pool?.Name != "pool" || pool.Element("name")?.Value is not { Length: > 0 } name)
            {
                complete = false;
                continue;
            }
            results.Add(new(name, pool.Element("target")?.Element("path")?.Value ?? "",
                Number(pool.Element("capacity")?.Value) / GiB, Number(pool.Element("available")?.Value) / GiB,
                active.Contains(id, StringComparer.OrdinalIgnoreCase)));
        }
        if (!complete || !activeKnown) warnings.Add("Some storage pools could not be checked.");
        return results.ToArray();
    }
}
