// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record ProvisionRequest(string ImageId, string Name, string Hostname, string Username,
    string PublicKey, string Network, int Cpu, int MemoryMiB, int DiskGiB, bool Autostart,
    bool GuestAgent = true, bool Serial = true, string CpuMode = "host-passthrough", string Nic = "virtio")
{
    public bool UseUefi { get; init; }
    public Guid? NetworkId { get; init; }
}

public sealed record ProvisionSize(string Name, int Cpu, int Ram, int Disk);

public sealed record ProvisionImage(string Id, string Name, string FileName, string Sha256, string Architecture,
    string Kind = "cloud", int MinimumMiB = 1024, int MinimumGiB = 16, string Format = "qcow2",
    bool Uefi = false, string? Signature = null)
{
    internal bool UbuntuRelease { get; init; }
    internal string? DebianSha512 { get; init; }
    internal int DownloadLimitGiB { get; init; } = 2;
    internal string? DownloadBase { get; init; }
    internal string? ArchiveSha256 { get; init; }
    internal long? LocalBytes { get; init; }
    internal Provisioner.Receipt? Download { get; init; }
    internal bool FromLink { get; init; }
    internal bool Downloaded => FromLink || DownloadBase != null || DebianSha512 != null;
    internal bool RequiresNetwork => Kind == "cloud" || HomeAssistant;
    internal bool HomeAssistant { get; init; }
    internal int MinimumCpu { get; init; } = 1;
    internal string Category { get; init; } = "Custom Linux";
    internal string Purpose { get; init; } = "Local image";
    internal string ChecksumLabel => DebianSha512 == null ? $"SHA-256 {Sha256}" : $"SHA-512 {DebianSha512}";
    internal string Source => Downloaded
        ? $"{Provisioner.Catalogue}/{Id}/{FileName}"
        : $"{Provisioner.Catalogue}/{FileName}";
}

public sealed partial class Provisioner(ILinuxCommandRunner runner, IConfiguration configuration, ISftpAuthPolicyService keys)
{
    internal Action<string>? Report { get; set; }
    internal const string Storage = "/var/lib/libvirt/images";
    internal const string Catalogue = Storage + "/lms-catalogue";
    private static bool Identifier(string? s) => s != null &&
        Regex.IsMatch(s, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}\z");
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal ProvisionSize[] Sizes()
    {
        ProvisionSize[] defaults = [new("Micro", 1, 1024, 16), new("Small", 2, 2048, 32),
            new("Medium", 2, 4096, 64), new("Large", 4, 8192, 128), new("Extra Large", 8, 16384, 256)];
        var configured = configuration.GetSection("Virtualisation:Sizes").Get<ProvisionSize[]>() ?? [];
        Require(configured.Length <= defaults.Length && configured.Select(s => s.Name).Distinct().Count() == configured.Length &&
            configured.All(s => defaults.Any(d => d.Name == s.Name) && s.Cpu > 0 && s.Ram >= 512 && s.Disk > 0),
            "Check the machine size settings.");
        return defaults.Select(d => configured.FirstOrDefault(s => s.Name == d.Name) ?? d).ToArray();
    }

