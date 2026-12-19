// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace LinuxMadeSane.Web.Services;

public sealed record LmsPairingRequest(string Origin, Guid Subject, string Issuer, string Destination, long Created, Guid Nonce)
{
    public string Encode() => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(this));
    public static LmsPairingRequest? Read(string? value)
    {
        if (value is not { Length: > 0 and <= 2048 }) return null;
        try
        {
            var request = JsonSerializer.Deserialize<LmsPairingRequest>(WebEncoders.Base64UrlDecode(value));
            return request is { Issuer.Length: 64, Destination.Length: 64 } &&
                request.Issuer.All(char.IsAsciiHexDigit) && request.Destination.All(char.IsAsciiHexDigit) &&
                request.Subject != Guid.Empty && request.Nonce != Guid.Empty && DirectLmsConnect.Fresh(request.Created) &&
                Uri.TryCreate(request.Origin, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == request.Origin ? request : null;
        }
        catch (Exception e) when (e is JsonException or FormatException) { return null; }
    }
}

// A destination pin is immutable. An administrator can replace the account for one issuer, origin and subject.
public sealed class LmsAccountPairings(IConfiguration config, IHostEnvironment environment)
{
    private readonly object gate = new();
    private string DirectoryPath => Path.Combine(config["DataProtection:KeyDirectory"] is { Length: > 0 } keys
        ? Path.GetDirectoryName(Path.GetFullPath(keys, environment.ContentRootPath))! : Path.Combine(environment.ContentRootPath, "data"), "lms-connect");
    public static Guid? Account(ClaimsPrincipal? principal) =>
        principal?.Identity?.IsAuthenticated == true && principal.HasClaim("lms:mfa", "true") &&
        principal.FindFirstValue("amr") is "passkey" or "otp" && Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var user) ? user : null;

    private string FilePath(string key) => Path.Combine(DirectoryPath, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    private static string Peer(string issuer, string origin, Guid subject) => $"peer/{issuer}/{origin}/{subject:N}";
    private string? Get(string key)
    {
        var path = FilePath(key);
        try { return File.ReadAllText(path); } catch (FileNotFoundException) { return null; } catch (DirectoryNotFoundException) { return null; }
    }

    private void Add(string key, string value, bool replace = false)
    {
        lock (gate)
        {
            if (Get(key) == value) return;
            Directory.CreateDirectory(DirectoryPath);
            var path = FilePath(key);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try { File.WriteAllText(temp, value); File.Move(temp, path, replace); }
            catch (IOException) when (File.Exists(path)) { throw new InvalidOperationException("This connection already has a different pairing. Remove the previous pairing first."); }
            finally { File.Delete(temp); }
        }
    }

    public string? Pin(Guid host, Guid user) => Get($"host/{host:N}/{user:N}");
    public void Pin(Guid host, Guid user, string fingerprint) => Add($"host/{host:N}/{user:N}", fingerprint);
    internal void PinApproved(Guid host, Guid user, string fingerprint) => Add($"host/{host:N}/{user:N}", fingerprint, replace: true);
    public void Forget(Guid host, Guid user) { lock (gate) { if (Pin(host,user) != null) File.Delete(FilePath($"host/{host:N}/{user:N}")); } }
    public Guid? Mapped(string issuer, string origin, Guid subject) =>
        Guid.TryParse(Get(Peer(issuer,origin,subject)), out var user) ? user : null;
    internal Guid? MappedRegistration(Guid id, string generation, string issuer, string origin, Guid subject) =>
        Guid.TryParse(Get(Peer($"registered/{id:N}/{generation}/{issuer}", origin, subject)), out var user) ? user : null;

    internal void LinkRegistration(Guid id, string generation, string issuer, string origin, Guid subject, Guid user) =>
        Add(Peer($"registered/{id:N}/{generation}/{issuer}", origin, subject), user.ToString("N"));

    internal void LinkIfMissing(LmsPairingRequest request, Guid user) =>
        Add(Peer(request.Issuer, request.Origin, request.Subject), user.ToString("N"));
    public void Link(LmsPairingRequest request, Guid user) => Add(Peer(request.Issuer, request.Origin, request.Subject), user.ToString("N"), replace: true);
    public void RevokeIncoming(Guid user)
    {
        lock (gate)
        {
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var file in Directory.EnumerateFiles(DirectoryPath))
                if (Path.GetFileName(file).Length == 64 && File.ReadAllText(file) == user.ToString("N")) File.Delete(file);
        }
    }
}
