// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public enum GuestAction { Start, Shutdown, Restart, ForceStop, Pause, Resume, Enable, Disable, Resize, Eject, Reset, Firmware, ToUefi, ToBios }
public sealed record GuestRequest(Guid Id, GuestAction Action, int Cpus = 0, int MemoryMiB = 0)
{
    internal int? Instance { get; init; }
    internal GuestMedia? Media { get; init; }
}

internal sealed class ShutdownPendingException() : InvalidOperationException(
    "At a BIOS or UEFI menu, use Force stop to turn off the VM.");

public sealed class GuestLifecycle(ILinuxCommandRunner runner)
{
    internal Action<string>? Report { get; set; }

    internal static GuestInfo Target(GuestRequest request, HostInventory host)
    {
        var vm = host.Guests.SingleOrDefault(g => g.Id == request.Id && g.Managed && g.Id != Guid.Empty);
        if (!host.Libvirt || vm == null) throw new InvalidOperationException("Choose a machine created by LMS.");
        bool ok = request.Action switch
        {
            GuestAction.Start or GuestAction.Firmware =>
                (request.Action != GuestAction.Firmware || host.Architecture == "x86_64") &&
                vm.State == "shut off" && host.Kvm && vm.MemoryMiB > 0 &&
                vm.MemoryMiB + Math.Max(1024, host.MemoryMiB / 8) <= host.AvailableMiB,
            GuestAction.Reset or GuestAction.Restart or GuestAction.Shutdown or GuestAction.Pause => vm.State == "running",
            GuestAction.Resume => vm.State == "paused",
            GuestAction.ForceStop => vm.State is ("running" or "paused" or "shutting down") &&
                vm.Instance > 0 && (request.Instance == null || request.Instance == vm.Instance),
            GuestAction.Enable => !vm.Autostart,
            GuestAction.Disable => vm.Autostart,
            GuestAction.ToUefi or GuestAction.ToBios => vm.State == "shut off" && host.Architecture == "x86_64" &&
                host.GuestInventoryComplete && vm.Uefi == (request.Action == GuestAction.ToBios),
            GuestAction.Resize => vm.State == "shut off" && host.GuestInventoryComplete &&
                request.Cpus > 0 && request.Cpus <= host.CpuCount && request.MemoryMiB >= 1024 &&
                request.MemoryMiB <= Provisioner.AvailableMemory(host with { Guests = host.Guests.Where(g => g.Id != vm.Id).ToArray() }),
            GuestAction.Eject => vm.State is "running" or "shut off" &&
                request.Media is { File: not null } && request.Media == vm.Media,
            _ => false
        };
        if (!ok && request.Action == GuestAction.Eject)
            throw new InvalidOperationException("No matching disc is mounted. Refresh the VM and check its media.");
        if (!ok) throw new InvalidOperationException("Check the current machine state, CPU and free memory. Leave at least 1 GiB for the host.");
        return vm;
    }

    internal static string Label(GuestAction action) => action switch
    {
        GuestAction.ToUefi => "Switch to UEFI", GuestAction.ToBios => "Switch to Legacy BIOS",
        GuestAction.Firmware => "Boot to firmware",
        GuestAction.Shutdown => "Shut down", GuestAction.Restart => "Request restart",
        GuestAction.ForceStop => "Force stop", GuestAction.Enable => "Start with host",
        GuestAction.Disable => "Disable automatic start",
        GuestAction.Resize => "Change CPU and memory", GuestAction.Eject => "Eject media",
        _ => action.ToString()
    };

