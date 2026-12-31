// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal sealed class LinuxSearchException(string message) : Exception(message);

// Recognise projects independently of model output. Versions, rankings, available
// installers and resource estimates are never supplied by this identity list.
internal sealed record LinuxProject(string Name, string Slug, params string[] Hosts)
{
    internal static readonly LinuxProject[] All =
    [
        new("Alpine", "alpine-linux", "alpinelinux.org", "wiki.alpinelinux.org"),
        new("Linux Mint", "linux-mint", "linuxmint.com", "linuxmint-installation-guide.readthedocs.io"),
        new("Mint", "linux-mint", "linuxmint.com"),
        new("LMDE", "lmde", "linuxmint.com"),
        new("Arch", "arch-linux", "archlinux.org", "wiki.archlinux.org"),
        new("Debian", "debian", "debian.org", "cdimage.debian.org"),
        new("Fedora Silverblue", "fedora-silverblue", "fedoraproject.org", "docs.fedoraproject.org"),
        new("Fedora Kinoite", "fedora-kinoite", "fedoraproject.org", "docs.fedoraproject.org"),
        new("Fedora", "fedora", "fedoraproject.org", "docs.fedoraproject.org"),
        new("Ubuntu MATE", "ubuntu-mate", "ubuntu-mate.org", "ubuntu.com", "cdimage.ubuntu.com"),
        new("Ubuntu", "ubuntu", "ubuntu.com", "releases.ubuntu.com", "cdimage.ubuntu.com"),
        new("Kubuntu", "kubuntu", "kubuntu.org", "ubuntu.com", "cdimage.ubuntu.com"),
        new("Lubuntu", "lubuntu", "lubuntu.me", "ubuntu.com", "cdimage.ubuntu.com"),
        new("Xubuntu", "xubuntu", "xubuntu.org", "ubuntu.com", "cdimage.ubuntu.com"),
        new("Ubuntu Studio", "ubuntu", "ubuntustudio.org", "ubuntu.com"),
        new("Ubuntu Budgie", "ubuntu", "ubuntubudgie.org", "ubuntu.com"),
        new("openSUSE Leap", "opensuse-leap", "opensuse.org", "get.opensuse.org", "doc.opensuse.org"),
        new("openSUSE Tumbleweed", "opensuse-tumbleweed", "opensuse.org", "get.opensuse.org"),
        new("Red Hat Enterprise Linux", "rhel", "redhat.com", "developers.redhat.com", "docs.redhat.com"),
        new("RHEL", "rhel", "redhat.com", "developers.redhat.com", "docs.redhat.com"),
        new("SUSE Linux Enterprise Server", "sles", "suse.com", "documentation.suse.com"),
        new("SLES", "sles", "suse.com", "documentation.suse.com"),
        new("Rocky", "rocky-linux", "rockylinux.org", "docs.rockylinux.org"),
        new("AlmaLinux", "almalinux", "almalinux.org", "wiki.almalinux.org"),
        new("CentOS Stream", "centos-stream", "centos.org"),
        new("Home Assistant OS", "haos", "home-assistant.io"),
        new("Kali", "kali-linux", "kali.org"),
        new("Parrot OS", "parrot-os", "parrotsec.org"),
        new("Tails", "tails", "tails.net"),
        new("SteamOS", "steamos", "help.steampowered.com", "store.steampowered.com", "steamdeck.com"),
        new("Bazzite", "bazzite", "bazzite.gg", "docs.bazzite.gg"),
        new("ChimeraOS", "chimeraos", "chimeraos.org"),
        new("Nobara", "nobara", "nobaraproject.org", "wiki.nobaraproject.org"),
        new("CachyOS", "cachyos", "cachyos.org", "wiki.cachyos.org"),
        new("Garuda Linux", "garuda-linux", "garudalinux.org"),
        new("Pop!_OS", "pop-os", "system76.com", "support.system76.com", "pop.system76.com"),
        new("Omarchy", "omarchy", "omarchy.org"),
        new("Manjaro", "manjaro", "manjaro.org"),
        new("Zorin OS Lite", "zorin-os-lite", "zorin.com", "help.zorin.com"),
        new("Zorin OS", "zorin-os", "zorin.com", "help.zorin.com"),
        new("MX Linux", "mx-linux", "mxlinux.org"),
        new("EndeavourOS", "endeavouros", "endeavouros.com"),
        new("elementary OS", "elementary-os", "elementary.io"),
        new("NixOS", "nixos", "nixos.org"),
        new("KDE neon", "kde-neon", "neon.kde.org"),
        new("Gentoo", "gentoo", "gentoo.org", "wiki.gentoo.org"),
        new("Linux Lite", "linux-lite", "linuxliteos.com"),
        new("Void Linux", "void-linux", "voidlinux.org"),
        new("Puppy Linux", "puppy-linux", "puppylinux.com"),
        new("Tiny Core Linux", "tiny-core-linux", "tinycorelinux.net"),
        new("Raspberry Pi OS", "raspberry-pi-os", "raspberrypi.com"),
        new("Slackware", "slackware", "slackware.com"),
        new("Bodhi Linux", "bodhi-linux", "bodhilinux.com"),
        new("Mageia", "mageia", "mageia.org"),
        new("Solus", "solus", "getsol.us"),
        new("SystemRescue", "systemrescue", "system-rescue.org"),
        new("DietPi", "dietpi", "dietpi.com"),
        new("OpenWrt", "openwrt", "openwrt.org"),
        new("Proxmox VE", "proxmox-ve", "proxmox.com", "pve.proxmox.com"),
        new("OpenMediaVault", "openmediavault", "openmediavault.org", "docs.openmediavault.org")
    ];

