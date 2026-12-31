// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Collections.Concurrent;
using System.Linq;

using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

public sealed class FileBrowserWorkspaceRegistry
{
    private readonly ConcurrentDictionary<string, FileBrowserWorkspaceState> workspaces = new(StringComparer.Ordinal);

    public FileBrowserWorkspaceState GetOrCreate(string workspaceId) =>
        workspaces.GetOrAdd(workspaceId, _ => new FileBrowserWorkspaceState());

    public event Action<Guid, string>? FolderSizesInvalidated;
    public event Action<Guid, bool>? AutoCalculateFolderSizesChanged;

    public void NotifyAutoCalculateFolderSizesChanged(Guid userId, bool enabled) =>
        AutoCalculateFolderSizesChanged?.Invoke(userId, enabled);

    // Edits in another pane or a queued job may complete after the originating browser has closed.
    // Share invalidations only. Totals stay in their original workspace and security context.
    public void InvalidateFolderSizes(Guid hostId, string path)
    {
        foreach (var workspace in workspaces.Values)
            workspace.InvalidateFolderSizes(hostId, path);
        FolderSizesInvalidated?.Invoke(hostId, path);
    }

    public FileBrowserWorkspaceLookupResult? FindDetachedBrowser(Guid browserId)
    {
        foreach (var entry in workspaces)
        {
            var state = entry.Value.GetDetachedBrowser(browserId);
            if (state is not null)
            {
                return new FileBrowserWorkspaceLookupResult(entry.Key, entry.Value, state, null);
            }
        }

        return null;
    }

    public FileBrowserWorkspaceLookupResult? FindDetachedSearch(Guid searchId)
    {
        foreach (var entry in workspaces)
        {
            var state = entry.Value.GetDetachedSearch(searchId);
            if (state is not null)
            {
                return new FileBrowserWorkspaceLookupResult(entry.Key, entry.Value, null, state);
            }
        }

        return null;
    }
}

public sealed record FileBrowserWorkspaceLookupResult(
    string WorkspaceId,
    FileBrowserWorkspaceState Workspace,
    DetachedFileBrowserState? BrowserState,
    DetachedFileSearchState? SearchState);

public sealed class FileBrowserWorkspaceState
{
    private const int FolderSizeCapacity = 8192;
    private static readonly TimeSpan FolderSizeLifetime = TimeSpan.FromMinutes(5);
    private sealed record FolderSize(FolderSizeResult Result, DateTimeOffset Expires, DateTimeOffset? Modified, int? ListingStamp)
    {
        public bool Matches(DateTimeOffset now, DateTimeOffset? modified) =>
            Expires > now && (modified is null || Modified is null || modified == Modified);
    }
    private readonly TimeProvider clock;

    public FileBrowserWorkspaceState() : this(TimeProvider.System) { }
    internal FileBrowserWorkspaceState(TimeProvider clock) => this.clock = clock;

    private readonly Dictionary<Guid, DetachedFileBrowserState> detachedBrowsers = [];
    private readonly Dictionary<Guid, DetachedFileSearchState> detachedSearches = [];
    private readonly Dictionary<FileBrowserFolderSizeCacheKey, FolderSize> folderSizes = [];
    private readonly Dictionary<Guid, long> folderSizeCacheVersions = [];
    private readonly object syncRoot = new();

    // One snapshot per mounted pane. Successful writes (including eviction)
    // must refresh readers without invalidating in-flight calculations.
    private long sizeRevision;
    internal sealed record PaneSizes(FileBrowserWorkspaceState Owner, Guid Host, string User, bool Ssh,
        bool Sudo, IReadOnlyList<SftpItem> Listing, long Revision, DateTimeOffset Expires,
        IReadOnlyDictionary<string, FolderSizeResult> Results);

