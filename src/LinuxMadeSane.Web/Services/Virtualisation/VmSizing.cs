// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

// Carry the hint only with the user's selected media. Custom URLs never inherit it.
public abstract record VmInstallChoice(ProvisionSize? Suggested)
{
    public sealed record Existing(string Id, ProvisionSize? Size) : VmInstallChoice(Size);
    public sealed record Download(MediaRequest Image, ProvisionSize? Size) : VmInstallChoice(Size);
    public sealed record Import(MediaLink Link, ProvisionSize? Size) : VmInstallChoice(Size);
}

// The requested size is a starting point for the wizard. Only a reviewed ProvisionRequest allocates anything.
public sealed class VmSizing
{
    internal ProvisionImage Image { get; }
    internal ProvisionSize Minimum { get; }
    internal ProvisionSize Limit { get; }
    internal ProvisionSize[] Presets { get; }
    internal ProvisionSize Suggested { get; }
    internal ProvisionSize Initial { get; }
    internal long AssignedCpu { get; }
    internal bool CanFit => Fits(Minimum);

    internal ProvisionSize? SearchSize { get; }

    internal static string Shortfall(HostInventory host, ProvisionSize? estimate, ProvisionImage? image)
    {
        if (estimate == null && image == null) return "";
        int cpu = (estimate?.Cpu ?? image!.MinimumCpu) - host.CpuCount;
        int ram = (estimate?.Ram ?? image!.MinimumMiB) - Bound(Provisioner.AvailableMemory(host));
        int disk = (estimate?.Disk ?? image!.MinimumGiB) - Bound(host.FreeGiB - 4);
        if (cpu <= 0 && ram <= 0 && disk <= 0) return "";
        var missing = new List<string>(3);
        if (cpu > 0) missing.Add(Cpu(cpu));
        if (ram > 0) missing.Add($"{Ram(ram)} RAM");
        if (disk > 0) missing.Add($"{disk} GiB disk");
        return string.Join(", ", missing);
    }

    internal static ProvisionSize? Estimate(int cpu, int ram, int disk, ProvisionImage? image)
    {
        if (cpu is < 1 or > 256 || ram is < 512 or > 1048576 || disk is < 1 or > 16384)
            return null;
        return new("Search", Math.Max(cpu, image?.MinimumCpu ?? 1), Math.Max(ram, image?.MinimumMiB ?? 512),
            Math.Max(disk, image?.MinimumGiB ?? 1));
    }

    internal VmSizing(HostInventory host, ProvisionImage image, ProvisionSize[] presets, ProvisionSize? suggestion = null)
    {
        Image = image;
        Minimum = new("Minimum", image.MinimumCpu, image.MinimumMiB, image.MinimumGiB);
        Limit = new("Limit", host.CpuCount, Bound(Provisioner.AvailableMemory(host)), Bound(host.FreeGiB - 4));
        AssignedCpu = host.Guests.Sum(g => (long)g.Vcpus);
        Presets = [Minimum, ..presets.Where(Fits)];
        Suggested = Presets.Skip(1).OrderBy(p => p.Name == "Micro").FirstOrDefault() ?? Minimum;
        if (suggestion != null)
        {
            SearchSize = Estimate(suggestion.Cpu, suggestion.Ram, suggestion.Disk, image);
            if (SearchSize != null && Fits(SearchSize))
            {
                Suggested = Presets.FirstOrDefault(p => p.Cpu == SearchSize.Cpu && p.Ram == SearchSize.Ram &&
                    p.Disk == SearchSize.Disk) ?? SearchSize;
                if (Suggested == SearchSize) Presets = [.. Presets, SearchSize];
            }
        }
        Initial = image.Download?.Size is { } saved && Fits(saved) ? saved : Suggested;
    }

    private static int Bound(long n) => (int)Math.Clamp(n, 0, int.MaxValue);
    internal bool Fits(ProvisionSize size) =>
        size.Cpu >= Minimum.Cpu && size.Cpu <= Limit.Cpu &&
        size.Ram >= Minimum.Ram && size.Ram <= Limit.Ram &&
        size.Disk >= Minimum.Disk && size.Disk <= Limit.Disk;

    internal static string Ram(int mib) => mib % 1024 == 0 ? $"{mib / 1024} GiB" :
        mib >= 1024 && mib % 256 == 0 ? $"{mib / 1024m:0.##} GiB" : $"{mib} MiB";
    internal static string Cpu(int value) => $"{value} vCPU{(value == 1 ? "" : "s")}";
    internal static string Summary(ProvisionSize size) => $"{Cpu(size.Cpu)} · {Ram(size.Ram)} RAM · {size.Disk} GiB disk";

    internal static IEnumerable<int> Choices(int min, int max, int selected, int unit)
    {
        // Bound the menu even on a server with several terabytes of storage.
        var values = new SortedSet<int> { min, max, selected };
        for (long n = unit; n <= max; n *= 2)
        {
            values.Add((int)n);
            if (n >= 2 && n + n / 2 <= max) values.Add((int)(n + n / 2));
        }
        return values.Where(v => v >= min && v <= max);
    }
}
