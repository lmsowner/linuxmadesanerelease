// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    // This Debian cloud build publishes SHA512SUMS without a detached signature.
    // Pin Debian's values per dated build. Never trust a checksum fetched with the image.
    internal const string DebianBuild = "20261217-2695";
    internal const string DebianUrl = $"https://cloud.debian.org/images/cloud/trixie/{DebianBuild}/";

    internal static ProvisionImage Debian(string architecture)
    {
        var (suffix, digest) = architecture switch
        {
            "x86_64" => ("amd64", "9f1a8c1fbca490070086a4c815400a9e6da6815aabe14cc855f295177feb51b4d24eb88beeafcd8979231f7b0571b03cea264aa4a1c4eb8e18fcbcf8fb953c96"),
            "aarch64" => ("arm64", "659b0c994ed75fc74aeeb1b199b25c584caac2128726546343165e9b5bf5598f838cd6ed72c0a8114498722b796bb5cb3b39fce2a7c435f7f431b3ba03b10a9d"),
            _ => throw new InvalidOperationException("Debian import needs an x86-64 or ARM64 host.")
        };
        return new ProvisionImage($"debian-trixie-{suffix}-{DebianBuild}", "Debian 13",
            $"debian-13-generic-{suffix}-{DebianBuild}.qcow2", "", architecture) { DebianSha512 = digest, Category = "Server", Purpose = "General-purpose server" };
    }

    internal static bool DebianMirror(string redirect, string file)
    {
        // cloud.debian.org redirects large downloads to the Debian mirror in Sweden.
        // Require its exact path and a single DNS label. No credentials, ports, query or fragments.
        var path = new Uri(DebianUrl).AbsolutePath + file;
        return redirect.Length <= 512 && Regex.IsMatch(redirect,
            @"\Ahttps://[a-z0-9-]{1,63}\.ftp\.acc\.umu\.se" + Regex.Escape(path) + @"\z");
    }

    internal static string ReviewDebian(HostInventory host)
    {
        var image = Debian(host.Architecture);
        Require(host.Distribution is "ubuntu" or "debian" && host.Libvirt && host.Kvm,
            "Set up virtualisation on Ubuntu or Debian before downloading Debian.");
        Require(host.FreeGiB >= 6, "Free at least 6 GiB before importing Debian.");
        Require(!File.Exists(image.Source), "This Debian image is already in Images & ISOs.");
        return $"Download {image.Name} for {image.Architecture} from cloud.debian.org or its approved mirror. " +
            $"LMS checks the file against Debian’s published checksum for build {DebianBuild} before saving it. " +
            "This release has no separate signature. Allow up to 2 GiB. No machine will start.";
    }

    internal Task ImportDebianAsync(HostInventory host, Guid operationId, CancellationToken token)
    {
        ReviewDebian(host);
        return ImportAsync(Debian(host.Architecture), operationId, token);
    }
}
