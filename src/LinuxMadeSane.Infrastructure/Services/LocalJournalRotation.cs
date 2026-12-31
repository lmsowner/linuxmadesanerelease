// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Net.Sockets;
using System.Text;

namespace LinuxMadeSane.Infrastructure.Services;

// Console-only pilot. There is deliberately no host, path, command, UID or
// policy input. The socket service authorises the real local peer.
public static class LocalJournalRotation
{
    public enum Outcome { Rotated, Denied, Unavailable, Unknown, Synced }

    public static Task<(Guid Request, Outcome Result)> RotateAsync(CancellationToken cancellationToken) =>
        OperatingSystem.IsLinux()
            ? ExchangeAsync(new UnixDomainSocketEndPoint("/run/lms-journal-rotation.sock"), cancellationToken)
            : Task.FromResult((Guid.NewGuid(), Outcome.Unavailable));

    public static Task<(Guid Request, Outcome Result)> SyncAsync(CancellationToken cancellationToken) =>
        OperatingSystem.IsLinux()
            ? ExchangeAsync(new UnixDomainSocketEndPoint("/run/lms-journal-rotation.sock"), cancellationToken, sync: true)
            : Task.FromResult((Guid.NewGuid(), Outcome.Unavailable));

    internal static async Task<(Guid Request, Outcome Result)> ExchangeAsync(
        UnixDomainSocketEndPoint endpoint, CancellationToken cancellationToken, bool sync = false)
    {
        var id = Guid.NewGuid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var submitted = false;
        try
        {
            await socket.ConnectAsync(endpoint, deadline.Token);
            using var stream = new NetworkStream(socket);
            var verb = sync ? "SYNC" : "ROTATE";
            var request = Encoding.ASCII.GetBytes($"LMS/1 {verb} local-journal {id:N}\n");
            submitted = true;
            await stream.WriteAsync(request, deadline.Token);
            socket.Shutdown(SocketShutdown.Send);
            var reply = new byte[64];
            var used = 0;
            while (used < reply.Length)
            {
                var read = await stream.ReadAsync(reply.AsMemory(used), deadline.Token);
                if (read == 0) break;
                used += read;
            }

            var response = Encoding.ASCII.GetString(reply, 0, used);
            if (sync && response == $"{id:N} synced\n") return (id, Outcome.Synced);
            if (!sync && response == $"{id:N} rotated\n") return (id, Outcome.Rotated);
            if (response == $"{id:N} denied\n") return (id, Outcome.Denied);
            if (response == $"{id:N} unavailable\n") return (id, Outcome.Unavailable);
            return (id, Outcome.Unknown);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // Neither a lost receipt nor cancellation proves that the requested operation failed.
            return (id, submitted ? Outcome.Unknown : Outcome.Unavailable);
        }
    }
}
