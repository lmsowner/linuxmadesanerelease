// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services;

internal sealed record CeArtifact(string RuntimeIdentifier, string Url, string Sha256, long Size);

internal sealed class MissingReleaseKeysException(string channel)
    : IOException($"Install the trusted {channel} update keys on this server first.");

internal sealed record SignedCeRelease(int SchemaVersion, string Product, string Edition, string Channel, string Version,
    string BuildId, DateTimeOffset PublishedUtc, string ReleaseNotes, bool SourceAvailable, string? SourceUrl,
    string MinimumUpgradeVersion, int DatabaseSchemaVersion, long Sequence, CeArtifact[] Artifacts)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    internal const string Base = "https://www.linuxmadesane.com/releases/community/";
    internal static string Url(CeChannel channel) => Base + ApplicationReleaseChannel.Name(channel) + ".json";
    internal static string Rid => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "linux-arm64", Architecture.X64 => "linux-x64", Architecture.Arm => "linux-arm",
        _ => throw new PlatformNotSupportedException("No CE package for this processor.")
    };

    internal static async Task<SignedCeRelease> FetchAsync(HttpClient client, CeChannel channel,
        ApplicationReleaseChannel store, CancellationToken token, string keyRoot = "/etc/linuxmadesane/release-keys")
    {
        var name = ApplicationReleaseChannel.Name(channel);
        var directory = Path.Combine(keyRoot, name);
        var keys = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.pem").Take(8).ToArray() : [];
        if (keys.Length == 0) throw new MissingReleaseKeysException(name);
        var bytes = await GetAsync(client, Url(channel), 65536, token);
        var signature = await GetAsync(client, Url(channel) + ".sig", 1024, token);
        foreach (var file in keys)
        {
            using var key = RSA.Create();
            key.ImportFromPem(await File.ReadAllTextAsync(file, token));
            if (key.KeySize < 2048 || !key.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) continue;
            var manifest = JsonSerializer.Deserialize<SignedCeRelease>(bytes, Json)
                ?? throw new InvalidDataException("Missing release details.");
            manifest.Validate(channel);
            store.Remember(channel, manifest.Sequence, Convert.ToHexString(SHA256.HashData(bytes)));
            return manifest;
        }
        throw new InvalidDataException($"Could not verify the {name} release signature.");
    }

    private static async Task<byte[]> GetAsync(HttpClient client, string url, int limit, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.AbsoluteUri != url) throw new InvalidDataException("Unexpected update address.");
        await response.Content.LoadIntoBufferAsync(limit, token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    internal void Validate(CeChannel expected)
    {
        if (SchemaVersion != 1 || Product != "Linux Made Sane" || Edition != "CE" ||
            Channel != ApplicationReleaseChannel.Name(expected) || Sequence < 1 ||
            !ApplicationUpdateVersionComparer.IsRelease(Version, expected) ||
            !(MinimumUpgradeVersion == "0.0.0" || ApplicationUpdateVersionComparer.IsRelease(MinimumUpgradeVersion, CeChannel.Stable)) ||
            DatabaseSchemaVersion != 1 || PublishedUtc == default || PublishedUtc > DateTimeOffset.UtcNow.AddMinutes(5) ||
            !Regex.IsMatch(BuildId ?? "", @"\A[a-f0-9]{32}\z") || ReleaseNotes is not { Length: > 0 and <= 16384 } ||
            SourceAvailable != (expected == CeChannel.Stable) ||
            SourceUrl != (SourceAvailable ? ApplicationUpdateVersionComparer.SourceTreeUrl(Version) : null) ||
            Artifacts is not { Length: > 0 and <= 3 } || Artifacts.Any(a => a is null ||
                a.RuntimeIdentifier is not ("linux-x64" or "linux-arm64" or "linux-arm") ||
                a.Url != $"{Base}{Version}/lms-ce-{Version}-{a.RuntimeIdentifier}.tar.gz" ||
                !Regex.IsMatch(a.Sha256 ?? "", @"\A[a-fA-F0-9]{64}\z") || a.Size is <= 0 or > 1073741824) ||
            Artifacts.Select(a => a.RuntimeIdentifier).Distinct().Count() != Artifacts.Length)
            throw new InvalidDataException("The release information does not match this channel, edition or supported database format.");
    }

    internal CeArtifact ForRuntime(string rid) => Artifacts.SingleOrDefault(a => a.RuntimeIdentifier == rid)
        ?? throw new InvalidDataException($"No verified package for {rid}.");

    internal bool CanUpgrade(string installed) =>
        ApplicationUpdateVersionComparer.IsNewer(Version, installed) &&
        (MinimumUpgradeVersion == "0.0.0" || !ApplicationUpdateVersionComparer.IsNewer(MinimumUpgradeVersion, installed));
}
