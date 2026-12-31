// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Security;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Infrastructure.Services.Storage;
using LinuxMadeSane.Infrastructure.Stores;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Web;

public sealed partial class PortalBrowserApprovalTests
{
    private async Task<(DefaultHttpContext Context, Guid Review)> ApprovedRequestAsync()
    {
        var review = await SubmitAsync();
        Assert.True(access.Decide(reviewer, review, true));
        var grant = await access.OpenPortalBrowserAsync(Context(), request);
        var context = Context();
        context.Request.Method = "GET";
        context.Request.Headers.Cookie = $"{RemoteLmsTunnelAccessService.CookieName}={grant.Session!.SessionToken}";
        return (context, review);
    }

    [Theory]
    [InlineData("/", "GET")]
    [InlineData("/_blazor/negotiate", "POST")]
    public async Task RevokedProxyCannotFallThroughToAnIndependentGrant(string path, string method)
    {
        var (context, review) = await ApprovedRequestAsync();
        Assert.True(access.Decide(reviewer, review, false));
        context.Request.Method = method;
        context.Request.Path = path;
        context.Items[typeof(ManagementGrant)] = ManagementGrant.Recovery;
        await PortalOperationCircuit.RestrictRequestAsync(context, _ => throw new InvalidOperationException());
        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.Contains(RemoteLmsTunnelAccessService.CookieName + "=", context.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task StaleCookieOnOriginalLoopbackFailsClosedEvenWhenForwarded()
    {
        var context = Context();
        context.Request.Headers.Cookie = RemoteLmsTunnelAccessService.CookieName + "=expired";
        context.Items[LinuxMadeSane.Web.Program.OriginalConnectionRemoteIpAddressItemKey] = System.Net.IPAddress.Loopback;
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.0.2.19");
        await PortalOperationCircuit.RestrictRequestAsync(context, _ => throw new InvalidOperationException());
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task IndependentSshLegacyAndDirectRequestsStillReachTheirOwnAuthorization()
    {
        var ssh = access.ConsumeGrant(access.IssueGrant("/").Token)!;
        configuration["RemoteAccess:PortalBrowserMode"] = "Legacy";
        configuration.Reload();
        var legacy = access.IssuePortalSession(request.UserEmail!);
        foreach (var token in new[] { ssh.SessionToken, legacy.SessionToken, null })
        {
            var context = Context();
            if (token != null) context.Request.Headers.Cookie = RemoteLmsTunnelAccessService.CookieName + "=" + token;
            context.Request.Method = "POST";
            var dispatched = false;
            await PortalOperationCircuit.RestrictRequestAsync(context, _ =>
            {
                Assert.Null(PortalOperationGuard.Current);
                dispatched = true;
                return Task.CompletedTask;
            });
            Assert.True(dispatched);
        }
    }

    private static async Task Denied(PortalOperation expected, Func<Task> invoke)
    {
        var error = await Assert.ThrowsAsync<PortalOperationDeniedException>(invoke);
        Assert.Equal(expected, error.Operation);
    }

    [Fact]
    public async Task ApprovedCircuitDeniesExecutionBeforeConnectionSecretsOrQueueAndSurvivesMissingHttpContext()
    {
        var (context, review) = await ApprovedRequestAsync();
        Assert.Throws<UnauthorizedAccessException>(() => access.TryAuthorizeRequest(context, out _));
        PortalOperationCircuit? circuit = null;
        await PortalOperationCircuit.RestrictRequestAsync(context, async _ =>
        {
            Assert.Equal(review, PortalOperationGuard.Current?.ReviewId);
            Assert.True(access.TryAuthorizeRequest(context, out var registration));
            registration.Dispose();
            circuit = new PortalOperationCircuit(new HttpContextAccessor());
            await circuit.OnConnectionUpAsync(null!, default);
        });
        Assert.Null(PortalOperationGuard.Current);
        var terminal = new SshTerminalSessionService(NullLogger<SshTerminalSessionService>.Instance, null!);
        using var daemon = new TerminalAiCommandDaemon(terminal, NullLogger<TerminalAiCommandDaemon>.Instance);
        using var storage = new StorageResizeQueue(null!, NullLogger<StorageResizeQueue>.Instance, TimeProvider.System);
        var security = new SecuritySettingsService(users, null!, null!, null!, null!, null!);
        var input = circuit!.CreateInboundActivityHandler(async _ =>
        {
            await Task.Yield();
            await Denied(PortalOperation.TerminalSession, () => terminal.StartSessionAsync(null!, null!));
            await Denied(PortalOperation.TerminalInput, () => terminal.SendInputAsync(Guid.Empty, "fixture"));
            await Denied(PortalOperation.TerminalCommand, () => terminal.ExecuteAiCommandAsync(null!));
            await Denied(PortalOperation.TerminalCommand, () => daemon.ExecuteAsync(null!));
            await Denied(PortalOperation.StorageChange, () => storage.QueueAsync(null!, null!));
            await Denied(PortalOperation.StorageChange, () => storage.RetryMountPersistenceAsync(Guid.Empty));
            await Denied(PortalOperation.AccountChange, () => security.DeleteUserAsync(reviewer));
            await Denied(PortalOperation.AccountChange, () => security.ResetUserPasswordAsync(reviewer, ""));
            await Denied(PortalOperation.AccountChange, () => new AccountOtpRegistration(null!).BeginResetAsync(reviewer));
            await Denied(PortalOperation.AccountChange, () => new SqliteSecurityPasskeyStore((LinuxMadeSane.Infrastructure.Persistence.LinuxMadeSaneDbContext)null!).DeleteAsync(reviewer));
            await Denied(PortalOperation.TrustedNetworkChange, () => security.DeleteTrustedNetworkAsync(Guid.Empty));
            await Denied(PortalOperation.TrustedNetworkChange, () => new SqliteTrustedNetworkStore(null!).SaveAsync(null!));
            await Denied(PortalOperation.MessagingChange, () => security.SaveMessagingSettingsAsync(null!));
            var trials = new SecurityTrials(null!, null!, null!, null!, null!);
            await Denied(PortalOperation.SecurityTrial, () => trials.FinishAsync(Guid.Empty, null!, true, default));
            await Denied(PortalOperation.TunnelDelegation, () => Task.Run(() => access.IssueGrant("/")));
        });
        await input(null!);
        Assert.Null(PortalOperationGuard.Current);
        Assert.Null(await terminal.GetSnapshotAsync(Guid.Empty));
        Assert.True(access.Decide(reviewer, review, false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => input(null!));
    }

    [Fact]
    public async Task ApprovedSessionCannotReviewOrIssueAnotherGrantEvenWithReviewerId()
    {
        var (context, active) = await ApprovedRequestAsync();
        var second = request with { SessionId = Guid.NewGuid() };
        Assert.Equal(428, (await access.OpenPortalBrowserAsync(Context(), second)).Status);
        var pending = Assert.Single(access.PendingReviews(reviewer), x => x.Id != active);
        await PortalOperationCircuit.RestrictRequestAsync(context, async _ =>
        {
            Assert.Empty(access.PendingReviews(reviewer));
            Assert.False(access.Decide(reviewer, pending.Id, true));
            Assert.False(access.Decide(reviewer, active, false));
            Assert.Equal(403, (await access.OpenPortalBrowserAsync(Context(), second)).Status);
        });
        Assert.True(access.Decide(reviewer, pending.Id, true));
        Assert.True(access.Decide(reviewer, active, false));
    }

    [Fact]
    public async Task ReconnectMustMatchOriginalSessionInBothDirections()
    {
        var (context, _) = await ApprovedRequestAsync();
        var local = new PortalOperationCircuit(new HttpContextAccessor());
        var guard = access.Restriction(context.Connection.RemoteIpAddress, context.Request.Cookies[RemoteLmsTunnelAccessService.CookieName])!;
        PortalOperationCircuit? circuit = null;
        await guard.RunAsync(async () =>
        {
            circuit = new PortalOperationCircuit(new HttpContextAccessor());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => local.OnConnectionUpAsync(null!, default));
        });
        await guard.RunAsync(() => circuit!.OnConnectionUpAsync(null!, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => circuit!.OnConnectionUpAsync(null!, default));
        var other = new PortalOperationGuard(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), default);
        await other.RunAsync(() => Assert.ThrowsAsync<UnauthorizedAccessException>(() => circuit!.OnConnectionUpAsync(null!, default)));
        await local.OnConnectionUpAsync(null!, default);
    }

    [Fact]
    public async Task ExpiredSessionStopsDispatchEvenBeforeTheCancellationTimerFires()
    {
        var expired = new PortalOperationGuard(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            expired.RunAsync(() => throw new InvalidOperationException()));
        Assert.Null(PortalOperationGuard.Current);
    }

    [Theory]
    [InlineData("/internal/lms-tunnel/consume")]
    [InlineData("/internal/scheduler/tasks/example/run")]
    [InlineData("/api/passkeys/id", "DELETE")]
    [InlineData("/api/desktop-assistant/native/fixes/approve")]
    [InlineData("/on-demand-apps/open", "GET")]
    [InlineData("/auth/email-mfa/login", "GET")]
    [InlineData("/api/future", "PATCH")]
    [InlineData("/_blazor/future", "POST")]
    [InlineData("/auth/logout/other", "POST")]
    [InlineData("/api/storage/resize/plan")]
    [InlineData("/internal/file-actions/uploads/id/chunks", "POST")]
    [InlineData("/internal/file-actions/downloads/id/content", "GET")]
    [InlineData("/internal/file-previews/id", "HEAD")]
    [InlineData("/internal/desktop-downloads/id", "GET")]
    public async Task RestrictedRequestsDeniedBeforeEndpoint(string path, string method = "POST")
    {
        var (context, _) = await ApprovedRequestAsync();
        context.Request.Path = path;
        context.Request.Method = method;
        await PortalOperationCircuit.RestrictRequestAsync(context, _ => throw new InvalidOperationException());
        Assert.Equal(403, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/_blazor/negotiate", "POST")]
    [InlineData("/_blazor", "POST")]
    [InlineData("/_blazor", "DELETE")]
    [InlineData("/_blazor/disconnect", "POST")]
    [InlineData("/auth/session/activity", "POST")]
    [InlineData("/auth/logout", "POST")]
    [InlineData("/_framework/blazor.web.js", "GET")]
    public async Task AllowedTransportKeepsTheLocalRestriction(string path, string method)
    {
        var (context, review) = await ApprovedRequestAsync();
        context.Request.Path = path;
        context.Request.Method = method;
        Guid? observed = null;
        await PortalOperationCircuit.RestrictRequestAsync(context, _ =>
        {
            observed = PortalOperationGuard.Current?.ReviewId;
            return Task.CompletedTask;
        });
        Assert.Equal(review, observed);
        Assert.Null(PortalOperationGuard.Current);
    }

    [Fact]
    public async Task ReadRequestsStayRestrictedAndOtherSessionsRemainIndependent()
    {
        var (context, _) = await ApprovedRequestAsync();
        context.Request.Path = "/api/storage/topology";
        context.Request.Method = "GET";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = PortalOperationCircuit.RestrictRequestAsync(context, async _ =>
        {
            started.SetResult();
            await release.Task;
            access.IssueGrant("/");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var ssh = access.ConsumeGrant(access.IssueGrant("/").Token)!;
            Assert.Null(access.Restriction(System.Net.IPAddress.Loopback, ssh.SessionToken));
            using var legacy = new RemoteLmsTunnelAccessService();
            var session = legacy.IssuePortalSession(request.UserEmail!);
            Assert.Null(legacy.Restriction(System.Net.IPAddress.Loopback, session.SessionToken));
        }
        finally { release.SetResult(); }
        await pending;
        Assert.Equal(403, context.Response.StatusCode);
        Assert.Null(PortalOperationGuard.Current);
    }

    [Fact]
    public async Task HubPreservesRestrictionAfterHttpDetachesAndRejectsRevocation()
    {
        var (context, review) = await ApprovedRequestAsync();
        var filter = new ConnectedUserHubFilter(new ConnectedUserRegistry(), access);
        var caller = new Caller { HttpContext = context };
        caller.Features.Set<IHttpContextFeature>(caller);
        using var hub = new TestHub();
        await filter.OnConnectedAsync(new HubLifetimeContext(caller, provider, hub), _ => Task.CompletedTask);
        caller.HttpContext = null;
        var invocation = new HubInvocationContext(caller, provider, hub, typeof(TestHub).GetMethod(nameof(TestHub.Invoke))!, []);
        var result = await filter.InvokeMethodAsync(invocation, async _ =>
        {
            await Task.Yield();
            Assert.Throws<PortalOperationDeniedException>(() => access.IssueGrant("/"));
            return PortalOperationGuard.Current?.ReviewId;
        });
        Assert.Equal(review, result);
        Assert.Null(PortalOperationGuard.Current);
        Assert.True(access.Decide(reviewer, review, false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            filter.InvokeMethodAsync(invocation, _ => throw new InvalidOperationException()).AsTask());
    }

    private sealed class TestHub : Hub
    {
        public void Invoke() { }
    }

    private sealed class Caller : HubCallerContext, IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
        public override string ConnectionId => "fixture";
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() => throw new NotSupportedException();
    }
}
