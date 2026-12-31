// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using LinuxMadeSane.Web.Services.Virtualisation;
using LinuxMadeSane.Core.Security;
using System.Security.Claims;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Core.Models.Messaging;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Infrastructure.Stores;
using LinuxMadeSane.Web;
using Workspace = LinuxMadeSane.Web.NativeWorkspace.Endpoints;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Services.Licensing;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Web;

public sealed class ManagementAccessTests
{
    private static readonly TrustedNetworkAccessResult Trusted =
        new("192.0.2.10", "console.test", true, "LAN", true, false, true, true, false);

    private static DefaultHttpContext Request()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(Trusted.RemoteAddress);
        context.Request.Host = new HostString(Trusted.RequestHost);
        context.Items["LmsTrustedNetworkAccess"] = Trusted;
        return context;
    }

    [Fact]
    public async Task VirtualisationUsesLiveHostAdmissionAndDoesNotPromoteTemporaryOrForwardedSessions()
    {
        var request = Request();
        request.Request.Scheme = "https";
        request.Request.Headers.Origin = $"https://{request.Request.Host}";
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] =
            request.Connection.RemoteIpAddress = IPAddress.Parse("192.168.2.4");
        var rule = Trusted with { RemoteAddress = "192.168.2.4" };
        var network = new Network { Rule = rule };
        await using var provider = new ServiceCollection().AddSingleton<ITrustedNetworkAccessService>(network).BuildServiceProvider();
        var http = new HttpContextAccessor { HttpContext = request };
        HostAdministrationContext Capture() => new(http, new Session(request.User), provider.GetRequiredService<IServiceScopeFactory>());

        Assert.Null(VirtualGraphicsConsole.Viewer(request));
        Assert.True(ManagementAccess.Admit(rule, request));
        var access = Capture();
        var actions = new VirtualOperations(access, null!, null!, null!, null!);
        Assert.True(await actions.CanChangeAsync(default));
        Assert.Equal(Guid.Empty, await VirtualOperations.RequireAdministrator(access, default));
        Assert.Equal(Guid.Empty, VirtualGraphicsConsole.Viewer(request));
        request.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        Assert.Null(VirtualGraphicsConsole.Viewer(request));
        request.Request.Headers.Remove("Sec-Fetch-Site");
        network.Rule = rule with { RequiresAuthentication = true, IsAuthenticationEnabled = true };
        Assert.False(await actions.CanChangeAsync(default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => VirtualOperations.RequireAdministrator(access, default));
        network.Rule = rule;
        foreach (var grant in Enum.GetValues<ManagementGrant>())
        {
            request.Items[typeof(ManagementGrant)] = grant;
            Assert.Null(await VirtualOperations.AdministratorAsync(Capture(), default));
            Assert.Null(VirtualGraphicsConsole.Viewer(request));
        }
        request.Items.Remove(typeof(ManagementGrant));
        request.Request.Headers["X-Real-IP"] = rule.RemoteAddress;
        Assert.False(ManagementAccess.Admit(rule, request));
        Assert.Null(await VirtualOperations.AdministratorAsync(Capture(), default));
        Assert.Null(VirtualGraphicsConsole.Viewer(request));
    }

    [Fact]
    public async Task WebManagementAndInventoryRequireRealDirectAdmission()
    {
        var request = Request();
        request.Request.Scheme = "https";
        request.Request.Host = new HostString("server", 5443);
        request.Connection.LocalIpAddress = IPAddress.Parse("192.168.2.3");
        request.Connection.LocalPort = 5443;
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] =
            request.Connection.RemoteIpAddress = IPAddress.Parse("192.168.2.4");
        var rule = Trusted with { RemoteAddress = "192.168.2.4", RequestHost = "server" };
        Workspace.RecordDirectNetworkAccess(request, rule);
        Assert.False(Workspace.HasDirectNetworkAccess(request));
        Assert.True(ManagementAccess.Admit(rule, request));
        Assert.True(Workspace.HasDirectNetworkAccess(request));
        var network = new Network { Rule = rule };
        await using var provider = new ServiceCollection().AddSingleton<ITrustedNetworkAccessService>(network).BuildServiceProvider();
        var http = new HttpContextAccessor { HttpContext = request };
        var session = new Session(request.User);
        var host = new HostAdministrationContext(http, session, provider.GetRequiredService<IServiceScopeFactory>());
        var credentials = new SavedCredentialAccessContext(session, null!, http, host: host);
        Assert.Equal(Guid.Empty, await credentials.GetInventoryActorAsync());
        Assert.Null(await credentials.GetAuthenticatedUserIdAsync());
        network.Rule = rule with { IsAuthenticationEnabled = true, RequiresAuthentication = true };
        Assert.Null(await credentials.GetInventoryActorAsync());
        request.Items[typeof(ManagementGrant)] = ManagementGrant.Tunnel;
        Assert.False(Workspace.HasDirectNetworkAccess(request));
        request.Items.Remove(typeof(ManagementGrant));
        request.Request.Headers["X-Real-IP"] = rule.RemoteAddress;
        Assert.False(ManagementAccess.Admit(rule, request));
        Assert.False(Workspace.HasDirectNetworkAccess(request));
    }

    [Fact]
    public async Task OpenDesktopStreamRechecksPersistedRulesAndTrialChangesBeforeNextFrame()
    {
        await using var db = await DatabaseAsync();
        var clock = new NetworkClock();
        var policy = new TrustedNetworkAccessTrialService(clock);
        var networks = new SqliteTrustedNetworkStore(db, policy);
        var evaluator = new TrustedNetworkAccessService(networks, null!, policy);
        await using var provider = new ServiceCollection().AddSingleton<ITrustedNetworkAccessService>(evaluator).BuildServiceProvider();
        var peer = "192.168.1.77";
        var now = clock.GetUtcNow();
        var rule = new TrustedNetworkEntry(Guid.NewGuid(), "LAN", peer, "", true, true, false, false, now, now);
        await networks.SaveAsync(rule);
        var session = new RemoteDesktopSession(Guid.NewGuid(), new RemoteDesktopConnection(Guid.NewGuid(), Guid.Empty,
            null, "fixture", peer, RemoteDesktopProtocol.Vnc, 5900, Guid.NewGuid(), new(), 1, now), "binding", now.AddHours(1))
            { TrustedRemoteAddress = peer, TrustedRequestHost = "console.test" };
        var guard = new DesktopStreamPolicy(policy, policy.PolicyRevision,
            provider.GetRequiredService<IServiceScopeFactory>(), session);
        Assert.True(await guard.AllowedAsync(default));
        await networks.SaveAsync(rule with { Id = Guid.NewGuid(), AddressOrCidr = "192.168.1.99", Label = "Other" });
        Assert.True(await guard.AllowedAsync(default));
        await networks.SaveAsync(rule with { IsAuthenticationEnabled = true });
        Assert.False(await guard.AllowedAsync(default));
        await networks.SaveAsync(rule);
        Assert.True(await guard.AllowedAsync(default));
        var trial = policy.Begin([rule with { IsEnabled = false }], "Disable LAN", TimeSpan.FromMinutes(1));
        Assert.False(await guard.AllowedAsync(default));
        Assert.True(policy.End(trial.Id));
        Assert.True(await guard.AllowedAsync(default));
        await networks.DeleteAsync(rule.Id);
        Assert.False(await guard.AllowedAsync(default));
        policy.Begin([rule], "Temporary access", TimeSpan.FromMinutes(1));
        Assert.True(await guard.AllowedAsync(default));
        clock.Now = now.AddMinutes(2);
        Assert.False(await guard.AllowedAsync(default));
    }

    private sealed class NetworkClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task LanDesktopDoesNotGrantVaultAccessOrPersonalLoginsAndStopsOnRevocation()
    {
        var request = Request();
        var peer = IPAddress.Parse("192.168.1.77");
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = request.Connection.RemoteIpAddress = peer;
        var rule = Trusted with { RemoteAddress = peer.ToString() };
        var network = new Network { Rule = rule };
        var accessor = new HttpContextAccessor { HttpContext = request };
        var session = new Session(request.User);
        await using var provider = new ServiceCollection().AddSingleton<ITrustedNetworkAccessService>(network).BuildServiceProvider();
        var bridge = new RemoteDesktopTrustedAccess();
        var access = new SavedCredentialAccessContext(session, null!, accessor, bridge);
        await using var db = await DatabaseAsync();
        var vault = new SavedConnectionCredentialService(db, new DesktopTestSecrets(), access);
        RemoteDesktopConnections Create() => new(null!, null!, vault, access, null!, null!, db,
            administration: new HostAdministrationContext(accessor, session, provider.GetRequiredService<IServiceScopeFactory>()),
            trusted: bridge);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Create().UserAsync());
        Assert.True(ManagementAccess.Admit(rule, request));
        var desktop = Create();
        Assert.Equal(Guid.Empty, await desktop.UserAsync());
        var privateId = Guid.NewGuid();
        db.SavedConnectionCredentials.AddRange(
            new SavedConnectionCredentialEntity { Id = privateId, UserId = Guid.NewGuid(), Kind = ConnectionCredentialKind.Rdp, Name = "private" },
            new SavedConnectionCredentialEntity { Id = Guid.NewGuid(), Kind = ConnectionCredentialKind.Ssh, Name = "ssh" });
        await db.SaveChangesAsync();
        Assert.Empty(await desktop.CredentialNamesAsync());
        var editor = new SavedConnectionCredentialEditor { Name = "desktop", Kind = ConnectionCredentialKind.Rdp,
            Server = "test.invalid", Username = "tester", Password = "fixture" };
        var saved = await desktop.SaveCredentialAsync(editor);
        Assert.Equal(saved.Id, Assert.Single(await desktop.CredentialNamesAsync()).Id);
        Assert.Null(bridge.User);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveAsync(Guid.Empty, saved.Id));
        editor.Id = privateId;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desktop.SaveCredentialAsync(editor));
        editor.Id = null;
        editor.CopyFromId = privateId;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desktop.SaveCredentialAsync(editor));
        editor.CopyFromId = null;
        editor.Kind = ConnectionCredentialKind.Ssh;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desktop.SaveCredentialAsync(editor));
        async Task<bool> CanContinue() => await RemoteDesktopAuthorizer.ValidViewerAsync(null!, network, Guid.Empty,
            default, rule.RemoteAddress, rule.RequestHost, default);
        Assert.True(await CanContinue());
        network.Rule = rule with { IsAuthenticationEnabled = true, RequiresAuthentication = true };
        Assert.False(await CanContinue());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desktop.CredentialNamesAsync());
        network.Rule = rule with { IsAllowed = false };
        Assert.False(await CanContinue());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desktop.UserAsync());
    }

    private sealed class DesktopTestSecrets : ISecretStore
    {
        public Task<string?> ResolveSecretAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
        public Task<SecretReferenceMetadata?> GetMetadataAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token = default) => Task.FromResult("test-reference");
        public Task DeleteSecretAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task NetworkRuleCannotAuthoriseAccountProvisioning()
    {
        var setup = new InitialSetupAccessService(null!, null!, null!, new Network(),
            new TemporarySetupAuthorizationService(new EphemeralDataProtectionProvider()), null!);
        Assert.False(await setup.CanConfigureAsync(Request()));
    }

    [Fact]
    public void NetworkRuleCannotGrantADesktopOwner() =>
        Assert.Throws<UnauthorizedAccessException>(() => RemoteDesktopEndpointExtensions.RequestUserId(Request()));

    [Fact]
    public void NetworkRuleCannotGrantLicenceAdministration() =>
        Assert.False(LicensingAccess.Trusted(Request()));

    [Fact]
    public async Task NetworkRuleCannotGrantCredentialAccess()
    {
        var context = Request();
        var credentials = new SavedCredentialAccessContext(new Session(context.User), null!,
            new HttpContextAccessor { HttpContext = context });
        Assert.Null(await credentials.GetAuthenticatedUserIdAsync());
    }

    private static ClaimsPrincipal Account(Guid subject, string method = "passkey") =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject.ToString()),
            new Claim("amr", method), new Claim("lms:mfa", "true")], "test"));

    [Theory]
    [InlineData("testnode", false)]
    [InlineData("testnode.", false)]
    [InlineData("server.LOCAL", false)]
    [InlineData("192.168.5.1", false)]
    [InlineData("[::ffff:192.168.5.1]", false)]
    [InlineData("console.example.org", true)]
    public void FirewallChecksOnlyPotentialEdgeHostnames(string host, bool expected) =>
        Assert.Equal(expected, FirewallClientIpResolver.ShouldCheckCloudflare(host));

    [Theory]
    [InlineData("192.168.1.17", "/")]
    [InlineData("::ffff:100.91.20.2", "/_blazor/negotiate")]
    [InlineData("fd01::2", "/api/storage")]
    public async Task OnlyDirectTrustedLanCanSkipSignIn(string source, string path)
    {
        var request = Request();
        request.Request.Path = path;
        var peer = IPAddress.Parse(source);
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = request.Connection.RemoteIpAddress = peer;
        var rule = Trusted with { RemoteAddress = peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4().ToString() : source };
        bool Allowed(TrustedNetworkAccessResult value) =>
            ManagementAccess.Admit(ManagementAccess.ForManagement(value, request), request);

        var accessor = new HttpContextAccessor { HttpContext = request };
        var network = new Network { Rule = rule };
        await using var provider = new ServiceCollection().AddSingleton<ITrustedNetworkAccessService>(network).BuildServiceProvider();
        HostAdministrationContext Actor() => new(accessor, new Session(request.User), provider.GetRequiredService<IServiceScopeFactory>());
        var unverified = Actor();
        Assert.False(HostBrowserConnect.CanLaunch(request));
        Assert.True(Allowed(rule));
        Assert.True(HostBrowserConnect.CanLaunch(request));
        request.Request.Scheme = "https";
        request.Request.Method = "POST";
        request.Request.Host = new HostString("source.test");
        Assert.False(HostBrowserConnect.MachineSource(request));
        request.Request.Headers.Origin = "https://source.test";
        Assert.True(HostBrowserConnect.MachineSource(request));
        foreach (var grant in new[] { ManagementGrant.Tunnel, ManagementGrant.PairedMachine })
        {
            request.Items[typeof(ManagementGrant)] = grant;
            Assert.False(HostBrowserConnect.CanLaunch(request));
            Assert.False(HostBrowserConnect.MachineSource(request));
        }
        request.Items.Remove(typeof(ManagementGrant));
        request.Request.Headers.Remove("Origin");
        Assert.Null(await unverified.GetAdministratorIdAsync());
        var administrator = Actor();
        Assert.Equal(Guid.Empty, await administrator.GetAdministratorIdAsync());
        var guard = new PortalOperationGuard(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), default);
        await guard.RunAsync(async () => Assert.Null(await administrator.GetAdministratorIdAsync()));
        network.Rule = rule with { RequiresAuthentication = true, IsAuthenticationEnabled = true };
        Assert.Null(await administrator.GetAdministratorIdAsync());
        await using var db = await DatabaseAsync();
        var watchdog = new ServiceWatchdog(db, administrator);
        network.Rule = rule;
        await watchdog.SaveAsync(new("example.service", true));
        network.Rule = rule with { IsAllowed = false };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => watchdog.SaveAsync(new("example.service", false)));
        Assert.True((await watchdog.GetAsync("example.service")).Policy.Enabled);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new ServiceOperationsService(null!, administrator).ControlServiceAsync(Guid.NewGuid(), ServiceControlAction.Stop));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new LocalContainerService(null!, null!, null!, null!, administrator, null!, null!).ListAsync());
        Assert.True(ManagementAccess.TrustedLan(request));
        Assert.Equal(Guid.Empty, Workspace.WorkspaceOwner(request));
        Assert.Equal(Guid.Empty, RemoteDesktopEndpointExtensions.RequestUserId(request));
        Workspace.RecordDirectNetworkAccess(request, rule);
        Assert.False(Workspace.HasDirectNetworkAccess(request));
        Assert.True(StorageApiEndpointExtensions.HasAdministratorAccess(request));
        Assert.False(ManagementAccess.ExplicitSession(request));
        Assert.False(ManagementAccess.CanEnrolPasskey(request, Guid.NewGuid()));
        var credentials = new SavedCredentialAccessContext(new Session(request.User), null!,
            new HttpContextAccessor { HttpContext = request });
        Assert.Null(await credentials.GetAuthenticatedUserIdAsync());
        Assert.False(Allowed(rule with { IsAllowed = false }));
        Assert.False(ManagementAccess.TrustedLan(request));
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.WorkspaceOwner(request));
        Assert.False(Allowed(rule with { IsAuthenticationEnabled = true, RequiresAuthentication = true }));
        Assert.False(Allowed(rule with { IsTrustedAccessEnabled = false }));
        request.Request.Headers["X-Forwarded-For"] = source;
        Assert.False(Allowed(rule));
        Assert.False(HostBrowserConnect.CanLaunch(request));
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.WorkspaceOwner(request));
        request.Request.Headers.Clear();
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = IPAddress.Loopback;
        Assert.False(Allowed(rule));
        Assert.False(HostBrowserConnect.CanLaunch(request));
        request.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = peer;
        request.Request.Headers.Cookie = RemoteLmsTunnelAccessService.CookieName + "=expired";
        Assert.False(Allowed(rule));
        Assert.False(HostBrowserConnect.CanLaunch(request));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.0.2.10")]
    public async Task LegacyTrustAdmitsSignInButCannotCreateAnAdministrator(string source)
    {
        var address = IPAddress.Parse(source);
        await using var db = await DatabaseAsync();
        var networks = new SqliteTrustedNetworkStore(db);
        var users = new SqliteSecurityUserStore(db);
        var now = DateTimeOffset.UtcNow;
        var entry = new TrustedNetworkEntry(Guid.NewGuid(), "Original", source, "", true, true, false, false, now, now);
        await networks.SaveAsync(entry);
        var service = new TrustedNetworkAccessService(networks, users);
        var original = await service.EvaluateAsync(address, "console.test");
        Assert.True(original.IsTrusted);
        var client = Request();
        client.Items[Program.OriginalConnectionRemoteIpAddressItemKey] = client.Connection.RemoteIpAddress = address;
        var effective = ManagementAccess.ForManagement(original, client);
        Assert.True(effective.RequiresAuthentication);
        Assert.False(effective.IsTrusted);
        Assert.False(ManagementAccess.Admit(effective, client));
        client.User = Account(Guid.Empty);
        Assert.False(ManagementAccess.Admit(effective, client));
        client.User = Account(Guid.NewGuid());
        Assert.True(ManagementAccess.Admit(effective, client));
        Assert.True((await networks.GetAsync(entry.Id))!.IsTrustedAccessEnabled);

        var request = Request();
        request.Connection.RemoteIpAddress = address;
        var setup = new InitialSetupAccessService(users, new SqliteSecurityPasskeyStore(db), networks, service,
            new TemporarySetupAuthorizationService(new EphemeralDataProtectionProvider()), null!);
        Assert.True(await setup.CanShowMigrationAsync(request));
        Assert.False(await setup.CanConfigureAsync(request));
        await networks.SaveAsync(entry with { IsEnabled = false });
        Assert.False(await setup.CanShowMigrationAsync(request));
        Assert.False(ManagementAccess.Admit(ManagementAccess.ForManagement(await service.EvaluateAsync(address, "console.test"), client), client));
    }

    [Theory]
    [InlineData("/_blazor/negotiate")]
    [InlineData("/_blazor/asset.js")]
    [InlineData("/api/storage/item.svg")]
    [InlineData("/_blazor")]
    [InlineData("/api/storage/rescan")]
    public void ManagementChannelsRequireSignInWithoutAnHtmlRedirect(string path)
    {
        var request = Request();
        request.Request.Path = path;
        Assert.False(Program.AllowsAnonymousEntry(request.Request.Path));
        Assert.False(ManagementAccess.Admit(Trusted, request));
        Assert.True(ManagementAccess.RequiresStatusCode(request.Request));
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/setup")]
    [InlineData("/api/passkeys/login/options")]
    [InlineData("/api/email-mfa/login/send")]
    public void HealthAndSignInEntryPointsDoNotRequireAPreexistingSession(string path) =>
        Assert.True(Program.AllowsAnonymousEntry(new PathString(path)));

    [Fact]
    public void EnrolmentRequiresTheSameAccountOrVerifiedLocalRecovery()
    {
        var request = Request();
        var id = Guid.NewGuid();
        Assert.False(ManagementAccess.CanEnrolPasskey(request, id));
        request.Items[typeof(ManagementGrant)] = ManagementGrant.PairedMachine;
        Assert.False(ManagementAccess.CanEnrolPasskey(request, id));
        request.Items[typeof(ManagementGrant)] = ManagementGrant.Recovery;
        Assert.True(ManagementAccess.CanEnrolPasskey(request, id));
        request.User = Account(id);
        Assert.True(ManagementAccess.CanEnrolPasskey(request, id));
        Assert.False(ManagementAccess.CanEnrolPasskey(request, Guid.NewGuid()));
        Assert.False(ManagementAccess.CanEnrolPasskey(request, Guid.Empty));
    }

    [Fact]
    public void UnauthenticatedAndMalformedIdentitiesCannotAdministerStorage()
    {
        var request = Request();
        Assert.False(StorageApiEndpointExtensions.HasAdministratorAccess(request));
        request.User = Account(Guid.Empty);
        Assert.False(StorageApiEndpointExtensions.HasAdministratorAccess(request));
        request.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())]));
        Assert.False(StorageApiEndpointExtensions.HasAdministratorAccess(request));
        request.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        Assert.False(StorageApiEndpointExtensions.HasAdministratorAccess(request));
    }

    [Theory]
    [InlineData("passkey")]
    [InlineData("otp")]
    [InlineData("email")]
    public async Task NamedLoginKeepsItsOwnAuthorityAndCannotImpersonateAnotherUser(string method)
    {
        await using var db = await DatabaseAsync();
        var users = new SqliteSecurityUserStore(db);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var account = new SecurityUser(id, "person@example.test", "person", true, 60,
            RemoteAccessSshAuthenticationMode.KeyOnly, "", false, "", now, now, null, null);
        await users.SaveAsync(account);
        var request = Request();
        request.User = Account(id, method);
        Assert.Equal(id, RemoteDesktopEndpointExtensions.RequestUserId(request));
        Assert.True(StorageApiEndpointExtensions.HasAdministratorAccess(request));
        Assert.False(ManagementAccess.ConsoleRecovery(request));
        var access = new SavedCredentialAccessContext(new Session(request.User), users,
            new HttpContextAccessor { HttpContext = request });
        Assert.Equal(id, await access.GetAuthenticatedUserIdAsync());
        var credentials = new SavedConnectionCredentialService(db, null!, access);
        Assert.Empty(await credentials.ListAsync(id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => credentials.ListAsync(Guid.NewGuid()));

        var licensing = new LicensingAccess(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Licensing:AdministratorUserIds:0"] = id.ToString() }).Build());
        Assert.True(licensing.CanAdminister(request.User, LicensingAccess.Trusted(request)));
        Assert.False(licensing.CanAdminister(Account(Guid.NewGuid()), LicensingAccess.Trusted(request)));
        await using var provider = new ServiceCollection().AddSingleton<ISecurityUserStore>(users).BuildServiceProvider();
        var actor = new HostAdministrationContext(new HttpContextAccessor { HttpContext = request },
            new Session(request.User), provider.GetRequiredService<IServiceScopeFactory>());
        Assert.Equal(id, await actor.GetAdministratorIdAsync());
        Assert.Equal(id, await VirtualOperations.RequireAdministrator(actor, default));
        await users.SaveAsync(account with { IsEnabled = false });
        Assert.Null(await VirtualOperations.AdministratorAsync(actor, default));
        Assert.Null(await actor.GetAdministratorIdAsync());
        Assert.Null(await access.GetAuthenticatedUserIdAsync());
    }

    [Fact]
    public async Task EmailOnlyAccountCanReachLoginWithoutCountingAsPermanentSetup()
    {
        await using var db = await DatabaseAsync();
        var users = new SqliteSecurityUserStore(db);
        var mail = new SqliteMessagingEmailSettingsStore(db);
        var now = DateTimeOffset.UtcNow;
        await users.SaveAsync(new SecurityUser(Guid.NewGuid(), "person@example.test", "person", true, 60,
            RemoteAccessSshAuthenticationMode.KeyOnly, "", false, "", now, now, null, null));
        var setup = new InitialSetupAccessService(users, new SqliteSecurityPasskeyStore(db), null!, new Network(),
            new TemporarySetupAuthorizationService(new EphemeralDataProtectionProvider()), null!, messaging: mail);
        Assert.False(await setup.HasSignInMethodAsync());
        await mail.SaveAsync(MessagingEmailSettings.CreateDefault(now) with
        {
            IsEnabled = true, Provider = MessagingEmailProvider.Smtp, LastVerifiedAtUtc = now
        });
        Assert.True(await setup.HasSignInMethodAsync());
        Assert.False(await setup.HasUsableLoginAsync());
        Assert.False(await setup.CanShowMigrationAsync(Request()));
    }

    [Fact]
    public async Task ExistingAccountCanRecoverThroughASingleUseConsoleGrant()
    {
        // The initializer opens and closes its own connection while applying table upgrades.
        var database = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(database);
        await keeper.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<LinuxMadeSaneDbContext>(options => options.UseSqlite(database))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await new SqliteDatabaseInitializer(db).InitializeAsync();
        var users = new SqliteSecurityUserStore(db);
        var now = DateTimeOffset.UtcNow;
        await users.SaveAsync(new SecurityUser(Guid.NewGuid(), "person@example.test", "person", true, 60,
            RemoteAccessSshAuthenticationMode.KeyOnly, "", false, "", now, now, null, null));
        var protection = new EphemeralDataProtectionProvider();
        var installation = new InstallationAdministrator(services.GetRequiredService<IServiceScopeFactory>(), protection, TimeProvider.System);
        var challenge = await installation.IssueConsoleSetupAsync(10);
        var grant = await installation.RedeemConsoleSetupAsync("code", challenge.Code, default);
        Assert.NotNull(grant);
        Assert.False(grant.Bootstrap);
        Assert.Null(await installation.RedeemConsoleSetupAsync("code", challenge.Code, default));
        var auth = new TemporarySetupAuthorizationService(protection);
        var setup = new InitialSetupAccessService(users, new SqliteSecurityPasskeyStore(db), null!, new Network(),
            auth, null!, installation);
        var request = Request();
        Assert.False(await setup.CanConfigureAsync(request));
        auth.Authorize(request.Response, true, grant.Session, grant.Expires);
        request.Request.Headers.Cookie = request.Response.Headers.SetCookie.ToString().Split(';')[0];
        Assert.True(await setup.CanConfigureAsync(request));
        Assert.False(ManagementAccess.Admit(Trusted, request));
        Assert.Equal(grant.Session, request.Items[typeof(ConsoleSetupGrant)]);
        var connections = new InstallationSessionConnections(installation,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<InstallationSessionConnections>.Instance);
        using var ended = new CancellationTokenSource();
        var lifetime = new RequestLifetime(ended);
        request.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(lifetime);
        connections.TrackRecovery(request, grant.Session);
        await connections.RevokeInvalidAsync(default);
        Assert.False(ended.IsCancellationRequested);
        await installation.IssueConsoleSetupAsync(10);
        await connections.RevokeInvalidAsync(default);
        Assert.True(ended.IsCancellationRequested);
    }

    [Fact]
    public void InventoryRetainsStoppedServicesWithoutDuplicatingLoadedUnits()
    {
        var rows = SqliteLinuxServiceModuleDataService.MergeServiceInventory(
            "live.service loaded active running Live service",
            "live.service enabled enabled\nstopped.service disabled disabled\nlink.service alias -\ninstance@.service disabled -");
        Assert.Equal(2, rows.Count);
        Assert.Equal("active", rows.Single(x => x.UnitName == "live.service").ActiveState);
        Assert.Equal("inactive", rows.Single(x => x.UnitName == "stopped.service").ActiveState);
    }

    [Fact]
    public async Task DelegatedSessionIsSeparateFromConsoleRecovery()
    {
        var request = Request();
        foreach (var grant in new[] { ManagementGrant.PairedMachine, ManagementGrant.Tunnel })
        {
            request.Items[typeof(ManagementGrant)] = grant;
            var actor = new HostAdministrationContext(new HttpContextAccessor { HttpContext = request },
                new Session(request.User), null!);
            Assert.Null(await actor.GetAdministratorIdAsync());
            Assert.False(StorageApiEndpointExtensions.HasAdministratorAccess(request));
            Assert.False(LicensingAccess.Trusted(request));
            Assert.False(HostBrowserConnect.CanLaunch(request));
            var credentials = new SavedCredentialAccessContext(new Session(request.User), null!,
                new HttpContextAccessor { HttpContext = request });
            Assert.Equal(Guid.Empty, await credentials.GetAuthenticatedUserIdAsync());
            // A remote grant must never reach the first enabled account's SSH profiles.
            var profiles = new ConnectionProfileUserResolver(null!, credentials, actor);
            Assert.Null(await profiles.ResolveAsync(request.User));
            Assert.Equal(Guid.Empty, RemoteDesktopEndpointExtensions.RequestUserId(request));
            Assert.False(ManagementAccess.ConsoleRecovery(request));
        }
        request.Items[typeof(ManagementGrant)] = ManagementGrant.Recovery;
        Assert.True(ManagementAccess.ConsoleRecovery(request));
    }

    private static async Task<LinuxMadeSaneDbContext> DatabaseAsync()
    {
        var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private sealed class Session(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class RequestLifetime(CancellationTokenSource source) : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; } = source.Token;
        public void Abort() => source.Cancel();
    }

    private sealed class Network : ITrustedNetworkAccessService
    {
        public TrustedNetworkAccessResult Rule { get; set; } = Trusted;
        public Task<TrustedNetworkAccessResult> EvaluateAsync(IPAddress? remoteAddress, string? requestHost,
            CancellationToken cancellationToken = default) => Task.FromResult(Rule);
    }
}
