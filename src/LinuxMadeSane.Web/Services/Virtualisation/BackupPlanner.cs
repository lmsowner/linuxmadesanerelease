// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record BackupRequest(Guid GuestId, Guid? ArchiveId = null, string? NewName = null, bool RestoreNetworks = false, bool RestoreAutostart = false);
internal sealed record BackupEntry(Guid GuestId, Guid ArchiveId, DateTimeOffset Created);

// A recovery copy is never booted or connected automatically. The original and
// archive are read-only inputs. An archive is a standalone disk, not an overlay.
public sealed class BackupPlanner(ILinuxCommandRunner runner)
{
    internal Action<string>? Report { get; set; }
    private const string Store = Provisioner.Storage;
    private const string Prefix = "lms-backup-";
    internal static string Archive(Guid guest, Guid id) => $"{Store}/{Prefix}{guest:N}-{id:N}";
    private sealed record Volume(string Target, Guid Key, int GiB, string Hash, string Stamp);
    private sealed record Adapter(string Network, Guid Id, string Model, bool Down, bool Restricted);
    private sealed record Settings(Guid Original, Guid Archive, string Name, string Architecture, string Os,
        int Cpu, int MemoryMiB, int DiskGiB, bool Uefi, string CpuMode, bool Agent, bool Serial, string Sha256)
    {
        public int Version { get; init; }
        public Volume[] Volumes { get; init; } = [];
        public Adapter[] Adapters { get; init; } = [];
        public string? Firmware { get; init; }
        public string? Seed { get; init; }
        public bool Autostart { get; init; }
        public bool BootMenu { get; init; }
        public bool Optical { get; init; }
        public bool SecureBootOff { get; init; }
        // Preserve the complete original definition for reference. Never submit archive XML to libvirt.
        public string? OriginalXml { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public ProvisionImage Image => new("recovery", Os, "disk.qcow2", Sha256, Architecture, "disk", 512, 1, Uefi: Uefi);
        public ProvisionRequest Request(string name) =>
            new("recovery", name, "", "", "", "", Cpu, MemoryMiB, DiskGiB, false, Agent, Serial, CpuMode);
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal async Task<BackupEntry[]> ListAsync(Guid? guest, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var pattern = guest.HasValue ? $"{Prefix}{guest:N}-*" : $"{Prefix}*";
        var rows = await cmd.Run("find", [Store, "-maxdepth", "1", "-type", "d", "-name", pattern, "-printf", "%f %T@\\n"],
            "List recovery copies");
        var entries = new List<BackupEntry>();
        foreach (var line in rows.Split('\n'))
        {
            if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var fields = line[Prefix.Length..].Split(['-', ' ']);
            if (fields.Length == 3 && Guid.TryParseExact(fields[0], "N", out var original)
                && (guest == null || original == guest) && Guid.TryParseExact(fields[1], "N", out var archive)
                && long.TryParse(fields[2].Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds is > 0 and < 253402300800)
                entries.Add(new(original, archive, DateTimeOffset.FromUnixTimeSeconds(seconds)));
        }
        return entries.OrderByDescending(e => e.Created).Take(100).ToArray();
    }

    private static async Task TrustedAsync(VirtualCommand cmd, string directory, bool archive, string fileName = "disk.qcow2")
    {
        var paths = new List<string> { "/var", "/var/lib", "/var/lib/libvirt", Store, directory, $"{directory}/{fileName}" };
        if (archive) paths.Add($"{directory}/settings.json");
        var rows = (await cmd.Run("stat", ["--format=%u:%f:%h", "--", ..paths], "Check recovery file ownership")).Split('\n');
        Require(rows.Length == paths.Count && rows.Select((line, i) =>
        {
            var last = line.LastIndexOf(':');
            return last > 0 && Provisioner.IsTrusted(line[..last], i < 5) && (i < 5 || line[(last + 1)..] == "1");
        }).All(ok => ok), "Only a private, standalone LMS disk in its original location can be used.");
    }

    private static async Task StoppedAsync(VirtualCommand cmd, Guid guest)
    {
        var stopped = await cmd.Virsh("list", "--all", "--state-shutoff", "--persistent", "--without-managed-save", "--without-checkpoint", "--without-snapshot", "--uuid");
        Require(stopped.Split('\n').Contains(guest.ToString()), "Shut down the machine before making a recovery copy.");
    }

    internal static void ValidateSource(XElement domain, Guid id, string architecture)
    {
        var devices = domain.Element("devices");
        var disks = devices?.Elements("disk").Where(d => (string?)d.Attribute("device") != "cdrom").ToArray() ?? [];
        Require(domain.Name == "domain" && domain.Element("uuid")?.Value == id.ToString() &&
            domain.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) != null &&
            (string?)domain.Element("os")?.Element("type")?.Attribute("arch") == architecture &&
            devices != null && !devices.Elements().Any(e => e.Name.LocalName is "hostdev" or "filesystem" or "tpm") &&
            disks.Length == 1 && (string?)disks[0].Attribute("device") == "disk" && (string?)disks[0].Attribute("type") == "file" &&
            (string?)disks[0].Element("driver")?.Attribute("type") == "qcow2" &&
            (string?)disks[0].Element("source")?.Attribute("file") == $"{Provisioner.Folder(id)}/disk.qcow2" &&
            !disks[0].Elements().Any(e => e.Name.LocalName is "shareable" or "readonly" or "encryption") &&
            !disks[0].Descendants("backingStore").Any(b => b.HasElements || b.HasAttributes),
            "Disk snapshots require one standalone LMS disk without shared devices or a virtual TPM. Use Backups and recovery for multiple disks.");
    }

    private static async Task CheckDiskAsync(VirtualCommand cmd, string file, int diskGiB, bool snapshots = false)
    {
        var json = await cmd.Run("qemu-img", ["info", "-f", "qcow2", "--output=json", file], "Inspect recovery disk");
        Provisioner.ValidateDisk(json, diskGiB, snapshots);
    }

    internal static Task CheckSnapshotSourceAsync(VirtualCommand cmd, Guid id, HostInventory host) =>
        SourceAsync(cmd, new BackupRequest(id), host);

    private static async Task<Settings> SourceAsync(VirtualCommand cmd, BackupRequest request, HostInventory host)
    {
        var guest = host.Guests.SingleOrDefault(g => g.Id == request.GuestId && g.Managed && g.State == "shut off")
            ?? throw new InvalidOperationException("Select a stopped LMS machine.");
        Require(guest.DiskGiB is > 0 and <= int.MaxValue && guest.MemoryMiB is > 0 and <= int.MaxValue,
            "Refresh the machine list to check disk and memory sizes.");
        await StoppedAsync(cmd, guest.Id);
        var domain = InventoryReader.Xml(await cmd.Virsh("dumpxml", guest.Id.ToString(), "--inactive"))
            ?? throw new InvalidOperationException("Unable to read machine settings.");
        ValidateSource(domain, guest.Id, host.Architecture);
        var directory = Provisioner.Folder(guest.Id);
        await TrustedAsync(cmd, directory, false);
        await CheckDiskAsync(cmd, $"{directory}/disk.qcow2", (int)guest.DiskGiB, true);
        return new(guest.Id, Guid.Empty, guest.Name, host.Architecture, guest.Os, guest.Vcpus,
            (int)guest.MemoryMiB, (int)guest.DiskGiB, domain.Element("os")?.Element("nvram") != null,
            (string?)domain.Element("cpu")?.Attribute("mode") ?? "host-passthrough",
            domain.Descendants("channel").Any(c => (string?)c.Element("target")?.Attribute("name") == "org.qemu.guest_agent.0"),
            domain.Descendants("console").Any(), "");
    }


    private const string Vars = "/var/lib/libvirt/qemu/nvram";
    private static string ImageFile(int index) => index == 0 ? "disk.qcow2" : $"disk-{index}.qcow2";
    private static bool Hash(string value) => Regex.IsMatch(value ?? "", @"\A[0-9a-f]{64}\z");
    private static async Task<string> DigestAsync(VirtualCommand cmd, string file) =>
        (await cmd.Run("sha256sum", [file], "Verify recovery checksum", 7200)).Split(' ')[0];

    private async Task<Settings> Capture(VirtualCommand cmd, Guid id, HostInventory host, CancellationToken token)
    {
        var vm = host.Guests.SingleOrDefault(g => g.Id == id && g.Managed && g.State == "shut off")
            ?? throw new InvalidOperationException("Select a stopped LMS machine.");
        await StoppedAsync(cmd, id);
        var raw = await cmd.Virsh("dumpxml", id.ToString(), "--inactive");
        var xml = InventoryReader.Xml(raw) ?? throw new InvalidOperationException("Cannot read VM settings.");
        var devices = xml.Element("devices");
        Require(xml.Element("uuid")?.Value == id.ToString() && xml.Element("name")?.Value == vm.Name &&
            xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) != null &&
            (string?)xml.Element("os")?.Element("type")?.Attribute("arch") == host.Architecture &&
            devices != null && !devices.Elements().Any(x => x.Name.LocalName is "hostdev" or "filesystem" or "tpm") &&
            !xml.Elements().Any(x => x.Name.LocalName == "commandline") && raw.Length <= 65536,
            "Use an LMS machine without passthrough, shared folders, a virtual TPM or custom commands.");
        var disks = devices!.Elements("disk").Where(x => (string?)x.Attribute("device") != "cdrom").ToArray();
        var inventory = (await new GuestDisks(runner).ListAsync(token)).Where(x => x.Guest == id).ToArray();
        Require(disks.Length is >= 1 and <= 16 && disks.Length == inventory.Length,
            "Every attached disk must be an independent LMS disk. No partial backup was made.");
        var volumes = new List<Volume>();
        foreach (var d in disks.OrderBy(x => (string?)x.Element("target")?.Attribute("dev"), StringComparer.Ordinal))
        {
            var target = (string?)d.Element("target")?.Attribute("dev");
            var item = inventory.SingleOrDefault(x => x.Target == target && x.Blocked == null)
                ?? throw new InvalidOperationException("A disk is shared or protected. Check Disks first.");
            var key = Guid.ParseExact(item.Key, "N");
            var dir = Provisioner.Folder(key);
            Require(item.SizeGiB is > 0 and <= 65536 && (string?)d.Element("source")?.Attribute("file") == dir + "/disk.qcow2"
                && !volumes.Any(v => v.Target == target || v.Key == key), "Disk attachments changed. Refresh the VM.");
            await TrustedAsync(cmd, dir, false);
            await CheckDiskAsync(cmd, dir + "/disk.qcow2", (int)item.SizeGiB, true);
            volumes.Add(new(item.Target, key, (int)item.SizeGiB, "", item.Stamp));
        }
        var adapters = devices.Elements("interface").Select(n =>
        {
            var name = (string?)n.Element("source")?.Attribute("network") ?? "";
            var net = host.Networks.SingleOrDefault(x => x.Name == name);
            return new Adapter(name, net?.Id ?? Guid.Empty, (string?)n.Element("model")?.Attribute("type") ?? "",
                (string?)n.Element("link")?.Attribute("state") == "down",
                n.Element("filterref") != null || net == null || PrivateSwitch.Reserved(net) ||
                (string?)n.Attribute("type") != "network" || n.Element("source")?.Attribute("portgroup") != null);
        }).ToArray();
        var os = xml.Element("os")!;
        var vars = os.Element("nvram");
        string? firmware = null, seed = null;
        if (vars != null)
        {
            var expected = vars.Value == Provisioner.Folder(id) + "/nvram.fd" ? vars.Value : $"{Vars}/{vm.Name}_VARS.fd";
            Require(vars.Value == expected && Regex.IsMatch(vm.Name, @"\A[a-zA-Z0-9._-]+\z"),
                "This VM uses a custom firmware store. It cannot be copied safely.");
            var present = await cmd.Run("find", [Path.GetDirectoryName(expected)!, "-maxdepth", "1", "-name", Path.GetFileName(expected), "-print"], "Check firmware");
            if (present.Length > 0)
            {
                var info = await cmd.Run("stat", ["--format=%f:%h:%s", "--", expected], "Check firmware file");
                Require(Regex.IsMatch(info, @"\A8[0-9a-f]{3}:1:[1-9][0-9]{0,8}\z"), "Check the firmware file and links.");
                firmware = await DigestAsync(cmd, expected);
            }
        }
        var media = GuestMedia.Read(xml);
        if (media?.File == Provisioner.Folder(id) + "/seed.iso")
        {
            await TrustedAsync(cmd, Provisioner.Folder(id), false, "seed.iso");
            seed = await DigestAsync(cmd, media.File);
        }
        Require(vm.MemoryMiB is >= 512 and <= int.MaxValue && vm.Vcpus > 0 && adapters.Length <= 4,
            "Check the VM's CPU, memory and adapters.");
        return new(id, Guid.Empty, vm.Name, host.Architecture, vm.Os, vm.Vcpus, (int)vm.MemoryMiB,
            volumes.Sum(v => v.GiB), vars != null || (string?)os.Attribute("firmware") == "efi",
            (string?)xml.Element("cpu")?.Attribute("mode") ?? "host-passthrough",
            devices.Elements("channel").Any(c => (string?)c.Element("target")?.Attribute("name") == "org.qemu.guest_agent.0"),
            devices.Elements("console").Any(), "")
        {
            Version = 2, Volumes = volumes.ToArray(), Adapters = adapters, Autostart = vm.Autostart,
            BootMenu = (string?)os.Element("bootmenu")?.Attribute("enable") == "yes",
            Firmware = firmware, Seed = seed, Optical = media != null, OriginalXml = raw,
            SecureBootOff = os.Descendants("feature").Any(f => (string?)f.Attribute("name") == "secure-boot" &&
                (string?)f.Attribute("enabled") == "no")
        };
    }

    private async Task<Settings> Plan(VirtualCommand cmd, BackupRequest r, HostInventory host, CancellationToken token)
    {
        Require(host.Libvirt && host.GuestInventoryComplete && r.GuestId != Guid.Empty, "Refresh the machine list.");
        Settings s;
        if (r.ArchiveId is Guid archive)
        {
            var folder = Archive(r.GuestId, archive);
            await TrustedAsync(cmd, folder, true);
            var json = await cmd.Run("cat", ["--", $"{folder}/settings.json"], "Read backup settings");
            s = JsonSerializer.Deserialize<Settings>(json) ?? throw new InvalidOperationException("Cannot read backup settings.");
            Require(s.Original == r.GuestId && s.Archive == archive && archive != Guid.Empty && Hash(s.Sha256),
                "Backup details do not match this recovery copy.");
            if (s.Version == 0)
            {
                Require(s.Volumes is { Length: 0 } && s.Firmware == null && s.Seed == null, "Invalid legacy copy.");
                s = s with { Volumes = [new("vda", s.Original, s.DiskGiB, s.Sha256, "")] };
            }
            else
            {
                Require(s.Version == 2 && s.Volumes is { Length: >= 1 and <= 16 } && s.Volumes[0].Hash == s.Sha256 &&
                    s.Adapters is { Length: <= 4 } && (s.Firmware == null || s.Uefi && Hash(s.Firmware)) &&
                    (s.Seed == null || Hash(s.Seed)), "Incomplete backup settings.");
                await TrustedAsync(cmd, folder, false, "settings.sha256");
                Require(await DigestAsync(cmd, folder + "/settings.json") ==
                    await cmd.Run("cat", [folder + "/settings.sha256"], "Verify backup settings"), "Settings checksum failed.");
            }
            Require(s.Volumes.All(v => v.GiB is > 0 and <= 65536 && Hash(v.Hash) && Regex.IsMatch(v.Target, @"\Avd[a-p]\z")) &&
                s.Volumes.Select(v => v.Target).Distinct().Count() == s.Volumes.Length && s.Volumes.Sum(v => v.GiB) == s.DiskGiB,
                "Invalid disk list in this backup.");
            Provisioner.Validate(s.Request(r.NewName ?? ""), host, s.Image);
            if (r.RestoreNetworks)
            {
                foreach (var a in s.Adapters)
                {
                    var net = host.Networks.SingleOrDefault(n => n.Name == a.Network && n.Id == a.Id && n.Active);
                    Require(!a.Restricted && a.Id != Guid.Empty && net != null && !PrivateSwitch.Reserved(net) &&
                        a.Model is "virtio" or "e1000e", "Restore offline and reconnect private, changed or missing networks manually.");
                    await NetworkPlanner.CheckAdapterAsync(cmd, net!, host);
                }
            }
        }
        else s = await Capture(cmd, r.GuestId, host, token);
        var free = await cmd.Run("df", ["--output=avail", "-B1", Store], "Check recovery storage");
        Require(long.TryParse(free.Split('\n')[^1].Trim(), out var bytes) &&
            bytes / (1L << 30) >= s.DiskGiB + 4L, "Allow the full disk capacity and 4 GiB for the host.");
        return s;
    }

    public async Task<string> ReviewAsync(BackupRequest r, HostInventory host, CancellationToken token)
    {
        var s = await Plan(new(runner, token), r, host, token);
        var disks = string.Join(", ", s.Volumes.Select(v => $"{v.Target} ({v.GiB} GiB)"));
        var details = $"{s.Cpu} vCPU, {s.MemoryMiB} MiB RAM. Disks · {disks}. " +
            (s.Firmware != null ? "Includes UEFI settings. " : "") +
            (s.Seed != null ? "Includes cloud-init media. " : "") +
            (s.Adapters.Length > 0 ? "Adapters · " + string.Join(", ", s.Adapters.Select(a => a.Network)) + ". " : "");
        if (r.ArchiveId == null)
            return $"Back up {s.Name} on this host. {details}Keep it shut down. Installer ISOs and snapshot history are excluded. Copy the backup off this host.";
        return $"Restore {s.Name} as {r.NewName}. {details}The new VM stays stopped with " +
            (r.RestoreNetworks && s.Adapters.Length > 0 ? "fresh MAC addresses" : "no network") +
            (r.RestoreAutostart && s.Autostart ? " and automatic startup enabled. " : " and automatic startup off. ") +
            "It keeps the original accounts, keys and guest IP settings. Avoid running both copies on the same network.";
    }

    private static XElement RestoreDefinition(Settings s, BackupRequest r, Guid id, string[] disks)
    {
        var xml = XElement.Parse(Provisioner.Definition(s.Request(r.NewName!), s.Image, id));
        var devices = xml.Element("devices")!;
        var pattern = devices.Element("disk")!;
        for (int i = 0; i < disks.Length; i++)
        {
            var copy = new XElement(pattern);
            copy.Element("source")!.SetAttributeValue("file", disks[i]);
            copy.Element("target")!.SetAttributeValue("dev", s.Volumes[i].Target);
            pattern.AddBeforeSelf(copy);
        }
        pattern.Remove();
        var os = xml.Element("os")!;
        if (s.BootMenu) os.Add(new XElement("bootmenu", new XAttribute("enable", "yes"), new XAttribute("timeout", "5000")));
        if (s.Firmware != null) os.Add(new XElement("nvram", Provisioner.Folder(id) + "/nvram.fd"));
        if (s.SecureBootOff) os.Add(new XElement("firmware", new XElement("feature",
            new XAttribute("enabled", "no"), new XAttribute("name", "secure-boot"))));
        if (s.Optical)
        {
            devices.Add(new XElement("disk", new XAttribute("type", "file"), new XAttribute("device", "cdrom"),
                new XElement("driver", new XAttribute("name", "qemu"), new XAttribute("type", "raw")),
                s.Seed == null ? null : new XElement("source", new XAttribute("file", Provisioner.Folder(id) + "/seed.iso")),
                new XElement("target", new XAttribute("dev", "sda"), new XAttribute("bus", s.Architecture == "aarch64" ? "scsi" : "sata")),
                new XElement("readonly")));
            if (s.Seed == null) os.Add(new XElement("boot", new XAttribute("dev", "cdrom")));
        }
        if (r.RestoreNetworks)
            foreach (var a in s.Adapters)
                devices.Add(new XElement("interface", new XAttribute("type", "network"),
                    new XElement("source", new XAttribute("network", a.Network)),
                    new XElement("model", new XAttribute("type", a.Model)),
                    a.Down ? new XElement("link", new XAttribute("state", "down")) : null));
        return xml;
    }

    internal async Task ExecuteAsync(BackupRequest r, HostInventory host, Guid operationId, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var s = await Plan(cmd, r, host, token);
        bool restore = r.ArchiveId.HasValue;
        Require(operationId != Guid.Empty && host.Guests.All(g => g.Id != operationId), "Choose a new recovery operation.");
        var archive = Archive(r.GuestId, r.ArchiveId ?? operationId);
        var folder = restore ? Provisioner.Folder(operationId) : $"{Store}/.backup-{operationId:N}";
        var paths = s.Volumes.Select((v, i) => restore
            ? (i == 0 ? folder : Provisioner.Folder(Guid.NewGuid())) + "/disk.qcow2"
            : folder + "/" + ImageFile(i)).ToArray();
        var sources = s.Volumes.Select((v, i) => restore
            ? archive + "/" + ImageFile(i) : Provisioner.Folder(v.Key) + "/disk.qcow2").ToArray();
        var extras = new List<(string Source, string File, string Digest)>();
        if (s.Firmware != null) extras.Add((restore ? archive + "/nvram.fd" :
            InventoryReader.Xml(s.OriginalXml!)!.Element("os")!.Element("nvram")!.Value, "nvram.fd", s.Firmware));
        if (s.Seed != null) extras.Add(((restore ? archive : Provisioner.Folder(r.GuestId)) + "/seed.iso", "seed.iso", s.Seed));
        if (restore)
        {
            for (int i = 0; i < sources.Length; i++)
            {
                Report?.Invoke($"Verifying disk {i + 1} of {sources.Length} · {s.Volumes[i].Target}");
                await TrustedAsync(cmd, archive, false, ImageFile(i));
                Require(await DigestAsync(cmd, sources[i]) == s.Volumes[i].Hash,
                    $"Checksum failed for {s.Volumes[i].Target}. Choose another backup.");
                await CheckDiskAsync(cmd, sources[i], s.Volumes[i].GiB);
            }
            foreach (var item in extras)
            {
                await TrustedAsync(cmd, archive, false, item.File);
                Require(await DigestAsync(cmd, item.Source) == item.Digest, "Firmware or cloud-init checksum failed.");
            }
        }

        var reserved = new List<string>();
        bool publishing = false;
        try
        {
            foreach (var dir in paths.Select(p => Path.GetDirectoryName(p)!).Distinct())
            {
                await cmd.Run("mkdir", ["-m", "0700", "--", dir], "Reserve recovery folder");
                reserved.Add(dir);
            }
            var copies = new List<Volume>();
            for (int i = 0; i < paths.Length; i++)
            {
                Report?.Invoke($"Copying and checking disk {i + 1} of {paths.Length} · {s.Volumes[i].Target}");
                var disk = paths[i];
                if (!restore) await StoppedAsync(cmd, r.GuestId);
                await cmd.Run("qemu-img", ["convert", "-f", "qcow2", "-O", "qcow2", sources[i], disk], "Copy recovery disk", 7200);
                await cmd.Run("chmod", ["0600", disk], "Protect recovery disk");
                await CheckDiskAsync(cmd, disk, s.Volumes[i].GiB);
                await cmd.Run("qemu-img", ["check", "-f", "qcow2", disk], "Check recovery disk", 7200);
                await cmd.Run("qemu-img", ["compare", "-f", "qcow2", "-F", "qcow2", sources[i], disk], "Compare recovery disk", 7200);
                if (!restore)
                {
                    var hash = await DigestAsync(cmd, disk);
                    Require(Hash(hash), "Could not calculate the recovery checksum.");
                    copies.Add(s.Volumes[i] with { Hash = hash });
                }
            }
            Report?.Invoke("Verifying machine settings…");
            foreach (var item in extras)
            {
                var file = folder + "/" + item.File;
                await cmd.Run("cp", ["-P", "--", item.Source, file], "Copy firmware or cloud-init media");
                await TrustedAsync(cmd, folder, false, item.File);
                await cmd.Run("chmod", ["0600", file], "Protect guest settings");
                Require(await DigestAsync(cmd, file) == item.Digest, "Firmware or cloud-init changed during recovery.");
            }
            if (!restore)
            {
                var manifest = s with { Archive = operationId, Volumes = copies.ToArray(), Sha256 = copies[0].Hash };
                await cmd.Run("tee", [folder + "/settings.json"], "Save recovery settings", input: JsonSerializer.Serialize(manifest));
                var digest = await DigestAsync(cmd, folder + "/settings.json");
                Require(Hash(digest), "Could not verify settings.");
                await cmd.Run("tee", [folder + "/settings.sha256"], "Save settings checksum", input: digest);
                Require(JsonSerializer.Serialize(s) == JsonSerializer.Serialize(await Capture(cmd, r.GuestId, host, token)),
                    "The VM changed during backup. No backup was published.");
                await cmd.Run("mv", ["--no-clobber", "--no-target-directory", "--", folder, archive], "Save verified recovery copy");
                publishing = true;
                await cmd.Run("test", ["!", "-e", folder], "Check archive was saved");
                await TrustedAsync(cmd, archive, true);
                return;
            }
            foreach (var dir in reserved) await cmd.Run("chmod", ["0711", dir], "Allow guest disk access");
            var definition = RestoreDefinition(s, r, operationId, paths);
            publishing = true;
            await cmd.Run("virsh", ["--connect", "qemu:///system", "define", "--validate", "/dev/stdin"], "Register recovery machine",
                input: definition.ToString());
            var xml = InventoryReader.Xml(await cmd.Virsh("dumpxml", operationId.ToString(), "--inactive"))
                ?? throw new InvalidOperationException("Check the newly restored machine.");
            var restored = xml.Descendants("disk").Where(d => (string?)d.Attribute("device") == "disk").ToArray();
            Require(xml.Element("uuid")?.Value == operationId.ToString() && xml.Element("name")?.Value == r.NewName &&
                restored.Length == paths.Length && s.Volumes.Select((v,i) => restored.Any(d =>
                    (string?)d.Element("target")?.Attribute("dev") == v.Target &&
                    (string?)d.Element("source")?.Attribute("file") == paths[i])).All(ok => ok) &&
                xml.Descendants("interface").Count() == (r.RestoreNetworks ? s.Adapters.Length : 0),
                "Check restored machine settings.");
            await StoppedAsync(cmd, operationId);
            if (s.Autostart && r.RestoreAutostart)
            {
                await cmd.Virsh("autostart", operationId.ToString());
                Require((await cmd.Virsh("list", "--all", "--autostart", "--uuid")).Split('\n').Contains(operationId.ToString()),
                    "Check automatic startup on the restored VM.");
            }
        }
        catch (Exception ex) when (publishing)
        {
            throw new InvalidOperationException($"Check recovery operation {operationId} before retrying. Files have been retained.", ex);
        }
        catch
        {
            var cleanup = new VirtualCommand(runner, CancellationToken.None);
            foreach (var dir in reserved)
            {
                var files = paths.Where(p => Path.GetDirectoryName(p) == dir).ToArray();
                await cleanup.Run("rm", ["-f", "--", ..files, dir + "/settings.json", dir + "/settings.sha256",
                    dir + "/nvram.fd", dir + "/seed.iso"], "Remove incomplete recovery files");
                await cleanup.Run("rmdir", ["--", dir], "Release recovery folder");
            }
            throw;
        }
    }
}
