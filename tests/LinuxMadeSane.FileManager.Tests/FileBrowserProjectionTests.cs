// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Reflection;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Components.Ui;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace LinuxMadeSane.Tests.Web;

#pragma warning disable BL0005 // Drive the component's parameter lifecycle without a circuit.
public sealed class FileBrowserProjectionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static SftpItem File(string name) => new(name, "/" + name, SftpItemType.File, 0, null, "");
    private static SftpItem[] Rows(FileBrowserExplorer pane) =>
        (SftpItem[])typeof(FileBrowserExplorer).GetProperty("VisibleItems", Private)!.GetValue(pane)!;
    private static void Apply(FileBrowserExplorer pane) =>
        typeof(FileBrowserExplorer).GetMethod("OnParametersSet", Private)!.Invoke(pane, null);

    [Fact]
    public void ProjectionBelongsToOnePaneAndTracksScopeFilterOrderAndReplacedListing()
    {
        var pane = new FileBrowserExplorer { Items = [File("B"), File("a")], CurrentPath = "/", ContentSearchScope = "local" };
        Apply(pane);
        var first = Rows(pane);
        Assert.Equal(["a", "B"], first.Select(f => f.Name));
        pane.SelectedPaths = new HashSet<string> { "/B" };
        Apply(pane);
        Assert.Same(first, Rows(pane));
        Assert.NotSame(first, Rows(new FileBrowserExplorer { Items = pane.Items }));
        pane.ContentSearchScope = "sftp";
        Apply(pane);
        Assert.NotSame(first, Rows(pane));
        typeof(FileBrowserExplorer).GetField("sortOrder", Private)!.SetValue(pane, "name-desc");
        Assert.Equal(["B", "a"], Rows(pane).Select(f => f.Name));
        typeof(FileBrowserExplorer).GetField("itemFilter", Private)!.SetValue(pane, " A ");
        Assert.Equal("a", Assert.Single(Rows(pane)).Name);
        pane.Items = [File("aaa"), File("z")];
        Apply(pane);
        Assert.Equal("aaa", Assert.Single(Rows(pane)).Name);
    }

    private sealed class PaneClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void PaneSizesAreScopedAndExpireEvenWithoutANewListing()
    {
        var clock = new PaneClock();
        var state = new FileBrowserWorkspaceState(clock);
        var host = Guid.NewGuid();
        SftpItem[] items = [File("folder") with { ItemType = SftpItemType.Folder }];
        var empty = state.GetPaneSizes(host, "user", true, false, items);
        Assert.Empty(empty.Results);
        Assert.True(state.TrySetFolderSize(host, "/folder", "user", true, false, 80, 0));
        var first = state.GetPaneSizes(host, "user", true, false, items, empty);
        Assert.Equal(80, first.Results["/folder"].Bytes);
        Assert.Same(first, state.GetPaneSizes(host, "user", true, false, items, first));
        Assert.NotSame(first, state.GetPaneSizes(host, "user", true, false, items.ToArray(), first));
        Assert.Empty(state.GetPaneSizes(host, "other", true, false, items, first).Results);
        Assert.Empty(state.GetPaneSizes(host, "user", false, false, items, first).Results);
        Assert.Empty(state.GetPaneSizes(host, "user", true, true, items, first).Results);
        Assert.Empty(state.GetPaneSizes(Guid.NewGuid(), "user", true, false, items, first).Results);
        var other = new FileBrowserWorkspaceState(clock);
        Assert.True(other.TrySetFolderSize(host, "/folder", "user", true, false, 90, 0));
        Assert.Equal(90, other.GetPaneSizes(host, "user", true, false, items, first).Results["/folder"].Bytes);
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Empty(state.GetPaneSizes(host, "user", true, false, items, first).Results);
        Assert.True(state.TrySetFolderSize(host, "/folder", "user", true, false, 100, 0));
        var fresh = state.GetPaneSizes(host, "user", true, false, items, first);
        Assert.Equal(100, fresh.Results["/folder"].Bytes);
        state.InvalidateFolderSizes(host, "/");
        Assert.Empty(state.GetPaneSizes(host, "user", true, false, items, fresh).Results);
    }

    [Fact]
    public void SizeOrderTracksCompletedChangedAndExpiredTotals()
    {
        var pane = new FileBrowserExplorer { Items = [File("b") with { ItemType = SftpItemType.Folder },
            File("a") with { ItemType = SftpItemType.Folder }] };
        typeof(FileBrowserExplorer).GetField("sortOrder", Private)!.SetValue(pane, "size");
        void Sizes(long a, long b)
        {
            pane.FolderSizes = new Dictionary<string, FolderSizeResult> { ["/a"] = new(a), ["/b"] = new(b) };
            Apply(pane);
        }
        Apply(pane);
        Assert.Equal("a", Rows(pane)[0].Name);
        Sizes(4, 1);
        var first = Rows(pane);
        Assert.Equal("b", first[0].Name);
        Sizes(4, 1);
        Assert.Same(first, Rows(pane));
        Sizes(1, 3);
        Assert.Equal("a", Rows(pane)[0].Name);
        Sizes(4, 2);
        pane.FolderSizes = new Dictionary<string, FolderSizeResult>();
        Apply(pane);
        Assert.Equal("a", Rows(pane)[0].Name);
    }

    [Fact]
    public async Task ModifiedWindowSelectionRetainsOffscreenRowsAndRejectsUnknownAdditions()
    {
        IReadOnlyList<string>? result = null;
        var pane = new FileBrowserExplorer {
            Items = Enumerable.Range(0, 1000).Select(i => File(i.ToString())).ToArray(), CurrentPath = "/",
            SelectedPaths = new HashSet<string> { "/1", "/900" },
            MarqueeSelectionChanged = EventCallback.Factory.Create<IReadOnlyList<string>>(this, selected => result = selected)
        };
        await pane.OnMarqueeWindowChangedAsync("/", ["/1","/2","/other"], ["/2","/other"]);
        Assert.Equal(["/2", "/900"], result!.Order(StringComparer.Ordinal));
        result = null;
        await pane.OnMarqueeWindowChangedAsync("/stale", ["/1"], []);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("/a/b","/a/b")]
    [InlineData("/a//b/../c/","/a/c")]
    [InlineData("./a/./ b ","a/ b ")]
    [InlineData("../hidden","../hidden")]
    [InlineData("/.ssh/config","/.ssh/config")]
    public void FastPathPreservesLinuxNames(string input, string expected) =>
        Assert.Equal(expected, FileBrowserPath.Normalize(input));

    [Fact]
    public async Task LargeListUsesTableSpacersAndOffersFullNavigation()
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<FileBrowserExplorer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["CanBrowse"] = true, ["CurrentPath"] = "/",
                    ["Items"] = Enumerable.Range(0, 100000).Select(i => File(i.ToString())).ToArray() }))).ToHtmlString());
        Assert.Contains("data-windowed=\"true\"", html);
        Assert.Contains("Show all rows", html);
        Assert.DoesNotContain("data-file-path=\"/99999\"", html);
    }

    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => throw new InvalidOperationException();
        public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => InvokeAsync<T>(name, args);
    }
}
#pragma warning restore BL0005