    public async Task<IReadOnlyList<ProvisionImage>> ImagesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var images = configuration.GetSection("Virtualisation:Images").Get<ProvisionImage[]>() ?? [];
        Require(images.Length <= 100 && images.Select(i => i.Id).Distinct().Count() == images.Length,
            "Choose up to 100 images and give each a unique identifier.");
        foreach (var i in images)
            Require(Identifier(i.Id) && Identifier(i.FileName) && !string.IsNullOrWhiteSpace(i.Name)
                && i.Name.Length <= 100 && Regex.IsMatch(i.Sha256 ?? "", @"\A[0-9a-fA-F]{64}\z")
                && i.Kind is "cloud" or "iso" or "disk" or "appliance" && i.Format is "qcow2" or "raw"
                && i.Architecture is "x86_64" or "aarch64" && i.MinimumMiB >= 512 && i.MinimumGiB >= 1
                && (i.Signature == null || Identifier(i.Signature)), "Check your local virtual machine image catalogue.");
        var available = images.ToList();
        foreach (string architecture in new[] { "x86_64", "aarch64" })
        {
            foreach (var image in CatalogueFor(architecture))
            {
                Require(images.All(i => i.Id != image.Id), $"The image ID {image.Id} is reserved for {image.Name}.");
                if (image.UbuntuRelease)
                {
                    if (await CachedUbuntuAsync(image, token) is { } cached) available.Add(cached);
                }
                else if (File.Exists(image.Source)) available.Add(image);
            }
        }
        available.AddRange(Imported(Catalogue));
        Require(available.Select(i => i.Id).Distinct().Count() == available.Count, "Check for duplicate image identifiers.");
        for (var i = 0; i < available.Count; i++)
        {
            var image = available[i];
            var receipt = image.Downloaded ? ReadReceipt($"{Catalogue}/{image.Id}") : null;
            var file = new FileInfo(image.Source);
            available[i] = image with
            {
                Download = receipt?.File == image.FileName ? receipt : null,
                LocalBytes = file.Exists && file.LinkTarget == null ? file.Length : null
            };
        }
        return available;
    }

    internal static long AvailableMemory(HostInventory host) =>
        Math.Min(host.AvailableMiB, host.MemoryMiB - host.Guests.Sum(g => g.MemoryMiB)) -
        Math.Max(1024, host.MemoryMiB / 8);

    internal static void Validate(ProvisionRequest r, HostInventory host, ProvisionImage image)
    {
        Require(host.Libvirt && host.Kvm && host.GuestInventoryComplete,
            "Set up KVM and refresh the complete machine list before creating a guest.");
        Require(image.Architecture == host.Architecture, "Choose an image built for this processor.");
        Require(Identifier(r.Name) && r.Name.Length <= 63 &&
            !host.Guests.Any(g => g.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)),
            "Choose a unique machine name using letters, numbers, dots, underscores or hyphens.");
        Require(r.Network == "" ? r.NetworkId == null :
            Identifier(r.Network) && host.Networks.Any(n => n.Active && !PrivateSwitch.Reserved(n) && n.Name == r.Network &&
                n.Id != Guid.Empty && (r.NetworkId == null || r.NetworkId == n.Id)),
            "This network changed or is unavailable. Choose an active network.");
        Require(r.CpuMode is "host-passthrough" or "host-model" && r.Nic is "virtio" or "e1000e",
            "Choose a supported processor and network adapter.");
        Require(r.Cpu >= image.MinimumCpu && r.Cpu <= host.CpuCount, $"Choose at least {image.MinimumCpu} vCPUs within the host capacity.");
        Require(!image.HomeAssistant || !string.IsNullOrEmpty(r.Network), "Choose an active network for Home Assistant setup.");
        long reserved = Math.Max(1024, host.MemoryMiB / 8);
        Require(r.MemoryMiB >= image.MinimumMiB && r.MemoryMiB <= AvailableMemory(host),
            $"Allow at least {image.MinimumMiB} MiB for the guest and keep {reserved} MiB free for the host.");
        Require(r.DiskGiB >= image.MinimumGiB && r.DiskGiB <= host.FreeGiB - 4,
            $"Allow at least {image.MinimumGiB} GiB for this image and keep 4 GiB free for the host.");
        if (image.Kind != "cloud") return;
        Require(r.Network != "", "Choose an active network for the first SSH connection.");
        Require(Regex.IsMatch(r.Hostname ?? "", @"\A[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z"),
            "Use a short host name with lower-case letters, numbers and hyphens.");
        Require(r.Username != "root" && Regex.IsMatch(r.Username ?? "", @"\A[a-z][a-z0-9_-]{0,30}\z"),
            "Choose a named administrator using lower-case letters, numbers, underscores or hyphens.");
        Require(!string.IsNullOrWhiteSpace(r.PublicKey) && r.PublicKey.Length <= 8192, "Select or paste an SSH public key.");
    }

    private async Task<ProvisionImage> CheckAsync(ProvisionRequest request, HostInventory host, CancellationToken token)
    {
        var image = (await ImagesAsync(token)).SingleOrDefault(i => i.Id == request.ImageId)
            ?? throw new InvalidOperationException("Select a trusted catalogue image.");
        Require(!request.UseUefi || image.Kind == "iso" && image.Architecture == "x86_64" && !image.Uefi,
            "This image uses its own firmware settings.");
        Validate(request, host, image);
        if (request.Network != "")
            await NetworkPlanner.CheckAdapterAsync(new VirtualCommand(runner, token),
                host.Networks.Single(n => n.Name == request.Network), host);
        if (image.Kind == "cloud") keys.ValidatePublicKey(request.PublicKey);
        return image;
    }

    public async Task<string> ReviewAsync(ProvisionRequest request, HostInventory host, CancellationToken token)
    {
        var image = await CheckAsync(request, host, token);
        var warning = host.Guests.Sum(g => (long)g.Vcpus) + request.Cpu > host.CpuCount
            ? " Guests will share processor time." : "";
        var login = image.Kind == "cloud"
            ? $" Administrator {request.Username}@{request.Hostname}, SSH key {keys.BuildFingerprint(request.PublicKey)}."
            : " No SSH account will be created.";
        var selected = host.Networks.FirstOrDefault(n => n.Name == request.Network);
        var network = selected == null ? "Disconnected" :
            selected.InternalLan ? $"Internal LAN {selected.Name} ({selected.Id}). Configure DHCP on your firewall VM or set a static address" :
            selected.Uplink is { } port ? $"Physical network {selected.Name} ({selected.Id}) on {port.Name} ({port.Mac}). The VM will be directly reachable. Host access may require the console" :
            $"Network {selected.Name} ({selected.Mode}, {selected.Id}) uses its existing access rules";
        var firmware = image.Architecture == "aarch64" || image.Uefi || request.UseUefi ? "UEFI" : "Legacy BIOS";
        return $"Create and start {request.Name} from {image.Name} with {request.Cpu} vCPU{(request.Cpu == 1 ? "" : "s")}, {request.MemoryMiB} MiB RAM and a {request.DiskGiB} GiB disk. " +
            $"{firmware}. {network}. Start with host {(request.Autostart ? "enabled" : "disabled")}.{login}{warning} " +
            $"The disk grows as it fills. Leave room for other guests. {image.ChecksumLabel}.";
    }

    private async Task<string> Run(string tool, string[] args, string action, CancellationToken token,
        string? input = null, int seconds = 30)
    {
        if (tool is "qemu-img" or "sha256sum" or "sha512sum" or "gpgv" or "prlimit" or "cloud-localds" or "virsh")
            Report?.Invoke(action + "…");
        var command = new LinuxCommandRequest(tool, args, true, TimeSpan.FromSeconds(seconds), action)
        {
            StandardInputBytes = input == null ? null : Encoding.UTF8.GetBytes(input), OutputTailCharacters = 65536
        };
        var result = await runner.RunAsync(command, false, token);
        Require(result.ExitCode == 0 && !result.WasDryRun && !result.StreamingOutputTruncated,
            $"{action} failed. Check host permissions, tools and available storage.");
        return result.StandardOutput.Trim();
    }

    private async Task VerifyImageFile(ProvisionImage image, CancellationToken token)
    {
        string source = image.Source;
        var paths = new List<string>(TrustedFolders);
        if (image.Downloaded) paths.Add($"{Catalogue}/{image.Id}");
        int directories = paths.Count;
        paths.Add(source);
        if (image.UbuntuRelease) paths.AddRange([$"{Catalogue}/{image.Id}/SHA256SUMS", $"{Catalogue}/{image.Id}/SHA256SUMS.gpg"]);
        if (image.Signature != null)
            paths.AddRange([$"{Catalogue}/{image.Signature}", $"{Catalogue}/vendors.gpg"]);
        var rows = (await Run("stat", ["--format=%u:%f", "--", ..paths],
            "Check trusted image locations", token)).Split('\n');
        Require(rows.Length == paths.Count && rows.Select((row, i) => IsTrusted(row, i < directories)).All(x => x),
            "Image files and folders must belong to root. Remove links and group or public write access.");
        if (image.UbuntuRelease)
            Require(await SignedDigestAsync(image, $"{Catalogue}/{image.Id}", token) == image.Sha256,
                "The signed image checksum changed. Review your selection again.");
        string sum = await Run(image.DebianSha512 == null ? "sha256sum" : "sha512sum", [source], "Check image checksum", token, seconds: 1800);
        Require(sum.Split(' ')[0].Equals(image.DebianSha512 ?? image.Sha256, StringComparison.OrdinalIgnoreCase),
            "Image checksum failed. Replace the local copy with a verified vendor image.");
        if (image.Signature != null)
            await Run("gpgv", ["--keyring", $"{Catalogue}/vendors.gpg", $"{Catalogue}/{image.Signature}", source],
                "Verify vendor signature", token);
    }

    private async Task VerifyImage(ProvisionImage image, ProvisionRequest request, CancellationToken token)
    {
        await VerifyImageFile(image, token);
        string source = image.Source;
        long freeBytes = long.Parse((await Run("df", ["--output=avail", "-B1", Storage], "Check storage", token)).Split('\n')[^1].Trim());
        Require(freeBytes / (1L << 30) >= request.DiskGiB + 4L, "The image folder has too little free space.");
        if (image.Kind == "iso") return;
        string json = await Run("qemu-img", ["info", "--output=json", "-f", image.Format, source], "Inspect disk image", token);
        ValidateDisk(json, request.DiskGiB);
    }

    internal static bool IsTrusted(string line, bool directory) =>
        line.StartsWith("0:", StringComparison.Ordinal) &&
        int.TryParse(line.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var mode) &&
        (mode & 0xf012) == (directory ? 0x4000 : 0x8000);

    internal static void ValidateDisk(string json, int diskGiB, bool allowInternalSnapshots = false)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Require(!root.TryGetProperty("backing-filename", out _) &&
                !root.TryGetProperty("full-backing-filename", out _) &&
                !json.Contains("\"data-file\"", StringComparison.Ordinal) &&
                !root.TryGetProperty("encrypted", out _) && (allowInternalSnapshots || !root.TryGetProperty("snapshots", out _)),
            "Choose a standalone, unencrypted disk image without snapshots.");
        long bytes = root.GetProperty("virtual-size").GetInt64();
        Require(bytes > 0 && bytes <= (long)diskGiB << 30, "Choose a larger disk. Existing disks cannot be shrunk.");
    }

    internal async Task ExecuteAsync(ProvisionRequest request, HostInventory host, Guid operationId, CancellationToken token)
    {
        var image = await CheckAsync(request, host, token);
        Require(operationId != Guid.Empty && host.Guests.All(g => g.Id != operationId), "This operation already has a machine.");
        await VerifyImage(image, request, token);
        string directory = Folder(operationId);
        string disk = $"{directory}/disk.qcow2";
        // An exclusive directory claim stops retries from writing to an earlier attempt.
        await Run("mkdir", ["-m", "0700", "--", directory], "Reserve guest storage", token);
        bool definitionAttempted = false;
        try
        {
            if (image.Kind == "iso")
                await Run("qemu-img", ["create", "-f", "qcow2", disk, $"{request.DiskGiB}G"], "Create guest disk", token);
            else
            {
                await Run("qemu-img", ["convert", "-f", image.Format, "-O", "qcow2", image.Source, disk],
                    "Copy guest disk", token, seconds: 3600);
                await Run("qemu-img", ["resize", "-f", "qcow2", disk, $"{request.DiskGiB}G"], "Expand guest disk", token);
            }
            await Run("chmod", ["0600", disk], "Protect guest disk", token);
            if (image.Kind == "cloud")
            {
                string user = $"{directory}/user-data", meta = $"{directory}/meta-data";
                await Run("tee", [user], "Write guest settings", token, CloudConfig(request, keys.NormalizePublicKey(request.PublicKey)));
                await Run("tee", [meta], "Write guest identity", token,
                    $"instance-id: iid-{operationId:N}\nlocal-hostname: {request.Hostname}\n");
                await Run("cloud-localds", [$"{directory}/seed.iso", user, meta], "Prepare cloud-init media", token);
                await Run("chmod", ["0600", $"{directory}/seed.iso"], "Protect guest settings", token);
                await Run("unlink", [user], "Clear guest settings", token);
                await Run("unlink", [meta], "Clear guest identity", token);
            }
            await Run("chmod", ["0711", directory], "Allow the hypervisor to open guest files", token);
            if (request.Network != "")
            {
                var expected = host.Networks.Single(n => n.Name == request.Network);
                await NetworkPlanner.CheckAdapterAsync(new VirtualCommand(runner, token), expected, host);
                var current = await Run("virsh", ["--readonly", "--connect", "qemu:///system", "net-uuid", request.Network],
                    "Verify selected network", token);
                Require(Guid.TryParse(current, out var networkId) && networkId == expected.Id,
                    "The selected network changed while preparing the disk. Refresh and try again.");
            }
            definitionAttempted = true;
            await Run("virsh", ["--connect", "qemu:///system", "define", "--validate", "/dev/stdin"],
                "Register virtual machine", token, Definition(request, image, operationId));
            var uuid = operationId.ToString();
            string actual = await Run("virsh", ["--connect", "qemu:///system", "domname", uuid],
                "Verify virtual machine", token);
            Require(actual == request.Name, "The new machine could not be identified safely.");
            await Run("virsh", ["--connect", "qemu:///system", "start", uuid], "Start virtual machine", token, seconds: 120);
            if (request.Autostart)
                await Run("virsh", ["--connect", "qemu:///system", "autostart", uuid], "Enable automatic startup", token);
            var autostart = await Run("virsh", ["--connect", "qemu:///system", "list", "--all", "--autostart", "--uuid"],
                "Verify automatic startup", token);
            Require(autostart.Split('\n').Contains(uuid) == request.Autostart,
                "Check automatic startup in the machine details.");
            var running = await Run("virsh", ["--connect", "qemu:///system", "list", "--state-running", "--uuid"],
                "Verify guest startup", token);
            Require(running.Split('\n').Contains(uuid), "The guest did not stay running.");
        }
        catch (Exception failure) when (definitionAttempted)
        {
            throw new InvalidOperationException($"Check {request.Name} ({operationId}) in Virtual Machines before retrying. Its files were retained in {directory}.", failure);
        }
        catch
        {
            foreach (var file in new[] { "user-data", "meta-data", "seed.iso", "disk.qcow2" })
                await Run("rm", ["-f", "--", $"{directory}/{file}"], "Remove incomplete guest file", CancellationToken.None);
            await Run("rmdir", ["--", directory], "Release guest storage", CancellationToken.None);
            throw;
        }
    }

    internal static string Folder(Guid id) => $"{Storage}/lms-{id:N}";

    internal static string CloudConfig(ProvisionRequest request, string canonicalKey) =>
        "#cloud-config\n" + JsonSerializer.Serialize(new
        {
            users = new[] { new { name = request.Username, shell = "/bin/bash", lock_passwd = true,
                sudo = "ALL=(ALL) NOPASSWD:ALL", ssh_authorized_keys = new[] { canonicalKey } } },
            ssh_pwauth = false, disable_root = true, ssh_deletekeys = true,
            packages = request.GuestAgent ? new[] { "qemu-guest-agent" } : Array.Empty<string>(),
            // Debian installs a static unit after the virtio port first appeared.
            // Start it once after package installation. The device handles future boots.
            runcmd = request.GuestAgent
                ? new[] { new[] { "systemctl", "start", "qemu-guest-agent.service" } }
                : Array.Empty<string[]>()
        });

    internal static string Definition(ProvisionRequest r, ProvisionImage i, Guid id)
    {
        static XAttribute A(string key, object value) => new(key, value);
        static XElement E(string key, params object?[] items) => new(key, items);
        static XElement Disk(string path, bool cd, string arch) =>
            E("disk", A("type", "file"), A("device", cd ? "cdrom" : "disk"),
                E("driver", A("name", "qemu"), A("type", cd ? "raw" : "qcow2")),
                E("source", A("file", path)), E("target", A("dev", cd ? "sda" : "vda"),
                    A("bus", cd ? arch == "aarch64" ? "scsi" : "sata" : "virtio")), cd ? E("readonly") : null);
        XNamespace lms = "urn:linuxmadesane:virtualisation:1";
        var iso = i.Kind == "iso";
        var arm = i.Architecture == "aarch64";
        var directory = Folder(id);
        return E("domain", A("type", "kvm"), E("name", r.Name), E("uuid", id),
            E("metadata", new XElement(lms + "managed", A("os", i.Name))),
            E("memory", A("unit", "MiB"), r.MemoryMiB), E("vcpu", r.Cpu),
            E("os", arm || i.Uefi || r.UseUefi ? A("firmware", "efi") : null,
                E("type", A("arch", i.Architecture), A("machine", arm ? "virt" : "q35"), "hvm"),
                (i.HomeAssistant || r.UseUefi) && !arm ? E("firmware", E("feature", A("enabled", "no"), A("name", "secure-boot"))) : null,
                E("boot", A("dev", "hd")), iso ? E("boot", A("dev", "cdrom")) : null,
                iso && !arm ? E("bootmenu", A("enable", "yes"), A("timeout", "5000")) : null),
            E("features", E("acpi")), E("cpu", A("mode", r.CpuMode)),
            E("devices", Disk($"{directory}/disk.qcow2", false, i.Architecture),
                arm ? E("controller", A("type", "scsi"), A("model", "virtio-scsi")) : null,
                iso || i.Kind == "cloud" ? Disk(iso ? i.Source : $"{directory}/seed.iso", true, i.Architecture) : null,
                r.Network == "" ? null : E("interface", A("type", "network"), E("source", A("network", r.Network)), E("model", A("type", r.Nic))),
                r.GuestAgent ? E("channel", A("type", "unix"), E("target", A("type", "virtio"), A("name", "org.qemu.guest_agent.0"))) : null,
                // The ARM virt machine has no default PS/2 keyboard or mouse.
                arm ? E("controller", A("type", "usb"), A("model", "qemu-xhci")) : null,
                arm ? E("input", A("type", "keyboard"), A("bus", "usb")) : null,
                arm ? E("input", A("type", "tablet"), A("bus", "usb")) : null,
                r.Serial ? E("console", A("type", "pty")) : null,
                E("graphics", A("type", "vnc"), E("listen", A("type", "socket"))),
                E("video", E("model", A("type", "virtio"))))).ToString(SaveOptions.DisableFormatting);
    }
}
