// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    private static readonly string[] TrustedFolders = ["/var", "/var/lib", "/var/lib/libvirt", Storage, Catalogue];
    internal const string UbuntuRoot = "https://cloud-images.ubuntu.com/releases/";
    // Canonical's Ubuntu Public Images verification guide identifies the UEC signing key.
    internal const string UbuntuSigner = "D2EB44626FDDC30B513D5BB71A5D6C4C7DB87C81";
    private const string Keyring = "/usr/share/keyrings/ubuntu-cloudimage-keyring.gpg";
    private const int MaxManifest = 32768;

    internal static ProvisionImage Ubuntu(string architecture, string series = "noble")
    {
        string suffix = architecture switch
        {
            "x86_64" => "amd64",
            "aarch64" => "arm64",
            _ => throw new InvalidOperationException("Ubuntu import needs an x86-64 or ARM64 host.")
        };
        var version = series switch
        {
            "resolute" => "26.04", "stonking" => "26.10", "noble" => "24.04", "jammy" => "22.04",
            _ => throw new InvalidOperationException("Select an approved Ubuntu release.")
        };
        var interim = series == "stonking";
        return new ProvisionImage($"ubuntu-{series}-{suffix}", $"Ubuntu Server {version}" + (interim ? "" : " LTS"),
            $"ubuntu-{version}-server-cloudimg-{suffix}.img", "", architecture)
        {
            UbuntuRelease = true, DownloadBase = $"{UbuntuRoot}{series}/release/", Category = "Server",
            Purpose = interim ? "Short-term release" : "Long-term support"
        };
    }

    internal static string Checksum(string list, string file)
    {
        string? match = null;
        foreach (var line in list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length != 66 + file.Length || line[64] != ' ' || line[65] is not ('*' or ' ') ||
                !line.AsSpan(66).SequenceEqual(file)) continue;
            Require(match == null && Regex.IsMatch(line[..64], "^[0-9a-fA-F]{64}$"), "Invalid Ubuntu checksum list.");
            match = line[..64];
        }
        return match ?? throw new InvalidOperationException("The signed list does not include this Ubuntu image.");
    }

    // Listing images never launches privileged commands. The manifest is verified again before use.
    private static async Task<ProvisionImage?> CachedUbuntuAsync(ProvisionImage image, CancellationToken token)
    {
        var manifest = $"{Catalogue}/{image.Id}/SHA256SUMS";
        if (!File.Exists(manifest) || !File.Exists(manifest + ".gpg") || !File.Exists(image.Source)) return null;
        try
        {
            await using var stream = File.OpenRead(manifest);
            if (stream.Length is <= 0 or > MaxManifest) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, token);
            return image with { Sha256 = Checksum(Encoding.UTF8.GetString(bytes), image.FileName) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string> SignedDigestAsync(ProvisionImage image, string folder, CancellationToken token)
    {
        var status = await Run("gpgv", ["--keyring", Keyring, "--status-fd", "1",
            $"{folder}/SHA256SUMS.gpg", $"{folder}/SHA256SUMS"], "Check Ubuntu signature", token);
        Require(status.Split('\n').Any(line => line.StartsWith($"[GNUPG:] VALIDSIG {UbuntuSigner} ", StringComparison.Ordinal)),
            "Ubuntu’s signing key could not be confirmed. Check the Ubuntu keyring.");
        return Checksum(await Run("cat", ["--", $"{folder}/SHA256SUMS"], "Read signed checksums", token), image.FileName);
    }

    private async Task<string> ReviewUbuntuAsync(ProvisionImage image, HostInventory host, CancellationToken token)
    {
        Require(host.Distribution == "ubuntu", "Automatic import requires Ubuntu’s trusted cloud image keyring. Use a local catalogue image on other hosts.");
        Require(host.FreeGiB >= 6, "Free at least 6 GiB before importing Ubuntu.");
        Require(await CachedUbuntuAsync(image, token) == null, "This Ubuntu image is already in Images & ISOs.");
        return $"Download {image.Name} for {image.Architecture} from cloud-images.ubuntu.com. LMS checks Canonical’s signature and the image checksum before storing a local copy for reuse. Allow up to 2 GiB. No machine will start.";
    }
}
