// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LinuxMadeSane.Web.Services.RemoteDesktop;

internal static class AppleScreenSharing
{
    private const byte Ard = 30;
    private static readonly byte[] Version38 = "RFB 003.008\n"u8.ToArray();
    private static readonly byte[] Version37 = "RFB 003.007\n"u8.ToArray();

    internal static void ValidateCredential(string username, string password)
    {
        // LibVNCClient uses two 64-byte NUL-terminated fields in its ARD response.
        if (username.Contains('\0') || password.Contains('\0') || Encoding.UTF8.GetByteCount(username) > 63 || Encoding.UTF8.GetByteCount(password) > 63)
            throw new InvalidOperationException("Apple ARD requires account credentials of at most 63 UTF-8 bytes without null characters.");
    }

    // Stop before selecting any mechanism. Discovery never submits a credential.
    private static async Task<byte[]> ReadOfferAsync(Stream target, CancellationToken ct)
    {
        var banner = new byte[12];
        await target.ReadExactlyAsync(banner, ct);
        if (!banner.AsSpan(0, 8).SequenceEqual("RFB 003."u8) || banner[11] != '\n' ||
            !System.Buffers.Text.Utf8Parser.TryParse(banner.AsSpan(8, 3), out ushort minor, out int digits) || digits != 3 || minor < 7)
            throw new InvalidDataException("The service did not offer a VNC version compatible with Apple ARD.");
        var version = minor == 7 ? Version37 : Version38;
        await target.WriteAsync(version, ct);
        var count = new byte[1];
        await target.ReadExactlyAsync(count, ct);
        var types = new byte[count[0]];
        await target.ReadExactlyAsync(types, ct);
        if (!types.Contains(Ard))
            throw new InvalidDataException("Apple account authentication (type 30) is unavailable. Check Screen Sharing and the authorised account on the Mac.");
        return version;
    }

    internal static async Task<string> TestAsync(IPAddress target, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient(target.AddressFamily);
        try
        {
            await socket.ConnectAsync(target, port, timeout.Token);
            await ReadOfferAsync(socket.GetStream(), timeout.Token);
            return "Protocol identified. The server offers Apple account authentication (type 30). Connect to verify the account.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("Apple Screen Sharing timed out. Check the address, port and network path."); }
        catch (SocketException) { throw new InvalidOperationException("Cannot reach the Mac. Check its address, port and Screen Sharing settings."); }
        catch (EndOfStreamException) { throw new InvalidOperationException("The server closed the connection before advertising Apple authentication."); }
    }

    // Pin the method on this very socket. A prior test of another connection
    // cannot prevent stock LibVNCClient from choosing legacy VNC or no auth.
    internal static async Task NegotiateAsync(Stream guacd, Stream target, CancellationToken ct)
    {
        var version = await ReadOfferAsync(target, ct);
        await guacd.WriteAsync(version, ct);
        var reply = new byte[version.Length];
        await guacd.ReadExactlyAsync(reply, ct);
        if (!reply.SequenceEqual(version)) throw new InvalidDataException("Incompatible VNC negotiation.");
        await guacd.WriteAsync(new byte[] { 1, Ard }, ct);
        var selected = new byte[1];
        await guacd.ReadExactlyAsync(selected, ct);
        if (selected[0] != Ard) throw new InvalidDataException("Apple authentication was not selected.");
        await target.WriteAsync(selected, ct);

        // The two public key fields and encrypted response pass through untouched.
        // Read the fixed-size security result before switching to the opaque desktop stream.
        var header = new byte[4];
        await target.ReadExactlyAsync(header, ct);
        await guacd.WriteAsync(header, ct);
        var width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        await ForwardAsync(target, guacd, 2 * width, ct);
        await ForwardAsync(guacd, target, 128 + width, ct);
        var result = new byte[4];
        await target.ReadExactlyAsync(result, ct);
        if (BinaryPrimitives.ReadUInt32BigEndian(result) != 0)
            throw new InvalidDataException("The Mac rejected the account. Check the saved username, password and Screen Sharing permission.");
        await guacd.WriteAsync(result, ct);
    }

    private static async Task ForwardAsync(Stream from, Stream to, int length, CancellationToken ct)
    {
        var buffer = new byte[length];
        await from.ReadExactlyAsync(buffer, ct);
        await to.WriteAsync(buffer, ct);
    }
}
