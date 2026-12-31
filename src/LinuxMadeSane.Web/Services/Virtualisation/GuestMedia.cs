// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal sealed record GuestMedia(string Target, string? File)
{
    public string Name => Path.GetFileName(File) ?? "";

    // LMS creates one read-only optical drive. Never accept a target or host path from a browser.
    internal static GuestMedia? Read(XElement? domain)
    {
        var disks = domain?.Element("devices")?.Elements("disk").ToArray();
        if (disks == null || disks.Where(d => (string?)d.Attribute("device") == "cdrom").ToArray() is not [var cd] ||
            (string?)cd.Attribute("type") != "file" || cd.Element("readonly") == null ||
            (string?)cd.Element("target")?.Attribute("dev") is not { Length: > 0 and <= 16 } target ||
            !target.All(char.IsAsciiLetterLower) ||
            disks.Count(d => (string?)d.Element("target")?.Attribute("dev") == target) != 1) return null;
        var source = cd.Element("source");
        // A live empty QEMU tray can retain a source element with just a block index.
        var path = (string?)source?.Attribute("file");
        if (path == null && source != null && (source.HasElements || source.Attributes().Any(a => a.Name != "index")))
            return null;
        if (path != null && !path.StartsWith('/')) return null;
        return new(target, path);
    }
}
