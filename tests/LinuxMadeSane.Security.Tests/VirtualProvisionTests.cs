// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using LinuxMadeSane.Web.Components.Ui;
using LinuxMadeSane.Application.Interfaces;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.Configuration;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    private static readonly Guid Id = Guid.NewGuid(), NetworkId = Guid.NewGuid();
    private static readonly string Digest = new('a', 64);
    private static readonly string Key = "ssh-ed25519 " + Convert.ToBase64String(
        [0, 0, 0, 11, ..Encoding.ASCII.GetBytes("ssh-ed25519"), 0, 0, 0, 32, ..Guid.NewGuid().ToByteArray(), ..Guid.NewGuid().ToByteArray()]);
    private static readonly ProvisionImage Image = new("ubuntu", "Ubuntu & Co", "cloud.img", Digest, "x86_64");
    private static readonly HostInventory Host = new("Ubuntu", "ubuntu", "x86_64", true, true, "", 4,
        8192, 6144, 512, 300, [], [], "", [], [], [], true, [],
        [new("default", "nat", [], "", true) { Id = NetworkId }], [], []) { GuestInventoryComplete = true };
    private static readonly ProvisionRequest Request = new("ubuntu", "web", "web-01", "adminuser",
        Key, "default", 2, 2048, 32, true);

    public class UnusedService : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("The first step should not use credentials or JS.");
    }

    [Theory]
    [InlineData("x86_64", "Operating system or installer")]
    [InlineData("s390x", "no approved images")]
    public async Task OpeningWizardShowsOnlyCompatibleImagesWithoutCommandsOrSecrets(string architecture, string expected)
    {
        var runner = new Runner();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(DispatchProxy.Create<IJSRuntime, UnusedService>())
            .AddSingleton(DispatchProxy.Create<ISavedCredentialAccessContext, UnusedService>())
            .AddSingleton(DispatchProxy.Create<ISavedConnectionCredentialService, UnusedService>())
            .AddSingleton(Service(runner)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Host"] = Host with { Architecture = architecture } });
            return (await renderer.RenderComponentAsync<VmWizard>(parameters)).ToHtmlString();
        });
        Assert.Contains(expected, html);
        Assert.Contains("Create virtual machine", html);
        Assert.DoesNotContain("SSH public key", html);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void AdministratorCanOverrideSizesWithoutLosingDefaults()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Virtualisation:Sizes:0:Name"] = "Small", ["Virtualisation:Sizes:0:Cpu"] = "1",
            ["Virtualisation:Sizes:0:Ram"] = "1536", ["Virtualisation:Sizes:0:Disk"] = "24"
        }).Build();
        var service = new Provisioner(new Runner(), settings, new LocalSftpAuthPolicyService());
        Assert.Equal(new ProvisionSize("Small", 1, 1536, 24), service.Sizes()[1]);
        Assert.Equal(new ProvisionSize("Micro", 1, 1024, 16), service.Sizes()[0]);
        settings["Virtualisation:Sizes:0:Name"] = "Custom";
        Assert.Throws<InvalidOperationException>(() => service.Sizes());
    }

    [Fact]
    public void RejectsUnsafeOrUnavailableChoices()
    {
        Provisioner.Validate(Request, Host, Image);
        foreach (var request in new[]
        {
            Request with { Name = "../escape" }, Request with { Name = "--help" }, Request with { Hostname = "vm\nfoo" },
            Request with { Username = "root" }, Request with { NetworkId = Guid.NewGuid() }, Request with { Network = "" }, Request with { Network = "unknown" }, Request with { Cpu = 0 },
            Request with { MemoryMiB = 6144 }, Request with { DiskGiB = 300 }, Request with { Nic = "other" },
            Request with { CpuMode = "other" }, Request with { PublicKey = "" }, Request with { Cpu = 5 }
        }) Assert.Throws<InvalidOperationException>(() => Provisioner.Validate(request, Host, Image));

        var guest = new GuestInfo(Guid.NewGuid(), "Web", "shut off", "", 2, 6000, 32, 5, [], [], false, false);
        foreach (var host in new[]
        {
            Host with { GuestInventoryComplete = false }, Host with { AvailableMiB = 3000 }, Host with { Kvm = false },
            Host with { Architecture = "aarch64" }, Host with { Guests = [guest with { MemoryMiB = 1024 }] },
            Host with { Guests = [guest with { Name = "other" }] }, Host with { Networks = [Host.Networks[0] with { Active = false }] }
        }) Assert.Throws<InvalidOperationException>(() => Provisioner.Validate(Request, host, Image));
    }

    [Theory]
    [InlineData("0:81a4", false, true)]
    [InlineData("0:41ed", true, true)]
    [InlineData("0:a1ff", false, false)]
    [InlineData("1:81a4", false, false)]
    [InlineData("0:81b4", false, false)]
    [InlineData("0:41ef", true, false)]
    [InlineData("0:41ed", false, false)]
    public void CataloguePathsMustBeTrusted(string mode, bool directory, bool expected) =>
        Assert.Equal(expected, Provisioner.IsTrusted(mode, directory));

    [Theory]
    [InlineData("\"backing-filename\":\"base\"")]
    [InlineData("\"format-specific\":{\"data-file\":\"external\"}")]
    [InlineData("\"encrypted\":true")]
    [InlineData("\"snapshots\":[{}]")]
    public void RejectsNonStandaloneDisks(string extra) =>
        Assert.Throws<InvalidOperationException>(() => Provisioner.ValidateDisk("{\"virtual-size\":500," + extra + "}", 32));

    [Fact]
    public void NoDiskShrinking() =>
        Assert.Throws<InvalidOperationException>(() => Provisioner.ValidateDisk("{\"virtual-size\":1073741825}", 1));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstallerOffersFirmwareAndBootMenu(bool efi)
    {
        var os = XElement.Parse(Provisioner.Definition(Request with { UseUefi = efi },
            Image with { Kind = "iso", Architecture = "x86_64", Uefi = false }, Id)).Element("os")!;
        Assert.Equal(efi ? "efi" : null, (string?)os.Attribute("firmware"));
        Assert.Equal(efi ? "no" : null, (string?)os.Element("firmware")?.Element("feature")?.Attribute("enabled"));
        Assert.Equal("5000", (string?)os.Element("bootmenu")?.Attribute("timeout"));
    }

    [Theory]
    [InlineData("cloud", "x86_64", 2)]
    [InlineData("cloud", "aarch64", 2)]
    [InlineData("appliance", "x86_64", 1)]
    [InlineData("disk", "x86_64", 1)]
    [InlineData("iso", "aarch64", 2)]
    public void GeneratesManagedGuestWithLocalGraphicsOnly(string kind, string arch, int disks)
    {
        var xml = XElement.Parse(Provisioner.Definition(Request with { Network = "" }, Image with { Kind = kind, Architecture = arch }, Id));
        Assert.Equal("kvm", (string?)xml.Attribute("type"));
        Assert.Equal(Id.ToString(), xml.Element("uuid")?.Value);
        Assert.Equal(Image.Name, (string?)xml.Descendants(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")).Single().Attribute("os"));
        Assert.Equal(disks, xml.Descendants("disk").Count());
        Assert.Empty(xml.Descendants("interface"));
        Assert.Equal("socket", (string?)xml.Descendants("listen").Single().Attribute("type"));
        Assert.Null(xml.Descendants("graphics").Single().Attribute("port"));
        if (arch == "aarch64")
        {
            Assert.Equal("efi", (string?)xml.Element("os")?.Attribute("firmware"));
            Assert.Contains(xml.Descendants("controller"), c => (string?)c.Attribute("model") == "qemu-xhci");
            Assert.Equal(["keyboard", "tablet"], xml.Descendants("input")
                .Where(e => (string?)e.Attribute("bus") == "usb").Select(e => (string?)e.Attribute("type")).ToArray());
        }
        else Assert.Empty(xml.Descendants("input"));
        if (disks == 2) Assert.NotNull(xml.Descendants("disk").Last().Element("readonly"));
    }

    private sealed class Runner(string? failure = null, string architecture = "x86_64", ProvisionImage? download = null) : ILinuxCommandRunner
    {
        public readonly List<LinuxCommandRequest> Calls = [];
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Calls.Add(request);
            Assert.False(dryRun);
            Assert.True(request.RequiresSudo);
            var output = request.FileName switch
            {
                "prlimit" when failure == "untrusted" => "https://invalid.example/image",
                "prlimit" when request.Arguments.Last().StartsWith("https://github.com/") =>
                    "https://release-assets.githubusercontent.com/github-production-release-asset/115992009/artifact?sig=test",
                "prlimit" when failure == "loop" || request.Arguments.Last().StartsWith(Provisioner.DebianUrl) =>
                    request.Arguments.Last().Replace("cloud.debian.org", "chuangtzu.ftp.acc.umu.se"),
                "sha512sum" => failure == "checksum" ? Digest : Provisioner.Debian(architecture).DebianSha512!,
                "gpgv" => "[GNUPG:] VALIDSIG " + (failure == "signer" ? "BAD" : Provisioner.UbuntuSigner) + " 2026",
                "cat" => Digest + " *ubuntu-24.04-server-cloudimg-amd64.img",
                "stat" when request.Arguments[0].StartsWith("--format=%d:") => "1:2:3:4:1",
                "stat" => string.Join('\n', Enumerable.Repeat("0:41ed", 5).Concat(Enumerable.Repeat("0:81a4", request.Arguments.Count - 7))),
                "sha256sum" when download != null && failure != "checksum" =>
                    request.Arguments[0].EndsWith(".xz") ? download.ArchiveSha256! : failure == "disk" ? Digest : download.Sha256,
                "sha256sum" => failure == "checksum" ? new string('b', 64) : Digest,
                "df" => "Avail\n214748364800",
                "qemu-img" when request.Arguments[0] == "info" => "{\"virtual-size\":1024}",
                "virsh" when request.Arguments.Contains("net-uuid") => failure == "replaced" ? Guid.NewGuid().ToString() : NetworkId.ToString(),
                "virsh" when request.Arguments[2] == "domname" => Request.Name,
                "virsh" when request.Arguments.Contains("--autostart") =>
                    failure == "autostart" || !Calls.Any(c => c.Arguments.Contains("autostart")) ? "" : Id.ToString(),
                "virsh" when request.Arguments[2] == "list" => Id.ToString(),
                _ => ""
            };
            return Task.FromResult(new LinuxCommandResult("", request.Description == failure ? 1 : 0, output,
                "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }

    private static Provisioner Service(Runner runner, string file = "cloud.img", string kind = "cloud")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Virtualisation:Images:0:Id"] = "ubuntu", ["Virtualisation:Images:0:Name"] = "Ubuntu",
            ["Virtualisation:Images:0:FileName"] = file, ["Virtualisation:Images:0:Sha256"] = Digest,
            ["Virtualisation:Images:0:Architecture"] = "x86_64", ["Virtualisation:Images:0:Kind"] = kind,
            ["Virtualisation:Images:0:Signature"] = "vendor.sig"
        }).Build();
        return new Provisioner(runner, config, new LocalSftpAuthPolicyService());
    }

    [Fact]
    public async Task CloudBootUsesOnlyThePublicKey()
    {
        var runner = new Runner();
        var service = Service(runner);
        Assert.Contains("SHA256:", await service.ReviewAsync(Request, Host, default));
        Assert.Empty(runner.Calls);
        await service.ExecuteAsync(Request, Host, Id, default);
        Assert.True(runner.Calls.FindIndex(c => c.FileName == "gpgv") < runner.Calls.FindIndex(c => c.FileName == "mkdir"));
        var user = runner.Calls.Single(c => c.Description == "Write guest settings");
        using var data = JsonDocument.Parse(Encoding.UTF8.GetString(user.StandardInputBytes!).Split('\n')[1]);
        Assert.False(data.RootElement.GetProperty("ssh_pwauth").GetBoolean());
        Assert.True(data.RootElement.GetProperty("disable_root").GetBoolean());
        Assert.Equal(Key, data.RootElement.GetProperty("users")[0].GetProperty("ssh_authorized_keys")[0].GetString());
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Any(a => a.Contains(Key)));
        Assert.Contains(runner.Calls, c => c.Arguments.Contains("autostart") && c.Arguments.Last() == Id.ToString());
    }

    [Theory]
    [InlineData("iso")]
    [InlineData("disk")]
    [InlineData("appliance")]
    public async Task NeverResetsCredentialsForExistingOrManualGuests(string kind)
    {
        var runner = new Runner();
        await Service(runner, kind: kind).ExecuteAsync(Request with { PublicKey = "", Autostart = false }, Host, Id, default);
        Assert.DoesNotContain(runner.Calls, c => c.FileName is "tee" or "cloud-localds");
    }

    [Fact]
    public async Task FailsBeforeIssuingCommandsForUntrustedInput()
    {
        var runner = new Runner();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner, "../image").ExecuteAsync(Request, Host, Id, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ExecuteAsync(Request with { PublicKey = Key + "\n" + Key }, Host, Id, default));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("Verify vendor signature")]
    public async Task FailsBeforeAllocatingStorage(string failure)
    {
        var runner = new Runner(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ExecuteAsync(Request, Host, Id, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName is "mkdir" or "virsh" or "qemu-img");
    }

    [Theory]
    [InlineData("Reserve guest storage", false)]
    [InlineData("Copy guest disk", true)]
    [InlineData("replaced", true)]
    [InlineData("Prepare cloud-init media", true)]
    [InlineData("Register virtual machine", false)]
    [InlineData("autostart", false)]
    [InlineData("Start virtual machine", false)]
    public async Task CleanupIsConfinedToExclusivelyClaimedUnregisteredFiles(string failure, bool cleanup)
    {
        var runner = new Runner(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ExecuteAsync(Request, Host, Id, default));
        var deleted = runner.Calls.Where(c => c.FileName is "rm" or "rmdir").ToArray();
        Assert.Equal(cleanup, deleted.Length > 0);
        Assert.All(deleted, c => Assert.StartsWith(Provisioner.Folder(Id), c.Arguments.Last()));
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Contains("undefine"));
    }

    [Theory]
    [InlineData("x86_64", "amd64")]
    [InlineData("aarch64", "arm64")]
    public void UbuntuOnlyUsesExactSignedImageName(string arch, string suffix)
    {
        var image = Provisioner.Ubuntu(arch);
        Assert.Equal($"ubuntu-24.04-server-cloudimg-{suffix}.img", image.FileName);
        var line = Digest + " *" + image.FileName;
        Assert.Equal(Digest, Provisioner.Checksum(line, image.FileName));
        foreach (var invalid in new[] { line + ".manifest", line + "\n" + line, line.Replace(Digest, new string('x', 64)) })
            Assert.Throws<InvalidOperationException>(() => Provisioner.Checksum(invalid, image.FileName));
    }

    [Fact]
    public async Task DownloadsOnlyUbuntuReleaseFilesAndPublishesOnceVerified()
    {
        var runner = new Runner();
        await Service(runner).ImportMediaAsync(Host, new("ubuntu-noble-amd64"), Id, default);
        var calls = runner.Calls;
        Assert.Equal(new[] { "SHA256SUMS", "SHA256SUMS.gpg", "ubuntu-24.04-server-cloudimg-amd64.img" }
            .Select(s => Provisioner.UbuntuRoot + "noble/release/" + s), calls.Where(c => c.FileName == "prlimit").Select(c => c.Arguments.Last()));
        Assert.All(calls.Where(c => c.FileName == "prlimit"), c =>
        {
            Assert.Contains("=https", c.Arguments);
            Assert.DoesNotContain("--location", c.Arguments);
            Assert.StartsWith("--fsize=", c.Arguments[0]);
        });
        Assert.True(calls.FindIndex(c => c.FileName == "gpgv") < calls.FindLastIndex(c => c.FileName == "prlimit"));
        Assert.True(calls.FindIndex(c => c.FileName == "sha256sum") < calls.FindIndex(c => c.FileName == "mv"));
        Assert.Contains("--no-clobber", calls.Single(c => c.FileName == "mv").Arguments);
        Assert.DoesNotContain(calls, c => c.FileName == "rm");
    }

    [Theory]
    [InlineData("signer", 2)]
    [InlineData("Check Ubuntu signature", 2)]
    [InlineData("checksum", 3)]
    [InlineData("Download official Ubuntu media", 1)]
    public async Task InvalidUbuntuDownloadsNeverEnterTheCatalogue(string failure, int downloads)
    {
        var runner = new Runner(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ImportMediaAsync(Host, new("ubuntu-noble-amd64"), Id, default));
        Assert.Equal(downloads, runner.Calls.Count(c => c.FileName == "prlimit"));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mv");
        var cleanup = runner.Calls.Single(c => c.FileName == "rm");
        Assert.All(cleanup.Arguments.Skip(2), path => Assert.StartsWith($"{Provisioner.Catalogue}/.import-{Id:N}/", path));
    }

    [Theory]
    [InlineData("x86_64", "amd64", "ubuntu")]
    [InlineData("aarch64", "arm64", "debian")]
    public async Task DebianChecksPinnedBuildBeforePublishing(string architecture, string suffix, string distribution)
    {
        var runner = new Runner(architecture: architecture);
        var host = Host with { Architecture = architecture, Distribution = distribution };
        var image = Provisioner.Debian(architecture);
        Assert.Equal($"debian-13-generic-{suffix}-{Provisioner.DebianBuild}.qcow2", image.FileName);
        Assert.Matches("^[0-9a-f]{128}$", image.DebianSha512);
        Assert.StartsWith("SHA-512 ", image.ChecksumLabel);
        Assert.Equal($"{Provisioner.Catalogue}/{image.Id}/{image.FileName}", image.Source);
        Assert.Contains(Provisioner.DebianBuild, Provisioner.ReviewDebian(host));
        Assert.Contains("curl", VirtualSetup.Packages(host with { HostRangesComplete = true }));
        await Service(runner).ImportDebianAsync(host, Id, default);
        var downloads = runner.Calls.Where(c => c.FileName == "prlimit").ToArray();
        var official = Provisioner.DebianUrl + image.FileName;
        Assert.Equal(new[] { official, official.Replace("cloud.debian.org", "chuangtzu.ftp.acc.umu.se") },
            downloads.Select(c => c.Arguments.Last()));
        Assert.All(downloads, c =>
        {
            Assert.Contains("=https", c.Arguments);
            Assert.DoesNotContain("--location", c.Arguments);
            Assert.Contains("%{redirect_url}", c.Arguments);
            Assert.StartsWith("--fsize=", c.Arguments[0]);
        });
        var check = runner.Calls.Single(c => c.FileName == "sha512sum");
        var publish = runner.Calls.Single(c => c.FileName == "mv");
        Assert.True(runner.Calls.IndexOf(check) < runner.Calls.IndexOf(publish));
        Assert.Contains("--no-clobber", publish.Arguments);
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "rm");
    }

    [Theory]
    [InlineData("untrusted", 1)]
    [InlineData("loop", 2)]
    [InlineData("checksum", 2)]
    [InlineData("Download official Debian media", 1)]
    public async Task DebianRefusesUntrustedOrDamagedMedia(string failure, int count)
    {
        var runner = new Runner(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ImportDebianAsync(Host, Id, default));
        Assert.Equal(count, runner.Calls.Count(c => c.FileName == "prlimit"));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mv");
        var cleanup = runner.Calls.Single(c => c.FileName == "rm");
        Assert.All(cleanup.Arguments.Skip(2), p => Assert.StartsWith($"{Provisioner.Catalogue}/.import-{Id:N}/", p));
    }

    [Fact]
    public void DebianMirrorCannotChangeOriginSchemeOrImage()
    {
        var file = Provisioner.Debian("x86_64").FileName;
        var mirror = Provisioner.DebianUrl.Replace("cloud.debian.org", "chuangtzu.ftp.acc.umu.se") + file;
        Assert.True(Provisioner.DebianMirror(mirror, file));
        foreach (var invalid in new[] { mirror.Replace("https", "http"), mirror.Replace(".se/", ".se.evil.test/"),
            mirror.Replace(".se/", ".se@localhost/"), mirror.Replace(".se/", ".se:1234/"), mirror + "?a=1",
            mirror.Replace("amd64", "arm64"), mirror.Replace("/images/", "/etc/") })
            Assert.False(Provisioner.DebianMirror(invalid, file));
    }

    [Fact]
    public void DebianRefusesUnsupportedArchitectureAndInsufficientSpace()
    {
        Assert.Throws<InvalidOperationException>(() => Provisioner.Debian("s390x"));
        Assert.Throws<InvalidOperationException>(() => Provisioner.ReviewDebian(Host with { FreeGiB = 5 }));
        Assert.Throws<InvalidOperationException>(() => Provisioner.ReviewDebian(Host with { Kvm = false }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GuestAgentCanStartOnFirstBootOnlyWhenRequested(bool enabled)
    {
        var config = Provisioner.CloudConfig(Request with { GuestAgent = enabled }, Key);
        using var json = JsonDocument.Parse(config.Split('\n')[1]);
        var commands = json.RootElement.GetProperty("runcmd");
        var packages = json.RootElement.GetProperty("packages");
        if (enabled)
        {
            Assert.Equal("qemu-guest-agent", packages.EnumerateArray().Single().GetString());
            Assert.Equal(new[] { "systemctl", "start", "qemu-guest-agent.service" },
                commands.EnumerateArray().Single().EnumerateArray().Select(a => a.GetString()));
        }
        else
        {
            Assert.Empty(commands.EnumerateArray());
            Assert.Empty(packages.EnumerateArray());
        }
    }

    [Theory]
    [InlineData("x86_64", 17)]
    [InlineData("aarch64", 12)]
    public async Task CatalogueOnlyOffersHostMediaAndReviewsWithoutDownloading(string arch, int count)
    {
        var runner = new Runner();
        var service = Service(runner);
        var host = Host with { Architecture = arch };
        var images = Provisioner.CatalogueFor(arch).ToArray();
        Assert.Equal(count, images.Select(i => i.Id).Distinct().Count());
        Assert.Contains(images, i => i.Name.Contains("26.04 LTS"));
        foreach (var image in images)
        {
            var plan = await service.ReviewMediaAsync(host, new(image.Id), default);
            Assert.Contains(image.Name, plan.Title);
            Assert.Contains("30 days", plan.Summary);
            Assert.DoesNotContain("Minimum VM size", plan.Summary);
            Assert.Contains(image.Name, plan.Summary);
            Assert.Equal(arch, image.Architecture);
            if (image.Kind == "iso")
            {
                var xml = XElement.Parse(Provisioner.Definition(Request, image, Id));
                Assert.Contains(xml.Descendants("source"), e => (string?)e.Attribute("file") == image.Source);
            }
        }
        foreach (var invalid in new[] { "https://example.test/download", "../image", "ubuntu", "haos-18.4-other" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ImportMediaAsync(host, new(invalid), Id, default));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("aarch64")]
    public async Task ApplianceChecksBothDigestsAndUsesUefiWithoutAnInstaller(string arch)
    {
        var host = Host with { Architecture = arch };
        var image = Provisioner.CatalogueFor(arch).Single(i => i.Kind == "appliance");
        var runner = new Runner(download: image);
        await Service(runner).ImportMediaAsync(host, new(image.Id), Id, default);
        var commands = runner.Calls;
        Assert.DoesNotContain(commands.SelectMany(c => c.Arguments), a => a.Contains("sig=test"));
        var redirected = commands.Single(c => c.FileName == "prlimit" && c.StandardInputBytes != null);
        var record = commands.Single(c => c.FileName == "tee");
        Assert.DoesNotContain("sig=test", Encoding.UTF8.GetString(record.StandardInputBytes!));
        Assert.Contains("sig=test", Encoding.UTF8.GetString(redirected.StandardInputBytes!));
        int unpack = commands.FindIndex(c => c.Arguments.Contains("/usr/bin/xz"));
        Assert.True(commands.FindIndex(c => c.FileName == "sha256sum") < unpack);
        Assert.True(commands.FindLastIndex(c => c.FileName == "sha256sum") > unpack);
        Assert.True(commands.FindLastIndex(c => c.FileName == "sha256sum") < commands.FindIndex(c => c.FileName == "mv"));
        var xml = XElement.Parse(Provisioner.Definition(Request, image, Id));
        Assert.Equal("efi", (string?)xml.Element("os")?.Attribute("firmware"));
        Assert.Single(xml.Descendants("disk"));
        Provisioner.Validate(Request, host, image);
        foreach (var invalid in new[] { Request with { Cpu = 1 }, Request with { MemoryMiB = 1024 },
                     Request with { DiskGiB = 31 }, Request with { Network = "" } })
            Assert.Throws<InvalidOperationException>(() => Provisioner.Validate(invalid, host, image));
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("checksum")]
    [InlineData("disk")]
    public async Task FailedApplianceImportCannotPublish(string failure)
    {
        var image = Provisioner.CatalogueFor("x86_64").Single(i => i.Kind == "appliance");
        var runner = new Runner(failure, download: image);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).ImportMediaAsync(Host, new(image.Id), Id, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mv");
        if (failure != "disk") Assert.DoesNotContain(runner.Calls, c => c.Arguments.Contains("/usr/bin/xz"));
        Assert.Contains(runner.Calls, c => c.FileName == "rmdir");
    }

    [Fact]
    public async Task CatalogueAndSetupProgressRenderWithSharedControls()
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton(new OsDiscovery(null!, null!))
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton<ProtectedLocalStorage>().AddSingleton<ProtectedSessionStorage>()
            .AddSingleton(DispatchProxy.Create<IJSRuntime, UnusedService>()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Host"] = Host, ["Images"] = new[] { Image, Provisioner.Ubuntu("x86_64") } });
            string list = (await renderer.RenderComponentAsync<VmCatalogue>(parameters)).ToHtmlString();
            Assert.Contains("Image URL", list);
            Assert.DoesNotContain("Search prompt", list);
            Assert.DoesNotContain("Select Install", list);
            Assert.DoesNotContain("Home Assistant OS", list);
            var enabled = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Host"] = Host with { AvailableMiB = 3072 }, ["Images"] = Array.Empty<ProvisionImage>(),
                ["Provider"] = new OsProvider("fake", "Fixture")
            });
            var picker = (await renderer.RenderComponentAsync<VmCatalogue>(enabled)).ToHtmlString();
            Assert.Contains(">Search<", picker);
            foreach (var removed in new[] { "Reset prompt", "Refresh results", "Forget my request",
                "Filter results by name", "receives your question", "Choose an operating system" })
                Assert.DoesNotContain(removed, picker);
            Assert.Contains("Search prompt", picker);
            Assert.Contains("ui-select-input", picker);
            foreach (var preset in OsPrompt.Presets) Assert.Contains($"value=\"{preset.Id}\"", picker);
            Assert.DoesNotContain("Fixture", picker);
            Assert.Contains(OsDiscovery.DefaultQuestion, picker);
            Assert.True(picker.IndexOf("Search prompt", StringComparison.Ordinal) < picker.IndexOf("Image URL", StringComparison.Ordinal));
            Assert.DoesNotContain("Select Install", picker);
            Assert.DoesNotContain("Filter by category", picker);
            Assert.DoesNotContain("Visit publisher", picker);
            Assert.DoesNotContain("https://linuxmint.com/download.php", picker);
            Assert.DoesNotContain(OsDiscovery.DefaultQuestion, list);
            Assert.Contains("class=\"custom\" open", list);
            Assert.DoesNotContain("class=\"custom\" open", picker);
            var job = new VirtualJob(Id, Guid.Empty, DateTimeOffset.UtcNow.AddMinutes(-1),
                VirtualSetup.Title, "", "Running", VirtualSetup.DescribeStage("packages"));
            var html = (await renderer.RenderComponentAsync<VmProgress>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Job"] = job }))).ToHtmlString();
            Assert.Contains("Step 2 of 5", html);
            Assert.Contains("progressbar", html);
            Assert.Contains("elapsed", html);
            Assert.DoesNotContain("aria-valuenow", html);
        });
    }

    [Fact]
    public async Task InstallersUseTheirPinnedDigestAndRejectDamagedDownloads()
    {
        foreach (var image in Provisioner.CatalogueFor(Host.Architecture).Where(i => i.Kind == "iso"))
        {
            var runner = new Runner(download: image);
            await Service(runner).ImportMediaAsync(Host, new(image.Id), Id, default);
            Assert.Single(runner.Calls, c => c.FileName == "sha256sum");
            Assert.Single(runner.Calls, c => c.FileName == "mv");
            var broken = new Runner("checksum", download: image);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service(broken).ImportMediaAsync(Host, new(image.Id), Id, default));
            Assert.DoesNotContain(broken.Calls, c => c.FileName == "mv");
        }
    }
}
