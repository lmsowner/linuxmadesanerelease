// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// Ordinary lookups never create an AI turn. Publisher links and installation
// options come from LMS, even when the directory supplies the ordering.
internal sealed record DistroSearch(string Topic, string? Project = null, string? Edition = null)
{
    internal static DistroSearch? Match(string text)
    {
        text = text.Trim();
        if (OsPrompt.Presets.FirstOrDefault(p => p.Text == text).Id is { } id) return new(id);
        if (text.Length is 0 or > 600) return null;
        var lower = text.ToLowerInvariant();
        if (lower is "top 10" or "top ten") return new("overview");
        var query = Regex.Replace(lower,
            @"\b(find|show|give|get|me|a|an|the|best|latest|current|popular|top(?: (?:10|ten))?|list|of|for|please|distros?|distos?|distributions?)\b|[?.,!]+$", " ");
        query = Regex.Replace(query, @"\s+", " ").Trim();
        if (query.Length == 0) return lower.Contains("distro") || lower.Contains("distribution") ? new("overview") : null;
        if (query == "linux") return new("overview");
        if (DesktopSearch.Match(query) is { } desktop) return desktop;
        if (query is "suse" or "opensuse") return new("project", "opensuse-leap");
        if (query == "red hat") return new("project", "rhel");
        if (query.EndsWith(" desktops", StringComparison.Ordinal) && LinuxProject.Match(query[..^9]) != null)
            query = query[..^9];
        if (LinuxProject.Match(query) is { } project)
        {
            var edition = query[project.Name.Length..].Trim(' ', '-');
            return new("project", project.Slug, edition == "linux" ? "" : edition);
        }
        var topic = Regex.Replace(query, @"\blinux\b *", "").Trim();
        // Only take the local shortcut if we understand the entire request.
        // Keep comparisons, RAM constraints and other workloads for research.
        var normal = Regex.Replace(topic, @"\bcommand[\s‐‑–-]+line\b", "cli");
        var words = Regex.Replace(normal, @"\b(no|without) (gui|desktop)\b", "headless")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.All(w => w is "cli" or "headless" or "terminal" or "server" or "servers"
            or "small" or "tiny" or "minimal" or "light" or "lightweight" or "compact" or "only"
            or "with" or "using" or "to" or "run" or "running"))
        {
            if (words.Any(w => w is "cli" or "headless" or "terminal"))
                return new(words.Any(w => w is "small" or "tiny" or "minimal" or "light" or "lightweight" or "compact")
                    ? "small-server" : "headless");
        }
        return topic switch
        {
            "beginner" or "beginners" or "beginner friendly" or "easy" => new("beginner"),
            "intermediate" or "advanced" or "gaming" or "desktop" or "server" or "security" => new(topic),
            "low memory server" or "minimal server" or "lightweight server" => new("small-server"),
            "lightweight desktop" or "lightweight desktops" => new("small-desktop"),
            "minimal" or "small" or "compact" or "low memory" or "lightweight" => new("minimal"),
            "desktops" or "desktop environment" => new("desktop"),
            "enterprise" or "enterprise server" or "servers" => new("server"),
            "games" or "game" or "steam" => new("gaming"),
            "home automation" or "home assistant" => new("automation"),
            "home lab" or "homelab" or "docker" or "containers" => new("lab"),
            _ => null
        };
    }

    internal async Task<OsSearch> RunAsync(HostInventory host, LinuxGuide? guide, CancellationToken token)
    {
        LinuxGuide.Entry[] entries = [];
        if (guide != null)
        {
            // The single shared fetch can finish warming the cache independently.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            // Level searches need the guide. For other searches, local choices
            // are usable immediately if the site is slow.
            if (Topic is not ("beginner" or "intermediate" or "advanced" or "environment"))
                wait.CancelAfter(TimeSpan.FromMilliseconds(550));
            try { entries = await guide.ReadAsync(wait.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
        return new(Rank(host, entries), DateTimeOffset.UtcNow) { DirectoryAvailable = entries.Length > 0 };
    }

    internal OsChoice[] Rank(HostInventory host, LinuxGuide.Entry[] entries)
    {
        if (host.Architecture is not ("x86_64" or "aarch64")) return [];
        if (Topic == "environment" && Edition != null) return DesktopSearch.Find(host, entries, Edition, Project);
        var choices = OsDiscovery.Choices(host).ToLookup(c => Slug(c.Name));
        var ranked = new List<(OsChoice Choice, string Slug, int Priority, int Rank)>();
        var directory = entries.Select((e, i) => (e, i)).ToDictionary(pair => pair.e.Slug);

        foreach (var project in LinuxProject.All.DistinctBy(p => p.Slug))
        {
            var (entry, position) = directory.GetValueOrDefault(project.Slug);
            if (Project != null && Project != project.Slug) continue;
            var versions = choices[project.Slug].ToList();
            var indexed = OsEditions.Indexes(project.Name, host.Architecture).Any();
            if (versions.Count == 0)
            {
                if (Project == null && !indexed && (entry == null || Topic == "overview")) continue;
                var use = project.Slug is "rocky-linux" or "almalinux" ? "Server" : indexed ? "Desktop" : entry?.Uses.FirstOrDefault() switch
                {
                    "server" => "Server", "gaming" => "Gaming", "security" => "Specialist",
                    "desktop" => "Desktop", "development" => "Development", _ => "Linux"
                };
                var purpose = project.Slug == "kubuntu" ? "Ubuntu with the KDE Plasma desktop" :
                    entry?.Light == true ? "Designed for modest hardware" : use + " distribution";
                versions.Add(new("project-" + project.Slug, project.Slug == "rocky-linux" ? "Rocky Linux" : project.Name, use, "https://" + project.Hosts[0] + "/",
                    purpose, indexed ? "Choose a version from the publisher." : "Check VM support and get the image from the publisher."));
            }
            foreach (var c in versions)
            {
                if (!Matches(c, entry, indexed)) continue;
                var item = c with
                {
                    Level = entry?.Level, GuideUrl = entry == null ? null : LinuxGuide.Directory + "/" + project.Slug,
                    Source = new Uri(c.Website), Suggested = Suggested(c)
                };
                int priority = (Topic == "gaming" && c.Group == "Gaming") || (entries.Length == 0 && c.Image != null) ? 0 :
                    c.Image != null || indexed ? 1 : 2;
                ranked.Add((item, project.Slug, priority, entry == null ? int.MaxValue : position));
            }
        }
        var ordered = ranked.OrderBy(r => r.Priority).ThenBy(r => r.Rank);
        return (Project == null ? ordered.DistinctBy(r => r.Slug) : ordered).Take(10).Select(r => r.Choice).ToArray();
    }

    internal static OsChoice[] AddLevels(OsChoice[] choices, LinuxGuide.Entry[] entries) =>
        choices.Select(c =>
        {
            var slug = Slug(c.Name);
            var rating = entries.FirstOrDefault(e => e.Slug == slug);
            return rating == null ? c : c with { Level = rating.Level, GuideUrl = LinuxGuide.Directory + "/" + slug };
        }).ToArray();

    private static string? Slug(string name) => LinuxProject.Match(name.Split(" · ")[0])?.Slug;

    private bool Matches(OsChoice c, LinuxGuide.Entry? entry, bool indexed) => Topic switch
    {
        "overview" => c.Image != null || indexed,
        "project" => string.IsNullOrEmpty(Edition) || Edition.Split(' ').All(word =>
            c.Name.Contains(word, StringComparison.OrdinalIgnoreCase)),
        "headless" => c.Group is "Lightweight" or "Server" or "Enterprise",
        "small-server" => c.Group is "Lightweight" or "Server" && c.Image?.MinimumMiB <= 1024,
        "small-desktop" => c.Group == "Desktop" && (entry?.Light == true || c.Name.Contains("Xfce")),
        "minimal" => c.Group == "Lightweight" || entry?.Light == true,
        "beginner" or "intermediate" or "advanced" => string.Equals(entry?.Level, Topic, StringComparison.OrdinalIgnoreCase),
        "desktop" => c.Group == "Desktop",
        "server" => c.Group is "Server" or "Enterprise",
        "lab" => c.Group == "Server" || c.Image?.HomeAssistant == true || c.Group == "Lightweight",
        "automation" => c.Image?.HomeAssistant == true,
        "security" => c.Group == "Specialist" || entry?.Uses.Contains("security") == true,
        "gaming" => c.Group == "Gaming" || c.Group != "Server" && entry?.Uses.Contains("gaming") == true,
        _ => false
    };

    private static ProvisionSize? Suggested(OsChoice c) => c.Group switch
    {
        "Lightweight" => VmSizing.Estimate(1, 1024, 16, c.Image),
        "Desktop" or "Specialist" => VmSizing.Estimate(2, 4096, 48, c.Image),
        "Server" or "Enterprise" or "Appliance" => VmSizing.Estimate(2, 2048, 32, c.Image),
        _ => null
    };
}
