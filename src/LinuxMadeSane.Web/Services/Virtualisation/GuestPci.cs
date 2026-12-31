// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal sealed record PciRequest(Guid Guest, PciCard Card, bool Attach);
internal sealed record PciCard(string Address, string Identity)
{
    internal string Label => Identity[..2] switch
    {
        "02" => "Network adapter", "03" => "Graphics card", "04" => "Multimedia device",
        "12" => "Accelerator", _ => "PCI device"
    };
    internal string Model => Identity.Substring(6, 4) + ":" + Identity.Substring(10, 4);
    internal string Alias => "ua-lms-pci-" + Identity;
}

public sealed class GuestPci(ILinuxCommandRunner runner)
{
    private const string AliasPrefix = "ua-lms-pci-";
    private const string Changed = "The PCI device or its owner changed. Refresh and check the hardware again.";
    private static void Require(bool valid, string reason = Changed)
    {
        if (!valid) throw new InvalidOperationException(reason);
    }

    // Discovery is read-only, unprivileged and only visits dedicated devices. Never change a host driver.
    internal static PciCard[] Reserved(string root = "")
    {
        var driver = root + "/sys/bus/pci/drivers/vfio-pci";
        if (!Directory.Exists(driver)) return [];
        static string Read(string path) => File.ReadAllText(path).Trim();
        if (Read(root + "/proc/cmdline").Contains("pcie_acs_override=") ||
            Read(root + "/sys/module/vfio/parameters/enable_unsafe_noiommu_mode") != "N" ||
            Read(root + "/sys/module/vfio_iommu_type1/parameters/allow_unsafe_interrupts") != "N") return [];
        var cards = new List<PciCard>();
        var entries = Directory.EnumerateDirectories(driver, "*:*").Take(129).ToArray();
        Require(entries.Length <= 128);
        foreach (var entry in entries)
        {
            string address = Path.GetFileName(entry);
            if (!Regex.IsMatch(address, @"\A[0-9a-f]{4}:[0-9a-f]{2}:[01][0-9a-f]\.0\z")) continue;
            string device = root + "/sys/bus/pci/devices/" + address;
            if (Directory.ResolveLinkTarget(device + "/driver", true)?.FullName != driver ||
                !Directory.Exists(device + "/iommu_group/devices") ||
                Directory.EnumerateDirectories(device + "/iommu_group/devices").Select(Path.GetFileName).Take(2).ToArray() is not [var only] ||
                only != address || Directory.EnumerateDirectories(Path.GetDirectoryName(device)!, address[..^1] + "*").Take(2).Count() != 1 ||
                !File.Exists(device + "/reset") || File.Exists(device + "/sriov_totalvfs") ||
                (File.Exists(device + "/boot_vga") && Read(device + "/boot_vga") != "0")) continue;
            var identity = string.Concat(new[] { "class", "vendor", "device", "subsystem_vendor", "subsystem_device" }
                .Select(name => Read(device + "/" + name).Replace("0x", "")));
            if (Regex.IsMatch(identity, @"\A(02|03|04|12)[0-9a-f]{20}\z"))
                cards.Add(new(address, identity));
        }
        return cards.ToArray();
    }

    private static XElement Device(PciCard card)
    {
        var bdf = card.Address;
        return new XElement("hostdev", new XAttribute("mode", "subsystem"), new XAttribute("type", "pci"),
            new XAttribute("managed", "no"),
            new XElement("source", new XElement("address", new XAttribute("domain", "0x" + bdf[..4]),
                new XAttribute("bus", "0x" + bdf[5..7]), new XAttribute("slot", "0x" + bdf[8..10]),
                new XAttribute("function", "0x" + bdf[11..]))),
            new XElement("alias", new XAttribute("name", card.Alias + "-" + bdf.Replace(':', '-').Replace('.', '-'))));
    }

