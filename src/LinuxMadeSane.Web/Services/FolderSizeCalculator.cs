// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Diagnostics;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

public sealed record FolderSizeProblem(int Skipped, string Path, string Reason)
{
    public string Description => Skipped == 1
        ? $"Skipped “{Path}”. {Reason}"
        : $"Skipped {Skipped:N0} entries. Last skipped “{Path}”. {Reason}";
}

public sealed record FolderSizeResult(long Bytes, FolderSizeProblem? Problem = null)
{
    public string Summary => Bytes > 0
        ? $"Partial size · {SystemInfoValueFormatter.FormatDriveSize(Bytes)} counted"
        : "Incomplete size · no bytes could be confirmed";
}

internal static class FolderSizeCalculator
{
    // Listings can arrive in different orders from different filesystems.
    internal static int ListingStamp(IReadOnlyList<SftpItem> items, CancellationToken token = default)
    {
        var stamp = items.Count;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            stamp ^= HashCode.Combine(item.Name, item.ItemType, item.SizeBytes, item.LastModifiedUtc, item.LinkTarget, item.SizeUnavailable);
        }
        return stamp;
    }

    // Finish a directory only after its children. A completed subtree can be reused when
    // navigating into it, even if a sibling fails or the rest of the scan is cancelled.
    internal static async Task<FolderSizeResult> MeasureAsync(
        SftpItem root,
        Func<string, CancellationToken, Task<IReadOnlyList<SftpItem>>> list,
        CancellationToken token,
        Func<SftpItem, long?>? lookup = null,
        Action<SftpItem, FolderSizeResult, int?>? completed = null,
        Func<long, Task>? progress = null,
        string? scopedRoot = null)
    {
        // Snapshot the failure count on entry. Only a failed subtree and its
        // ancestors are incomplete. Healthy siblings remain reusable on retry.
        var pending = new Stack<(SftpItem Folder, long? Start, int Stamp, int Skipped)>();
        pending.Push((root, null, 0, 0));
        int skipped = 0;
        string lastPath = "", reason = "";
        FolderSizeResult Result(long bytes, int before) =>
            new(bytes, before == skipped ? null : new(skipped - before, lastPath, reason));

        void Skip(string path, string message)
        {
            skipped++;
            lastPath = path;
            reason = message;
        }

        var timer = Stopwatch.StartNew();
        long total = 0;
        var reported = false;
        while (pending.TryPop(out var entry))
        {
            token.ThrowIfCancellationRequested();
            if (entry.Start is long start)
            {
                completed?.Invoke(entry.Folder, Result(total - start, entry.Skipped), entry.Stamp);
                continue;
            }
            if (lookup?.Invoke(entry.Folder) is long cached)
            {
                total = checked(total + cached);
                continue;
            }

            IReadOnlyList<SftpItem> children;
            try
            {
                children = await list(entry.Folder.FullPath, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                token.ThrowIfCancellationRequested();
                Skip(entry.Folder.FullPath, DescribeFailure(error));
                completed?.Invoke(entry.Folder, Result(0, skipped - 1), null);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (completed is not null)
                pending.Push((entry.Folder, total, ListingStamp(children, token), skipped));

            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                if (child.Name is "." or ".." || !string.IsNullOrEmpty(child.LinkTarget)) continue;
                if (child.SizeUnavailable)
                {
                    Skip(child.FullPath, "Could not read the entry details.");
                }
                else if (child.ItemType == SftpItemType.Folder)
                {
                    if (scopedRoot is not null && !Path.GetFullPath(child.FullPath)
                            .StartsWith(scopedRoot.TrimEnd('/') + "/", StringComparison.Ordinal))
                        throw new IOException("A folder is outside the selected root.");
                    pending.Push((child, null, 0, 0));
                }
                else if (child.ItemType == SftpItemType.File)
                {
                    total = checked(total + Math.Max(0, child.SizeBytes));
                }

                if (progress is not null && timer.ElapsedMilliseconds >= 150)
                {
                    await progress(total).ConfigureAwait(false);
                    reported = true;
                    timer.Restart();
                }
            }
            if (!reported && total > 0 && progress is not null && pending.TryPeek(out var next) && next.Start is null)
            {
                await progress(total).ConfigureAwait(false);
                reported = true;
                timer.Restart();
            }
        }
        token.ThrowIfCancellationRequested();
        return Result(total, 0);
    }

    // The sudo helper can return Python stderr. Keep command text, tracebacks
    // and credentials out of notices and cached tooltips.
    internal static string DescribeFailure(Exception error)
    {
        bool Contains(string text) => error.Message.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (error is UnauthorizedAccessException || Contains("Permission denied") || Contains("PermissionError") ||
            Contains("Access is denied") || Contains("operation not permitted")) return "Access denied.";
        if (error is FileAccessPathNotFoundException or DirectoryNotFoundException or FileNotFoundException ||
            Contains("FileNotFoundError") || Contains("No such file or directory")) return "Path not found.";
        if (error is TimeoutException or OperationCanceledException || Contains("timed out")) return "The read timed out.";
        if (Contains("stale file handle")) return "The network share reported a stale file handle.";
        if (Contains("not a directory")) return "The path is no longer a folder.";
        if (Contains("connection") || Contains("network is unreachable")) return "Could not reach the file service.";
        if (error is IOException || Contains("input/output error")) return "The filesystem reported a read error.";
        return "LMS could not read this folder.";
    }
}
