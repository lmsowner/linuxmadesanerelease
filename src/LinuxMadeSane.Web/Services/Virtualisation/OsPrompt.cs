// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

// Persist one editable request and a stable preset ID. Preset wording can evolve
// without overwriting a user's edit or sending a search on their behalf.
internal sealed record OsPrompt(string Selected = "overview", string? Custom = null)
{
    internal static readonly (string Id, string Label, string Text)[] Presets =
    [
        ("overview", "Top 10 Linux distros", OsDiscovery.DefaultQuestion),
        ("beginner", "Beginner", "Beginner-friendly Linux distros"),
        ("intermediate", "Intermediate", "Intermediate Linux distros"),
        ("advanced", "Advanced", "Advanced Linux distros"),
        ("minimal", "Minimal & low memory", "Lightweight Linux distros"),
        ("desktop", "Desktop Linux", "Linux desktops"),
        ("server", "Enterprise servers", "Enterprise Linux servers"),
        ("lab", "Home lab & containers", "Home lab and container hosts"),
        ("automation", "Home automation", "Home automation"),
        ("gaming", "Gaming", "Gaming distros"),
        ("security", "Security lab", "Security lab distros")
    ];

    internal string Text => Selected == "custom" ? Custom ?? "" : Presets.First(p => p.Id == Selected).Text;

    internal OsPrompt Choose(string id) => this with
    {
        Selected = id == "custom" || Presets.Any(p => p.Id == id) ? id : "overview"
    };

    internal OsPrompt Edit(string? value)
    {
        if (value is { Length: > 600 }) return this;
        foreach (var preset in Presets)
            if (value == preset.Text) return Choose(preset.Id);
        return new("custom", string.IsNullOrWhiteSpace(value) ? null : value);
    }
}