    internal PaneSizes GetPaneSizes(Guid hostId, string username, bool useSshTransport, bool useSudo,
        IReadOnlyList<SftpItem> listing, PaneSizes? previous = null)
    {
        lock (syncRoot)
        {
            var now = clock.GetUtcNow();
            if (previous is not null && previous.Owner == this && previous.Revision == sizeRevision &&
                previous.Host == hostId && previous.User == username && previous.Ssh == useSshTransport &&
                previous.Sudo == useSudo && ReferenceEquals(previous.Listing, listing) && previous.Expires > now)
                return previous;

            var sizes = new Dictionary<string, FolderSizeResult>(StringComparer.Ordinal);
            var expires = DateTimeOffset.MaxValue;
            if (folderSizes.Count != 0)
            {
                foreach (var item in listing)
                {
                    if (item.ItemType != Core.Enums.SftpItemType.Folder) continue;
                    var key = BuildFolderSizeCacheKey(hostId, item.FullPath, username, useSshTransport, useSudo);
                    if (!folderSizes.TryGetValue(key, out var size) || !size.Matches(now, item.LastModifiedUtc)) continue;
                    sizes[key.Path] = size.Result;
                    if (size.Expires < expires) expires = size.Expires;
                }
            }
            return new(this, hostId, username, useSshTransport, useSudo, listing, sizeRevision, expires, sizes);
        }
    }

    public IReadOnlyDictionary<string, FolderSizeResult> GetFolderSizeResults(
        Guid hostId,
        string username,
        bool useSshTransport,
        bool useSudo,
        IReadOnlyList<SftpItem>? listing = null)
    {
        if (listing is not null)
            return GetPaneSizes(hostId, username, useSshTransport, useSudo, listing).Results;
        lock (syncRoot)
        {
            var now = clock.GetUtcNow();
            return folderSizes
                .Where(entry =>
                    entry.Value.Expires > now && entry.Key.HostId == hostId &&
                    string.Equals(entry.Key.Username, username.Trim(), StringComparison.Ordinal) &&
                    entry.Key.UseSshTransport == useSshTransport &&
                    entry.Key.UseSudo == useSudo)
                .ToDictionary(entry => entry.Key.Path, entry => entry.Value.Result, StringComparer.Ordinal);
        }
    }

    public IReadOnlyDictionary<string, long> GetFolderSizes(Guid hostId, string username, bool useSshTransport,
        bool useSudo, IReadOnlyList<SftpItem>? listing = null) =>
        GetFolderSizeResults(hostId, username, useSshTransport, useSudo, listing)
            .Where(pair => pair.Value.Problem is null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Bytes, StringComparer.Ordinal);

    // A partial result is displayable, but cannot count as an exact cache hit.
    public bool TryGetFolderSize(
        Guid hostId,
        string path,
        string username,
        bool useSshTransport,
        bool useSudo,
        out long sizeBytes,
        DateTimeOffset? modified = null)
    {
        lock (syncRoot)
        {
            var key = BuildFolderSizeCacheKey(hostId, path, username, useSshTransport, useSudo);
            if (folderSizes.TryGetValue(key, out var size) && size.Result.Problem is null &&
                size.Matches(clock.GetUtcNow(), modified))
            {
                sizeBytes = size.Result.Bytes;
                return true;
            }
            sizeBytes = 0;
            return false;
        }
    }

    // Compare only the listing we already fetched. This also detects files edited in place
    // even when the directory timestamp was unchanged. Never recurse just to validate a hit.
    public void ObserveListing(Guid hostId, string path, string username, bool useSshTransport, bool useSudo,
        IReadOnlyList<SftpItem> items)
    {
        lock (syncRoot)
        {
            if (folderSizes.Count == 0) return;
            var key = BuildFolderSizeCacheKey(hostId, path, username, useSshTransport, useSudo);
            if (folderSizes.TryGetValue(key, out var parent) && parent.ListingStamp is int stamp &&
                stamp != FolderSizeCalculator.ListingStamp(items))
                InvalidateFolderSizes(hostId, path);

            foreach (var item in items)
            {
                if (item.ItemType != Core.Enums.SftpItemType.Folder || item.LastModifiedUtc is null) continue;
                if (folderSizes.TryGetValue(key with { Path = NormalizeCachePath(item.FullPath) }, out var size) &&
                    size.Modified is not null && size.Modified != item.LastModifiedUtc)
                    InvalidateFolderSizes(hostId, item.FullPath);
            }
        }
    }

