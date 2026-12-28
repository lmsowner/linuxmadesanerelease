// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Services;

namespace LinuxMadeSane.Web.Components.Ui;

// This view borrows the two live workspaces. Credentials, root restrictions,
// file access, confirmations and the action queue stay in the host workspace.
public partial class HostFileBrowserWorkspace
{
    internal event Action? CommanderChanged;
    private bool commanderPreview, commanderViewOnly;
    private SftpItem? beforeCommanderPreview;

    internal bool CommanderOverlay => commanderPreview || showCreateFolderModal || showDeleteConfirmModal ||
        showRenameItemModal || showOwnershipPermissionsModal || showFileSearchDialog;
    internal bool CommanderReady => canBrowse && browser is not null && !isBusy && !CommanderOverlay &&
        !previewPanelOpen && !previewIsSaving && !HasUnsavedPreviewChanges && !IsFilePicker && !EditorOnly;
    internal bool CommanderCanGoUp => currentPath != "/" && (!HasScopedRoot || currentPath != EffectiveRootPath);
    internal IReadOnlyList<SftpItem> CommanderItems => items;
    internal IReadOnlyDictionary<string, FolderSizeResult> CommanderSizes => CachedFolderSizes;
    internal bool CommanderSizing(SftpItem item) => loadingFolderSizePaths.Contains(item.FullPath);
    internal string CommanderStatus => isBusy ? browseBusyMessage : errorMessage.Length > 0 ? errorMessage : operationMessage;
    internal IEnumerable<FileBrowserShortcut> CommanderFavourites =>
        fileBrowserShortcuts.Where(s => s.ManagedHostId == BrowsedHostId && ResolveBrowserPath(s.TargetPath) == s.TargetPath);

    internal async Task CommanderActionAsync(string action, SftpItem? cursor, SftpItem[] targets, string? path = null)
    {
        if (!CommanderReady) return;
        if (cursor is not null && !items.Contains(cursor) || targets.Except(items).Any())
            throw new InvalidOperationException("The folder changed. Select the entries again.");
        DismissContextMenu();
        ClearOperationMessage();
        try
        {
            switch (action)
            {
                case "up" when CommanderCanGoUp: await GoUpAsync(); break;
                case "cd" when !string.IsNullOrEmpty(path): await NavigateToPathAsync(ResolveAddressInputPath(path)); break;
                case "home": await OpenHomeAsync(); break;
                case "refresh": await RefreshCurrentPathAsync(); break;
                case "new": await CreateFolderInCurrentPathAsync(); break;
                case "rename" when cursor is not null: await OpenRenameItemDialogAsync(cursor); break;
                case "delete" when targets.Length > 0: await DeleteItemsAsync(targets, currentPath); break;
                case "size" when cursor is { ItemType: SftpItemType.Folder, LinkTarget.Length: 0 }:
                    if (CommanderSizing(cursor)) await CancelFolderSizeAsync(cursor);
                    else await CalculateFolderSizeAsync(cursor);
                    break;
                case "open" when cursor?.ItemType == SftpItemType.Folder:
                    await NavigateToPathAsync(cursor.FullPath);
                    break;
                case "open" or "view" or "edit" when cursor is { ItemType: not SftpItemType.Folder }:
                    beforeCommanderPreview = selectedItem;
                    commanderPreview = true;
                    commanderViewOnly = action != "edit";
                    previewPanelFocused = true;
                    selectedItem = cursor;
                    CancelFolderSizeWork();
                    try { await LoadPreviewAsync(cursor, preservePanelState: false); }
                    catch { await ClosePreviewPanelAsync(); throw; }
                    break;
            }
        }
        finally { await InvokeAsync(StateHasChanged); }
    }

    private void EndCommanderPreview()
    {
        commanderViewOnly = commanderPreview = false;
        ResetPreviewState(keepPanelOpen: false);
        selectedItem = beforeCommanderPreview;
        beforeCommanderPreview = null;
    }

    internal Guid QueueCommanderTransfer(HostFileBrowserWorkspace destination, bool move, SftpItem[] targets)
    {
        if (!CommanderReady || !destination.CommanderReady || targets.Except(items).Any())
            throw new InvalidOperationException("The selection changed. Check both panes and try again.");
        return QueueItemsTo(destination, move, targets);
    }
}
