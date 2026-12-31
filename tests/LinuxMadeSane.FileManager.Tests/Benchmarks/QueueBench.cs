// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Build against the actual Web output. Set -p:Baseline=true for the pre-sprint API.
// No live adapter is registered. Allocation deltas include work across all threads.
// The legacy synchronous viewer stress allocates heavily. Use --viewer-only --single.
using System.Diagnostics;
using System.Reflection;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Services;
using Microsoft.Extensions.DependencyInjection;

int[] sizes = [1000, 5000, 10000, 20000];
int passes = args.Contains("--single") ? 1 : 5;
Console.WriteLine("n,viewers,ms,bytes,events,rows");
foreach (var viewers in new[] { 0, 1 })
{
    if (viewers == 0 && args.Contains("--viewer-only")) continue;
    if (viewers == 1 && args.Contains("--no-viewer")) continue;

    await RunAsync(250, viewers, false);
    for (int pass = 0; pass < passes; pass++)
    {
        foreach (var n in pass % 2 == 0 ? sizes : sizes.Reverse())
            await RunAsync(n, viewers, true);
    }
}

static async Task RunAsync(int count, int viewers, bool emit)
{
    var items = Enumerable.Range(0, count)
        .Select(i => new FileActionSourceItem($"/folder/f{i}", $"f{i}", false)).ToArray();
    var host = new ManagedHost(Guid.NewGuid(), "fake", "fake.invalid", 22, "", "", "/",
        default, default, null, "", null, null, null, false, null, default, "");
    var request = new FileActionDeleteRequest(host, "/folder", items, new("", null, false, false));
    var adapter = DispatchProxy.Create<IManagedHostFileAccessService, DeleteDouble>();
    using var provider = new ServiceCollection().AddSingleton(adapter).BuildServiceProvider();
    await using var transfers = new BrowserFileTransferService();
    var queue = new FileActionQueueService(provider.GetRequiredService<IServiceScopeFactory>(),
        new(), transfers, new TransientConnectionSecretStore());

    long events = 0, rows = 0, started = 0, allocated = 0, bytes = 0;
    double elapsed = 0;
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Finish()
    {
        elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        done.SetResult();
    }

    int index = 0;
    ((DeleteDouble)adapter).Delete = path =>
    {
        if (items[index++].SourcePath != path)
            throw new InvalidOperationException("Unexpected dispatch order.");
        // No subscriber means no change event costs. Stop at the last adapter entry.
        if (index == count && viewers == 0) Finish();
    };

    if (viewers > 0)
    {
        queue.Changed += update =>
        {
            events++;
#if BASELINE
            rows += queue.GetJobs("w").Single().Items.Count;
#else
            rows += queue.GetJobPages("w").Single().Items.Count;
#endif
            if (update.Status == FileActionJobStatus.Succeeded) Finish();
        };
    }

    GC.Collect();
    allocated = GC.GetTotalAllocatedBytes(true);
    started = Stopwatch.GetTimestamp();
    queue.QueueDelete("w", request);
    await done.Task.WaitAsync(TimeSpan.FromMinutes(5));

    // Check completion outside the timed region, including the last adapter return.
    FileActionJobSnapshot? job = null;
    for (int retry = 0; retry < 100; retry++)
    {
        await Task.Delay(10);
        job = queue.GetJobs("w").Single();
        if (job.IsTerminal) break;
    }
    if (index != count || job?.Status != FileActionJobStatus.Succeeded || job.CompletedItemCount != count)
        throw new InvalidOperationException("Job completion mismatch.");

    if (emit) Console.WriteLine(FormattableString.Invariant($"{count},{viewers},{elapsed:F4},{bytes},{events},{rows}"));
}

public class DeleteDouble : DispatchProxy
{
    public required Action<string> Delete { get; set; }

    protected override object Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(IManagedHostFileAccessService.DeleteAsync)) throw new NotSupportedException();
        Delete((string)args![1]!);
        return Task.CompletedTask;
    }
}