    public long GetFolderSizeCacheVersion(Guid hostId)
    {
        lock (syncRoot)
        {
            folderSizeCacheVersions.TryAdd(hostId, 0);
            return folderSizeCacheVersions[hostId];
        }
    }

    public bool TrySetFolderSize(
        Guid hostId,
        string path,
        string username,
        bool useSshTransport,
        bool useSudo,
        long sizeBytes,
        long expectedCacheVersion,
        DateTimeOffset? modified = null,
        int? listingStamp = null,
        FolderSizeProblem? problem = null)
    {
        lock (syncRoot)
        {
            if (folderSizeCacheVersions.GetValueOrDefault(hostId) != expectedCacheVersion)
            {
                return false;
            }

            var now = clock.GetUtcNow();
            if (folderSizes.Count >= FolderSizeCapacity)
            {
                foreach (var entry in folderSizes.OrderBy(pair => pair.Value.Expires).Take(FolderSizeCapacity / 8).ToArray())
                    folderSizes.Remove(entry.Key);
            }
            folderSizes[BuildFolderSizeCacheKey(hostId, path, username, useSshTransport, useSudo)] =
                new(new(Math.Max(0, sizeBytes), problem), now + FolderSizeLifetime, modified, listingStamp);
            sizeRevision++;
            return true;
        }
    }

    public int InvalidateFolderSizes(Guid hostId, string affectedDirectoryPath)
    {
        lock (syncRoot)
        {
            if (folderSizes.Count == 0 && !folderSizeCacheVersions.ContainsKey(hostId)) return 0;
            var affectedPath = NormalizeCachePath(affectedDirectoryPath);
            var keys = folderSizes.Keys
                .Where(key => key.HostId == hostId && PathsOverlap(key.Path, affectedPath))
                .ToArray();
            foreach (var key in keys)
            {
                folderSizes.Remove(key);
            }

            folderSizeCacheVersions[hostId] = folderSizeCacheVersions.GetValueOrDefault(hostId) + 1;
            if (keys.Length != 0) sizeRevision++;
            return keys.Length;
        }
    }

    private static FileBrowserFolderSizeCacheKey BuildFolderSizeCacheKey(
        Guid hostId,
        string path,
        string username,
        bool useSshTransport,
        bool useSudo) =>
        new(hostId, NormalizeCachePath(path), username.Trim(), useSshTransport, useSudo);

    internal static bool PathsOverlap(string first, string second) =>
        IsSameOrNestedPath(first, second) || IsSameOrNestedPath(second, first);

    private static bool IsSameOrNestedPath(string candidate, string parent) =>
        string.Equals(candidate, parent, StringComparison.Ordinal) ||
        parent == "/" || (parent == "." && !candidate.StartsWith('/')) ||
        candidate.StartsWith(parent + "/", StringComparison.Ordinal);

    private static string NormalizeCachePath(string path) => FileBrowserPath.Normalize(path);

    public DetachedFileBrowserState CreateDetachedBrowser(DetachedFileBrowserSnapshot snapshot)
    {
        lock (syncRoot)
        {
            var now = DateTimeOffset.UtcNow;
            var state = new DetachedFileBrowserState(
                Guid.NewGuid(),
                snapshot.HostId,
                snapshot.CurrentPath,
                snapshot.SelectedPath,
                snapshot.Username,
                snapshot.SecretHandle,
                snapshot.PreferStoredCredentials,
                snapshot.ConnectionProfileKey,
                snapshot.ConnectionProfileName,
                snapshot.PreviewOpen,
                snapshot.PreviewFocused,
                snapshot.PreviewDock,
                snapshot.PreviewPanelSizePx,
                snapshot.FoldersPaneCollapsed,
                now,
                now,
                snapshot.SudoEnabled);

            detachedBrowsers[state.BrowserId] = state;
            return state;
        }
    }

