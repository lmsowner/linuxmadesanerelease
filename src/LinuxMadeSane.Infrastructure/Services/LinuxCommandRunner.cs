// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class LinuxCommandRunner(ILogger<LinuxCommandRunner> logger) : ILinuxCommandRunner, IStreamingLinuxCommandRunner
{
    public async Task<LinuxCommandResult> RunAsync(
        LinuxCommandRequest request,
        bool dryRun,
        CancellationToken cancellationToken = default)
        => await RunCoreAsync(request, dryRun, null, cancellationToken);

    public async Task<LinuxCommandResult> RunStreamingAsync(
        LinuxCommandRequest request,
        bool dryRun,
        Action<LinuxCommandOutput> onOutput,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onOutput);
        return await RunCoreAsync(request, dryRun, onOutput, cancellationToken);
    }

    private async Task<LinuxCommandResult> RunCoreAsync(
        LinuxCommandRequest request,
        bool dryRun,
        Action<LinuxCommandOutput>? onOutput,
        CancellationToken cancellationToken)
    {
        var commandText = RenderCommand(request);
        var operationLabel = request.RequiresSudo ? "privileged" : "standard";
        var startedAt = DateTimeOffset.UtcNow;
        ProcessStartInfo? startInfo = null;
        Process? process = null;

        logger.LogDebug("Linux command requested: {Operation}", operationLabel);

        if (dryRun)
        {
            return new LinuxCommandResult(
                commandText,
                0,
                string.Empty,
                string.Empty,
                startedAt,
                DateTimeOffset.UtcNow,
                true);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Timeout > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(request.Timeout);
        }

        try
        {
            startInfo = BuildStartInfo(request);
            process = new Process { StartInfo = startInfo };
            process.Start();

            using var output = process.StandardOutput;
            using var error = process.StandardError;
            async Task<CapturedOutput> ReadPipeAsync(StreamReader reader, bool isError)
            {
                try
                {
                    if (onOutput is not null)
                        return await StreamingCommandOutput.ReadAsync(reader, isError, onOutput, timeoutCts.Token);
                    return await ReadOutputAsync(reader, request.OutputTailCharacters, timeoutCts.Token);
                }
                catch
                {
                    // A failed callback stops draining its pipe. Do not wait on a blocked writer.
                    TryKillProcessTree(process);
                    throw;
                }
            }

            var inputTask = WriteStandardInputAsync(process, request.StandardInputBytes, timeoutCts.Token);
            var stdoutTask = ReadPipeAsync(output, false);
            var stderrTask = ReadPipeAsync(error, true);

            await process.WaitForExitAsync(timeoutCts.Token);

            await Task.WhenAll(inputTask, stdoutTask, stderrTask);
            var stdout = stdoutTask.Result;
            var stderr = stderrTask.Result;

            if (onOutput == null && request.OutputTailCharacters is not > 0 && (stdout.Truncated || stderr.Truncated))
            {
                return new LinuxCommandResult(commandText, -1, string.Empty, CompleteCommandOutput.Failure,
                    startedAt, DateTimeOffset.UtcNow, false) { StreamingOutputTruncated = true };
            }

            logger.LogDebug("Linux command completed: {Operation} => {ExitCode}", operationLabel, process.ExitCode);

            return new LinuxCommandResult(
                commandText,
                process.ExitCode,
                stdout.Text,
                stderr.Text,
                startedAt,
                DateTimeOffset.UtcNow,
                false) { StreamingOutputTruncated = stdout.Truncated || stderr.Truncated };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            logger.LogWarning("Linux command timed out: {Operation}", operationLabel);

            return new LinuxCommandResult(
                commandText,
                124,
                string.Empty,
                $"Command timed out after {request.Timeout}.",
                startedAt,
                DateTimeOffset.UtcNow,
                false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            logger.LogWarning("Linux command cancelled: {Operation}", operationLabel);
            throw;
        }
        catch (Win32Exception exception) when (IsExecutableMissing(exception))
        {
            var executableName = startInfo?.FileName ?? request.FileName;
            var message = $"Command '{executableName}' was not found on this LMS host.";

            logger.Log(request.IsOptionalExternalTool ? LogLevel.Debug : LogLevel.Warning,
                "Linux command executable was not found: {Operation}", operationLabel);

            return new LinuxCommandResult(
                commandText,
                127,
                string.Empty,
                message,
                startedAt,
                DateTimeOffset.UtcNow,
                false);
        }
        catch (Exception exception)
        {
            TryKillProcessTree(process);
            logger.LogError("Linux command failed before completion: {Operation} ({ErrorType})", operationLabel, exception.GetType().Name);

            return new LinuxCommandResult(
                commandText,
                -1,
                string.Empty,
                exception.Message,
                startedAt,
                DateTimeOffset.UtcNow,
                false);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task<CapturedOutput> ReadOutputAsync(
        StreamReader reader,
        int? tailCharacters,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        if (tailCharacters is > 0)
        {
            tailCharacters = Math.Min(tailCharacters.Value, 1024 * 1024);
            var buffer = new char[4096];
            var truncated = false;
            int size;
            while ((size = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            {
                output.Append(buffer, 0, size);
                if (output.Length <= tailCharacters.Value) continue;
                output.Remove(0, output.Length - tailCharacters.Value);
                truncated = true;
            }
            var tail = output.ToString();
            if (!truncated) return new(tail, false);
            var newline = tail.IndexOf('\n');
            return new(newline >= 0 ? "[Earlier output omitted]\n" + tail[(newline + 1)..] : "[Oversized log line omitted]", true);
        }

        var complete = await CompleteCommandOutput.CopyAsync(reader, output, true, null, cancellationToken);
        return new(output.ToString(), !complete);
    }

    private static void TryKillProcessTree(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process was never started or exited between checks.
        }
        catch (Win32Exception)
        {
            // Best effort only: preserve the original timeout or cancellation result.
        }
    }

    private static bool IsExecutableMissing(Win32Exception exception) =>
        exception.NativeErrorCode == 2 ||
        exception.Message.Contains("No such file", StringComparison.OrdinalIgnoreCase);

    private static ProcessStartInfo BuildStartInfo(LinuxCommandRequest request)
    {
        var requiresSudo = request.RequiresSudo && !IsCurrentProcessRoot();
        var startInfo = new ProcessStartInfo
        {
            FileName = requiresSudo ? "sudo" : request.FileName,
            RedirectStandardInput = request.StandardInputBytes is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        if (requiresSudo)
        {
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add(request.FileName);
        }

        for (var index = 0; index < request.Arguments.Count; index++)
        {
            startInfo.ArgumentList.Add(request.Arguments[index]);
        }

        return startInfo;
    }

    private static async Task WriteStandardInputAsync(
        Process process,
        byte[]? inputBytes,
        CancellationToken cancellationToken)
    {
        if (inputBytes is null)
        {
            return;
        }

        try
        {
            await process.StandardInput.BaseStream.WriteAsync(inputBytes, cancellationToken);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    private static string RenderCommand(LinuxCommandRequest request)
    {
        var builder = new StringBuilder();
        if (request.RequiresSudo && !IsCurrentProcessRoot())
        {
            builder.Append("sudo -n ");
        }

        builder.Append(request.FileName);
        for (var index = 0; index < request.Arguments.Count; index++)
        {
            builder.Append(' ');
            builder.Append(request.SensitiveArgumentIndexes?.Contains(index) == true
                ? "'<redacted>'"
                : Quote(request.Arguments[index]));
        }

        return builder.ToString();
    }

    internal static bool IsCurrentProcessRoot()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return GetEffectiveUserId() == 0;
        }

        return string.Equals(Environment.UserName, "root", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    private static string Quote(string value)
    {
        if (value.Length == 0)
        {
            return "''";
        }

        return value.Any(char.IsWhiteSpace) || value.Contains('"') || value.Contains('\'')
            ? $"'{value.Replace("'", "'\"'\"'")}'"
            : value;
    }
}
