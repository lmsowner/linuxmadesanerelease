// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    // Only a catalogue ID crosses the review boundary. Resolve all URLs and hashes here.
    internal static IEnumerable<ProvisionImage> CatalogueFor(string arch)
    {
        if (arch is not ("x86_64" or "aarch64")) yield break;
        bool arm = arch == "aarch64";
        yield return new ProvisionImage($"alpine-virt-3.25.1-{arch}", "Alpine Linux Virtual 3.25.1",
            $"alpine-virt-3.25.1-{arch}.iso", arm
                ? "cf1d3e11b10a910f56c09f5c72209f895ad568cc1bf05518958c3d1675bd4ebd"
                : "898a1dbca84095f8d154feb34c190d2e7d0c158057bf4013b41b666212d57352",
            arch, "iso", 512, 4, "raw")
        {
            Category = "Lightweight", Purpose = "Minimal Linux installer",
            DownloadBase = $"https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/{arch}/"
        };
        foreach (var installer in Installers(arch)) yield return installer;
        yield return Ubuntu(arch, "resolute");
        yield return Debian(arch);
        yield return Ubuntu(arch, "stonking");
        yield return Ubuntu(arch);
        yield return Ubuntu(arch, "jammy");
        if (!arm)
            yield return new ProvisionImage("ubuntu-desktop-26.04.1-amd64", "Ubuntu Desktop 26.04.1 LTS",
                "ubuntu-26.04.1-desktop-amd64.iso", "601e30fbf5d97759367c632e2c33630665039b7e2158fd068403da3ccf1bda1f",
                arch, "iso", 6144, 32, "raw")
            {
                Category = "Desktop", Purpose = "Graphical desktop installer", MinimumCpu = 2,
                DownloadBase = "https://releases.ubuntu.com/26.04/", DownloadLimitGiB = 7
            };
        // The first digest covers the unpacked disk. ArchiveSha256 comes from the
        // official release assets at github.com/home-assistant/operating-system/releases/tag/18.4.
        yield return new ProvisionImage($"haos-18.4-{arch}", "Home Assistant OS 18.4",
            arm ? "haos_generic-aarch64-18.4.qcow2" : "haos_ova-18.4.qcow2",
            arm ? "c094872ecef0ef78e152c3ca793abe14d45f95c32130c1e418677b6c949c3820"
                : "ff79d816ab3db5aeb00668638c8e413c7db9121eb6fcec45880d598f41eddeb6",
            arch, "appliance", 2048, 32, Uefi: true)
        {
            HomeAssistant = true, MinimumCpu = 2, Category = "Appliance", Purpose = "Home automation",
            DownloadBase = "https://github.com/home-assistant/operating-system/releases/download/18.4/",
            ArchiveSha256 = arm ? "1616dd368542591f7b144fc4b21fae51c8d1d23b4545a5b3904011d11ed724a3"
                : "756ec485b1b153099ca53e88a5eebd63a801d56b791afe5c6d63ef94a35dc02d"
        };
    }

    internal static ProvisionImage Resolve(HostInventory host, MediaRequest request)
    {
        Require(host.Libvirt && host.Kvm && host.Distribution is "ubuntu" or "debian",
            "Set up virtualisation on Ubuntu or Debian first.");
        return CatalogueFor(host.Architecture).SingleOrDefault(i => i.Id == request.ImageId)
            ?? throw new InvalidOperationException("Select a listed download for this processor.");
    }

    internal async Task<(string Title, string Summary)> ReviewMediaAsync(HostInventory host, MediaRequest request, CancellationToken token)
    {
        var image = Resolve(host, request);
        string title = $"Download {image.Name}";
        string retention = RetentionNotice + "\n\n";
        if (image.UbuntuRelease) return (title, retention + await ReviewUbuntuAsync(image, host, token));
        if (image.DebianSha512 != null) return (title, retention + ReviewDebian(host));
        Require(!File.Exists(image.Source), "This image is already in Images & ISOs.");
        Require(host.FreeGiB >= image.DownloadLimitGiB + 4, $"Free {image.DownloadLimitGiB + 4} GiB before downloading this image.");
        var checks = image.ArchiveSha256 != null
            ? "LMS checks the archive, unpacks it and checks the disk again. The guest needs UEFI and a network with internet access."
            : "LMS checks the installer against the published SHA-256 checksum.";
        return (title, retention + $"Download {image.Name} for {image.Architecture} from {new Uri(image.DownloadBase!).Host}. " +
            $"{checks} Allow up to {image.DownloadLimitGiB} GiB for the download. No machine will start.");
    }

    internal async Task ImportMediaAsync(HostInventory host, MediaRequest request, Guid id, CancellationToken token, ProvisionSize? size = null)
    {
        await ReviewMediaAsync(host, request, token);
        await ImportAsync(Resolve(host, request), id, token, size: size);
    }
}