    public DetachedFileBrowserState? GetDetachedBrowser(Guid browserId)
    {
        lock (syncRoot)
        {
            detachedBrowsers.TryGetValue(browserId, out var state);
            return state;
        }
    }

    public bool UpdateDetachedBrowser(Guid browserId, DetachedFileBrowserSnapshot snapshot)
    {
        lock (syncRoot)
        {
            if (!detachedBrowsers.TryGetValue(browserId, out var existing))
            {
                return false;
            }

            detachedBrowsers[browserId] = existing with
            {
                HostId = snapshot.HostId,
                CurrentPath = snapshot.CurrentPath,
                SelectedPath = snapshot.SelectedPath,
                Username = snapshot.Username,
                SecretHandle = snapshot.SecretHandle,
                PreferStoredCredentials = snapshot.PreferStoredCredentials,
                ConnectionProfileKey = snapshot.ConnectionProfileKey,
                ConnectionProfileName = snapshot.ConnectionProfileName,
                PreviewOpen = snapshot.PreviewOpen,
                PreviewFocused = snapshot.PreviewFocused,
                PreviewDock = snapshot.PreviewDock,
                PreviewPanelSizePx = snapshot.PreviewPanelSizePx,
                FoldersPaneCollapsed = snapshot.FoldersPaneCollapsed,
                SudoEnabled = snapshot.SudoEnabled,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            return true;
        }
    }

    public bool RemoveDetachedBrowser(Guid browserId)
    {
        lock (syncRoot)
        {
            return detachedBrowsers.Remove(browserId);
        }
    }

    public DetachedFileSearchState CreateDetachedSearch(DetachedFileSearchSnapshot snapshot)
    {
        lock (syncRoot)
        {
            var now = DateTimeOffset.UtcNow;
            var state = new DetachedFileSearchState(
                Guid.NewGuid(),
                snapshot.HostId,
                snapshot.RootPath,
                snapshot.Username,
                snapshot.SecretHandle,
                snapshot.PreferStoredCredentials,
                snapshot.ConnectionProfileKey,
                snapshot.ConnectionProfileName,
                snapshot.PathSuggestions,
                now,
                now,
                snapshot.SudoEnabled);

            detachedSearches[state.SearchId] = state;
            return state;
        }
    }

    public DetachedFileSearchState? GetDetachedSearch(Guid searchId)
    {
        lock (syncRoot)
        {
            detachedSearches.TryGetValue(searchId, out var state);
            return state;
        }
    }

    public bool UpdateDetachedSearch(Guid searchId, DetachedFileSearchSnapshot snapshot)
    {
        lock (syncRoot)
        {
            if (!detachedSearches.TryGetValue(searchId, out var existing))
            {
                return false;
            }

            detachedSearches[searchId] = existing with
            {
                HostId = snapshot.HostId,
                RootPath = snapshot.RootPath,
                Username = snapshot.Username,
                SecretHandle = snapshot.SecretHandle,
                PreferStoredCredentials = snapshot.PreferStoredCredentials,
                ConnectionProfileKey = snapshot.ConnectionProfileKey,
                ConnectionProfileName = snapshot.ConnectionProfileName,
                PathSuggestions = snapshot.PathSuggestions,
                SudoEnabled = snapshot.SudoEnabled,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            return true;
        }
    }

    public bool RemoveDetachedSearch(Guid searchId)
    {
        lock (syncRoot)
        {
            return detachedSearches.Remove(searchId);
        }
    }

    public FileBrowserClipboardState SetClipboard(FileBrowserClipboardSnapshot snapshot)
    {
        lock (syncRoot)
        {
            var items = snapshot.Items
                .Select(item => new FileBrowserClipboardItemState(item.SourcePath, item.DisplayName, item.IsDirectory, item.SizeBytes) { ListedItem = item.ListedItem })
                .ToArray();

            Clipboard = new FileBrowserClipboardState(
                snapshot.Operation,
                snapshot.Host,
                items,
                snapshot.Username,
                snapshot.SecretHandle,
                snapshot.PreferStoredCredentials,
                snapshot.UseSshTransport,
                DateTimeOffset.UtcNow,
                snapshot.UseSudo);

            return Clipboard;
        }
    }

    public void ClearClipboard()
    {
        lock (syncRoot)
        {
            Clipboard = null;
        }
    }

    public FileBrowserClipboardState? Clipboard { get; private set; }
}

public sealed record FileBrowserFolderSizeCacheKey(
    Guid HostId,
    string Path,
    string Username,
    bool UseSshTransport,
    bool UseSudo);

public sealed record DetachedFileBrowserSnapshot(
    Guid HostId,
    string CurrentPath,
    string SelectedPath,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    string ConnectionProfileKey,
    string ConnectionProfileName,
    bool PreviewOpen,
    bool PreviewFocused,
    FileBrowserPreviewDock PreviewDock,
    int PreviewPanelSizePx,
    bool FoldersPaneCollapsed,
    bool SudoEnabled = false);

public sealed record DetachedFileBrowserState(
    Guid BrowserId,
    Guid HostId,
    string CurrentPath,
    string SelectedPath,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    string ConnectionProfileKey,
    string ConnectionProfileName,
    bool PreviewOpen,
    bool PreviewFocused,
    FileBrowserPreviewDock PreviewDock,
    int PreviewPanelSizePx,
    bool FoldersPaneCollapsed,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool SudoEnabled = false);

public sealed record DetachedFileSearchSnapshot(
    Guid HostId,
    string RootPath,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    string ConnectionProfileKey,
    string ConnectionProfileName,
    IReadOnlyList<string> PathSuggestions,
    bool SudoEnabled = false);

public sealed record DetachedFileSearchState(
    Guid SearchId,
    Guid HostId,
    string RootPath,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    string ConnectionProfileKey,
    string ConnectionProfileName,
    IReadOnlyList<string> PathSuggestions,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool SudoEnabled = false);

public enum FileBrowserPreviewDock
{
    Right = 0,
    Bottom = 1
}

public enum FileBrowserClipboardOperation
{
    Copy = 0,
    Cut = 1
}

public sealed record FileBrowserClipboardItemSnapshot(
    string SourcePath,
    string DisplayName,
    bool IsDirectory,
    long? SizeBytes = null)
{
    public SftpItem? ListedItem { get; init; }
}

public sealed record FileBrowserClipboardSnapshot(
    FileBrowserClipboardOperation Operation,
    ManagedHost Host,
    IReadOnlyList<FileBrowserClipboardItemSnapshot> Items,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    bool UseSshTransport,
    bool UseSudo = false);

public sealed record FileBrowserClipboardItemState(
    string SourcePath,
    string DisplayName,
    bool IsDirectory,
    long? SizeBytes = null)
{
    public SftpItem? ListedItem { get; init; }
}

public sealed record FileBrowserClipboardState(
    FileBrowserClipboardOperation Operation,
    ManagedHost Host,
    IReadOnlyList<FileBrowserClipboardItemState> Items,
    string Username,
    Guid? SecretHandle,
    bool PreferStoredCredentials,
    bool UseSshTransport,
    DateTimeOffset CapturedAtUtc,
    bool UseSudo = false)
{
    public Guid HostId => Host.Id;
    public string HostName => Host.Name;
    public int ItemCount => Items.Count;
    public string DisplayName => ItemCount == 1 ? Items[0].DisplayName : $"{ItemCount} items";
    public string SourcePath => ItemCount == 1 ? Items[0].SourcePath : $"{ItemCount} items";
    public bool IsDirectory => ItemCount == 1 && Items[0].IsDirectory;
}
