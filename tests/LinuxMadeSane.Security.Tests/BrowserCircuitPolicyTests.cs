// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.Configuration;

namespace LinuxMadeSane.Tests.Security;

public sealed class BrowserCircuitPolicyTests
{
    [Theory]
    [InlineData(null, 100)]
    [InlineData("1", 1)]
    [InlineData("16", 16)]
    [InlineData("100", 100)]
    [InlineData("0", 100)]
    [InlineData("101", 100)]
    [InlineData("unknown", 100)]
    public void OnlyDisconnectedCountChanges(string? value, int expected)
    {
        var config = new ConfigurationManager { ["BrowserCircuits:MaxDisconnected"] = value };
        var options = new CircuitOptions();
        var duration = options.DisconnectedCircuitRetentionPeriod;
        BrowserCircuitPolicy.Apply(options, config);
        Assert.Equal(expected, options.DisconnectedCircuitMaxRetained);
        Assert.Equal(duration, options.DisconnectedCircuitRetentionPeriod);
    }
}
