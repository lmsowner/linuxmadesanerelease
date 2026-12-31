// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record RemoveMediaRequest(string ImageId, Guid DownloadId);

public sealed partial class Provisioner
{
    internal const string ReceiptFile = ".lms-cache-v1";
    internal const int RetentionDays = 30;
    internal const string RetentionNotice = "LMS removes unused downloads after 30 days. You can remove them sooner in Images & ISOs.";
    internal sealed record Receipt(Guid DownloadId, string ImageId, string File, bool Signed, DateTimeOffset Saved, string Identity)
    {
        public ProvisionSize? Size { get; init; }
        public DateTimeOffset Expires => Saved.AddDays(RetentionDays);
    }

    // Only new downloads with an explicit, reviewed expiry get a receipt. No URL or credentials.
    private async Task RecordCacheAsync(ProvisionImage image, string stage, Guid id, ProvisionSize? size, CancellationToken token)
    {
        var identity = await IdentityAsync($"{stage}/{image.FileName}", token);
        var receipt = new Receipt(id, image.Id, image.FileName, image.UbuntuRelease, DateTimeOffset.UtcNow, identity) { Size = size };
        var path = $"{stage}/{ReceiptFile}";
        await Run("tee", [path], "Record download expiry", token, JsonSerializer.Serialize(receipt));
        await Run("chmod", ["0644", path], "Make expiry readable", token);
    }

    private Task<string> IdentityAsync(string path, CancellationToken token) =>
        Run("stat", ["--format=%d:%i:%s:%y:%h", "--", path], "Check the original download", token);

    internal static Receipt? ReadReceipt(string directory)
    {
        try
        {
            var folder = new DirectoryInfo(directory);
            if (!Identifier(folder.Name) || folder.LinkTarget != null) return null;
            var file = new FileInfo(Path.Combine(directory, ReceiptFile));
            if (!file.Exists || file.LinkTarget != null || file.Length is 0 or > 1024) return null;
            using var stream = file.OpenRead();
            var r = JsonSerializer.Deserialize<Receipt>(stream);
            return r != null && r.ImageId == folder.Name && Identifier(r.File) && r.DownloadId != Guid.Empty &&
                r.File is not ("SHA256SUMS" or "SHA256SUMS.gpg") && !string.IsNullOrEmpty(r.Identity) &&
                r.Saved > DateTimeOffset.UnixEpoch && r.Saved.Year <= 9998 ? r : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static IEnumerable<Receipt> Due(string root, DateTimeOffset now)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(root).Take(512))
            if (ReadReceipt(dir) is { } receipt && receipt.Expires <= now) yield return receipt;
    }

    internal async Task<string> CheckCacheAsync(RemoveMediaRequest request, CancellationToken token, bool remove = false,
        DateTimeOffset? expiryCheck = null)
    {
        Require(Identifier(request.ImageId), "Choose a downloaded image.");
        string directory = $"{Catalogue}/{request.ImageId}";
        var receipt = ReadReceipt(directory) ?? throw new InvalidOperationException("Refresh the list of downloads.");
        Require(receipt.DownloadId == request.DownloadId && (expiryCheck == null || receipt.Expires <= expiryCheck),
            "The download changed. Refresh the list.");
        string source = $"{directory}/{receipt.File}";
        string[] files = receipt.Signed
            ? [source, $"{directory}/SHA256SUMS", $"{directory}/SHA256SUMS.gpg", $"{directory}/{ReceiptFile}"]
            : [source, $"{directory}/{ReceiptFile}"];
        Require(Directory.EnumerateFileSystemEntries(directory).Take(files.Length + 1).ToHashSet().SetEquals(files),
            "Other files are present. The download was kept.");
        var info = (await Run("stat", ["--format=%u:%f", "--", ..TrustedFolders, directory, ..files],
            "Check download ownership", token)).Split('\n');
        Require(info.Length == TrustedFolders.Length + 1 + files.Length &&
            info.Select((line, i) => IsTrusted(line, i <= TrustedFolders.Length)).All(ok => ok),
            "A file or folder changed. The download was kept.");
        await EnsureUnusedAsync(source, token);
        Require(await IdentityAsync(source, token) == receipt.Identity && ReadReceipt(directory) == receipt,
            "The original download changed. Refresh the list.");
        if (remove)
        {
            // Exact paths only. Never remove a guest folder or recursively delete a directory.
            await Run("rm", ["--", ..files], "Remove unused installation files", token);
            await Run("rmdir", ["--", directory], "Release empty download folder", token);
        }
        return $"Remove the downloaded copy of {receipt.File} from this host? This frees the space now. You’ll need the original link or publisher to download it again. VM disks stay in place.";
    }

