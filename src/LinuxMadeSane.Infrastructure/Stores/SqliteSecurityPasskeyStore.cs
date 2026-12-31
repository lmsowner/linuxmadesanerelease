// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using LinuxMadeSane.Core.Security;

namespace LinuxMadeSane.Infrastructure.Stores;

public sealed class SqliteSecurityPasskeyStore : ISecurityPasskeyStore
{
    private readonly DbContext dbContext;
    public SqliteSecurityPasskeyStore(LinuxMadeSaneDbContext dbContext) => this.dbContext = dbContext;
    internal SqliteSecurityPasskeyStore(WorkspaceDbContext dbContext) => this.dbContext = dbContext;
    public async Task<IReadOnlyList<SecurityPasskeyCredential>> ListByUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var credentials = await dbContext.Set<SecurityPasskeyCredentialEntity>()
            .AsNoTracking()
            .Where(credential => credential.UserId == userId)
            .Select(credential => Map(credential))
            .ToArrayAsync(cancellationToken);

        return credentials
            .OrderBy(credential => credential.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(credential => credential.CreatedAtUtc)
            .ToArray();
    }

    public async Task<SecurityPasskeyCredential?> GetByCredentialIdAsync(
        string credentialId,
        CancellationToken cancellationToken = default)
    {
        var normalizedCredentialId = credentialId.Trim();
        var entity = await dbContext.Set<SecurityPasskeyCredentialEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(
                credential => credential.CredentialId == normalizedCredentialId,
                cancellationToken);

        return entity is null ? null : Map(entity);
    }

    public Task<bool> CredentialIdExistsAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        var normalizedCredentialId = credentialId.Trim();
        return dbContext.Set<SecurityPasskeyCredentialEntity>()
            .AsNoTracking()
            .AnyAsync(credential => credential.CredentialId == normalizedCredentialId, cancellationToken);
    }

    public async Task SaveAsync(SecurityPasskeyCredential credential, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        var entity = await dbContext.Set<SecurityPasskeyCredentialEntity>()
            .SingleOrDefaultAsync(existing => existing.Id == credential.Id, cancellationToken);

        if (entity is null)
        {
            // A login that was verifying when a key was revoked must not register
            // that credential again through this upsert.
            if (credential.LastUsedAtUtc is not null)
                throw new InvalidOperationException("The passkey is no longer registered.");

            dbContext.Set<SecurityPasskeyCredentialEntity>().Add(new SecurityPasskeyCredentialEntity
            {
                Id = credential.Id,
                UserId = credential.UserId,
                CredentialId = credential.CredentialId,
                PublicKey = credential.PublicKey,
                UserHandle = credential.UserHandle,
                SignatureCounter = credential.SignatureCounter,
                FriendlyName = credential.FriendlyName,
                IsBackedUp = credential.IsBackedUp,
                CreatedAtUtc = credential.CreatedAtUtc,
                UpdatedAtUtc = credential.UpdatedAtUtc,
                LastUsedAtUtc = credential.LastUsedAtUtc
            });
        }
        else
        {
            entity.UserId = credential.UserId;
            entity.CredentialId = credential.CredentialId;
            entity.PublicKey = credential.PublicKey;
            entity.UserHandle = credential.UserHandle;
            entity.SignatureCounter = credential.SignatureCounter;
            entity.FriendlyName = credential.FriendlyName;
            entity.IsBackedUp = credential.IsBackedUp;
            entity.CreatedAtUtc = credential.CreatedAtUtc;
            entity.UpdatedAtUtc = credential.UpdatedAtUtc;
            entity.LastUsedAtUtc = credential.LastUsedAtUtc;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        var entity = await dbContext.Set<SecurityPasskeyCredentialEntity>()
            .SingleOrDefaultAsync(credential => credential.Id == id, cancellationToken);

        if (entity is null)
        {
            return;
        }

        dbContext.Set<SecurityPasskeyCredentialEntity>().Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static SecurityPasskeyCredential Map(SecurityPasskeyCredentialEntity entity) =>
        new(
            entity.Id,
            entity.UserId,
            entity.CredentialId,
            entity.PublicKey,
            entity.UserHandle,
            entity.SignatureCounter,
            entity.FriendlyName,
            entity.IsBackedUp,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.LastUsedAtUtc);
}