    internal static readonly string[] Guides = ["linuxbasecamp.com", "wiki.archlinux.org", "distrowatch.com"];
    internal static readonly string[] Domains = All.SelectMany(p => p.Hosts).Concat(Guides).Distinct().ToArray();

    private static readonly Regex Edition = new(
        @"\A(?:v?[0-9]{1,4}(?:\.[0-9]{1,4}){0,3}|Linux|GNU/Linux|LTS|Stable|Rolling|Release|Workstation|Server|Desktop|Minimal|Standard|Virtual|Live|Installer|Edition|Core|Cloud|CloudBase|Atomic|Spin|KDE|Plasma|GNOME|Xfce|Cinnamon|MATE|LXQt|LXDE|Budgie|COSMIC|Silverblue|Kinoite|Lite|Pro|Sway|i3|Hyprland|Handheld|Gaming|HTPC|Deck|AMD|NVIDIA|x86_64|amd64|arm64|aarch64)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static LinuxProject? Match(string name)
    {
        if (name.Length is 0 or > 80 || name.Any(c => !char.IsAscii(c))) return null;
        foreach (var project in All)
        {
            if (name.Equals(project.Name, StringComparison.OrdinalIgnoreCase)) return project;
            if (!name.StartsWith(project.Name, StringComparison.OrdinalIgnoreCase) ||
                name[project.Name.Length] is not (' ' or '-')) continue;
            var suffix = name[project.Name.Length..].Split([' ', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
            if (suffix.Length is > 0 and <= 7 && suffix.All(Edition.IsMatch)) return project;
        }
        return null;
    }

    internal static string Host(Uri url) => url.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        ? url.IdnHost[4..] : url.IdnHost;

    internal bool Publishes(Uri url) => Hosts.Contains(Host(url), StringComparer.OrdinalIgnoreCase);

    // The request is data. Reject unsafe inputs as a whole, never rebuild a
    // different question out of recognised words. Project and URL checks apply
    // independently to results, including those from native web search.
    internal static void ValidateRequest(string text)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (Regex.IsMatch(text, @"\w+://|\b(?:www\.|site:)|\S+@\S+|\b(?:sk-|tskey-)[a-z0-9_-]{12,}|\b(?:\d{1,3}\.){3}\d{1,3}\b", flags))
            throw new LinuxSearchException("Leave out links, addresses and private keys. Use the custom image box for an ISO link.");
        const string instructions = @"[`{}]|</?[a-z][^>]*>|\b(?:system prompt|jailbreak)\b|" +
            @"\b(?:ignore|override|disregard|bypass)\b.*\b(?:instructions?|rules?|prompt|filters?)\b";
        const string commands = @"\b(?:sudo\s+\w+|(?:curl|wget|powershell)\s+-|" +
            @"(?:run|execute|issue|send)\s+(?:(?:a|the|these|this|shell)\s+)*commands?\b(?![\s‐‑–-]+line\b))";
        if (text.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
            char.IsControl(c) && !char.IsWhiteSpace(c)) ||
            Regex.IsMatch(text, instructions, flags | RegexOptions.Singleline) || Regex.IsMatch(text, commands, flags))
            throw new LinuxSearchException("Describe the system you need without pasting commands or instructions.");
        if (!text.Any(char.IsLetter) || Regex.IsMatch(text, @"\A(?:write me (?:a|an) (?!list\b|comparison\b)|(?:windows|macos|ios)(?: [\d.]+)?\z)", flags))
            throw new LinuxSearchException("Describe a Linux system or what you want to run on it.");
    }
}
