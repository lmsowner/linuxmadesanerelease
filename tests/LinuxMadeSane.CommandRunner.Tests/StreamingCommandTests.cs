// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Diagnostics;
using System.Text;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class StreamingCommandTests(ITestOutputHelper output)
{
    private const string Secret = "synthetic-sensitive-input";
    private readonly CaptureLog log = new();

    [Fact]
    public async Task MixedDelimitersAndUtf8AcrossBuffersPreserveWholeLines()
    {
        var first = new string('a', 4095);
        var bytes = Encoding.UTF8.GetBytes(first + "\r\n\n\r€\r🙂\nlast");
        var lines = new List<string>();
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, false, 4096);
        var result = await StreamingCommandOutput.ReadAsync(reader, true, item =>
        {
            Assert.True(item.IsError);
            lines.Add(item.Text);
        }, default);
        Assert.Equal(new[] { first, "", "", "€", "🙂", "last" }, lines);
        Assert.Equal(string.Join(Environment.NewLine, lines) + Environment.NewLine, result.Text);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ByteLimitDoesNotExposePartialJsonOrSplitUnicode()
    {
        string exact = new('é', StreamingCommandOutput.MaxLineBytes / 2);
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(exact + "\n" + exact + "x\n{}")));
        var lines = new List<string>();
        var result = await StreamingCommandOutput.ReadAsync(reader, false, item => lines.Add(item.Text), default);
        Assert.Equal(new[] { exact, "[Oversized log line omitted]", "{}" }, lines);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task SlowCallbackReceivesEveryOrdinaryLineButOnlyTheTailIsRetained()
    {
        var runner = new LinuxCommandRunner(log);
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(new string('x', 2048) + "\n", 400)) + "end");
        var request = new LinuxCommandRequest("/bin/cat", [], false, TimeSpan.FromSeconds(10), Secret)
            { StandardInputBytes = input };
        int count = 0;
        var result = await runner.RunStreamingAsync(request, false, item =>
        {
            count++;
            if (count % 10 == 0) Thread.Sleep(1);
        });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(401, count);
        Assert.StartsWith("[Earlier output omitted]", result.StandardOutput);
        Assert.EndsWith("end" + Environment.NewLine, result.StandardOutput);
        Assert.True(result.StreamingOutputTruncated);
        Assert.True(LinuxHostSystemUpdateService.HasActionableAptDiagnostics(result));
        Assert.True(Encoding.UTF8.GetByteCount(result.StandardOutput) <= StreamingCommandOutput.MaxTailBytes);
        Assert.DoesNotContain(Secret, log.Text);
        var complete = await runner.RunAsync(request, false);
        Assert.False(complete.StreamingOutputTruncated);
        Assert.Equal(Encoding.UTF8.GetString(input) + Environment.NewLine, complete.StandardOutput);
    }

    [Fact]
    public async Task CallbackFailureStopsTheWriterAndDoesNotLogArgumentsOrExceptions()
    {
        var runner = new LinuxCommandRunner(log);
        var request = new LinuxCommandRequest("/bin/sh", ["-c", "while :; do echo " + Secret + "; done"],
            false, TimeSpan.FromSeconds(5), "");
        var result = await runner.RunStreamingAsync(request, false, _ => throw new InvalidOperationException(Secret));
        Assert.Equal(-1, result.ExitCode);
        Assert.DoesNotContain(Secret, log.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutAndCancellationReleaseTheChild(bool cancel)
    {
        var runner = new LinuxCommandRunner(log);
        using var stop = new CancellationTokenSource();
        int pid = 0;
        var request = new LinuxCommandRequest("/bin/sh", ["-c", "echo $$; exec sleep 15"], false,
            TimeSpan.FromMilliseconds(cancel ? 5000 : 500), Secret);
        var task = runner.RunStreamingAsync(request, false, line =>
        {
            pid = int.Parse(line.Text);
            if (cancel) stop.Cancel();
        }, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        else Assert.Equal(124, (await task).ExitCode);
        Assert.True(pid > 0);
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.WaitForExit(2000));
        }
        catch (ArgumentException) { } // Already reaped.
        Assert.DoesNotContain(Secret, log.Text);
    }

    [Fact]
    public async Task RepeatedDualPipeCommandsReleaseDescriptorsAndKeepChannelsSeparate()
    {
        var runner = new LinuxCommandRunner(log);
        var request = new LinuxCommandRequest("/bin/sh", ["-c", "echo normal; echo warning >&2"],
            false, TimeSpan.FromSeconds(5), Secret);
        string descriptors = OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd";
        await runner.RunStreamingAsync(request, false, _ => { });
        int start = Directory.GetFileSystemEntries(descriptors).Length;
        for (int i = 0; i < 16; i++)
        {
            var result = await runner.RunStreamingAsync(request, false, _ => { });
            Assert.Equal(0, result.ExitCode);
            Assert.Equal("normal\n", result.StandardOutput);
            Assert.Equal("warning\n", result.StandardError);
            Assert.False(result.StreamingOutputTruncated);
        }
        int end = Directory.GetFileSystemEntries(descriptors).Length;
        output.WriteLine($"Open descriptors before/after 16 commands: {start}/{end}");
        Assert.True(end <= start + 4); // Allow transient descriptors in the test host.
    }

    [Fact]
    public async Task CompareSingleUnterminatedEightMiBLine()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', 8 * 1024 * 1024));
        Action<LinuxCommandOutput> consume = _ => { };
        async Task<string> Capture(bool bounded)
        {
            using var stream = new StreamReader(new MemoryStream(bytes));
            if (bounded) return (await StreamingCommandOutput.ReadAsync(stream, false, consume, default)).Text;
            // Previous streaming loop from 4ba0a084.
            var builder = new StringBuilder();
            while (await stream.ReadLineAsync(default) is { } line)
            {
                builder.AppendLine(line);
                consume(new LinuxCommandOutput(line, false, DateTimeOffset.UtcNow));
            }
            return builder.ToString();
        }

        await Capture(false);
        await Capture(true);
        for (int trial = 0; trial < 5; trial++)
        {
            foreach (var bounded in new[] { false, true })
            {
                var timer = Stopwatch.StartNew();
                var start = GC.GetTotalAllocatedBytes(true);
                string text = await Capture(bounded);
                long allocated = GC.GetTotalAllocatedBytes(true) - start;
                output.WriteLine($"Bounded={bounded}: {timer.Elapsed.TotalMilliseconds:F3} ms, {allocated} allocated bytes, {text.Length} retained chars");
                if (bounded) Assert.Equal("[Oversized log line omitted]" + Environment.NewLine, text);
                else Assert.Equal(bytes.Length + Environment.NewLine.Length, text.Length);
            }
        }
    }

    private sealed class CaptureLog : ILogger<LinuxCommandRunner>
    {
        public string Text { get; private set; } = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Text += formatter(state, exception) + exception;
    }
}
