// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace LinuxMadeSane.Web.Components.Ui;

public partial class FileBrowserExplorer
{
    private const int BatchPageSize = 1000;
    private ElementReference batchHost;
    private SftpItem[]? batchRows;
    private HashSet<string>? batchOriginal;
    private string? batchRevision;
    private string? batchMessage;
    private bool mountBatch;

    private bool CanBatchSelect => CanBrowse && !IsBusy && !IsDetailPanelFocused && !IsThumbnailView &&
        contentMatchPaths is null && MarqueeSelectionChanged.HasDelegate && VisibleItems.Length is > 0 and <= 100000;

    private bool BatchCurrent => CanBatchSelect && ReferenceEquals(batchRows, VisibleItems) &&
        batchOriginal!.SetEquals(SelectedPaths);

    private Task ToggleBatchAsync()
    {
        batchMessage = null;
        if (batchRows is not null) CloseBatch();
        else if (CanBatchSelect)
        {
            batchRows = VisibleItems;
            batchOriginal = new(SelectedPaths, StringComparer.Ordinal);
            batchRevision = Guid.NewGuid().ToString("N");
            mountBatch = true;
        }
        return Task.CompletedTask;
    }

    private void CloseBatch()
    {
        batchRows = null;
        batchOriginal = null;
        batchRevision = null;
        mountBatch = false;
    }

    private async Task SyncBatchAsync()
    {
        if (batchRows is null) return;
        if (!BatchCurrent)
        {
            CloseBatch();
            batchMessage = "The view changed. Reopen batch selection to start again.";
            StateHasChanged();
            return;
        }
        if (!mountBatch) return;
        mountBatch = false;
        var revision = batchRevision;
        try
        {
            await using var module = await JSRuntime.InvokeAsync<IJSObjectReference>("import", "./scripts/directory/selector.js?v=6");
            if (revision != batchRevision || !BatchCurrent) return;
            // An empty selection needs neither a listing walk nor an outbound bitmap.
            byte[] bits = [];
            if (SelectedPaths.Count != 0)
            {
                bits = new byte[(batchRows.Length + 7) / 8];
                for (var i = 0; i < batchRows.Length; i++)
                    if (IsItemSelected(batchRows[i])) bits[i >> 3] |= (byte)(1 << (i & 7));
            }
            await module.InvokeVoidAsync("mount", batchHost, detailPanelInteropReference, revision, batchRows.Length, bits);
        }
        catch (Exception e) when (e is JSException or OperationCanceledException or JSDisconnectedException)
        {
            if (revision != batchRevision) return;
            CloseBatch();
            batchMessage = "Batch selection unavailable. Use the standard list.";
            StateHasChanged();
        }
    }

    public sealed record BatchEntry(int Index, string Name, bool Folder);

    [JSInvokable]
    public BatchEntry[]? DirectoryPageV1(string revision, int page)
    {
        if (batchRows is null || revision != batchRevision || !BatchCurrent ||
            page < 0 || page > (batchRows.Length - 1) / BatchPageSize) return null;
        var offset = page * BatchPageSize;
        var result = new BatchEntry[Math.Min(BatchPageSize, batchRows.Length - offset)];
        for (var j = 0; j < result.Length; j++)
        {
            var row = batchRows[offset + j];
            result[j] = new(offset + j, row.Name, row.ItemType == SftpItemType.Folder);
        }
        return result;
    }

    // Indices are contiguous within a projection. Keep V1 for older browser assets.
    public sealed record BatchPage(int Offset, string[] Names, List<int> Folders);

    [JSInvokable]
    public BatchPage? DirectoryPageV2(string revision, int page)
    {
        if (batchRows is null || revision != batchRevision || !BatchCurrent ||
            page < 0 || page > (batchRows.Length - 1) / BatchPageSize) return null;
        var offset = page * BatchPageSize;
        var names = new string[Math.Min(BatchPageSize, batchRows.Length - offset)];
        List<int> folders = [];
        for (var j = 0; j < names.Length; j++)
        {
            var row = batchRows[offset + j];
            names[j] = row.Name;
            if (row.ItemType == SftpItemType.Folder) folders.Add(j);
        }
        return new(offset, names, folders);
    }

    // Selection only. Never accept host IDs, paths, privileges or commands on this channel.
    [JSInvokable]
    public async Task<bool> ApplyDirectoryV1(string revision, byte[]? bits)
    {
        if (batchRows is null || revision != batchRevision || !BatchCurrent ||
            bits is null || bits.Length != (batchRows.Length + 7) / 8 ||
            (batchRows.Length % 8 != 0 && bits[^1] >> (batchRows.Length % 8) != 0)) return false;
        var selected = batchOriginal!;
        var previouslyEmpty = selected.Count == 0;
        for (var i = 0; i < batchRows.Length; i++)
        {
            if (previouslyEmpty && (bits[i >> 3] & (1 << (i & 7))) == 0) continue;
            var path = NormalizePath(batchRows[i].FullPath);
            if ((bits[i >> 3] & (1 << (i & 7))) != 0) selected.Add(path);
            else selected.Remove(path);
        }
        CloseBatch();
        await MarqueeSelectionChanged.InvokeAsync(selected.ToArray());
        StateHasChanged();
        return true;
    }
}
