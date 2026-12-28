// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Cryptography;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

public sealed class LocalInstanceIdentityService(
    ILocalInstanceIdentityStore identityStore,
    ISecretStore secretStore)
{
    private static readonly SemaphoreSlim IdentityGate = new(1, 1);

    public async Task<LocalInstanceIdentity> GetOrCreateAsync(CancellationToken cancellationToken = default)
    {
        var current = await identityStore.GetAsync(cancellationToken);
        if (await IsUsableAsync(current, cancellationToken)) return current!;
        await IdentityGate.WaitAsync(cancellationToken);
        try { return await ReadOrCreateAsync(cancellationToken); }
        finally { IdentityGate.Release(); }
    }

    private async Task<LocalInstanceIdentity> ReadOrCreateAsync(CancellationToken cancellationToken)
    {
        var existing = await identityStore.GetAsync(cancellationToken);
        if (await IsUsableAsync(existing, cancellationToken)) return existing!;

        using var identityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = Convert.ToBase64String(identityKey.ExportPkcs8PrivateKey());
        var publicKeyBytes = identityKey.ExportSubjectPublicKeyInfo();
        var now = DateTimeOffset.UtcNow;
        var instanceId = existing?.InstanceId ?? Guid.NewGuid();
        var secretReference = await secretStore.StoreSecretAsync(
            privateKey,
            $"public-site-passkey-relay:{instanceId:N}",
            cancellationToken);

        var identity = new LocalInstanceIdentity(
            instanceId,
            existing?.DisplayName ?? Environment.MachineName,
            secretReference,
            Convert.ToBase64String(publicKeyBytes),
            Convert.ToHexString(SHA256.HashData(publicKeyBytes)),
            existing?.CreatedAtUtc ?? now,
            now,
            existing?.RegisteredWithPublicSiteAtUtc);

        await identityStore.SaveAsync(identity, cancellationToken);
        return identity;
    }

    private async Task<bool> IsUsableAsync(LocalInstanceIdentity? identity, CancellationToken token) =>
        identity != null && !string.IsNullOrWhiteSpace(identity.PrivateKeySecretReference) &&
        !string.IsNullOrWhiteSpace(identity.PublicKey) && !string.IsNullOrWhiteSpace(identity.PublicKeyFingerprint) &&
        !string.IsNullOrWhiteSpace(await secretStore.ResolveSecretAsync(identity.PrivateKeySecretReference, token));

    public async Task<byte[]> SignAsync(LocalInstanceIdentity identity, string canonicalPayload, CancellationToken cancellationToken)
    {
        var privateKey = await secretStore.ResolveSecretAsync(identity.PrivateKeySecretReference, cancellationToken);
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            throw new InvalidOperationException("The local LMS instance identity key is unavailable.");
        }

        using var signingKey = ECDsa.Create();
        signingKey.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        return signingKey.SignData(
            System.Text.Encoding.UTF8.GetBytes(canonicalPayload),
            HashAlgorithmName.SHA256);
    }

    public async Task MarkRegisteredAsync(LocalInstanceIdentity identity, CancellationToken cancellationToken)
    {
        await identityStore.SaveAsync(identity with
        {
            RegisteredWithPublicSiteAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);
    }
}
