// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net.WebSockets;
using System.Text;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Web.Services.RemoteDesktop;

namespace LinuxMadeSane.Web.NativeWorkspace;

// An explicit application open can resume a disconnected WTS session. The existing
// Remote Desktop bridge owns credentials, authorisation, expiry and cleanup.
// The browser only receives the selected app from the paired Windows agent.
internal static class SessionResume
{
    internal static async Task<bool> ResumeAsync(HttpContext context, ApplicationDirectory directory,
        Connection agent, Guid owner, string binding, DateTimeOffset revision, DateTimeOffset expires, string? item)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, agent.Stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var services = context.RequestServices;
        var log = services.GetRequiredService<ILogger<ApplicationDirectory>>();
        var sessions = services.GetRequiredService<RemoteDesktopSessionRegistry>();
        RemoteDesktopSession? session = null;
        var acquired = false;
        try
        {
            await agent.ResumeGate.WaitAsync(ct);
            acquired = true;
            // A second application may have been opened during the same reconnect.
            if (directory.SessionReady(agent)) return true;
            if (directory.Resumable(owner, agent.Host.Id, item) != agent || agent.Host.Desktop is not Guid id) return false;
            var desktop = await services.GetRequiredService<IRemoteDesktopConnectionStore>().GetAccessibleAsync(id, agent.Host.Owner, ct);
            if (desktop is not { Protocol: RemoteDesktopProtocol.Rdp, Options.ManagedLmsDesktop: false, Options.ReadOnly: false }
                || !directory.CanResumeDesktop(agent.Host.Id, item, owner, id, desktop.OwnerUserId) ||
                sessions.Active.Any(s => s.Connection.Id == id)) return false;
            var runtime = services.GetRequiredService<RemoteDesktopRuntime>();
            var shutdown = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            session = sessions.Create(desktop, binding, expires, revision,
                owner == Guid.Empty ? context.Connection.RemoteIpAddress?.ToString() : null,
                owner == Guid.Empty ? context.Request.Host.Host : null, viewerId: owner,
                application: (agent.Host.Id, item));
            await runtime.BootstrapAsync(session, sessions.Issue(session), ct);
            if (directory.Resumable(owner, agent.Host.Id, item) != agent) return directory.SessionReady(agent);
            var active = session;
            Task pump;
            // Do not retain the launch request, its cookies or its scoped services.
            using (ExecutionContext.SuppressFlow())
                pump = Task.Run(() => HoldAsync(directory, agent, sessions, active, runtime.EngineUri, log, shutdown));
            while (!pump.IsCompleted && !active.Revoked.IsCancellationRequested)
            {
                if (directory.SessionReady(agent))
                {
                    session = null; // HoldAsync now owns the lifetime.
                    return true;
                }
                await Task.Delay(200, ct);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Workspace resume failed ({Failure})", ex.GetType().Name);
        }
        finally
        {
            if (session != null) sessions.Revoke(session);
            if (acquired) agent.ResumeGate.Release();
        }
        return false;
    }

