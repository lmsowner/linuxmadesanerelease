// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Reflection;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Components.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Web;

public sealed class FileActionQueueTests : IAsyncDisposable
{
    private const string Workspace = "test";
    private static readonly ManagedHost Host = new(Guid.NewGuid(), "fixture", "fixture.invalid", 22,
        "", "", "/", default, default, null, "", null, null, null, false, null, default, "");
    private static readonly FileActionExecutionContext Profile = new("", null, false, false);
    private readonly ServiceProvider provider;
    private readonly BrowserFileTransferService transfers = new();
    private readonly FileActionQueueService queue;
    private readonly FileDouble files;
    private readonly TaskCompletionSource<FileActionJobSnapshot> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<FileActionJobSnapshot> attention = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FileActionQueueTests()
    {
        var adapter = DispatchProxy.Create<IManagedHostFileAccessService, FileDouble>();
        files = (FileDouble)adapter;
        provider = new ServiceCollection().AddSingleton(adapter).BuildServiceProvider();
        queue = new(provider.GetRequiredService<IServiceScopeFactory>(), new(), transfers, new TransientConnectionSecretStore());
        queue.Changed += change =>
        {
            if (change.Status == FileActionJobStatus.NeedsAttention) attention.TrySetResult(queue.GetJobs(Workspace).Single());
            if (change.Status is FileActionJobStatus.Succeeded or FileActionJobStatus.CompletedWithIssues or
                FileActionJobStatus.Failed or FileActionJobStatus.Cancelled)
                finished.TrySetResult(queue.GetJobs(Workspace).Single());
        };
    }

    private static FileActionSourceItem[] Items(int count) => Enumerable.Range(0, count)
        .Select(i => new FileActionSourceItem($"/in/{i}", $"{i}", false, 10)).ToArray();

    private Guid Copy(int count = 3, ManagedHost? target = null) => queue.QueuePaste(Workspace,
        new(FileActionKind.Copy, Host, Profile, target ?? Host, "/out", Items(count), Profile));

