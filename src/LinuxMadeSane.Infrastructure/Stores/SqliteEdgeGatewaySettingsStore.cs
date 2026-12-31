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

    // Both writers may initialize the singleton. On conflict each owns only its part of the row.
    private Task SaveCoreAsync(EdgeGatewaySettings settings, bool updateOriginPolicy, CancellationToken cancellationToken)
        => dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO edge_gateway_settings
                (Id, GatewaySubdomain, TunnelInstanceId, OriginKeyExchangePolicy, CreatedAtUtc, UpdatedAtUtc)
            VALUES
                ({SettingsRowId}, {settings.GatewaySubdomain}, {settings.TunnelInstanceId},
                 {(int)settings.OriginKeyExchangePolicy}, {settings.CreatedAtUtc}, {settings.UpdatedAtUtc})
            ON CONFLICT (Id) DO UPDATE SET
                GatewaySubdomain = CASE WHEN {updateOriginPolicy} THEN GatewaySubdomain ELSE excluded.GatewaySubdomain END,
                TunnelInstanceId = CASE WHEN {updateOriginPolicy} THEN TunnelInstanceId ELSE excluded.TunnelInstanceId END,
                OriginKeyExchangePolicy = CASE WHEN {updateOriginPolicy} THEN excluded.OriginKeyExchangePolicy ELSE OriginKeyExchangePolicy END,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """, cancellationToken);

    private static EdgeGatewaySettings Map(EdgeGatewaySettingsEntity entity) =>
        new(entity.Id, entity.GatewaySubdomain, entity.TunnelInstanceId, entity.CreatedAtUtc, entity.UpdatedAtUtc,
            (LinuxMadeSane.Core.Enums.HybridKeyExchangePolicy)entity.OriginKeyExchangePolicy);
}
