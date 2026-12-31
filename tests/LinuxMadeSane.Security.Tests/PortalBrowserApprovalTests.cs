// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LinuxMadeSane.Connect.Protocol.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Abstractions.Portal;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Portal;
using LinuxMadeSane.Web;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Web;

public sealed partial class PortalBrowserApprovalTests : IDisposable
{
    private readonly IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
    private readonly Guid reviewer = Guid.NewGuid();
    private readonly Registration host = new();
    private readonly Users users = new();
    private readonly ServiceProvider provider;
    private readonly RemoteLmsTunnelAccessService access;
    private readonly RemoteLmsPortalSessionRequest request;

    public PortalBrowserApprovalTests()
    {
        configuration["RemoteAccess:PortalBrowserMode"] = "RequireLocalApproval";
        configuration["RemoteAccess:PortalBrowserApproverUserIds:0"] = reviewer.ToString();
        access = new(configuration);
        var services = new ServiceCollection().AddLogging().AddSingleton<IPortalConnectionStore>(host)
            .AddSingleton<ISecurityUserStore>(users).AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(access);
        services.AddAntiforgery();
        provider = services.BuildServiceProvider();
        var wire = new PortalBrowserSessionRequest(Guid.NewGuid(), "owner@example.test", DateTimeOffset.UtcNow.AddHours(1))
        {
            SubjectId = Guid.NewGuid(), InstanceId = host.Settings.PortalInstanceId!.Value,
            OrganisationId = host.Settings.PortalOrganizationId!.Value, Purpose = PortalBrowserSessionRequest.InteractivePurpose
        };
        request = JsonSerializer.Deserialize<RemoteLmsPortalSessionRequest>(
            JsonSerializer.Serialize(wire, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
    }

    public void Dispose()
    {
        access.Dispose();
        provider.Dispose();
    }

    private DefaultHttpContext Context()
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Host = new HostString("localhost");
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        return context;
    }

    private DefaultHttpContext Operator(string method = "passkey")
    {
        var context = Context();
        context.Features.Set<ITlsConnectionFeature>(new Tls());
        context.Request.Scheme = "https";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.8");
        context.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = context.Connection.RemoteIpAddress;
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, reviewer.ToString()), new Claim("amr", method), new Claim("lms:mfa", "true")], "test"));
        return context;
    }

    private async Task<Guid> SubmitAsync()
    {
        var result = await Program.OpenPortalBrowserSessionAsync(Context(), access, request);
        Assert.Equal(428, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        return Assert.Single(access.PendingReviews(reviewer)).Id;
    }

    [Fact]
    public async Task ExactApprovalIsConsumedOnceAndCanBeRevoked()
    {
        var review = await SubmitAsync();
        Assert.False(access.Decide(Guid.NewGuid(), review, true));
        Assert.True(access.Decide(reviewer, review, true));
        Assert.False(access.Decide(reviewer, review, true));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(() => access.OpenPortalBrowserAsync(Context(), request))));
        var grant = Assert.Single(attempts, x => x.Session != null).Session!;
        Assert.Equal(11, attempts.Count(x => x.Status == 403));
        Assert.True(access.IsAuthorized(IPAddress.Loopback, grant.SessionToken));
        Assert.True(grant.ExpiresAtUtc <= request.ExpiresAtUtc);
        Assert.True(access.Decide(reviewer, review, false));
        Assert.False(access.IsAuthorized(IPAddress.Loopback, grant.SessionToken));
        Assert.Null((await access.OpenPortalBrowserAsync(Context(), request)).Session);
    }

    [Fact]
    public async Task NoLegacyOrDirectFallbackAndNoChangedIntent()
    {
        Assert.Null(access.TryIssuePortalSession(request.UserEmail!, request.ExpiresAtUtc));
        Assert.Equal(403, (await access.OpenPortalBrowserAsync(Context(), new(request.UserEmail))).Status);
        var review = await SubmitAsync();
        Assert.True(access.Decide(reviewer, review, true));
        foreach (var changed in new[]
        {
            request with { Purpose = "McpMaintenance" }, request with { Purpose = null },
            request with { InstanceId = Guid.NewGuid() }, request with { OrganisationId = Guid.NewGuid() },
            request with { UserEmail = "other@example.test" }, request with { SubjectId = Guid.NewGuid() },
            request with { ExpiresAtUtc = request.ExpiresAtUtc!.Value.AddMinutes(1) },
            request with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) }
        })
            Assert.Equal(403, (await access.OpenPortalBrowserAsync(Context(), changed)).Status);
        Assert.Equal(428, (await access.OpenPortalBrowserAsync(Context(), request with { SessionId = Guid.NewGuid() })).Status);
        Assert.NotNull((await access.OpenPortalBrowserAsync(Context(), request)).Session);
    }

    [Theory]
    [InlineData("registration")]
    [InlineData("host")]
    [InlineData("reviewer")]
    [InlineData("policy")]
    [InlineData("enabled")]
    public async Task RechecksRevocationAtRedemption(string change)
    {
        var id = await SubmitAsync();
        Assert.True(access.Decide(reviewer, id, true));
        if (change == "registration") host.Settings = host.Settings with { PortalApiKeyId = "replacement" };
        if (change == "host") host.Settings = host.Settings with { LocalInstanceId = Guid.NewGuid() };
        if (change == "reviewer") users.Enabled = false;
        if (change == "policy") configuration["RemoteAccess:PortalBrowserApproverUserIds:0"] = Guid.NewGuid().ToString();
        if (change == "enabled") host.Settings = host.Settings with { IsEnabled = false };
        configuration.Reload();
        Assert.Null((await access.OpenPortalBrowserAsync(Context(), request)).Session);
    }

    [Theory]
    [InlineData("Disabled", true)]
    [InlineData("Invalid", true)]
    [InlineData("RequireLocalApproval", false)]
    public async Task InvalidPolicyOrMissingApproversFailClosed(string mode, bool configured)
    {
        configuration["RemoteAccess:PortalBrowserMode"] = mode;
        if (!configured) configuration["RemoteAccess:PortalBrowserApproverUserIds:0"] = null;
        configuration.Reload();
        Assert.Equal(403, (await access.OpenPortalBrowserAsync(Context(), request)).Status);
        Assert.Null(access.TryIssuePortalSession(request.UserEmail!, null));
        Assert.NotNull(access.ConsumeGrant(access.IssueGrant("/").Token));
    }

    [Fact]
    public async Task AnExpiredOrCancelledReviewCannotIssueACookie()
    {
        var shortRequest = request with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(1) };
        Assert.Equal(428, (await access.OpenPortalBrowserAsync(Context(), shortRequest)).Status);
        Assert.True(access.Decide(reviewer, Assert.Single(access.PendingReviews(reviewer)).Id, true));
        var cancelled = Context();
        cancelled.RequestAborted = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => access.OpenPortalBrowserAsync(cancelled, shortRequest));
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        Assert.Equal(403, (await access.OpenPortalBrowserAsync(Context(), shortRequest)).Status);
        Assert.Empty(access.PendingReviews(reviewer));
    }

    [Fact]
    public void ReviewerNeedsIndependentTlsAndMfaEvenWithAValidAccount()
    {
        Assert.Equal(reviewer, PortalBrowserReview.DirectReviewer(Operator("otp")));
        Assert.Equal(reviewer, PortalBrowserReview.DirectReviewer(Operator()));
        Assert.Null(PortalBrowserReview.DirectReviewer(Operator("email")));
        var forwarded = Operator();
        forwarded.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = IPAddress.Loopback;
        Assert.Null(PortalBrowserReview.DirectReviewer(forwarded));
        var tls = Operator();
        tls.Features.Set<ITlsConnectionFeature>(null);
        Assert.Null(PortalBrowserReview.DirectReviewer(tls));
        var cookie = Operator();
        cookie.Request.Headers.Cookie = RemoteLmsTunnelAccessService.CookieName + "=fixture";
        Assert.Null(PortalBrowserReview.DirectReviewer(cookie));
        foreach (var grant in Enum.GetValues<ManagementGrant>())
        {
            var remote = Operator();
            remote.Items[typeof(ManagementGrant)] = grant;
            Assert.Null(PortalBrowserReview.DirectReviewer(remote));
        }
    }

    [Fact]
    public async Task BrowserDecisionNeedsAntiforgeryAndRejectsReplays()
    {
        var id = await SubmitAsync();
        var csrf = provider.GetRequiredService<IAntiforgery>();
        var page = Operator();
        var tokens = csrf.GetAndStoreTokens(page);
        var form = Operator();
        form.Request.Method = "POST";
        form.Request.ContentType = "application/x-www-form-urlencoded";
        form.Request.Form = new FormCollection(new() { ["review"] = id.ToString(), ["decision"] = "allow" });
        async Task<IResult> Decide() => await PortalBrowserReview.DecideAsync(form, access, csrf,
            NullLogger<RemoteLmsTunnelAccessService>.Instance);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Decide()).StatusCode);
        form.Request.Headers.Cookie = page.Response.Headers.SetCookie.ToString().Split(';')[0];
        form.Request.Headers[tokens.HeaderName!] = tokens.RequestToken;
        Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult>(await Decide());
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Decide()).StatusCode);
    }

    [Fact]
    public async Task DirectReviewPageRendersBoundRequestAndAntiforgeryField()
    {
        var id = await SubmitAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Services.AddSingleton(access);
        builder.Services.AddRazorComponents();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var page = Operator();
        page.RequestServices = scope.ServiceProvider;
        page.Request.Method = "GET";
        page.Request.Path = PortalBrowserReview.Page;
        page.Response.Body = new MemoryStream();
        await PortalBrowserReview.Show(page).ExecuteAsync(page);
        page.Response.Body.Position = 0;
        var html = await new StreamReader(page.Response.Body).ReadToEndAsync();
        Assert.Contains(id.ToString(), html);
        Assert.Contains(request.SubjectId.ToString(), html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.NotEmpty(page.Response.Headers.SetCookie.ToString());
    }

    private sealed class Tls : ITlsConnectionFeature
    {
        public X509Certificate2? ClientCertificate { get; set; }
        public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken) => Task.FromResult(ClientCertificate);
    }

    private sealed class Registration : IPortalConnectionStore
    {
        public PortalConnectionSettings Settings = new(1, Guid.NewGuid(), "https://portal.example.test", "Test", true,
            null, "", "", "", null, null, Guid.NewGuid(), "Test", Guid.NewGuid(), "fixture", "fixture", "", null,
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public Task<PortalConnectionSettings?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult<PortalConnectionSettings?>(Settings);
        public Task SaveAsync(PortalConnectionSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Users : ISecurityUserStore
    {
        public bool Enabled = true;
        public Task<SecurityUser?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<SecurityUser?>(new(id, "reviewer@example.test", "reviewer", Enabled, 60,
                RemoteAccessSshAuthenticationMode.KeyOnly, "", false, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));
        public Task<IReadOnlyList<SecurityUser>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SecurityUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SecurityUser?> FindByLinuxUsernameAsync(string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(SecurityUser user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
