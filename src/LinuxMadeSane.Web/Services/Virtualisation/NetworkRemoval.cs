// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record DeleteNetworkRequest(Guid Id);

public sealed partial class NetworkPlanner
{
    internal async Task<string> ReviewRemovalAsync(DeleteNetworkRequest request, HostInventory host, CancellationToken token)
    {
        var (net, _, segment) = await CheckRemoval(request, host, token);
        var detail = segment != null ? "Remove its address reservations and private filter." :
            net.InternalLan ? "Remove the internal switch. No physical adapter will change." :
            net.Uplink != null ? $"Remove only the virtual network. Keep {net.Uplink.Name} and its host settings." :
            net.Mode == "bridge" ? "The existing LAN bridge will stay in place." :
            $"Remove the NAT bridge and DHCP pool {string.Join(", ", net.DhcpRanges)}.";
        var ranges = net.Subnets.Length == 0 ? "" : " · " + string.Join(", ", net.Subnets);
        return $"Delete {net.Name} ({net.Id}) · {net.Access} · {net.Bridge}{ranges}. " +
            (net.Active ? "Stop this network first. " : "") + detail + " No VM disks will be removed.";
    }

    private async Task<(NetworkInfo Net, XElement Definition, PrivateSwitch? Segment)> CheckRemoval(
        DeleteNetworkRequest request, HostInventory host, CancellationToken token)
    {
        var net = host.Networks.SingleOrDefault(n => n.Id == request.Id);
        if (!host.Libvirt || !host.GuestInventoryComplete || request.Id == Guid.Empty ||
            net is not { Managed: true } || net.Name == "default" ||
            host.Guests.Any(g => g.Networks.Contains(net.Name) || net.Bridge != "" && g.Networks.Contains(net.Bridge)))
            throw new InvalidOperationException("Select an unused LMS network and refresh the machine list first.");
        var id = request.Id.ToString();
        var live = XElement.Parse(await VirshAsync(token, "net-dumpxml", id));
        var saved = XElement.Parse(await VirshAsync(token, "net-dumpxml", id, "--inactive"));
        if ((string?)live.Attribute("connections") is not (null or "0") ||
            (string?)saved.Element("name") != net.Name || ((string?)saved.Element("bridge")?.Attribute("name") ?? "") != net.Bridge ||
            !SameDefinition(live, saved) || Lines(await VirshAsync(token, "net-list", "--uuid")).Contains(id) != net.Active)
            throw new InvalidOperationException("The network is in use or has changed. Refresh and check again.");
        PrivateSwitch? segment = null;
        if (PrivateSwitch.Reserved(net))
        {
            segment = PrivateSwitch.From(net);
            await segment.Verify(new VirtualCommand(runner, token));
        }
        else if (net.InternalLan)
        {
            if (!ManagedInternal(saved, net.Id) || !ManagedInternal(live, net.Id))
                throw new InvalidOperationException("The internal LAN settings changed.");
            if (net.Active) await VerifyInternalAsync(new VirtualCommand(runner, token), net.Id);
        }
        else if (net.Uplink != null)
        {
            if (ManagedUplink(saved, net.Id) != net.Uplink || ManagedUplink(live, net.Id) != net.Uplink)
                throw new InvalidOperationException("The physical connection changed.");
        }
        else if (!ManagedNat(saved, net.Id) && !ManagedLan(saved, net.Id))
            throw new InvalidOperationException("LMS could not verify ownership of this network.");
        // Running XML can omit a saved adapter that will connect on next boot.
        var ids = Lines(await VirshAsync(token, "list", "--all", "--uuid"));
        if (!ids.Order().SequenceEqual(host.Guests.Select(g => g.Id.ToString()).Order()))
            throw new InvalidOperationException("The machine list changed. Refresh before deleting the network.");
        foreach (var guest in ids)
        {
            var xml = InventoryReader.Xml(await VirshAsync(token, "dumpxml", guest, "--inactive"));
            if (xml?.Element("uuid")?.Value != guest || xml.Element("devices") == null ||
                InventoryReader.ReadAdapters(xml).Any(a => a.Network == net.Name || a.Network == net.Bridge) ||
                segment != null && xml.Descendants("filterref").Any(e => (string?)e.Attribute("filter") == segment.Filter))
                throw new InvalidOperationException("Check saved adapters and filters. A machine may still need this network.");
        }
        return (net, saved, segment);
    }

    internal async Task RemoveAsync(DeleteNetworkRequest request, HostInventory host, CancellationToken token)
    {
        var (net, saved, segment) = await CheckRemoval(request, host, token);
        var id = net.Id.ToString();
        if (net.Active) await StopIfUnusedAsync(saved, id, token);
        try
        {
            var current = XElement.Parse(await VirshAsync(token, "net-dumpxml", id, "--inactive"));
            if (!XNode.DeepEquals(saved, current) ||
                !Lines(await VirshAsync(token, "net-list", "--inactive", "--persistent", "--uuid")).Contains(id))
                throw new InvalidOperationException("Network changed. Check its settings before retrying.");
            await VirshAsync(token, "net-undefine", id);
        }
        catch
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (net.Active && Lines(await VirshAsync(recovery.Token, "net-list", "--inactive", "--persistent", "--uuid")).Contains(id) &&
                XNode.DeepEquals(saved, XElement.Parse(await VirshAsync(recovery.Token, "net-dumpxml", id, "--inactive"))))
                await VirshAsync(recovery.Token, "net-start", id);
            throw;
        }
        if (Lines(await VirshAsync(token, "net-list", "--all", "--uuid")).Contains(id))
            throw new InvalidOperationException("The network is still present. Refresh and check its status.");
        if (segment != null)
        {
            var rules = XElement.Parse(await VirshAsync(token, "nwfilter-dumpxml", segment.Filter));
            if (!XNode.DeepEquals(rules, segment.Rules()))
                throw new InvalidOperationException("Deleted the network. The filter changed and was left in place.");
            await VirshAsync(token, "nwfilter-undefine", segment.Filter);
        }
    }
}
