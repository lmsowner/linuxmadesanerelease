// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Reflection;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Components.Ui;
using Microsoft.AspNetCore.Components;

namespace LinuxMadeSane.Tests.Web;

#pragma warning disable BL0005
public sealed class DirectoryBatchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly FileBrowserExplorer pane = new()
    {
        CanBrowse = true, CurrentPath = "/", ContentSearchScope = "local",
        Items = Enumerable.Range(0, 1001).Select(i =>
            new SftpItem($"f{i:0000}", $"/f{i:0000}", SftpItemType.File, i, null, "")).ToArray()
    };

    private async Task<string> Start()
    {
        pane.MarqueeSelectionChanged = EventCallback.Factory.Create<IReadOnlyList<string>>(this,
            _ => throw new InvalidOperationException("Invalid selection reached parent"));
        await (Task)typeof(FileBrowserExplorer).GetMethod("ToggleBatchAsync", Private)!.Invoke(pane, null)!;
        return (string)typeof(FileBrowserExplorer).GetField("batchRevision", Private)!.GetValue(pane)!;
    }

    [Fact]
    public async Task PageIsBoundedAndOffsetsCannotWrap()
    {
        var revision = await Start();
        Assert.Equal(1000, pane.DirectoryPageV1(revision, 0)!.Length);
        Assert.Equal(1000, Assert.Single(pane.DirectoryPageV1(revision, 1)!).Index);
        foreach (int page in new[] { -1, 2, int.MaxValue }) Assert.Null(pane.DirectoryPageV1(revision, page));
        Assert.Null(pane.DirectoryPageV1("wrong", 0));
        Assert.Null(pane.DirectoryPageV2("wrong", 0));
        foreach (int page in new[] { -1, 2, int.MaxValue }) Assert.Null(pane.DirectoryPageV2(revision, page));
        Assert.False(await pane.ApplyDirectoryV1(revision, new byte[125]));
        Assert.False(await pane.ApplyDirectoryV1(revision, new byte[127]));
        var invalid = new byte[126];
        invalid[^1] = 2;
        Assert.False(await pane.ApplyDirectoryV1(revision, invalid));
    }

    [Fact]
    public async Task CompactPagesPreserveNamesAndFolderIdentity()
    {
        pane.Items = pane.Items.Select((item, i) => i % 3 == 0 ? item with { ItemType = SftpItemType.Folder } : item).ToArray();
        var revision = await Start();
        foreach (int page in new[] { 0, 1 })
        {
            var old = pane.DirectoryPageV1(revision, page)!;
            var compact = pane.DirectoryPageV2(revision, page)!;
            Assert.Equal(old.Select(x => x.Name), compact.Names);
            Assert.Equal(old[0].Index, compact.Offset);
            Assert.Equal(old.Where(x => x.Folder).Select(x => x.Index - compact.Offset), compact.Folders);
        }
    }

    [Theory]
    [InlineData("user")]
    [InlineData("path")]
    [InlineData("refresh")]
    [InlineData("selection")]
    [InlineData("busy")]
    [InlineData("access")]
    public async Task StaleDraftCannotReadOrApply(string reason)
    {
        var revision = await Start();
        switch (reason)
        {
            case "user": pane.ContentSearchScope = "other"; break;
            case "path": pane.CurrentPath = "/other"; break;
            case "refresh": pane.Items = pane.Items.ToArray(); break;
            case "selection": pane.SelectedPaths = new HashSet<string> { "/f0000" }; break;
            case "busy": pane.IsBusy = true; break;
            case "access": pane.CanBrowse = false; break;
        }
        Assert.Null(pane.DirectoryPageV1(revision, 0));
        Assert.Null(pane.DirectoryPageV2(revision, 0));
        Assert.False(await pane.ApplyDirectoryV1(revision, new byte[126]));
    }
}
#pragma warning restore BL0005
