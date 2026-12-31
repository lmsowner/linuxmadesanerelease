// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// A reader lives for one explicit refresh. There is no resident monitor or guest cache.
internal sealed partial class InventoryReader(ILinuxCommandRunner runner, CancellationToken token)
{
    private const int MaxEntries = 128;
    private const long GiB = 1L << 30;
    private readonly HashSet<string> warnings = [];
    private bool routesComplete = true;
    private bool guestsComplete = true;
    private bool sudo;

    private async Task<string?> Query(string executable, bool privileged, params string[] args)
    {
        token.ThrowIfCancellationRequested();
        var command = new LinuxCommandRequest(executable, args, privileged, TimeSpan.FromSeconds(4),
            "Inspect virtualisation host")
        {
            IsOptionalExternalTool = true,
            OutputTailCharacters = 256 * 1024
        };
        var result = await runner.RunAsync(command, false, token);
        return result is { ExitCode: 0, StreamingOutputTruncated: false } ? result.StandardOutput.Trim() : null;
    }

    private Task<string?> Virsh(params string[] args) =>
        Query("virsh", sudo, ["--readonly", "--connect", "qemu:///system", .. args]);

    private static string[] Lines(string? output) => output?.Split('\n',
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string[] Fields(string? line) => line?.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string? Value(string[] lines, string key) =>
        lines.FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal))?[key.Length..].Trim().Trim('"');

    private static long Number(string? raw) =>
        long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static long Memory(string[] info, string key) => Number(Fields(Value(info, key)).FirstOrDefault()) / 1024;

    public async Task<HostInventory> ReadAsync()
    {
        var release = Lines(await Query("cat", false, "/etc/os-release"));
        var distro = Value(release, "ID=") ?? "";
        var arch = await Query("uname", false, "-m") ?? "Unknown";
        var memory = Lines(await Query("cat", false, "/proc/meminfo"));
        var cpus = (int)Math.Min(int.MaxValue, Number(await Query("getconf", false, "_NPROCESSORS_ONLN")));
        var kvm = await Query("test", false, "-c", "/dev/kvm") != null;
        var flags = await Query("grep", false, "-m1", "-E", "^flags[[:space:]]*:", "/proc/cpuinfo");
        var hardware = kvm || Fields(flags).Any(x => x is "svm" or "vmx");
        var nested = await Query("cat", false, "/sys/module/kvm_intel/parameters/nested")
            ?? await Query("cat", false, "/sys/module/kvm_amd/parameters/nested");
        var packages = await Packages(distro);
        var services = await Services();
        var firewall = await Firewall(services);
        var (routes, bridges) = await Routes();
        var docker = await Docker();
        var hostRangesComplete = routesComplete;
        var storage = Fields(Lines(await Query("df", false, "-B1", "--output=size,avail", "/var/lib/libvirt/images")
            ?? await Query("df", true, "-B1", "--output=size,avail", "/var/lib/libvirt/images")
            ?? await Query("df", false, "-B1", "--output=size,avail", "/var/lib")).LastOrDefault());
        var virsh = await Query("virsh", false, "--version") is { Length: > 0 };
        string? list = null;
        if (virsh)
        {
            list = await Virsh("list", "--all", "--uuid");
            if (list == null)
            {
                sudo = true;
                list = await Virsh("list", "--all", "--uuid");
            }
            if (list == null) warnings.Add("Cannot read system libvirt. Check the service, socket and LMS permissions.");
        }
        if (list != null && kvm && Xml(await Virsh("capabilities"))?.Descendants("domain")
            .Any(d => (string?)d.Attribute("type") == "kvm") != true)
        {
            kvm = false;
            warnings.Add("libvirt has not confirmed KVM support.");
        }
        var guests = list != null ? await Guests(list) : [];
        var networks = list != null ? await Networks() : [];
        var pools = list != null ? await Pools() : [];
        if (!routesComplete) warnings.Add("Some address ranges could not be checked. Review host routes and Docker networks.");
        if (!guestsComplete) warnings.Add("The machine inventory is incomplete. Refresh before allocating resources.");
        return new HostInventory(Value(release, "PRETTY_NAME=") ?? "Unknown", distro, arch, hardware, kvm,
            nested switch { "Y" or "1" => "Enabled", "N" or "0" => "Disabled", _ => "Unknown" },
            cpus, Memory(memory, "MemTotal:"), Memory(memory, "MemAvailable:"),
            Number(storage.ElementAtOrDefault(0)) / GiB, Number(storage.ElementAtOrDefault(1)) / GiB,
            packages, services, firewall, bridges, routes, docker, list != null,
            guests, networks, pools, warnings.ToArray())
        {
            WiredUplinks = list == null ? [] : NetworkPlanner.Uplinks(await Query("ip", false, "-j", "-d", "link", "show")),
            VirshInstalled = virsh,
            GuestInventoryComplete = list != null && guestsComplete,
            HostRangesComplete = hostRangesComplete,
            AddressInventoryComplete = list != null && routesComplete
        };
    }

    private async Task<string[]> Packages(string distro)
    {
        if (distro is "debian" or "ubuntu" or "linuxmint" or "pop")
        {
            // Wildcards miss absent packages and cause dpkg-query to discard otherwise usable results.
            var rows = await Query("dpkg-query", false, "-W", "-f=${Package} ${db:Status-Abbrev}\\n");
            if (rows == null) warnings.Add("The installed package list could not be checked.");
            return Lines(rows).Select(Fields).Where(f => f.Length > 1 && f[1] is "ii" or "hi")
                .Select(f => f[0]).Where(RelevantPackage).Take(MaxEntries).ToArray();
        }
        return Lines(await Query("rpm", false, "-qa", "--qf", "%{NAME}\\n")).Where(RelevantPackage).Take(MaxEntries).ToArray();
    }

    private static bool RelevantPackage(string name) => name.StartsWith("qemu", StringComparison.Ordinal)
        || name.StartsWith("libvirt", StringComparison.Ordinal) || name.StartsWith("virt-", StringComparison.Ordinal)
        || name is "virtinst" or "cloud-image-utils" or "ovmf" or "genisoimage" or "xorriso" or "osinfo-db"
        or "libosinfo-bin" or "dnsmasq-base" or "bridge-utils";

    private async Task<string[]> Services()
    {
        var result = await Query("systemctl", false, "show", "--property=Id,LoadState,ActiveState",
            "libvirtd.service", "libvirtd.socket", "virtqemud.service", "virtqemud.socket", "virtnetworkd.socket",
            "virtstoraged.socket", "docker.service", "firewalld.service", "ufw.service", "nftables.service");
        var units = new List<string>();
        foreach (var block in result?.Split("\n\n") ?? [])
        {
            var rows = Lines(block);
            if (Value(rows, "LoadState=") == "loaded" && Value(rows, "Id=") is { } id)
                units.Add($"{id} · {Value(rows, "ActiveState=")}");
        }
        return units.ToArray();
    }

    private async Task<string> Firewall(string[] services)
    {
        var names = new List<string>();
        if (services.Contains("firewalld.service · active")) names.Add("firewalld");
        if ((await Query("ufw", true, "status"))?.StartsWith("Status: active", StringComparison.Ordinal) == true)
            names.Add("UFW");
        if (await Query("nft", true, "list", "tables") is { Length: > 0 }) names.Add("nftables");
        if (await Query("iptables", true, "--version") is { } version)
            names.Add(version.Contains("nf_tables") ? "iptables-nft" : "iptables");
        return names.Count == 0 ? "Unknown" : string.Join(", ", names);
    }

    private static string Cidr(string address)
    {
        var parts = address.Split('/');
        var ip = IPAddress.Parse(parts[0]);
        var bits = ip.GetAddressBytes().Length * 8;
        if (parts.Length > 2 || parts.Length == 2 && (!int.TryParse(parts[1], out var n) || n < 0 || n > bits))
            throw new FormatException();
        return $"{ip}/{(parts.Length == 2 ? parts[1] : bits.ToString(CultureInfo.InvariantCulture))}";
    }

    private async Task<(string[], string[])> Routes()
    {
        var routes = new HashSet<string>();
        var bridges = new List<string>();
        try
        {
            foreach (var family in new[] { "-4", "-6" })
            {
                using var doc = JsonDocument.Parse(await Query("ip", false, "-j", family, "route", "show", "table", "all") ?? "null");
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    if (row.GetProperty("dst").GetString() is { } dst && dst is not ("default" or "::/0" or "0.0.0.0/0"))
                        routes.Add(Cidr(dst));
                }
            }
            using var links = JsonDocument.Parse(await Query("ip", false, "-j", "link", "show", "type", "bridge") ?? "null");
            foreach (var row in links.RootElement.EnumerateArray())
            {
                // Noble iproute2 emits empty objects for links filtered out by type.
                if (!row.EnumerateObject().Any()) continue;
                if (row.GetProperty("ifname").GetString() is { Length: > 0 } name) bridges.Add(name);
                else routesComplete = false;
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            routesComplete = false;
        }
        return (routes.ToArray(), bridges.ToArray());
    }

    private async Task<string[]> Docker()
    {
        if (await Query("docker", false, "--version") == null)
        {
            if (await Query("test", false, "-S", "/var/run/docker.sock") != null) routesComplete = false;
            return [];
        }
        var list = await Query("docker", true, "network", "ls", "-q");
        var ids = Lines(list);
        if (list == null || ids.Length > MaxEntries || ids.Any(id => !Regex.IsMatch(id, "^[a-f0-9]{12,64}$")))
        {
            routesComplete = false;
            return [];
        }
        if (ids.Length == 0) return [];
        var output = await Query("docker", true, ["network", "inspect", "--format",
            "{{range .IPAM.Config}}{{.Subnet}} {{end}}", ..ids]);
        try
        {
            if (output == null) routesComplete = false;
            return Fields(output).Select(Cidr).Distinct().ToArray();
        }
        catch (FormatException) { routesComplete = false; return []; }
    }
}
