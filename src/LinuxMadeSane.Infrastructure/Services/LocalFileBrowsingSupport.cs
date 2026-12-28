// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using System.Globalization;

namespace LinuxMadeSane.Infrastructure.Services;

internal static class LocalFileBrowsingSupport
{
    public static string NormalizePath(string workingDirectory, string path)
    {
        var normalized = string.IsNullOrEmpty(path) ? workingDirectory : path;

        return Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(normalized, workingDirectory);
    }

    // An entry may disappear or lose access between enumeration and stat.
    // Retain its identity so a scan can report the gap and count its siblings.
    public static SftpItem MapListingItem(FileSystemInfo item)
    {
        try
        {
            return MapItem(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var type = item is DirectoryInfo ? SftpItemType.Folder : SftpItemType.File;
            return new SftpItem(item.Name, item.FullName, type, 0, null, "??????????") { SizeUnavailable = true };
        }
    }

    public static SftpItem MapItem(FileSystemInfo item)
    {
        var linkTarget = item.LinkTarget ?? string.Empty;
        var isLink = !string.IsNullOrWhiteSpace(linkTarget);
        var itemType = item.Attributes.HasFlag(FileAttributes.Directory) || isLink && Directory.Exists(item.FullName)
                ? SftpItemType.Folder
                : isLink ? SftpItemType.Link : SftpItemType.File;
        var sizeBytes = item is FileInfo fileInfo ? fileInfo.Length : 0;
        var metadata = ReadMetadata(item, isLink ? SftpItemType.Link : itemType);

        return new SftpItem(
            item.Name,
            item.FullName,
            itemType,
            sizeBytes,
            item.LastWriteTimeUtc == DateTime.MinValue ? null : new DateTimeOffset(item.LastWriteTimeUtc, TimeSpan.Zero),
            metadata.SymbolicPermissions,
            metadata.OwnerName,
            metadata.GroupName,
            metadata.OctalPermissions,
            linkTarget);
    }

    private static LocalFileMetadata ReadMetadata(FileSystemInfo item, SftpItemType itemType)
    {
        var mode = TryGetUnixFileMode(item);
        return new LocalFileMetadata(
            string.Empty,
            string.Empty,
            FormatPermissions(mode, itemType),
            FormatPermissionsOctal(mode));
    }

    private static UnixFileMode TryGetUnixFileMode(FileSystemInfo item)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return UnixFileMode.None;
        }

        try
        {
            return item.UnixFileMode;
        }
        catch
        {
            return UnixFileMode.None;
        }
    }

    private static string FormatPermissions(UnixFileMode mode, SftpItemType itemType) =>
        string.Create(10, (mode, itemType), static (span, state) =>
        {
            span[0] = state.itemType switch
            {
                SftpItemType.Folder => 'd',
                SftpItemType.Link => 'l',
                _ => '-'
            };
            span[1] = state.mode.HasFlag(UnixFileMode.UserRead) ? 'r' : '-';
            span[2] = state.mode.HasFlag(UnixFileMode.UserWrite) ? 'w' : '-';
            span[3] = state.mode.HasFlag(UnixFileMode.UserExecute) ? 'x' : '-';
            span[4] = state.mode.HasFlag(UnixFileMode.GroupRead) ? 'r' : '-';
            span[5] = state.mode.HasFlag(UnixFileMode.GroupWrite) ? 'w' : '-';
            span[6] = state.mode.HasFlag(UnixFileMode.GroupExecute) ? 'x' : '-';
            span[7] = state.mode.HasFlag(UnixFileMode.OtherRead) ? 'r' : '-';
            span[8] = state.mode.HasFlag(UnixFileMode.OtherWrite) ? 'w' : '-';
            span[9] = state.mode.HasFlag(UnixFileMode.OtherExecute) ? 'x' : '-';
        });

    private static string FormatPermissionsOctal(UnixFileMode mode)
    {
        var special = 0;
        if (mode.HasFlag(UnixFileMode.SetUser))
        {
            special += 4;
        }

        if (mode.HasFlag(UnixFileMode.SetGroup))
        {
            special += 2;
        }

        if (mode.HasFlag(UnixFileMode.StickyBit))
        {
            special += 1;
        }

        var owner = (mode.HasFlag(UnixFileMode.UserRead) ? 4 : 0) +
                    (mode.HasFlag(UnixFileMode.UserWrite) ? 2 : 0) +
                    (mode.HasFlag(UnixFileMode.UserExecute) ? 1 : 0);
        var group = (mode.HasFlag(UnixFileMode.GroupRead) ? 4 : 0) +
                    (mode.HasFlag(UnixFileMode.GroupWrite) ? 2 : 0) +
                    (mode.HasFlag(UnixFileMode.GroupExecute) ? 1 : 0);
        var other = (mode.HasFlag(UnixFileMode.OtherRead) ? 4 : 0) +
                    (mode.HasFlag(UnixFileMode.OtherWrite) ? 2 : 0) +
                    (mode.HasFlag(UnixFileMode.OtherExecute) ? 1 : 0);

        return special > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{special}{owner}{group}{other}")
            : string.Create(CultureInfo.InvariantCulture, $"{owner}{group}{other}");
    }

    private sealed record LocalFileMetadata(
        string OwnerName,
        string GroupName,
        string SymbolicPermissions,
        string OctalPermissions);
}
