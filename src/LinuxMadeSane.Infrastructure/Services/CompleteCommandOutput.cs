// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Text;

namespace LinuxMadeSane.Infrastructure.Services;

// Machine-readable consumers must never receive a successful partial document.
// Drain both pipes through EOF even after overflow. Killing or replaying a mutation
// on account of its output size would make its outcome harder to determine.
internal static class CompleteCommandOutput
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const string Failure = "Command output exceeded 16 MiB on one channel. Output discarded. Check the operation before retrying.";

    internal static async Task<bool> CopyAsync(StreamReader reader, StringBuilder destination,
        bool normalizeLines, Action<string>? progress, CancellationToken token, int limit = MaxBytes)
    {
        var buffer = new char[4096];
        var remaining = limit;
        var carry = 0;
        bool previousCr = false, terminated = true;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(carry), token).ConfigureAwait(false);
            if (read == 0 && carry == 0) break;
            if (remaining < 0) continue;
            int length = read + carry;
            carry = read != 0 && char.IsHighSurrogate(buffer[length - 1]) ? 1 : 0;
            length -= carry;
            var chunk = buffer.AsSpan(0, length);
            remaining -= Encoding.UTF8.GetByteCount(chunk);
            if (remaining >= 0 && !chunk.IsEmpty)
            {
                if (normalizeLines)
                {
                    // Preserve ReadLineAsync + AppendLine, including CRLF across reads.
                    int start = previousCr && chunk[0] == '\n' ? 1 : 0;
                    previousCr = chunk[^1] == '\r';
                    terminated = previousCr || chunk[^1] == '\n';
                    while (start < length)
                    {
                        int offset = chunk[start..].IndexOfAny('\r', '\n');
                        if (offset < 0) { destination.Append(chunk[start..]); break; }
                        destination.Append(chunk.Slice(start, offset)).AppendLine();
                        start += offset + 1;
                        if (chunk[start - 1] == '\r' && start < length && chunk[start] == '\n') start++;
                    }
                }
                else
                {
                    destination.Append(chunk);
                    progress?.Invoke(chunk.ToString());
                }
            }
            if (carry != 0)
            {
                buffer[0] = buffer[length];
                if (remaining < 0) carry = 0;
            }
        }
        if (remaining < 0)
        {
            destination.Clear();
            return false;
        }
        if (normalizeLines && !terminated) destination.AppendLine();
        return true;
    }
}
