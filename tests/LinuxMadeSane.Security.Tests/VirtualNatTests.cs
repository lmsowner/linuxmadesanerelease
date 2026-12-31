// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests;

public sealed class VirtualNatTests
{
    private static readonly HostInventory Host = new("Ubuntu", "ubuntu", "x86_64", true, true, "yes",
        2, 4000, 2400, 100, 50, [], [], "ufw", [], ["192.168.0.0/20"], ["172.16.0.0/12"], true,
        [], [new("default", "nat", ["192.168.122.0/24"], "virbr0", false)], [], [])
        { AddressInventoryComplete = true };

    private static readonly NetworkRequest Request = new("guests", "", NatRange: "10.9.8.64/26",
        Gateway: "10.9.8.126", DhcpStart: "10.9.8.67", DhcpEnd: "10.9.8.120");

    [Theory]
    [InlineData("10.20.0.0/16", "10.20.0.1", "10.20.0.100", "10.20.255.254")]
    [InlineData("172.31.254.0/24", "172.31.254.1", "172.31.254.100", "172.31.254.254")]
    [InlineData("192.168.50.252/30", "192.168.50.253", "192.168.50.254", "192.168.50.254")]
    public void SuggestAddressesWithinSubnet(string subnet, string gateway, string start, string end) =>
        Assert.Equal((gateway, start, end), NetworkPlanner.NatDefaults(subnet)!.Value);

    [Theory]
    [InlineData("127.0.0.0/24")]
    [InlineData("100.64.0.0/24")]
    [InlineData("172.32.0.0/16")]
    [InlineData("fd00::/24")]
    [InlineData("10.2.1.1/24")]
    [InlineData("10.2.0.0/31")]
    [InlineData("10.2.0.0/15")]
    public void RejectInvalidSubnets(string subnet) => Assert.Null(NetworkPlanner.NatDefaults(subnet));