    static async Task HoldAsync(ApplicationDirectory directory, Connection agent, RemoteDesktopSessionRegistry sessions,
        RemoteDesktopSession session, Uri engine, ILogger log, CancellationToken shutdown)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown, session.Revoked.Token);
        var ct = lifetime.Token;
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("guacamole");
        socket.Options.Proxy = null;
        try
        {
            var d = session.Connection;
            var uri = new UriBuilder(new Uri(engine, "websocket-tunnel")) {
                Scheme = "ws", Query = "token=" + Uri.EscapeDataString(session.GuacamoleToken) +
                $"&GUAC_DATA_SOURCE=lms&GUAC_ID={d.Id}&GUAC_TYPE=c&GUAC_WIDTH={d.Options.Width}&GUAC_HEIGHT={d.Options.Height}&GUAC_DPI=96&GUAC_AUDIO=audio%2FL16"
            }.Uri;
            await socket.ConnectAsync(uri, ct);
            var idle = DateTimeOffset.UtcNow;
            bool started = false;
            await DrainAsync(socket, () => directory.KeepSession(ref agent, ref started, ref idle), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Workspace desktop transport ended ({Failure})", ex.GetType().Name);
        }
        finally { sessions.Revoke(session); }
    }

    // As in tests/NativeDesktopView, acknowledge sync instructions. Never decode,
    // store or forward desktop frames or mixed sound. Negotiating an RDP speaker
    // lets apps render on headless hosts. Only process loopback reaches viewers.
    // No keyboard, pointer or clipboard path.
    static async Task DrainAsync(WebSocket socket, Func<bool> keepSession, CancellationToken ct)
    {
        var buffer = new byte[32768];
        var parser = new SyncReader();
        // A still desktop may emit no sync instructions. Match Guacamole.Client's
        // five-second nop and keep both kinds of writes on this one send loop.
        int ticks = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = timer.WaitForNextTickAsync(ct).AsTask();
        var pending = socket.ReceiveAsync(buffer.AsMemory(), ct).AsTask();
        while (true)
        {
            await Task.WhenAny(tick, pending);
            if (tick.IsCompleted)
            {
                if (!await tick) return;
                if (!keepSession())
                {
                    // End the tunnel explicitly before closing the socket. Otherwise
                    // guacd waits for a timeout and Windows keeps reporting Ready.
                    using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    end.CancelAfter(TimeSpan.FromSeconds(2));
                    await socket.SendAsync("10.disconnect;"u8.ToArray(), WebSocketMessageType.Text, true, end.Token);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, end.Token);
                    try { await pending.WaitAsync(end.Token); }
                    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
                    return;
                }
                if (++ticks == 5)
                {
                    await socket.SendAsync("3.nop;"u8.ToArray(), WebSocketMessageType.Text, true, ct);
                    ticks = 0;
                }
                tick = timer.WaitForNextTickAsync(ct).AsTask();
            }
            if (!pending.IsCompleted) continue;
            var message = await pending;
            if (message.MessageType != WebSocketMessageType.Text) return;
            for (int i = 0; i < message.Count; i++)
                if (parser.Push(buffer[i]) is string ack)
                    await socket.SendAsync(Encoding.ASCII.GetBytes(ack), WebSocketMessageType.Text, true, ct);
            pending = socket.ReceiveAsync(buffer.AsMemory(), ct).AsTask();
        }
    }

    // Lengths count Unicode characters. Ignore continuation bytes and skip large
    // image fields in place, including those split across WebSocket fragments.
    internal sealed class SyncReader
    {
        int field, length, digits;
        bool data, sync, audio;
        readonly StringBuilder value = new();
        string? timestamp;
        internal string? Push(byte b)
        {
            if ((b & 0xc0) == 0x80) return null;
            if (!data)
            {
                if (b is >= 48 and <= 57 && ++digits <= 8) length = length * 10 + b - 48;
                else if (b == '.' && digits > 0) data = true;
                else throw new InvalidDataException();
                return null;
            }
            if (length > 0)
            {
                length--;
                if ((field == 0 || field == 1 && (sync || audio)) && value.Length < 32) value.Append((char)b);
                return null;
            }
            if (b != ',' && b != ';') throw new InvalidDataException();
            if (field == 0)
            {
                var opcode = value.ToString();
                if (opcode is "error" or "disconnect") throw new InvalidDataException();
                sync = opcode == "sync";
                audio = opcode == "audio";
            }
            if (field == 1 && (sync || audio)) timestamp = value.ToString();
            value.Clear();
            data = false;
            digits = 0;
            field++;
            if (b == ',') return null;
            field = 0;
            if (!sync && !audio) return null;
            if (timestamp is not {Length: >0 and <=20} || !timestamp.All(char.IsAsciiDigit)) throw new InvalidDataException();
            var reply = audio ? $"3.ack,{timestamp.Length}.{timestamp},2.OK,1.0;" : $"4.sync,{timestamp.Length}.{timestamp};";
            timestamp = null;
            return reply;
        }
    }
}