    private static string Address(XElement device)
    {
        var source = device.Element("source")?.Element("address");
        string Part(string name) => (string?)source?.Attribute(name) is { } s && s.StartsWith("0x") ? s[2..] : "";
        string value = $"{Part("domain")}:{Part("bus")}:{Part("slot")}.{Part("function")}";
        Require(Regex.IsMatch(value, @"\A[0-9a-f]{4}:[0-9a-f]{2}:[01][0-9a-f]\.[0-7]\z"));
        return value;
    }

    private static PciCard Assigned(XElement device)
    {
        var alias = (string?)device.Element("alias")?.Attribute("name") ?? "";
        Require((string?)device.Attribute("managed") == "no" &&
            (string?)device.Attribute("mode") == "subsystem" &&
            device.Elements().All(e => e.Name.LocalName is "source" or "alias" or "address" or "driver") &&
            alias.StartsWith(AliasPrefix, StringComparison.Ordinal) && alias.Length >= AliasPrefix.Length + 22,
            "This VM has a PCI device configured outside LMS. Manage it in libvirt.");
        var card = new PciCard(Address(device), alias.Substring(AliasPrefix.Length, 22));
        Require((string?)Device(card).Element("alias")?.Attribute("name") == alias);
        return card;
    }

    private static IEnumerable<XElement> Devices(XElement domain) =>
        domain.Element("devices")!.Elements("hostdev").Where(e => (string?)e.Attribute("type") == "pci");

    private static async Task<XElement> Definition(VirtualCommand cmd, GuestInfo vm, bool live = false)
    {
        var xml = InventoryReader.Xml(await cmd.Virsh(live ? ["dumpxml", vm.Id.ToString()] :
            ["dumpxml", vm.Id.ToString(), "--inactive"]));
        Require(xml?.Name == "domain" && xml.Element("uuid")?.Value == vm.Id.ToString() &&
            xml.Element("name")?.Value == vm.Name && xml.Element("devices") != null && (!live || xml.Attribute("id") != null));
        return xml!;
    }