    internal static async Task<XElement> Definition(VirtualCommand cmd, GuestInfo vm, bool live = false)
    {
        var domain = InventoryReader.Xml(await cmd.Virsh(live ? ["dumpxml", vm.Id.ToString()] : ["dumpxml", vm.Id.ToString(), "--inactive"]));
        if (domain?.Name != "domain" || domain.Element("uuid")?.Value != vm.Id.ToString() ||
            domain.Element("name")?.Value != vm.Name ||
            domain.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) == null)
            throw new InvalidOperationException("The saved machine no longer matches this request.");
        return domain;
    }

    private static async Task VerifyPrivate(VirtualCommand cmd, HostInventory host, XElement xml)
    {
        var adapters = xml.Element("devices")!.Elements("interface").ToArray();
        foreach (var nic in adapters)
        {
            var net = host.Networks.FirstOrDefault(n => n.Name == (string?)nic.Element("source")?.Attribute("network"));
            if (net != null) await NetworkPlanner.CheckAdapterAsync(cmd, net, host);
            if (!(net != null && PrivateSwitch.Reserved(net)) &&
                !(((string?)nic.Element("filterref")?.Attribute("filter"))?.StartsWith("lms-private-") == true)) continue;
            if (adapters.Length != 1 || net is not { Active:true } || !PrivateSwitch.From(net).Valid(nic))
                throw new InvalidOperationException("Private networking requires one filtered adapter and a running network.");
            var current = await PrivateSwitch.From(net).Verify(cmd);
            var mac = (string?)nic.Element("mac")?.Attribute("address");
            var ip = (string?)nic.Element("filterref")?.Element("parameter")?.Attribute("value");
            if (!current.Descendants("host").Any(h => (string?)h.Attribute("mac") == mac && (string?)h.Attribute("ip") == ip))
                throw new InvalidOperationException("The private address reservation changed. Check the adapter before starting.");
        }
    }

    private static async Task CheckBoot(VirtualCommand cmd, GuestInfo vm, HostInventory host, XElement xml, GuestAction action)
    {
        if (action == GuestAction.Firmware)
        {
            FirmwareDefinition(xml);
            if (!(await cmd.Virsh("list", "--all", "--persistent", "--without-managed-save", "--state-shutoff", "--uuid"))
                .Split('\n').Contains(vm.Id.ToString()))
                throw new InvalidOperationException("Start normally and shut down fully before opening firmware.");
        }
        await VerifyPrivate(cmd, host, xml);
        if (!xml.Descendants("hostdev").Any(d => (string?)d.Attribute("type") == "pci")) return;
        if (action == GuestAction.Enable)
            throw new InvalidOperationException("Detach PCI devices before enabling automatic start.");
        await GuestPci.CheckStartAsync(cmd, vm, host);
    }

    // This identifies the startup mode only. The guest may already have booted its OS.
    internal static bool StartedWithMenu(XElement xml) =>
        xml.Element("os")?.Element("bootmenu") is { } menu &&
        (string?)menu.Attribute("enable") == "yes" && (string?)menu.Attribute("timeout") == "10000";

    internal static XElement FirmwareDefinition(XElement original)
    {
        var domain = new XElement(original);
        var os = domain.Element("os");
        if ((string?)os?.Element("type")?.Attribute("arch") != "x86_64" ||
            !domain.Descendants("graphics").Any(g => (string?)g.Attribute("type") == "vnc"))
            throw new InvalidOperationException("This machine needs an x86-64 graphical console.");
        os!.Element("bootmenu")?.Remove();
        os.Add(new XElement("bootmenu", new XAttribute("enable", "yes"), new XAttribute("timeout", 10000)));
        return domain;
    }

    private static async Task BootFirmware(VirtualCommand cmd, GuestInfo vm, XElement xml, CancellationToken token)
    {
        // create with the same UUID starts a live override. Never redefine the saved VM.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await cmd.Run("virsh", ["--connect", "qemu:///system", "create", "--validate", "/dev/stdin"],
            "Start with firmware menu", 120, FirmwareDefinition(xml).ToString());
        // Use the running instance ID so a subsequent start cannot receive these keys.
        var instance = await cmd.Virsh("domid", vm.Id.ToString());
        if (!uint.TryParse(instance, out var number) || number == 0 || instance != number.ToString())
            throw new InvalidOperationException("Check the console. The running machine could not be identified.");
        // OVMF initialises the keyboard later than SeaBIOS. Stay within the menu window.
        await Task.Delay(vm.Uefi ? 2000 : 400, token);
        for (var i = 0; i < 4; i++)
        {
            if (elapsed.ElapsedMilliseconds >= 6000)
                throw new InvalidOperationException("Start took longer than expected. Open the console to check the boot screen.");
            await cmd.Virsh("send-key", instance, "--holdtime", "25", "KEY_ESC");
            if (i < 3) await Task.Delay(450, token);
        }
    }

    internal static XElement ChangeFirmware(XElement original, GuestAction action)
    {
        var xml = new XElement(original);
        var os = xml.Element("os") ?? throw new InvalidOperationException("Missing firmware settings.");
        var type = os.Element("type");
        var machine = (string?)type?.Attribute("machine");
        var name = xml.Element("name")?.Value;
        if ((string?)type?.Attribute("arch") != "x86_64" ||
            !(machine == "q35" || machine?.StartsWith("pc-q35-", StringComparison.Ordinal) == true) ||
            xml.Descendants("tpm").Any() || os.Element("kernel") != null || os.Element("bios") != null ||
            os.Element("varstore") != null || os.Element("firmware")?.Elements().Any(e =>
                (string?)e.Attribute("enabled") != "no" || (string?)e.Attribute("name") is not ("secure-boot" or "enrolled-keys")) == true)
            throw new InvalidOperationException("This VM uses custom firmware, a TPM or a different machine type. Leave its settings unchanged.");
        var nvram = os.Element("nvram");
        var loader = os.Element("loader");
        if (action == GuestAction.ToUefi && os.Attribute("firmware") == null && loader == null && nvram == null)
        {
            os.SetAttributeValue("firmware", "efi");
            os.Add(new XElement("firmware", new XElement("feature", new XAttribute("name", "secure-boot"),
                new XAttribute("enabled", "no"))));
        }
        else if (action == GuestAction.ToBios && (string?)os.Attribute("firmware") == "efi" &&
            (string?)loader?.Attribute("type") == "pflash" && (string?)loader.Attribute("secure") != "yes" &&
            nvram?.Value == $"/var/lib/libvirt/qemu/nvram/{name}_VARS.fd")
        {
            // Drop the reference only. libvirt reuses the per-guest variable file on return to UEFI.
            os.Attribute("firmware")!.Remove();
            os.Element("firmware")?.Remove();
            loader.Remove();
            nvram.Remove();
        }
        else throw new InvalidOperationException("Firmware changed or uses a custom store. Refresh and check this VM.");
        return xml;
    }

    private static async Task CheckFirmwareChange(VirtualCommand cmd, GuestInfo vm, XElement xml, GuestAction action)
    {
        ChangeFirmware(xml, action);
        if (!(await cmd.Virsh("list", "--all", "--persistent", "--without-managed-save", "--state-shutoff", "--uuid"))
            .Split('\n').Contains(vm.Id.ToString()))
            throw new InvalidOperationException("Shut down fully before changing firmware. A saved session cannot be converted.");
    }

    internal static async Task WaitForShutdown(Func<Task<bool>> stopped, CancellationToken token, int attempts = 20)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (await stopped()) return;
            await Task.Delay(1000, token);
        }
        if (!await stopped())
            throw new ShutdownPendingException();
    }

    internal static XElement Edit(XElement original, GuestRequest r)
    {
        var xml = new XElement(original);
        if (r.Action != GuestAction.Resize) throw new InvalidOperationException("Expected a resize request.");
        var cpu = xml.Element("vcpu");
        if (cpu == null || cpu.Attribute("current") != null || xml.Element("cpu")?.Element("topology") != null ||
            xml.Element("vcpus") != null || xml.Element("cputune") != null || xml.Element("numatune") != null ||
            xml.Element("maxMemory") != null || xml.Element("memory") == null)
            throw new InvalidOperationException("This machine has custom resource settings. Leave them in libvirt.");
        cpu.SetValue(r.Cpus);
        foreach (var mem in xml.Elements().Where(e => e.Name.LocalName is "memory" or "currentMemory"))
        {
            mem.SetAttributeValue("unit", "KiB");
            mem.SetValue(1024L * r.MemoryMiB);
        }
        return xml;
    }

    private static async Task Eject(VirtualCommand cmd, GuestInfo vm, XElement saved, GuestMedia media)
    {
        var id = vm.Id.ToString();
        var empty = media with { File = null };
        var initial = GuestMedia.Read(saved);
        if (initial != media && initial != empty) throw new InvalidOperationException("The saved drive changed. Refresh the VM.");
        if (vm.State == "running")
        {
            var live = GuestMedia.Read(await Definition(cmd, vm, live: true));
            if (live != empty)
            {
                if (live != media) throw new InvalidOperationException("The mounted disc changed. Refresh the VM.");
                try
                {
                    await cmd.Virsh("change-media", id, media.Target, "--eject", "--live");
                    if (GuestMedia.Read(await Definition(cmd, vm, live: true)) != empty)
                        throw new InvalidOperationException();
                }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException("Could not confirm ejection. The guest may be using the disc. Finish installing, shut down the VM and try again.");
                }
            }
        }
        if (initial == empty) return;
        if (GuestMedia.Read(await Definition(cmd, vm)) != media)
            throw new InvalidOperationException("The saved disc changed. Check the VM before restarting.");
        try
        {
            await cmd.Virsh("change-media", id, media.Target, "--eject", "--config");
            if (GuestMedia.Read(await Definition(cmd, vm)) == empty) return;
        }
        catch (InvalidOperationException) { }
        throw new InvalidOperationException("The disc may still be attached for the next boot. Refresh and eject it with the VM shut down.");
    }

    internal async Task<string> ReviewAsync(GuestRequest request, HostInventory host, CancellationToken token)
    {
        var vm = Target(request, host);
        var cmd = new VirtualCommand(runner, token);
        var xml = await Definition(cmd, vm);
        if (request.Action is GuestAction.Start or GuestAction.Firmware or GuestAction.Enable) await CheckBoot(cmd, vm, host, xml, request.Action);
        if (request.Action is GuestAction.ToUefi or GuestAction.ToBios)
        {
            await CheckFirmwareChange(cmd, vm, xml, request.Action);
            return $"{Label(request.Action)} on {vm.Name}? This does not convert the disk. " +
                (request.Action == GuestAction.ToUefi ? "The installed system needs a UEFI bootloader. Secure Boot will be off. " :
                    "The installed system needs a legacy bootloader. ") +
                "Back up first. If it cannot boot, shut it off and switch back.";
        }
        if (request.Action == GuestAction.Resize) Edit(xml, request);
        if (request.Action == GuestAction.Eject)
            return $"Eject {request.Media!.Name} from {vm.Name}? Finish installing first. The VM disk and downloaded image will be kept.";
        string detail = request.Action switch
        {
            GuestAction.Reset => "Restart immediately without shutting down. Unsaved work will be lost and files may be damaged.",
            GuestAction.ForceStop => "This immediately cuts power. Unsaved changes will be lost and files may be damaged.",
            GuestAction.Resize => $"Change from {vm.Vcpus} vCPUs and {vm.MemoryMiB} MiB to {request.Cpus} vCPUs and {request.MemoryMiB} MiB at the next start. The disk stays the same.",
            GuestAction.Pause => "Connections may time out. The machine still uses memory.",
            GuestAction.Shutdown or GuestAction.Restart => "The guest must accept the request. Refresh to check its progress. LMS will never force it off automatically.",
            _ => "Connected users and published services may be affected."
        };
        return $"{Label(request.Action)} · {vm.Name} ({vm.Id}) · {vm.State}. {detail}";
    }

    internal async Task ExecuteAsync(GuestRequest r, HostInventory host, CancellationToken token)
    {
        var vm = Target(r, host);
        var cmd = new VirtualCommand(runner, token);
        string id = r.Id.ToString();
        var xml = await Definition(cmd, vm);
        if (r.Action is GuestAction.Start or GuestAction.Firmware or GuestAction.Enable) await CheckBoot(cmd, vm, host, xml, r.Action);
        async Task<bool> Listed(string filter) => (await cmd.Virsh("list", "--all", filter, "--uuid")).Split('\n').Contains(id);
        if (vm.State == "shut off" && !await Listed("--state-shutoff"))
            throw new InvalidOperationException("The machine has started. No change was made.");
        switch (r.Action)
        {
            case GuestAction.Enable: case GuestAction.Disable:
                var enable = r.Action == GuestAction.Enable;
                await cmd.Virsh(enable ? ["autostart", id] : ["autostart", id, "--disable"]);
                if (await Listed("--autostart") == enable) return;
                break;
            case GuestAction.Eject:
                await Eject(cmd, vm, xml, r.Media!);
                return;
            case GuestAction.ToUefi:
            case GuestAction.ToBios:
            case GuestAction.Resize:
                var resize = r.Action == GuestAction.Resize;
                if (!resize) await CheckFirmwareChange(cmd, vm, xml, r.Action);
                var updated = resize ? Edit(xml, r) : ChangeFirmware(xml, r.Action);
                Task<string> Define(XElement definition) => cmd.Run("virsh",
                    ["--connect", "qemu:///system", "define", "--validate", "/dev/stdin"], "Save guest settings", 60, definition.ToString());
                await Define(updated);
                try
                {
                    var after = await Definition(cmd, vm);
                    var os = after.Element("os");
                    if (resize ? (int?)after.Element("vcpu") == r.Cpus && (long?)after.Element("memory") == 1024L * r.MemoryMiB :
                        r.Action == GuestAction.ToUefi ? (string?)os?.Attribute("firmware") == "efi" && os.Element("nvram") != null :
                        os != null && os.Attribute("firmware") == null && os.Element("loader") == null && os.Element("nvram") == null) return;
                }
                catch (InvalidOperationException) { }
                await Define(xml);
                throw new InvalidOperationException("The new settings could not be verified. LMS reapplied the original definition.");
            case GuestAction.Reset: await cmd.Virsh("reset", id); return;
            case GuestAction.Restart: await cmd.Virsh("reboot", id); return;
            case GuestAction.Shutdown:
                Report?.Invoke($"Waiting for {vm.Name} to turn off. You can check View console. LMS will not cut power.");
                await cmd.Virsh("shutdown", id);
                await WaitForShutdown(() => Listed("--state-shutoff"), token, vm.FirmwareStart ? 1 : 20);
                return;
            case GuestAction.Pause: await cmd.Virsh("suspend", id); if (await Listed("--state-paused")) return; break;
            case GuestAction.Resume: await cmd.Virsh("resume", id); if (await Listed("--state-running")) return; break;
            case GuestAction.Firmware:
                await BootFirmware(cmd, vm, xml, token);
                if (await Listed("--state-running")) return;
                break;
            case GuestAction.Start: await cmd.Virsh("start", id); if (await Listed("--state-running")) return; break;
            case GuestAction.ForceStop:
                var instance = vm.Instance.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (await cmd.Virsh("domid", id) != instance)
                    throw new InvalidOperationException("This VM has restarted. Refresh before stopping it.");
                await cmd.Virsh("destroy", instance);
                if (await Listed("--state-shutoff")) return;
                break;
        }
        throw new InvalidOperationException("The expected state could not be confirmed. Refresh before trying again.");
    }
}
