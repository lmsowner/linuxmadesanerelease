// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using LinuxMadeSane.Web.NativeWorkspace;

using System.Net;
using Microsoft.AspNetCore.SignalR;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using LinuxMadeSane.Application;
using LinuxMadeSane.Application.Contracts.Ai;
using LinuxMadeSane.Application.Contracts.DesktopAssistant;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models.DesktopSession;
using LinuxMadeSane.Core.Models.LocalAi;
using LinuxMadeSane.Core.Models.Scheduling;
using LinuxMadeSane.Core.Versioning;
using LinuxMadeSane.Infrastructure;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Web.Components;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

using LinuxMadeSane.Web.Workspace;

namespace LinuxMadeSane.Web;

public class Program
{
    private const string AntiforgeryCookieName = "lms.antiforgery";
    internal const string OriginalConnectionRemoteIpAddressItemKey = "LmsOriginalConnectionRemoteIpAddress";
    internal const string OriginalRequestHostItemKey = "LmsOriginalRequestHost";

    public static void Main(string[] args)
    {
        const string rotateJournal = "--rotate-local-journal";
        if (args.Any(arg => arg.Equals(rotateJournal, StringComparison.OrdinalIgnoreCase) ||
                            arg.StartsWith(rotateJournal + "=", StringComparison.OrdinalIgnoreCase)))
        {
            if (args is not [rotateJournal])
            {
                Console.Error.WriteLine("Usage: LinuxMadeSane.Web --rotate-local-journal");
                Environment.ExitCode = 2;
                return;
            }

            // This console request never starts the application or falls back to sudo.
            var receipt = LocalJournalRotation.RotateAsync(CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                operation = "rotate", resource = "local-journal", request = receipt.Request.ToString("N"),
                state = receipt.Result.ToString().ToLowerInvariant()
            }));
            Environment.ExitCode = receipt.Result == LocalJournalRotation.Outcome.Rotated ? 0 : 1;
            return;
        }

        if (args is [ChromiumPageRenderer.InstallCommand])
        {
            Environment.ExitCode = ChromiumPageRenderer.InstallBrowser();
            return;
        }
        if (TryHandlePrivilegedDriveUsageCommand(args))
        {
            return;
        }

        var launchDirectory = Environment.CurrentDirectory;

        if (args.Any(argument =>
                argument.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--version", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(ResolveProductVersion());
            return;
        }

        var builder = WebApplication.CreateBuilder(args);
        ApplyDefaultUrls(builder);

        // Add services to the container.
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents(options => BrowserCircuitPolicy.Apply(options, builder.Configuration))
            .AddHubOptions(options =>
            {
                options.AddFilter<ConnectedUserHubFilter>();
                // The file editor accepts up to 256 KiB of text. Input events
                // include the whole document and JSON escaping, so SignalR's
                // 32 KiB default would disconnect legitimate edits.
                options.MaximumReceiveMessageSize = 2 * 1024 * 1024;
            });
        builder.Services.AddSingleton<ConnectedUserRegistry>();
        builder.Services.AddSingleton<LanIsolation>();
        builder.Services.AddSingleton<SecurityTrials>();
        builder.Services.AddScoped<SecurityVisit>();
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
            sp => sp.GetRequiredService<SecurityVisit>());
        builder.Services.AddScoped<PortalDisplayContext>();
        builder.Services.AddSingleton<HostBranding>();
        builder.Services.AddScoped(sp => sp.GetRequiredService<HostBranding>().Current);
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HostBranding>());
        builder.Services.AddScoped<HttpServicePagePreview>();
        builder.Services.AddSingleton<IHttpServicePageRenderer, ChromiumPageRenderer>();
        builder.Services.AddSingleton<LocalListeningAddressService>();
        builder.Services.AddSingleton<ILocalListeningAddressService>(sp=>sp.GetRequiredService<LocalListeningAddressService>());
        builder.Services.AddSingleton<LinuxMadeSane.Core.Abstractions.IHostIpv4AddressService>(sp=>sp.GetRequiredService<LocalListeningAddressService>());
        builder.Services.AddSingleton<ConnectedUserDnsResolver>();
        builder.Services.AddScoped<LmsHostEdgeGatewaySummaryService>();
        builder.Services.AddSingleton<IBenchmarkProcessRunner, BenchmarkProcessRunner>();
        builder.Services.AddSingleton<PerformanceBenchmarkService>();
        builder.Services.AddScoped<LmsHostBenchmarkService>();
        builder.Services.AddSingleton(_ => new PageStatusCacheStore(TimeProvider.System));
        builder.Services.AddScoped(sp => new PageStatusCache(sp.GetRequiredService<PageStatusCacheStore>(),
            () => sp.GetRequiredService<ISavedCredentialAccessContext>().GetAuthenticatedUserIdAsync()));
        builder.Services.AddSingleton<FleetPackageUpdateService>();
        builder.Services.AddSingleton<LinuxMadeSane.Application.Vulnerabilities.TrivyEngine>();
        builder.Services.AddScoped<LinuxMadeSane.Infrastructure.Services.Vulnerabilities.VulnerabilityStore>();
        builder.Services.AddScoped<LinuxMadeSane.Core.Models.Vulnerabilities.IOsPackageInventorySource,LinuxMadeSane.Infrastructure.Services.Vulnerabilities.OsPackageInventorySource>();
        builder.Services.AddScoped<LinuxMadeSane.Infrastructure.Services.Vulnerabilities.TrivyInstaller>();
        builder.Services.AddScoped<PortalVulnerabilityClient>();
        builder.Services.AddHttpClient("PortalVulnerabilityScanning",client=>{client.Timeout=TimeSpan.FromSeconds(60);client.MaxResponseContentBufferSize=32*1024*1024;})
            .ConfigurePrimaryHttpMessageHandler(()=>new SocketsHttpHandler{AllowAutoRedirect=false,ConnectTimeout=TimeSpan.FromSeconds(10)});
        builder.Services.AddSingleton<LinuxMadeSane.Infrastructure.Services.Vulnerabilities.PackageConsumers>();
        builder.Services.AddSingleton<VulnerabilityCoordinator>();
        builder.Services.AddSingleton<LinuxMadeSane.Core.Models.Vulnerabilities.IVulnerabilityScanner>(sp=>sp.GetRequiredService<VulnerabilityCoordinator>());
        builder.Services.AddHostedService(sp=>sp.GetRequiredService<VulnerabilityCoordinator>());

        builder.Services.AddScoped<OverviewRefreshPreference>();
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
            sp => sp.GetRequiredService<OverviewRefreshPreference>());
        builder.Services.AddSingleton(sp => new OverviewSampler(
            sp.GetRequiredService<ILocalSystemMonitorService>(), TimeProvider.System));
        builder.Services.AddScoped<RemoteDesktopMenuNames>();
        builder.Services.AddSingleton<ConnectedUserHubFilter>();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMemoryCache();
        if (OperatingSystem.IsLinux() && builder.Configuration.GetValue("Memory:CompactWhenQuiet", true))
        {
            builder.Services.AddSingleton<CircuitRetirement>();
            builder.Services.AddSingleton<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
                sp => sp.GetRequiredService<CircuitRetirement>());
            builder.Services.AddHostedService<IdleHeapMaintenance>();
        }
        builder.Services.AddScoped<HostAiAvailabilityService>();
        builder.Services.AddScoped<LinuxMadeSane.Infrastructure.Licensing.SqliteLicensingStore>();
        builder.Services.AddScoped<LinuxMadeSane.Web.Services.Licensing.LocalLicensingService>();
        builder.Services.AddSingleton<LinuxMadeSane.Web.Services.Licensing.LicensingAccess>();
        builder.Services.AddSingleton<LinuxMadeSane.Core.Licensing.LicensingClock>();
        builder.Services.AddSingleton(new LinuxMadeSane.Core.Licensing.EntitlementVerifier(
            builder.Configuration.GetSection("Licensing:TrustedPublicKeys").Get<Dictionary<string, string>>() ?? new()));
        builder.Services.AddHttpClient("HostAiAvailability").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddRequiredComponentServices(builder.Configuration, builder.Environment.ContentRootPath);
        builder.Services.AddAntiforgery(options =>
        {
            options.Cookie.Name = AntiforgeryCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.Path = "/";
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                                       ForwardedHeaders.XForwardedHost |
                                       ForwardedHeaders.XForwardedProto;
            options.KnownProxies.Add(IPAddress.Loopback);
            options.KnownProxies.Add(IPAddress.IPv6Loopback);
        });
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "lms.remote";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.LoginPath = "/login";
                options.AccessDeniedPath = "/access-denied";
                // Only a browser interaction renews the ticket. Polls and background requests must stay idle.
                options.SlidingExpiration = false;
                options.ExpireTimeSpan = TimeSpan.FromHours(12);
                options.Events = new CookieAuthenticationEvents
                {
                    OnSigningIn = context =>
                    {
                        if (context.Properties.AllowRefresh == true && context.Principal?.Identity is ClaimsIdentity identity &&
                            !identity.HasClaim(claim => claim.Type == "lms:session-id"))
                            identity.AddClaim(new Claim("lms:session-id", Guid.NewGuid().ToString("N")));
                        return Task.CompletedTask;
                    },
                    OnValidatePrincipal = ValidateRemoteSessionAsync
                };
            });
        builder.Services.AddSingleton<InstallationAdministrator>();
        builder.Services.AddSingleton<InstallationSessionConnections>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<InstallationSessionConnections>());
        builder.Services.AddWorkspace();
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("lms-licensing", context => RateLimitPartition.GetFixedWindowLimiter(
                BuildRateLimitPartitionKey(context), _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            options.AddPolicy("lms-auth-start", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    BuildRateLimitPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0
                    }));
            options.AddPolicy("lms-auth-verify", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    BuildRateLimitPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0
                    }));
        });
        builder.Services.AddSingleton<ITransientConnectionSecretStore, TransientConnectionSecretStore>();
        builder.Services.AddSingleton<DesktopAssistantLaunchTicketStore>();
        builder.Services.AddSingleton<DesktopAssistantNativeThemeStore>();
        builder.Services.AddSingleton<IDesktopAssistantLaunchTicketStore>(serviceProvider =>
            serviceProvider.GetRequiredService<DesktopAssistantLaunchTicketStore>());
        builder.Services.AddSingleton<IDesktopAssistantLaunchTicketIssuer>(serviceProvider =>
            serviceProvider.GetRequiredService<DesktopAssistantLaunchTicketStore>());
        builder.Services.AddSingleton<TerminalWorkspaceRegistry>();
        builder.Services.AddScoped<HomeLabTerminalTaskLauncher>();
        builder.Services.AddScoped<SshMountTerminalTaskLauncher>();
        builder.Services.AddScoped<HomeLabTerminalCommandService>();
        builder.Services.AddSingleton<FileBrowserWorkspaceRegistry>();
        builder.Services.AddSingleton<FileActionQueueService>();
        builder.Services.AddSingleton<BrowserFileTransferService>();
        builder.Services.AddScoped<ShareMountsWorkspaceService>();
        builder.Services.AddScoped<ConnectionProfileUserResolver>();
        builder.Services.AddScoped<ISavedCredentialAccessContext, SavedCredentialAccessContext>();
        builder.Services.AddScoped<Services.Virtualisation.VirtualInventory>();
        builder.Services.AddScoped<Services.Virtualisation.VirtualOperations>();
        builder.Services.AddSingleton<Services.Virtualisation.LinuxGuide>();
        builder.Services.AddSingleton<Services.Virtualisation.OsDiscoveryCache>();
        builder.Services.AddScoped<Services.Virtualisation.OsDiscovery>();
        builder.Services.AddScoped<Services.Virtualisation.VirtualSetup>();
        builder.Services.AddScoped<Services.Virtualisation.GuestLifecycle>();
        builder.Services.AddScoped<Services.Virtualisation.GuestDevices>();
        builder.Services.AddScoped<Services.Virtualisation.GuestDisks>();
        builder.Services.AddScoped<Services.Virtualisation.GuestPci>();
        builder.Services.AddScoped<Services.Virtualisation.GuestConnections>();
        builder.Services.AddSingleton<LinuxMadeSane.Application.Interfaces.IEdgeGatewayGuestLease, Services.Virtualisation.EdgeGatewayGuestLease>();
        builder.Services.AddScoped<Services.Virtualisation.BackupPlanner>();
        builder.Services.AddScoped<Services.Virtualisation.GuestSnapshots>();
        builder.Services.AddScoped<Services.Virtualisation.Provisioner>();
        builder.Services.AddScoped<Services.Virtualisation.NetworkPlanner>();
        builder.Services.AddSingleton<Services.Virtualisation.VirtualJournal>();
        builder.Services.AddHostedService<Services.Virtualisation.MediaExpiry>();
        builder.Services.AddScoped<Services.Virtualisation.VirtualSerialConsole>();
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
            sp => sp.GetRequiredService<Services.Virtualisation.VirtualSerialConsole>());
        builder.Services.AddScoped<HostAdministrationContext>();
        builder.Services.AddScoped<IHostAdministrationContext>(sp => sp.GetRequiredService<HostAdministrationContext>());
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
            sp => sp.GetRequiredService<HostAdministrationContext>());
        builder.Services.AddScoped<IHostAdministratorCredentials, HostAdministratorCredentials>();
        builder.Services.AddSingleton<RemoteLmsTunnelAccessService>();
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, PortalOperationCircuit>();
        builder.Services.AddSingleton<PairedMachineAccess>();
        builder.Services.AddSingleton<DirectLmsChallenges>();
        builder.Services.AddSingleton<ManagementCheckLimits>();
        builder.Services.AddSingleton(_ => new SshLaunchTickets(TimeProvider.System));
        builder.Services.AddSingleton<LmsAccountPairings>();
        builder.Services.AddSingleton<LmsManagementStore>();
        builder.Services.AddSingleton<PeerChannel>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PeerChannel>());
        builder.Services.AddScoped<LmsManagementLinks>();
        builder.Services.AddSingleton<BrowserRegistrationState>();
        builder.Services.AddScoped<BrowserRegistration>();
        builder.Services.AddScoped<IHostSshRepair, HostSshRepair>();
        builder.Services.AddHttpClient("lms-management", client => { client.Timeout = TimeSpan.FromSeconds(6); client.MaxResponseContentBufferSize = 8192; })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false });
        builder.Services.AddScoped<DirectLmsConnect>();
        builder.Services.AddHttpClient("direct-lms-control", c => c.MaxResponseContentBufferSize = 8192)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        builder.Services.AddHttpClient("direct-lms-proof", c => { c.Timeout = TimeSpan.FromSeconds(4); c.MaxResponseContentBufferSize = 4096; })
            .ConfigurePrimaryHttpMessageHandler(DirectLmsConnect.CreateProofHandler);
        builder.Services.AddSingleton<RemoteLmsRelayCaddyService>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<RemoteLmsRelayCaddyService>());
        builder.Services.AddSingleton<RemoteLmsSshTunnelService>();
        builder.Services.AddSingleton<DesktopSetupOperations>();
        builder.Services.AddScoped<DesktopHostSessions>();
        builder.Services.AddScoped<DesktopHostAccess>();
        builder.Services.AddSingleton<IDesktopShareHost, DesktopShareHost>();
        builder.Services.AddSingleton<RemoteDesktopTrustedAccess>();
        builder.Services.AddSingleton<RemoteDesktopSessionRegistry>();
        if (Endpoints.Origin(builder.Configuration) != null)
        {
            builder.Services.AddSingleton<ApplicationDirectory>();
            builder.Services.AddSingleton<WebAppDirectory>();
            builder.Services.AddTransient<WebWindow>();
            builder.Services.AddScoped<IWorkspaceApprovalSource, WebApprovalSource>();
        }
        builder.Services.AddSingleton<LinuxMadeSane.Core.Abstractions.Portal.IWorkspaceDesktopActivity>(sp => sp.GetRequiredService<RemoteDesktopSessionRegistry>());
        builder.Services.AddSingleton<RemoteDesktopDiscoveryJobs>();
        builder.Services.AddSingleton<RemoteDesktopBridge>();
        builder.Services.AddSingleton<RemoteDesktopRuntime>();
        builder.Services.AddScoped<RemoteDesktopConnections>();
        builder.Services.AddScoped<LmsDesktopAccess>();
        builder.Services.AddSingleton<DesktopViewIntents>();
        builder.Services.AddSingleton<ServerUpgradeLaunches>();
        builder.Services.AddSingleton<LmsHostSetupLaunches>();
        builder.Services.AddSingleton<LmsHostDesktopAvailabilityService>();
        builder.Services.AddScoped<RemoteDesktopAuthorizer>();
        builder.Services.AddHostedService<RemoteDesktopSessionMonitor>();
        builder.Services.AddHttpClient("LmsRemoteDesktop", c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).RemoveAllLoggers();
        builder.Services.AddSingleton<OnDemandAppLaunchTicketStore>();
        builder.Services.AddSingleton<OnDemandAppLaunchCoordinator>();
        builder.Services.AddSingleton<HttpServiceDiscoveryCoordinator>();
        builder.Services.AddHostedService(serviceProvider =>
            serviceProvider.GetRequiredService<HttpServiceDiscoveryCoordinator>());
        builder.Services.AddHostedService<EdgeGatewayConfigurationStartupService>();
        builder.Services.AddHostedService<EdgeGatewayZoneRefreshService>();
        builder.Services.AddHostedService<OnDemandAppCleanupHostedService>();
        builder.Services.AddHostedService<SftpAuditRetentionService>();
        builder.Services.AddScoped<LocalInstanceIdentityService>();
        builder.Services.AddScoped<PasskeyAuthenticationService>();
        builder.Services.AddHttpClient("PortalActivation").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddScoped<PortalAddonBootstrapService>();
        builder.Services.AddHostedService<PortalAddonUpdateService>();
        builder.Services.AddSingleton<HostRebootMonitor>();
        builder.Services.AddSingleton<PortalHostMaintenanceService>();
        builder.Services.AddScoped<LogSearchService>();
        builder.Services.AddSingleton<FleetPortalRegistrationService>();
        builder.Services.Configure<ApplicationUpdateOptions>(builder.Configuration.GetSection("ApplicationUpdates"));
        builder.Services.AddHttpClient("ApplicationUpdates", client =>
            client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        builder.Services.AddSingleton(provider =>
            new ApplicationUpdateService(
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("ApplicationUpdates"),
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ApplicationUpdateOptions>>(),
                provider.GetRequiredService<ILogger<ApplicationUpdateService>>(),
                new ApplicationReleaseChannel(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(builder.Configuration.GetConnectionString("LinuxMadeSane") ?? "Data Source=data/linuxmadesane.db").DataSource,
                    builder.Environment.ContentRootPath))!, "update-channel.json")), provider.GetRequiredService<NotificationEvents>()));
        builder.Services.AddScoped<LmsUiRepairService>();
        builder.Services.AddScoped<LmsAccountCopyService>();
        builder.Services.AddScoped<HostAccountLinks>();
        builder.Services.AddScoped<AccountLinkSsh>();
        builder.Services.AddScoped<AccountOtpRegistration>();
        builder.Services.AddScoped<SshKeyDistributionService>();
        builder.Services.AddScoped<CloudflareTokenTransfer>();
        builder.Services.AddScoped<ICloudflareTokenSender, CloudflareTokenSshSender>();
        builder.Services.AddHostedService<CloudflareTokenInbox>();
        builder.Services.AddHttpClient<LmsWebUiProbe>(client => client.MaxResponseContentBufferSize = 2 * 1024 * 1024)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                // This client sends anonymous UI probes only. LMS installs use a self-signed certificate.
                ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None ||
                    certificate is not null && certificate.Subject == certificate.Issuer &&
                    certificate.NotBefore <= DateTime.Now && certificate.NotAfter >= DateTime.Now
            });
        builder.Services.AddHttpClient<LmsHostUpdateAvailabilityService>()
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                AllowAutoRedirect = false
            });
        builder.Services.AddHostedService<ApplicationUpdateHostedService>();
        builder.Services.AddScoped<TerminalWorkspaceAccessor>();
        builder.Services.AddApplicationServices();
        builder.Services.AddInfrastructureServices(builder.Configuration, builder.Environment.ContentRootPath);
        PluginModuleLoader.ConfigureServices(builder);

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<SqliteDatabaseInitializer>();
            initializer.InitializeAsync().GetAwaiter().GetResult();
        }

        if (args is ["installation-admin", var installationCommand])
        {
            Environment.ExitCode = InstallationAdministratorConsole.RunAsync(app.Services, installationCommand).GetAwaiter().GetResult();
            return;
        }

        RegisterStartupConsoleSummary(app);

        // Configure the HTTP request pipeline.
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error");
            // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            ConnectedUserClientAddress.Capture(context);
            context.Items[OriginalConnectionRemoteIpAddressItemKey] = context.Connection.RemoteIpAddress;
            context.Items[OriginalRequestHostItemKey] = context.Request.Host;
            await next();
        });
        app.UseLmsInterfaceAccess();
        app.UseForwardedHeaders();
        app.Use(PortalOperationCircuit.RestrictRequestAsync);
        app.Use(Endpoints.BrowserAccessAsync);
        app.Use(WorkspaceEndpoints.IsolateAsync);
        app.Use(SftpApiAccess.AuthenticateAsync);
        app.UseLocalAiPeerApiPortIsolation();
        app.UseApplicationAgent();
        var forceHttpsRedirection = IsHttpsRedirectionForced(app.Configuration);
        var isDevelopment = app.Environment.IsDevelopment();
        app.UseWhen(
            context => ShouldApplyHttpsRedirection(context, isDevelopment, forceHttpsRedirection),
            branch => branch.UseHttpsRedirection());
        app.Use(async (context, next) =>
        {
            var workspaceId = context.Request.Cookies.TryGetValue(TerminalWorkspaceAccessor.CookieName, out var cookieValue) &&
                              Guid.TryParseExact(cookieValue, "N", out _)
                ? cookieValue
                : Guid.NewGuid().ToString("N");

            context.Items[TerminalWorkspaceAccessor.HttpContextItemKey] = workspaceId;

            if (workspaceId != cookieValue)
            {
                context.Response.Cookies.Append(
                    TerminalWorkspaceAccessor.CookieName,
                    workspaceId,
                    new CookieOptions
                    {
                        HttpOnly = true,
                        IsEssential = true,
                        SameSite = SameSiteMode.Lax,
                        Secure = context.Request.IsHttps
                    });
            }

            await next();
        });
        app.UseAuthentication();
        app.Use(WorkspaceEndpoints.SetPrincipalAsync);
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.Items.ContainsKey(typeof(InstallationAdministrator)))
            {
                RespondToEndedInstallationSession(context);
                return;
            }
            if (context.User.FindFirstValue(InstallationAdministrator.SessionClaim) is not { } session)
            {
                await next();
                return;
            }
            var connections = context.RequestServices.GetRequiredService<InstallationSessionConnections>();
            connections.Track(context, session);
            try
            {
                if (await context.RequestServices.GetRequiredService<InstallationAdministrator>().ValidSessionAsync(session, context.RequestAborted))
                    await next();
                else
                {
                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    RespondToEndedInstallationSession(context);
                }
            }
            finally { connections.Remove(context); }
        });

        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method) &&
                context.Request.Path == "/setup" &&
                !context.Request.IsHttps &&
                bool.TryParse(context.RequestServices.GetRequiredService<IConfiguration>()["Setup:RequireHttps"], out var requireHttps) &&
                requireHttps)
            {
                var host = context.Request.Host.Host;
                if (host.Contains(":", StringComparison.Ordinal) && !host.StartsWith("[", StringComparison.Ordinal))
                {
                    host = $"[{host}]";
                }

                var port = context.RequestServices.GetRequiredService<IConfiguration>()["Setup:HttpsPort"] ?? "5443";
                context.Response.Redirect($"https://{host}:{port}{context.Request.Path}{context.Request.QueryString}");
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method) &&
                context.Request.Path.Value?.Equals("/setup", StringComparison.OrdinalIgnoreCase) == true)
            {
                var recoveryService = context.RequestServices.GetRequiredService<LocalAccessRecoveryService>();
                if (await context.RequestServices.GetRequiredService<InstallationAdministrator>().LoginFormStateAsync(context.RequestAborted) == null &&
                    !await recoveryService.HasActiveTemporarySetupAsync(context.RequestAborted) &&
                    !await context.RequestServices.GetRequiredService<InitialSetupAccessService>().CanConfigureAsync(context) &&
                    !await context.RequestServices.GetRequiredService<InitialSetupAccessService>().CanShowMigrationAsync(context))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            await next();
        });

        app.Use(async (context, next) =>
        {
            if (WorkspaceEndpoints.OnHost(context))
            {
                await next();
                return;
            }
            if ((context.Request.Path.Value?.Equals("/login", StringComparison.OrdinalIgnoreCase) == true ||
                 context.Request.Path.Value?.Equals("/LMSMFALogin", StringComparison.OrdinalIgnoreCase) == true) &&
                !await context.RequestServices.GetRequiredService<InitialSetupAccessService>().HasSignInMethodAsync(context.RequestAborted) &&
                await context.RequestServices.GetRequiredService<InstallationAdministrator>().StatusAsync(context.RequestAborted) == null)
            {
                context.Response.Redirect("/setup");
                return;
            }

            if (AllowsAnonymousEntry(context.Request.Path))
            {
                await next();
                return;
            }

            if (context.User.Identity?.IsAuthenticated != true &&
                await context.RequestServices.GetRequiredService<InstallationAdministrator>().StatusAsync(context.RequestAborted) != null)
            {
                context.Response.Headers.CacheControl = "no-store";
                if (IsAuthenticationEntryPath(context.Request.Path))
                {
                    // Setup has its own credential check. Never give its anonymous endpoints trusted-LAN privileges.
                    await next();
                    return;
                }
                if (HttpMethods.IsGet(context.Request.Method) && !context.Request.Path.StartsWithSegments("/_blazor"))
                    context.Response.Redirect("/login?returnUrl=" + Uri.EscapeDataString(context.Request.PathBase + context.Request.Path + context.Request.QueryString));
                else context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (context.User.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim) ||
                await HasTemporaryRecoveryAccessAsync(context))
            {
                var setupAccess = context.RequestServices.GetRequiredService<InitialSetupAccessService>();
                var consoleSession = context.Items[typeof(ConsoleSetupGrant)] as string;
                if (!context.User.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim) &&
                    !(consoleSession != null && context.Request.Path == "/shares/identities") &&
                    !await setupAccess.HasUsableLoginAsync(context.RequestAborted) &&
                    !IsSetupPath(context.Request.Path) && !IsInitialSetupPath(context.Request.Path) &&
                    !context.Request.Path.StartsWithSegments("/auth/initial-setup") &&
                    !context.Request.Path.StartsWithSegments("/_blazor"))
                {
                    context.Response.Redirect("/setup");
                    return;
                }

                context.Items[typeof(ManagementGrant)] = context.User.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim)
                    ? ManagementGrant.Installation : ManagementGrant.Recovery;
                context.Items["LmsTrustedNetworkAccess"] = new TrustedNetworkAccessResult(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    context.Request.Host.Host, true, context.User.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim) ? InstallationAdministrator.Name : "Temporary setup code", true,
                    false, true, true, false);
                if (consoleSession == null)
                {
                    await next();
                    return;
                }
                var connections = context.RequestServices.GetRequiredService<InstallationSessionConnections>();
                connections.TrackRecovery(context, consoleSession);
                try { await next(); }
                finally { connections.Remove(context); }
                return;
            }

            // A machine session is scoped to the paired LMS gateway. It never supplies
            // personal claims and cannot delegate to another machine through Connect.
            if (IsOriginalLoopbackRequest(context) && context.User.Identity?.IsAuthenticated != true &&
                context.RequestServices.GetRequiredService<PairedMachineAccess>().Read(context) is { } machine)
            {
                context.Items[typeof(ManagementGrant)] = ManagementGrant.PairedMachine;
                context.Items["LmsTrustedNetworkAccess"] = new TrustedNetworkAccessResult(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown", machine.Host,
                    true, "Paired LMS machine", true, false, true, true, false);
                await next();
                return;
            }

            var remoteTunnelAccessService = context.RequestServices.GetRequiredService<RemoteLmsTunnelAccessService>();
            if (remoteTunnelAccessService.TryAuthorizeRequest(context, out var tunnelRegistration))
            {
                using var requestLifetime = tunnelRegistration;
                context.Items[typeof(ManagementGrant)] = ManagementGrant.Tunnel;
                context.Items["LmsTrustedNetworkAccess"] = new TrustedNetworkAccessResult(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    context.Request.Host.Host,
                    true,
                    "LMS SSH tunnel",
                    true,
                    false,
                    true,
                    true,
                    false);
                await next();
                return;
            }

            var trustedNetworkAccessService = context.RequestServices.GetRequiredService<ITrustedNetworkAccessService>();
            var accessResult = await trustedNetworkAccessService.EvaluateAsync(
                context.Connection.RemoteIpAddress,
                context.Request.Host.Host,
                context.RequestAborted);
            // Record only the actual network rule, before any proxy-specific overrides.
            if (context.Request.Path.StartsWithSegments(LinuxMadeSane.NativeWorkspace.Wire.Root))
                NativeWorkspace.Endpoints.RecordDirectNetworkAccess(context, accessResult);
            accessResult = await TryEvaluateNoAccessCloudflareLocalExposureAsync(
                context,
                trustedNetworkAccessService) ?? accessResult;
            accessResult = ManagementAccess.ForManagement(accessResult, context);
            context.Items["LmsTrustedNetworkAccess"] = accessResult;
            if (ManagementAccess.Admit(accessResult, context))
            {
                await next();
                return;
            }

            // A launcher navigation is an ordinary LMS page. Only viewers and API
            // requests need a non-redirecting response when the session has expired.
            if (IsDesktopViewerPath(context.Request.Path) && !IsWorkspaceNavigation(context.Request))
            {
                // Desktop windows and embedded clients must never navigate into LMS login/layout.
                if(accessResult.DeniedResponseMode==NetworkAccessDeniedResponseMode.EmptyNotFound)
                    await RespondToDeniedNetworkRequestAsync(context,accessResult);
                else
                {
                    context.Response.StatusCode=accessResult.IsAllowed ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
                    context.Response.Headers.CacheControl="no-store";
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync("Remote desktop access ended. Sign in to LMS in a separate window, then reconnect.");
                }
                return;
            }

            // A server circuit can invoke management services. Never admit an unauthorised
            // circuit or redirect a negotiation, upgrade or API call to an HTML page.
            if (accessResult.IsAllowed && ManagementAccess.RequiresStatusCode(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (accessResult.RequiresAuthentication && HttpMethods.IsGet(context.Request.Method) &&
                !IsAuthenticationEntryPath(context.Request.Path) &&
                !await context.RequestServices.GetRequiredService<InitialSetupAccessService>().HasSignInMethodAsync(context.RequestAborted))
            {
                context.Response.Redirect("/setup");
                return;
            }

            if (IsAuthenticationEntryPath(context.Request.Path))
            {
                if (accessResult.RequiresAuthentication)
                {
                    await next();
                    return;
                }

                await RespondToDeniedNetworkRequestAsync(context, accessResult);
                return;
            }

            if (context.Request.Path.StartsWithSegments("/access-denied"))
            {
                if (accessResult.DeniedResponseMode == NetworkAccessDeniedResponseMode.EmptyNotFound)
                {
                    await RespondToDeniedNetworkRequestAsync(context, accessResult);
                    return;
                }

                await next();
                return;
            }

            // Recovery does not permanently bypass interface policy. If access is
            // still protected when the recovery session ends, return to its code entry.
            // Validated sessions were already admitted above.
            if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
                await context.RequestServices.GetRequiredService<LocalAccessRecoveryService>()
                    .HasActiveTemporarySetupAsync(context.RequestAborted))
            {
                context.Response.Redirect(BuildInitialSetupRedirectTarget(
                    NormalizeReturnUrl($"{context.Request.Path}{context.Request.QueryString}")));
                return;
            }

            if (!accessResult.IsAllowed)
            {
                await RespondToDeniedNetworkRequestAsync(context, accessResult);
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.Redirect(BuildLoginRedirectTarget(context.Request.Path, context.Request.QueryString.Value));
                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        });

        app.UseWebSockets();
        app.UseRateLimiter();
        app.UseAntiforgery();

        app.MapStaticAssets();
        // The gateway already allows this prefix before authentication, including after a restart.
        app.MapGet(HostRebootMonitor.ProbePath, (HttpContext context, HostRebootMonitor monitor) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new
            {
                status = "ok",
                product = "linux-made-sane",
                bootChanged = monitor.HasRebooted(context.Request.Headers["X-LMS-Reboot-Check"].ToString())
            });
        });
        app.MapGet(EdgeGatewayAuthenticationPaths.Availability, async (
            HttpContext context,
            ITrustedNetworkAccessService trustedNetworkAccessService,
            RemoteLmsTunnelAccessService remoteTunnelAccessService) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            // This endpoint is intentionally anonymous so a browser can detect LMS after a
            // restart. Evaluate access here rather than relying on the normal access middleware,
            // which deliberately skips this path.
            var requiresAuthentication = !remoteTunnelAccessService.IsAuthorized(
                context.Connection.RemoteIpAddress,
                context.Request.Cookies[RemoteLmsTunnelAccessService.CookieName]) &&
                !await HasTemporaryRecoveryAccessAsync(context);
            if (requiresAuthentication)
            {
                var accessResult = await trustedNetworkAccessService.EvaluateAsync(
                    context.Connection.RemoteIpAddress,
                    context.Request.Host.Host,
                    context.RequestAborted);
                accessResult = await TryEvaluateNoAccessCloudflareLocalExposureAsync(
                    context,
                    trustedNetworkAccessService) ?? accessResult;
                requiresAuthentication = ManagementAccess.ForManagement(accessResult, context).RequiresAuthentication;
            }

            return Results.Json(new
            {
                status = "ok",
                product = "linux-made-sane",
                requiresAuthentication
            });
        });
        app.MapGet("/healthz/ai", async (HttpContext context, HostAiAvailabilityService ai) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(await ai.GetLocalAsync(context.RequestAborted));
        });
        app.MapGet("/healthz", (ApplicationUpdateService updates) => Results.Json(new
        {
            status = "ok",
            product = "linux-made-sane",
            name = "Linux Made Sane",
            // Older clients fall back to an SSH installer if the protocol is missing.
            supportsManagedUpdates = true,
            signedCeUpdates = true,
            allowsManagedInstallation = updates.AllowsManagedInstallation,
            version = ResolveProductVersion(),
            buildType = updates.GetStatus().BuildType,
            buildId = CeFeedback.BuildId,
            releaseChannel = updates.GetStatus().Channel
        }));
        app.MapGet("/on-demand-apps/open", (
            HttpContext context,
            OnDemandAppLaunchCoordinator launches,
            string? service,
            Guid? lease) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";

            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = context.User.FindFirstValue(ClaimTypes.Email);
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email))
            {
                return Results.Unauthorized();
            }

            var jobId = launches.Start(new OnDemandAppLaunchRequest(
                service ?? string.Empty,
                lease.GetValueOrDefault() == Guid.Empty ? Guid.NewGuid() : lease!.Value,
                userId,
                email,
                context.Request.Host.Host,
                context.Request.IsHttps));
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Content(BuildOnDemandAppLaunchProgressHtml(jobId), "text/html", Encoding.UTF8);
        }).RequireAuthorization();
        app.MapGet("/on-demand-apps/launch/{jobId:guid}/status", (
            HttpContext context,
            Guid jobId,
            OnDemandAppLaunchCoordinator launches) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var snapshot = launches.GetSnapshot(jobId, userId);
            return snapshot is null ? Results.NotFound() : Results.Json(snapshot);
        }).RequireAuthorization();
        app.MapGet("/on-demand-apps/launch/{jobId:guid}/complete", async (
            HttpContext context,
            Guid jobId,
            OnDemandAppLaunchCoordinator launches,
            OnDemandAppLaunchTicketStore launchTickets) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var snapshot = launches.GetSnapshot(jobId, userId);
            if (snapshot is null)
            {
                return Results.NotFound();
            }

            if (snapshot.State == "failed")
            {
                return Results.Content(
                    BuildOnDemandAppLaunchFailureHtml(snapshot.Error ?? "The temporary app connection could not be created."),
                    "text/html",
                    Encoding.UTF8,
                    StatusCodes.Status400BadRequest);
            }

            var launch = launches.GetCompletedLaunch(jobId, userId);
            if (launch is null)
            {
                return Results.StatusCode(StatusCodes.Status409Conflict);
            }

            context.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; style-src 'self' 'unsafe-inline'; script-src 'self'; form-action https://{launch.Hostname}";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var authentication = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            var ticket = launchTickets.Issue(
                context.User,
                launch.Hostname,
                authentication.Properties?.IssuedUtc,
                authentication.Properties?.ExpiresUtc);
            return Results.Content(BuildOnDemandAppLaunchHtml(launch, ticket), "text/html", Encoding.UTF8);
        }).RequireAuthorization();
        app.MapGet("/auth/mail-relay/google/callback", async (string? state, string? code,
            LinuxMadeSane.Infrastructure.Services.GoogleMailAuthorisation authorisation, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            var success = !string.IsNullOrEmpty(state) && !string.IsNullOrEmpty(code) &&
                await authorisation.CompleteAsync(state, code, context.RequestAborted);
            return Results.Content(success ? "Google connected. Return to the LMS setup dialog and click Check connection."
                : "Google connection was not completed. Return to LMS and connect again.", "text/plain");
        });

        // Postfix's native pipe adapter is the only caller. Never trust forwarded
        // loopback headers or an LMS browser session as authorisation to submit mail.
        app.MapPost("/internal/mail-relay/deliver", async (HttpContext context,
            LinuxMadeSane.Core.Abstractions.IMailRelayStore relay,
            LinuxMadeSane.Core.Abstractions.ISecretStore secrets,
            LinuxMadeSane.Infrastructure.Services.MailRelayApiDeliveryService delivery) =>
        {
            if (!IsOriginalLoopbackRequest(context) || !IsOriginalLoopbackRequestHost(context)) return Results.NotFound();
            var configuration = await relay.GetConfigurationAsync(context.RequestAborted);
            var reference = configuration?.Outbound.Api.BridgeSecretReference;
            var expected = string.IsNullOrWhiteSpace(reference) ? null : await secrets.ResolveSecretAsync(reference, context.RequestAborted);
            var supplied = context.Request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(expected) || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes("Bearer " + expected), System.Text.Encoding.UTF8.GetBytes(supplied))) return Results.Unauthorized();
            var bodyLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = 36000000;
            if (context.Request.ContentLength is null or > 36000000) return Results.StatusCode(413);
            LinuxMadeSane.Application.Contracts.MailRelay.OutboundMailMessage? message;
            try { message = await context.Request.ReadFromJsonAsync<LinuxMadeSane.Application.Contracts.MailRelay.OutboundMailMessage>(context.RequestAborted); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest("Invalid queued mail payload."); }
            if (message is null || message.Mime is null || message.Mime.Length > 26214400 || message.QueueId is null || message.Recipients is null || message.EnvelopeSender is null) return Results.BadRequest();
            var result = await delivery.DeliverAsync(message, context.RequestAborted);
            return Results.Json(new { outcome = (int)result.Outcome, detail = result.Detail });
        }).DisableAntiforgery();

        app.MapPost("/edge-auth/on-demand", async (
            HttpContext context,
            OnDemandAppLaunchTicketStore launchTickets) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var ticket = launchTickets.Consume(form["ticket"].ToString(), context.Request.Host.Host);
            if (ticket is null)
            {
                return Results.Unauthorized();
            }

            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                ticket.Principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = false,
                    IssuedUtc = ticket.SessionIssuedUtc ?? DateTimeOffset.UtcNow,
                    ExpiresUtc = ticket.SessionExpiresUtc ?? DateTimeOffset.UtcNow.AddHours(12)
                });
            // This endpoint is reached through the temporary app hostname. Use that
            // ticket-bound hostname explicitly so the browser can never fall back to
            // the LMS host when it follows the post-authentication redirect.
            return Results.Redirect($"https://{ticket.ExpectedHost}/");
        }).DisableAntiforgery();
        app.MapPost("/on-demand-apps/lease/{leaseId:guid}/heartbeat", async (
            HttpContext context,
            Guid leaseId,
            OnDemandAppService onDemandApps) =>
        {
            var email = context.User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
            return await onDemandApps.TouchAsync(leaseId, email, context.RequestAborted)
                ? Results.NoContent()
                : Results.NotFound();
        }).DisableAntiforgery().RequireAuthorization();
        app.MapPost("/on-demand-apps/lease/{leaseId:guid}/release", async (
            HttpContext context,
            Guid leaseId,
            OnDemandAppService onDemandApps) =>
        {
            var email = context.User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
            return await onDemandApps.ReleaseAsync(leaseId, email, context.RequestAborted)
                ? Results.NoContent()
                : Results.NotFound();
        }).DisableAntiforgery().RequireAuthorization();
        app.MapPost("/auth/setup/authorize", async (
            HttpContext context,
            LocalAccessRecoveryService recoveryService,
            TemporarySetupAuthorizationService setupAuthorization) =>
        {
            if (!context.Request.IsHttps &&
                bool.TryParse(context.RequestServices.GetRequiredService<IConfiguration>()["Setup:RequireHttps"], out var requireHttps) &&
                requireHttps)
            {
                return Results.BadRequest("Initial setup must be completed over HTTPS.");
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());
            var installation = context.RequestServices.GetRequiredService<InstallationAdministrator>();
            var state = await installation.LoginFormStateAsync(context.RequestAborted);
            var method = form["consoleMethod"].ToString();
            if (state != null || method.Length != 0)
            {
                if (!context.Request.IsHttps && !(IsOriginalLoopbackRequest(context) && IsOriginalLoopbackRequestHost(context)))
                    return Results.BadRequest("Use the HTTPS setup URL or a local SSH port forward.");
                if (!await ValidateInitialSetupAntiforgeryAsync(context)) return Results.BadRequest("Reload setup and try again.");
                var code = form["temporarySetupCode"].ToString();
                var otp = string.Concat(form["installationOtp"].ToArray());
                ConsoleSetupGrant? grant = null;
                if (method.Length != 0 || state?.ConsoleSetup == true)
                    grant = await installation.RedeemConsoleSetupAsync(method, method == "otp" ? otp : code, context.RequestAborted);
                else if (await installation.RedeemAsync(code, otp, context.RequestAborted) is { } legacy)
                    grant = new(legacy.Session, legacy.Expires, true, legacy.MfaVerified);
                if (grant == null)
                    return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl, "That setup credential was not accepted. Use the latest console install and check the expiry."));
                if (!grant.Bootstrap)
                {
                    setupAuthorization.Authorize(context.Response, context.Request.IsHttps, grant.Session, grant.Expires);
                    return Results.LocalRedirect("/setup");
                }
                List<Claim> claims = [new(ClaimTypes.Name, InstallationAdministrator.Name),
                    new(ClaimTypes.NameIdentifier, "installation-administrator"),
                    new(InstallationAdministrator.SessionClaim, grant.Session),
                    new("amr", "installation")];
                if (grant.MfaVerified) claims.Add(new Claim("lms:mfa", "true"));
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
                    new AuthenticationProperties { AllowRefresh = false, ExpiresUtc = grant.Expires });
                return Results.LocalRedirect(returnUrl);
            }

            var result = await recoveryService.ConsumeTemporarySetupCodeAsync(
                form["temporarySetupCode"].ToString(),
                context.Connection.RemoteIpAddress?.ToString(),
                context.RequestAborted);
            if (!result.Succeeded)
            {
                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl, result.ErrorMessage));
            }

            setupAuthorization.Authorize(context.Response, context.Request.IsHttps, result.AuthorizationId, result.ExpiresAtUtc!.Value);
            var hasLogin = await context.RequestServices.GetRequiredService<InitialSetupAccessService>().HasUsableLoginAsync(context.RequestAborted);
            return Results.Redirect(hasLogin ? "/settings?tab=trusted-networks" : "/setup");
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/auth/setup/retire-installation", async (HttpContext context, InstallationAdministrator installation,
            InstallationSessionConnections connections) =>
        {
            if (!await ValidateInitialSetupAntiforgeryAsync(context)) return Results.BadRequest("Reload settings and try again.");
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            if (!string.Equals(form["confirm"], "true", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest("Confirm retirement first.");
            if (!await installation.RetireAsync(context.User, context.RequestAborted))
                return Results.Forbid();
            await connections.RevokeInvalidAsync(CancellationToken.None);
            return Results.Redirect("/settings?tab=remote-access-users");
        }).RequireAuthorization().RequireRateLimiting("lms-auth-verify");

        app.MapGet("/desktop-assistant/launch", (
            HttpContext context,
            string? ticket,
            IDesktopAssistantLaunchTicketStore launchTicketStore) =>
        {
            if (!IsOriginalLoopbackRequest(context) ||
                !IsOriginalLoopbackRequestHost(context))
            {
                return Results.NotFound();
            }

            if (!launchTicketStore.TryConsume(ticket, out var safeReturnUrl))
            {
                safeReturnUrl = "/desktop-assistant?fromTray=1";
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";

            return Results.Redirect(safeReturnUrl);
        });
        app.MapGet("/api/desktop-assistant/native/workspace", async (
            HttpContext context,
            Guid? sessionId,
            IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore,
            IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService,
            IDesktopSessionBroker desktopSessionBroker) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection))
            {
                return rejection;
            }

            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            var workspace = await desktopAssistantChatService.GetWorkspaceAsync(
                sessionId,
                desktopSessionBroker.GetSnapshot(),
                context.RequestAborted);
            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        app.MapPost("/api/desktop-assistant/native/sessions", async (
            HttpContext context,
            IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore,
            IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService,
            IDesktopSessionBroker desktopSessionBroker) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection))
            {
                return rejection;
            }

            var request = await context.Request.ReadFromJsonAsync<DesktopAssistantNativeCreateSessionRequest>(
                cancellationToken: context.RequestAborted) ?? new DesktopAssistantNativeCreateSessionRequest(null, null);
            var sessionId = await desktopAssistantChatService.CreateSessionAsync(
                request.ProviderKey,
                request.ModelId,
                context.RequestAborted);
            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            var workspace = await desktopAssistantChatService.GetWorkspaceAsync(
                sessionId,
                desktopSessionBroker.GetSnapshot(),
                context.RequestAborted);
            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        app.MapDelete("/api/desktop-assistant/native/sessions/{sessionId:guid}", async (
            HttpContext context,
            Guid sessionId,
            IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore,
            IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService,
            IDesktopSessionBroker desktopSessionBroker) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection))
            {
                return rejection;
            }

            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            var workspace = await desktopAssistantChatService.DeleteSessionAsync(
                sessionId,
                desktopSessionBroker.GetSnapshot(),
                context.RequestAborted);
            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        app.MapPost("/api/desktop-assistant/native/messages", async (
            HttpContext context,
            IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore,
            IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService,
            IDesktopSessionBroker desktopSessionBroker) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection))
            {
                return rejection;
            }

            var request = await context.Request.ReadFromJsonAsync<DesktopAssistantNativeSendMessageRequest>(
                cancellationToken: context.RequestAborted);
            if (request is null || string.IsNullOrWhiteSpace(request.Message))
            {
                return Results.BadRequest();
            }

            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            var workspace = await desktopAssistantChatService.SendMessageAsync(
                request.SessionId,
                request.Message,
                desktopSessionBroker.GetSnapshot(),
                request.ProviderKey,
                request.ModelId,
                context.RequestAborted);
            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        app.MapPost("/api/desktop-assistant/native/tasks/stop", async (
            HttpContext context, IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore, IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection)) return rejection;
            var request = await context.Request.ReadFromJsonAsync<DesktopAssistantNativeDeleteSessionRequest>(cancellationToken: context.RequestAborted);
            if (request is null) return Results.BadRequest();
            var workspace = await desktopAssistantChatService.StopTerminalTaskAsync(request.SessionId, context.RequestAborted);
            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        app.MapPost("/api/desktop-assistant/native/fixes/approve", async (
            HttpContext context,
            IDesktopAssistantLaunchTicketStore launchTicketStore,
            DesktopAssistantNativeThemeStore themeStore,
            IDesktopAssistantChatService desktopAssistantChatService,
            IAiThreadService threadService,
            IDesktopSessionBroker desktopSessionBroker) =>
        {
            if (!TryAuthorizeDesktopAssistantNativeRequest(context, launchTicketStore, out var rejection))
            {
                return rejection;
            }

            var request = await context.Request.ReadFromJsonAsync<DesktopAssistantNativeApproveFixRequest>(
                cancellationToken: context.RequestAborted);
            if (request?.Fix is null)
            {
                return Results.BadRequest();
            }

            var snapshot = desktopSessionBroker.GetSnapshot();
            var providerContext = await threadService.GetEditorAsync(cancellationToken: context.RequestAborted);
            DesktopAssistantChatWorkspaceViewModel workspace;
            if (request.Fix.Kind == DesktopSessionActionKinds.RunTerminalCommand && request.SessionId is { } terminalSession)
            {
                workspace = await desktopAssistantChatService.ExecuteTerminalCommandAsync(terminalSession,
                    request.Fix.Arguments.GetValueOrDefault("command") ?? "", snapshot, context.RequestAborted, request.AllowForSession);
            }
            else if (request.Fix.Kind == DesktopSessionActionKinds.SetKeyboardLayout)
            {
                workspace = await desktopAssistantChatService.ApplyKeyboardLayoutAsync(
                    request.SessionId,
                    request.Fix.Arguments.GetValueOrDefault("layout") ?? string.Empty,
                    snapshot,
                    request.ProviderKey,
                    request.ModelId,
                    context.RequestAborted);
            }
            else if (request.Fix.Kind == DesktopSessionActionKinds.InstallAptPackages)
            {
                var packageNames = (request.Fix.Arguments.GetValueOrDefault("packages") ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                workspace = await desktopAssistantChatService.InstallAptPackagesAsync(
                    request.SessionId,
                    packageNames,
                    snapshot,
                    request.ProviderKey,
                    request.ModelId,
                    context.RequestAborted);
            }
            else if (request.Fix.Kind == DesktopSessionActionKinds.RepairAptSources)
            {
                workspace = await desktopAssistantChatService.RepairAptSourcesAsync(
                    request.SessionId,
                    request.Fix.Arguments,
                    snapshot,
                    request.ProviderKey,
                    request.ModelId,
                    context.RequestAborted);
            }
            else
            {
                return Results.BadRequest();
            }

            return Results.Json(MapDesktopAssistantNativeWorkspace(workspace, providerContext, themeStore.Current));
        }).DisableAntiforgery();
        foreach (var route in new[] { "/hosts/{id:guid}/repair-connection", "/hosts/{id:guid}/re-register" })
            app.MapGet(route, (Guid id, HttpContext ctx, BrowserRegistration service, RemoteLmsSshTunnelService tunnels) =>
                service.NavigateAsync(ctx, id, false, tunnels));
        app.MapGet("/hosts/finish-registration/{id:guid}", (Guid id, HttpContext ctx, BrowserRegistration service, RemoteLmsSshTunnelService tunnels) =>
            service.NavigateAsync(ctx, id, true, tunnels));
        app.MapGet(BrowserRegistration.Api + "/available", (HttpContext ctx) =>
        {
            ctx.Response.Headers["LMS-Repair-Login"] = "1";
            ctx.Response.Headers["LMS-Repair-SSH"] = "1";
            return Results.Text("lms-browser-registration-v1");
        });
        app.MapGet(BrowserRegistration.Api + "/request/{id:guid}", (Guid id, BrowserRegistration service, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return service.Describe(id) is {} entry ? Results.Json(entry) : Results.NotFound();
        }).RequireRateLimiting("lms-auth-verify");
        app.MapPost(BrowserRegistration.Api + "/redeem", async (RegistrationExchange request, BrowserRegistration service, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            try { return await service.RedeemAsync(request) is {} registration ? Results.Json(registration) : Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        }).RequireRateLimiting("lms-auth-verify");
        app.MapPost(BrowserRegistration.Api + "/cancel", async (RegistrationExchange request, BrowserRegistration service) =>
        {
            await service.RedeemAsync(request, cancel: true);
            return Results.NoContent();
        }).RequireRateLimiting("lms-auth-verify");
        app.MapPost(LmsManagementLinks.CheckPath, async (HttpContext context, LmsManagementLinks links, ManagementCheckLimits limits) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var address = context.Connection.RemoteIpAddress?.MapToIPv6() ?? IPAddress.IPv6None;
            if (!limits.TryEnter(address))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var failed = false;
            try
            {
                if (!context.Request.IsHttps || context.Request.ContentLength is null or <= 0 or > 4096 ||
                    !context.Request.HasJsonContentType())
                {
                    failed = true;
                    return Results.BadRequest();
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var check = await context.Request.ReadFromJsonAsync<ManagementCheck>(timeout.Token);
                if (check == null) { failed = true; return Results.BadRequest(); }
                var host = check.BindLanPort && LanBrowserConnect.DirectListener(context)
                    ? context.Request.Host.ToString() : context.Request.Host.Host.ToLowerInvariant();
                var offer = await links.AnswerAsync(check, host, timeout.Token);
                if (offer == null) { failed = true; return Results.Unauthorized(); }
                return Results.Json(offer with { SupportsAccountPairing = true, InstalledVersion = ResolveProductVersion(), ReleaseChannel = context.RequestServices.GetRequiredService<ApplicationUpdateService>().GetStatus().Channel });
            }
            catch (System.Text.Json.JsonException) { failed = true; return Results.BadRequest(); }
            catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
            finally { limits.Exit(address, failed); }
        }).DisableAntiforgery();
        app.MapPost(DirectLmsConnect.DiscoveryPath, async (HttpContext context, DirectLmsConnect connect,
            IEdgeGatewayService gateway, EdgeGatewayOptions options, DirectLmsChallenges challenges, string nonce) =>
        {
            if (nonce.Length != 64 || !nonce.All(char.IsAsciiHexDigit)) return Results.BadRequest();
            if (!IsOriginalLoopbackRequest(context) || !IsOriginalLoopbackRequestHost(context) ||
                context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.ContainsKey("X-Forwarded-Host"))
                return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            var offer = await connect.DiscoverAsync(gateway, options, challenges, nonce, context.RequestAborted,
                context.Request.Query.TryGetValue("lan", out var lan) ? lan.ToString() : null);
            return offer == null ? Results.NoContent() : Results.Json(offer);
        }).DisableAntiforgery();
        app.MapPost(DirectLmsConnect.PreflightPath, async (HttpContext context, DirectLmsConnect connect,
            IConfiguration config, IEdgeGatewayService gateway, EdgeGatewayOptions options, DirectLmsChallenges challenges) =>
        {
            if (!IsOriginalLoopbackRequest(context) || !IsOriginalLoopbackRequestHost(context) ||
                context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.ContainsKey("X-Forwarded-Host"))
                return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.ContentLength is > 16384) return Results.BadRequest();
            var check = await context.Request.ReadFromJsonAsync<DirectPreflight>(cancellationToken: context.RequestAborted);
            if (check is not { Post: { Payload: not null, PublicKey: not null, Signature: not null }, Host: not null, Origin: not null })
                return Results.BadRequest();
            var verified = DirectLmsConnect.Verify(check.Post, check.Host, check.Origin, config, context.RequestServices.GetRequiredService<LmsAccountPairings>());
            if (verified == null || challenges.Find(verified.Value.Assertion.Challenge, check.Host) == null ||
                await connect.FindHandoffAccountAsync(verified.Value.User, check.Host, gateway, options, context.RequestAborted) == null)
                return Results.Conflict();
            return Results.Json(new { acceptedChallenge = verified.Value.Assertion.Challenge });
        }).DisableAntiforgery();
        app.MapGet(DirectLmsConnect.ProofPath + "{id}", (HttpContext context, string id, DirectLmsChallenges challenges) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var offer = challenges.Find(id, LanBrowserConnect.DirectListener(context)
                ? context.Request.Host.ToString() : context.Request.Host.Host);
            return offer == null ? Results.NotFound() : Results.Text(offer.Proof);
        });
        app.MapPost(DirectLmsConnect.PublicPath + "/signin", async (HttpContext context, DirectLmsChallenges challenges,
            IConfiguration config, DirectLmsConnect connect, IEdgeGatewayService gateway, EdgeGatewayOptions options, ILogger<DirectLmsConnect> logger) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!context.Request.IsHttps || !context.Request.HasFormContentType ||
                context.Request.ContentLength is null or > 8192) return Results.BadRequest();
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            if (form.ContainsKey("sshLaunch"))
                return await RedeemSshLaunchAsync(context, form["sshLaunch"].ToString(), logger);
            var host = context.Request.Host.Host;
            if (LanBrowserConnect.IsAuthority(context.Request.Host.Value))
            {
                if (!await LanBrowserConnect.AllowedAsync(context)) return Results.StatusCode(403);
                host = context.Request.Host.ToString();
            }
            var post = new DirectPost(form["payload"].ToString(), form["publicKey"].ToString(), form["signature"].ToString());
            var origin = context.Request.Headers.Origin.ToString();
            var registrations = context.RequestServices.GetRequiredService<LmsManagementStore>();
            var result = DirectLmsConnect.Verify(post, host, origin, config, context.RequestServices.GetRequiredService<LmsAccountPairings>(), registrations);
            if (result == null)
            {
                var request = DirectLmsConnect.CheckPairingRequest(post, host, origin, config, registrations);
                if (request is { } signed && challenges.Consume(signed.Assertion.Challenge, host))
                    return RegisteredAccountPairing.Begin(context, signed.Fingerprint, signed.Assertion);
                return Results.LocalRedirect("/");
            }
            if (!challenges.Consume(result.Value.Assertion.Challenge, host)) return Results.LocalRedirect("/");
            var account = await connect.FindHandoffAccountAsync(result.Value.User, host, gateway, options, context.RequestAborted);
            if (account == null) return Results.LocalRedirect(result.Value.Assertion.Path);
            // A target's passkey-only policy still requires its own passkey.
            await SignInLmsUserAsync(context, account, "trusted-lms");
            logger.LogInformation("Trusted LMS sign-in from {Origin} for local account {UserId}", result.Value.Assertion.Origin, account.Id);
            return Results.LocalRedirect(result.Value.Assertion.Path);
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/internal/lms-tunnel/grants", async (
            HttpContext context,
            RemoteLmsTunnelAccessService tunnelAccessService) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress) ||
                !IsLoopbackRequestHost(context.Request.Host))
            {
                return Results.NotFound();
            }

            var request = await context.Request.ReadFromJsonAsync<RemoteLmsTunnelGrantRequest>(
                cancellationToken: context.RequestAborted) ?? new RemoteLmsTunnelGrantRequest("/");
            var grant = tunnelAccessService.IssueGrant(request.ReturnUrl);
            return Results.Json(new RemoteLmsTunnelGrantResponse(grant.Token, grant.ExpiresAtUtc));
        }).DisableAntiforgery();
        app.MapPost("/internal/lms-tunnel/portal-ingress", async (HttpContext context, RemoteLmsTunnelAccessService tunnelAccessService, RemoteLmsRelayCaddyService relays) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress) || !IsLoopbackRequestHost(context.Request.Host)) return Results.NotFound();
            var body = await context.Request.ReadFromJsonAsync<RemoteLmsUpdateRequest>(cancellationToken: context.RequestAborted);
            if (body is null || !tunnelAccessService.AuthorizeUpdate(context.Connection.RemoteIpAddress, context.Request.Host.Host, body.Token)) return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            try { await relays.EnsurePortalBrowserNamespaceAsync(context.RequestAborted); return Results.Ok(new { ready = true }); }
            catch (InvalidOperationException e) { return Results.Problem(e.Message, statusCode: 409); }
        }).DisableAntiforgery();
        app.MapPost("/internal/lms-tunnel/portal-session", OpenPortalBrowserSessionAsync).DisableAntiforgery();
        app.MapGet(PortalBrowserReview.Page, PortalBrowserReview.Show).RequireAuthorization();
        app.MapPost(PortalBrowserReview.Page, PortalBrowserReview.DecideAsync).RequireAuthorization();
        app.MapPost("/internal/lms-tunnel/portal-registration",async(HttpContext context, RemoteLmsTunnelAccessService access,
            PortalAddonBootstrapService registration, ApplicationUpdateService updates)=>
        {
            if(!IsLoopbackRequest(context.Connection.RemoteIpAddress) || !IsLoopbackRequestHost(context.Request.Host)) return Results.NotFound();
            context.Response.Headers.CacheControl="no-store";
            var request=await context.Request.ReadFromJsonAsync<RemotePortalRegistrationRequest>(cancellationToken:context.RequestAborted);
            if(request is null || !access.AuthorizeUpdate(context.Connection.RemoteIpAddress,context.Request.Host.Host,request.Token)) return Results.Unauthorized();
            var current=await registration.DescribeRegistrationAsync(context.RequestAborted);
            if(string.IsNullOrWhiteSpace(request.Code) || current.Registered) return Results.Json(current);
            if(!request.Code.StartsWith("PORTAL-",StringComparison.Ordinal) || request.Code.Length!=71) return Results.BadRequest();
            try
            {
                await registration.ActivateAsync(request.Code,updates.ConnectorChannel,token:context.RequestAborted,beforeRestart:async()=>
                {
                    var saved=await registration.StatusAsync(CancellationToken.None);
                    await context.Response.WriteAsJsonAsync(new RemotePortalRegistrationStatus(current.LocalInstanceId,saved!.PortalOrganizationId,saved.PortalInstanceId,true,"Registered. LMS is restarting to connect to Portal."));
                    await context.Response.CompleteAsync();
                });
                return Results.Empty;
            }
            catch(Exception error) when(!context.Response.HasStarted && error is InvalidOperationException or ArgumentException or HttpRequestException or IOException or System.Security.Cryptography.CryptographicException)
            { return Results.Problem("Registration could not finish. Check the remote instance’s About > Licensing page and Portal connectivity.",statusCode:409); }
        }).DisableAntiforgery();
        PortalAddonUpdateEndpoint.MapPortalAddonUpdate(app);
        PortalHostMaintenanceEndpoint.MapPortalHostMaintenance(app);
        RegisteredAccountPairing.Map(app);
        app.MapSshKeyOnboarding();
        app.MapDesktopHostAccess();
        app.MapDesktopShare();
        app.MapDesktopView();
        app.MapPost("/hosts/{hostId:guid}/connect/open", HostBrowserConnect.OpenAsync);
        app.MapPost("/hosts/{hostId:guid}/connect/pair", HostBrowserConnect.PairAsync);
        app.MapPost("/internal/lms-tunnel/update/check", async (
            HttpContext context, RemoteLmsTunnelAccessService access, ApplicationUpdateService updates) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress) || !IsLoopbackRequestHost(context.Request.Host))
                return Results.NotFound();
            var request = await context.Request.ReadFromJsonAsync<RemoteLmsUpdateRequest>(cancellationToken: context.RequestAborted);
            if (request is null || !access.AuthorizeUpdate(context.Connection.RemoteIpAddress, context.Request.Host.Host, request.Token))
                return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            var status = await updates.CheckForUpdatesAsync(context.RequestAborted);
            return Results.Json(new { status.CurrentVersion, status.LatestVersion, status.Channel,
                status.IsUpdateAvailable, checkSucceeded = status.State != ApplicationUpdateState.Failed });
        }).DisableAntiforgery();
        app.MapPost("/internal/lms-tunnel/update", async (
            HttpContext context, RemoteLmsTunnelAccessService tunnelAccessService,
            ApplicationUpdateService updates) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress) || !IsLoopbackRequestHost(context.Request.Host))
                return Results.NotFound();
            var request = await context.Request.ReadFromJsonAsync<RemoteLmsUpdateRequest>(cancellationToken: context.RequestAborted);
            if (request is null || !tunnelAccessService.AuthorizeUpdate(context.Connection.RemoteIpAddress, context.Request.Host.Host, request.Token))
                return Results.Unauthorized();
            if (!updates.AllowsManagedInstallation) return Results.StatusCode(StatusCodes.Status403Forbidden);
            // No caller-supplied command, account or channel: the remote LMS owns
            // its updater and preserves its own selected release channel.
            return Results.Json(await updates.InstallLatestAsync(context.RequestAborted));
        }).DisableAntiforgery();
        app.MapGet("/internal/lms-tunnel/consume", (
            HttpContext context,
            string? token,
            RemoteLmsTunnelAccessService tunnelAccessService) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress))
            {
                return Results.Redirect("/access-denied");
            }

            var session = tunnelAccessService.ConsumeGrant(token);
            if (session is null)
            {
                return Results.Redirect("/access-denied");
            }

            context.Response.Cookies.Append(
                RemoteLmsTunnelAccessService.CookieName,
                session.SessionToken,
                new CookieOptions
                {
                    HttpOnly = true,
                    IsEssential = true,
                    Path = "/",
                    SameSite = SameSiteMode.Lax,
                    Secure = context.Request.IsHttps,
                    Expires = session.ExpiresAtUtc
                });

            return Results.Redirect(session.ReturnUrl);
        }).DisableAntiforgery();
        app.MapGet("/edge-auth/check", async Task (
            HttpContext context,
            IEdgeGatewayService edgeGatewayService,
            ITrustedNetworkAccessService trustedNetworkAccessService,
            OnDemandAppService onDemandApps) =>
        {
            // Caddy supplies the original source for its local forward-auth request.
            var forwardedSource = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim();
            var sourceAddress = IPAddress.TryParse(forwardedSource, out var forwardedAddress)
                ? forwardedAddress : context.Connection.RemoteIpAddress;
            var interfaceAccess = await trustedNetworkAccessService.EvaluateAsync(sourceAddress,
                context.Request.Headers["X-Forwarded-Host"].ToString(), context.RequestAborted);
            var workspaceIdentity = await WorkspaceEndpoints.AppIdentityAsync(context);
            var result = await edgeGatewayService.EvaluateAuthAsync(
                new EdgeGatewayAuthCheckContext(
                    context.Request.Headers["X-Forwarded-Host"].ToString(),
                    context.Request.Headers["X-Forwarded-Proto"].ToString(),
                    context.Request.Headers["X-Forwarded-Uri"].ToString(),
                    context.Request.Headers["X-Forwarded-For"].ToString(),
                    context.Request.Headers.Host.ToString(),
                    context.Connection.RemoteIpAddress,
                    context.User,
                    context.Request.Headers["CF-IPCountry"].ToString(),
                    context.Request.Headers.UserAgent.ToString(),
                    await HasTemporaryRecoveryAccessAsync(context),
                    await context.RequestServices.GetRequiredService<LocalAccessRecoveryService>()
                        .HasActiveTemporarySetupAsync(context.RequestAborted),
                    interfaceAccess.IsTrusted,
                    context.RequestServices.GetRequiredService<DirectLmsChallenges>().IsProofRequest(
                        context.Request.Headers["X-Forwarded-Uri"].ToString(), context.Request.Host.Host),
                    workspaceIdentity.Resource, workspaceIdentity.Email,
                    IsOriginalLoopbackRequest(context) && context.User.Identity?.IsAuthenticated != true
                        ? context.RequestServices.GetRequiredService<PairedMachineAccess>().Read(context)?.RouteId : null,
                    GuestRoute: context.Request.Headers["X-LMS-Guest-Route"].FirstOrDefault()),
                context.RequestAborted);

            context.Response.StatusCode = result.StatusCode;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";

            if (!string.IsNullOrWhiteSpace(result.RedirectLocation))
            {
                context.Response.Headers.Location = result.RedirectLocation;
            }

            if (result.StatusCode == StatusCodes.Status200OK)
            {
                if (workspaceIdentity.ForwardedUser is { } verified && result.WorkspaceResourceId == workspaceIdentity.Resource)
                {
                    context.Response.Headers["X-LMS-User"] = verified;
                    if (!verified.StartsWith("portal:", StringComparison.Ordinal))
                        context.Response.Headers["X-LMS-Email"] = verified;
                }
                if (!string.IsNullOrWhiteSpace(result.UserName))
                {
                    context.Response.Headers["X-LMS-User"] = result.UserName;
                }

                if (!string.IsNullOrWhiteSpace(result.UserEmail))
                {
                    context.Response.Headers["X-LMS-Email"] = result.UserEmail;
                }

                if (!string.IsNullOrWhiteSpace(result.Groups))
                {
                    context.Response.Headers["X-LMS-Groups"] = result.Groups;
                }

                if (!string.IsNullOrWhiteSpace(result.UserEmail))
                {
                    _ = await onDemandApps.TouchByHostnameAsync(
                        context.Request.Headers["X-Forwarded-Host"].ToString(),
                        result.UserEmail,
                        context.RequestAborted);
                }
            }
        }).DisableAntiforgery();
        app.MapGet("/edge-auth/approve-ip", async (
            string? token,
            IEdgeGatewayService edgeGatewayService,
            CancellationToken cancellationToken) =>
        {
            var result = await edgeGatewayService.ApproveTemporaryIpAsync(token ?? string.Empty, cancellationToken);
            return Results.Content(BuildTemporaryIpApprovalHtml(result), "text/html", Encoding.UTF8);
        });
        app.MapGet("/edge-auth/block-ip", async (
            string? token, HttpContext context, IAntiforgery antiforgery,
            IEdgeGatewayService edgeGatewayService, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            var result = await edgeGatewayService.BlockTemporaryIpAsync(token ?? string.Empty, false, cancellationToken);
            var protection = result.Success ? antiforgery.GetAndStoreTokens(context) : null;
            return Results.Content(BuildTemporaryIpApprovalHtml(result, result.Success ? token : null,
                protection?.FormFieldName, protection?.RequestToken), "text/html", Encoding.UTF8);
        });
        app.MapPost("/edge-auth/block-ip", async (
            HttpContext context, IAntiforgery antiforgery, IEdgeGatewayService edgeGatewayService,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!context.Request.HasFormContentType) return Results.BadRequest("Open the block link from your email to confirm.");
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest("Confirmation expired. Reopen the block link from your email."); }
            var form = await context.Request.ReadFormAsync(cancellationToken);
            var result = await edgeGatewayService.BlockTemporaryIpAsync(form["token"].ToString(), true, cancellationToken);
            return Results.Content(BuildTemporaryIpApprovalHtml(result), "text/html", Encoding.UTF8);
        });
        app.MapGet("/edge-auth/return", async (
            string? target,
            IEdgeGatewayService edgeGatewayService,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(target) ||
                !await edgeGatewayService.IsSafeReturnTargetAsync(target, cancellationToken))
            {
                return Results.Redirect("/");
            }

            return Results.Redirect(target);
        });
        app.MapPost("/auth/initial-setup/start", async (
            HttpContext context,
            ISecuritySettingsService securitySettingsService,
            TemporarySetupAuthorizationService setupAuthorization) =>
        {
            if (!await context.RequestServices.GetRequiredService<InitialSetupAccessService>().CanConfigureAsync(context))
            {
                return Results.Redirect("/setup?error=Enter%20the%20Temporary%20Setup%20Code%20first.");
            }

            if (!await ValidateInitialSetupAntiforgeryAsync(context)) return Results.BadRequest("Reload setup and try again.");

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var email = form["email"].ToString();
            var linuxUsername = form["linuxUsername"].ToString();
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());

            try
            {
                await securitySettingsService.StartInitialSetupAsync(
                    new SecurityUserEditor
                    {
                        Email = email,
                        LinuxUsername = linuxUsername,
                        SessionLifetimeMinutes = SecuritySessionPolicy.DefaultSessionLifetimeMinutes,
                        SshAuthenticationMode = RemoteAccessSshAuthenticationMode.Password
                    },
                    BuildAbsoluteLoginUrl(context, email),
                    context.RequestAborted);

                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl));
            }
            catch (Exception exception)
            {
                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl, exception.Message, email, linuxUsername));
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost("/auth/initial-setup/reset", async (
            HttpContext context,
            ISecuritySettingsService securitySettingsService,
            TemporarySetupAuthorizationService setupAuthorization) =>
        {
            if (!await context.RequestServices.GetRequiredService<InitialSetupAccessService>().CanConfigureAsync(context))
            {
                return Results.Redirect("/setup?error=Enter%20the%20Temporary%20Setup%20Code%20first.");
            }

            if (!await ValidateInitialSetupAntiforgeryAsync(context)) return Results.BadRequest("Reload setup and try again.");

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());

            try
            {
                await securitySettingsService.ResetInitialSetupOtpAsync(
                    BuildAbsoluteLoginUrl(context, null),
                    context.RequestAborted);

                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl));
            }
            catch (Exception exception)
            {
                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl, exception.Message));
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost("/auth/initial-setup/verify", async (
            HttpContext context,
            ISecuritySettingsService securitySettingsService,
            PasskeyAuthenticationService passkeyAuthenticationService,
            TemporarySetupAuthorizationService setupAuthorization) =>
        {
            if (!await context.RequestServices.GetRequiredService<InitialSetupAccessService>().CanConfigureAsync(context))
            {
                return Results.Redirect("/setup?error=Enter%20the%20Temporary%20Setup%20Code%20first.");
            }

            if (!await ValidateInitialSetupAntiforgeryAsync(context)) return Results.BadRequest("Reload setup and try again.");

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());
            if (!Guid.TryParse(form["userId"].ToString(), out var userId))
            {
                return Results.Redirect(BuildInitialSetupRedirectTarget(returnUrl, "The pending setup user was not valid."));
            }

            var otpCode = form["otpCode"].ToString();
            var result = await securitySettingsService.ConfirmInitialSetupOtpAsync(
                userId,
                otpCode,
                context.RequestAborted);
            if (!result.Succeeded || !result.UserId.HasValue || string.IsNullOrWhiteSpace(result.Email))
            {
                context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                return Results.Redirect(BuildInitialSetupRedirectTarget(
                    returnUrl,
                    result.FailureMessage ?? "The MFA code was not valid.",
                    form["email"].ToString()));
            }

            Claim[] claims =
            [
                new Claim(ClaimTypes.NameIdentifier, result.UserId.Value.ToString()),
                new Claim(ClaimTypes.Name, result.Email),
                new Claim(ClaimTypes.Email, result.Email),
                new Claim("lms:mfa", "true"),
                new Claim("amr", "otp")
            ];

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
            var sessionLifetime = TimeSpan.FromMinutes(
                SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(result.SessionLifetimeMinutes));
            var issuedAtUtc = DateTimeOffset.UtcNow;
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(
                "auth_time",
                issuedAtUtc.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = true,
                    IssuedUtc = issuedAtUtc,
                    ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
                });

            setupAuthorization.Clear(context.Response);

            if (IsPasskeyCapableRequest(context) &&
                await passkeyAuthenticationService.ShouldOfferPasskeySetupAsync(
                    result.UserId.Value,
                    context.RequestAborted))
            {
                return Results.Redirect(BuildPasskeySetupRedirectTarget(returnUrl));
            }

            return Results.Redirect(returnUrl);
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/auth/login", async (
            HttpContext context,
            ISecurityAuthenticationService authenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var email = form["email"].ToString();
            if (string.IsNullOrWhiteSpace(email))
            {
                email = form["identifier"].ToString();
            }

            var otpCode = ReadOtpCode(form);
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());

            var result = await authenticationService.ValidateDomainOtpAsync(email, otpCode, context.Request.Host.Host, context.RequestAborted);
            if (!result.Succeeded || !result.UserId.HasValue || string.IsNullOrWhiteSpace(result.Email))
            {
                context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                context.Response.Redirect(BuildLoginRedirectTarget(returnUrl, result.FailureMessage, email));
                return;
            }

            Claim[] claims =
            [
                new Claim(ClaimTypes.NameIdentifier, result.UserId.Value.ToString()),
                new Claim(ClaimTypes.Name, result.Email),
                new Claim(ClaimTypes.Email, result.Email),
                new Claim("lms:mfa", "true"),
                new Claim("amr", "otp")
            ];

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
            var sessionLifetime = TimeSpan.FromMinutes(
                SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(result.SessionLifetimeMinutes));
            var issuedAtUtc = DateTimeOffset.UtcNow;
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(
                "auth_time",
                issuedAtUtc.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = true,
                    IssuedUtc = issuedAtUtc,
                    ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
                });

            if (IsPasskeyCapableRequest(context))
            {
                context.Response.Redirect(BuildPasskeySetupRedirectTarget(returnUrl, edgeGateway: true, offer: true));
                return;
            }

            context.Response.Redirect(returnUrl);
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost(EdgeGatewayAuthenticationPaths.LoginPost, async (
            HttpContext context,
            ISecurityAuthenticationService authenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var email = form["email"].ToString();
            if (string.IsNullOrWhiteSpace(email))
            {
                email = form["identifier"].ToString();
            }

            var otpCode = ReadOtpCode(form);
            var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());

            var result = await authenticationService.ValidateDomainOtpAsync(email, otpCode, context.Request.Host.Host, context.RequestAborted);
            if (!result.Succeeded || !result.UserId.HasValue || string.IsNullOrWhiteSpace(result.Email))
            {
                context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                context.Response.Redirect(BuildLoginRedirectTarget(
                    returnUrl,
                    result.FailureMessage,
                    email,
                    loginPath: EdgeGatewayAuthenticationPaths.Login));
                return;
            }

            Claim[] claims =
            [
                new Claim(ClaimTypes.NameIdentifier, result.UserId.Value.ToString()),
                new Claim(ClaimTypes.Name, result.Email),
                new Claim(ClaimTypes.Email, result.Email),
                new Claim("lms:mfa", "true"),
                new Claim("amr", "otp")
            ];

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
            var sessionLifetime = TimeSpan.FromMinutes(
                SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(result.SessionLifetimeMinutes));
            var issuedAtUtc = DateTimeOffset.UtcNow;
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(
                "auth_time",
                issuedAtUtc.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await context.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = true,
                    IssuedUtc = issuedAtUtc,
                    ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
                });

            if (RepairLogin.Read(returnUrl) is {} repair)
            {
                try
                {
                    context.Response.Redirect(await context.RequestServices.GetRequiredService<BrowserRegistration>()
                        .ApproveLoginAsync(repair, context.Request, principal));
                }
                catch (InvalidOperationException ex)
                {
                    context.Response.Redirect(BuildLoginRedirectTarget(returnUrl, ex.Message, email,
                        loginPath: EdgeGatewayAuthenticationPaths.Login, authenticationMethod: "authenticator"));
                }
                return;
            }

            if (IsPasskeyCapableRequest(context))
            {
                context.Response.Redirect(BuildPasskeySetupRedirectTarget(returnUrl, edgeGateway: true, offer: true));
                return;
            }

            context.Response.Redirect(returnUrl);
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/auth/recovery", async (
            HttpContext context,
            LocalAccessRecoveryService recoveryService,
            ILogger<Program> logger) =>
        {
            var returnUrl = "/";
            var challengeId = string.Empty;
            var email = string.Empty;

            try
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());
                if (await context.RequestServices.GetRequiredService<InstallationAdministrator>().StatusAsync(context.RequestAborted) != null)
                {
                    context.Response.Redirect("/setup");
                    return;
                }
                challengeId = form["recovery"].ToString();
                email = form["email"].ToString();
                var recoveryCode = form["recoveryCode"].ToString();

                var result = await recoveryService.RecoverAsync(
                    email,
                    challengeId,
                    recoveryCode,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    context.Response.Redirect(BuildLoginRedirectTarget(
                        returnUrl,
                        result.ErrorMessage,
                        email,
                        challengeId,
                        authenticationMethod: "recovery"));
                    return;
                }

                await SignInLmsUserAsync(context, result.User, "local-recovery");
                context.Response.Redirect(returnUrl);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Local access recovery failed.");
                context.Response.Redirect(BuildLoginRedirectTarget(
                    returnUrl,
                    "Local access recovery failed. Re-run the installer over SSH with sudo to generate a new code.",
                    email,
                    challengeId,
                    authenticationMethod: "recovery"));
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/api/email-mfa/login/send", async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var request = await context.Request.ReadFromJsonAsync<EmailMfaStartRequest>(
                    cancellationToken: context.RequestAborted) ?? new EmailMfaStartRequest(null, null);
                var result = await emailMfaAuthenticationService.SendLoginChallengeAsync(
                    request.Email ?? string.Empty,
                    BuildAbsoluteRequestOrigin(context),
                    NormalizeReturnUrl(request.ReturnUrl),
                    context.RequestAborted);

                return Results.Json(new { result.Succeeded, result.Message });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Email MFA sign-in request failed.");
                return Results.Json(new
                {
                    succeeded = true,
                    message = "If that LMS account can receive email sign-in, check your inbox for the code or secure login link."
                });
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost("/api/email-mfa/login/complete", async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var request = await context.Request.ReadFromJsonAsync<EmailMfaCompleteRequest>(
                    cancellationToken: context.RequestAborted) ?? new EmailMfaCompleteRequest(null, null, null);
                var returnUrl = NormalizeReturnUrl(request.ReturnUrl);
                var result = await emailMfaAuthenticationService.ValidateCodeAsync(
                    request.Email ?? string.Empty,
                    request.Code ?? string.Empty,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Json(new { succeeded = false, message = result.ErrorMessage });
                }

                await SignInLmsUserAsync(context, result.User, "email");
                var redirectUrl = await ResolvePostMfaRedirectUrlAsync(
                    context,
                    passkeyAuthenticationService,
                    result.User,
                    returnUrl);
                return Results.Json(new { succeeded = true, redirectUrl });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Email MFA code completion failed.");
                return Results.Json(
                    new { succeeded = false, message = "Email sign-in failed." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapGet("/auth/email-mfa/login", async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                var token = context.Request.Query["token"].ToString();
                var result = await emailMfaAuthenticationService.ValidateTokenAsync(
                    token,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Redirect(BuildLoginRedirectTarget(
                        returnUrl,
                        result.ErrorMessage,
                        null,
                        authenticationMethod: "email"));
                }

                await SignInLmsUserAsync(context, result.User, "email-link");
                return Results.Redirect(await ResolvePostMfaRedirectUrlAsync(
                    context,
                    passkeyAuthenticationService,
                    result.User,
                    returnUrl));
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Email MFA link completion failed.");
                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                return Results.Redirect(BuildLoginRedirectTarget(
                    returnUrl,
                    "Email sign-in failed.",
                    null,
                    authenticationMethod: "email"));
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost(EdgeGatewayAuthenticationPaths.EmailSend, async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var request = await context.Request.ReadFromJsonAsync<EmailMfaStartRequest>(
                    cancellationToken: context.RequestAborted) ?? new EmailMfaStartRequest(null, null);
                var result = await emailMfaAuthenticationService.SendLoginChallengeAsync(
                    request.Email ?? string.Empty,
                    BuildAbsoluteRequestOrigin(context),
                    NormalizeReturnUrl(request.ReturnUrl),
                    EdgeGatewayAuthenticationPaths.EmailLink,
                    context.RequestAborted);

                return Results.Json(new { result.Succeeded, result.Message });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Edge Gateway email MFA sign-in request failed.");
                return Results.Json(new
                {
                    succeeded = true,
                    message = "If that LMS account can receive email sign-in, check your inbox for the code or secure login link."
                });
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost(EdgeGatewayAuthenticationPaths.EmailComplete, async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var request = await context.Request.ReadFromJsonAsync<EmailMfaCompleteRequest>(
                    cancellationToken: context.RequestAborted) ?? new EmailMfaCompleteRequest(null, null, null);
                var returnUrl = NormalizeReturnUrl(request.ReturnUrl);
                var result = await emailMfaAuthenticationService.ValidateCodeAsync(
                    request.Email ?? string.Empty,
                    request.Code ?? string.Empty,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Json(new { succeeded = false, message = result.ErrorMessage });
                }

                var principal = await SignInLmsUserAsync(context, result.User, "email");
                if (RepairLogin.Read(returnUrl) is {} repair)
                {
                    var finish = await context.RequestServices.GetRequiredService<BrowserRegistration>()
                        .ApproveLoginAsync(repair, context.Request, principal);
                    return Results.Json(new { succeeded = true, redirectUrl = finish });
                }
                var redirectUrl = await ResolvePostMfaRedirectUrlAsync(
                    context,
                    passkeyAuthenticationService,
                    result.User,
                    returnUrl);
                return Results.Json(new { succeeded = true, redirectUrl });
            }
            catch (InvalidOperationException ex) when (context.Request.Query.ContainsKey("approveRepair"))
            {
                return Results.Json(new { succeeded = false, message = ex.Message });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Edge Gateway email MFA code completion failed.");
                return Results.Json(
                    new { succeeded = false, message = "Email sign-in failed." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapGet(EdgeGatewayAuthenticationPaths.EmailLink, async (
            HttpContext context,
            EmailMfaAuthenticationService emailMfaAuthenticationService,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                var token = context.Request.Query["token"].ToString();
                var result = await emailMfaAuthenticationService.ValidateTokenAsync(
                    token,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Redirect(BuildLoginRedirectTarget(
                        returnUrl,
                        result.ErrorMessage,
                        null,
                        loginPath: EdgeGatewayAuthenticationPaths.Login,
                        authenticationMethod: "email"));
                }

                await SignInLmsUserAsync(context, result.User, "email-link");
                return Results.Redirect(await ResolvePostMfaRedirectUrlAsync(
                    context,
                    passkeyAuthenticationService,
                    result.User,
                    returnUrl));
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Edge Gateway email MFA link completion failed.");
                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                return Results.Redirect(BuildLoginRedirectTarget(
                    returnUrl,
                    "Email sign-in failed.",
                    null,
                    loginPath: EdgeGatewayAuthenticationPaths.Login,
                    authenticationMethod: "email"));
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapMethods("/auth/session/activity", ["GET", "POST"], BrowserSessionActivityAsync).RequireAuthorization();
        app.MapPost("/auth/logout", async (HttpContext context) =>
        {
            context.RequestServices.GetRequiredService<PairedMachineAccess>().End(context);
            if (context.User.FindFirstValue(InstallationAdministrator.SessionClaim) is { } session)
                await context.RequestServices.GetRequiredService<InstallationAdministrator>().EndSessionAsync(session, context.RequestAborted);
            RemoteDesktopEndpointExtensions.RevokeRemoteDesktops(context);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            context.Response.Redirect("/login");
        }).DisableAntiforgery();
        foreach (var passkeyEndpointPath in new[] { "/auth/passkeys/verify", EdgeGatewayAuthenticationPaths.PasskeyVerify })
        {
            app.MapPost(passkeyEndpointPath, async (
                HttpContext context,
                ISecurityAuthenticationService authenticationService,
                ISecurityUserStore securityUserStore) =>
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                var returnUrl = NormalizeReturnUrl(form["returnUrl"].ToString());
                var isEdgeSetup = context.Request.Path.StartsWithSegments(EdgeGatewayAuthenticationPaths.ApiPrefix);
                var setupUrl = BuildPasskeySetupRedirectTarget(returnUrl, edgeGateway: isEdgeSetup);
                var currentUserIdValue = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                var currentEmail = context.User.FindFirstValue(ClaimTypes.Email) ??
                                   context.User.Identity?.Name ??
                                   string.Empty;
                if (context.User.Identity?.IsAuthenticated != true ||
                    !Guid.TryParse(currentUserIdValue, out var currentUserId) ||
                    string.IsNullOrWhiteSpace(currentEmail))
                {
                    return Results.Redirect(BuildLoginRedirectTarget(
                        setupUrl,
                        "Sign in before setting up a passkey.",
                        currentEmail, loginPath: isEdgeSetup ? EdgeGatewayAuthenticationPaths.Login : "/login"));
                }

                var result = await authenticationService.ValidateDomainOtpAsync(
                    currentEmail,
                    ReadOtpCode(form),
                    context.Request.Host.Host,
                    context.RequestAborted);
                if (!result.Succeeded ||
                    result.UserId != currentUserId)
                {
                    return Results.Redirect(BuildPasskeySetupRedirectTarget(
                        returnUrl,
                        result.FailureMessage ?? "The authenticator code was not valid.", edgeGateway: isEdgeSetup));
                }

                var user = await securityUserStore.GetAsync(currentUserId, context.RequestAborted);
                if (user is null || !user.IsEnabled)
                {
                    return Results.Redirect(BuildPasskeySetupRedirectTarget(
                        returnUrl,
                        "The signed-in LMS account is no longer available.", edgeGateway: isEdgeSetup));
                }

                await SignInLmsUserAsync(context, user, "otp");
                return Results.Redirect(setupUrl);
            }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        }
        app.MapGet("/api/passkeys", async (
            HttpContext context,
            PasskeyAuthenticationService passkeyAuthenticationService) =>
        {
            var passkeys = await passkeyAuthenticationService.ListForPrincipalAsync(
                context.User,
                context.RequestAborted);

            return Results.Json(passkeys.Select(passkey => new
            {
                passkey.Id,
                passkey.FriendlyName,
                passkey.CreatedAtUtc,
                passkey.LastUsedAtUtc
            }));
        });
        app.MapDelete("/api/passkeys/{passkeyId:guid}", async (
            HttpContext context,
            Guid passkeyId,
            PasskeyAuthenticationService passkeyAuthenticationService) =>
        {
            var result = await passkeyAuthenticationService.DeleteAsync(
                context.User,
                passkeyId,
                context.RequestAborted);
            return Results.Json(new { result.Succeeded, result.Message });
        });
        foreach (var passkeyEndpointPath in new[] { "/api/passkeys/enroll/options", EdgeGatewayAuthenticationPaths.PasskeyEnrollOptions })
        {
            app.MapPost(passkeyEndpointPath, async (
                HttpContext context,
                PasskeyAuthenticationService passkeyAuthenticationService,
                ILogger<Program> logger) =>
            {
                try
                {
                    var request = await context.Request.ReadFromJsonAsync<PasskeyEnrollmentOptionsRequest>(
                        cancellationToken: context.RequestAborted) ?? new PasskeyEnrollmentOptionsRequest(null, null);
                    var localAdministrator = IsTrustedLocalAdministrator(context);
                    PasskeyOptionsResult result;
                    if (request.TargetUserId is { } targetUserId)
                    {
                        if (!ManagementAccess.CanEnrolPasskey(context, targetUserId))
                        {
                            result = PasskeyOptionsResult.Fail("You can only add a passkey to your own LMS account.");
                        }
                        else if (localAdministrator)
                        {
                            result = await passkeyAuthenticationService.BuildAdministratorRegistrationOptionsAsync(
                                targetUserId,
                                request.FriendlyName ?? string.Empty,
                                context.Request,
                                context.RequestAborted);
                        }
                        else
                        {
                            result = await passkeyAuthenticationService.BuildAuthenticatedRegistrationOptionsAsync(
                                context.User,
                                request.FriendlyName ?? string.Empty,
                                context.Request,
                                context.RequestAborted);
                        }
                    }
                    else
                    {
                        result = await passkeyAuthenticationService.BuildAuthenticatedRegistrationOptionsAsync(
                            context.User,
                            request.FriendlyName ?? string.Empty,
                            context.Request,
                            context.RequestAborted);
                    }

                    return BuildPasskeyOptionsResponse(result);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Passkey MFA enrollment options request failed.");
                    return Results.Json(
                        new { succeeded = false, message = "Passkey setup could not start." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }).DisableAntiforgery();
        }
        foreach (var passkeyEndpointPath in new[] { "/api/passkeys/register/complete", EdgeGatewayAuthenticationPaths.PasskeyRegisterComplete })
        {
            app.MapPost(passkeyEndpointPath, async (
                HttpContext context,
                PasskeyAuthenticationService passkeyAuthenticationService,
                ILogger<Program> logger) =>
            {
                try
                {
                    var (stateId, credentialJson, error) = await ReadPasskeyCeremonyRequestAsync(context);
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        return Results.BadRequest(new { succeeded = false, message = error });
                    }

                    var result = IsTrustedLocalAdministrator(context)
                        ? await passkeyAuthenticationService.CompleteAdministratorRegistrationAsync(
                            stateId,
                            credentialJson,
                            context.Request,
                            context.RequestAborted)
                        : await passkeyAuthenticationService.CompleteRegistrationAsync(
                            context.User,
                            stateId,
                            credentialJson,
                            context.Request,
                            context.RequestAborted);
                    return Results.Json(new { result.Succeeded, result.Message });
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Passkey registration completion request failed.");
                    return Results.Json(
                        new { succeeded = false, message = "Passkey setup failed." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }).DisableAntiforgery();
        }
        app.MapPost("/api/passkeys/login/options", async (
            HttpContext context,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                _ = await context.Request.ReadFromJsonAsync<PasskeyLoginOptionsRequest>(
                    cancellationToken: context.RequestAborted) ?? new PasskeyLoginOptionsRequest();
                var result = await passkeyAuthenticationService.BuildLoginOptionsAsync(
                    context.Request,
                    context.RequestAborted);

                return BuildPasskeyOptionsResponse(result);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Passkey sign-in options request failed.");
                return Results.Json(
                    new { succeeded = false, message = "Passkey sign-in could not start." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost("/api/passkeys/login/complete", async (
            HttpContext context,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var (stateId, credentialJson, error) = await ReadPasskeyCeremonyRequestAsync(context);
                if (!string.IsNullOrWhiteSpace(error))
                {
                    return Results.BadRequest(new { succeeded = false, message = error });
                }

                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                var result = await passkeyAuthenticationService.CompleteLoginAsync(
                    stateId,
                    credentialJson,
                    context.Request,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Json(new { succeeded = false, message = result.ErrorMessage });
                }

                Claim[] claims =
                [
                    new Claim(ClaimTypes.NameIdentifier, result.User.Id.ToString()),
                    new Claim(ClaimTypes.Name, result.User.Email),
                    new Claim(ClaimTypes.Email, result.User.Email),
                    new Claim("lms:mfa", "true"),
                    new Claim("lms:passkey", "true"),
                    new Claim("amr", "passkey"),
                    new Claim(
                        "auth_time",
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
                ];

                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                var sessionLifetime = TimeSpan.FromMinutes(
                    SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(result.User.SessionLifetimeMinutes));
                var issuedAtUtc = DateTimeOffset.UtcNow;
                await context.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    principal,
                    new AuthenticationProperties
                    {
                        IsPersistent = false,
                        AllowRefresh = true,
                        IssuedUtc = issuedAtUtc,
                        ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
                    });

                return Results.Json(new { succeeded = true, redirectUrl = returnUrl });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Passkey sign-in completion request failed.");
                return Results.Json(
                    new { succeeded = false, message = "Passkey sign-in failed." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost(EdgeGatewayAuthenticationPaths.PasskeyOptions, async (
            HttpContext context,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                _ = await context.Request.ReadFromJsonAsync<PasskeyLoginOptionsRequest>(
                    cancellationToken: context.RequestAborted) ?? new PasskeyLoginOptionsRequest();
                var result = await passkeyAuthenticationService.BuildLoginOptionsAsync(
                    context.Request,
                    context.RequestAborted);

                return BuildPasskeyOptionsResponse(result);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Edge Gateway passkey sign-in options request failed.");
                return Results.Json(
                    new { succeeded = false, message = "Passkey sign-in could not start." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-start");
        app.MapPost(EdgeGatewayAuthenticationPaths.PasskeyComplete, async (
            HttpContext context,
            PasskeyAuthenticationService passkeyAuthenticationService,
            ILogger<Program> logger) =>
        {
            try
            {
                var (stateId, credentialJson, error) = await ReadPasskeyCeremonyRequestAsync(context);
                if (!string.IsNullOrWhiteSpace(error))
                {
                    return Results.BadRequest(new { succeeded = false, message = error });
                }

                var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
                var result = await passkeyAuthenticationService.CompleteLoginAsync(
                    stateId,
                    credentialJson,
                    context.Request,
                    context.RequestAborted);
                if (!result.Succeeded || result.User is null)
                {
                    context.RequestServices.GetService<NotificationEvents>()?.Count(Notice.LoginFailed);
                    return Results.Json(new { succeeded = false, message = result.ErrorMessage });
                }

                Claim[] claims =
                [
                    new Claim(ClaimTypes.NameIdentifier, result.User.Id.ToString()),
                    new Claim(ClaimTypes.Name, result.User.Email),
                    new Claim(ClaimTypes.Email, result.User.Email),
                    new Claim("lms:mfa", "true"),
                    new Claim("lms:passkey", "true"),
                    new Claim("amr", "passkey"),
                    new Claim(
                        "auth_time",
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
                ];

                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                var sessionLifetime = TimeSpan.FromMinutes(
                    SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(result.User.SessionLifetimeMinutes));
                var issuedAtUtc = DateTimeOffset.UtcNow;
                await context.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    principal,
                    new AuthenticationProperties
                    {
                        IsPersistent = false,
                        AllowRefresh = true,
                        IssuedUtc = issuedAtUtc,
                        ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
                    });

                if (RepairLogin.Read(returnUrl) is {} repair)
                {
                    returnUrl = await context.RequestServices.GetRequiredService<BrowserRegistration>()
                        .ApproveLoginAsync(repair, context.Request, principal);
                }
                return Results.Json(new { succeeded = true, redirectUrl = returnUrl });
            }
            catch (InvalidOperationException ex) when (context.Request.Query.ContainsKey("approveRepair"))
            {
                return Results.Json(new { succeeded = false, message = ex.Message });
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Edge Gateway passkey sign-in completion request failed.");
                return Results.Json(
                    new { succeeded = false, message = "Passkey sign-in failed." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery().RequireRateLimiting("lms-auth-verify");
        app.MapPost("/internal/scheduler/tasks/{taskId:guid}/run", async (
            HttpContext context,
            Guid taskId,
            IScheduledTaskService scheduledTaskService) =>
        {
            if (!IsLoopbackRequest(context.Connection.RemoteIpAddress))
            {
                return Results.Text("Loopback access only.", contentType: "text/plain", statusCode: StatusCodes.Status403Forbidden);
            }

            if (!context.Request.Headers.TryGetValue(ScheduledTaskTrigger.HeaderName, out var tokenValues) ||
                string.IsNullOrWhiteSpace(tokenValues.ToString()))
            {
                return Results.Text("Scheduled task trigger rejected.", contentType: "text/plain", statusCode: StatusCodes.Status404NotFound);
            }

            try
            {
                var result = await scheduledTaskService.TriggerTaskAsync(taskId, tokenValues.ToString(), context.RequestAborted);
                if (result.Success)
                {
                    return Results.NoContent();
                }

                var statusCode = result.Summary.Equals("Scheduled task trigger rejected.", StringComparison.Ordinal)
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status500InternalServerError;
                return Results.Text(result.Summary, contentType: "text/plain", statusCode: statusCode);
            }
            catch (Exception exception)
            {
                return Results.Text(exception.Message, contentType: "text/plain", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).DisableAntiforgery();
        app.MapPost("/internal/file-actions/uploads/{token}/chunks", async (
            HttpContext context,
            string token,
            BrowserFileTransferService browserFileTransferService,
            FileActionQueueService fileActionQueueService) =>
        {
            if (!long.TryParse(context.Request.Query["offset"], out var offset) || offset < 0)
            {
                return Results.BadRequest("Upload chunk offset is required.");
            }

            var result = await browserFileTransferService.AppendUploadChunkAsync(token, offset, context.Request.Body, context.RequestAborted);
            fileActionQueueService.ReportBrowserUploadProgress(result.WorkspaceId, result.JobId, result.ItemId, result.BytesTransferred, result.TotalBytes);
            return Results.Ok(new { result.BytesTransferred, result.TotalBytes });
        }).DisableAntiforgery();
        app.MapPost("/internal/file-actions/uploads/{token}/complete", async (
            string token,
            BrowserFileTransferService browserFileTransferService,
            FileActionQueueService fileActionQueueService,
            CancellationToken cancellationToken) =>
        {
            var result = await browserFileTransferService.CompleteUploadAsync(token, cancellationToken);
            fileActionQueueService.ReportBrowserUploadProgress(result.WorkspaceId, result.JobId, result.ItemId, result.BytesTransferred, result.TotalBytes);
            return Results.Ok();
        }).DisableAntiforgery();
        app.MapPost("/internal/file-actions/uploads/{token}/cancel", async (
            string token,
            BrowserTransferCancelRequest? request,
            BrowserFileTransferService browserFileTransferService,
            CancellationToken cancellationToken) =>
        {
            await browserFileTransferService.CancelUploadAsync(token, request?.Reason, cancellationToken);
            return Results.Ok();
        }).DisableAntiforgery();
        BrowserFileTransferService.MapPreviewEndpoints(app);
        app.MapGet("/internal/file-actions/downloads/{token}/content", async (
            HttpContext context,
            string token,
            BrowserFileTransferService browserFileTransferService,
            FileActionQueueService fileActionQueueService) =>
        {
            if (!browserFileTransferService.TryGetDownloadArtifact(token, out var artifact) ||
                !File.Exists(artifact.LocalFilePath))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = artifact.ContentType;
            context.Response.ContentLength = artifact.TotalBytes;
            context.Response.Headers["Content-Disposition"] = BuildAttachmentContentDisposition(artifact.DownloadFileName);
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";

            var progress = new ActionProgress<BrowserDownloadProgressResult>(result =>
                fileActionQueueService.ReportBrowserDownloadProgress(
                    result.WorkspaceId,
                    result.JobId,
                    result.ItemId,
                    result.BytesTransferred,
                    result.TotalBytes));

            try
            {
                await browserFileTransferService.StreamDownloadToAsync(
                    token,
                    context.Response.Body,
                    progress,
                    context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
        });
        app.MapPost("/internal/file-actions/downloads/{token}/progress", (
            string token,
            BrowserDownloadProgressUpdate request,
            BrowserFileTransferService browserFileTransferService,
            FileActionQueueService fileActionQueueService) =>
        {
            if (!browserFileTransferService.TryReportDownloadProgress(token, request.BytesTransferred, out var result))
            {
                return Results.Ok();
            }

            fileActionQueueService.ReportBrowserDownloadProgress(result.WorkspaceId, result.JobId, result.ItemId, result.BytesTransferred, result.TotalBytes);
            return Results.Ok();
        }).DisableAntiforgery();
        app.MapPost("/internal/file-actions/downloads/{token}/complete", async (
            string token,
            BrowserFileTransferService browserFileTransferService,
            FileActionQueueService fileActionQueueService,
            CancellationToken cancellationToken) =>
        {
            if (!browserFileTransferService.TryCompleteDownload(token, out var result))
            {
                return Results.Ok();
            }

            fileActionQueueService.ReportBrowserDownloadProgress(result.WorkspaceId, result.JobId, result.ItemId, result.BytesTransferred, result.TotalBytes);
            return Results.Ok();
        }).DisableAntiforgery();
        app.MapPost("/internal/file-actions/downloads/{token}/cancel", async (
            string token,
            BrowserTransferCancelRequest? request,
            BrowserFileTransferService browserFileTransferService,
            CancellationToken cancellationToken) =>
        {
            await browserFileTransferService.FailDownloadAsync(token, request?.Reason, cancellationToken);
            return Results.Ok();
        }).DisableAntiforgery();
        app.MapStorageApi();
        app.MapWorkspace();
        app.MapRemoteDesktop();
        Services.Virtualisation.VirtualGraphicsConsole.MapVirtualGraphicsConsole(app);
        app.MapApplicationWorkspace();
        app.MapPortalDirectDns();
        app.MapLicensing();
        app.MapWebsiteEmailRelay();
        app.MapSftpServerApi();
        app.MapLocalAiPeerApi();
        var componentEndpoint = app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode();
        componentEndpoint.Add(endpoint =>
        {
            foreach (var connection in endpoint.Metadata.OfType<Microsoft.AspNetCore.Http.Connections.HttpConnectionDispatcherOptions>())
                connection.CloseOnAuthenticationExpiration = true;
        });
        if (PluginModuleLoader.LoadedAssemblies.Count > 0)
        {
            componentEndpoint.AddAdditionalAssemblies(PluginModuleLoader.LoadedAssemblies.ToArray());
        }

        if (TryHandleConsoleCommand(args, app, launchDirectory))
        {
            return;
        }

        // A disposable login test must bind only its loopback HTTP address.
        if (!builder.Configuration.GetValue<bool>("LocalAi:DisablePeerListeners"))
            app.AddLocalAiServiceAddressesAsync().GetAwaiter().GetResult();
        app.Run();
    }

    private static bool TryHandlePrivilegedDriveUsageCommand(string[] args)
    {
        if (args.Length is not (2 or 3) ||
            !args[0].Equals(LocalDriveUsageService.PrivilegedScanCommand, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var scanner = new LocalDriveUsageService();
            var snapshot = (args.Length == 3
                ? scanner.EstimateAsync(args[1], TimeSpan.FromMilliseconds(int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)))
                : scanner.ScanAsync(args[1])).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(snapshot));
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Drive usage scan failed: {exception.Message}");
            Environment.ExitCode = 1;
        }

        return true;
    }

    private static void ApplyDefaultUrls(WebApplicationBuilder builder)
    {
        var explicitUrls =
            builder.Configuration["URLS"] ??
            builder.Configuration["ASPNETCORE_URLS"] ??
            builder.Configuration["DOTNET_URLS"];

        if (!string.IsNullOrWhiteSpace(explicitUrls))
        {
            return;
        }

        var configuredUrls = builder.Configuration.GetSection("Server:Urls").Get<string[]>();
        if (configuredUrls is not { Length: > 0 })
        {
            return;
        }

        builder.WebHost.UseUrls(configuredUrls);
    }

    private static void RegisterStartupConsoleSummary(WebApplication app)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var urls = app.Urls
                .OrderBy(static url => url, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (urls.Length == 0)
            {
                Console.WriteLine("Linux Made Sane started. No bound URLs were reported by Kestrel.");
                return;
            }

            Console.WriteLine($"Linux Made Sane listening on: {string.Join(", ", urls)}");
        });
    }

    private static bool TryHandleConsoleCommand(string[] args, WebApplication app, string launchDirectory)
    {
        if (args.Any(argument =>
                argument.Equals("smoke-startup", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--smoke-startup", StringComparison.OrdinalIgnoreCase)))
        {
            SmokeStartupAsync(app.Services).GetAwaiter().GetResult();
            return true;
        }

        if (args.Any(argument =>
                argument.Equals("unlock-security", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--unlock-security", StringComparison.OrdinalIgnoreCase)))
        {
            UnlockSecurityAsync(app.Services).GetAwaiter().GetResult();
            return true;
        }

        if (args.Any(argument =>
                argument.Equals("repair-home-lab-gateways", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--repair-home-lab-gateways", StringComparison.OrdinalIgnoreCase)))
        {
            RepairHomeLabGatewaysAsync(app.Services).GetAwaiter().GetResult();
            return true;
        }

        if (args.Any(argument =>
                argument.Equals("apply-home-lab-storage", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--apply-home-lab-storage", StringComparison.OrdinalIgnoreCase)))
        {
            ApplyHomeLabStorageAsync(app.Services).GetAwaiter().GetResult();
            return true;
        }

        return false;
    }

    private static async Task RepairHomeLabGatewaysAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var homeLabService = scope.ServiceProvider.GetRequiredService<IHomeLabService>();
        var workspace = await homeLabService.GetWorkspaceAsync();
        var gateways = workspace.Installations
            .Where(installation => installation.AppId.Equals("vpn-gateway", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (gateways.Length == 0)
        {
            Console.WriteLine("No Home Lab VPN Gateways are installed.");
            return;
        }

        foreach (var gateway in gateways)
        {
            var result = await homeLabService.ExecuteAsync(gateway.Id, HomeLabLifecycleAction.Repair);
            Console.WriteLine($"{gateway.DisplayName}: {result.Summary} {result.Detail}");
            if (!result.Succeeded)
            {
                Environment.ExitCode = 1;
            }
        }
    }

    private static async Task ApplyHomeLabStorageAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var homeLabService = scope.ServiceProvider.GetRequiredService<IHomeLabService>();
        var result = await homeLabService.ApplyStandardStorageAsync();
        Console.WriteLine($"{result.Summary} {result.Detail}");
        if (!result.Succeeded)
        {
            Environment.ExitCode = 1;
        }
    }

    private static async Task SmokeStartupAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        ComponentInjectionValidator.Validate(scope.ServiceProvider, typeof(App).Assembly);
        LinuxMadeSane.Infrastructure.Services.SshForwards.SshForwardProcessFactory.ValidateEmbeddedResources();
        LinuxMadeSane.Infrastructure.Services.Infrastructure.LmsConfigurationRecovery.ValidateEmbeddedResources();
        LinuxMadeSane.Infrastructure.Services.Storage.StoragePrivilegeChecks.ValidateEmbeddedResources();
        var dbContext = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var dataSource = dbContext.Database.GetDbConnection().DataSource;

        Console.WriteLine("Linux Made Sane startup smoke passed.");
        Console.WriteLine($"Version: {ResolveProductVersion()}");
        Console.WriteLine($"Database: {dataSource}");
        Console.WriteLine($"Managed hosts: {await dbContext.ManagedHosts.CountAsync()}");
    }

    internal static string ResolveProductVersion()
        => LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly);

    private static async Task UnlockSecurityAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<ITrustedNetworkStore>();
        var entries = await store.ListAsync();
        var now = DateTimeOffset.UtcNow;
        var updated = 0;

        foreach (var entry in entries)
        {
            var matchesLoopback =
                LinuxMadeSane.Application.Services.TrustedNetworkMatcher.Match(IPAddress.Loopback, [entry]) is not null ||
                LinuxMadeSane.Application.Services.TrustedNetworkMatcher.Match(IPAddress.IPv6Loopback, [entry]) is not null;
            if (!matchesLoopback)
            {
                continue;
            }

            await store.SaveAsync(entry with
            {
                IsEnabled = true,
                IsTrustedAccessEnabled = true,
                IsAuthenticationEnabled = false,
                UpdatedAtUtc = now
            });
            updated++;
        }

        if (updated == 0)
        {
            await store.SaveAsync(new Core.Models.TrustedNetworkEntry(
                Guid.NewGuid(),
                "Console unlock loopback IPv4",
                "127.0.0.0/8",
                "Emergency localhost recovery rule.",
                true,
                true,
                false,
                false,
                now,
                now));
            await store.SaveAsync(new Core.Models.TrustedNetworkEntry(
                Guid.NewGuid(),
                "Console unlock loopback IPv6",
                "::1/128",
                "Emergency localhost recovery rule.",
                true,
                true,
                false,
                false,
                now,
                now));
        }

        Console.WriteLine("Linux Made Sane console access has been restored for localhost.");
        Console.WriteLine($"Updated security rules in: {dbContext.Database.GetDbConnection().DataSource}");
        Console.WriteLine("Sign in on the server console or through SSH port forwarding. If necessary, run the installation administrator console-setup command and open /setup.");
    }

    internal static bool IsWorkspaceNavigation(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && NativeWorkspace.Endpoints.IsLauncher(request.Path);

    internal static bool IsDesktopViewerPath(PathString path) =>
        path.StartsWithSegments("/remote-desktop") ||
        path.StartsWithSegments(LinuxMadeSane.NativeWorkspace.Wire.Root);

    // Viewers and circuits need CE session checks even for scripts and styles.
    internal static bool AllowsAnonymousEntry(PathString path) =>
        !IsDesktopViewerPath(path) && !path.StartsWithSegments("/_blazor") &&
        IsAlwaysAnonymousAllowedPath(path);

    private static bool IsAlwaysAnonymousAllowedPath(PathString path)
    {
        if (!path.HasValue)
        {
            return true;
        }

        if (path.StartsWithSegments("/healthz") ||
            path.StartsWithSegments("/v1") ||
            path.StartsWithSegments("/setup") ||
            path.StartsWithSegments("/auth/setup") ||
            path.StartsWithSegments("/auth/mail-relay/google/callback") ||
            path.StartsWithSegments("/desktop-assistant/launch") ||
            path.StartsWithSegments(SftpServerApi.Prefix) ||
            path.StartsWithSegments("/api/desktop-assistant/native") ||
            path.StartsWithSegments(EdgeGatewayAuthenticationPaths.ApiPrefix) ||
            path.Value?.Equals("/_lms/workspace/accept", StringComparison.OrdinalIgnoreCase) == true ||
            path.StartsWithSegments("/edge-auth/check") ||
            path.Value?.Equals("/edge-auth/on-demand", StringComparison.OrdinalIgnoreCase) == true ||
            path.StartsWithSegments("/api/passkeys/login") ||
            path.StartsWithSegments("/api/email-mfa/login") ||
            path.StartsWithSegments("/internal/lms-tunnel") ||
            path.StartsWithSegments("/internal/mail-relay") ||
            path.StartsWithSegments("/internal/scheduler") ||
            path.StartsWithSegments("/_framework") ||
            path.StartsWithSegments("/_content") ||
            path.StartsWithSegments("/scripts") ||
            path.StartsWithSegments("/styles") ||
            path.StartsWithSegments("/lib") ||
            path.StartsWithSegments("/Error"))
        {
            return true;
        }

        // API resources can have file names. An extension alone is not a public route.
        if (path.StartsWithSegments("/api")) return false;
        var value = path.Value ?? string.Empty;
        return value.Equals("/favicon.png", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("/app.css", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("/LinuxMadeSane.Web.styles.css", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<TrustedNetworkAccessResult?> TryEvaluateNoAccessCloudflareLocalExposureAsync(
        HttpContext context,
        ITrustedNetworkAccessService trustedNetworkAccessService)
    {
        if (context.Items[OriginalConnectionRemoteIpAddressItemKey] is not IPAddress originalRemoteIpAddress ||
            !IsLoopbackRequest(originalRemoteIpAddress))
        {
            return null;
        }

        var requestHost = context.Request.Host.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(requestHost))
        {
            return null;
        }

        var exposureStore = context.RequestServices.GetRequiredService<ICloudflareExposureStore>();
        var exposure = await exposureStore.GetConfigByHostnameAsync(
            AiLocalMachine.ManagedHostId,
            requestHost,
            context.RequestAborted);

        if (exposure is null ||
            exposure.DisabledAtUtc.HasValue ||
            exposure.AccessMode != ExposedServiceAccessMode.NoAccessProtection ||
            !IsLoopbackServiceTarget(exposure.LocalServiceUrl))
        {
            return null;
        }

        return await trustedNetworkAccessService.EvaluateAsync(
            originalRemoteIpAddress,
            context.Request.Host.Host,
            context.RequestAborted);
    }

    private static bool IsLoopbackServiceTarget(string localServiceUrl)
    {
        if (!Uri.TryCreate(localServiceUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsEdgeAuthCheckPath(PathString path) =>
        path.StartsWithSegments("/edge-auth/check");

    private static bool IsInitialSetupPath(PathString path) =>
        path.Value?.Equals("/InitialSetup", StringComparison.OrdinalIgnoreCase) == true ||
        path.Value?.Equals("/initial-setup", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSetupPath(PathString path) =>
        path.Value?.Equals("/setup", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsAuthenticationEntryPath(PathString path) =>
        IsSetupPath(path) ||
        IsInitialSetupPath(path) ||
        path.StartsWithSegments(EdgeGatewayAuthenticationPaths.Login) ||
        path.StartsWithSegments(EdgeGatewayAuthenticationPaths.ApiPrefix) ||
        path.StartsWithSegments("/login") ||
        path.StartsWithSegments("/auth");

    private static string BuildPasskeySetupRedirectTarget(string returnUrl, string? errorMessage = null, bool edgeGateway = false, bool offer = false)
    {
        var path = edgeGateway ? EdgeGatewayAuthenticationPaths.PasskeySetup : "/auth/setup-passkey";
        var target = $"{path}?returnUrl={Uri.EscapeDataString(NormalizeReturnUrl(returnUrl))}";
        if (offer) target += "&offer=true";
        return string.IsNullOrWhiteSpace(errorMessage)
            ? target
            : $"{target}&error={Uri.EscapeDataString(errorMessage)}";
    }

    private static bool IsEdgeGatewayReturnUrl(string? returnUrl) =>
        NormalizeReturnUrl(returnUrl).StartsWith("/edge-auth/return", StringComparison.OrdinalIgnoreCase);

    private static string BuildTemporaryIpApprovalHtml(EdgeGatewayTemporaryIpApprovalCompletionViewModel result,
        string? blockToken = null, string? antiforgeryFieldName = null, string? antiforgeryToken = null)
    {
        var blockView = result.IsBlocked || blockToken is not null;
        var statusColor = result.Success && !blockView ? "light-dark(#0f7b57, #7bdcb5)" : "light-dark(#a33d2f, #ff9b90)";
        var statusText = result.IsBlocked ? "Blocked" : blockToken is not null ? "Not blocked yet" : result.Success ? "Approved" : "Not approved";
        var eyebrow = result.Success ? "Linux Made Sane - Edge Gateway" : "Approval unavailable";
        var title = WebUtility.HtmlEncode(result.Title);
        var message = WebUtility.HtmlEncode(result.Message);
        var routeName = WebUtility.HtmlEncode(result.RouteName);
        var sourceIp = WebUtility.HtmlEncode(result.SourceIp);
        var country = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(result.CountryCode) ? "Unknown" : result.CountryCode);
        var approvedUrl = WebUtility.HtmlEncode(result.ApprovedUrl);
        var idleExpiry = WebUtility.HtmlEncode(FormatApprovalTime(result.IdleExpiresAtUtc));
        var maxExpiry = WebUtility.HtmlEncode(FormatApprovalTime(result.ExpiresAtUtc));
        var action = result.Success && !string.IsNullOrWhiteSpace(result.ApprovedUrl)
            ? $"""<a class="button" href="{approvedUrl}">Open approved app</a>"""
            : """<a class="button secondary" href="/">Return to LMS</a>""";
        if (blockToken is not null && result.Success && !string.IsNullOrWhiteSpace(antiforgeryToken))
            action = $"""
                <form method="post" action="/edge-auth/block-ip">
                  <input type="hidden" name="token" value="{WebUtility.HtmlEncode(blockToken)}">
                  <input type="hidden" name="{WebUtility.HtmlEncode(antiforgeryFieldName)}" value="{WebUtility.HtmlEncode(antiforgeryToken)}">
                  <button class="button" type="submit">Block this IP for this app</button>
                </form>
                <p>You can unblock it later in LMS. Closing this page makes no change.</p>
                """;

        return $$"""
            <!doctype html>
            <html lang="en" data-lms-static-page>
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta name="referrer" content="no-referrer">
              <title>{{title}}</title>
              <meta name="color-scheme" content="light dark">
              <style>
                body { margin: 0; background: Canvas; color: CanvasText; font-family: system-ui, sans-serif; }
                main { min-height: 100vh; display: grid; place-items: center; padding: 24px; }
                article { width: min(620px, 100%); background: Canvas; border: 1px solid GrayText; border-radius: 22px; box-shadow: 0 1rem 3rem rgba(0,0,0,.15); overflow: hidden; }
                header { padding: 24px 28px; background: ButtonFace; color: CanvasText; }
                .eyebrow { color: LinkText; font-size: 12px; font-weight: 900; letter-spacing: .08em; text-transform: uppercase; }
                h1 { margin: 8px 0 0; font-size: clamp(24px, 4vw, 34px); line-height: 1.05; }
                .body { padding: 26px 28px 30px; }
                .status { display: inline-flex; align-items: center; gap: 8px; color: {{statusColor}}; font-weight: 900; }
                .dot { width: 10px; height: 10px; border-radius: 99px; background: {{statusColor}}; }
                p { line-height: 1.55; }
                .details { display: grid; gap: 10px; margin: 20px 0; }
                .detail { border: 1px solid GrayText; border-radius: 14px; background: ButtonFace; padding: 12px 14px; }
                .detail span { display: block; color: GrayText; font-size: 11px; font-weight: 900; letter-spacing: .08em; text-transform: uppercase; }
                .detail strong { display: block; margin-top: 4px; word-break: break-word; }
                .button { display: inline-block; margin-top: 8px; padding: 13px 18px; border-radius: 12px; background: Highlight; color: HighlightText; font:inherit; font-weight: 900; text-decoration: none; border:0; cursor:pointer; }
                .button.secondary { background: ButtonFace; color: CanvasText; }
              </style>
            </head>
            <body>
              <main>
                <article>
                  <header>
                    <div class="eyebrow">{{WebUtility.HtmlEncode(eyebrow)}}</div>
                    <h1>{{title}}</h1>
                  </header>
                  <div class="body">
                    <div class="status"><span class="dot" aria-hidden="true"></span><span>{{statusText}}</span></div>
                    <p>{{message}}</p>
                    {{(result.Success ? $"""
                    <div class="details">
                      {BuildApprovalDetail("Route", routeName)}
                      {BuildApprovalDetail("Source IP", sourceIp)}
                      {BuildApprovalDetail("Country", country)}
                      {(blockView ? string.Empty : BuildApprovalDetail("Idle expiry", idleExpiry))}
                      {(blockView ? string.Empty : BuildApprovalDetail("Maximum expiry", maxExpiry))}
                    </div>
                    """ : string.Empty)}}
                    {{action}}
                  </div>
                </article>
              </main>
            </body>
            </html>
            """;
    }

    private static string BuildOnDemandAppLaunchProgressHtml(Guid jobId)
    {
        var statusUrl = WebUtility.HtmlEncode($"/on-demand-apps/launch/{jobId:D}/status");
        return $$$"""
                 <!doctype html>
                 <html lang="en" data-lms-static-page>
                 <head>
                   <meta charset="utf-8">
                   <meta name="viewport" content="width=device-width,initial-scale=1">
                   <meta name="referrer" content="no-referrer">
                   <title>Connecting app | Linux Made Sane</title>
                   <link rel="stylesheet" href="/styles/theme.css">
                   <script src="/scripts/theme.js"></script>
                   <style>
                     *{box-sizing:border-box}body{color:var(--color-text);font:.9375rem var(--font-sans);display:grid;min-height:100vh;margin:0;place-items:center;padding:1.25rem}main{background:var(--color-panel-strong);border:1px solid var(--color-line-strong);border-radius:1rem;box-shadow:var(--shadow-card);max-width:42rem;padding:2rem;width:100%}.heading{align-items:center;display:flex;gap:1rem}.hero-spinner,.step-spinner{animation:spin .85s linear infinite;border:3px solid var(--color-line-strong);border-radius:50%;border-top-color:var(--color-accent);display:inline-block;flex:0 0 auto;height:2rem;width:2rem}.step-spinner{border-width:2px;height:1rem;width:1rem}h1{font-size:1.5rem;margin:0}#summary{color:var(--color-text-muted);margin:.45rem 0 1.5rem}.log{display:grid;gap:.65rem;list-style:none;margin:0;padding:0}.log li{align-items:start;background:var(--color-panel);border:1px solid var(--color-line);border-radius:.65rem;display:grid;gap:.75rem;grid-template-columns:1.1rem 1fr auto;padding:.75rem .85rem}.log li.done .icon{color:var(--color-success-text)}.log li.failed{border-color:var(--color-danger-line)}.log li.failed .icon{color:var(--color-danger-text)}.icon{color:var(--color-accent-bright);font-weight:800;line-height:1.1}.message{line-height:1.35}.time{color:var(--color-text-muted);font-size:.75rem;white-space:nowrap}.actions{display:none;margin-top:1.25rem}.actions.show{display:flex;gap:.75rem}.actions a,.actions button{background:var(--color-accent);border:0;border-radius:.55rem;color:var(--color-on-accent);cursor:pointer;font:inherit;font-weight:700;padding:.7rem 1rem;text-decoration:none}.actions button{background:var(--color-base-800);color:var(--color-text)}@keyframes spin{to{transform:rotate(360deg)}}
                   </style>
                 </head>
                 <body>
                   <main id="launch" data-status-url="{{{statusUrl}}}">
                     <div class="heading"><span class="hero-spinner" aria-hidden="true"></span><div><h1>Opening your app</h1><p id="summary" role="status" aria-live="polite">LMS is preparing a secure temporary connection.</p></div></div>
                     <ol id="log" class="log" aria-live="polite"></ol>
                     <div id="actions" class="actions"><a href="/edge-gateway?tab=on-demand-apps">Return to apps</a><button id="close" type="button">Close window</button></div>
                   </main>
                   <script src="/scripts/on-demand-launch-status.js"></script>
                 </body>
                 </html>
                 """;
    }

    private static string BuildOnDemandAppLaunchHtml(OnDemandAppLaunch launch, string ticket)
    {
        var action = WebUtility.HtmlEncode($"https://{launch.Hostname}/edge-auth/on-demand");
        var encodedTicket = WebUtility.HtmlEncode(ticket);
        var appUrl = WebUtility.HtmlEncode(launch.Url);
        return $$$"""
                 <!doctype html>
                 <html lang="en" data-lms-static-page>
                 <head>
                   <meta charset="utf-8">
                   <meta name="viewport" content="width=device-width,initial-scale=1">
                   <meta name="referrer" content="no-referrer">
                   <title>Opening app | Linux Made Sane</title>
                   <link rel="stylesheet" href="/styles/theme.css">
                   <script src="/scripts/theme.js"></script>
                   <style>body{background:var(--color-base-900);color:var(--color-text);font:1rem var(--font-sans);display:grid;min-height:100vh;margin:0;place-items:center}main{max-width:34rem;padding:2rem;text-align:center}.spinner{animation:spin .85s linear infinite;border:3px solid var(--color-line-strong);border-radius:50%;border-top-color:var(--color-accent);display:inline-block;height:2rem;width:2rem}@keyframes spin{to{transform:rotate(360deg)}}button{background:var(--color-accent);border:0;border-radius:.5rem;color:var(--color-on-accent);font:inherit;font-weight:700;padding:.75rem 1rem}</style>
                 </head>
                 <body>
                   <main>
                     <span class="spinner" aria-hidden="true"></span>
                     <h1>Connection ready</h1>
                     <p>Passing your LMS sign-in to {{{appUrl}}}.</p>
                     <form id="workspace-handoff" method="post" action="{{{action}}}">
                       <input type="hidden" name="ticket" value="{{{encodedTicket}}}">
                       <noscript><button type="submit">Continue</button></noscript>
                     </form>
                   </main>
                   <script src="/scripts/consumer-workspace.js"></script>
                 </body>
                 </html>
                 """;
    }

    private static string BuildOnDemandAppLaunchFailureHtml(string message)
    {
        var encodedMessage = WebUtility.HtmlEncode(message);
        return $$"""
                 <!doctype html>
                 <html lang="en" data-lms-static-page>
                 <head>
                   <meta charset="utf-8">
                   <meta name="viewport" content="width=device-width,initial-scale=1">
                   <title>App unavailable | Linux Made Sane</title>
                   <link rel="stylesheet" href="/styles/theme.css">
                   <script src="/scripts/theme.js"></script>
                   <style>body{background:var(--color-base-900);color:var(--color-text);font:1rem var(--font-sans);display:grid;min-height:100vh;margin:0;place-items:center}main{max-width:38rem;padding:2rem}button{background:var(--color-accent);border:0;border-radius:.5rem;color:var(--color-on-accent);font:inherit;font-weight:700;padding:.75rem 1rem}</style>
                 </head>
                 <body><main><h1>App could not be opened</h1><p>{{encodedMessage}}</p><button type="button" onclick="window.close()">Close</button></main></body>
                 </html>
                 """;
    }

    private static string BuildApprovalDetail(string label, string value) =>
        $"""<div class="detail"><span>{WebUtility.HtmlEncode(label)}</span><strong>{value}</strong></div>""";

    private static string FormatApprovalTime(DateTimeOffset? value) =>
        value.HasValue
            ? value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)
            : "Unknown";

    internal static IResult BuildPasskeyOptionsResponse(PasskeyOptionsResult result)
    {
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StateId) || string.IsNullOrWhiteSpace(result.OptionsJson))
        {
            return Results.Json(new { succeeded = false, message = result.ErrorMessage });
        }

        return Results.Content(
            $$"""{"succeeded":true,"stateId":"{{result.StateId}}","options":{{result.OptionsJson}}}""",
            "application/json",
            Encoding.UTF8);
    }

    internal static async Task<(string StateId, string CredentialJson, string? Error)> ReadPasskeyCeremonyRequestAsync(
        HttpContext context)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                context.Request.Body,
                cancellationToken: context.RequestAborted);
            var root = document.RootElement;
            if (!root.TryGetProperty("stateId", out var stateIdElement) ||
                string.IsNullOrWhiteSpace(stateIdElement.GetString()))
            {
                return (string.Empty, string.Empty, "The passkey state was missing.");
            }

            if (!root.TryGetProperty("credential", out var credentialElement))
            {
                return (string.Empty, string.Empty, "The passkey credential response was missing.");
            }

            return (stateIdElement.GetString()!, credentialElement.GetRawText(), null);
        }
        catch (JsonException)
        {
            return (string.Empty, string.Empty, "The passkey request was not valid JSON.");
        }
    }

    private static bool IsLoopbackRequest(IPAddress? remoteIpAddress) =>
        remoteIpAddress is not null && IPAddress.IsLoopback(remoteIpAddress);

    private static bool IsTrustedLocalAdministrator(HttpContext context) =>
        ManagementAccess.ConsoleRecovery(context);

    private static bool TokenMatches(string configuredToken, string suppliedToken)
    {
        if (string.IsNullOrWhiteSpace(configuredToken) || string.IsNullOrWhiteSpace(suppliedToken))
        {
            return false;
        }

        var configuredBytes = Encoding.UTF8.GetBytes(configuredToken.Trim());
        var suppliedBytes = Encoding.UTF8.GetBytes(suppliedToken.Trim());
        return configuredBytes.Length == suppliedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(configuredBytes, suppliedBytes);
    }

    private static bool TryAuthorizeDesktopAssistantNativeRequest(
        HttpContext context,
        IDesktopAssistantLaunchTicketStore launchTicketStore,
        out IResult rejection)
    {
        if (!IsOriginalLoopbackRequest(context) ||
            !IsOriginalLoopbackRequestHost(context))
        {
            rejection = Results.NotFound();
            return false;
        }

        var ticket = context.Request.Headers.TryGetValue("X-LMS-Desktop-Ticket", out var values)
            ? values.ToString()
            : string.Empty;
        if (!launchTicketStore.TryValidate(ticket))
        {
            rejection = Results.Unauthorized();
            return false;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        rejection = Results.Empty;
        return true;
    }

    private static DesktopAssistantNativeWorkspaceResponse MapDesktopAssistantNativeWorkspace(
        DesktopAssistantChatWorkspaceViewModel workspace,
        AiChatThreadEditorContextViewModel providerContext,
        DesktopAssistantNativeTheme theme)
    {
        var runtimeImplementedProviders = providerContext.SupportedProviders
            .Where(provider => provider.IsRuntimeImplemented)
            .Select(provider => provider.ProviderType)
            .ToHashSet();
        var providers = providerContext.ConfiguredProviders
            .Where(provider =>
                provider.IsEnabled &&
                runtimeImplementedProviders.Contains(provider.ProviderType))
            .OrderByDescending(provider => provider.IsDefault)
            .ThenBy(provider => provider.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(provider => new DesktopAssistantNativeProvider(
                provider.ProviderKey,
                provider.DisplayName,
                provider.IsDefault,
                provider.DefaultModelId))
            .ToArray();
        var models = providerContext.Models
            .OrderBy(model => model.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(model => new DesktopAssistantNativeModel(
                model.ProviderKey,
                model.ModelId,
                model.DisplayName))
            .ToArray();

        return new DesktopAssistantNativeWorkspaceResponse(
            workspace.Sessions.Select(session => new DesktopAssistantNativeChatSession(
                session.Id,
                session.Title,
                session.ProviderKey,
                session.ProviderLabel,
                session.ModelId,
                session.MessageCount,
                session.UpdatedAtUtc)).ToArray(),
            workspace.ActiveSessionId,
            workspace.Messages
                .Where(message => message.Role is AiChatMessageRole.User or AiChatMessageRole.Assistant or AiChatMessageRole.System)
                .Select(message => new DesktopAssistantNativeChatMessage(
                    message.Id,
                    message.Role.ToString().ToLowerInvariant(),
                    message.Content,
                    message.CreatedAtUtc))
                .ToArray(),
            workspace.IsReady,
            workspace.HasProvider,
            workspace.ActiveProviderKey,
            workspace.ProviderLabel,
            workspace.ModelId,
            workspace.StatusSummary,
            providers,
            models,
            theme,
            workspace.ProposedFix is null
                ? null
                : new DesktopAssistantNativeProposedFix(
                    workspace.ProposedFix.Kind,
                    workspace.ProposedFix.Arguments,
                    workspace.ProposedFix.Title,
                    workspace.ProposedFix.Description),
            workspace.SessionApprovalGranted);
    }

    internal static async Task<IResult> OpenPortalBrowserSessionAsync(HttpContext context, RemoteLmsTunnelAccessService access,
        RemoteLmsPortalSessionRequest request)
    {
        if (!IsOriginalLoopbackRequest(context) || !IsOriginalLoopbackRequestHost(context) ||
            !IsLoopbackRequest(context.Connection.RemoteIpAddress) || !IsLoopbackRequestHost(context.Request.Host))
            return Results.NotFound();
        if (string.IsNullOrWhiteSpace(request.UserEmail) || request.UserEmail.Length > 254 ||
            !System.Net.Mail.MailAddress.TryCreate(request.UserEmail, out _)) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        var outcome = await access.OpenPortalBrowserAsync(context, request);
        if (outcome.Session is not { } session) return Results.StatusCode(outcome.Status);
        return Results.Json(new { session.SessionToken, session.ExpiresAtUtc });
    }

    private static bool IsOriginalLoopbackRequest(HttpContext context) =>
        context.Items[OriginalConnectionRemoteIpAddressItemKey] is IPAddress originalRemoteIpAddress
            ? IsLoopbackRequest(originalRemoteIpAddress)
            : IsLoopbackRequest(context.Connection.RemoteIpAddress);

    private static bool IsOriginalLoopbackRequestHost(HttpContext context) =>
        context.Items[OriginalRequestHostItemKey] is HostString originalHost
            ? IsLoopbackRequestHost(originalHost)
            : IsLoopbackRequestHost(context.Request.Host);

    private static bool ShouldApplyHttpsRedirection(
        HttpContext context,
        bool isDevelopment,
        bool forceHttpsRedirection)
    {
        if (context.Request.IsHttps ||
            IsEdgeAuthCheckPath(context.Request.Path))
        {
            return false;
        }

        // Authenticated machine-to-machine services use fixed loopback HTTP routes.
        // External requests, including spoofed loopback Host headers, still redirect.
        if ((context.Request.Path.StartsWithSegments("/internal/lms-tunnel") || context.Request.Path.StartsWithSegments("/internal/mail-relay")) &&
            IsOriginalLoopbackRequest(context) && IsOriginalLoopbackRequestHost(context))
        {
            return false;
        }

        if (forceHttpsRedirection)
        {
            return true;
        }

        return isDevelopment && IsLoopbackRequestHost(context.Request.Host);
    }

    private static bool IsHttpsRedirectionForced(IConfiguration configuration)
    {
        var value = configuration["Server:EnableHttpsRedirection"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildRateLimitPartitionKey(HttpContext context)
    {
        var remoteAddress = context.Connection.RemoteIpAddress;
        if (remoteAddress is null)
        {
            return "unknown";
        }

        return (remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress).ToString();
    }

    private static bool IsLoopbackRequestHost(HostString host)
    {
        var value = host.Host.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        value = value.TrimStart('[').TrimEnd(']');
        return IPAddress.TryParse(value, out var address) && IPAddress.IsLoopback(address);
    }

    private static string BuildLoginRedirectTarget(PathString path, string? queryString) =>
        BuildLoginRedirectTarget(NormalizeReturnUrl($"{path}{queryString}"), null, null);

    private static string BuildLoginRedirectTarget(
        string returnUrl,
        string? errorMessage,
        string? email,
        string? recovery = null,
        string loginPath = "/login",
        string? authenticationMethod = null)
    {
        var queryParts = new List<string>
        {
            $"returnUrl={Uri.EscapeDataString(NormalizeReturnUrl(returnUrl))}"
        };

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            queryParts.Add($"error={Uri.EscapeDataString(errorMessage)}");
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            queryParts.Add($"email={Uri.EscapeDataString(email.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(recovery))
        {
            queryParts.Add($"recovery={Uri.EscapeDataString(recovery.Trim())}");
        }

        var normalizedAuthenticationMethod = authenticationMethod?.Trim().ToLowerInvariant();
        if (normalizedAuthenticationMethod is "passkey" or "authenticator" or "email" or "recovery")
        {
            queryParts.Add($"method={Uri.EscapeDataString(normalizedAuthenticationMethod)}");
        }

        return $"{NormalizeLocalRedirectPath(loginPath)}?{string.Join("&", queryParts)}";
    }

    private static string NormalizeLocalRedirectPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.StartsWith("/", StringComparison.Ordinal) &&
               !trimmed.StartsWith("//", StringComparison.Ordinal) &&
               !trimmed.StartsWith("/\\", StringComparison.Ordinal)
            ? trimmed
            : "/login";
    }

    private static string BuildInitialSetupRedirectTarget(
        string returnUrl,
        string? errorMessage = null,
        string? email = null,
        string? linuxUsername = null)
    {
        var queryParts = new List<string>
        {
            $"returnUrl={Uri.EscapeDataString(NormalizeReturnUrl(returnUrl))}"
        };

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            queryParts.Add($"error={Uri.EscapeDataString(errorMessage)}");
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            queryParts.Add($"email={Uri.EscapeDataString(email.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(linuxUsername))
        {
            queryParts.Add($"linuxUsername={Uri.EscapeDataString(linuxUsername.Trim())}");
        }

        return $"/setup?{string.Join("&", queryParts)}";
    }

    private static Task<bool> HasTemporaryRecoveryAccessAsync(HttpContext context) =>
        context.RequestServices.GetRequiredService<InitialSetupAccessService>().HasRecoveryAccessAsync(context);

    private static async Task<bool> ValidateInitialSetupAntiforgeryAsync(HttpContext context)
    {
        try
        {
            await context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>().ValidateRequestAsync(context);
            return true;
        }
        catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException) { return false; }
    }

    private static string BuildAbsoluteLoginUrl(HttpContext context, string? email)
    {
        var builder = new StringBuilder();
        builder.Append(context.Request.Scheme);
        builder.Append("://");
        builder.Append(context.Request.Host.ToUriComponent());
        builder.Append("/login");

        if (!string.IsNullOrWhiteSpace(email))
        {
            builder.Append("?email=");
            builder.Append(Uri.EscapeDataString(email.Trim()));
        }

        return builder.ToString();
    }

    private static string BuildAbsoluteRequestOrigin(HttpContext context)
    {
        var builder = new StringBuilder();
        builder.Append(context.Request.Scheme);
        builder.Append("://");
        builder.Append(context.Request.Host.ToUriComponent());
        return builder.ToString();
    }

    private static string ReadOtpCode(IFormCollection form)
    {
        var directCode = NormalizeOtpCode(form["otpCode"].ToString());
        if (directCode.Length == 6)
        {
            return directCode;
        }

        var digitValues = form["otpDigit"];
        if (digitValues.Count == 0)
        {
            return directCode;
        }

        var builder = new StringBuilder(6);
        foreach (var value in digitValues)
        {
            foreach (var character in value ?? string.Empty)
            {
                if (!char.IsDigit(character))
                {
                    continue;
                }

                builder.Append(character);
                if (builder.Length == 6)
                {
                    return builder.ToString();
                }
            }
        }

        return builder.ToString();
    }

    private static string NormalizeOtpCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(6);
        foreach (var character in value)
        {
            if (!char.IsDigit(character))
            {
                continue;
            }

            builder.Append(character);
            if (builder.Length == 6)
            {
                break;
            }
        }

        return builder.ToString();
    }

    internal static async Task<IResult> RedeemSshLaunchAsync(HttpContext context, string secret, ILogger logger)
    {
        if (!context.Request.IsHttps || !HttpMethods.IsPost(context.Request.Method)) return Results.BadRequest();
        var host = context.Request.Host;
        var lan = LanBrowserConnect.IsAuthority(host.Value);
        var ticket = context.RequestServices.GetRequiredService<SshLaunchTickets>()
            .Take(secret, lan ? host.ToString() : host.Host, context.Request.Headers.Origin.ToString());
        if (ticket == null || lan && !await LanBrowserConnect.AllowedAsync(context)) return Results.StatusCode(403);
        if (ticket.Request.Machine != null)
        {
            var machines = context.RequestServices.GetRequiredService<PairedMachineAccess>();
            var access = await machines.AuthorizeAsync(context.RequestServices, ticket.Request, context.RequestAborted);
            if (access == null || access.RouteId != ticket.Account || !IsOriginalLoopbackRequest(context) ||
                context.Request.Host.Port is not (null or 443)) return Results.StatusCode(403);
            machines.Start(context, access);
            logger.LogInformation("Paired LMS machine {Issuer} connected to route {RouteId}", access.Issuer, access.RouteId);
            return Results.LocalRedirect(ticket.Request.Path);
        }
        var account = await SshBrowserLaunch.ResolveAsync(context.RequestServices, ticket.Request, context.RequestAborted);
        if (account == null || account.Id != ticket.Account) return Results.StatusCode(403);
        await SignInLmsUserAsync(context, account, "ssh-launch", ticket.Request.SourceMfa);
        logger.LogInformation("One-time SSH browser launch from {Origin} for {UserId}", ticket.Request.Origin, account.Id);
        return Results.LocalRedirect(ticket.Request.Path);
    }

    internal static async Task<ClaimsPrincipal> SignInLmsUserAsync(
        HttpContext context,
        SecurityUser user,
        string authenticationMethod, bool mfa = true)
    {
        Claim[] claims =
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Email),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim("lms:mfa", mfa ? "true" : "false"),
            new Claim("amr", authenticationMethod)
        ];

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        var sessionLifetime = TimeSpan.FromMinutes(
            SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(user.SessionLifetimeMinutes));
        var issuedAtUtc = DateTimeOffset.UtcNow;
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(
            "auth_time",
            issuedAtUtc.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = false,
                AllowRefresh = true,
                IssuedUtc = issuedAtUtc,
                ExpiresUtc = issuedAtUtc.Add(sessionLifetime)
            });
        return principal;
    }

    private static async Task<string> ResolvePostMfaRedirectUrlAsync(
        HttpContext context,
        PasskeyAuthenticationService passkeyAuthenticationService,
        SecurityUser user,
        string returnUrl)
    {
        var normalizedReturnUrl = NormalizeReturnUrl(returnUrl);
        if (IsPasskeyCapableRequest(context) &&
            !IsEdgeGatewayReturnUrl(normalizedReturnUrl) &&
            await passkeyAuthenticationService.ShouldOfferPasskeySetupAsync(
                user.Id,
                context.RequestAborted))
        {
            return BuildPasskeySetupRedirectTarget(normalizedReturnUrl);
        }

        return normalizedReturnUrl;
    }

    private static bool IsPasskeyCapableRequest(HttpContext context)
    {
        if (context.Request.IsHttps)
        {
            return true;
        }

        var host = context.Request.Host.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task ValidateRemoteSessionAsync(CookieValidatePrincipalContext context)
    {
        if (context.Principal?.FindFirstValue(InstallationAdministrator.SessionClaim) is { } session)
        {
            if (context.Properties.ExpiresUtc is { } expiration && expiration > context.Options.TimeProvider!.GetUtcNow() &&
                await context.HttpContext.RequestServices.GetRequiredService<InstallationAdministrator>().ValidSessionAsync(session, context.HttpContext.RequestAborted))
                context.HttpContext.Items[typeof(BrowserSessionWindow)] = new BrowserSessionWindow(expiration, TemporarySetupAuthorizationService.Lifetime);
            else
            {
                context.HttpContext.Items[typeof(InstallationAdministrator)] = true;
                await RejectRemoteSessionAsync(context);
            }
            return;
        }
        var userIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdValue, out var userId))
        {
            await RejectRemoteSessionAsync(context);
            return;
        }

        var userStore = context.HttpContext.RequestServices.GetRequiredService<ISecurityUserStore>();
        var user = await userStore.GetAsync(userId, context.HttpContext.RequestAborted);
        if (user is null || !user.IsEnabled)
        {
            await RejectRemoteSessionAsync(context);
            return;
        }

        if (context.Properties.IssuedUtc is not DateTimeOffset issuedAtUtc)
        {
            await RejectRemoteSessionAsync(context);
            return;
        }

        var lifetime = TimeSpan.FromMinutes(
            SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(user.SessionLifetimeMinutes));
        var now = context.Options.TimeProvider!.GetUtcNow();
        var expires = issuedAtUtc.Add(lifetime);
        if (context.Properties.ExpiresUtc is { } ticketExpiry && ticketExpiry < expires)
            expires = ticketExpiry;
        if (now >= expires)
        {
            await RejectRemoteSessionAsync(context);
            return;
        }

        context.HttpContext.Items[typeof(BrowserSessionWindow)] = new BrowserSessionWindow(expires, lifetime);
    }

    internal static async Task<IResult> BrowserSessionActivityAsync(HttpContext context, TimeProvider clock)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Items[typeof(BrowserSessionWindow)] is not BrowserSessionWindow window)
            return Results.Unauthorized();
        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (!IsBrowserActivity(context.Request)) return Results.BadRequest();
            var ticket = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (ticket.Principal is null || ticket.Properties is null) return Results.Unauthorized();
            if (ticket.Properties.AllowRefresh == true)
            {
                var now = clock.GetUtcNow();
                if (now >= window.ExpiresUtc) return Results.Unauthorized();
                if (!int.TryParse(context.Request.Headers["X-LMS-Activity-Age"], out var ageMs) || ageMs is < 0 or > 15000)
                    return Results.BadRequest();
                var interaction = now.AddMilliseconds(-ageMs);
                if (ticket.Properties.IssuedUtc is { } previous && interaction < previous) interaction = previous;
                ticket.Properties.IssuedUtc = interaction;
                ticket.Properties.ExpiresUtc = interaction.Add(window.Lifetime);
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, ticket.Principal, ticket.Properties);
                window = window with { ExpiresUtc = ticket.Properties.ExpiresUtc.Value };
                var desktops = context.RequestServices.GetRequiredService<RemoteDesktopSessionRegistry>();
                var binding = RemoteDesktopEndpointExtensions.CookieBinding(context);
                foreach (var desktop in desktops.Active.Where(session => session.CookieBinding == binding))
                    desktop.RenewIfActive(now, window.ExpiresUtc);
            }
        }
        return Results.Ok(new { remainingMs = Math.Max(0, (window.ExpiresUtc - clock.GetUtcNow()).TotalMilliseconds) });
    }

    internal sealed record BrowserSessionWindow(DateTimeOffset ExpiresUtc, TimeSpan Lifetime);

    private static bool IsBrowserActivity(HttpRequest request) =>
        request.Headers["X-LMS-Activity"] == "interaction" &&
        (!request.Headers.TryGetValue("Sec-Fetch-Site", out var site) || site == "same-origin");

    private static void RespondToEndedInstallationSession(HttpContext context)
    {
        if (HttpMethods.IsGet(context.Request.Method) &&
            (IsSetupPath(context.Request.Path) || IsInitialSetupPath(context.Request.Path) || context.Request.Path == "/login"))
            context.Response.Redirect(context.Request.PathBase.Add(context.Request.Path).Value!);
        else
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    private static async Task RejectRemoteSessionAsync(CookieValidatePrincipalContext context)
    {
        RemoteDesktopEndpointExtensions.RevokeRemoteDesktops(context.HttpContext,context.Principal);
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    internal static async Task RespondToDeniedNetworkRequestAsync(
        HttpContext context,
        TrustedNetworkAccessResult accessResult)
    {
        if (accessResult.DeniedResponseMode == NetworkAccessDeniedResponseMode.EmptyNotFound)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentLength = 0;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.Redirect("/access-denied");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("No access from this network interface.");
    }

    private static string BuildAttachmentContentDisposition(string fileName)
    {
        var safeFileName = string.IsNullOrWhiteSpace(fileName)
            ? "download.bin"
            : fileName.Trim();
        var fallbackFileName = BuildAsciiFileNameFallback(safeFileName);

        return $"attachment; filename=\"{EscapeHeaderQuotedString(fallbackFileName)}\"; filename*=UTF-8''{Uri.EscapeDataString(safeFileName)}";
    }

    private static string BuildAsciiFileNameFallback(string fileName)
    {
        var builder = new StringBuilder(fileName.Length);
        foreach (var character in fileName)
        {
            builder.Append(character is >= ' ' and <= '~' and not '"' and not '\\'
                ? character
                : '_');
        }

        var fallback = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(fallback) ? "download.bin" : fallback;
    }

    private static string EscapeHeaderQuotedString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private sealed record PasskeyEnrollmentOptionsRequest(string? FriendlyName, Guid? TargetUserId);

    private sealed record PasskeyLoginOptionsRequest;

    private sealed record EmailMfaStartRequest(string? Email, string? ReturnUrl);

    private sealed record EmailMfaCompleteRequest(string? Email, string? Code, string? ReturnUrl);

    private sealed class ActionProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static string NormalizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        if (!trimmed.StartsWith("/", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("/\\", StringComparison.Ordinal))
        {
            return "/";
        }

        return trimmed;
    }
}
