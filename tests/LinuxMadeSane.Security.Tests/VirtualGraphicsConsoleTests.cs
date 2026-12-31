// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net.WebSockets;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.AspNetCore.Http;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualGraphicsConsoleTests
{
    private static readonly Guid Guest = Guid.NewGuid();
    private const string Socket = "/var/lib/libvirt/qemu/domain-3-example/vnc.sock";
    private static string Xml => $"""
        <domain id='3'><uuid>{Guest}</uuid><name>example</name>
         <metadata><managed xmlns="urn:linuxmadesane:virtualisation:1" os="Ubuntu"/></metadata>
         <devices><graphics type='vnc' socket='{Socket}'>
          <listen type='socket' socket='{Socket}'/>
         </graphics></devices>
        </domain>
        """;

    [Fact]
    public void OnlyUnambiguousSameOriginHttpsAndNoDelegatedAccess()
    {
        var http = new DefaultHttpContext();
        http.Request.Host = new HostString("lms.internal", 5443);
        http.Request.Scheme = "https";
        Assert.False(VirtualGraphicsConsole.SameOrigin(http));
        http.Request.Headers.Origin = "https://lms.internal:5443.evil.invalid";
        Assert.False(VirtualGraphicsConsole.SameOrigin(http));
        http.Request.Headers.Origin = "https://lms.internal:5443";
        Assert.True(VirtualGraphicsConsole.SameOrigin(http));
        http.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        Assert.False(VirtualGraphicsConsole.SameOrigin(http));
        http.Request.Headers.Remove("Sec-Fetch-Site");
        http.Items[typeof(ManagementGrant)] = ManagementGrant.Tunnel;
        Assert.False(VirtualGraphicsConsole.SameOrigin(http));
        http.Items.Clear();
        http.Request.Scheme = "http";
        http.Request.Headers.Origin = "http://lms.internal:5443";
        Assert.False(VirtualGraphicsConsole.SameOrigin(http));
    }

    [Fact]
    public void ResetIsBoundToTheActiveViewerAndConnection()
    {
        var http = new DefaultHttpContext();
        http.Request.Host = new HostString("lms.internal", 5443);
        http.Request.Scheme = "https";
        http.Request.Headers.Origin = "https://lms.internal:5443";
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        var user = Guid.NewGuid();
        http.User = new(new System.Security.Claims.ClaimsIdentity(
            [new(System.Security.Claims.ClaimTypes.NameIdentifier, user.ToString())], "test"));
        var session = new VirtualGraphicsConsole.Display(user, "127.0.0.1", http.Request.Host.Value,
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False(session.Matches(http));
        http.Request.Headers["X-LMS-Display"] = session.Connection.ToString();
        Assert.True(session.Matches(http));
        Assert.False((session with { Actor = Guid.NewGuid() }).Matches(http));
        Assert.False((session with { Deadline = DateTimeOffset.UtcNow }).Matches(http));
        Assert.False((session with { Connection = Guid.NewGuid() }).Matches(http));
        Assert.False((session with { Peer = "127.0.0.2" }).Matches(http));
        http.Request.Headers.Origin = "https://other";
        Assert.False(session.Matches(http));
    }

    [Fact]
    public void OpenOnlyTheManagedActiveDomainSocketAsTheRestrictedQemuUser()
    {
        Assert.Equal(Socket, VirtualGraphicsConsole.PrivateDisplay(Guest, Xml));
        var info = VirtualGraphicsConsole.Connector(Socket, useSocat: true);
        Assert.False(info.UseShellExecute);
        Assert.Equal("/usr/bin/sudo", info.FileName);
        Assert.Equal(["-n", "-u", "libvirt-qemu", "--", "/usr/bin/socat", "STDIO", "UNIX-CONNECT:" + Socket], info.ArgumentList);
        Assert.Equal(["-n", "-u", "libvirt-qemu", "--", "/usr/bin/nc.openbsd", "-N", "-U", Socket],
            VirtualGraphicsConsole.Connector(Socket, useSocat: false).ArgumentList);
        foreach (var path in new[] { Socket + ",fork", "/tmp/vnc.sock", Socket.Replace("example", "foo,bar") })
            Assert.Throws<ArgumentException>(() => VirtualGraphicsConsole.Connector(path, true));
        Assert.Null(VirtualGraphicsConsole.PrivateDisplay(Guid.NewGuid(), Xml));
        foreach (var xml in new[] {
            Xml.Replace("id='3'", ""), Xml.Replace("id='3'", "id='2'"), Xml.Replace("managed", "imported"),
            Xml.Replace(Socket, "/run/docker.sock"), Xml.Replace("example", "../outside"),
            Xml.Replace("type='socket'", "type='address'"), Xml.Replace("<graphics ", "<graphics port='5900' "),
            Xml.Replace("</graphics>", "</graphics><graphics type='vnc'/>"), "<not-xml", ""
        }) Assert.Null(VirtualGraphicsConsole.PrivateDisplay(Guest, xml));
    }

    private sealed class Browser(byte[] incoming, WebSocketMessageType kind) : WebSocket
    {
        public readonly MemoryStream Outbound = new();
        private bool read;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override void Dispose() => Outbound.Dispose();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (read) return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            read = true;
            incoming.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(incoming.Length, kind, true));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            Assert.Equal(WebSocketMessageType.Binary, messageType);
            Assert.True(buffer.Count <= 16384);
            Outbound.Write(buffer);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RelayPreservesBinaryBytesWithoutAllowingTextOrUnboundedFrames()
    {
        var input = new byte[] { 0, 255, 128, 65, 13, 10 };
        using var valid = new Browser(input, WebSocketMessageType.Binary);
        using var invalid = new Browser(input, WebSocketMessageType.Text);
        using var relay = new MemoryStream();
        await VirtualGraphicsConsole.Upload(invalid, relay, default);
        Assert.Equal(0, relay.Length);
        await VirtualGraphicsConsole.Upload(valid, relay, default);
        Assert.Equal(input, relay.ToArray());
        var data = new byte[64000];
        new Random(7).NextBytes(data);
        await VirtualGraphicsConsole.Download(valid, new MemoryStream(data), default);
        Assert.Equal(data, valid.Outbound.ToArray());
    }
}
