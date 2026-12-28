// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace LinuxMadeSane.Web.NativeWorkspace;

// Only the Playwright pipe and one private stream per published destination cross
// this boundary. No host network, Docker socket, shared profile or LMS environment.
[SupportedOSPlatform("linux")]
internal sealed class BrowserSandbox : IAsyncDisposable
{
    // Multi-architecture manifest for mcr.microsoft.com/playwright:v1.64.1-noble.
    internal const string Image = "mcr.microsoft.com/playwright@sha256:2f05f8a734509a7b3f26a912639488ee08f58a7b292d14d62271bcff9038768f";
    private const UnixFileMode ReadAll = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const string Docker = "/usr/bin/docker";
    private const string Daemon = "unix:///var/run/docker.sock";
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "Resources", "ApplicationWorkspace");
    private static readonly SemaphoreSlim Pull = new(1, 1);
    private readonly string name = "lms-workspace-" + Guid.NewGuid().ToString("N");
    private readonly string root = Directory.CreateTempSubdirectory("lms-web-").FullName;
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> listeners = [];
    private readonly HashSet<Task> connections = [];
    private bool sudo;
    private bool prepared;
    public string Executable => Path.Combine(root, "launch");

    internal static bool Installed => File.Exists(Docker) && File.Exists("/var/run/docker.sock");

    private async Task<bool> DockerAsync(CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(sudo ? "/usr/bin/sudo" : Docker)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (sudo) { start.ArgumentList.Add("-n"); start.ArgumentList.Add(Docker); }
        start.ArgumentList.Add("--host=" + Daemon);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(args[0] == "pull" ? 240 : 8));
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token), process.WaitForExitAsync(timeout.Token));
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    public async Task PrepareAsync(WebPublication app, Func<Task> onPull, CancellationToken ct)
    {
        if (!Installed || app.Additional.Length > 4) throw new InvalidOperationException();
        // Respect direct socket access first. Only a fixed local Docker CLI may run
        // with the host's existing sudo policy. No user-controlled Docker options.
        if (!await DockerAsync(ct, "version", "--format={{.Server.Version}}"))
        {
            sudo = true;
            if (!await DockerAsync(ct, "version", "--format={{.Server.Version}}")) throw new InvalidOperationException();
        }
        if (!await DockerAsync(ct, "image", "inspect", Image))
        {
            await onPull();
            await Pull.WaitAsync(ct);
            try
            {
                if (!await DockerAsync(ct, "image", "inspect", Image) && !await DockerAsync(ct, "pull", Image))
                    throw new InvalidOperationException();
            }
            finally { Pull.Release(); }
        }
        var mounts = Directory.CreateDirectory(Path.Combine(root, "relay")).FullName;
        // The parent stays 0700. Inside the read-only bind mount the unprivileged
        // container UID needs directory traversal and permission to connect.
        File.SetUnixFileMode(mounts, ReadAll | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        var relay = Path.Combine(mounts, "browser.cjs");
        File.Copy(Path.Combine(Assets, "browser.cjs"), relay);
        File.SetUnixFileMode(relay, ReadAll);
        var index = 0;
        foreach (var service in app.Origins)
        {
            var ip = IPAddress.Parse(service.Target);
            if (!WebOrigin.Internal(ip) || service.Uri.Scheme is not ("http" or "https") ||
                service.Uri.Port is < 1 or 2019 or 2375 or 2376) throw new InvalidOperationException();
            var path = Path.Combine(mounts, "s" + index++);
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(path));
                File.SetUnixFileMode(path, ReadAll | UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
                listener.Listen(16);
                listeners.Add(ListenAsync(listener, new(ip, service.Uri.Port), stop.Token));
            }
            catch { listener.Dispose(); throw; }
        }
        // Chromium's Playwright transport is a pair of inherited descriptors. The
        // wrapper connects them to Docker stdin/stdout, without allocating a tty.
        static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
        var command = $"""
            #!/bin/sh
            exec {(sudo ? "/usr/bin/sudo -n " : "")}{Docker} --host={Daemon} run --rm --init -i --pull=never \
              --name={name} --label=com.linuxmadesane.workspace=browser --network=none \
              --read-only --cap-drop=ALL --security-opt=no-new-privileges --user=1000:1000 \
              --security-opt={Quote("seccomp=" + Path.Combine(Assets, "chromium-seccomp.profile"))} \
              --cpus=1 --memory=768m --memory-swap=768m --pids-limit=192 --shm-size=128m \
              --ulimit core=0 --log-driver=none --tmpfs /tmp:rw,nosuid,nodev,noexec,size=256m,mode=1777 \
              --env HOME=/tmp --mount {Quote("type=bind,src=" + mounts + ",dst=/run/lms,readonly")} \
              --entrypoint=/usr/bin/timeout {Image} -k 3 3600 /usr/bin/node /run/lms/browser.cjs "$@" <&3 >&4
            """;
        await File.WriteAllTextAsync(Executable, command + "\n", ct);
        File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        prepared = true;
    }

    private async Task ListenAsync(Socket listener, IPEndPoint destination, CancellationToken ct)
    {
        using (listener)
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptAsync(ct);
                lock (connections)
                {
                    connections.RemoveWhere(t => t.IsCompleted);
                    if (connections.Count >= 64) { client.Dispose(); continue; }
                    connections.Add(ForwardAsync(client, destination, ct));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task ForwardAsync(Socket client, IPEndPoint destination, CancellationToken ct)
    {
        using var source = new NetworkStream(client, ownsSocket:true);
        using var target = new Socket(destination.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            connection.CancelAfter(TimeSpan.FromSeconds(10));
            await target.ConnectAsync(destination, connection.Token);
            connection.CancelAfter(Timeout.Infinite);
            using var remote = new NetworkStream(target);
            var outbound = source.CopyToAsync(remote, 32768, connection.Token);
            var inbound = remote.CopyToAsync(source, 32768, connection.Token);
            await Task.WhenAny(outbound, inbound);
            await connection.CancelAsync();
            await Task.WhenAll(outbound, inbound);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await Task.WhenAll(listeners);
            await Task.WhenAll(connections);
        }
        finally
        {
            stop.Dispose();
            try
            {
                // Normally --rm already removed it. Cover aborted starts and a
                // disconnected Playwright driver without touching any other window.
                if (prepared) await DockerAsync(CancellationToken.None, "rm", "-f", name);
            }
            finally { Directory.Delete(root, recursive:true); }
        }
    }
}
