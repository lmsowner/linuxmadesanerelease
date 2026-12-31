// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Diagnostics;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// One ephemeral console per circuit. The browser never chooses a host device, URI, or command.
public sealed class VirtualSerialConsole(ILinuxCommandRunner runner, IHostAdministrationContext access,
    ILogger<VirtualSerialConsole> log) : CircuitHandler
{
    private sealed class Session(Guid handle, CancellationTokenSource lifetime)
    {
        public Guid Handle => handle;
        public Guid Actor { get; set; }
        public CancellationToken Token { get; } = lifetime.Token;
        public SemaphoreSlim Input { get; } = new(1, 1);
        public StreamWriter? Writer { get; set; }
        public void Stop()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
    private Session? active;

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Volatile.Read(ref active)?.Stop();
        return Task.CompletedTask;
    }

    internal static ProcessStartInfo Terminal(Guid guest)
    {
        // virsh console requires a PTY. util-linux script allocates it without a transcript.
        // Its command is constant. The only variable is a server-formatted UUID, never terminal input.
        var start = new ProcessStartInfo("/usr/bin/script")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = "/"
        };
        start.Environment.Clear();
        start.Environment["SHELL"] = "/bin/sh";
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["TERM"] = "xterm-256color";
        start.Environment["LMS_GUEST"] = guest.ToString("D");
        const string command = "/usr/bin/virsh --connect qemu:///system console \"$LMS_GUEST\" --safe 2>/dev/null";
        foreach (var item in new[] { "--quiet", "--return", "--echo", "never", "--command",
            File.Exists("/usr/bin/sudo") ? "exec /usr/bin/sudo -n -- " + command : "exec " + command, "/dev/null" })
            start.ArgumentList.Add(item);
        return start;
    }

    private async Task CheckGuest(Guid guest, CancellationToken token)
    {
        var result = await runner.RunAsync(new LinuxCommandRequest("virsh",
            ["--readonly", "--connect", "qemu:///system", "dumpxml", guest.ToString("D")],
            true, TimeSpan.FromSeconds(5), "Check guest serial console") { OutputTailCharacters = 256 * 1024 }, false, token);
        var xml = result is { ExitCode: 0, StreamingOutputTruncated: false }
            ? InventoryReader.Xml(result.StandardOutput) : null;
        if (xml?.Name != "domain" || !Guid.TryParse(xml.Element("uuid")?.Value, out var id) || id != guest
            || !int.TryParse(xml.Attribute("id")?.Value, out var number) || number < 1
            || xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) == null
            || (string?)xml.Element("devices")?.Element("console")?.Attribute("type") != "pty")
            throw new InvalidOperationException("Start a managed machine with a serial console first.");
    }

    private async Task Monitor(Session session)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(session.Token))
                if (await access.GetAdministratorIdAsync(session.Token) != session.Actor) return;
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        finally { session.Stop(); }
    }

    public async Task InputAsync(Guid handle, string input)
    {
        var session = Volatile.Read(ref active);
        if (session == null || handle != session.Handle || session.Writer == null || session.Token.IsCancellationRequested) return;
        if (string.IsNullOrEmpty(input) || input.Length > 8192) return;
        try
        {
            await session.Input.WaitAsync(session.Token);
            try
            {
                if (session.Writer == null || session.Token.IsCancellationRequested) return;
                if (await access.GetAdministratorIdAsync(session.Token) != session.Actor) { session.Stop(); return; }
                await session.Writer.WriteAsync(input.AsMemory(), session.Token);
                await session.Writer.FlushAsync(session.Token);
            }
            finally { session.Input.Release(); }
        }
        catch (Exception) { session.Stop(); }
    }

    // sudo can allocate a second PTY. Killing script alone can leave virsh attached
    // to the guest. Send virsh's local Ctrl+] escape before closing the outer PTY.
    private static async Task Detach(Session session, Process process)
    {
        if (process.HasExited) return;
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await session.Input.WaitAsync(grace.Token);
            try
            {
                session.Writer = null;
                await process.StandardInput.WriteAsync("\u001d".AsMemory(), grace.Token);
                await process.StandardInput.FlushAsync(grace.Token);
                process.StandardInput.Close();
            }
            finally { session.Input.Release(); }
            await process.WaitForExitAsync(grace.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException)
        {
            // Only our local terminal wrapper may be signalled.
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    public Task RunAsync(Guid handle, Guid guest, Func<string, CancellationToken, Task> display, CancellationToken token) =>
        RunAsync(handle, guest, display, token, Process.Start, TimeSpan.FromMinutes(10));

    internal async Task RunAsync(Guid handle, Guid guest, Func<string, CancellationToken, Task> display,
        CancellationToken token, Func<ProcessStartInfo, Process?> start, TimeSpan limit)
    {
        if (handle == Guid.Empty || guest == Guid.Empty) throw new ArgumentException("Missing session or guest.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(limit);
        var session = new Session(handle, lifetime);
        if (Interlocked.CompareExchange(ref active, session, null) != null)
            throw new InvalidOperationException("A console is already open.");
        try
        {
            var actor = await VirtualOperations.RequireAdministrator(access, session.Token);
            session.Actor = actor;
            await CheckGuest(guest, session.Token);
            if (await access.GetAdministratorIdAsync(session.Token) != actor) throw new UnauthorizedAccessException();
            session.Token.ThrowIfCancellationRequested();
            using var process = start(Terminal(guest)) ?? throw new InvalidOperationException();
            log.LogInformation("Serial console requested by {Actor} for guest {Guest}", actor, guest);
            var monitor = Monitor(session);
            try
            {
                session.Writer = process.StandardInput;
                var buffer = new char[4096];
                while (await process.StandardOutput.ReadAsync(buffer.AsMemory(), session.Token) is > 0 and var count)
                    await display(new string(buffer, 0, count), session.Token);
                await process.WaitForExitAsync(session.Token);
                if (process.ExitCode != 0) throw new InvalidOperationException("Console unavailable.");
            }
            finally
            {
                session.Stop();
                await Detach(session, process);
                log.LogInformation("Serial console closed for {Actor} on guest {Guest}", actor, guest);
                await monitor;
            }
        }
        finally { Interlocked.CompareExchange(ref active, null, session); }
    }
}