    internal async Task EnsureUnusedAsync(string source, CancellationToken token)
    {
        const string uncertain = "LMS couldn’t rule out a VM using this file. The download was kept.";
        Task<string> Virsh(params string[] args) => Run("virsh", ["--readonly", "--connect", "qemu:///system", ..args],
            "Check VM attachments", token);
        var all = await Virsh("list", "--all", "--uuid");
        var ids = all.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Require(ids.Length <= 128 && ids.All(s => Guid.TryParseExact(s, "D", out var id) && id != Guid.Empty), uncertain);
        if (ids.Length == 0) return;
        var simple = await Virsh("list", "--all", "--uuid", "--persistent", "--without-snapshot",
            "--without-checkpoint", "--without-managed-save");
        Require(simple == all, uncertain);
        var paths = new HashSet<string>();
        foreach (var id in ids)
        {
            foreach (var xml in new[] { await Virsh("dumpxml", id), await Virsh("dumpxml", id, "--inactive") })
            {
                var domain = InventoryReader.Xml(xml);
                if (domain?.Name != "domain" || domain.Element("uuid")?.Value != id ||
                    domain.Element("devices") is not { } devices) throw new InvalidOperationException(uncertain);
                Require(!xml.Contains(source, StringComparison.Ordinal), "A VM still uses this image. Eject the installer or detach it first.");
                foreach (var disk in devices.Elements("disk"))
                {
                    if (disk.Element("source") == null && (string?)disk.Attribute("device") == "cdrom") continue;
                    if ((string?)disk.Attribute("type") != "file" || disk.Element("source")?.Attribute("file")?.Value is not string path ||
                        !Path.IsPathFullyQualified(path) || path.Length > 1024 || disk.Descendants("backingStore").Any(b => b.HasElements || b.HasAttributes) ||
                        disk.Descendants("dataStore").Any()) throw new InvalidOperationException(uncertain);
                    paths.Add(path);
                }
            }
        }
        // Compare file identity as well as paths to catch symlinks, bind mounts and hard links.
        foreach (var group in paths.Chunk(32))
        {
            var stats = (await Run("stat", ["-L", "--format=%d:%i", "--", source, ..group],
                "Check guest disk references", token)).Split('\n');
            Require(stats.Length == group.Length + 1 && !stats.Skip(1).Contains(stats[0]), uncertain);
        }
        Require(await Virsh("list", "--all", "--uuid") == all, uncertain);
    }
}

// No inventory or privileged commands on hosts without expired media.
internal sealed class MediaExpiry(IServiceScopeFactory scopes, VirtualJournal journal, ILogger<MediaExpiry> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) return;
        await Task.Delay(TimeSpan.FromMinutes(2), token);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var receipt in Provisioner.Due(Provisioner.Catalogue, now))
                {
                    token.ThrowIfCancellationRequested();
                    using var lease = journal.TryClaimCleanup();
                    if (lease == null) break;
                    await using var scope = scopes.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetRequiredService<Provisioner>();
                    try
                    {
                        await service.CheckCacheAsync(new(receipt.ImageId, receipt.DownloadId), token, true, now);
                        logger.LogInformation("Removed expired VM download {DownloadId}", receipt.DownloadId);
                    }
                    catch (InvalidOperationException) { logger.LogDebug("Retained VM download {DownloadId}", receipt.DownloadId); }
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Deferred VM download cleanup ({ErrorType})", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(token));
    }
}
