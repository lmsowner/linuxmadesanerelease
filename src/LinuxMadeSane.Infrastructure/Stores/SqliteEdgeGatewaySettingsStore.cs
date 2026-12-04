// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.EdgeGateway;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Stores;

public sealed class SqliteEdgeGatewaySettingsStore(
    LinuxMadeSaneDbContext dbContext,
    EdgeGatewayOptions options) : IEdgeGatewaySettingsStore
{
    private const int SettingsRowId = 1;

    public async Task<EdgeGatewaySettings> GetAsync(CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.EdgeGatewaySettings
            .AsNoTracking()
            .SingleOrDefaultAsync(settings => settings.Id == SettingsRowId, cancellationToken);
        if (entity is not null)
        {
            return Map(entity);
        }

        var now = DateTimeOffset.UtcNow;
        var configuredDefault = EdgeGatewayDefaultNamespace.ResolveConfiguredDefault(options.GatewaySubdomain);
        return new EdgeGatewaySettings(SettingsRowId, configuredDefault, string.Empty, now, now);
    }

    public Task SaveAsync(EdgeGatewaySettings settings, CancellationToken cancellationToken = default)
        => SaveCoreAsync(settings, false, cancellationToken);

    public Task SaveOriginPolicyAsync(EdgeGatewaySettings settings, CancellationToken cancellationToken = default)
        => SaveCoreAsync(settings, true, cancellationToken);

    private async Task SaveCoreAsync(EdgeGatewaySettings settings, bool updateOriginPolicy, CancellationToken cancellationToken)
    {
        var entity = await dbContext.EdgeGatewaySettings
            .SingleOrDefaultAsync(item => item.Id == SettingsRowId, cancellationToken);
        if (entity is null)
        {
            dbContext.EdgeGatewaySettings.Add(new EdgeGatewaySettingsEntity
            {
                Id = SettingsRowId,
                OriginKeyExchangePolicy = (int)settings.OriginKeyExchangePolicy,
                GatewaySubdomain = settings.GatewaySubdomain,
                TunnelInstanceId = settings.TunnelInstanceId,
                CreatedAtUtc = settings.CreatedAtUtc,
                UpdatedAtUtc = settings.UpdatedAtUtc
            });
        }
        else
        {
            if (updateOriginPolicy)
                entity.OriginKeyExchangePolicy = (int)settings.OriginKeyExchangePolicy;
            else
            {
                entity.GatewaySubdomain = settings.GatewaySubdomain;
                entity.TunnelInstanceId = settings.TunnelInstanceId;
            }
            entity.UpdatedAtUtc = settings.UpdatedAtUtc;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static EdgeGatewaySettings Map(EdgeGatewaySettingsEntity entity) =>
        new(entity.Id, entity.GatewaySubdomain, entity.TunnelInstanceId, entity.CreatedAtUtc, entity.UpdatedAtUtc,
            (LinuxMadeSane.Core.Enums.HybridKeyExchangePolicy)entity.OriginKeyExchangePolicy);
}
