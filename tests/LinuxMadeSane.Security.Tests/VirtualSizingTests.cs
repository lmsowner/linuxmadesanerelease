// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Web.Components.Ui;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    private static ProvisionImage Alpine => Provisioner.CatalogueFor(Host.Architecture).First();

    [Fact]
    public void PickerRespectsImageMinimumsAndHostReservesAndPreservesExactValues()
    {
        var sizing = new VmSizing(Host, Alpine, Service(new Runner()).Sizes());
        Assert.Equal(new ProvisionSize("Minimum", 1, 512, 4), sizing.Minimum);
        Assert.Equal(new ProvisionSize("Limit", 4, 5120, 296), sizing.Limit);
        Assert.Equal("Small", sizing.Suggested.Name);
        Assert.All(sizing.Presets, p => Assert.True(sizing.Fits(p)));
        Assert.True(sizing.Fits(sizing.Limit));
        Assert.False(sizing.Fits(sizing.Limit with { Cpu = 5 }));
        Assert.False(sizing.Fits(sizing.Limit with { Ram = 5121 }));
        Assert.False(sizing.Fits(sizing.Limit with { Disk = 297 }));
        Assert.False(sizing.Fits(sizing.Minimum with { Disk = 3 }));
        Assert.False(sizing.Fits(sizing.Minimum with { Ram = 511 }));
        Assert.False(new VmSizing(Host with { FreeGiB = 7 }, Alpine, []).CanFit);
        Assert.False(new VmSizing(Host with { AvailableMiB = 700 }, Alpine, []).CanFit);
        var steps = VmSizing.Choices(1536, 6184, 2317, 512).ToArray();
        Assert.Equal(new[] { 1536, 2048, 2317, 3072, 4096, 6144, 6184 }, steps);
        Assert.True(VmSizing.Choices(1, int.MaxValue, 37, 1).Count() < 70);
        Assert.Equal("1.5 GiB", VmSizing.Ram(1536));
        Assert.Equal("2317 MiB", VmSizing.Ram(2317));
    }

    [Fact]
    public void SearchSizingRespectsMinimumsSavedChoicesAndCurrentHostLimits()
    {
        var presets = Service(new Runner()).Sizes();
        var suggestion = new ProvisionSize("Search", 3, 3072, 48);
        var sizing = new VmSizing(Host, Alpine, presets, suggestion);
        Assert.Equal(suggestion, sizing.Initial);
        Assert.Contains(suggestion, sizing.Presets);
        var same = new VmSizing(Host, Alpine, presets, new("Search", 2, 2048, 32));
        Assert.Equal("Small", same.Initial.Name);
        Assert.Single(same.Presets, p => p.Cpu == 2 && p.Ram == 2048 && p.Disk == 32);
        var larger = Alpine with { MinimumCpu = 4, MinimumGiB = 64, MinimumMiB = 4096 };
        var raised = new VmSizing(Host, larger, presets, suggestion);
        Assert.Equal(raised.Minimum, raised.Initial);
        var smaller = new VmSizing(Host with { FreeGiB = 51 }, Alpine, presets, suggestion);
        Assert.Equal(suggestion, smaller.SearchSize);
        Assert.Equal("1 GiB disk", VmSizing.Shortfall(Host with { FreeGiB = 51 }, suggestion, Alpine));
        Assert.Equal("1 vCPU, 1 GiB RAM, 4 GiB disk", VmSizing.Shortfall(Host, new("Search", 5, 6144, 300), null));
        Assert.Empty(VmSizing.Shortfall(Host, null, Alpine));
        Assert.DoesNotContain(suggestion, smaller.Presets);
        Assert.True(smaller.Fits(smaller.Initial));
        var saved = new ProvisionSize("Custom", 1, 1024, 25);
        var prior = Alpine with { Download = new Provisioner.Receipt(Id, Alpine.Id, Alpine.FileName, false,
            DateTimeOffset.UtcNow, "file") { Size = saved } };
        Assert.Equal(saved, new VmSizing(Host, prior, presets, suggestion).Initial);
        Assert.Null(VmSizing.Estimate(0, 2048, 32, Alpine));
        Assert.Null(VmSizing.Estimate(1, -1, 32, null));
        Assert.Null(VmSizing.Estimate(2, 2048, int.MaxValue, null));
    }

    [Fact]
    public async Task VerifiedDownloadKeepsExactSizeAndOlderReceiptsRemainUsable()
    {
        var runner = new Runner(download: Alpine);
        var selected = new ProvisionSize("Custom", 3, 2317, 27);
        await Service(runner).ImportMediaAsync(Host, new(Alpine.Id), Id, default, selected);
        var record = Assert.Single(runner.Calls, c => c.FileName == "tee");
        var receipt = JsonSerializer.Deserialize<Provisioner.Receipt>(record.StandardInputBytes!)!;
        var image = Alpine with { Download = receipt };
        Assert.Equal(selected, new VmSizing(Host, image, []).Initial);
        var reduced = new VmSizing(Host with { FreeGiB = 29 }, image, []);
        Assert.Equal(reduced.Minimum, reduced.Initial);
        var older = JsonSerializer.Serialize(new { receipt.DownloadId, receipt.ImageId, receipt.File, receipt.Signed,
            receipt.Saved, receipt.Identity });
        Assert.Null(JsonSerializer.Deserialize<Provisioner.Receipt>(older)!.Size);
    }

    [Fact]
    public async Task LibraryShowsSizeAndCleanupOnlyForManagedDownloads()
    {
        var receipt = new Provisioner.Receipt(Id, Alpine.Id, Alpine.FileName, false, DateTimeOffset.UtcNow, "file")
            { Size = new("Custom", 3, 1536, 21) };
        var downloaded = Alpine with { Download = receipt, LocalBytes = 80 * 1024 * 1024 };
        var manual = Image with { LocalBytes = 2147483648 };
        var runner = new Runner();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(DispatchProxy.Create<IJSRuntime, UnusedService>())
            .AddSingleton(DispatchProxy.Create<ISavedCredentialAccessContext, UnusedService>())
            .AddSingleton(DispatchProxy.Create<ISavedConnectionCredentialService, UnusedService>())
            .AddSingleton(Service(runner)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var values = new Dictionary<string, object?> { ["Images"] = new[] { manual, downloaded }, ["Host"] = Host };
            var library = (await renderer.RenderComponentAsync<VmLibrary>(ParameterView.FromDictionary(values))).ToHtmlString();
            Assert.Contains("80 MiB", library);
            Assert.Contains("2 GiB", library);
            Assert.Contains("Manually added", library);
            Assert.Contains("Create VM", library);
            Assert.Equal(2, library.Split("Remove now").Length);
            Assert.Contains("3 vCPUs", library);
            values["InitialImage"] = downloaded.Id;
            values["ContinueDownload"] = Id;
            async Task<string> Wizard() => (await renderer.RenderComponentAsync<VmWizard>(ParameterView.FromDictionary(values))).ToHtmlString();
            var continued = await Wizard();
            Assert.Contains("Networking and access", continued);
            Assert.Contains("1.5 GiB RAM", continued);
            Assert.Contains("21 GiB disk", continued);
            Assert.Contains("finish the installation", continued);
            values["ContinueDownload"] = Guid.NewGuid();
            var unrelated = await Wizard();
            Assert.Contains("Machine size", unrelated);
            Assert.Contains("Exact values", unrelated);
            Assert.Contains("Disk space", unrelated);
            Assert.DoesNotContain("Machine name", unrelated);
            values["ContinueDownload"] = Id;
            values["Host"] = Host with { CpuCount = 2 };
            var reduced = await Wizard();
            Assert.Contains("saved size no longer fits", reduced);
            Assert.DoesNotContain("Machine name", reduced);
        });
        Assert.Empty(runner.Calls);
    }
}
