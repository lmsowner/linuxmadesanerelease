// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    // Use fixed publisher releases and verified mirror paths. Never use a URL returned by a model.
    private static IEnumerable<ProvisionImage> Installers(string arch)
    {
        bool arm = arch == "aarch64";
        string suffix = arm ? "arm64" : "amd64";
        ProvisionImage Iso(string name, string category, string purpose, int memory, int disk,
            string root, string file, string sha, int download = 5) =>
            new(file[..^4], name, file, sha, arch, "iso", memory, disk, "raw")
            {
                Category = category, Purpose = purpose, DownloadBase = root, DownloadLimitGiB = download,
                MinimumCpu = memory >= 4096 ? 2 : 1
            };

        yield return Iso("Alpine Standard 3.25.1", "Lightweight", "General installer with broader hardware support", 512, 4,
            $"https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/{arch}/", $"alpine-standard-3.25.1-{arch}.iso",
            arm ? "81f50cab6bf7737a24e5fcac660d70fac1109f713d00856997177f8d3e37cd45"
                : "13057c3b790989a1a37a7543818545152a78d6eb7e90c8cbe7b48e98fc19fbc9", 1);
        if (!arm)
        {
            yield return Iso("Arch Linux · December 2026", "Lightweight", "Rolling release for hands-on configuration", 1024, 16,
                "https://geo.mirror.pkgbuild.com/iso/2026.12.01/", "archlinux-2026.12.01-x86_64.iso",
                "f8afaefe7db7f33017f6b510526f565867b4482977c68e8b2d3b6471f274f468", 2);
            foreach (var (edition, digest) in new[] {
                ("Cinnamon", "ec7a7bf20016d2fcc571f3ab677a153086d190c2a956fd15d85e822f48aabbec"),
                ("Xfce", "fe25a1fd43be35ca11634d9c4f351900d5dabc31599d89924eada674b9b8ff25"),
                ("MATE", "0c15e6846a78485f371829cbe106545bd4fe76f5e7bfffa42323f04c17abbe18") })
                yield return Iso($"Linux Mint 27 {edition}", "Desktop", edition switch
                {
                    "Cinnamon" => "Familiar desktop with a modern menu and visual effects",
                    "Xfce" => "Lighter desktop for a smaller VM",
                    _ => "Traditional desktop with simple menus and panels"
                }, 2048, 32,
                    "https://mirrors.edge.kernel.org/linuxmint/stable/27/", $"linuxmint-27-{edition.ToLowerInvariant()}-64bit.iso", digest, 4);
        }
        yield return Iso("Fedora Server 45", "Server", "Server with a web management console", 2048, 24,
            $"https://dl.fedoraproject.org/pub/fedora/linux/releases/45/Server/{arch}/iso/", $"Fedora-Server-dvd-{arch}-45-1.4.iso",
            arm ? "e7ed8f24921a3dd3a7ec9fbff9d3316bef0d568d29468e5a7c5e275a1de9a589"
                : "fcc0f623708ddbd7656df152510ba018bad618bfc99879e73809255fb11a48ff");
        yield return Iso("Fedora Workstation 45", "Desktop", "GNOME workstation", 4096, 40,
            $"https://dl.fedoraproject.org/pub/fedora/linux/releases/45/Workstation/{arch}/iso/", $"Fedora-Workstation-Live-45-1.4.{arch}.iso",
            arm ? "ad73a977709d417f5b7dda4147fc071396b9d8d2bdcca2df615aa3aab7673710"
                : "68338c6bfe4f0d64151f2e47efe9f44a8855ad05b460e56b844fb3fa2c9a3beb", 4);
        yield return Iso("openSUSE Leap 16.1", "Server", "Offline installer for desktop or server", 4096, 32,
            "https://mirror.nl.leaseweb.net/opensuse/distribution/leap/16.1/offline/",
            $"Leap-16.1-offline-installer-{arch}-Build60.2.install.iso",
            arm ? "9f5d4d7163ed386b17610b24fc149ff23ecee98e0ada26ddb2b14edd46fa4b0f"
                : "91970c13c3e1dd825c6d6166a97e4576e66eae0731465db08b6910b2e4d33da1");
        yield return Iso("Kali Linux 2026.4", "Specialist", "Security training lab", 2048, 32,
            "https://kali.download/base-images/kali-2026.4/", $"kali-linux-2026.4-installer-{suffix}.iso",
            arm ? "5a3119d57adec751e2ab017983ad1fa924e5369339ac20012d78665d81a67ddc"
                : "d5adef136e9d94ab207dd4d12418907b839692ceb759516cd2eeb65bef7da56e", 6);
    }
}
