// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services;

public sealed record SshRepairKey(string UserName, string PublicKey, string TargetFingerprint, string Signer, string Signature)
{
    internal string Payload(RegistrationInvitation invitation) => "LMS host SSH repair v1\n" +
        JsonSerializer.Serialize(new { invitation.Id, invitation.Source, invitation.Target, invitation.User,
            invitation.Account, invitation.Challenge, TargetFingerprint, UserName, PublicKey });

    internal bool Verified(RegistrationInvitation invitation)
    {
        if (Signer is not { Length: > 0 and <= 256 } || Signature is not { Length: > 0 and <= 128 } ||
            string.IsNullOrWhiteSpace(UserName) || UserName.Length > 128 || UserName.Any(char.IsControl) ||
            PublicKey is not { Length: > 0 and <= 16384 } || PublicKey.Any(char.IsControl)) return false;
        try
        {
            var bytes = Convert.FromBase64String(Signer);
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(bytes, out var read);
            return read == bytes.Length && Convert.ToHexString(SHA256.HashData(bytes)) == invitation.Fingerprint &&
                verifier.VerifyData(Encoding.UTF8.GetBytes(Payload(invitation)), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return false; }
    }
}

public interface IHostSshRepair
{
    Task<HostConnectionTestResult> CheckAsync(ManagedHost host, CancellationToken token, SshRepairKey? expected = null);
    Task<SshRepairKey?> PrepareAsync(ManagedHost host, RegistrationInvitation invitation, string targetFingerprint, CancellationToken token);
    Task<Guid> BeginAsync(RegistrationInvitation invitation, Guid account, CancellationToken token);
    Task ConfirmAsync(Guid trial, string key, CancellationToken token);
    Task RevertAsync(Guid trial, CancellationToken token);
}

public sealed class HostSshRepair(IManagedHostService hosts, ISshConnectionService probe, ManagedHostSshConnectionFactory connections,
    LocalInstanceIdentityService identity, ISecurityUserStore users, SshKeyOnboardingService onboarding,
    LmsAccountPairings accounts, LmsManagementStore peers) : IHostSshRepair
{
    public async Task<HostConnectionTestResult> CheckAsync(ManagedHost host, CancellationToken token, SshRepairKey? expected = null)
    {
        if (expected == null) return await hosts.TestConnectionAsync(host.Id, token);
        var login = await connections.ResolveStoredCredentialsAsync(host, token);
        if (login.Username != expected.UserName || string.IsNullOrWhiteSpace(login.PrivateKey) ||
            SshPrivateKeyReader.PreviewPublicKey(login.PrivateKey, login.PrivateKeyPassphrase) != expected.PublicKey)
            throw new InvalidOperationException("The saved host credential changed during repair. Start again from its host row.");
        return await probe.TestConnectionAsync(host with { PrimaryAuthenticationType = AuthenticationType.PrivateKey,
            FallbackAuthenticationType = null, UseKeyboardInteractiveFallback = false }, token);
    }

    public async Task<SshRepairKey?> PrepareAsync(ManagedHost host, RegistrationInvitation invitation, string targetFingerprint, CancellationToken token)
    {
        if (host.PrimaryAuthenticationType != AuthenticationType.PrivateKey || string.IsNullOrEmpty(host.PrivateKeySecretReference))
            return null;
        var login = await connections.ResolveStoredCredentialsAsync(host, token);
        if (string.IsNullOrWhiteSpace(login.PrivateKey) || login.Username != host.Username) return null;
        var publicKey = SshPrivateKeyReader.PreviewPublicKey(login.PrivateKey, login.PrivateKeyPassphrase);
        var local = await identity.GetOrCreateAsync(token);
        var key = new SshRepairKey(host.Username, publicKey, targetFingerprint, local.PublicKey, "");
        var signature = await identity.SignAsync(local, key.Payload(invitation), token);
        return key with { Signature = Convert.ToBase64String(signature) };
    }

    public async Task<Guid> BeginAsync(RegistrationInvitation invitation, Guid account, CancellationToken token)
    {
        var key = invitation.SshKey ?? throw new InvalidOperationException("Missing SSH repair request.");
        var local = await identity.GetOrCreateAsync(token);
        if (key.TargetFingerprint != local.PublicKeyFingerprint)
            throw new InvalidOperationException("The destination identity changed. Verify the replacement LMS instance before repairing SSH.");
        if (!key.Verified(invitation) || !(peers.KnowsSource(invitation.Fingerprint) ||
            accounts.Mapped(invitation.Fingerprint, invitation.Source, invitation.User) == account))
            throw new InvalidOperationException("This instance has no verified relationship with the requesting LMS. Establish management trust first.");
        var user = await users.GetAsync(account, token);
        if (!CanManage(user, key.UserName))
            throw new InvalidOperationException($"Approve with the LMS account that manages SSH for {key.UserName}, or its mapped root administrator.");
        return (await onboarding.BeginAsync(key.UserName, key.PublicKey, token, requireExistingKeyAccess: true)).Id;
    }

    internal static bool CanManage(SecurityUser? user, string name)
    {
        if (user?.IsEnabled != true || string.IsNullOrWhiteSpace(name)) return false;
        var managed = user.ManagedSshUsername ?? user.LinuxUsername;
        return managed == user.LinuxUsername && (managed == name || managed == "root");
    }

    public Task ConfirmAsync(Guid trial, string key, CancellationToken token) => onboarding.ConfirmAsync(trial, key, token);
    public Task RevertAsync(Guid trial, CancellationToken token) => onboarding.RevertAsync(trial, token);
}
