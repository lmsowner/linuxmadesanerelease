// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Diagnostics;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Stores;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class ChatRunRecoveryTests(ITestOutputHelper output)
{
    private static LinuxMadeSaneDbContext Open(string source = ":memory:")
    {
        var context = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = source, ForeignKeys = false, Pooling = false, DefaultTimeout = 3
            }.ToString()).Options);
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    private static async Task<Guid[]> Recover(LinuxMadeSaneDbContext context)
    {
        var ids = new List<Guid>();
        await foreach (var id in new SqliteAiChatRunRecovery(context).ReadIdsAsync(default))
            ids.Add(id);
        return ids.ToArray();
    }

    [Fact]
    public async Task EveryKnownStateMatchesTheExistingTerminalRuleAndUnknownStatesRemainUndispatched()
    {
        using var context = Open();
        await context.Database.ExecuteSqlRawAsync(SqliteAiChatRunRecovery.CreateIndexSql);
        Assert.Empty(await Recover(context));
        var states = Enum.GetValues<AiChatRunStatus>();
        var runs = Enumerable.Range(0, 560).Select(i => new AiChatRunEntity
        {
            Id = Guid.NewGuid(), MessageId = Guid.NewGuid(), Status = (int)states[i % states.Length],
            CreatedAtUtc = DateTimeOffset.UnixEpoch.AddTicks(i % 2)
        }).ToArray();
        context.AiChatRuns.AddRange(runs);
        await context.SaveChangesAsync();
        var expected = (await new SqliteAiConversationStore(context).ListChatRunsAsync())
            .Where(run => !run.IsTerminal).OrderBy(run => run.CreatedAtUtc).ThenBy(run => run.Id)
            .Select(run => run.Id).ToArray();
        context.AiChatRuns.Add(new AiChatRunEntity { Id = Guid.NewGuid(), MessageId = Guid.NewGuid(), Status = 999 });
        await context.SaveChangesAsync();
        Assert.Equal(expected, await Recover(context));
    }

    [Fact]
    public async Task CancellationDisposesTheReaderAndPermitsAnotherRead()
    {
        using var context = Open();
        await context.Database.ExecuteSqlRawAsync(SqliteAiChatRunRecovery.CreateIndexSql);
        var run = new AiChatRunEntity { Id = Guid.NewGuid(), MessageId = Guid.NewGuid() };
        context.AiChatRuns.Add(run);
        await context.SaveChangesAsync();
        using var stop = new CancellationTokenSource();
        await using (var reader = new SqliteAiChatRunRecovery(context).ReadIdsAsync(stop.Token).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        }
        Assert.Equal(run.Id, Assert.Single(await Recover(context)));
    }

    [Fact]
    public async Task SparseRecoveryUsesTheOrderedIndexAndMatchesHistoricalIds()
    {
        using var context = Open();
        await SeedHistory(context);
        var watch = Stopwatch.StartNew();
        await context.Database.ExecuteSqlRawAsync(SqliteAiChatRunRecovery.CreateIndexSql);
        output.WriteLine($"One-time index creation {watch.Elapsed.TotalMilliseconds:F2} ms");
        await context.Database.ExecuteSqlRawAsync(SqliteAiChatRunRecovery.CreateIndexSql);
        using var explain = (SqliteCommand)context.Database.GetDbConnection().CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + SqliteAiChatRunRecovery.PageSql;
        explain.Parameters.AddWithValue("$created", "");
        explain.Parameters.AddWithValue("$id", "");
        using (var reader = explain.ExecuteReader())
        {
            Assert.True(reader.Read());
            var plan = reader.GetString(3);
            output.WriteLine(plan);
            Assert.Contains("IX_ai_chat_runs_Recovery", plan);
            Assert.False(reader.Read());
        }

        var store = new SqliteAiConversationStore(context);
        async Task<Guid[]> Before() => (await store.ListChatRunsAsync())
            .Where(run => !run.IsTerminal).OrderBy(run => run.CreatedAtUtc).Select(run => run.Id).ToArray();
        await Before();
        await Recover(context);
        for (var trial = 0; trial < 5; trial++)
        {
            var baseline = await Measure("Before", Before);
            var actual = await Measure("After", () => Recover(context));
            Assert.Equal(10, actual.Length);
            Assert.Equal(baseline.Order(), actual);
        }
    }

    private static async Task SeedHistory(LinuxMadeSaneDbContext context)
    {
        await context.Database.ExecuteSqlRawAsync("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<100010)
            INSERT INTO ai_chat_runs (Id, ThreadId, MessageId, Status, Step, StatusSummary,
                ProviderAttemptCount, CurrentProviderResponseId, PendingAssistantOutputsJson,
                PendingToolCallsJson, LastError, CancellationRequested, CreatedAtUtc, UpdatedAtUtc)
            SELECT printf('00000000-0000-0000-0000-%012d',i), '00000000-0000-0000-0000-000000000000',
                printf('10000000-0000-0000-0000-%012d',i),
                CASE WHEN i%10001=0 THEN 0 ELSE 3 END, 0, '', 0, '', '', '', '', 0,
                '2026-01-01 00:00:00+00:00', '2026-01-01 00:00:00+00:00' FROM n;
            """);
    }

    [Fact]
    public async Task OnDiskRecoveryKeepsOneSnapshotAcrossPagesWhileNewRunsArrive()
    {
        var directory = Directory.CreateTempSubdirectory("lms-chat-");
        try
        {
            var path = Path.Combine(directory.FullName, "history.db");
            using (var seed = Open(path))
            {
                await seed.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
                await SeedHistory(seed);
            }
            using (var upgrade = Open(path))
            {
                using var command = upgrade.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()";
                long Size() => Convert.ToInt64(command.ExecuteScalar());
                var before = Size();
                var timer = Stopwatch.StartNew();
                await upgrade.Database.ExecuteSqlRawAsync(SqliteAiChatRunRecovery.CreateIndexSql);
                timer.Stop();
                output.WriteLine($"On disk: index {timer.Elapsed.TotalMilliseconds:F2} ms, logical growth {Size()-before} bytes");
            }

            using var reader = Open(path);
            using var writer = Open(path);
            Assert.Equal(10, (await Recover(reader)).Length);
            await writer.Database.ExecuteSqlRawAsync("UPDATE ai_chat_runs SET Status=0 WHERE Id < '00000000-0000-0000-0000-000000000301'");
            var expected = await Recover(reader);
            // Ensure the new ID falls on a later page, after the first 128 keys.
            Assert.True(expected.Length > 128);
            var seen = new List<Guid>();
            var added = new AiChatRunEntity
            {
                Id = Guid.NewGuid(), MessageId = Guid.NewGuid(), CreatedAtUtc = DateTimeOffset.UnixEpoch.AddYears(60)
            };
            await foreach (var id in new SqliteAiChatRunRecovery(reader).ReadIdsAsync(default))
            {
                seen.Add(id);
                if (seen.Count != 1) continue;
                writer.AiChatRuns.Add(added);
                await writer.SaveChangesAsync();
            }
            Assert.Equal(expected, seen);
            Assert.Equal(expected.Append(added.Id), await Recover(reader));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task<Guid[]> Measure(string name, Func<Task<Guid[]>> collect)
    {
        var timer = Stopwatch.StartNew();
        long start = GC.GetTotalAllocatedBytes(precise: true);
        var result = await collect();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - start;
        output.WriteLine($"{name}: {timer.Elapsed.TotalMilliseconds:F3} ms, {allocated} bytes allocated");
        return result;
    }
}
