// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    internal static async Task<object> PrepareLinkAsync(HostInventory host, MediaLink link, CancellationToken token)
    {
        Require(host.Libvirt && host.Kvm && host.Architecture is "x86_64" or "aarch64", "Set up virtualisation first.");
        var url = MediaSource.Validate(link.Url.Trim());
        var sha = link.Sha256.Trim().ToLowerInvariant();
        var file = url.Segments.Last();
        var known = CatalogueFor(host.Architecture).FirstOrDefault(i =>
            (i.DownloadBase ?? DebianUrl) + i.FileName + (i.ArchiveSha256 == null ? "" : ".xz") == url.AbsoluteUri);
        if (known != null && (sha.Length == 0 || sha == (known.ArchiveSha256 ?? known.Sha256)))
            return new MediaRequest(known.Id) { FromLink = !link.FromPicker };
        Require(known == null, "The supplied checksum differs from the catalogue. Check the publisher’s download page.");
        Require(Identifier(file) && Regex.IsMatch(file, @"\.(iso|qcow2|img)\z", RegexOptions.IgnoreCase),
            "Use a direct link ending in .iso, .qcow2 or .img. Compressed archives and download pages are not supported.");
        var iso = file.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
        var kind = link.Kind == "auto" ? (iso ? "iso" : "disk") : link.Kind;
        Require(iso ? kind == "iso" : kind is "cloud" or "disk", "Check the image type.");
        if (sha.Length == 0) sha = await MediaSource.LookupAsync(url, token);
        Require(Regex.IsMatch(sha, @"\A[a-f0-9]{64}\z"), "Paste the 64 characters of the publisher’s SHA-256.");
        return link with { Url = url.AbsoluteUri, Sha256 = sha, Kind = kind };
    }

    internal static ProvisionImage Linked(string arch, MediaLink link)
    {
        var file = MediaSource.Validate(link.Url).Segments.Last();
        Require(Identifier(file) && arch is "x86_64" or "aarch64" && link.Kind is "iso" or "cloud" or "disk" &&
            Regex.IsMatch(link.Sha256, @"\A[a-f0-9]{64}\z"), "Review the image link again.");
        return Linked(arch, file, link.Sha256, link.Kind);
    }

    private static ProvisionImage Linked(string arch, string file, string digest, string kind) =>
        new($"url-{arch}-{kind}-{digest}", Path.GetFileNameWithoutExtension(file),
            file, digest, arch, kind, Format: kind == "iso" ? "raw" : "qcow2")
        { FromLink = true, DownloadLimitGiB = 16, Purpose = kind == "iso" ? "Installer ISO" : "QCOW2 disk" };

    internal static (string, string) ReviewLink(HostInventory host, MediaLink link)
    {
        var image = Linked(host.Architecture, link);
        Require(host.Kvm && host.Libvirt && host.FreeGiB >= 5, "Set up virtualisation and leave room for the image and 4 GiB for the host.");
        Require(!Directory.Exists($"{Catalogue}/{image.Id}"), "This image is already on this host.");
        Require(Imported(Catalogue).Count() < 100, "This host already has 100 imported images.");
        return ("Import image", $"Fetch {image.FileName} from {new Uri(link.Url).IdnHost} on this server. " +
            $"Check that this {image.Purpose} is for {host.Architecture}. No virtual machine will start.\n" +
            $"Confirm this SHA-256 matches the publisher’s checksum before proceeding.\n{link.Sha256}\nMaximum file size 16 GiB.\n\n{RetentionNotice}");
    }

    internal static IEnumerable<ProvisionImage> Imported(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var item in new DirectoryInfo(folder).EnumerateDirectories("url-*").Take(100))
        {
            var parts = item.Name.Split('-');
            if (parts.Length != 4 || parts[0] != "url" || parts[1] is not ("x86_64" or "aarch64") ||
                parts[2] is not ("iso" or "cloud" or "disk") || !Regex.IsMatch(parts[3], @"\A[a-f0-9]{64}\z") ||
                item.LinkTarget != null) continue;
            var files = item.EnumerateFiles().Where(f => f.Name != ReceiptFile).Take(2).ToArray();
            if (files.Length != 1 || files[0].LinkTarget != null || !Identifier(files[0].Name)) continue;
            yield return Linked(parts[1], files[0].Name, parts[3], parts[2]);
        }
    }

    internal Task ImportLinkAsync(HostInventory host, MediaLink link, Guid id, CancellationToken token, ProvisionSize? size = null)
    {
        ReviewLink(host, link);
        return ImportAsync(Linked(host.Architecture, link), id, token, new Uri(link.Url), size);
    }

    internal static bool ValidHeader(ReadOnlySpan<byte> header, string kind)
    {
        if (kind == "iso") return header.Length >= 32774 && header.Slice(32769, 5).SequenceEqual("CD001"u8);
        // Accept standalone QCOW2 only. Reject backing files, encryption, snapshots and external data.
        return header.Length >= 104 && BinaryPrimitives.ReadUInt32BigEndian(header) == 0x514649fb &&
            BinaryPrimitives.ReadUInt32BigEndian(header[4..]) is 2 or 3 &&
            !header[8..20].ContainsAnyExcept((byte)0) && !header[32..40].ContainsAnyExcept((byte)0) &&
            (header[7] == 2 || BinaryPrimitives.ReadUInt64BigEndian(header[72..]) == 0);
    }

    private async Task FetchLinkAsync(ProvisionImage image, Uri url, string stage, long limit, CancellationToken token)
    {
        string target = $"{stage}/{image.FileName}";
        // The privileged parent owns the directory. Only this new file is writable by CE during transfer.
        await Run("install", ["-o", Environment.UserName, "-m", "0600", "--", "/dev/null", target], "Prepare image file", token);
        await Run("chmod", ["0711", stage], "Allow image transfer", token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            await using var output = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536, true);
            await MediaSource.FetchAsync(url, output, limit, Report, timeout.Token);
            output.Position = 0;
            var header = new byte[32774];
            await output.ReadExactlyAsync(header, timeout.Token);
            Require(ValidHeader(header, image.Kind), "Use an installer ISO or a standalone, unencrypted QCOW2 disk.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The server couldn’t fetch the file. Check the public link and available disk space.");
        }
        await Run("chown", ["root:root", "--", target], "Protect image ownership", token);
        await Run("chmod", ["0644", target], "Make installation media readable", token);
    }
}