    private static async Task<XElement> Target(VirtualCommand cmd, GuestInfo vm, HostInventory host)
    {
        Require(host.Libvirt && host.GuestInventoryComplete && vm.Managed && vm.State == "shut off" &&
            vm.Id != Guid.Empty && host.Guests.Contains(vm), "Refresh and choose a stopped LMS machine.");
        var xml = await Definition(cmd, vm);
        Require(xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) != null);
        Require((await cmd.Virsh("list", "--all", "--persistent", "--state-shutoff", "--without-managed-save",
            "--without-snapshot", "--no-autostart", "--uuid")).Split('\n').Contains(vm.Id.ToString()),
            "Shut down the VM and turn off Start with host. Saved memory and libvirt snapshots prevent PCI changes.");
        return xml;
    }

    private static async Task<PciCard[]> Candidates(VirtualCommand cmd, HostInventory host, GuestInfo vm, XElement xml,
        string root)
    {
        Require(!vm.Autostart && host.Kvm && !xml.Element("devices")!.Elements("interface").Any(i =>
            i.Element("filterref") != null || host.Networks.Any(n =>
                n.Name == (string?)i.Element("source")?.Attribute("network") && PrivateSwitch.Reserved(n))),
            "PCI devices need manual startup and cannot be used on a filtered private network.");
        PciCard[] cards;
        try { cards = Reserved(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Could not verify PCI isolation. Check IOMMU and VFIO settings on the host.");
        }
        if (cards.Length == 0)
        {
            Require(!Devices(xml).Any(), "No dedicated PCI device is available. Detach the device or check VFIO on the host.");
            return [];
        }
        var all = (await cmd.Virsh("list", "--all", "--persistent", "--without-managed-save", "--uuid")).Split('\n');
        Require(host.Guests.Length <= 128 && host.Guests.Select(g => g.Id.ToString()).Order().SequenceEqual(all.Order()));
        var stopped = (await cmd.Virsh("list", "--all", "--state-shutoff", "--uuid")).Split('\n');
        Require(host.Guests.Where(g => g.State == "shut off").Select(g => g.Id.ToString()).Order().SequenceEqual(stopped.Order()));
        var used = new HashSet<string>();
        void Collect(XElement domain)
        {
            Require(!domain.Elements().Any(e => e.Name.LocalName == "commandline") &&
                !domain.Descendants("interface").Any(e => (string?)e.Attribute("type") == "hostdev"),
                "Custom PCI assignments must be managed in libvirt.");
            foreach (var device in Devices(domain)) used.Add(Address(device));
        }
        foreach (var other in host.Guests.Where(g => g.Id != vm.Id))
        {
            Collect(await Definition(cmd, other));
            if (other.State != "shut off") Collect(await Definition(cmd, other, true));
        }
        Require(!xml.Elements().Any(e => e.Name.LocalName == "commandline") &&
            !xml.Descendants("interface").Any(e => (string?)e.Attribute("type") == "hostdev"));
        // A second read catches changes during a long inventory walk. Never overwrite a changed assignment.
        Require(XNode.DeepEquals(xml, await Target(cmd, vm, host)));
        var available = cards.Where(c => !used.Contains(c.Address)).ToArray();
        var assigned = Devices(xml).Select(Assigned).ToArray();
        Require(assigned.Select(a => a.Address).Distinct().Count() == assigned.Length && assigned.All(available.Contains),
            "A PCI device is missing, changed or already in use. Detach it or check its VFIO reservation.");
        return available.Except(assigned).ToArray();
    }

    internal static async Task CheckStartAsync(VirtualCommand cmd, GuestInfo vm, HostInventory host, string root = "")
    {
        var xml = await Target(cmd, vm, host);
        Require(Devices(xml).Any());
        await Candidates(cmd, host, vm, xml, root);
    }

    internal async Task<(PciCard[] Attached, PciCard[] Free, string? Notice)> ListAsync(
        GuestInfo vm, HostInventory host, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var xml = await Target(cmd, vm, host);
        var attached = Devices(xml).Select(Assigned).ToArray();
        try { return (attached, await Candidates(cmd, host, vm, xml, ""), null); }
        catch (InvalidOperationException ex) { return (attached, [], ex.Message); }
    }

    internal string Root { private get; init; } = "";

    private async Task<XElement> Plan(VirtualCommand cmd, PciRequest request, HostInventory host)
    {
        var vm = host.Guests.SingleOrDefault(g => g.Id == request.Guest) ?? throw new InvalidOperationException(Changed);
        var xml = await Target(cmd, vm, host);
        if (!request.Attach)
            return Devices(xml).SingleOrDefault(d => Assigned(d) == request.Card) ?? throw new InvalidOperationException(Changed);
        Require((await Candidates(cmd, host, vm, xml, Root)).Contains(request.Card));
        return Device(request.Card);
    }

    internal async Task<string> ReviewAsync(PciRequest request, HostInventory host, CancellationToken token)
    {
        await Plan(new VirtualCommand(runner, token), request, host);
        var vm = host.Guests.Single(g => g.Id == request.Guest);
        var device = $"{request.Card.Label} {request.Card.Model} at {request.Card.Address}";
        return request.Attach
            ? $"Give {vm.Name} direct control of this device at next start? {device}. Only use a trusted guest. Backups and automatic start require detaching it first."
            : $"Detach {device} from {vm.Name}? The device will stay reserved for virtual machines.";
    }

    internal async Task ApplyAsync(PciRequest request, HostInventory host, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var device = await Plan(cmd, request, host);
        await cmd.Run("virsh", ["--connect", "qemu:///system", request.Attach ? "attach-device" : "detach-device",
            request.Guest.ToString(), "/dev/stdin", "--config"], "Save PCI assignment", input: device.ToString());
        var vm = host.Guests.Single(g => g.Id == request.Guest);
        var xml = await Target(cmd, vm, host);
        Require(Devices(xml).Count(d => Address(d) == request.Card.Address) == (request.Attach ? 1 : 0) &&
            (!request.Attach || Devices(xml).Any(d => Assigned(d) == request.Card)),
            "The saved PCI assignment could not be confirmed. Refresh and check the VM before starting.");
    }
}
