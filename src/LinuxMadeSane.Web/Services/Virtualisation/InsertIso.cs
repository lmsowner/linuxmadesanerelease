// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// The request captures the server-side catalogue selection and tray, never a user-entered path.
internal sealed record InsertIso(Guid Guest, ProvisionImage Image, GuestMedia? Tray)
{
    internal static bool Eligible(ProvisionImage image, string architecture) =>
        image.Architecture == architecture && image.Kind == "iso" && image.LocalBytes > 0;

    internal GuestInfo Target(HostInventory host)
    {
        if (!host.Libvirt || Guest == Guid.Empty || host.Guests.SingleOrDefault(g => g.Id == Guest) is not
            { Managed: true, State: "running" or "shut off" } vm || vm.Media != Tray || Tray?.File != null ||
            (vm.State == "running" && Tray == null) || !Eligible(Image, host.Architecture))
            throw new InvalidOperationException("Refresh and choose an empty CD/DVD drive and a compatible ISO.");
        return vm;
    }

    internal void CheckDrive(XElement xml)
    {
        var disks = xml.Element("devices")!.Elements("disk");
        if (Tray != null ? GuestMedia.Read(xml) != Tray :
            disks.Any(d => (string?)d.Attribute("device") == "cdrom" || (string?)d.Element("target")?.Attribute("dev") == "sda"))
            throw new InvalidOperationException("The CD/DVD drive changed or uses custom settings. Refresh and check the VM.");
    }

    private async Task CheckAsync(VirtualCommand cmd, GuestInfo vm)
    {
        var filter = vm.State == "running" ? "--state-running" : "--state-shutoff";
        if (!(await cmd.Virsh("list", "--all", "--persistent", "--without-managed-save", filter, "--uuid"))
            .Split('\n').Contains(Guest.ToString()))
            throw new InvalidOperationException("The machine state changed. Refresh and try again.");
        CheckDrive(await GuestLifecycle.Definition(cmd, vm));
        if (vm.State == "running") CheckDrive(await GuestLifecycle.Definition(cmd, vm, true));
    }

    internal async Task MountAsync(VirtualCommand cmd, GuestInfo vm)
    {
        await CheckAsync(cmd, vm);
        var id = Guest.ToString();
        var mounted = new GuestMedia(Tray?.Target ?? "sda", Image.Source);
        var live = vm.State == "running";
        try
        {
            if (live)
            {
                await cmd.Virsh("change-media", id, mounted.Target, mounted.File!, "--insert", "--live");
                if (GuestMedia.Read(await GuestLifecycle.Definition(cmd, vm, true)) != mounted)
                    throw new InvalidOperationException("Could not verify the live CD/DVD drive.");
                CheckDrive(await GuestLifecycle.Definition(cmd, vm));
            }
            if (Tray == null)
            {
                var drive = new XElement("disk", new XAttribute("type", "file"), new XAttribute("device", "cdrom"),
                    new XElement("driver", new XAttribute("name", "qemu"), new XAttribute("type", "raw")),
                    new XElement("source", new XAttribute("file", Image.Source)),
                    new XElement("target", new XAttribute("dev", "sda"),
                        new XAttribute("bus", Image.Architecture == "aarch64" ? "scsi" : "sata")),
                    new XElement("readonly"));
                await cmd.Run("virsh", ["--connect", "qemu:///system", "attach-device", id, "/dev/stdin", "--config"],
                    "Add CD/DVD drive", input: drive.ToString());
            }
            else await cmd.Virsh("change-media", id, mounted.Target, Image.Source, "--insert", "--config");
            if (GuestMedia.Read(await GuestLifecycle.Definition(cmd, vm)) == mounted) return;
        }
        catch (InvalidOperationException) { }
        throw new InvalidOperationException(live
            ? "Could not confirm insertion for both the running VM and the next boot. Refresh and eject any mounted disc before retrying."
            : "Could not confirm the saved CD/DVD drive. Refresh the VM and check the drive.");
    }
}

public sealed partial class Provisioner
{
    private async Task<ProvisionImage> LocalIsoAsync(InsertIso request, CancellationToken token)
    {
        var image = (await ImagesAsync(token)).SingleOrDefault(i => i.Id == request.Image.Id);
        if (image == null || image != request.Image)
            throw new InvalidOperationException("The selected ISO changed. Refresh Images & ISOs and choose it again.");
        return image;
    }

    internal async Task<string> ReviewInsertAsync(InsertIso request, HostInventory host, CancellationToken token)
    {
        var vm = request.Target(host);
        var image = await LocalIsoAsync(request, token);
        var action = request.Tray == null ? "Add a CD/DVD drive and insert" : "Insert";
        var timing = vm.State == "running" ? "now and at the next boot" : "for the next boot";
        return $"{action} {image.FileName} into {vm.Name} {timing}. LMS will verify the ISO first. Boot order stays the same.";
    }

    internal async Task InsertAsync(InsertIso request, HostInventory host, CancellationToken token)
    {
        var vm = request.Target(host);
        var image = await LocalIsoAsync(request, token);
        await VerifyImageFile(image, token);
        await request.MountAsync(new VirtualCommand(runner, token), vm);
    }
}
