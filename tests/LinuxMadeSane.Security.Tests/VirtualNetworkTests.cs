// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LinuxMadeSane.Web.Components.Ui;
using System.Text;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests;

public sealed class VirtualNetworkTests
{
    private static readonly HostInventory Host = new("Ubuntu", "ubuntu", "x86_64", true, true, "yes",
        2, 4000, 2400, 100, 50, [], [], "ufw", ["br0", "virbr0", "docker0", "br-ffeeddccbbaa", "br1"],
        ["192.168.0.0/16", "10.0.1.2", "fd00::/8"], ["172.16.0.0/12"], true,
        [], [new("existing", "bridge", ["10.0.0.0/24"], "br1", true)], [], [])
        { AddressInventoryComplete = true };

    private static readonly NetworkRequest Request = new("lab", "br0");
    private const string Links = """
        [{"ifname":"br0","operstate":"UP","linkinfo":{"info_kind":"bridge"}},
         {"ifname":"en0","operstate":"UP","master":"br0"}]
        """;

    private sealed class FixtureNavigation : NavigationManager
    {
        public FixtureNavigation() => Initialize("https://lms.example.test/", "https://lms.example.test/virtualisation");
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new InvalidOperationException();
    }

    [Fact]
    public void VmOrderSortsDisplayedColumnsBothWaysWithoutChangingInventory()
    {
        var a = new GuestInfo(Guid.NewGuid(), "vm-2", "running", "Linux 9", 2, 512, 8, 0,
            ["fe80::a", "10.0.0.2"], ["lan"], false, true) { Adapters = [new("lan", "virtio", "a", false)] };
        var b = new GuestInfo(Guid.NewGuid(), "vm-10", "shut off", "Linux 10", 12, 10240, 128, 0,
            ["10.0.0.11"], ["wan"], false, true) { Adapters = [new("wan", "virtio", "b", false)] };
        var host = Host with { Guests = [b, a] };
        foreach (var column in Enum.GetValues<VmOrder.Column>())
        {
            var order = new VmOrder();
            if (column != order.Active) order.Select(column);
            Assert.Equal([a, b], order.Rows(host).ToArray());
            order.Select(column);
            Assert.Equal([b, a], order.Rows(host).ToArray());
            order.Select(column);
            Assert.Equal([a, b], order.Rows(host).ToArray());
        }
        Assert.Same(b, host.Guests[0]);
    }

    [Fact]
    public void VmAddressesSortNumericallyWithMissingLastAndStableNameTies()
    {
        var a = new GuestInfo(Guid.NewGuid(), "vm-1", "running", "Linux", 2, 512, 8, 0, ["fe80::f"], [], false, true);
        var b = a with { Name = "vm-2", Addresses = ["fe80::10"] };
        var c = a with { Name = "vm-3", Addresses = [] };
        var host = Host with { Guests = [c, b, a] };
        var order = new VmOrder();
        order.Select(VmOrder.Column.Address);
        Assert.Equal([a, b, c], order.Rows(host).ToArray());
        order.Select(VmOrder.Column.Address);
        Assert.Equal([b, a, c], order.Rows(host).ToArray());
        order.Select(VmOrder.Column.Cpu);
        Assert.False(order.Descending);
        Assert.Equal([a, b, c], order.Rows(host).ToArray());
    }

