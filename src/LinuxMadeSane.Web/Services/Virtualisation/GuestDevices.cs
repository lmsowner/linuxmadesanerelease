// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record AdapterRequest(Guid Guest, Guid Network, bool Add, bool Move = false, string? ExistingMac = null)
{
    internal bool QuickConnect { get; init; }
    internal WiredUplink? NewLan { get; init; }

    // Keep the same locally generated identity through review, confirmation and verification.
    internal string NewMac { get; } = "52:54:00:" + BitConverter.ToString(
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(3)).Replace('-', ':').ToLowerInvariant();
}

public sealed class GuestDevices(ILinuxCommandRunner runner)
{
    private static GuestInfo Stopped(HostInventory host, Guid id) =>
        host.Libvirt && host.GuestInventoryComplete && id != Guid.Empty &&
            host.Guests.SingleOrDefault(g => g.Id == id && g.Managed && g.State == "shut off") is { } guest
            ? guest : throw new InvalidOperationException("Refresh and choose a stopped LMS machine.");

    private static async Task<XElement> Domain(VirtualCommand cmd, Guid guest)
    {
        if (!(await cmd.Virsh("list", "--all", "--state-shutoff", "--uuid")).Split('\n').Contains(guest.ToString()))
            throw new InvalidOperationException("The machine is no longer stopped.");
        return await Definition(cmd, guest, false);
    }

