// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace LinuxMadeSane.Web.Services;

// Every registration authorises only a signed status check. Browser sign-in still uses the
// destination's existing account mapping, single-use challenge and access policy.
internal sealed record ManagementMigrationRequest(string Name, string Fingerprint);
public sealed record ManagementRegistration(Guid Id, string Origin, string Fingerprint, string Key)
{
    // A new registration can reuse the same inventory ID after revocation.
    internal string Generation => BrowserRegistration.Digest(Key);
}
public sealed record ManagementCheck(Guid Id, string Nonce, long Time, string Mac, string PublicKey, string Signature)
{
    public bool BindLanPort { get; init; }
}
public sealed record ManagementPeer(string Name, ManagementRegistration Registration, DateTimeOffset? Verified, string? Source = null);
public sealed record ManagementPeerSummary(Guid Id, string Name, DateTimeOffset? Verified);

public sealed class LmsManagementStore(IConfiguration config, IHostEnvironment env, IDataProtectionProvider protection)
{
    private readonly object gate = new();
    private readonly IDataProtector protector = protection.CreateProtector("LMS management peers v1");
    private string DirectoryName => Path.Combine(config["DataProtection:KeyDirectory"] is { Length: > 0 } keys
        ? Path.GetDirectoryName(Path.GetFullPath(keys, env.ContentRootPath))! : Path.Combine(env.ContentRootPath, "data"), "management-links");
    private string FileName(bool incoming, Guid id) => Path.Combine(DirectoryName, (incoming ? "in-" : "out-") + id.ToString("N"));
    internal string? PairedHostname(Guid host, string origin) => PairedMachineAccess.Destination(config, host, origin);
    public bool Enrolled(Guid host) => File.Exists(FileName(false, host));
    internal ManagementPeer? Get(bool incoming, Guid id)
    {
        lock (gate)
        {
            try { return JsonSerializer.Deserialize<ManagementPeer>(protector.Unprotect(File.ReadAllText(FileName(incoming, id))))
                ?? throw new InvalidDataException("Management registration could not be read."); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
    }
    internal void Save(bool incoming, Guid id, ManagementPeer peer, bool replace = false, ManagementRegistration? expected = null)
    {
        lock (gate)
        {
            Directory.CreateDirectory(DirectoryName);
            var path = FileName(incoming, id);
            var previous = Get(incoming, id);
            if (expected != null && (incoming || previous?.Registration != expected))
                throw new InvalidOperationException("This registration changed while you were reconnecting. Reopen the host row.");
            if (expected == null && previous != null && previous.Registration != peer.Registration)
                throw new InvalidOperationException("A different management connection is already registered. Disconnect it before replacing it.");
            if (replace && previous == null) throw new InvalidOperationException("Management connection revoked.");
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(tmp, protector.Protect(JsonSerializer.Serialize(peer))); File.Move(tmp, path, true); }
            finally { File.Delete(tmp); }
        }
    }
    internal void Verified(bool incoming, Guid id, ManagementPeer peer, string? source = null)
    {
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            var current = Get(incoming, id);
            if (current?.Registration != peer.Registration) throw new InvalidOperationException("Management connection revoked.");
            if (current!.Source != null && current.Source != source)
                throw new InvalidOperationException("Registration belongs to another source instance.");
            if (current.Source != source || current.Verified == null || now - current.Verified >= TimeSpan.FromMinutes(1))
                Save(incoming, id, current with { Verified = now, Source = source }, true);
        }
    }
    internal void Remove(bool incoming, Guid id) { lock (gate) { if (File.Exists(FileName(incoming, id))) File.Delete(FileName(incoming, id)); } }
    internal bool MatchesIncoming(Guid id, string? generation, string fingerprint, string host) =>
        Get(true, id) is { Verified: not null } peer && peer.Source == fingerprint && peer.Registration.Generation == generation &&
        LmsManagementLinks.MatchesHost(peer.Registration, host);

    internal bool KnowsSource(string fingerprint) =>
        ListIncoming().Any(peer => peer.Verified.HasValue && Get(true, peer.Id)?.Source == fingerprint);

    internal ManagementPeerSummary[] ListIncoming()
    {
        lock (gate)
        {
            if (!Directory.Exists(DirectoryName)) return [];
            return Directory.EnumerateFiles(DirectoryName, "in-*").Select(Path.GetFileName)
                .Where(name => Guid.TryParseExact(name![3..], "N", out _)).Select(name => Guid.ParseExact(name![3..], "N"))
                .Select(id => Get(true, id)!).Select(peer => new ManagementPeerSummary(peer.Registration.Id, peer.Name, peer.Verified)).ToArray();
        }
    }
}