    [Theory]
    [InlineData("/in/a", "a", true)]
    [InlineData("/in/b", "a", false)]
    [InlineData("/in/a", "b", false)]
    public async Task MismatchedListedDeleteNeverReachesTheAdapter(string path, string name, bool folder)
    {
        var expected = new SftpItem("a", "/in/a", SftpItemType.File, 17, DateTimeOffset.UnixEpoch, "");
        var target = new FileActionSourceItem(path, name, folder) { ListedItem = expected };
        queue.QueueDelete(Workspace, new(Host, "/in", [target], Profile));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.CompletedWithIssues, result.Status);
        Assert.Equal(FileActionItemStatus.Ignored, Assert.Single(result.Items).Status);
        Assert.Equal(0, files.Calls);
    }

    [Fact]
    public async Task ListedDeleteSkipsChangedTargetAndChecksTheNextItemIndependently()
    {
        var expected = new SftpItem("a", "/in/a", SftpItemType.File, 17, DateTimeOffset.UnixEpoch, "");
        var target = new FileActionSourceItem("/in/a", "a", false) { ListedItem = expected };
        var attempts = new List<(string Method, object? Expected)>();
        files.Call = (method, args) =>
        {
            attempts.Add((method, args[1]));
            if (attempts.Count == 1) throw new IOException("changed");
            return Task.CompletedTask;
        };
        var stable = expected with { FullPath = "/in/b", Name = "b" };
        var second = new FileActionSourceItem(stable.FullPath, stable.Name, false) { ListedItem = stable };
        var id = queue.QueueDelete(Workspace, new(Host, "/in", [target, second], Profile));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.CompletedWithIssues, result.Status);
        Assert.Equal(FileActionItemStatus.Ignored, result.Items[0].Status);
        Assert.Equal(FileActionItemStatus.Succeeded, result.Items[1].Status);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, a => Assert.Equal(nameof(IManagedHostFileAccessService.DeleteListedItemAsync), a.Method));
        Assert.Same(expected, attempts[0].Expected);
        Assert.Same(stable, attempts[1].Expected);
        Assert.Equal("/in/b", Assert.Single(queue.GetRemovedSourcePaths(Workspace, id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyFailedItemCanBeRetriedOrIgnored(bool retry)
    {
        var order = new List<string>();
        files.Call = (_, args) =>
        {
            order.Add((string)args[1]!);
            if (order.Count == 2) throw new IOException("fixture");
            return Task.FromResult((string)args[2]!);
        };

        var id = Copy();
        var paused = await attention.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, paused.CompletedItemCount);
        Assert.Equal(1, paused.FailedItemCount);
        Assert.Equal("1", paused.FailedItemName);
        await queue.RetryAsync("other", id);
        Assert.Empty(queue.GetJobs("other"));
        if (retry) await queue.RetryAsync(Workspace, id);
        else await queue.IgnoreAndContinueAsync(Workspace, id);
        await queue.RetryAsync(Workspace, id);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(retry ? FileActionJobStatus.Succeeded : FileActionJobStatus.CompletedWithIssues, result.Status);
        Assert.Equal(retry ? new[] { "/in/0", "/in/1", "/in/1", "/in/2" } : new[] { "/in/0", "/in/1", "/in/2" }, order);
        Assert.Equal(3, result.CompletedItemCount);
        Assert.Equal(0, result.FailedItemCount);
        Assert.Equal(retry ? FileActionItemStatus.Succeeded : FileActionItemStatus.Ignored, result.Items[1].Status);
    }

    [Fact]
    public async Task CancelWhileAwaitingDecisionCannotResumeTheQueue()
    {
        files.Call = (_, _) => throw new IOException("fixture");
        var id = Copy();
        await attention.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.CancelAsync(Workspace, id);
        await queue.RetryAsync(Workspace, id);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.Cancelled, result.Status);
        Assert.Equal(0, result.CompletedItemCount);
        Assert.Equal(2, result.CancelledItemCount);
        Assert.Equal(1, result.FailedItemCount);
        Assert.Equal(1, files.Calls);
    }

    [Fact]
    public async Task CancellationRacingAnIoErrorCannotStrandTheWorker()
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.Call = (_, _) => { started.SetResult(); return gate.Task; };
        var id = Copy();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.CancelAsync(Workspace, id);
        gate.SetException(new IOException("cancelled transport"));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.Cancelled, result.Status);
        Assert.Equal(3, result.CancelledItemCount);
        Assert.Equal(1, files.Calls);
    }

    [Fact]
    public async Task DeleteSkipsFailuresInOrderAndPublishesBoundedIndependentViews()
    {
        const int count = 2000;
        var paths = new List<string>();
        var firstViewer = new List<FileActionQueueChangedEvent>();
        var secondViewer = new List<FileActionQueueChangedEvent>();
        queue.Changed += firstViewer.Add;
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Changed += change =>
        {
            secondViewer.Add(change);
            if (change.Status == FileActionJobStatus.CompletedWithIssues) observed.TrySetResult();
        };
        files.Call = (_, args) =>
        {
            paths.Add((string)args[1]!);
            if (paths.Count % 7 == 0) throw new IOException("fixture");
            return Task.CompletedTask;
        };
        var items = Items(count);
        var id = queue.QueueDelete(Workspace, new(Host, "/in", items, Profile));
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FileActionJobStatus.CompletedWithIssues, result.Status);
        Assert.Equal(items.Select(item => item.SourcePath), paths);
        Assert.Equal(count, result.CompletedItemCount);
        Assert.Equal(count / 7, result.Items.Count(item => item.Status == FileActionItemStatus.Ignored));
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(firstViewer, secondViewer);
        Assert.InRange(firstViewer.Count, 2, 200);
        Assert.All(firstViewer, e => Assert.Same(firstViewer[0].AffectedLocations, e.AffectedLocations));
        var first = queue.GetJobPages(Workspace).Single();
        var last = queue.GetJobPages(Workspace, new Dictionary<Guid, int> { [id] = int.MaxValue }).Single();
        Assert.Equal(count, first.TotalItemCount);
        Assert.Equal(count, first.ProcessedItemCount);
        Assert.Equal(count, last.CompletedItemCount);
        Assert.InRange(first.Items.Count, 1, 100);
        Assert.Equal("0", first.Items[0].DisplayName);
        Assert.Equal("1999", last.Items[^1].DisplayName);
        Assert.Equal("0", queue.GetJobPages(Workspace).Single().Items[0].DisplayName);
        Assert.Empty(queue.GetJobPages("other"));
        var removed = queue.GetRemovedSourcePaths(Workspace, id);
        Assert.True(HostFileBrowserWorkspace.WasRemoved("/in/0/child/file", removed));
        Assert.False(HostFileBrowserWorkspace.WasRemoved("/in/6/child/file", removed));
        Assert.False(HostFileBrowserWorkspace.WasRemoved("/in/01", removed));
        Assert.False(HostFileBrowserWorkspace.WasRemoved("/IN/0", removed));
        Assert.Empty(queue.GetRemovedSourcePaths("other", id));
        await queue.DismissAsync(Workspace, id);
        Assert.Empty(queue.GetJobPages(Workspace));
    }

    [Fact]
    public async Task SizeCorrectionsAreAppliedOnceAndLateProgressCannotRewriteCompletedItems()
    {
        IProgress<FileTransferProgress>? prior = null;
        var observed = new List<(long, long?)>();
        files.Call = (_, args) =>
        {
            var progress = (IProgress<FileTransferProgress>)args[5]!;
            prior?.Report(new(500, 500));
            var total = files.Calls * 12;
            progress.Report(new(2, total));
            progress.Report(new(4, total));
            var current = queue.GetJobs(Workspace).Single();
            observed.Add((current.BytesTransferred, current.TotalBytes));
            prior = progress;
            return Task.FromResult((string)args[2]!);
        };
        Copy();
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new (long, long?)[] { (4, 32), (16, 46), (40, 72) }, observed);
        prior!.Report(new(500, 500));
        Assert.Equal(72, result.BytesTransferred);
        Assert.Equal(72, queue.GetJobs(Workspace).Single().TotalBytes);
    }

    [Fact]
    public async Task ChangedDestinationForSameHostNeverReachesTransferAdapter()
    {
        var expected = new SftpItem("a", "/in/a", SftpItemType.File, 17, DateTimeOffset.UnixEpoch, "");
        var item = new FileActionSourceItem(expected.FullPath, expected.Name, false) { ListedItem = expected };
        var id = queue.QueuePaste(Workspace, new(FileActionKind.Copy, Host, Profile,
            Host with { Port = Host.Port + 1 }, "/out", [item], Profile));
        await attention.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, files.Calls);
        await queue.CancelAsync(Workspace, id);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListedMoveRechecksDestinationAfterDownloadAndSourceAfterUpload(bool revokeDestination)
    {
        var target = Host with { Id = Guid.NewGuid() };
        var expected = new SftpItem("a", "/in/a", SftpItemType.File, 17, DateTimeOffset.UnixEpoch, "");
        var clipboard = new FileBrowserWorkspaceState().SetClipboard(new FileBrowserClipboardSnapshot(
            FileBrowserClipboardOperation.Cut, Host,
            [new FileBrowserClipboardItemSnapshot("/in/a", "a", false, 17) { ListedItem = expected }],
            "", null, false, false));
        var entry = Assert.Single(clipboard.Items);
        Assert.Same(expected, entry.ListedItem);
        var source = new FileActionSourceItem(entry.SourcePath, entry.DisplayName, false, 17) { ListedItem = entry.ListedItem };
        object? deleteSnapshot = null;
        var calls = new List<(string, Guid)>();
        files.Call = (method, args) =>
        {
            var host = (ManagedHost)args[0]!;
            calls.Add((method, host.Id));
            if (method == "DownloadFileAsync") File.WriteAllBytes((string)args[2]!, new byte[17]);
            if (method == "ValidateTransferAsync" && calls.Count == 4 && revokeDestination)
                throw new InvalidOperationException("Removed destination");
            if (method == "DeleteListedItemAsync")
            {
                deleteSnapshot = args[1];
                throw new InvalidOperationException("Changed source");
            }
            return Task.CompletedTask;
        };
        var id = queue.QueuePaste(Workspace, new(FileActionKind.Move, Host, Profile, target, "/out", [source], Profile));
        await attention.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.CancelAsync(Workspace, id);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sequence = new List<(string, Guid)>
        {
            ("ValidateTransferAsync", Host.Id), ("ValidateTransferAsync", target.Id),
            ("DownloadFileAsync", Host.Id), ("ValidateTransferAsync", target.Id)
        };
        if (!revokeDestination) sequence.AddRange([("UploadFileAsync", target.Id), ("DeleteListedItemAsync", Host.Id)]);
        Assert.Equal(sequence, calls);
        Assert.Same(revokeDestination ? null : expected, deleteSnapshot);
        Assert.Empty(queue.GetRemovedSourcePaths(Workspace, id));
    }

    [Fact]
    public async Task CrossHostCopyPreservesSourceAndDestinationOrder()
    {
        var target = Host with { Id = Guid.NewGuid() };
        var calls = new List<(string, Guid, string)>();
        files.Call = (method, args) =>
        {
            bool download = method == nameof(IManagedHostFileAccessService.DownloadFileAsync);
            calls.Add((method, ((ManagedHost)args[0]!).Id, (string)args[download ? 1 : 2]!));
            if (download) File.WriteAllBytes((string)args[2]!, new byte[10]);
            ((IProgress<FileTransferProgress>)args[4]!).Report(new(10, 10));
            return Task.CompletedTask;
        };
        Copy(2, target);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.Succeeded, result.Status);
        Assert.Equal(20, result.BytesTransferred);
        Assert.Equal(new[]
        {
            ("DownloadFileAsync", Host.Id, "/in/0"), ("UploadFileAsync", target.Id, "/out/0"),
            ("DownloadFileAsync", Host.Id, "/in/1"), ("UploadFileAsync", target.Id, "/out/1")
        }, calls);
    }

    [Fact]
    public async Task ProgressBurstDeliversLatestValueWithoutWaitingForCompletion()
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource<FileActionJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Changed += e =>
        {
            if (e.Status != FileActionJobStatus.Running) return;
            var view = queue.GetJobSummary(Workspace, e.JobId)!;
            if (view.BytesTransferred == 999) updated.TrySetResult(view);
        };
        files.Call = (_, args) =>
        {
            var progress = (IProgress<FileTransferProgress>)args[5]!;
            for (int i = 1; i < 1000; i++) progress.Report(new(i, 1000));
            return gate.Task;
        };
        Copy(1);
        var progress = await updated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1000, progress.TotalBytes);
        Assert.Empty(progress.Items);
        Assert.Equal(0, progress.CompletedItemCount);
        gate.SetResult("/out/0");
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1000, result.BytesTransferred);
        Assert.Equal(1, result.CompletedItemCount);
    }

    [Fact]
    public async Task StaleViewerCannotIgnoreAnotherFailure()
    {
        files.Call = (_, _) => throw new IOException("fixture");
        var again = new TaskCompletionSource<FileActionJobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Changed += e =>
        {
            if (e.Status == FileActionJobStatus.NeedsAttention && files.Calls > 1)
                again.TrySetResult(queue.GetJobSummary(Workspace, e.JobId)!);
        };
        var id = Copy(1);
        var first = await attention.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.RetryAsync(Workspace, id, first.DecisionVersion);
        var second = await again.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.IgnoreAndContinueAsync(Workspace, id, first.DecisionVersion);
        Assert.True(queue.GetJobSummary(Workspace, id)!.RequiresAttention);
        await queue.IgnoreAndContinueAsync(Workspace, id, second.DecisionVersion);
        Assert.Equal(FileActionJobStatus.CompletedWithIssues, (await finished.Task.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(2, files.Calls);
    }

    [Fact]
    public async Task ViewFailureCannotReplayOrStopWorkAndMarkupContainsOnlyOnePage()
    {
        files.Call = (_, args) => Task.FromResult((string)args[2]!);
        queue.Changed += _ => throw new ObjectDisposedException("viewer");
        Copy(101);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FileActionJobStatus.Succeeded, result.Status);
        Assert.Equal(101, files.Calls);
        await using var services = new ServiceCollection().AddLogging().AddHttpContextAccessor()
            .AddSingleton<TerminalWorkspaceAccessor>().AddSingleton(queue).AddSingleton<IJSRuntime>(new NoJs())
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<FileActionCenter>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["WorkspaceId"] = Workspace }))).ToHtmlString());
        Assert.Contains("Page 1 of 3", html);
        Assert.Contains("/in/49", html);
        Assert.DoesNotContain("/in/50", html);
        Assert.Contains("101/101 done", html);
    }

    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => throw new InvalidOperationException();
        public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => InvokeAsync<T>(name, args);
    }

    public async ValueTask DisposeAsync()
    {
        await transfers.DisposeAsync();
        await provider.DisposeAsync();
    }

    public class FileDouble : DispatchProxy
    {
        public Func<string, object?[], object> Call { get; set; } = (_, _) => throw new NotSupportedException();
        public int Calls { get; private set; }
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            Calls++;
            return Call(method!.Name, args!);
        }
    }
}
