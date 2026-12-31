// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using LinuxMadeSane.Web;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;

namespace LinuxMadeSane.Tests.Web;

public sealed class PortalBrowserGrantTests
{
    private const string Email = "operator@example.test";

    [Fact]
    public void LegacyPortalRequestDoesNotOutliveTheConnectorCeiling()
    {
        using var service = new RemoteLmsTunnelAccessService();
        var grant = service.IssuePortalSession(Email);
        Assert.True(grant.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(Email, service.GetPortalUserEmail(IPAddress.Loopback, grant.SessionToken));
        Assert.False(service.IsAuthorized(IPAddress.Parse("192.0.2.11"), grant.SessionToken));
    }

    [Theory]
    [InlineData("false", "90")]
    [InlineData("invalid", "90")]
    [InlineData("true", "0")]
    [InlineData("true", "121")]
    [InlineData("true", "bad")]
    public void DisabledOrInvalidPolicyDeniesPortalOnly(string enabled, string minutes)
    {
        var config = Configuration();
        config["RemoteAccess:PortalBrowserEnabled"] = enabled;
        config["RemoteAccess:PortalBrowserSessionMinutes"] = minutes;
        using var service = new RemoteLmsTunnelAccessService(config);
        Assert.Null(service.TryIssuePortalSession(Email, null));
        Assert.Throws<UnauthorizedAccessException>(() => service.IssuePortalSession(Email));
        var grant = service.IssueGrant("/hosts");
        var ssh = service.ConsumeGrant(grant.Token)!;
        Assert.Null(service.ConsumeGrant(grant.Token));
        Assert.True(service.IsAuthorized(IPAddress.Loopback, ssh.SessionToken));
        Assert.Null(service.GetPortalUserEmail(IPAddress.Loopback, ssh.SessionToken));
        Assert.Equal("/hosts", ssh.ReturnUrl);
    }

    [Fact]
    public void EarlierExpiryWinsAndExpiredOrInvalidRequestsCannotMintSessions()
    {
        var config = Configuration();
        config["RemoteAccess:PortalBrowserSessionMinutes"] = "10";
        using var service = new RemoteLmsTunnelAccessService(config);
        var now = DateTimeOffset.UtcNow;
        Assert.Null(service.TryIssuePortalSession(Email, now.AddSeconds(-1)));
        Assert.Null(service.TryIssuePortalSession("invalid", now.AddMinutes(5)));
        var shortExpiry = now.AddMinutes(3);
        Assert.Equal(shortExpiry, service.TryIssuePortalSession(Email, shortExpiry)!.ExpiresAtUtc);
        var local = service.TryIssuePortalSession(Email, now.AddHours(8))!;
        Assert.InRange(local.ExpiresAtUtc, now.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(10));
        Assert.False(service.AuthorizeUpdate(IPAddress.Loopback, "localhost", local.SessionToken));
        Assert.Null(service.ConsumeGrant(local.SessionToken));
    }

    [Theory]
    [InlineData("RemoteAccess:PortalBrowserEnabled", "false")]
    [InlineData("RemoteAccess:PortalBrowserSessionMinutes", "15")]
    public void TighteningPolicyClosesPortalRequestsWithoutRevivingOldCookies(string setting, string value)
    {
        var config = Configuration();
        using var service = new RemoteLmsTunnelAccessService(config);
        var grant = service.IssuePortalSession(Email);
        var ssh = service.ConsumeGrant(service.IssueGrant("/").Token)!;
        var request = Request(grant.SessionToken);
        var other = Request(ssh.SessionToken);
        Assert.True(service.TryAuthorizeRequest(request, out var portalRegistration));
        using var active = portalRegistration;
        Assert.True(service.TryAuthorizeRequest(other, out var sshRegistration));
        using var separate = sshRegistration;
        config["Unrelated"] = "1";
        config.Reload();
        Assert.False(request.RequestAborted.IsCancellationRequested);

        config[setting] = value;
        config.Reload();
        Assert.True(request.RequestAborted.IsCancellationRequested);
        Assert.False(other.RequestAborted.IsCancellationRequested);
        Assert.True(service.IsAuthorized(IPAddress.Loopback, ssh.SessionToken));
        Assert.Null(service.GetPortalUserEmail(IPAddress.Loopback, grant.SessionToken));

        config[setting] = null;
        config.Reload();
        Assert.False(service.IsAuthorized(IPAddress.Loopback, grant.SessionToken));
        Assert.NotNull(service.TryIssuePortalSession(Email, null));
    }

    [Fact]
    public async Task ExpiryEndsAnOpenRequestWithoutAnotherNetworkRequest()
    {
        using var service = new RemoteLmsTunnelAccessService();
        var grant = service.TryIssuePortalSession(Email, DateTimeOffset.UtcNow.AddSeconds(1))!;
        var request = Request(grant.SessionToken);
        Assert.True(service.TryAuthorizeRequest(request, out var registration));
        using var active = registration;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var notify = request.RequestAborted.Register(() => ended.TrySetResult());
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(service.IsAuthorized(IPAddress.Loopback, grant.SessionToken));
    }

    [Fact]
    public void CompletedRequestIsDetachedBeforeRevocation()
    {
        var config = Configuration();
        using var service = new RemoteLmsTunnelAccessService(config);
        var request = Request(service.IssuePortalSession(Email).SessionToken);
        Assert.True(service.TryAuthorizeRequest(request, out var finished));
        finished.Dispose();
        config["RemoteAccess:PortalBrowserEnabled"] = "false";
        config.Reload();
        Assert.False(request.RequestAborted.IsCancellationRequested);
        Assert.False(service.TryAuthorizeRequest(request, out _));
    }

    [Fact]
    public async Task EndpointChecksOriginalAndCurrentLoopbackBeforeHonouringLocalPolicy()
    {
        var config = Configuration();
        config["RemoteAccess:PortalBrowserEnabled"] = "false";
        using var service = new RemoteLmsTunnelAccessService(config);
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        request.Request.Host = new HostString("localhost");
        var legacy = new RemoteLmsPortalSessionRequest(Email);
        async Task<int?> Status() => Assert.IsAssignableFrom<IStatusCodeHttpResult>(
            await Program.OpenPortalBrowserSessionAsync(request, service, legacy)).StatusCode;
        Assert.Equal(403, await Status());
        Assert.Equal("no-store", request.Response.Headers.CacheControl.ToString());
        config["RemoteAccess:PortalBrowserEnabled"] = "true";
        config.Reload();
        request.Items[Program.OriginalRequestHostItemKey] = new HostString("external.example.test");
        Assert.Equal(404, await Status());
        request.Items.Clear();
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = IPAddress.Parse("192.0.2.4");
        Assert.Equal(404, await Status());
        request.Items.Clear();
        request.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.4");
        Assert.Equal(404, await Status());
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.IsAssignableFrom<IValueHttpResult>(await Program.OpenPortalBrowserSessionAsync(request, service, legacy));
    }

    private static IConfigurationRoot Configuration() => new ConfigurationBuilder().AddInMemoryCollection().Build();

    private static DefaultHttpContext Request(string token)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers.Cookie = RemoteLmsTunnelAccessService.CookieName + "=" + token;
        context.Features.Set<IHttpRequestLifetimeFeature>(new RequestLifetime());
        return context;
    }

    private sealed class RequestLifetime : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource lifetime = new();
        public CancellationToken RequestAborted { get => lifetime.Token; set => throw new NotSupportedException(); }
        public void Abort() => lifetime.Cancel();
    }
}
