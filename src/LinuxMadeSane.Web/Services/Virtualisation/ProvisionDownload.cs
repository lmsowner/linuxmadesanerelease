// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class Provisioner
{
    internal static bool ReleaseAsset(string redirect) =>
        redirect.Length is > 0 and <= 4096 &&
        redirect.All(c => c is >= '!' and <= '~' and not '"' and not '\\' and not '#') &&
        redirect.StartsWith("https://release-assets.githubusercontent.com/github-production-release-asset/115992009/", StringComparison.Ordinal) &&
        Uri.TryCreate(redirect, UriKind.Absolute, out var uri) &&
        uri.AbsolutePath.StartsWith("/github-production-release-asset/115992009/", StringComparison.Ordinal);

    private async Task ImportAsync(ProvisionImage image, Guid operationId, CancellationToken token, Uri? link = null, ProvisionSize? size = null)
    {
        Require(operationId != Guid.Empty, "The import needs a unique operation ID.");
        string vendor = image.UbuntuRelease ? "Ubuntu" : image.DebianSha512 != null ? "Debian" : image.Name;
        string stage = $"{Catalogue}/.import-{operationId:N}";
        string[] keyrings = image.UbuntuRelease ? [Keyring] : [];
        var rows = (await Run("stat", ["--format=%u:%f", "--", ..TrustedFolders, ..keyrings],
            "Check trusted download locations", token)).Split('\n');
        Require(rows.Length == TrustedFolders.Length + keyrings.Length && rows.Select((row, i) => IsTrusted(row, i < TrustedFolders.Length)).All(v => v),
            "The image folders and any keyring must belong to root and be protected against changes.");
        var free = await Run("df", ["--output=avail", "-B1", Catalogue], $"Check space for {vendor}", token);
        int required = link == null ? image.DownloadLimitGiB + 4 : 5;
        Require(long.TryParse(free.Split('\n')[^1].Trim(), out var bytes) && bytes >= ((long)required << 30), $"Free {required} GiB on the disk used for images.");
        await Run("mkdir", ["-m", "0700", "--", stage], $"Reserve {vendor} download folder", token);
        try
        {
            string expected;
            if (link != null)
            {
                expected = image.Sha256;
                await FetchLinkAsync(image, link, stage, Math.Min((long)image.DownloadLimitGiB << 30, bytes - (4L << 30)), token);
            }
            else if (image.UbuntuRelease)
            {
                await DownloadAsync(image.DownloadBase + "SHA256SUMS", "SHA256SUMS", MaxManifest);
                await DownloadAsync(image.DownloadBase + "SHA256SUMS.gpg", "SHA256SUMS.gpg", MaxManifest);
                expected = await SignedDigestAsync(image, stage, token);
                await DownloadAsync(image.DownloadBase + image.FileName, image.FileName, 2L << 30);
                await Run("chmod", ["0644", $"{stage}/SHA256SUMS", $"{stage}/SHA256SUMS.gpg"], "Make image details readable", token);
            }
            else if (image.DebianSha512 != null)
            {
                expected = image.DebianSha512 ?? throw new InvalidOperationException("Missing Debian checksum.");
                var redirect = await DownloadAsync(DebianUrl + image.FileName, image.FileName, 2L << 30);
                if (redirect.Length > 0)
                {
                    Require(DebianMirror(redirect, image.FileName), "Debian offered an unrecognised download location. Nothing was imported.");
                    var next = await DownloadAsync(redirect, image.FileName, 2L << 30);
                    Require(next.Length == 0, "Debian’s mirror redirected the download again. Nothing was imported.");
                }
            }
            else
            {
                expected = image.Sha256;
                var file = image.FileName + (image.ArchiveSha256 == null ? "" : ".xz");
                long limit = (long)image.DownloadLimitGiB << 30;
                var redirect = await DownloadAsync(image.DownloadBase + file, file, limit);
                if (redirect.Length != 0)
                {
                    Require(image.ArchiveSha256 != null && ReleaseAsset(redirect), "Unexpected image download location.");
                    Require((await DownloadAsync(redirect, file, limit, signed: true)).Length == 0, "Unexpected second redirect.");
                }
                if (image.ArchiveSha256 != null)
                {
                    string archive = $"{stage}/{file}";
                    var digest = await Run("sha256sum", [archive], "Check compressed image", token, seconds: 600);
                    Require(digest.Split(' ')[0] == image.ArchiveSha256, "Archive checksum mismatch. Nothing was imported.");
                    await Run("prlimit", ["--fsize=2147483648", "--", "/usr/bin/xz", "--memlimit-decompress=128MiB",
                        "--decompress", "--", archive], $"Unpack {vendor}", token, seconds: 600);
                }
            }
            var actual = await Run(image.DebianSha512 == null ? "sha256sum" : "sha512sum", [$"{stage}/{image.FileName}"],
                $"Check downloaded {vendor} image", token, seconds: 600);
            Require(expected.Equals(actual.Split(' ')[0], StringComparison.OrdinalIgnoreCase),
                $"The downloaded image does not match {vendor}’s checksum. Retry the import.");
            await RecordCacheAsync(image, stage, operationId, size, token);
            await Run("chmod", ["0755", stage], "Make verified image available", token);
            await Run("mv", ["--no-clobber", "--no-target-directory", "--", stage, $"{Catalogue}/{image.Id}"],
                $"Store verified {vendor} image", token);
            await Run("test", ["!", "-e", stage], "Check for an existing image", token);
        }
        catch
        {
            // A successful rename leaves nothing in staging. Never delete the destination on an unknown outcome.
            await Run("rm", ["-f", "--", $"{stage}/{ReceiptFile}", $"{stage}/SHA256SUMS", $"{stage}/SHA256SUMS.gpg", $"{stage}/{image.FileName}", $"{stage}/{image.FileName}.xz"],
                "Remove partial download", CancellationToken.None);
            await Run("rmdir", ["--ignore-fail-on-non-empty", "--", stage], "Release image staging folder", CancellationToken.None);
            throw;
        }

        Task<string> DownloadAsync(string url, string file, long limit, bool signed = false)
        {
            var maximum = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Signed CDN URLs expire and must never appear in command arguments or logs.
            string[] target = signed ? ["--config", "-"] : [url];
            return Run("prlimit", [$"--fsize={maximum}", "--", "/usr/bin/curl", "-q", "--fail", "--silent", "--show-error",
                "--proto", "=https", "--connect-timeout", "15", "--max-time", "1200", "--max-filesize", maximum,
                "--write-out", "%{redirect_url}", "--output", $"{stage}/{file}", ..target],
                $"Download official {vendor} media", token, signed ? $"url = \"{url}\"\n" : null, seconds: 1230);
        }
    }
}
