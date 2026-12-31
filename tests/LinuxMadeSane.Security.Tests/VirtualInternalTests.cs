// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests;

public sealed class VirtualInternalTests
{
    private static readonly Guid Id = Guid.Parse("9359066d-998a-4df1-a9db-b10083617712");
    private static readonly string Bridge = NetworkPlanner.InternalBridge(Id);
    private static readonly NetworkRequest Request = new("inside", "", InternalLan: true);

    [Fact]
    public void InternalLanAllowsGuestRouterAndRejectsHostNetworkingOptions()
    {
        var summary = NetworkPlanner.ReviewInternal(Request);
        Assert.Contains("inside", summary);
        Assert.Contains("DHCP", summary);
        Assert.Contains("WAN", summary);
        foreach (var invalid in new[]
        {
            Request with { InternalLan = false }, Request with { Bridge = "br0" },
            Request with { Uplink = new WiredUplink("ens160", "02:01:02:03:04:05") },
            Request with { NatRange = "10.1.2.0/24" }, Request with { PrivateRange = "10.1.2.0/24" },
            Request with { Gateway = "10.1.2.1" }, Request with { DhcpStart = "10.1.2.100" },
            Request with { DhcpEnd = "10.1.2.199" }, Request with { StartDefaultId = Id }
        })
            Assert.Throws<InvalidOperationException>(() => NetworkPlanner.ReviewInternal(invalid));
    }

    [Fact]
    public void OwnershipRequiresTheExactSwitchWithoutHostAddressesServicesOrUplink()
    {
        var xml = NetworkPlanner.InternalDefinition(Request.Name, Id);
        Assert.Null(xml.Element("forward"));
        Assert.Null(xml.Element("ip"));
        Assert.Equal("no", (string?)xml.Element("dns")?.Attribute("enable"));
        Assert.Equal(Bridge, (string?)xml.Element("bridge")?.Attribute("name"));
        Assert.True(NetworkPlanner.ManagedInternal(xml, Id));
        Assert.False(NetworkPlanner.ManagedInternal(xml, Guid.NewGuid()));
        xml.SetAttributeValue("connections", 2);
        Assert.True(NetworkPlanner.ManagedInternal(xml, Id));
        foreach (var extra in new[] { "<forward mode='nat'/>", "<ip address='10.0.0.1'/>", "<route/>", "<vlan/>" })
        {
            var changed = new XElement(xml);
            changed.Add(XElement.Parse(extra));
            Assert.False(NetworkPlanner.ManagedInternal(changed, Id));
        }
        foreach (var element in new[] { "metadata", "mac", "bridge", "dns" })
        {
            var changed = new XElement(xml);
            changed.Element(element)!.Remove();
            Assert.False(NetworkPlanner.ManagedInternal(changed, Id));
        }
    }

    [Theory]
    [InlineData("empty", true)]
    [InlineData("placeholders", true)]
    [InlineData("tap", true)]
    [InlineData("physical", false)]
    [InlineData("veth", false)]
    [InlineData("ipv4", false)]
    [InlineData("ipv6", false)]
    [InlineData("missing", false)]
    public async Task VerifyRunningBridgeBeforeAddingAnAdapter(string state, bool valid)
    {
        var cmd = new VirtualCommand(new Fixture(state), default);
        if (valid) await NetworkPlanner.VerifyInternalAsync(cmd, Id);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => NetworkPlanner.VerifyInternalAsync(cmd, Id));
    }

    private sealed class Fixture(string state) : ILinuxCommandRunner
    {
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.Equal("ip", request.FileName);
            Assert.Equal(Bridge, request.Arguments.Last());
            var result = request.Arguments.Contains("address") ? state switch
            {
                "missing" => "[]",
                "ipv4" => """[{"ifname":"BRIDGE","addr_info":[{"local":"10.1.2.1"}]}]""",
                "ipv6" => """[{"ifname":"BRIDGE","addr_info":[{"local":"fe80::1"}]}]""",
                _ => """[{"ifname":"BRIDGE","addr_info":[]}]"""
            } : state switch
            {
                "placeholders" => "[{},{}]",
                "tap" => """[{},{"master":"BRIDGE","linkinfo":{"info_kind":"tun","info_data":{"type":"tap"}}}]""",
                "physical" => """[{},{"master":"BRIDGE","ifname":"ens160"}]""",
                "veth" => """[{"master":"BRIDGE","linkinfo":{"info_kind":"veth"}}]""",
                _ => "[]"
            };
            return Task.FromResult(new LinuxCommandResult("ip", 0, result.Replace("BRIDGE", Bridge), "",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
