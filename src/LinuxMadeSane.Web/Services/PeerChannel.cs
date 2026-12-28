// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace LinuxMadeSane.Web.Services;

public sealed record PeerPin(Guid Id, bool Incoming, string Generation, string Address, string Certificate)
{
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(Certificate)));
}
public sealed record PeerPolicy(string Listen, PeerPin[] Pins, string[] Blocked);

// Opt-in transport for the existing signed management check only. No command, file or TCP relay.
public sealed class PeerChannel(IServiceScopeFactory scopes, LmsManagementStore store, IConfiguration config,
    IHostEnvironment env, IDataProtectionProvider protection, ILogger<PeerChannel> logger) : BackgroundService
{
    private readonly string root = Path.Combine(config["DataProtection:KeyDirectory"] is { Length: > 0 } keys
        ? Path.GetDirectoryName(Path.GetFullPath(keys, env.ContentRootPath))! : Path.Combine(env.ContentRootPath, "data"), "peer-tls");
    private readonly IDataProtector protector = protection.CreateProtector("LMS peer certificates v1");
    private readonly SemaphoreSlim outgoing = new(4);
    private readonly SemaphoreSlim changes = new(1);
    private readonly SemaphoreSlim restart = new(0, 1);
    private volatile PeerPolicy? current;
    public string Status { get; private set; } = "Listener off";
    private readonly object sync = new();
    public PeerPolicy Policy
    {
        get
        {
            lock (sync)
            {
                if (current != null) return current;
                try
                {
                    var json = protector.Unprotect(File.ReadAllText(Path.Combine(root, "policy")));
                    return current = JsonSerializer.Deserialize<PeerPolicy>(json) ?? throw new InvalidDataException();
                }
                catch (FileNotFoundException) { return current = new("", [], []); }
                catch (DirectoryNotFoundException) { return current = new("", [], []); }
            }
        }
    }
    public string PublicCertificate => File.Exists(Path.Combine(root, "cert.pem"))
        ? File.ReadAllText(Path.Combine(root, "cert.pem")).Replace("-----BEGIN CERTIFICATE-----","").Replace("-----END CERTIFICATE-----","").Trim().Replace("\n","") : "";

    public static string Address(string value) => IPAddress.TryParse(value, out var ip) &&
        !ip.IsIPv4MappedToIPv6 && !IPAddress.IsLoopback(ip) && !value.Contains('%') && SecurityNetwork.IsInternal(ip.ToString()) ? ip.ToString()
        : throw new InvalidOperationException("Use a private LAN or tailnet IP address.");

    public async Task CreateAsync(ClaimsPrincipal? actor, CancellationToken token)
    {
        LmsManagementLinks.RequireOperator(actor);
        await changes.WaitAsync(token);
        try { await RunAsync("create", "", token); }
        finally { changes.Release(); }
    }

    public async Task SaveAsync(ClaimsPrincipal? actor, string listen, string blocked, Guid? id,
        bool incoming, string address, string certificate, bool remove, CancellationToken token, PeerPolicy expected)
    {
        var user = LmsManagementLinks.RequireOperator(actor);
        await changes.WaitAsync(token);
        try
        {
            if (!ReferenceEquals(Policy, expected)) throw new InvalidOperationException("Peer settings changed. Refresh before saving.");
            if (PublicCertificate == "") throw new InvalidOperationException("Create this machine's certificate first.");
            var rules = blocked.Split([',',' ','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => IPNetwork.TryParse(s, out var n) ? n.ToString() : throw new InvalidOperationException("Use CIDR ranges, separated by commas.")).Distinct().ToArray();
            if (rules.Length > 128) throw new InvalidOperationException("Use up to 128 blocked ranges.");
            var pins = Policy.Pins.Where(p => p.Id != id || p.Incoming != incoming).ToList();
            if (id is { } target && !remove)
            {
                var peer = store.Get(incoming, target);
                if (peer?.Verified == null || incoming && peer.Source == null)
                    throw new InvalidOperationException("Verify this management connection in Hosts first.");
                if (pins.Count >= 64) throw new InvalidOperationException("Up to 64 peer registrations are supported.");
                if (certificate.Length > 12800) throw new InvalidOperationException("Certificate too large.");
                var der = Convert.FromBase64String(certificate.Trim());
                using var x509 = X509CertificateLoader.LoadCertificate(der);
                if (der.Length > 9600 || !der.SequenceEqual(x509.RawData) || x509.PublicKey.Oid.Value != "2.16.840.1.101.3.4.3.18" ||
                    x509.SignatureAlgorithm.Value != x509.PublicKey.Oid.Value || x509.NotAfter <= DateTime.Now ||
                    x509.NotBefore > DateTime.Now || PublicCertificate == Convert.ToBase64String(der))
                    throw new InvalidOperationException("Use the other instance's current ML-DSA-65 public certificate.");
                pins.Add(new(target, incoming, peer.Registration.Generation, Address(address), Convert.ToBase64String(der)));
            }
            var next = new PeerPolicy(listen.Length == 0 ? "" : Address(listen), pins.ToArray(), rules);
            var path = Path.Combine(root, "policy");
            await File.WriteAllTextAsync(path + ".new", protector.Protect(JsonSerializer.Serialize(next)), token);
            File.Move(path + ".new", path, true);
            lock (sync) current = next;
            logger.LogInformation("LMS operator {User} changed peer channel settings for {Peer} (incoming {Incoming}, removed {Removed})", user, id, incoming, remove);
            Status = "Updating listener…";
            if (restart.CurrentCount == 0) restart.Release();
        }
        finally { changes.Release(); }
    }

    internal PeerPin? Pin(bool incoming, Guid id, ManagementRegistration registration)
    {
        var pin = Policy.Pins.SingleOrDefault(p => p.Id == id && p.Incoming == incoming);
        if (pin != null && pin.Generation != registration.Generation)
            throw new InvalidOperationException("The management registration changed. Enrol its certificate again.");
        return pin;
    }

    private Process Start(string action)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Resources", "Security", "peer.py");
        var info = new ProcessStartInfo("/usr/bin/python3")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            ArgumentList = { "-I", script, action, root }
        };
        return Process.Start(info) ?? throw new InvalidOperationException("Cannot start the LMS peer transport.");
    }

    private async Task<string> RunAsync(string action, string input, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        using var p = Start(action);
        try
        {
            if (input.Length > 0) await p.StandardInput.WriteLineAsync(input.AsMemory(), limit.Token);
            p.StandardInput.Close();
            var result = await p.StandardOutput.ReadLineAsync(limit.Token);
            await p.WaitForExitAsync(limit.Token);
            return p.ExitCode == 0 && !string.IsNullOrEmpty(result) ? result :
                throw new InvalidOperationException("Peer TLS failed. Check OpenSSL 3.5+, certificate dates, both pins, source IP and TCP 5444.");
        }
        finally { if (!p.HasExited) p.Kill(true); }
    }

    internal async Task<DirectOffer?> SendAsync(PeerPin pin, ManagementCheck check, CancellationToken token)
    {
        if (!await outgoing.WaitAsync(TimeSpan.FromSeconds(2), token)) throw new InvalidOperationException("Peer channel busy. Try again.");
        try
        {
            var input = JsonSerializer.Serialize(new object[] { pin.Address, new[] { pin.Certificate }, check });
            var reply = await RunAsync("send", input, token);
            return JsonSerializer.Deserialize<DirectOffer>(reply);
        }
        finally { outgoing.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var policy = Policy;
                var pins = policy.Pins.Where(p => p.Incoming).ToArray();
                if (policy.Listen.Length == 0 || pins.Length == 0)
                {
                    Status = "Listener off";
                    await restart.WaitAsync(stoppingToken);
                    continue;
                }
                using var listener = Start("listen");
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                try
                {
                    var answer = ServeAsync(listener, policy, pins, stop.Token);
                    var changed = restart.WaitAsync(stop.Token);
                    await Task.WhenAny(answer, changed);
                    stop.Cancel();
                    if (!listener.HasExited) listener.Kill(true);
                    try { await answer; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
                finally { if (!listener.HasExited) listener.Kill(true); }
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                Status = "Listener unavailable. Check the address, port and OpenSSL.";
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }

    private async Task ServeAsync(Process listener, PeerPolicy policy, PeerPin[] pins, CancellationToken token)
    {
        var input = JsonSerializer.Serialize(new object[] { policy.Listen, pins.Select(p => p.Certificate),
            new object[] { pins.Select(p => p.Address), policy.Blocked } });
        await listener.StandardInput.WriteLineAsync(input);
        if (await listener.StandardOutput.ReadLineAsync(token) != "READY") throw new IOException();
        Status = $"Listening on {policy.Listen} · TCP 5444";
        while (await listener.StandardOutput.ReadLineAsync(token) is { } line)
        {
            DirectOffer? answer = null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var fingerprint = doc.RootElement[0].GetString();
                var check = doc.RootElement[1].Deserialize<ManagementCheck>();
                if (policy == Policy && check != null && store.Get(true, check.Id) is { } peer &&
                    Pin(true, check.Id, peer.Registration) is { } pin && pin.Fingerprint == fingerprint &&
                    pin.Address == doc.RootElement[2].GetString())
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await using var scope = scopes.CreateAsyncScope();
                    var uri = LmsManagementLinks.HttpsOrigin(peer.Registration.Origin);
                    answer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>()
                        .AnswerAsync(check, check.BindLanPort ? uri.Authority : uri.IdnHost, timeout.Token, fingerprint);
                    if (answer != null)
                        answer = policy != Policy ? null : answer with { SupportsAccountPairing = true,
                            InstalledVersion = Program.ResolveProductVersion(),
                            ReleaseChannel = scope.ServiceProvider.GetRequiredService<ApplicationUpdateService>().GetStatus().Channel };
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Deny malformed or revoked peer requests. */ }
            await listener.StandardInput.WriteLineAsync(JsonSerializer.Serialize(answer));
        }
        if (!token.IsCancellationRequested) throw new IOException();
    }
}
