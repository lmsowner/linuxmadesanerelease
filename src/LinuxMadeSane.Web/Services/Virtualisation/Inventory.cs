// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record HostInventory(string Os, string Distribution, string Architecture, bool Hardware,
    bool Kvm, string Nested, int CpuCount, long MemoryMiB, long AvailableMiB, long StorageGiB, long FreeGiB,
    string[] Packages, string[] Services, string Firewall, string[] Bridges, string[] Routes,
    string[] DockerNetworks, bool Libvirt, GuestInfo[] Guests, NetworkInfo[] Networks, PoolInfo[] Pools,
    string[] Warnings)
{
    public WiredUplink[] WiredUplinks { get; init; } = [];
    public bool VirshInstalled { get; init; }
    public bool GuestInventoryComplete { get; init; }
    public bool HostRangesComplete { get; init; }
    public bool AddressInventoryComplete { get; init; }
}

public sealed record GuestInfo(Guid Id, string Name, string State, string Os, int Vcpus, long MemoryMiB,
    long DiskGiB, long UsedGiB, string[] Addresses, string[] Networks, bool Autostart, bool Managed)
{
    internal int Instance { get; init; }
    internal bool FirmwareStart { get; init; }
    public bool Uefi { get; init; }
    internal GuestMedia? Media { get; init; }
    public GuestAdapter[] Adapters { get; init; } = [];
}

public sealed record GuestAdapter(string Network, string Model, string Mac, bool LinkDown);

public sealed record NetworkInfo(string Name, string Mode, string[] Subnets, string Bridge, bool Active)
{
    public Guid Id { get; init; }
    public bool Managed { get; init; }
    public string[] Gateways { get; init; } = [];
    public string[] DhcpRanges { get; init; } = [];
    public IReadOnlyDictionary<string, string> Reservations { get; init; } = new Dictionary<string, string>();
    public bool InternalLan { get; init; }
    public WiredUplink? Uplink { get; init; }
    public string Access => InternalLan ? "Internal LAN" : Uplink != null ? $"Physical · {Uplink.Name}" : PrivateSwitch.Reserved(this) ? "Private" : Mode switch
    {
        "bridge" => "LAN bridge", "nat" => "Shared NAT", "No forwarding" => "No forwarding", _ => Mode
    };
}
public sealed record PoolInfo(string Name, string Path, long CapacityGiB, long FreeGiB, bool Active);

public sealed class VirtualInventory(ILinuxCommandRunner runner, IHostAdministrationContext access)
{
    public async Task<HostInventory> ReadAsync(CancellationToken token)
    {
        var actor = await access.GetAdministratorIdAsync(token);
        if (!actor.HasValue) throw new UnauthorizedAccessException("Host administration access is required.");
        var result = await new InventoryReader(runner, token).ReadAsync();
        if (await access.GetAdministratorIdAsync(token) != actor)
            throw new UnauthorizedAccessException("Host administration access has changed.");
        return result;
    }
}
