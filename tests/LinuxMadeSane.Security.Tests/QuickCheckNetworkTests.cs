// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Web.Services;

namespace LinuxMadeSane.Tests;

public class QuickCheckNetworkTests
{
    private static TrustedNetworkEntryViewModel Rule(string address) =>
        new(Guid.NewGuid(), "Test network", address, "", true, true, false, false, default);

    [Theory]
    [InlineData("fe80::/10")]
    [InlineData("FE80::/64")]
    [InlineData("febf:ffff::1")]
    [InlineData("fe80::1%2")]
    public void LinkLocalIsAdviceOnlyExceptOnHighWithPossibleIPv6(string address)
    {
        var rule = Rule(address);
        Assert.False(SecurityNetwork.IsInternal(address));
        Assert.True(SecurityNetwork.IsLinkLocalV6(address));
        Assert.Equal(CheckResult.Review, QuickSecurityCheck.Access([rule]).Result);
        foreach (var profile in new[] { SecurityProfile.Low, SecurityProfile.Medium })
            Assert.Empty(SecurityProfiles.Plan(profile, true, null, null, [rule], []));
        Assert.Empty(SecurityProfiles.Plan(SecurityProfile.High, true, null, null, [rule], [], true));
        var high = Assert.Single(SecurityProfiles.Plan(SecurityProfile.High, true, null, null, [rule], []));
        Assert.False(high.Urgent);
        Assert.Equal(SecurityStep.SignIn, high.Step);
        Assert.Equal(rule.Id, high.RuleId);
        Assert.Equal(address, high.RuleAddress);
        Assert.Empty(SecurityProfiles.Plan(SecurityProfile.High, false, null, null,
            [rule with { IsEnabled = false }, rule with { IsAuthenticationEnabled = true }], []));
    }

    [Theory]
    [InlineData("::/0")]
    [InlineData("fe80::/9")]
    [InlineData("fec0::/10")]
    [InlineData("2001:db8::/32")]
    [InlineData("fe80::/129")]
    [InlineData("0.0.0.0/0")]
    public void WiderOrUnknownRulesKeepPriorityEvenWithLocalRules(string address)
    {
        var rules = new[] { Rule("fe80::/10"), Rule("::1/128"), Rule(address) };
        Assert.Equal(CheckResult.Attention, QuickSecurityCheck.Access(rules).Result);
        var action = Assert.Single(SecurityProfiles.Plan(SecurityProfile.Medium, false, null, null, rules, [], true));
        Assert.True(action.Urgent);
        Assert.Equal(address, action.RuleAddress);
    }

    [Fact]
    public void LoopbackIsDistinctAndMissingOrWildcardListenersStayUncertain()
    {
        Assert.True(SecurityNetwork.IsInternal("::1/128"));
        Assert.False(SecurityNetwork.IsLinkLocalV6("::1/128"));
        Assert.True(SecurityNetwork.OnlyIpv4Listeners(["https://0.0.0.0:5443", "http://127.0.0.1:5080"]));
        Assert.False(SecurityNetwork.OnlyIpv4Listeners(null));
        Assert.False(SecurityNetwork.OnlyIpv4Listeners([]));
        foreach (var other in new[] { "http://[::]:5080", "https://[::1]:5443", "http://*:5080", "unknown" })
            Assert.False(SecurityNetwork.OnlyIpv4Listeners(["https://0.0.0.0:5443", other]));
    }
}
