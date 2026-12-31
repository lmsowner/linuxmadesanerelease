// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal static class DesktopSearch
{
    internal static string? Label(string? value) => value?.ToLowerInvariant() switch
    {
        "xfce" or "xfce4" => "Xfce", "gnome" => "GNOME", "kde" or "kde plasma" or "plasma" => "KDE",
        "mate" => "MATE", "cinnamon" => "Cinnamon", "lxqt" => "LXQt", "lxde" => "LXDE",
        "cosmic" => "COSMIC", "budgie" => "Budgie", "hyprland" => "Hyprland", "sway" => "Sway",
        "i3" => "i3", "openbox" => "Openbox", "enlightenment" => "Enlightenment", _ => null
    };

    internal static DistroSearch? Match(string query)
    {
        var words = Regex.Replace(query, @"\b(desktops?|environments?|using|uses?|running|with|that|which|have|include|support|offer|based|on)\b", " ");
        var name = Regex.Replace(words, @"\s+", " ").Trim();
        if (Label(Regex.Replace(name, @"\blinux\b", "").Trim()) is { } desktop)
            return new("environment", Edition: desktop);
        if (LinuxProject.All.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return null;
        foreach (var p in LinuxProject.All)
            if (name.StartsWith(p.Name + " ", StringComparison.OrdinalIgnoreCase) &&
                Label(name[(p.Name.Length + 1)..]) is { } edition)
                return new("environment", p.Slug, edition);
        return null;
    }

    // Guide membership says the desktop is an option. Only match specific
    // installation media when the edition is known here or named in the file.
    internal static bool Fits(string name, string? desktop)
    {
        if (desktop == null) return true;
        if (name.Split([' ', '-', '.', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => Label(part) == desktop)) return true;
        return OsEditions.Project(name) switch
        {
            "xubuntu" => desktop == "Xfce", "kubuntu" => desktop == "KDE", "lubuntu" => desktop == "LXQt",
            "ubuntu" => desktop == "GNOME" && name.Contains("desktop", StringComparison.OrdinalIgnoreCase),
            "fedora" => desktop == "GNOME" && name.Contains("Workstation", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    internal static OsChoice[] Find(HostInventory host, LinuxGuide.Entry[] entries, string desktop, string? slug)
    {
        var choices = OsDiscovery.Choices(host).Where(c => c.Image != null && Fits(c.Name, desktop))
            .ToLookup(c => LinuxProject.Match(c.Name)?.Slug);
        var matches = new List<(int Order, OsChoice Item)>();
        var projects = LinuxProject.All.DistinctBy(p => p.Slug).ToDictionary(p => p.Slug);
        foreach (var key in entries.Select(e => e.Slug).Concat(projects.Keys).Distinct())
        {
            if ((slug != null && key != slug) || !projects.TryGetValue(key, out var project)) continue;
            var entry = entries.FirstOrDefault(e => e.Slug == key);
            var local = choices[key].FirstOrDefault();
            bool published = OsEditions.Indexes(project.Name, host.Architecture).Any() &&
                (Fits(project.Name, desktop) || key == "debian" && host.Architecture == "x86_64" &&
                    desktop is "Xfce" or "GNOME" or "KDE" or "MATE" or "Cinnamon" or "LXQt" or "LXDE");
            if (local == null && !published && entry?.Desktops.Contains(desktop) != true) continue;
            var highlights = new List<string> { desktop + " available" };
            if (entry?.Light == true) highlights.Add("Lightweight");
            if (entry?.Release is { } release) highlights.Add(release switch
            {
                "LTS" => "Long-term support", "Rolling" => "Rolling updates", _ => "Regular releases"
            });
            var other = entry?.Desktops.Where(label => label != desktop).Take(3).ToArray() ?? [];
            var choice = local ?? new OsChoice("desktop-" + key, project.Name, "Desktop", "https://" + project.Hosts[0] + "/",
                published ? $"Choose a {desktop} installer." : string.Join(" · ", highlights),
                published ? "Check available versions from the publisher." :
                    other.Length > 0 ? "Other desktops include " + string.Join(", ", other) + "." : "Check the publisher’s site for a compatible image.");
            matches.Add((local != null ? 0 : published ? 1 : 2, choice with
            {
                Desktop = desktop, Source = new Uri(choice.Website), Level = entry?.Level,
                GuideUrl = entry == null ? null : LinuxGuide.Directory + "/" + key,
                Suggested = VmSizing.Estimate(2, 4096, 48, choice.Image)
            }));
        }
        // Keep the first installable rows stable as directory-only matches arrive.
        return matches.OrderBy(x => x.Order).ThenBy(x => x.Order < 2 ? x.Item.Id : "", StringComparer.Ordinal).Select(x => x.Item).ToArray();
    }
}