public sealed class LmsManagementLinks(LmsManagementStore store, LocalInstanceIdentityService identity, IHttpClientFactory clients,
    DirectLmsChallenges challenges, ILogger<LmsManagementLinks> logger, PeerChannel? channel = null)
{
    internal const string CheckPath = "/LMSMFAAuth/management/check";
    internal static Guid RequireOperator(ClaimsPrincipal? actor) => LmsAccountPairings.Account(actor)
        ?? throw new InvalidOperationException("Sign in with your LMS passkey or authenticator to manage device connections.");

    internal static Uri HttpsOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 ||
            uri.PathAndQuery != "/" || uri.Fragment.Length != 0 || uri.IsLoopback || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new InvalidOperationException("Use the HTTPS address that the other LMS instance can reach.");
        return uri;
    }
    internal async Task<string> IssueAsync(string origin, string name, ClaimsPrincipal? actor, CancellationToken token)
    {
        var user = RequireOperator(actor);
        var registration = await CreateIncomingAsync(origin, name, null, token);
        logger.LogInformation("LMS operator {User} approved incoming management registration {Registration}", user, registration.Id);
        return WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(registration));
    }

    internal async Task<ManagementRegistration> CreateIncomingAsync(string origin, string name, string? source, CancellationToken token, bool unique = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new InvalidOperationException("Enter the name of the connecting LMS instance.");
        var address = HttpsOrigin(origin).GetLeftPart(UriPartial.Authority);
        var local = await identity.GetOrCreateAsync(token);
        var id = unique || source == null ? Guid.NewGuid() : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(source + "\n" + address))[..16]);
        if (store.Get(true, id) is {} existing && existing.Source == source && existing.Registration.Fingerprint == local.PublicKeyFingerprint)
            return existing.Registration;
        var reg = new ManagementRegistration(id, address, local.PublicKeyFingerprint, WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)));
        store.Save(true, reg.Id, new(name.Trim(), reg, null, source));
        return reg;
    }
    internal static ManagementRegistration Parse(string value)
    {
        try
        {
            if (value.Length is > 4096 or < 1) throw new FormatException();
            var reg = JsonSerializer.Deserialize<ManagementRegistration>(WebEncoders.Base64UrlDecode(value.Trim()));
            if (reg == null || reg.Id == Guid.Empty || reg.Fingerprint?.Length != 64 || !reg.Fingerprint.All(char.IsAsciiHexDigit) ||
                reg.Key?.Length != 43 || WebEncoders.Base64UrlDecode(reg.Key).Length != 32 ||
                HttpsOrigin(reg.Origin).GetLeftPart(UriPartial.Authority) != reg.Origin) throw new FormatException();
            return reg;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        { throw new InvalidOperationException("Paste the complete management registration from the destination LMS."); }
    }
    private static byte[] Mac(ManagementRegistration reg, string nonce, long time) =>
        HMACSHA256.HashData(WebEncoders.Base64UrlDecode(reg.Key), Encoding.UTF8.GetBytes(FormattableString.Invariant($"LMS management status v1\n{reg.Id:N}\n{reg.Origin}\n{nonce}\n{time}")));

    internal static bool MatchesHost(ManagementRegistration registration, string host)
    {
        var uri = HttpsOrigin(registration.Origin);
        return uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase) ||
            LanBrowserConnect.IsAuthority(host) && host == uri.Authority;
    }

    internal async Task<DirectOffer?> AnswerAsync(ManagementCheck check, string host, CancellationToken token, string? certificate = null)
    {
        if (check.Nonce?.Length != 64 || !check.Nonce.All(char.IsAsciiHexDigit) || check.Mac?.Length != 64 ||
            !check.Mac.All(char.IsAsciiHexDigit) || check.PublicKey is not { Length: > 0 and <= 256 } || check.Signature is not { Length: > 0 and <= 128 } || !DirectLmsConnect.Fresh(check.Time)) return null;
        var peer = store.Get(true, check.Id);
        if (peer == null || !MatchesHost(peer.Registration, host) ||
            !CryptographicOperations.FixedTimeEquals(Mac(peer.Registration, check.Nonce, check.Time), Convert.FromHexString(check.Mac))) return null;
        try
        {
            if (channel?.Pin(true, check.Id, peer.Registration)?.Fingerprint != certificate) return null;
        }
        catch (InvalidOperationException) { return null; }
        string source;
        try
        {
            var bytes = Convert.FromBase64String(check.PublicKey);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || !key.VerifyData(Encoding.UTF8.GetBytes("LMS peer request v1\n" + check.Mac),
                    Convert.FromBase64String(check.Signature), HashAlgorithmName.SHA256)) return null;
            source = Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException) { return null; }
        if (peer.Source != null && source != peer.Source) return null;
        var local = await identity.GetOrCreateAsync(token);
        if (local.PublicKeyFingerprint != peer.Registration.Fingerprint) return null;
        var signature = await identity.SignAsync(local, DirectLmsConnect.ProofPayload(host, check.Nonce), token);
        if (!challenges.AcceptManagementNonce(check.Id, check.Nonce)) return null;
        store.Verified(true, check.Id, peer, source);
        return challenges.Issue(host, Convert.ToBase64String(signature), local.PublicKey);
    }

    private async Task<DirectOffer> CheckAsync(ManagementRegistration reg, Guid hostId, CancellationToken token, PeerPin? required = null)
    {
        var uri = HttpsOrigin(reg.Origin);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var client = clients.CreateClient("lms-management");
        var local = await identity.GetOrCreateAsync(token);
        var mac = Convert.ToHexString(Mac(reg, nonce, time));
        var signature = await identity.SignAsync(local, "LMS peer request v1\n" + mac, token);
        var check = new ManagementCheck(reg.Id, nonce, time, mac, local.PublicKey, Convert.ToBase64String(signature))
            { BindLanPort = LanBrowserConnect.IsAuthority(uri.Authority) };
        DirectOffer? offer;
        if ((required ?? channel?.Pin(false, hostId, reg)) is { } pin && channel != null)
            offer = await channel.SendAsync(pin, check, token);
        else
        {
            using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(check));
            body.Headers.ContentType = new("application/json");
            using var response = await client.PostAsync(new Uri(uri, CheckPath), body, token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Management check returned HTTP {(int)response.StatusCode}. Verify the address, destination version and registration.");
            offer = await response.Content.ReadFromJsonAsync<DirectOffer>(token);
        }
        if (offer?.Host == null || !MatchesHost(reg, offer.Host) || offer.Challenge?.Length != 43 || offer.Proof is not { Length: > 0 and < 256 } ||
            !DirectLmsConnect.VerifyProof(offer, nonce, offer.Proof) || offer.Fingerprint != reg.Fingerprint)
            throw new InvalidOperationException("The destination did not prove the registered LMS identity.");
        return offer;
    }
    internal Task EnrolAsync(Guid host, string name, ManagementRegistration reg, ClaimsPrincipal? actor, CancellationToken token, ManagementRegistration? expected = null) =>
        VerifyAndSaveAsync(host, name, reg, RequireOperator(actor), token, expected);

    internal async Task VerifyAndSaveAsync(Guid host, string name, ManagementRegistration reg, Guid user, CancellationToken token, ManagementRegistration? expected)
    {
        if ((await identity.GetOrCreateAsync(token)).PublicKeyFingerprint == reg.Fingerprint)
            throw new InvalidOperationException("Choose a different LMS instance.");
        await CheckAsync(reg, host, token);
        store.Save(false, host, new(name, reg, DateTimeOffset.UtcNow), expected: expected);
        logger.LogInformation("LMS operator {User} verified management connection for host {Host}", user, host);
    }
    internal async Task<(ManagementRegistration Registration, DirectOffer Offer)?> ProbeAsync(Guid host, CancellationToken token, PeerPin? required = null)
    {
        var peer = store.Get(false, host);
        if (peer == null) return null;
        if (required != null && channel?.Pin(false, host, peer.Registration) != required)
            throw new InvalidOperationException("Selected peer certificate changed.");
        var offer = await CheckAsync(peer.Registration, host, token, required);
        store.Verified(false, host, peer);
        return (peer.Registration, offer);
    }
    internal void Revoke(bool incoming, Guid id, ClaimsPrincipal? actor)
    {
        var user = RequireOperator(actor);
        store.Remove(incoming, id);
        logger.LogInformation("LMS operator {User} removed management registration {Id} (incoming {Incoming})", user, id, incoming);
    }
}
