// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Data.Common;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class EdgeGatewaySettingsStoreTests
{
    [Fact]
    public async Task ConcurrentFirstWritesPreserveTunnelAndOriginPolicy()
    {
        var options = new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False")
            .AddInterceptors(new FirstInsertBarrier())
            .Options;
        await using var first = new LinuxMadeSaneDbContext(options);
        await using var second = new LinuxMadeSaneDbContext(options);
        await first.Database.OpenConnectionAsync();
        await first.Database.EnsureCreatedAsync();
        var tunnelStore = new SqliteEdgeGatewaySettingsStore(first, new());
        var policyStore = new SqliteEdgeGatewaySettingsStore(second, new());
        var initial = await tunnelStore.GetAsync();
        var tunnel = initial with { GatewaySubdomain = "edge.example.test", TunnelInstanceId = "tunnel" };
        var policy = initial with { OriginKeyExchangePolicy = HybridKeyExchangePolicy.RequireHybrid };

        await Task.WhenAll(tunnelStore.SaveAsync(tunnel), policyStore.SaveOriginPolicyAsync(policy));

        Assert.Single(await first.EdgeGatewaySettings.AsNoTracking().ToListAsync());
        var expected = tunnel with { OriginKeyExchangePolicy = policy.OriginKeyExchangePolicy };
        Assert.Equal(expected, await policyStore.GetAsync());

        var later = initial.CreatedAtUtc.AddHours(1);
        await tunnelStore.SaveAsync(tunnel with { CreatedAtUtc = later, UpdatedAtUtc = later });
        Assert.Equal(expected with { UpdatedAtUtc = later }, await policyStore.GetAsync());
        await policyStore.SaveOriginPolicyAsync(policy with { CreatedAtUtc = later, UpdatedAtUtc = later });
        Assert.Equal(expected with { UpdatedAtUtc = later }, await tunnelStore.GetAsync());
    }

    // Hold the first INSERT until both requests have finished any preliminary reads.
    private sealed class FirstInsertBarrier : DbCommandInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writers;

        private async ValueTask<InterceptionResult<T>> SynchronizeAsync<T>(
            DbCommand command, InterceptionResult<T> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("edge_gateway_settings", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref writers) == 2)
                    ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) => SynchronizeAsync(command, result, cancellationToken);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) => SynchronizeAsync(command, result, cancellationToken);
    }
}