    private static async Task<XElement> Definition(VirtualCommand cmd, Guid guest, bool live)
    {
        var xml = InventoryReader.Xml(live ? await cmd.Virsh("dumpxml", guest.ToString())
            : await cmd.Virsh("dumpxml", guest.ToString(), "--inactive"));
        if (xml?.Name != "domain" || xml.Element("uuid")?.Value != guest.ToString() ||
            live && xml.Attribute("id") == null ||
            xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) == null ||
            xml.Element("devices") == null)
            throw new InvalidOperationException("Check the saved machine definition.");
        return xml;
    }

    private static XElement[] Interfaces(XElement domain) => domain.Element("devices")!.Elements("interface").ToArray();
    private static string? Network(XElement device) => device.Element("source")?.Attribute("network")?.Value;

    internal static XElement Device(XElement domain, NetworkInfo net, bool add)
    {
        var devices = Interfaces(domain);
        if (devices.Any(i => (string?)i.Attribute("type") != "network" || i.Element("filterref") != null ||
            i.Element("port") != null || i.Element("source")?.Attribute("portgroup") != null))
            throw new InvalidOperationException("Use libvirt to manage machines with custom network controls.");
        var matches = devices.Where(i => Network(i) == net.Name).ToArray();
        if (add)
        {
            if (!net.Active || devices.Length >= 4 || matches.Length > 0 || !net.InternalLan && net.Mode is not ("nat" or "bridge"))
                throw new InvalidOperationException("Choose another running network. A maximum of four adapters is supported.");
            return new XElement("interface", new XAttribute("type", "network"),
                new XElement("source", new XAttribute("network", net.Name)), new XElement("model", new XAttribute("type", "virtio")));
        }
        if (matches.Length != 1 || matches[0].Element("mac")?.Attribute("address") == null)
            throw new InvalidOperationException("Choose a single network adapter to remove.");
        return matches[0];
    }

    private static string? Mac(XElement nic) => (string?)nic.Element("mac")?.Attribute("address");

    internal static XElement SelectedAdapter(XElement domain, GuestInfo guest, AdapterRequest request)
    {
        var all = Interfaces(domain);
        var mac = request.ExistingMac ?? (all.Length == 1 ? Mac(all[0]) : null);
        if (guest.Id != request.Guest || all.Length is < 1 or > 4 || string.IsNullOrWhiteSpace(mac) ||
            all.Where(i => Mac(i) == mac).ToArray() is not [var selected] ||
            guest.Adapters.Where(a => a.Mac == mac).ToArray() is not [var saved] ||
            saved.Network != Network(selected) || guest.Adapters.Length != all.Length)
            throw new InvalidOperationException("The selected adapter changed. Refresh the machine and choose its MAC address again.");
        return selected;
    }

    private static GuestInfo Target(HostInventory host, AdapterRequest request)
    {
        if (request is { Guest: var id, Add: true, Move: false } && id != Guid.Empty && host.Libvirt &&
            host.GuestInventoryComplete && host.Guests.SingleOrDefault(g => g.Id == id) is
                { Managed: true, State: "running", Networks.Length: 0 } running)
            return running;
        return Stopped(host, request.Guest);
    }

    internal static NetworkInfo NewNetwork(AdapterRequest request, HostInventory host)
    {
        if (!request.Add || request.NewLan is not { } port || request.Network == Guid.Empty ||
            !host.WiredUplinks.Contains(port) || host.Networks.Any(n => n.Id == request.Network || n.Uplink?.Name == port.Name))
            throw new InvalidOperationException("The LAN connection changed. Refresh and choose the network again.");
        var name = "lan-" + port.Name.Replace('.', '-');
        if (host.Networks.Any(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("That name is in use. Choose a network in Virtual Networking.");
        return new(name, "bridge", [], "", true) { Id = request.Network, Managed = true, Uplink = port };
    }

    private async Task<(NetworkInfo Net, XElement Element)> Plan(VirtualCommand cmd, AdapterRequest request,
        HostInventory host, GuestInfo guest, CancellationToken token)
    {
        NetworkInfo net;
        if (request.NewLan != null)
        {
            net = NewNetwork(request, host);
            await new NetworkPlanner(runner).ReviewAsync(new(net.Name, "", Uplink: net.Uplink), host, token);
        }
        else
        {
            net = host.Networks.SingleOrDefault(n => n.Id == request.Network && n.Id != Guid.Empty)
                ?? throw new InvalidOperationException("Refresh the network list.");
            var saved = InventoryReader.Xml(await cmd.Virsh("net-dumpxml", net.Id.ToString()));
            if (saved?.Name != "network" || saved.Element("name")?.Value != net.Name || saved.Element("uuid")?.Value != net.Id.ToString() ||
                ((string?)saved.Element("bridge")?.Attribute("name") ?? "") != net.Bridge ||
                (saved.Element("forward") is { } f ? (string?)f.Attribute("mode") ?? "nat" : "No forwarding") != net.Mode ||
                request.Add && (!net.Active || !(await cmd.Virsh("net-list", "--uuid")).Split('\n').Contains(net.Id.ToString())))
                throw new InvalidOperationException("The network changed. Check its settings before making changes.");
            if (request.Add) await NetworkPlanner.CheckAdapterAsync(cmd, net, host);
        }
        if (guest.State == "running")
        {
            if (PrivateSwitch.Reserved(net) || !net.InternalLan && net.Mode is not ("nat" or "bridge") ||
                !(await cmd.Virsh("list", "--state-running", "--persistent", "--uuid")).Split('\n').Contains(guest.Id.ToString()))
                throw new InvalidOperationException("Choose an active network for this running machine.");
            var live = await Definition(cmd, guest.Id, true);
            var config = await Definition(cmd, guest.Id, false);
            if (live.Element("name")?.Value != guest.Name || config.Element("name")?.Value != guest.Name ||
                Interfaces(live).Length != 0 || Interfaces(config).Length != 0)
                throw new InvalidOperationException("Shut down before changing an existing adapter.");
            var device = Device(config, net, true);
            device.AddFirst(new XElement("mac", new XAttribute("address", request.NewMac)));
            return (net, device);
        }

        var domain = await Domain(cmd, request.Guest);
        if (request.Add && PrivateSwitch.Reserved(net) && domain.Element("devices")!.Elements("hostdev").Any())
            throw new InvalidOperationException("Detach host hardware before joining a private network.");
        if (request.Move)
        {
            var devices = Interfaces(domain);
            var current = SelectedAdapter(domain, guest, request);
            if (!request.Add || !net.Active || !host.GuestInventoryComplete ||
                devices.Any(i => Network(i) == net.Name) ||
                (string?)current.Element("model")?.Attribute("type") != "virtio" ||
                (string?)current.Attribute("type") != "network" || current.Element("port") != null ||
                current.Element("source")?.Attributes().Count() != 1)
                throw new InvalidOperationException("Select a stopped VirtIO adapter and another active network.");
            var source = host.Networks.SingleOrDefault(n => n.Name == Network(current))
                ?? throw new InvalidOperationException("The current network is unavailable.");
            var mac = Mac(current)!;
            if (PrivateSwitch.Reserved(net) && devices.Length == 1 && source.Mode is ("nat" or "bridge") && current.Element("filterref") == null)
            {
                var target = PrivateSwitch.From(net);
                var slot = target.Slot(await target.Verify(cmd), mac);
                current.Add(target.Adapter(slot).Element("filterref"));
            }
            else if (PrivateSwitch.Reserved(source) && devices.Length == 1 && PrivateSwitch.From(source).Valid(current) && net.Mode == "nat")
                current.Element("filterref")!.Remove();
            else if (PrivateSwitch.Reserved(net) || PrivateSwitch.Reserved(source) ||
                     !source.InternalLan && source.Mode is not ("nat" or "bridge") ||
                     !net.InternalLan && net.Mode is not ("nat" or "bridge") ||
                     devices.Any(i => (string?)i.Attribute("type") != "network" || i.Element("filterref") != null ||
                         i.Element("port") != null || i.Element("source")?.Attributes().Count() != 1 ||
                         !host.Networks.Any(n => n.Name == Network(i) && !PrivateSwitch.Reserved(n))))
                throw new InvalidOperationException("Use a single filtered adapter for a private LAN. Leave custom network controls in libvirt.");
            current.Element("source")!.SetAttributeValue("network", net.Name);
            return (net, current);
        }
        if (PrivateSwitch.Reserved(net))
        {
            var segment = PrivateSwitch.From(net);
            var devices = Interfaces(domain);

            if (request.Add && devices.Length == 0 && guest.Networks.Length == 0)
            {
                var network = await segment.Verify(cmd);
                if (network.Descendants("host").Any(h => (string?)h.Attribute("mac") == request.NewMac))
                    throw new InvalidOperationException("That adapter address is already reserved. Start a new review.");
                var device = segment.Adapter(segment.Slot(network, request.NewMac));
                device.Element("mac")!.SetAttributeValue("address", request.NewMac);
                return (net, device);
            }
            if (!request.Add && devices is [var nic] && segment.Valid(nic)) return (net, nic);
            throw new InvalidOperationException("Move a single existing adapter to use a private network.");
        }
        var planned = Device(domain, net, request.Add);
        if (request.Add)
            planned.AddFirst(new XElement("mac", new XAttribute("address", request.NewMac)));
        return (net, planned);
    }

    internal async Task<string> ReviewAsync(AdapterRequest request, HostInventory host, CancellationToken token)
    {
        var guest = Target(host, request);
        var (net, device) = await Plan(new(runner, token), request, host, guest, token);
        var connection = net.Uplink != null ? net.Access : $"{net.Access}, {net.Bridge}";
        var subject = $"{guest.Name} ({guest.Id}) · {net.Name} ({net.Id}, {connection})";
        if (request.Add && !request.Move && (net.Uplink != null || net.InternalLan))
        {
            var when = guest.State == "running" ? "now and after restart" : "on the next start";
            var detail = net.Uplink is { } port
                ? $"Connect directly to {port.Name} ({port.Mac}). Devices on that network can reach the VM. Host access may need the console. Your switch must accept a separate MAC address."
                : "This switch has no physical adapter. Use your firewall VM for DHCP or set addresses inside the guests.";
            return $"{subject}. Add adapter {request.NewMac} {when}. {detail} A VM with two adapters can route traffic between networks. Check its firewall rules before connecting the WAN.";
        }
        if (guest.State == "running")
            return $"{subject}. Connect a VirtIO adapter ({request.NewMac}) now and keep it after restart. The guest can reach the host and other devices. " +
                (net.Mode == "bridge" ? "Other LAN devices can also reach the guest. " : "") +
                "Enable automatic addressing (DHCP) in the guest if it does not get an address.";
        if (request.Move)
        {
            var previous = guest.Adapters.Single(a => a.Mac == Mac(device));
            subject += $" · Move {previous.Mac} from {previous.Network} to {net.Name} on the next start. Keep its MAC address. ";
            if (!PrivateSwitch.Reserved(net))
            {
                var exposure = net.InternalLan ? "Use your firewall VM for DHCP or set an address inside the guest." :
                    net.Uplink != null || net.Mode == "bridge" ? "Other devices on that network can reach the VM directly." :
                    "The VM can reach the host, LAN and internet.";
                return subject + exposure + " Check the guest’s IP address, firewall rules and any services using the old network.";
            }
        }
        if (request.Add && PrivateSwitch.Reserved(net))
            return $"{subject}. Connect only to this private network as {device.Descendants("parameter").Single().Attribute("value")!.Value}. The guest must use DHCP. This reservation stays with the adapter even if the change fails. There is no SSH or web access from this server. Check console access first.";
        return request.Add
            ? $"{subject}. Add a VirtIO adapter ({request.NewMac}) at next boot. This can expose the guest to other devices and let it reach the host and LAN. Multiple adapters can connect separate networks. Check addresses, SSH keys and identities on restored copies before starting them."
            : $"{subject}. Disconnect adapter {device.Element("mac")!.Attribute("address")!.Value} at next boot. Saved SSH connections and services using this address may stop working. The network will remain available to other machines.";
    }

    internal async Task ExecuteAsync(AdapterRequest request, HostInventory host, CancellationToken token)
    {
        var guest = Target(host, request);
        var cmd = new VirtualCommand(runner, token);
        if (request.NewLan != null)
        {
            // One journalled job. Reuse the network and guest checks, including
            // ownership and saved/live checks before removing a failed attempt.
            var lan = NewNetwork(request, host);
            var planner = new NetworkPlanner(runner);
            await Plan(cmd, request, host, guest, token);
            var withLan = host with { Networks = [.. host.Networks, lan] };
            await planner.ExecuteAsync(new(lan.Name, "", Uplink: lan.Uplink), host, lan.Id, token);
            try
            {
                await ExecuteAsync(request with { NewLan = null }, withLan, token);
            }
            catch (Exception failure)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await planner.RemoveAsync(new(lan.Id), withLan, cleanup.Token); }
                catch (Exception removal)
                {
                    throw new InvalidOperationException($"Check {lan.Name} and the VM adapter before retrying. The network may still be in use.",
                        new AggregateException(failure, removal));
                }
                throw;
            }
            return;
        }
        var (net, device) = await Plan(cmd, request, host, guest, token);
        if (!request.Move && request.Add && (guest.State == "running" || PrivateSwitch.Reserved(net)))
        {
            if (PrivateSwitch.Reserved(net))
            {
                var ip = device.Descendants("parameter").Single().Attribute("value")!.Value;
                await PrivateSwitch.From(net).Reserve(cmd, request.NewMac, int.Parse(ip.Split('.').Last()));
            }
            await FirstAdapter(cmd, guest, net, device, request.NewMac);
            return;
        }
        if (request.Move)
        {
            var original = await Domain(cmd, request.Guest);
            var updated = new XElement(original);
            var current = SelectedAdapter(updated, guest, request);
            var mac = Mac(current)!;
            var expected = new XElement(current);
            expected.Element("source")!.SetAttributeValue("network", net.Name);
            expected.Element("filterref")?.Remove();
            if (device.Element("filterref") is { } filter) expected.Add(new XElement(filter));
            if (!XNode.DeepEquals(expected, device) ||
                Interfaces(updated).Any(i => Network(i) == net.Name))
                throw new InvalidOperationException("The adapter changed. Check the saved network.");
            if (PrivateSwitch.Reserved(net))
            {
                var ip = device.Descendants("parameter").Single().Attribute("value")!.Value;
                await PrivateSwitch.From(net).Reserve(cmd, mac, int.Parse(ip.Split('.').Last()));
            }
            current.ReplaceWith(device);
            Task<string> Define(XElement xml) => cmd.Run("virsh", ["--connect","qemu:///system","define","--validate","/dev/stdin"],
                "Move the stopped adapter", input: xml.ToString());
            await Define(updated);
            var saved = Interfaces(await Domain(cmd,request.Guest));
            if (saved.Length == Interfaces(updated).Length &&
                Interfaces(updated).Zip(saved).All(pair => Mac(pair.First) == Mac(pair.Second) &&
                    Network(pair.First) == Network(pair.Second) &&
                    XNode.DeepEquals(pair.First.Element("filterref"), pair.Second.Element("filterref")))) return;
            await Define(original);
            throw new InvalidOperationException("The adapter could not be verified. LMS reapplied its previous settings. The address stays reserved.");
        }
        var verb = request.Add ? "attach-device" : "detach-device";
        await cmd.Run("virsh", ["--connect", "qemu:///system", verb, request.Guest.ToString(), "/dev/stdin", "--config"],
            "Update the stopped machine’s adapter", input: device.ToString());
        var domain = await Domain(cmd, request.Guest);
        if (request.Add && PrivateSwitch.Reserved(net) && domain.Element("devices")!.Elements("hostdev").Any())
            throw new InvalidOperationException("Detach host hardware before joining a private network.");
        if (Interfaces(domain).Count(i => Network(i) == net.Name) != (request.Add ? 1 : 0) ||
            request.Add &&
            !Interfaces(domain).Any(i => Network(i) == net.Name && (string?)i.Element("mac")?.Attribute("address") == request.NewMac))
            throw new InvalidOperationException("The saved adapter could not be confirmed. Check the network list before starting the machine.");
    }

    // libvirt expands a saved network into the actual backend in live XML.
    // Match the original network and MAC as well as the resolved host device.
    internal static bool SameAdapter(XElement nic, NetworkInfo net, string mac, bool live)
    {
        if ((string?)nic.Element("mac")?.Attribute("address") != mac || Network(nic) != net.Name) return false;
        var source = nic.Element("source")!;
        return (string?)nic.Attribute("type") switch
        {
            "network" => true,
            "direct" when live && net.Uplink is { } port =>
                (string?)source.Attribute("dev") == port.Name && (string?)source.Attribute("mode") == "bridge",
            "bridge" when live && net.Uplink == null && net.Bridge.Length > 0 =>
                (string?)source.Attribute("bridge") == net.Bridge,
            _ => false
        };
    }

    // A failed hotplug may have updated only one of the two definitions.
    // Never restore the whole domain or detach an adapter created by someone else.
    private async Task FirstAdapter(VirtualCommand cmd, GuestInfo guest, NetworkInfo net, XElement device, string mac)
    {
        bool live = guest.State == "running";
        bool Verified(XElement xml, bool current) => Interfaces(xml) is [var nic] && SameAdapter(nic, net, mac, current) &&
            (string?)nic.Element("model")?.Attribute("type") == "virtio" &&
            XNode.DeepEquals(nic.Element("filterref"), device.Element("filterref"));
        try
        {
            await cmd.Run("virsh", ["--connect", "qemu:///system", "attach-device", guest.Id.ToString(),
                "/dev/stdin", "--config", .. live ? new[] { "--live" } : Array.Empty<string>()],
                "Connect the network adapter", input: device.ToString());
            if (Verified(await Definition(cmd, guest.Id, false), false) &&
                (!live || Verified(await Definition(cmd, guest.Id, true), true))) return;
            throw new InvalidOperationException("Could not verify the new adapter.");
        }
        catch (Exception failure)
        {
            var savedClean = await Revert(false);
            var liveClean = !live || await Revert(true);
            throw new InvalidOperationException(!savedClean || !liveClean
                ? "Could not confirm adapter rollback. Check the running and saved network settings before retrying."
                : live ? "The adapter did not connect. Shut down the machine and add it while stopped."
                       : "The private adapter did not connect. The address stays reserved.", failure);
        }

        async Task<bool> Revert(bool current)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var revert = new VirtualCommand(runner, cleanup.Token);
            try
            {
                var xml = await Definition(revert, guest.Id, current);
                bool Ours(XElement adapter) => SameAdapter(adapter, net, mac, current);
                var nic = Interfaces(xml).SingleOrDefault(Ours);
                if (nic == null) return Interfaces(xml).Length == 0;
                await revert.Run("virsh", ["--connect", "qemu:///system", "detach-device", guest.Id.ToString(),
                    "/dev/stdin", current ? "--live" : "--config"], "Remove the unverified adapter", input: nic.ToString());
                for (var attempt = 0; attempt < (current ? 8 : 1); attempt++)
                {
                    if (attempt > 0) await Task.Delay(250, cleanup.Token);
                    if (!Interfaces(await Definition(revert, guest.Id, current)).Any(Ours)) return true;
                }
            }
            catch (Exception) { /* Report an unconfirmed rollback rather than retrying a mutation. */ }
            return false;
        }
    }

    internal static void Capacity(GuestInfo vm, HostInventory host, int size)
    {
        if (vm.DiskGiB < 1 || size <= vm.DiskGiB || size > host.FreeGiB - 4 || size > 65536)
            throw new InvalidOperationException("Choose a larger capacity that leaves at least 4 GiB free. LMS never shrinks disks.");
    }
}
