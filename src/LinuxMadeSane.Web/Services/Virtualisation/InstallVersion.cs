// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// The browser selects an opaque key. The reviewed media, digest and address
// remain bound to that option on the server as later manifests arrive.
internal sealed record InstallVersion(string Id, string Label, ProvisionImage? Image, OsEditions.Edition? Edition, bool Saved)
{
    internal static InstallVersion[] List(IEnumerable<ProvisionImage> local, IReadOnlyList<ProvisionImage> saved,
        OsEditions.Edition[] published, string? desktop)
    {
        var matching = published.Where(e => DesktopSearch.Fits(e.File, desktop)).ToArray();
        var cached = saved.Where(i => i.Kind == "iso" && matching.Any(e => e.Link.Sha256 == i.Sha256));
        var images = local.Where(i => DesktopSearch.Fits(i.Name, desktop)).Concat(cached).DistinctBy(i => i.Id).ToArray();
        return images.Select(i => new InstallVersion("local-" + i.Id, i.Name, i, null, saved.Any(s => s.Id == i.Id)))
            .Concat(matching.Where(e => !images.Any(i => i.Sha256 == e.Link.Sha256 || i.DownloadBase + i.FileName == e.Link.Url))
                .Select(e => new InstallVersion("iso-" + e.Link.Sha256, e.DisplayName, null, e, false)))
            .DistinctBy(v => v.Id).OrderByDescending(v => v.Saved)
            .ThenByDescending(v => v.Image != null).ThenByDescending(v => VersionNumber(v.Label))
            .ThenBy(v => v.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Number(string text) => Regex.Match(text, @"\b[0-9]+(?:\.[0-9]+){0,3}\b").Value;
    private static Version? VersionNumber(string text) => Version.TryParse(Number(text), out var value) ? value : null;

    internal static InstallVersion? Preferred(InstallVersion[] versions, string name)
    {
        var exact = versions.FirstOrDefault(v => v.Label.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var release = Number(name);
        var matches = versions.Where(v => release.Length == 0 || Number(v.Label) == release ||
            Number(v.Label).StartsWith(release + ".", StringComparison.Ordinal));
        foreach (var kind in new[] { "Minimal", "Desktop", "Server" })
            if (name.Contains(kind, StringComparison.OrdinalIgnoreCase))
                matches = matches.Where(v => v.Label.Contains(kind, StringComparison.OrdinalIgnoreCase));
        return matches.FirstOrDefault();
    }

    internal string Summary => Image switch
    {
        { Kind: "cloud" } => "Cloud image. You’ll need an SSH key to sign in.",
        { HomeAssistant: true } => "Home automation appliance. The VM needs UEFI and network access.",
        { } image => image.Purpose,
        _ when Edition!.File.Contains("-minimal-") => "A smaller installation with fewer apps. Add the software you need later.",
        _ when Edition!.File.Contains("-desktop-") => "A graphical desktop with everyday apps included.",
        _ when Edition!.File.Contains("-live-server-") => "Server installer for a system without a graphical desktop.",
        _ when Edition!.File.Contains("-live-") => "Try the desktop from the ISO before installing it.",
        _ when Edition!.File.Contains("-netinst") || Edition.File.Contains("-boot") => "Downloads packages during setup. The VM needs internet access.",
        _ => "Start the VM from the ISO and follow the installer."
    };
}
