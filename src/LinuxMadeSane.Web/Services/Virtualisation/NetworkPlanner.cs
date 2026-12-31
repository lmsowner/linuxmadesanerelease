// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// No request field can supply XML, host routes, firewall policy or an unverified isolation mode.
public sealed record NetworkRequest(string Name, string Bridge, Guid? StartDefaultId = null, string? PrivateRange = null,
    string? NatRange = null, string? Gateway = null, string? DhcpStart = null, string? DhcpEnd = null,
    bool InternalLan = false, WiredUplink? Uplink = null);

public sealed partial class NetworkPlanner(ILinuxCommandRunner runner)
{
    private static bool InterfaceName(string name) =>
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,14}\z");

    public static bool Candidate(string name, HostInventory host) =>
        InterfaceName(name) && host.Bridges.Contains(name) &&
        !Regex.IsMatch(name, @"\A(?:docker|virbr|tailscale|br-[0-9a-f]{12})", RegexOptions.IgnoreCase) &&
        !host.Networks.Any(n => n.Bridge == name);

    public async Task<string> ReviewAsync(NetworkRequest request, HostInventory host, CancellationToken token)
    {
        if (!host.Libvirt)
            throw new InvalidOperationException("Connect to libvirt first.");
        if ((request.InternalLan || request.Uplink != null) &&
                (request.InternalLan && request.Uplink != null || request.StartDefaultId.HasValue ||
                 request.PrivateRange != null || request.NatRange != null || request.Bridge != "") ||
            request.NatRange == null && (request.Gateway != null || request.DhcpStart != null || request.DhcpEnd != null) ||
            request.StartDefaultId.HasValue && (request.PrivateRange != null || request.NatRange != null))
            throw new InvalidOperationException("Choose a single network type.");
        if (request.StartDefaultId.HasValue) return await ReviewDefaultAsync(request, host, token);
        if (!Regex.IsMatch(request.Name, @"\A[A-Za-z][A-Za-z0-9_-]{0,47}\z") || Guid.TryParse(request.Name, out _))
            throw new InvalidOperationException("Start the name with a letter. Use up to 48 letters, numbers, hyphens or underscores.");
        if (host.Networks.Any(n => string.Equals(n.Name, request.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A network already has this name.");
        if (request.InternalLan) return ReviewInternal(request);
        if (request.Uplink != null) return await ReviewUplinkAsync(request, host, token);
        if (request.NatRange != null) return await ReviewNatAsync(request, host, token);
        if (request.PrivateRange is string range)
        {
            PrivateSwitch.Subnet(range);
            if (request.Bridge != "" || !NetworkRanges.Complete(host) || NetworkRanges.Known(host).Any(n => NetworkRanges.Overlaps(n, range)))
                throw new InvalidOperationException("Check all existing routes and choose an unused private range.");
            await VirshAsync(token, "nwfilter-list");
            await new VirtualCommand(runner, token).Run("ebtables", ["--version"], "Check Ethernet filtering");
            return $"Create private network {request.Name} on {range}. Up to 32 machines can talk to each other. " +
                "Only DHCP and address discovery reach the host. No internet, host logins, Edge Gateway, LAN or IPv6. " +
                "A dedicated libvirt filter is required on the only adapter. Use the console for access. Existing machines are unchanged.";
        }
        if (!Candidate(request.Bridge, host))
            throw new InvalidOperationException("Choose an existing LAN bridge that is not already assigned.");
        // The bridge may have changed since the user reviewed the inventory.
        var links = await RunAsync(new LinuxCommandRequest("ip", ["-j", "-d", "link", "show"],
            false, TimeSpan.FromSeconds(5), "Check LAN bridge and uplink"), token);
        if (!WiredBridge(links, request.Bridge, name =>
                !Directory.Exists($"/sys/class/net/{name}/device") ? null :
                    !Directory.Exists($"/sys/class/net/{name}/wireless") &&
                    !Directory.Exists($"/sys/class/net/{name}/phy80211")))
            throw new InvalidOperationException("This bridge needs a working wired connection. LMS will not change your server’s network.");
        return $"Create and start {request.Name} on {request.Bridge} and enable it at boot. " +
               "Guests you attach can reach your LAN and may be reached by other devices. " +
               "Your LAN provides addresses and DNS. LMS leaves host addresses, routes and firewall rules unchanged. " +
               "If activation fails, LMS removes only the new network when it is safe to do so.";
    }

    internal static bool WiredBridge(string json, string bridge, Func<string, bool?> isWired)
    {
        using var document = JsonDocument.Parse(json);
        bool bridgeUp = false, uplink = false;
        foreach (var link in document.RootElement.EnumerateArray())
        {
            if (!link.TryGetProperty("ifname", out var item) || item.GetString() is not string name ||
                !link.TryGetProperty("operstate", out var state) || state.GetString() != "UP") continue;
            if (name == bridge && link.TryGetProperty("linkinfo", out var info) &&
                info.TryGetProperty("info_kind", out var kind) && kind.GetString() == "bridge")
                bridgeUp = true;
            if (link.TryGetProperty("master", out var parent) && parent.GetString() == bridge)
            {
                if (!InterfaceName(name)) return false;
                // Virtual ports are neither a physical uplink nor proof of Wi-Fi.
                var wired = isWired(name);
                if (wired == false) return false;
                if (wired == true) uplink = true;
            }
        }
        return bridgeUp && uplink;
    }

    internal async Task ExecuteAsync(NetworkRequest request, HostInventory host, Guid operationId, CancellationToken token)
    {
        await ReviewAsync(request, host, token);
        if (request.StartDefaultId is Guid id) await StartDefaultAsync(id, token);
        else if (request.PrivateRange != null) await CreatePrivate(request, operationId, token);
        else
        {
            if (request.InternalLan && (host.Bridges.Contains(InternalBridge(operationId)) ||
                host.Networks.Any(n => n.Bridge == InternalBridge(operationId))))
                throw new InvalidOperationException("The internal bridge is in use. Refresh and try again.");
            if (request.NatRange != null && (host.Bridges.Contains(NatBridge(operationId)) ||
                host.Networks.Any(n => n.Bridge == NatBridge(operationId))))
                throw new InvalidOperationException("The new virtual bridge name is in use. Refresh and try again.");
            await DefineAsync(request, operationId, token);
        }
    }

    internal async Task DefineAsync(NetworkRequest request, Guid operationId, CancellationToken token)
    {
        var id = operationId.ToString("D");
        if (operationId == Guid.Empty ||
            Lines(await VirshAsync(token, "net-list", "--all", "--name")).Contains(request.Name, StringComparer.OrdinalIgnoreCase) ||
            Lines(await VirshAsync(token, "net-list", "--all", "--uuid")).Contains(id, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("This network already exists. Refresh the inventory.");

        var xml = Definition(request, operationId);
        // Supply a caller-generated UUID so same-name collisions cannot redefine
        // a pre-existing network. On an uncertain define, do not replay or delete.
        await RunAsync(Command("net-define", "/dev/stdin", "--validate") with
        {
            StandardInputBytes = Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting))
        }, token);
        try
        {
            await OwnedAsync(request, id, token);
            await VirshAsync(token, "net-start", id);
            await VirshAsync(token, "net-autostart", id);
            if (!Lines(await VirshAsync(token, "net-list", "--autostart", "--uuid")).Contains(id))
                throw new InvalidOperationException("Could not verify that the network is running and starts at boot.");
            await OwnedAsync(request, id, token);
            if (request.InternalLan) await VerifyInternalAsync(new VirtualCommand(runner, token), operationId);
        }
        catch (Exception failure)
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = cleanup.Token;
                var network = await OwnedAsync(request, id, ct);
                if (Lines(await VirshAsync(ct, "net-list", "--uuid")).Contains(id))
                    await StopIfUnusedAsync(network, id, ct);
                await OwnedAsync(request, id, ct);
                await VirshAsync(ct, "net-undefine", id);
                if (Lines(await VirshAsync(ct, "net-list", "--all", "--uuid")).Contains(id))
                    throw new InvalidOperationException("The network is still present.");
            }
            catch (Exception rollback)
            {
                throw new InvalidOperationException($"Could not safely remove {request.Name}. Check the network in libvirt before retrying.",
                    new AggregateException(failure, rollback));
            }
            throw new InvalidOperationException($"Activation failed. LMS removed the new network {request.Name}.", failure);
        }
    }

    private async Task StopIfUnusedAsync(XElement network, string id, CancellationToken token)
    {
        if ((string?)network.Attribute("connections") is not (null or "0") ||
            Lines(await VirshAsync(token, "net-port-list", id, "--uuid")).Length != 0)
            throw new InvalidOperationException("The network is in use.");
        await VirshAsync(token, "net-destroy", id);
    }

    private static XElement Marker(Guid id)
    {
        const string ns = "urn:linuxmadesane:virtualisation:1";
        return new XElement("metadata", new XElement(XName.Get("managed", ns),
            new XAttribute("xmlns", ns), new XAttribute("operation", id)));
    }

    internal static async Task CheckAdapterAsync(VirtualCommand cmd, NetworkInfo net, HostInventory host)
    {
        if (!net.InternalLan && !net.Bridge.StartsWith("lmsi", StringComparison.Ordinal) &&
            net.Uplink == null && !(net.Mode == "bridge" && net.Bridge == "")) return;
        var id = net.Id.ToString();
        foreach (var xml in new[] { await cmd.Virsh("net-dumpxml", id), await cmd.Virsh("net-dumpxml", id, "--inactive") })
        {
            var current = InventoryReader.Xml(xml);
            if (current == null || !net.Active || current.Element("name")?.Value != net.Name)
                throw new InvalidOperationException("Check the saved and running network before connecting this adapter.");
            if (net.Uplink != null || net.Mode == "bridge" && net.Bridge == "")
                CheckUplink(current, net, host);
            else if (!net.InternalLan || !ManagedInternal(current, net.Id))
                throw new InvalidOperationException("The internal LAN changed. Check the switch before connecting this adapter.");
        }
        if (net.InternalLan) await VerifyInternalAsync(cmd, net.Id);
    }

    private static XElement Definition(NetworkRequest request, Guid id) =>
        request.InternalLan ? InternalDefinition(request.Name, id) :
        request.Uplink != null ? UplinkDefinition(request, id) :
        request.NatRange != null ? NatDefinition(request, id) : LanDefinition(request.Name, request.Bridge, id);

    private static XElement LanDefinition(string name, string bridge, Guid id) =>
        new("network", new XElement("name", name), new XElement("uuid", id), Marker(id),
            new XElement("forward", new XAttribute("mode", "bridge")),
            new XElement("bridge", new XAttribute("name", bridge)));

    private static bool SameDefinition(XElement xml, XElement expected)
    {
        var copy = new XElement(xml);
        copy.Attribute("connections")?.Remove();
        // libvirt inserts its default source port range into running NAT XML.
        // Accept only this exact expansion, never a custom mapping or device.
        var forward = copy.Element("forward");
        if (XNode.DeepEquals(forward, XElement.Parse("<forward mode='nat'><nat><port start='1024' end='65535'/></nat></forward>")) &&
            XNode.DeepEquals(expected.Element("forward"), XElement.Parse("<forward mode='nat'/>")))
            forward!.ReplaceWith(new XElement("forward", new XAttribute("mode", "nat")));
        return XNode.DeepEquals(copy, expected);
    }

    internal static bool ManagedLan(XElement xml, Guid id) =>
        id != Guid.Empty && xml.Element("name")?.Value is { Length: > 0 } name &&
        (string?)xml.Element("bridge")?.Attribute("name") is string bridge && InterfaceName(bridge) &&
        SameDefinition(xml, LanDefinition(name, bridge, id));

    private async Task<XElement> OwnedAsync(NetworkRequest request, string id, CancellationToken token)
    {
        var uuid = Guid.Parse(id);
        var expected = Definition(request, uuid);
        var network = XElement.Parse(await VirshAsync(token, "net-dumpxml", id));
        var persistent = XElement.Parse(await VirshAsync(token, "net-dumpxml", id, "--inactive"));
        if (!SameDefinition(network, expected) || !SameDefinition(persistent, expected))
            throw new InvalidOperationException("Network settings changed. Refresh before continuing.");
        return network;
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static LinuxCommandRequest Command(params string[] args) =>
        new("virsh", ["--connect", "qemu:///system", .. args], true, TimeSpan.FromSeconds(12), "Manage a libvirt network");
    private Task<string> VirshAsync(CancellationToken token, params string[] args) => RunAsync(Command(args), token);

    private async Task<string> RunAsync(LinuxCommandRequest command, CancellationToken token)
    {
        var result = await runner.RunAsync(command with { OutputTailCharacters = 262144 }, false, token);
        if (result.ExitCode != 0 || result.WasDryRun || result.StreamingOutputTruncated ||
            result.StandardOutput.StartsWith("[Earlier output omitted]", StringComparison.Ordinal) ||
            result.StandardOutput.StartsWith("[Oversized log line omitted]", StringComparison.Ordinal))
            throw new InvalidOperationException($"Could not complete the {command.FileName} check. Refresh the network list before trying again.");
        return result.StandardOutput;
    }
}
