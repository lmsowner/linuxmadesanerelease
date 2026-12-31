// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Net.Sockets;
using System.Text;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class LocalJournalRotationTests
{
    [Theory]
    [InlineData("rotated", LocalJournalRotation.Outcome.Rotated)]
    [InlineData("denied", LocalJournalRotation.Outcome.Denied)]
    [InlineData("unavailable", LocalJournalRotation.Outcome.Unavailable)]
    [InlineData("unknown", LocalJournalRotation.Outcome.Unknown)]
    [InlineData("stale", LocalJournalRotation.Outcome.Unknown)]
    [InlineData("lost", LocalJournalRotation.Outcome.Unknown)]
    public async Task FixedOperationRequiresMatchingReceipt(string response, LocalJournalRotation.Outcome expected)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var endpoint = new UnixDomainSocketEndPoint(Path.Combine(directory.FullName, "j"));
            using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(endpoint);
            server.Listen(1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var call = LocalJournalRotation.ExchangeAsync(endpoint, timeout.Token);
            using var peer = await server.AcceptAsync(timeout.Token);
            using var stream = new NetworkStream(peer);
            using var reader = new StreamReader(stream);
            var wire = await reader.ReadToEndAsync(timeout.Token);
            Assert.Matches(@"^LMS/1 ROTATE local-journal [0-9a-f]{32}\n\z", wire);
            var id = Guid.ParseExact(wire.Trim().Split(' ')[3], "N");
            if (response != "lost")
            {
                var receipt = response == "stale" ? $"{Guid.NewGuid():N} rotated\n" : $"{id:N} {response}\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(receipt), timeout.Token);
            }
            peer.Shutdown(SocketShutdown.Send);
            Assert.Equal((id, expected), await call);
        }
        finally { directory.Delete(true); }
    }
}