    [Fact]
    public async Task RejectAmbiguousModesInvalidAddressesAndOverlappingRoutesBeforeAnyCommand()
    {
        var runner = new Fixture();
        var planner = new NetworkPlanner(runner);
        foreach (var request in new[]
        {
            Request with { PrivateRange = "10.1.2.0/24" }, Request with { StartDefaultId = Guid.NewGuid() },
            Request with { Bridge = "br0" }, Request with { NatRange = null },
            Request with { Gateway = null }, Request with { DhcpStart = "10.9.8.64" },
            Request with { Gateway = "10.9.8.127" }, Request with { DhcpEnd = "10.9.8.150" },
            Request with { Gateway = "10.9.8.99" }, Request with { DhcpStart = "10.9.8.121" },
            Request with { DhcpEnd = "::ffff:10.9.8.110" }, Request with { Name = "default" }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => planner.ReviewAsync(request, Host, default));
        foreach (var host in new[]
        {
            Host with { AddressInventoryComplete = false }, Host with { Routes = ["10.0.0.0/8"] },
            Host with { DockerNetworks = ["10.9.8.112/28"] }, Host with { Networks = [new("other", "nat", ["10.9.8.0/24"], "", false)] }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => planner.ExecuteAsync(Request, host, Guid.NewGuid(), default));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task DefineActivateAndVerifyOnlyTheReviewedNetwork()
    {
        var runner = new Fixture();
        var planner = new NetworkPlanner(runner);
        var summary = await planner.ReviewAsync(Request, Host, default);
        Assert.Contains("10.9.8.64/26", summary);
        Assert.Contains("10.9.8.67 to 10.9.8.120", summary);
        Assert.Contains("10.9.8.126", summary);
        Assert.Equal(["cat"], runner.Calls);
        var id = Guid.NewGuid();
        await planner.ExecuteAsync(Request, Host, id, default);
        var xml = runner.Definition!;
        Assert.Equal(id.ToString(), (string?)xml.Element("uuid"));
        Assert.Equal("nat", (string?)xml.Element("forward")?.Attribute("mode"));
        Assert.Equal("10.9.8.126", (string?)xml.Element("ip")?.Attribute("address"));
        Assert.Equal("26", (string?)xml.Element("ip")?.Attribute("prefix"));
        var range = Assert.Single(xml.Descendants("range"));
        Assert.Equal(Request.DhcpStart, (string?)range.Attribute("start"));
        Assert.Equal(Request.DhcpEnd, (string?)range.Attribute("end"));
        Assert.Contains("net-start", runner.Calls);
        Assert.Contains("net-autostart", runner.Calls);
        Assert.Equal(4, runner.Calls.Count(op => op == "net-dumpxml"));
        Assert.True(NetworkPlanner.ManagedNat(xml, id));
        Assert.False(NetworkPlanner.ManagedNat(xml, Guid.NewGuid()));
        var active = new XElement(xml);
        active.Element("forward")!.Add(XElement.Parse("<nat><port start='1024' end='65535'/></nat>"));
        Assert.True(NetworkPlanner.ManagedNat(active, id));
        active.Descendants("port").Single().SetAttributeValue("start", 2048);
        Assert.False(NetworkPlanner.ManagedNat(active, id));
        xml.Element("metadata")!.Remove();
        Assert.False(NetworkPlanner.ManagedNat(xml, id));
    }

    [Theory]
    [InlineData("forwarding-off", false, false)]
    [InlineData("changed", false, false)]
    [InlineData("busy", false, false)]
    [InlineData("net-start", false, true)]
    [InlineData("net-autostart", true, true)]
    public async Task CleanupOnlyWhenIdentityConfigurationAndUsageAreConfirmed(string failure, bool stop, bool remove)
    {
        var runner = new Fixture(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NetworkPlanner(runner).ExecuteAsync(Request, Host, Guid.NewGuid(), default));
        Assert.Equal(stop, runner.Calls.Contains("net-destroy"));
        Assert.Equal(remove, runner.Calls.Contains("net-undefine"));
        if (failure == "forwarding-off") Assert.Equal(["cat"], runner.Calls);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("in-use", false)]
    [InlineData("unmarked", false)]
    [InlineData("missing-guests", false)]
    [InlineData("net-undefine", false)]
    public async Task RemovalChecksOwnershipAttachmentsAndRecoversOnFailure(string failure, bool remove)
    {
        var runner = new Fixture(failure);
        var planner = new NetworkPlanner(runner);
        var id = Guid.NewGuid();
        await planner.ExecuteAsync(Request, Host, id, default);
        var xml = runner.Definition!;
        var info = new NetworkInfo(Request.Name, "nat", ["10.9.8.126/26"],
            xml.Element("bridge")!.Attribute("name")!.Value, true) { Id = id, Managed = true };
        var host = Host with { Networks = [info], GuestInventoryComplete = failure != "missing-guests" };
        if (failure == "unmarked") xml.Element("metadata")!.Remove();
        runner.Calls.Clear();
        if (remove)
        {
            await planner.RemoveAsync(new(id), host, default);
            Assert.Null(runner.Definition);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => planner.RemoveAsync(new(id), host, default));
            Assert.NotNull(runner.Definition);
            if (failure == "net-undefine") Assert.Equal("net-start", runner.Calls.Last());
            else Assert.DoesNotContain("net-destroy", runner.Calls);
        }
    }

    private sealed class Fixture(string failure = "") : ILinuxCommandRunner
    {
        internal readonly List<string> Calls = [];
        internal XElement? Definition;
        private bool active;

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            var args = request.Arguments;
            var op = request.FileName == "virsh" ? args[2] : request.FileName;
            Calls.Add(op);
            var id = (string?)Definition?.Element("uuid") ?? "";
            if (op is not ("net-list" or "net-define" or "cat" or "list")) Assert.Equal(id, args[3]);
            var output = "";
            bool fail = failure == op || (failure == "busy" && op == "net-autostart");
            if (!fail)
            {
                switch (op)
                {
                    case "cat": output = failure == "forwarding-off" ? "0" : "1"; break;
                    case "list": break;
                    case "net-list": output = args.Contains("--all") || active != args.Contains("--inactive") ? id : ""; break;
                    case "net-define":
                        Assert.Equal(["/dev/stdin", "--validate"], args.Skip(3));
                        Definition = XElement.Parse(Encoding.UTF8.GetString(request.StandardInputBytes!));
                        break;
                    case "net-dumpxml":
                        output = Definition!.ToString();
                        if (failure == "changed" && args.Contains("--inactive")) output = output.Replace("10.9.8.67", "10.9.8.68");
                        break;
                    case "net-start": active = true; break;
                    case "net-autostart": break;
                    case "net-port-list": output = failure is "busy" or "in-use" ? Guid.NewGuid().ToString() : ""; break;
                    case "net-destroy": active = false; break;
                    case "net-undefine": Definition = null; break;
                    default: throw new NotSupportedException(op);
                }
            }
            return Task.FromResult(new LinuxCommandResult(request.FileName, fail ? 1 : 0, output, "",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
