// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Components.Ui;

public class CaddyListenerTests
{
    private const string LAN = "192.168.50.5";
    private const string Tail = "100.70.12.9";

    [Fact]
    public void SelectingIndividualInterfacesDoesNotWidenOrReintroduceLoopback()
    {
        Assert.Equal(Tail, CaddyListeners.Toggle("", Tail));
        Assert.Equal(Tail, CaddyListeners.Toggle("0.0.0.0", Tail));
        Assert.Equal(LAN, CaddyListeners.Toggle("::", LAN));
        var both = CaddyListeners.Toggle(LAN, Tail);
        Assert.Equal($"{LAN}, {Tail}", both);
        Assert.Equal(LAN, CaddyListeners.Toggle(both, Tail));
        Assert.Equal("", CaddyListeners.Toggle(LAN, LAN));
        Assert.Equal("0.0.0.0", CaddyListeners.Toggle(both, "0.0.0.0"));
    }

    [Fact]
    public void ProcessProtocolAndExactEndpointMustMatch()
    {
        var sockets = CaddyListeners.Parse("""
            tcp LISTEN 0 4096 192.168.50.5:8000 0.0.0.0:* users:(("caddy",pid=125,fd=7))
            tcp LISTEN 0 4096 100.70.12.9:8000 0.0.0.0:* users:(("other-caddy",pid=123,fd=7))
            udp UNCONN 0 4096 100.70.12.9:8000 0.0.0.0:* users:(("caddy",pid=125,fd=8))
            tcp LISTEN 0 4096 *:8443 *:* users:(("caddy",pid=125,fd=9))
            tcp LISTEN 0 4096 [::1]:2019 [::]:* users:(("caddy",pid=125,fd=10))
            """);
        Assert.Equal(4, sockets.Length);
        var state = new CaddyListeners([new(Tail, "tailscale0", "", UiNetworkInterfaceIpScope.Tailscale)], sockets, default);
        Assert.Equal("Listening", state.Status(LAN, 8000));
        Assert.Equal("No matching listener", state.Status(Tail, 8000));
        Assert.Equal("Check wider binding", state.Status(LAN, 8443));
        Assert.Equal("Listening", state.Status("0.0.0.0", 8443));
        Assert.Equal("[::1]:2019", sockets.First().Endpoint);
        Assert.Contains("Tailscale", state.Network(Tail));
        Assert.Contains("startup", state.Guidance(Tail));
        Assert.Equal("Status unknown", (state with { Sockets = null }).Status(Tail, 8000));
    }
}
