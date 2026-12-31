// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// The search result is a suggestion. Only local image IDs and fixed publisher
// indexes can supply install options. A project match never selects an edition.
internal static class OsEditions
{
    internal static string Project(string name)
    {
        var text = name.Trim().ToLowerInvariant();
        foreach (var project in new[] { "ubuntu mate", "kubuntu", "xubuntu", "lubuntu", "ubuntu", "linux mint", "mint",
            "debian", "rocky linux", "rocky", "almalinux", "fedora", "alpine", "arch linux", "opensuse leap",
            "kali", "home assistant os", "haos" })
        {
            if (text != project && !text.StartsWith(project + " ", StringComparison.Ordinal) &&
                !text.StartsWith(project + "-", StringComparison.Ordinal)) continue;
            return project switch
            {
                "mint" => "linux mint",
                "rocky" => "rocky linux",
                "haos" => "home assistant os",
                "ubuntu" when text.Contains("kubuntu") || text.Contains("kde plasma") => "kubuntu",
                _ => project
            };
        }
        return "";
    }

    internal static ProvisionImage[] LocalChoices(HostInventory host, string name, IReadOnlyList<ProvisionImage> images)
    {
        var project = Project(name);
        return OsDiscovery.Choices(host).Select(c => c.Image).OfType<ProvisionImage>()
            .Concat(images.Where(i => i.Architecture == host.Architecture))
            .Where(i => name.Equals(i.Name, StringComparison.OrdinalIgnoreCase) ||
                project.Length != 0 && Project(i.Name) == project)
            .DistinctBy(i => i.Id)
            .OrderByDescending(i => name.Equals(i.Name, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => images.Any(ready => ready.Id == i.Id))
            .ToArray();
    }

    internal sealed record Index(Uri Manifest, string Pattern);
    internal sealed record Edition(string File, MediaLink Link)
    {
        public string DisplayName
        {
            get
            {
                var parts = Path.GetFileNameWithoutExtension(File).Split('-');
                string system = parts[0] switch
                {
                    "Rocky" => "Rocky Linux",
                    "ubuntu" when parts[1] == "mate" => "Ubuntu MATE",
                    var word => char.ToUpperInvariant(word[0]) + word[1..]
                };
                var version = parts.First(s => char.IsAsciiDigit(s[0]));
                string edition = parts[^1] == "amd64" ? parts[^2] : parts[^1];
                return $"{system} {version} · " + (edition switch
                {
                    "boot" or "netinst" => "Network installer",
                    "desktop" => "Desktop",
                    "server" => "Server",
                    "minimal" => "Minimal",
                    "standard" => "Standard",
                    "cinnamon" => "Cinnamon",
                    "xfce" => "Xfce",
                    _ => edition.ToUpperInvariant()
                });
            }
        }
    }

    internal static IEnumerable<Index> Indexes(string name, string architecture)
    {
        if (architecture is not ("x86_64" or "aarch64")) yield break;
        bool amd = architecture == "x86_64";
        string arch = amd ? "amd64" : "arm64";
        string project = Project(name);
        if (project == "debian")
        {
            yield return new(new($"https://cdimage.debian.org/debian-cd/current/{arch}/iso-cd/SHA256SUMS"),
                $@"debian-[0-9]+(?:\.[0-9]+){{1,2}}-{arch}-netinst\.iso");
            if (amd) yield return new(new("https://cdimage.debian.org/debian-cd/current-live/amd64/iso-hybrid/SHA256SUMS"),
                @"debian-live-[0-9]+(?:\.[0-9]+){1,2}-amd64-(?:cinnamon|gnome|kde|lxde|lxqt|mate|standard|xfce)\.iso");
        }
        else if (project is "rocky linux" or "almalinux")
        {
            var (site, prefix) = project == "almalinux"
                ? ("repo.almalinux.org/almalinux", "AlmaLinux") : ("download.rockylinux.org/pub/rocky", "Rocky");
            foreach (int major in new[] { 10, 9 })
                yield return new(new($"https://{site}/{major}/isos/{architecture}/CHECKSUM"),
                    $@"{prefix}-{major}\.[0-9]+-{architecture}-(?:boot|minimal)\.iso");
        }
        else if (amd && project is "ubuntu" or "kubuntu" or "xubuntu" or "lubuntu" or "ubuntu mate")
        {
            string flavour = project.Replace(' ', '-');
            foreach (string release in new[] { "26.10", "26.04", "24.04" })
            {
                var root = flavour == "ubuntu" ? $"https://releases.ubuntu.com/{release}/"
                    : $"https://cdimage.ubuntu.com/{flavour}/releases/{release}/release/";
                yield return new(new(root + "SHA256SUMS"),
                    $@"{flavour}-{Regex.Escape(release)}(?:\.[0-9]+)?-(?:desktop|minimal|live-server)-amd64\.iso");
            }
        }
    }

    private static readonly Regex Entry = new(
        @"\A(?:(?<sha>[0-9a-fA-F]{64}) [ *](?<file>[a-zA-Z0-9._-]{1,100})|SHA256 \((?<file>[a-zA-Z0-9._-]{1,100})\) = (?<sha>[0-9a-fA-F]{64}))\z",
        RegexOptions.NonBacktracking);

    internal static IEnumerable<Edition> Parse(Index index, string content)
    {
        var filter = new Regex(@"\A" + index.Pattern + @"\z", RegexOptions.NonBacktracking);
        var files = new Dictionary<string, string?>();
        using var lines = new StringReader(content);
        while (lines.ReadLine() is { } line)
        {
            var match = Entry.Match(line);
            if (!match.Success) continue;
            var file = match.Groups["file"].Value;
            if (!filter.IsMatch(file)) continue;
            if (!files.TryAdd(file, match.Groups["sha"].Value.ToLowerInvariant())) files[file] = null;
        }
        foreach (var (file, digest) in files.OrderByDescending(k => k.Key, StringComparer.Ordinal))
            if (digest != null)
                yield return new(file, new MediaLink(new Uri(index.Manifest, file).AbsoluteUri, digest, "iso") { FromPicker = true });
    }

    internal sealed record Page(Edition[] Editions, bool Incomplete, bool Cached = false);

    internal static async Task<Page> ReadAsync(Index index, CancellationToken token, HttpClient? client = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var output = new MemoryStream();
            await MediaSource.FetchAsync(index.Manifest, output, 256 * 1024, null, timeout.Token, client, followRedirects: false);
            token.ThrowIfCancellationRequested();
            var entries = Parse(index, Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length)).Take(12).ToArray();
            return new(entries, entries.Length == 0);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException)
        {
            return new([], true);
        }
    }
}
