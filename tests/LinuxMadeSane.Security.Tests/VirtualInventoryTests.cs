// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualInventoryTests
{
    private const string Id = "1da34f73-63c7-4162-85cf-dcd6aae39103";

    private sealed class Access(Guid? actor) : IHostAdministrationContext
    {
        public Guid? Actor { get; set; } = actor;
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult(Actor);
    }

    private sealed class Fixture(Func<string, string?> data) : ILinuxCommandRunner
    {
        public List<LinuxCommandRequest> Queries { get; } = [];

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun,
            CancellationToken cancellationToken = default)
        {
            Queries.Add(request);
            var line = request.FileName + " " + string.Join(' ', request.Arguments);
            var result = data(line.Replace("virsh --readonly --connect qemu:///system ", "virsh "));
            return Task.FromResult(new LinuxCommandResult(line, result == null ? 1 : 0, result ?? "",
                "Do not expose stderr", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }

    private static string? Answer(string q) => q switch
    {
        "virsh --version" => "10.0",
        "virsh capabilities" => "<capabilities><guest><arch><domain type='kvm'/></arch></guest></capabilities>",
        "virsh list --all --uuid" or "virsh list --all --autostart --uuid" or
        "virsh net-list --all --uuid" or "virsh net-list --uuid" or
        "virsh pool-list --all --uuid" or "virsh pool-list --uuid" => Id,
        "virsh net-dumpxml " + Id => $"""
            <network><uuid>{Id}</uuid><name>dev</name><forward mode="nat"/><bridge name="virbr0"/>
            <ip address="192.168.122.1" netmask="255.255.255.0"/>
            <ip family="ipv6" address="fd00::1" prefix="64"/></network>
            """,
        "virsh pool-dumpxml " + Id => """
            <pool><name>default</name><capacity unit="bytes">53687091200</capacity>
            <available unit="bytes">21474836480</available><target><path>/store</path></target></pool>
            """,
        "virsh dumpxml " + Id => $"""
            <domain><name>Example</name><uuid>{Id}</uuid><memory unit="KiB">4194304</memory><vcpu>2</vcpu>
            <devices><disk device="disk"><target dev="vda"/></disk>
            <interface type="network"><source network="dev"/></interface>
            <channel><target name="org.qemu.guest_agent.0" state="connected"/></channel></devices></domain>
            """,
        "virsh domstats --raw --state --block " + Id =>
            "state.state=1\nblock.count=1\nblock.0.name=vda\nblock.0.capacity=34359738368\nblock.0.allocation=2147483648",
        "virsh --connect qemu:///system domifaddr " + Id + " --source agent" =>
            "lo 00:00:00:00:00:00 ipv4 127.0.0.1/8\neth0 - ipv6 fd00::3/64\neth0 - ipv4 192.168.122.5/24",
        "virsh domifaddr " + Id + " --source lease" => "vnet0 - ipv4 192.168.122.10/24",
        "cat /etc/os-release" => "ID=ubuntu\nPRETTY_NAME=\"Ubuntu 24.04 LTS\"",
        "cat /proc/meminfo" => "MemTotal: 8388608 kB\nMemAvailable: 1048576 kB",
        "cat /sys/module/kvm_amd/parameters/nested" => "1",
        "uname -m" => "x86_64",
        "test -c /dev/kvm" => "",
        "getconf _NPROCESSORS_ONLN" => "8",
        "ip -j -4 route show table all" => """[{"dst":"default"},{"dst":"10.0.0.0/24"},{"dst":"100.70.1.2"}]""",
        "ip -j -6 route show table all" => """[{"dst":"fd42:1::/64"}]""",
        "ip -j link show type bridge" => """[{"ifname":"br0"}]""",
        "docker --version" => "25",
        "docker network ls -q" => "abcdef123456",
        "ufw status" => "Status: active",
        _ when q.StartsWith("docker network inspect") => "172.17.0.0/16 fd00:2::/64",
        _ when q.StartsWith("df ") => "Size Avail\n107374182400 53687091200",
        _ when q.StartsWith("dpkg-query") => "libvirt-clients ii\nqemu-system-x86 ii\novmf rc",
        _ => null
    };

    [Fact]
    public async Task HostWriteNeedsVerifiedActorUnchangedPreviewAndSingleUseConfirmation()
    {
        var actor = Guid.NewGuid();
        var access = new Access(null);
        var package = "ipxe-qemu";
        var runner = new Fixture(q => q switch
        {
            "virsh --version" => null,
            _ when q.StartsWith("apt-get --simulate") => $"Inst {package} (1)\nConf {package} (1)",
            _ => Answer(q)
        });
        using var services = new ServiceCollection().AddSingleton<ILinuxCommandRunner>(runner)
            .AddScoped<VirtualSetup>().BuildServiceProvider();
        var actions = new VirtualOperations(access, new VirtualInventory(runner, access), null!,
            services.GetRequiredService<IServiceScopeFactory>(), null!);
        Task<VirtualReview> Plan() => actions.ReviewAsync(new SetupRequest(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Plan);
        access.Actor = Guid.Empty;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Plan);
        Assert.Empty(runner.Queries);
        access.Actor = actor;
        var plan = await Plan();
        access.Actor = Guid.NewGuid();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => actions.ConfirmAsync(plan.Id, default));
        access.Actor = actor;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => actions.ConfirmAsync(plan.Id, default));
        plan = await Plan();
        package = "different-package";
        await Assert.ThrowsAsync<InvalidOperationException>(() => actions.ConfirmAsync(plan.Id, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => actions.ConfirmAsync(plan.Id, default));
        Assert.DoesNotContain(runner.Queries, q => q.FileName == "apt-get" && !q.Arguments.Contains("--simulate"));
    }

    [Theory]
    [InlineData("[{},{}]", true)]
    [InlineData("[{}, {\"ifname\":\"virbr0\"}]", true)]
    [InlineData("[{\"unexpected\":1}]", false)]
    public async Task RecognisesUbuntuBridgeFilterPlaceholders(string json, bool complete)
    {
        var runner = new Fixture(q => q == "ip -j link show type bridge" ? json : Answer(q));
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.Equal(complete, host.HostRangesComplete);
        Assert.Equal(json.Contains("virbr0"), host.Bridges.Contains("virbr0"));
    }

    [Fact]
    public async Task ExistingUnmanagedMachineRemainsReadOnly()
    {
        var runner = new Fixture(Answer);
        var inventory = new VirtualInventory(runner, new Access(Guid.Empty));
        Assert.Empty(runner.Queries);
        var result = await inventory.ReadAsync(default);
        Assert.True(result.Kvm && result.Libvirt && result.AddressInventoryComplete && result.GuestInventoryComplete);
        Assert.Equal("ubuntu", result.Distribution);
        Assert.Equal("Enabled", result.Nested);
        Assert.Equal(1024, result.AvailableMiB);
        Assert.Equal(50, result.FreeGiB);
        Assert.Contains("UFW", result.Firewall);
        Assert.Equal(["libvirt-clients", "qemu-system-x86"], result.Packages);
        Assert.Contains("100.70.1.2/32", result.Routes);
        Assert.Contains("fd42:1::/64", result.Routes);
        Assert.Contains("172.17.0.0/16", result.DockerNetworks);
        Assert.Contains("br0", result.Bridges);
        Assert.Equal(20, Assert.Single(result.Pools).FreeGiB);
        Assert.Equal(Guid.Parse(Id), Assert.Single(result.Networks).Id);
        Assert.Equal(["192.168.122.1/24", "fd00::1/64"], Assert.Single(result.Networks).Subnets);
        var guest = Assert.Single(result.Guests);
        Assert.False(guest.Managed);
        Assert.True(guest.Autostart);
        Assert.Equal(4096, guest.MemoryMiB);
        Assert.Equal(32, guest.DiskGiB);
        Assert.Equal(2, guest.UsedGiB);
        Assert.Equal("192.168.122.10", Assert.Single(guest.Addresses));
        Assert.DoesNotContain(runner.Queries, r => r.Arguments.Contains("agent"));
        Assert.Equal("dev", Assert.Single(guest.Networks));
        Assert.All(runner.Queries.Where(r => r.FileName == "virsh" && !r.Arguments.Contains("--version")),
            r => Assert.Equal(["--readonly", "--connect", "qemu:///system"], r.Arguments.Take(3)));
        Assert.DoesNotContain(runner.Queries, r => r.FileName is "sh" or "bash" || r.Arguments.Contains("start"));
    }

    [Fact]
    public async Task ConnectedManagedAgentUsesOneFixedTimeLimitedAddressQuery()
    {
        var runner = new Fixture(q => q == "virsh dumpxml " + Id
            ? Answer(q)!.Replace("<devices>", "<metadata><managed xmlns='urn:linuxmadesane:virtualisation:1'/></metadata><devices>")
            : Answer(q));
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.Equal(["fd00::3", "192.168.122.5"], Assert.Single(host.Guests).Addresses);
        var query = Assert.Single(runner.Queries, r => r.FileName == "virsh"
            && !r.Arguments.Contains("--version") && !r.Arguments.Contains("--readonly"));
        Assert.Equal(["--connect", "qemu:///system", "domifaddr", Id, "--source", "agent"], query.Arguments);
        Assert.True(query.Timeout <= TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task MissingBlockStatisticsUseDiskDetailsWithoutCountingDisksTwice()
    {
        var runner = new Fixture(q => q switch
        {
            "virsh dumpxml " + Id => Answer(q)!.Replace("</devices>",
                "<disk device='disk'><target dev='vdb'/></disk></devices>"),
            "virsh domblkinfo " + Id + " --all" =>
                "vda 34359738368 2147483648 2147483648\nvdb 8589934592 1073741824 1073741824",
            _ => Answer(q)
        });
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        var guest = Assert.Single(host.Guests);
        Assert.Equal(40, guest.DiskGiB);
        Assert.Equal(3, guest.UsedGiB);
    }

    [Fact]
    public async Task ReplacedNetworkIsNotReportedOrUsedForNewAllocations()
    {
        var runner = new Fixture(q => q == "virsh net-dumpxml " + Id
            ? Answer(q)!.Replace(Id, Guid.NewGuid().ToString()) : Answer(q));
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.False(host.AddressInventoryComplete);
        Assert.Empty(host.Networks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BeforeSetupCheckHostRangesIndependentlyOfLibvirt(bool unknownDockerDaemon)
    {
        var runner = new Fixture(q => q switch
        {
            "virsh --version" or "docker --version" => null,
            "test -S /var/run/docker.sock" => unknownDockerDaemon ? "" : null,
            _ => Answer(q)
        });
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.Equal(!unknownDockerDaemon, host.HostRangesComplete);
        Assert.False(host.AddressInventoryComplete);
    }

    [Fact]
    public async Task NoToolsOrHardwareDoesNotInstallOrInventResources()
    {
        var runner = new Fixture(_ => null);
        var result = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.False(result.Hardware || result.Kvm || result.VirshInstalled || result.Libvirt ||
            result.GuestInventoryComplete || result.AddressInventoryComplete);
        Assert.Empty(result.Guests);
        Assert.DoesNotContain(runner.Queries, r => r.FileName is "apt" or "apt-get" or "dnf");
    }

    [Fact]
    public async Task HandlesMissingAgentAndUnsafeInputWithoutGuessing()
    {
        var runner = new Fixture(q => q switch
        {
            "virsh dumpxml " + Id => Answer(q)!.Replace("<devices>",
                "<metadata><managed xmlns='urn:linuxmadesane:virtualisation:1' os='Debian'/></metadata><devices>"),
            "virsh --connect qemu:///system domifaddr " + Id + " --source agent" => null,
            "docker network ls -q" => "--unexpected",
            "ip -j -6 route show table all" => "{",
            _ => Answer(q)
        });
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        var guest = Assert.Single(host.Guests);
        Assert.True(guest.Managed);
        Assert.Equal("Debian", guest.Os);
        Assert.Equal("192.168.122.10", Assert.Single(guest.Addresses));
        Assert.False(host.AddressInventoryComplete);
        Assert.DoesNotContain(runner.Queries, r => r.Arguments.Contains("--unexpected"));
    }

    [Fact]
    public async Task MalformedOrTruncatedInventoryCannotApproveCapacity()
    {
        var runner = new Fixture(q => q switch
        {
            "virsh list --all --uuid" => Id + "\n--bad-entry",
            "virsh dumpxml " + Id => "<!DOCTYPE domain [<!ENTITY n 'unsafe'>]><domain><name>&n;</name></domain>",
            _ => Answer(q)
        });
        var host = await new VirtualInventory(runner, new Access(Guid.Empty)).ReadAsync(default);
        Assert.Empty(host.Guests);
        Assert.False(host.GuestInventoryComplete);
        Assert.DoesNotContain(runner.Queries, r => r.Arguments.Contains("--bad-entry"));
    }

    [Fact]
    public async Task DeniedRevokedAndCancelledReadsNeverReturnData()
    {
        var access = new Access(null);
        var runner = new Fixture(q => { access.Actor = null; return Answer(q); });
        var inventory = new VirtualInventory(runner, access);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.ReadAsync(default));
        access.Actor = Guid.NewGuid();
        await Assert.ThrowsAsync<OperationCanceledException>(() => inventory.ReadAsync(new CancellationToken(true)));
        Assert.Empty(runner.Queries);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.ReadAsync(default));
    }
}
