// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using System.Text;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal sealed class VirtualCommand(ILinuxCommandRunner runner, CancellationToken token)
{
    internal async Task<string> Run(string binary, string[] args, string description, int seconds = 20, string? input = null)
    {
        var result = await runner.RunAsync(new LinuxCommandRequest(binary, args, true, TimeSpan.FromSeconds(seconds), description)
        {
            OutputTailCharacters = 256 * 1024,
            StandardInputBytes = input == null ? null : Encoding.UTF8.GetBytes(input)
        }, false, token);
        if (result.ExitCode != 0 || result.WasDryRun || result.StreamingOutputTruncated)
            throw new InvalidOperationException($"{description} failed. Check host permissions, free space and service logs before retrying.");
        return result.StandardOutput.Trim();
    }

    internal Task<string> Virsh(params string[] args) =>
        Run("virsh", ["--connect", "qemu:///system", .. args], $"libvirt {args[0]}", 120);
}

public sealed class VirtualSetup(ILinuxCommandRunner runner)
{
    internal const string Title = "Set up virtualisation";

    internal static string DescribeStage(string? stage) => stage switch
    {
        "prepare" => "Step 1 of 5 · Checking services and package requirements",
        "packages" => "Step 2 of 5 · Downloading and installing packages",
        "service" => "Step 3 of 5 · Starting the virtualisation service",
        "guest" => "Step 4 of 5 · Testing a temporary virtual machine",
        "disk" => "Step 5 of 5 · Checking disk storage",
        "restore" => "Setup failed its checks. Restoring the previous settings…",
        _ => "Waiting for the setup service…"
    };

    internal static async Task<string> ReadStageAsync(CancellationToken token)
    {
        try
        {
            return DescribeStage(await File.ReadAllTextAsync("/run/lms-virtualisation-setup/stage", token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DescribeStage(null);
        }
    }

    internal static string[] Packages(HostInventory host)
    {
        if (!host.Kvm) throw new InvalidOperationException("Enable KVM before installing virtualisation.");
        if (host.Distribution is not ("ubuntu" or "debian") || host.Architecture is not ("x86_64" or "aarch64"))
            throw new InvalidOperationException("Automatic setup supports Ubuntu and Debian on x86-64 and ARM64. Existing libvirt installations can still be inspected.");
        if (host.FreeGiB < 5) throw new InvalidOperationException("Free at least 5 GiB before setup.");
        if (!host.Packages.Contains("libvirt-daemon-system") && (!host.HostRangesComplete ||
            NetworkRanges.Known(host).Any(r => NetworkRanges.Overlaps(r, "192.168.122.0/24")) ||
            host.Bridges.Contains("virbr0")))
            throw new InvalidOperationException("The default virtual network could clash with a bridge or address range. Check host and Docker networks before installing libvirt.");
        return ["socat", "sudo", "ipxe-qemu", "libvirt-daemon-system", "libvirt-clients", "qemu-utils", "cloud-image-utils", "genisoimage", "dnsmasq-base",
            "curl", "gpgv", "ca-certificates", "ebtables",
            .. host.Distribution == "ubuntu" ? new[] { "ubuntu-keyring" } : Array.Empty<string>(),
            .. host.Architecture == "x86_64" ? new[] { "qemu-system-x86", "ovmf" } : new[] { "qemu-system-arm", "qemu-efi-aarch64" }];
    }

    internal static string Preview(string simulation)
    {
        var lines = simulation.Split('\n');
        if (lines.Any(l => l.StartsWith("Remv ") || l.StartsWith("Purg ")))
            throw new InvalidOperationException("Setup would remove installed software. Resolve the package conflicts first.");
        var changes = lines.Where(l => l.StartsWith("Inst ")).ToArray();
        if (changes.Any(l => l.Split(' ', 3).Last().StartsWith('[')) ||
            lines.Count(l => l.StartsWith("Conf ")) != changes.Length)
            throw new InvalidOperationException("Setup needs other system updates first. Review and apply pending updates in Package Updates, then try again.");
        return changes.Length == 0 ? "All required packages are installed." :
            "Install " + string.Join(", ", changes.Select(l => l[5..].Split(" (")[0])) + ".\n" + string.Join("\n", changes);
    }

    private static string[] Install(HostInventory host) =>
        ["--no-remove", "--no-upgrade", "--no-install-recommends", "install", .. Packages(host)];

    internal async Task<string> ReviewAsync(HostInventory host, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var preview = Preview(await cmd.Run("apt-get", ["--simulate", .. Install(host)], "Check package dependencies", 60));
        return $"Set up virtualisation on {host.Os} ({host.Architecture}).\n" +
            "Enable the libvirt socket. Use /var/lib/libvirt/images for guest disks and create the lms-catalogue folder there. Reserve at least 4 GiB for the host plus space for guests.\n" +
            "On a new installation Ubuntu can start a default network (usually 192.168.122.0/24), add a bridge, DHCP, DNS and firewall rules and enable IP forwarding at boot. Guests may reach your server and LAN. This is not an isolated network.\n" +
            "LMS tests a temporary machine without a network or disk, checks storage and keeps the services enabled if both pass. On failure it restores service settings and stops a new, unused default network. Installed packages stay on disk. If resources changed, check Settings before retrying.\n" + preview;
    }

    internal async Task ExecuteAsync(HostInventory host, CancellationToken token)
    {
        // The worker belongs to systemd. Leaving the page or restarting CE cannot
        // interrupt its verification and compensating actions. No user arguments.
        var packages = Packages(host);
        using var stream = typeof(VirtualSetup).Assembly.GetManifestResourceStream("Lms.Virtualisation.Activate")!;
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(token);
        var result = await runner.RunAsync(new LinuxCommandRequest("systemd-run",
            ["--quiet", "--collect", "--wait", "--unit=lms-virtualisation-setup",
             "--property=RuntimeDirectory=lms-virtualisation-setup", "/usr/bin/python3",
             "-I", "-c", script, ..packages], true, TimeSpan.FromMinutes(30), "Enable and verify virtualisation"), false, token);
        if (result is { ExitCode: 42, WasDryRun: false })
            throw new InvalidOperationException("Virtualisation failed its checks. LMS restored the previous service settings. Installed packages remain. Check the lms-virtualisation-setup log before retrying.");
        if (result.ExitCode != 0 || result.WasDryRun)
            throw new InvalidOperationException("LMS could not confirm setup or rollback. Check the lms-virtualisation-setup service log and refresh Settings before trying again.");
    }
}
