// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Contracts.Infrastructure;
using LinuxMadeSane.Infrastructure.Services.Infrastructure;

namespace LinuxMadeSane.Tests.Security;

public class DeviceVendorTests
{
    [Fact]
    public async Task LocalInventoryMatchesSharedPrefixesAcrossBuffersAndPreservesFirstMatch()
    {
        var path = Path.GetTempFileName();
        try
        {
            var devices = new[] { "aa:bb:cc:01:02:03", "AA-BB-CC-04-05-06", "10:20:30:00:00:01",
                "12:34:56:12:34:56", "", "bad" }.Select(mac => new NetworkDevice { Mac = mac, Vendor = "old" }).ToArray();
            await File.WriteAllTextAsync(path, new string(' ', 16380) + "\nAA-BB-CC (hex)  Example GmbH \r\n" +
                "AA-BB-CC (hex) Ignored\n123456 (base 16) Wrong\n   10-20-30  (hex)\tCafé");
            await InfrastructureDiagnosticsService.ResolveVendorsAsync(devices, path, default);
            Assert.Equal(new[] {"Example GmbH","Example GmbH","Café","Unknown","old","Unknown"},devices.Select(d=>d.Vendor));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InfrastructureDiagnosticsService.ResolveVendorsAsync(devices, path, new CancellationToken(true)));
            File.Delete(path);
            await InfrastructureDiagnosticsService.ResolveVendorsAsync(devices, path, default);
            Assert.Equal("Unknown (local OUI database unavailable)",devices[0].Vendor);
        }
        finally { File.Delete(path); }
    }
}
