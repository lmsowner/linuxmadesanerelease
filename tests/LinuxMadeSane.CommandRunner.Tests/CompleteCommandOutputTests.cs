// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Text;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class CompleteCommandOutputTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Theory]
    [InlineData("")]
    [InlineData("\r")]
    [InlineData("alpha\r\nbeta\r\rgamma\n")]
    [InlineData("unterminated")]
    [InlineData("🌍\r\nend")]
    public async Task LocalLineSemanticsMatchReadLine(string value)
    {
        value = new string('b', 4095) + value;
        using var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(value)));
        var expected = new StringBuilder();
        using var legacy = new StringReader(value);
        while (legacy.ReadLine() is { } line) expected.AppendLine(line);
        var actual = new StringBuilder();
        Assert.True(await CompleteCommandOutput.CopyAsync(input, actual, true, null, default));
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public async Task ExactUtf8LimitAcrossBuffersPreservesProgressAndSshLineEndings()
    {
        var value = new string('a', 4095) + "🌍終\r\n";
        var bytes = Encoding.UTF8.GetBytes(value);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, false, 8192);
        var output = new StringBuilder();
        var updates = new List<string>();
        Assert.True(await CompleteCommandOutput.CopyAsync(reader, output, false, updates.Add, default, bytes.Length));
        Assert.Equal(value, output.ToString());
        Assert.Equal(value, string.Concat(updates));
        Assert.All(updates, text => Assert.False(char.IsHighSurrogate(text[^1])));
    }

    [Fact]
    public async Task OversizeDrainsThroughEofAndClearsDocument()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ééé" + new string('x', 18000)));
        using var reader = new StreamReader(stream);
        var result = new StringBuilder();
        Assert.False(await CompleteCommandOutput.CopyAsync(reader, result, false, null, default, 5));
        Assert.Empty(result.ToString());
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public async Task SshOverflowDoesNotReportSuccessOrReturnPartialJson()
    {
        using var stream = new MemoryStream(new byte[CompleteCommandOutput.MaxBytes + 1]);
        var result = new StringBuilder();
        Assert.False(await ManagedHostCommandExecutionService.PumpStreamAsync(stream,
            CommandExecutionOutputChannel.StandardOutput, result, null, default));
        Assert.Equal(0, result.Length);
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public async Task OverflowOnEitherPipeInvalidatesBothWithoutReplaying()
    {
        if (!File.Exists("/bin/sh")) return;
        var runner = new LinuxCommandRunner(NullLogger<LinuxCommandRunner>.Instance);
        var command = new LinuxCommandRequest("/bin/sh",
            ["-c", "printf 'sensitive fixture'; head -c 16777217 /dev/zero >&2; printf 'finished'"],
            false, TimeSpan.FromSeconds(15), "bounded fixture");
        var result = await runner.RunAsync(command, false);
        Assert.Equal(-1, result.ExitCode);
        Assert.True(result.StreamingOutputTruncated);
        Assert.Empty(result.StandardOutput);
        Assert.Equal(CompleteCommandOutput.Failure, result.StandardError);
    }

    [Fact]
    public async Task CompleteCaptureAllocationComparison()
    {
        if (Environment.GetEnvironmentVariable("CE_CAPTURE_BENCHMARK") != "1") return;
        byte[] data = new byte[24 * 1024 * 1024];
        async Task<string> Read(bool bounded)
        {
            using var reader = new StreamReader(new MemoryStream(data));
            var result = new StringBuilder();
            if (bounded)
                Assert.False(await CompleteCommandOutput.CopyAsync(reader, result, true, null, default));
            else
                while (await reader.ReadLineAsync() is { } line) result.AppendLine(line);
            return result.ToString();
        }
        await Read(true);
        await Read(false);
        for (int i = 0; i < 5; i++)
        {
            foreach (var bounded in new[] { false, true })
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var start = GC.GetTotalAllocatedBytes(true);
                var text = await Read(bounded);
                var bytes = GC.GetTotalAllocatedBytes(true) - start;
                Assert.Equal(bounded ? 0 : data.Length + Environment.NewLine.Length, text.Length);
                log.WriteLine($"Complete bounded={bounded} ms={watch.Elapsed.TotalMilliseconds:F2} allocated={bytes}");
            }
        }
    }

    [Fact]
    public async Task IsolatedOpenSshDrainsBothPipesAndRejectsOverflow()
    {
        // Only an explicit loopback fixture with a pinned ephemeral host key.
        if (!int.TryParse(Environment.GetEnvironmentVariable("CE_FIXTURE_PORT"), out var port)) return;
        var key = Environment.GetEnvironmentVariable("CE_FIXTURE_KEY")!;
        var pinned = Convert.FromBase64String(Environment.GetEnvironmentVariable("CE_FIXTURE_HOST")!);
        using var identity = new Renci.SshNet.PrivateKeyFile(key);
        using var client = new Renci.SshNet.SshClient("127.0.0.1", port, "lmsqa", identity);
        client.HostKeyReceived += (_, e) => e.CanTrust = e.HostKey.SequenceEqual(pinned);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await client.ConnectAsync(stop.Token);
        async Task<(string Output, string Error, int ExitCode)> Execute(string text)
        {
            using var command = client.CreateCommand(text);
            return await ManagedHostCommandExecutionService.ExecuteSshCommandAsync(command, null, null, stop.Token);
        }
        var small = await Execute("""python3 -c 'import sys;sys.stdout.write("a"*4095+"🌍"+"b"*50000);sys.stderr.write("e"*20000);sys.exit(7)'""");
        Assert.Equal(7, small.ExitCode);
        Assert.Equal(new string('a',4095)+"🌍"+new string('b',50000), small.Output);
        Assert.Equal(new string('e',20000), small.Error);
        var large = await Execute("head -c 16777217 /dev/zero; head -c 50000 /dev/zero >&2");
        Assert.Equal((string.Empty, CompleteCommandOutput.Failure, -1), large);
        Assert.Equal("finished", (await Execute("printf finished")).Output);
    }
}