    [Theory]
    [InlineData(true, true, true, ">Connect<")]
    [InlineData(true, true, false, "Start network")]
    [InlineData(false, true, true, "View only")]
    [InlineData(true, false, true, "managed outside LMS")]
    public async Task InlineNetworkSettingsRespectAccessAndNetworkState(bool canChange, bool managed, bool active, string expected)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<NavigationManager>(new FixtureNavigation()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var guest = new GuestInfo(Guid.NewGuid(), "client", "shut off", "Linux", 1, 1024, 16, 1, [], [], false, managed);
        var host = Host with
        {
            GuestInventoryComplete = true, Guests = [guest],
            Networks = [new("default", "nat", ["192.168.122.1/24"], "virbr0", active) { Id = Guid.NewGuid() }]
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Host"] = host, ["Guest"] = guest, ["Section"] = VmMachinePanel.Pane.Network, ["CanChange"] = canChange
            });
            return (await renderer.RenderComponentAsync<VmMachinePanel>(parameters)).ToHtmlString();
        });
        Assert.Contains(expected, html);
        Assert.DoesNotContain("role=\"dialog\"", html);
        Assert.Equal(managed && canChange, html.Contains("aria-label=\"Network\""));
        Assert.Equal(managed && canChange, html.Contains("<select"));
        Assert.Equal(managed && canChange && active, html.Contains(">Connect<"));
        Assert.Equal(managed && canChange, html.Contains("role=\"tablist\""));
        if (!managed || !canChange) Assert.DoesNotContain("<button", html);
        else
        {
            Assert.Contains("data-tab-value=\"Disks\"", html);
            Assert.Contains("data-tab-value=\"Hardware\"", html);
            Assert.Equal(7, html.Split("role=\"tab\"").Length - 1);
            Assert.Contains("data-tab-value=\"Network\" aria-selected=\"true\"", html);
            Assert.Contains("role=\"tabpanel\"", html);
        }
    }

    [Theory]
    [InlineData(false, "Start network")]
    [InlineData(true, "Add adapter")]
    public async Task RunningMachineWithoutAdaptersCanStartThenAttachToDefault(bool active, string action)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var machine = Guid.NewGuid();
        var host = Host with
        {
            GuestInventoryComplete = true,
            Networks = [new("default", "nat", ["192.168.122.1/24"], "virbr0", active)
                { Id = Guid.NewGuid(), Gateways = ["192.168.122.1"], DhcpRanges = ["192.168.122.2 – 192.168.122.254"] }],
            Guests = [new(machine, "vm-01", "running", "Linux", 1, 1024, 16, 1, [], [], false, true)]
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Host"] = host, ["Machine"] = machine.ToString() });
            return (await renderer.RenderComponentAsync<VmNetworks>(parameters)).ToHtmlString();
        });
        Assert.Contains("No adapter", html);
        Assert.Contains("192.168.122.254", html);
        Assert.Contains(action, html);
        Assert.DoesNotContain("Delete network", html);
        Assert.Equal(active, html.Contains("aria-label=\"Add adapter\"") || html.Contains(">Add adapter<"));
    }

    [Fact]
    public async Task TabShowsNetworkWarningsSubnetSuggestionAndEscapesMachineNames()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var host = Host with
        {
            Networks = [.. Host.Networks, new("default", "nat", ["192.168.122.0/24"], "virbr0", true)],
            Guests = [new(Guid.NewGuid(), "<test>", "running", "Linux", 2, 1024, 4, 1, [], ["existing", "default"], false, false)]
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Host"] = host });
            return (await renderer.RenderComponentAsync<VmNetworks>(parameters)).ToHtmlString();
        });
        Assert.Contains("&lt;test&gt;", html);
        Assert.Contains("Check LAN access", html);
        Assert.Contains("several network connections", html);
        Assert.Contains("10.0.2.0/24", html);
        Assert.Contains("These profiles are unavailable", html);
    }

    [Fact]
    public void SubnetSuggestionIncludesDockerGuestsHostRoutesAndIncompleteDiscovery()
    {
        Assert.Equal("10.0.2.0/24", NetworkRanges.Suggest(Host));
        Assert.Null(NetworkRanges.Suggest(Host with { AddressInventoryComplete = false }));
        Assert.Null(NetworkRanges.Suggest(Host with { DockerNetworks = ["invalid"] }));
        Assert.Null(NetworkRanges.Suggest(Host with { Routes = ["0.0.0.0/0"] }));
        Assert.Null(NetworkRanges.Suggest(Host with { Routes = ["10.0.0.0/8", "192.168.0.0/16"] }));
        Assert.Equal("192.168.1.0/24", NetworkRanges.Suggest(Host with { Routes = ["192.168.0.255/32"] }));
    }

    [Theory]
    [InlineData("100.64.0.0/10", "100.70.49.8", true)]
    [InlineData("10.0.0.0/24", "10.0.1.0/24", false)]
    [InlineData("fc00::/7", "fd01::/64", true)]
    [InlineData("fd01::/64", "fc00::/7", true)]
    [InlineData("fd01::/64", "192.168.0.0/16", false)]
    public void RouteOverlap(string left, string right, bool expected) =>
        Assert.Equal(expected, NetworkRanges.Overlaps(left, right));

    [Fact]
    public void OnlyActiveWiredUplinksOnTheSelectedBridgeQualify()
    {
        Assert.True(NetworkPlanner.WiredBridge(Links, "br0", name => name == "en0"));
        Assert.False(NetworkPlanner.WiredBridge(Links, "br0", _ => false));
        var extraPort = Links[..^1] + """,{"ifname":"tap0","operstate":"UP","master":"br0"}]""";
        Assert.True(NetworkPlanner.WiredBridge(extraPort, "br0", name => name == "en0" ? true : null));
        Assert.False(NetworkPlanner.WiredBridge(extraPort, "br0", name => name == "en0"));
        Assert.False(NetworkPlanner.WiredBridge(Links.Replace("UP", "DOWN"), "br0", _ => true));
        Assert.False(NetworkPlanner.WiredBridge(Links.Replace("bridge", "veth"), "br0", _ => true));
        Assert.False(NetworkPlanner.WiredBridge(Links.Replace("en0", "../etc"), "br0", _ => true));
        Assert.False(NetworkPlanner.WiredBridge(Links.Replace("\"master\":\"br0\"", "\"master\":\"br1\""), "br0", _ => true));
    }

    [Theory]
    [InlineData("lab", "br1")]
    [InlineData("lab", "br-ffeeddccbbaa")]
    [InlineData("lab", "docker0")]
    [InlineData("lab", "virbr0")]
    [InlineData("lab", "eth0")]
    [InlineData("lab", "../../br0")]
    [InlineData("lab\n", "br0")]
    [InlineData("--help", "br0")]
    [InlineData("EXISTING", "br0")]
    [InlineData("abcde123-1234-1234-1234-123456789012", "br0")]
    public async Task InvalidChoicesRunNoCommands(string name, string bridge)
    {
        var fake = new Virsh();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new NetworkPlanner(fake)
            .ExecuteAsync(new(name, bridge), Host, Guid.NewGuid(), default));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task DefinesOnlyTheRequestedLanReferenceAndConfirmsActiveAutostart()
    {
        var fake = new Virsh();
        var id = Guid.NewGuid();
        await new NetworkPlanner(fake).DefineAsync(Request, id, default);
        var xml = XElement.Parse(fake.Xml);
        Assert.Equal(["name", "uuid", "metadata", "forward", "bridge"], xml.Elements().Select(e => e.Name.LocalName));
        Assert.True(NetworkPlanner.ManagedLan(xml, id));
        Assert.False(NetworkPlanner.ManagedLan(xml, Guid.NewGuid()));
        xml.Element("metadata")!.Remove();
        Assert.False(NetworkPlanner.ManagedLan(xml, id));
        Assert.Equal("lab", (string?)xml.Element("name"));
        Assert.Equal(id.ToString(), (string?)xml.Element("uuid"));
        Assert.Equal("bridge", (string?)xml.Element("forward")?.Attribute("mode"));
        Assert.Equal("br0", (string?)xml.Element("bridge")?.Attribute("name"));
        Assert.Equal(["net-list", "net-list", "net-define", "net-dumpxml", "net-dumpxml", "net-start",
            "net-autostart", "net-list", "net-dumpxml", "net-dumpxml"], fake.Calls);
    }

    [Theory]
    [InlineData("duplicate", false, false)]
    [InlineData("net-define", false, false)]
    [InlineData("changed", false, false)]
    [InlineData("net-start", false, true)]
    [InlineData("net-autostart", true, true)]
    [InlineData("busy", false, false)]
    public async Task RemovesOnlyTheNewNetworkWhenOwnershipAndUsageAreVerified(string failure, bool stop, bool remove)
    {
        var fake = new Virsh(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NetworkPlanner(fake).DefineAsync(Request, Guid.NewGuid(), default));
        Assert.Equal(stop, fake.Calls.Contains("net-destroy"));
        Assert.Equal(remove, fake.Calls.Contains("net-undefine"));
        if (failure == "duplicate") Assert.DoesNotContain("net-define", fake.Calls);
    }

    private static readonly Guid DefaultId = Guid.Parse("6549220f-b643-4241-9a26-fe4cad393c66");
    private static readonly NetworkRequest DefaultRequest = new("default", "virbr0", DefaultId);
    private static readonly HostInventory DefaultHost = Host with
    {
        Bridges = [], Routes = ["192.168.0.0/20", "100.64.0.0/10"],
        Networks = [new NetworkInfo("default", "nat", ["192.168.122.1/24"], "virbr0", false) { Id = DefaultId }]
    };
    private static readonly string DefaultXml = $"""
        <network><name>default</name><uuid>{DefaultId}</uuid>
        <forward mode="nat"/><bridge name="virbr0" stp="on" delay="0"/>
        <mac address="52:54:00:12:34:56"/>
        <ip address="192.168.122.1" netmask="255.255.255.0">
        <dhcp><range start="192.168.122.2" end="192.168.122.254"/></dhcp></ip></network>
        """;

    [Fact]
    public async Task StockNatStartWarnsAboutAccessAndOnlyStartsExistingNetwork()
    {
        var fake = new Virsh("", true);
        var planner = new NetworkPlanner(fake);
        var review = await planner.ReviewAsync(DefaultRequest, DefaultHost, default);
        Assert.Contains("this server, your LAN and other guests", review);
        Assert.Contains("firewall", review);
        Assert.DoesNotContain("net-start", fake.Calls);
        fake.Calls.Clear();
        await planner.ExecuteAsync(DefaultRequest, DefaultHost, Guid.NewGuid(), default);
        Assert.Equal(["net-list", "net-dumpxml", "net-start", "net-list", "net-dumpxml"], fake.Calls);
    }

    [Fact]
    public async Task StockNatRefusesConflictsIncompleteRoutesAndReplacedIdentities()
    {
        var fake = new Virsh("", true);
        var planner = new NetworkPlanner(fake);
        foreach (var host in new[]
        {
            DefaultHost with { Distribution = "other" },
            DefaultHost with { AddressInventoryComplete = false },
            DefaultHost with { Bridges = ["virbr0"] },
            DefaultHost with { Routes = ["192.168.122.32/32"] },
            DefaultHost with { DockerNetworks = ["192.168.0.0/16"] },
            DefaultHost with { Networks = [.. DefaultHost.Networks, new("test", "route", ["192.168.122.0/24"], "virbr1", false)] },
            DefaultHost with { Networks = [DefaultHost.Networks[0] with { Active = true }] },
            DefaultHost with { Networks = [DefaultHost.Networks[0] with { Id = Guid.NewGuid() }] }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                planner.ExecuteAsync(DefaultRequest, host, Guid.NewGuid(), default));
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData("forwardingOff", false, false)]
    [InlineData("custom", false, false)]
    [InlineData("net-start", true, false)]
    [InlineData("verify", true, true)]
    [InlineData("busy", true, false)]
    public async Task NatFailureNeverDeletesAnExistingNetwork(string failure, bool start, bool stop)
    {
        var fake = new Virsh(failure, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NetworkPlanner(fake).ExecuteAsync(DefaultRequest, DefaultHost, Guid.NewGuid(), default));
        Assert.Equal(start, fake.Calls.Contains("net-start"));
        Assert.Equal(stop, fake.Calls.Contains("net-destroy"));
        Assert.DoesNotContain("net-undefine", fake.Calls);
        Assert.DoesNotContain("net-autostart", fake.Calls);
    }

    private sealed class Virsh(string failure = "", bool existing = false) : ILinuxCommandRunner
    {
        internal readonly List<string> Calls = [];
        internal string Xml = existing ? DefaultXml : "";
        private string id = existing ? DefaultId.ToString() : "";
        private bool active;

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.False(dryRun);
            if (request.FileName == "cat" && existing)
            {
                Assert.False(request.RequiresSudo);
                Assert.Equal(["/proc/sys/net/ipv4/ip_forward"], request.Arguments);
                return Task.FromResult(new LinuxCommandResult("cat", 0, failure == "forwardingOff" ? "0" : "1\n",
                    "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
            }
            Assert.True(request.RequiresSudo);
            Assert.Equal("virsh", request.FileName);
            var args = request.Arguments;
            Assert.Equal(["--connect", "qemu:///system"], args.Take(2));
            var op = args[2];
            Calls.Add(op);
            var output = "";
            var error = failure == op || (failure == "busy" && op == "net-autostart");
            if (existing && active && op == "net-list" && failure is "verify" or "busy" && Calls.Count == 4)
                error = true;
            if (!error)
            {
                if (op is not ("net-list" or "net-define")) Assert.Equal(id, args[3]);
                switch (op)
                {
                    case "net-list":
                        if (failure == "duplicate") output = "lab\n";
                        else if (args.Contains("--inactive") && !active && args.Contains("--persistent")) output = id;
                        else if (active || args.Contains("--all")) output = id;
                        break;
                    case "net-define":
                        Assert.Equal(["/dev/stdin", "--validate"], args.Skip(3));
                        Xml = Encoding.UTF8.GetString(request.StandardInputBytes!);
                        id = XElement.Parse(Xml).Element("uuid")!.Value;
                        break;
                    case "net-dumpxml":
                        output = failure switch
                        {
                            "changed" => Xml.Replace("br0", "br1"),
                            "custom" => Xml.Replace("</network>", "<dns enable='no'/></network>"),
                            _ => Xml
                        };
                        break;
                    case "net-start": active = true; break;
                    case "net-autostart": break;
                    case "net-port-list": output = failure == "busy" ? Guid.NewGuid().ToString() : ""; break;
                    case "net-destroy": active = false; break;
                    case "net-undefine": id = ""; break;
                    default: throw new NotSupportedException(op);
                }
            }
            return Task.FromResult(new LinuxCommandResult("virsh", error ? 1 : 0, output, "",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
