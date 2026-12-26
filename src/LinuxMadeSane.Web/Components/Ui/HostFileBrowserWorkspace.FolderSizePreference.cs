// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Web.Components.Ui;

public partial class HostFileBrowserWorkspace
{
    private Guid? folderSizePreferenceOwner;
    private bool autoCalculateFolderSizes;
    private bool folderSizePreferenceSaving;
    private string? folderSizePreferenceError;
    private long folderSizeRevision;

    private async Task LoadAutoFolderSizesAsync(Guid? owner)
    {
        if (owner == folderSizePreferenceOwner) return;
        folderSizePreferenceOwner = owner;
        autoCalculateFolderSizes = false;
        folderSizePreferenceError = null;
        folderSizePreferenceSaving = false;
        if (owner is not Guid id) return;

        try
        {
            var profile = await DisplayPreferences.GetAsync(id);
            if (folderSizePreferenceOwner == id && !folderSizeDisposed)
                autoCalculateFolderSizes = profile?.AutoCalculateFolderSizes == true;
        }
        catch (Exception error)
        {
            Logger.LogWarning(error, "Could not read the folder size preference");
            if (folderSizePreferenceOwner == id)
                folderSizePreferenceError = "Could not load automatic folder sizes. You can still use Get size.";
        }
    }

    private async Task SaveAutoFolderSizesAsync(bool enabled)
    {
        if (folderSizeDisposed || folderSizePreferenceSaving || folderSizePreferenceOwner is not Guid id) return;
        folderSizePreferenceError = null;
        folderSizePreferenceSaving = true;
        if (!enabled) CancelFolderSizeWork();
        try
        {
            await DisplayPreferences.SaveAutoCalculateFolderSizesAsync(id, enabled);
            FileBrowserWorkspaceRegistry.NotifyAutoCalculateFolderSizesChanged(id, enabled);
        }
        catch (Exception error)
        {
            Logger.LogWarning(error, "Could not save the folder size preference");
            if (folderSizePreferenceOwner == id)
                folderSizePreferenceError = "Could not save automatic folder sizes. Try again.";
        }
        finally
        {
            if (folderSizePreferenceOwner == id) folderSizePreferenceSaving = false;
        }
    }

    private void HandleAutoFolderSizesChanged(Guid owner, bool enabled)
    {
        _ = InvokeAsync(() =>
        {
            if (folderSizeDisposed || folderSizePreferenceOwner != owner) return;
            autoCalculateFolderSizes = enabled;
            folderSizePreferenceError = null;
            if (!enabled) CancelFolderSizeWork();
            StateHasChanged();
        });
    }
}
