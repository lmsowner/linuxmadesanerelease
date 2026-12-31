// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using LinuxMadeSane.Core.Security;

namespace LinuxMadeSane.Infrastructure.Stores;

public sealed class SqliteTrustedNetworkStore(LinuxMadeSaneDbContext dbContext, TrustedNetworkAccessTrialService? policy = null) : ITrustedNetworkStore
{
    public async Task<IReadOnlyList<TrustedNetworkEntry>> ListAsync(CancellationToken cancellationToken = default) =>
        await dbContext.TrustedNetworkEntries
            .AsNoTracking()
            .OrderByDescending(entry => entry.IsBuiltIn)
            .ThenBy(entry => entry.Label)
            .Select(entry => Map(entry))
            .ToArrayAsync(cancellationToken);

    public async Task<TrustedNetworkEntry?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.TrustedNetworkEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.Id == id, cancellationToken);

        return entity is null ? null : Map(entity);
    }

    public async Task SaveAsync(TrustedNetworkEntry entry, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.TrustedNetworkChange);
        var entity = await dbContext.TrustedNetworkEntries
            .SingleOrDefaultAsync(existing => existing.Id == entry.Id, cancellationToken);

        if (entity is null)
        {
            dbContext.TrustedNetworkEntries.Add(new TrustedNetworkEntryEntity
            {
                Id = entry.Id,
                Label = entry.Label,
                AddressOrCidr = entry.AddressOrCidr,
                Description = entry.Description,
                IsEnabled = entry.IsEnabled,
                IsTrustedAccessEnabled = entry.IsTrustedAccessEnabled,
                IsAuthenticationEnabled = entry.IsAuthenticationEnabled,
                IsBuiltIn = entry.IsBuiltIn,
                DeniedResponseMode = entry.DeniedResponseMode,
                CreatedAtUtc = entry.CreatedAtUtc,
                UpdatedAtUtc = entry.UpdatedAtUtc
            });
        }
        else
        {
            entity.Label = entry.Label;
            entity.AddressOrCidr = entry.AddressOrCidr;
            entity.Description = entry.Description;
            entity.IsEnabled = entry.IsEnabled;
            entity.IsTrustedAccessEnabled = entry.IsTrustedAccessEnabled;
            entity.IsAuthenticationEnabled = entry.IsAuthenticationEnabled;
            entity.IsBuiltIn = entry.IsBuiltIn;
            entity.DeniedResponseMode = entry.DeniedResponseMode;
            entity.CreatedAtUtc = entry.CreatedAtUtc;
            entity.UpdatedAtUtc = entry.UpdatedAtUtc;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        policy?.PolicyChanged();
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.TrustedNetworkChange);
        var entity = await dbContext.TrustedNetworkEntries
            .SingleOrDefaultAsync(entry => entry.Id == id, cancellationToken);

        if (entity is null)
        {
            return;
        }

        dbContext.TrustedNetworkEntries.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        policy?.PolicyChanged();
    }

    private static TrustedNetworkEntry Map(TrustedNetworkEntryEntity entity) =>
        new(
            entity.Id,
            entity.Label,
            entity.AddressOrCidr,
            entity.Description,
            entity.IsEnabled,
            entity.IsTrustedAccessEnabled,
            entity.IsAuthenticationEnabled,
            entity.IsBuiltIn,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.DeniedResponseMode);
}
