// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Globalization;
using System.Text;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services;

// A local administrator reaches this socket through the registered SSH login.
// The site's HTTP listener never maps this operation.
internal sealed class CloudflareTokenInbox(IServiceScopeFactory scopes, ILogger<CloudflareTokenInbox> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        const string runtime = "/run/linuxmadesane";
        if (!OperatingSystem.IsLinux() || !string.Equals(Environment.GetEnvironmentVariable("RUNTIME_DIRECTORY"), runtime, StringComparison.Ordinal)) return;
        try
        {
            var directory = Path.GetDirectoryName(CloudflareTokenSshSender.SocketPath)!;
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(directory, mode);
            if (new DirectoryInfo(directory).LinkTarget is not null || File.GetUnixFileMode(directory) != mode)
                throw new IOException("The Edge Gateway token socket requires a private directory.");
            await using var app = Build(scopes, CloudflareTokenSshSender.SocketPath);
            await app.StartAsync(stoppingToken);
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            finally { await app.StopAsync(CancellationToken.None); }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning("Edge Gateway token receiving is unavailable ({ErrorType}).", ex.GetType().Name); }
    }

    internal static WebApplication Build(IServiceScopeFactory scopes, string socketPath)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = 4096;
            server.ListenUnixSocket(socketPath);
        });
        var app = builder.Build();
        app.MapPost("/ssh-browser-launch", async (HttpContext context) =>
        {
            var result = await SshBrowserLaunch.IssueAsync(scopes, context);
            await result.ExecuteAsync(context);
        });
        app.MapPost("/management-registration", async (HttpContext context) =>
        {
            if (context.Connection.LocalIpAddress != null || context.Request.ContentLength is null or <= 0 or > 2048) return Results.BadRequest();
            var request = await context.Request.ReadFromJsonAsync<ManagementMigrationRequest>(context.RequestAborted);
            if (request?.Fingerprint is not { Length: 64 } || !request.Fingerprint.All(char.IsAsciiHexDigit)) return Results.BadRequest();
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var routes = await services.GetRequiredService<LinuxMadeSane.Application.Interfaces.IEdgeGatewayService>().ListRoutesAsync(context.RequestAborted);
            var hostname = DirectLmsConnect.SelectHost(routes, services.GetRequiredService<LinuxMadeSane.Application.Contracts.EdgeGateway.EdgeGatewayOptions>().LmsForwardAuthPort,
                services.GetRequiredService<IConfiguration>()["DirectConnect:PreferredHostname"]);
            if (hostname == null) return Results.Conflict();
            var reg = await services.GetRequiredService<LmsManagementLinks>().CreateIncomingAsync("https://" + hostname, request.Name, request.Fingerprint, context.RequestAborted);
            services.GetRequiredService<ILogger<LmsManagementLinks>>().LogInformation("Local administrator approved LMS management peer {Peer}", reg.Id);
            return Results.Json(reg);
        });
        app.MapPost("/share-created-account", async (HttpContext context) =>
        {
            var result = await RegisteredAccountPairing.ShareCreatedAsync(scopes, context);
            await result.ExecuteAsync(context);
        });
        app.MapPost("/account-link", async (HttpContext context) =>
        {
            var result = await HostAccountLinks.ReceiveAsync(scopes, context);
            await result.ExecuteAsync(context);
        });
        app.MapPost("/token", async (HttpContext context) =>
        {
            if (context.Connection.LocalIpAddress is not null) return Results.StatusCode(403);
            if (context.Request.ContentLength is null or <= 0 or > 4096) return Results.BadRequest();
            try
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var value = await reader.ReadToEndAsync(context.RequestAborted);
                var outcome = await CloudflareTokenTransfer.SaveReceivedAsync(scopes, value, context.RequestAborted,
                    confirmed: context.Request.Query["replace"] == "confirmed");
                return Results.StatusCode(outcome switch
                {
                    CloudflareTokenAcceptance.Saved => 201,
                    CloudflareTokenAcceptance.Unchanged => 200,
                    CloudflareTokenAcceptance.Malformed => 400,
                    CloudflareTokenAcceptance.Incompatible => 409,
                    CloudflareTokenAcceptance.NoZones => 412,
                    CloudflareTokenAcceptance.NeedsConfirmation => 428,
                    _ => 500
                });
            }
            // Return only the numeric upstream status. Provider text can include request data.
            catch (CloudflareApiException ex) { return Results.Text(ex.StatusCode.ToString(CultureInfo.InvariantCulture), statusCode: 502); }
            catch (HttpRequestException) { return Results.StatusCode(503); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(504); }
            catch (Exception) { return Results.StatusCode(500); }
        });
        return app;
    }
}
