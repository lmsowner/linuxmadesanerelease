// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Diagnostics;
using System.Reflection;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Components.Ui;

// Build against each CE Release output separately. Only time component getters.
// A new array denotes a listing refresh. Filter changes keep all rows on purpose.
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
Console.WriteLine("rows,case,pass,ms,threadBytes,rowsRead");
foreach (int n in new[] { 1000, 10000, 100000 })
{
    var entries = Enumerable.Range(0, n).Select(i => new SftpItem($"entry{i:D6}", $"/sample/entry{i:D6}",
        i % 10 == 0 ? SftpItemType.Folder : SftpItemType.File, i, null, "")).ToArray();
    new Random(71).Shuffle(entries);
    if (args.Contains("--sizes-only"))
    {
        var workspace = new FileBrowserWorkspaceState();
        var host = Guid.NewGuid();
        foreach (var folder in entries.Where(x => x.ItemType == SftpItemType.Folder).Take(100))
            workspace.TrySetFolderSize(host, folder.FullPath, "user", true, false, 10, 0);
#if !BASELINE
        FileBrowserWorkspaceState.PaneSizes? previous = null;
#endif
        for (int i = -3; i < 12; i++)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            var stamp = Stopwatch.GetTimestamp();
#if BASELINE
            var results = workspace.GetFolderSizeResults(host, "user", true, false, entries);
#else
            previous = workspace.GetPaneSizes(host, "user", true, false, entries, previous);
            var results = previous.Results;
#endif
            var ms = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            if (results.Count != 100) throw new InvalidOperationException("Wrong folder size count");
            if (i >= 0) Console.WriteLine(FormattableString.Invariant($"{n},sizes,{i},{ms:F6},{allocated},{results.Count}"));
        }
        continue;
    }
    var selected = entries.Take(n / 5).Select(x => x.FullPath).ToHashSet(StringComparer.Ordinal);
#pragma warning disable BL0005
    var pane = new FileBrowserExplorer { Items = entries, SelectedPaths = selected, CurrentPath = "/sample" };
    var type = pane.GetType();
    var visible = type.GetProperty("VisibleItems", flags)!;
    var count = type.GetProperty("VisibleSelectionCount", flags)!;
    var all = type.GetProperty("AllItemsSelected", flags)!;
    var filter = type.GetField("itemFilter", flags)!;
    IReadOnlyList<SftpItem> Rows() => (IReadOnlyList<SftpItem>)visible.GetValue(pane)!;
    for (int i = -3; i < 12; i++)
    {
        pane.Items = entries.ToArray();
        foreach (var scenario in new[] { "cold", "repeat", "reads", "filter" })
        {
            if (scenario == "filter") filter.SetValue(pane, "entry0");
            var start = GC.GetAllocatedBytesForCurrentThread();
            long timestamp = Stopwatch.GetTimestamp();
            var rows = Rows();
            int checks = rows.Count;
            if (scenario == "reads")
            {
                if ((bool)all.GetValue(pane)! || (int)count.GetValue(pane)! != n / 5)
                    throw new InvalidOperationException("Selection mismatch");
                checks += Rows().Count;
            }
            var ms = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            if (rows.Count != n || rows[0].Name != "entry000000") throw new InvalidOperationException("Order mismatch");
            if (i >= 0) Console.WriteLine(FormattableString.Invariant($"{n},{scenario},{i},{ms:F6},{allocated},{checks}"));
            if (scenario == "filter") filter.SetValue(pane, "");
        }
    }
#pragma warning restore BL0005
}
