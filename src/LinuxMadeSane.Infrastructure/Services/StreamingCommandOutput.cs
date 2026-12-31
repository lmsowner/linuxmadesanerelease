// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

internal readonly record struct CapturedOutput(string Text, bool Truncated);

internal static class StreamingCommandOutput
{
    internal const int MaxLineBytes = 64 * 1024;
    internal const int MaxTailBytes = 256 * 1024;
    private const int MaxLines = 4096;
    private const string Oversized = "[Oversized log line omitted]";
    private const string Earlier = "[Earlier output omitted]";

    public static async Task<CapturedOutput> ReadAsync(StreamReader reader, bool isError,
        Action<LinuxCommandOutput> onOutput, CancellationToken token)
    {
        var tail = new Queue<(string Line, int Bytes)>();
        var line = new StringBuilder();
        int retained = 0;
        bool oversized = false, omitted = false, evicted = false, afterCr = false;

        void Emit()
        {
            token.ThrowIfCancellationRequested();
            var text = oversized ? Oversized : line.ToString();
            int bytes = Encoding.UTF8.GetByteCount(text);
            if (oversized || bytes > MaxLineBytes)
            {
                omitted = true;
                text = Oversized;
                bytes = Oversized.Length;
            }
            // Deliver whole records synchronously. A slow consumer applies backpressure to the pipe.
            onOutput(new LinuxCommandOutput(text, isError, DateTimeOffset.UtcNow));
            bytes += Environment.NewLine.Length;
            while (tail.Count >= MaxLines || retained + bytes > MaxTailBytes - Earlier.Length - Environment.NewLine.Length)
            {
                retained -= tail.Dequeue().Bytes;
                evicted = true;
            }
            tail.Enqueue((text, bytes));
            retained += bytes;
            line.Clear();
            oversized = false;
        }

        // Never call ReadLine on an untrusted stream. Drain an oversized record through its
        // delimiter without exposing a prefix or suffix to a structured callback.
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            int start = 0;
            while (start < count)
            {
                if (afterCr)
                {
                    afterCr = false;
                    if (buffer[start] == '\n') { start++; continue; }
                }

                int length = buffer.AsSpan(start, count - start).IndexOfAny('\r', '\n');
                if (length < 0) length = count - start;
                if (line.Length + length > MaxLineBytes) oversized = true;
                if (!oversized) line.Append(buffer, start, length);
                start += length;
                if (start == count) break;
                afterCr = buffer[start++] == '\r';
                Emit();
            }
        }
        if (oversized || line.Length > 0) Emit();

        var result = new StringBuilder();
        if (evicted) result.AppendLine(Earlier);
        foreach (var item in tail) result.AppendLine(item.Line);
        return new CapturedOutput(result.ToString(), evicted || omitted);
    }
}
