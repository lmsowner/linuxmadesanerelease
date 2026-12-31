// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Persistence;

internal sealed class SqliteAiChatRunRecovery(LinuxMadeSaneDbContext context)
{
    // Persisted AiChatRunStatus values: Queued, Running, AwaitingApproval, CancellationRequested.
    // Unknown states from a newer version must not be dispatched by an older worker.
    private const string Pending = "Status IN (0, 1, 2, 5)";
    internal const string CreateIndexSql =
        "CREATE INDEX IF NOT EXISTS IX_ai_chat_runs_Recovery ON ai_chat_runs (CreatedAtUtc, Id) WHERE " + Pending;

    // Keep the exact SQLite text keys across pages. The writer uses UTC timestamps.
    internal const string PageSql =
        "SELECT CreatedAtUtc, Id FROM ai_chat_runs WHERE " + Pending +
        " AND (CreatedAtUtc, Id) > ($created, $id) ORDER BY CreatedAtUtc, Id LIMIT 128";

    public async IAsyncEnumerable<Guid> ReadIdsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            // Use one read snapshot across pages so newly submitted runs stay with the live queue.
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = PageSql;
            var created = command.Parameters.AddWithValue("$created", "");
            var id = command.Parameters.AddWithValue("$id", "");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!reader.HasRows) yield break;
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    created.Value = reader.GetString(0);
                    id.Value = reader.GetString(1);
                    yield return reader.GetGuid(1);
                }
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
