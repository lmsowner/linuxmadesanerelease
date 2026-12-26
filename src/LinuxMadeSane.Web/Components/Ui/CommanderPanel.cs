// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Services;

namespace LinuxMadeSane.Web.Components.Ui;

// A cursor is not a checked file. Marks belong to one directory and never
// include the synthetic parent entry. They are independent of the LMS list.
internal sealed class CommanderPanel
{
    private readonly HashSet<string> marks = new(StringComparer.Ordinal);
    private IReadOnlyList<SftpItem>? listing;
    private string directory = "";
    private SftpItem[] rows = [];
    private int first;
    internal int Index { get; private set; }
    internal bool Parent => first == 1 && Index == 0;
    internal int Count => rows.Length + first;
    internal int Marked => marks.Count;
    internal bool ShowHidden { get; private set; } = true;
    internal bool Brief { get; set; }
    internal string Sort { get; private set; } = "name";
    internal bool Descending { get; private set; }
    internal string Filter { get; private set; } = "";
    internal SftpItem? At(int i) => i >= first && i < Count ? rows[i - first] : null;
    internal SftpItem? Current => At(Index);
    internal bool IsMarked(SftpItem? item) => item is not null && marks.Contains(item.FullPath);
    internal SftpItem[] Targets() => Marked > 0 ? rows.Where(IsMarked).ToArray() : Current is { } item ? [item] : [];

    internal void Update(string path, bool hasParent, IReadOnlyList<SftpItem> items,
        IReadOnlyDictionary<string, FolderSizeResult> sizes, string? sort = null, bool toggleHidden = false, string? filter = null)
    {
        var moved = path != directory;
        if (!moved && ReferenceEquals(listing, items) && sort is null && !toggleHidden && filter is null && Sort != "size")
            return;
        var restore = moved ? directory : Current?.FullPath;
        if (moved)
        {
            marks.Clear();
            Filter = "";
            directory = path;
        }
        if (sort is not null)
        {
            Descending = Sort == sort ? !Descending : sort != "name";
            Sort = sort;
        }
        if (toggleHidden) ShowHidden = !ShowHidden;
        if (filter is not null) Filter = filter;
        listing = items;
        first = hasParent && Filter.Length == 0 ? 1 : 0;
        var visible = items.Where(i => i.Name is not ("." or "..") && (ShowHidden || !i.Name.StartsWith('.')) &&
            i.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase));
        var dirs = visible.OrderBy(i => i.ItemType != SftpItemType.Folder);
        long? Size(SftpItem i) => i.ItemType == SftpItemType.Folder ? sizes.GetValueOrDefault(i.FullPath)?.Bytes :
            i.SizeUnavailable ? null : i.SizeBytes;
        var sorted = Sort switch
        {
            "size" when Descending => dirs.ThenBy(i => Size(i) is null).ThenByDescending(Size),
            "size" => dirs.ThenBy(i => Size(i) is null).ThenBy(Size),
            "time" when Descending => dirs.ThenByDescending(i => i.LastModifiedUtc),
            "time" => dirs.ThenBy(i => i.LastModifiedUtc is null).ThenBy(i => i.LastModifiedUtc),
            _ when Descending => dirs.ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => dirs
        };
        rows = sorted.ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.FullPath, StringComparer.Ordinal).ToArray();
        if (Marked != 0) marks.IntersectWith(rows.Select(i => i.FullPath));
        var found = Array.FindIndex(rows, i => i.FullPath == restore);
        Point(found >= 0 ? found + first : 0);
    }

    internal void Point(int index) => Index = Math.Clamp(index, 0, Math.Max(0, Count - 1));
    internal void Mark(int step)
    {
        if (Current is { } item && !marks.Add(item.FullPath)) marks.Remove(item.FullPath);
        Point(Index + step);
    }

    internal void MarkGroup(string action, string pattern = "*")
    {
        foreach (var i in rows)
        {
            if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, i.Name, ignoreCase: true)) continue;
            if (action == "unmark" || action == "invert" && IsMarked(i)) marks.Remove(i.FullPath);
            else marks.Add(i.FullPath);
        }
    }
}
