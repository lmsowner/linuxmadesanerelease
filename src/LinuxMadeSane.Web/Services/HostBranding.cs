// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using Microsoft.Data.Sqlite;

namespace LinuxMadeSane.Web.Services;

// Authentication pages must never wait for Portal. Keep the local selection
// independently so unassigning a licence restores the machine's own design.
public sealed class HostBranding : BackgroundService
{
    private readonly string path;
    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<HostBranding> log;
    private readonly SemaphoreSlim changes = new(1, 1);
    private volatile LoginBrand local = LoginBrand.Classic;
    private volatile PortalLoginBrand? remote;

    public HostBranding(IConfiguration config, IHostEnvironment environment, IServiceScopeFactory scopes, ILogger<HostBranding> log)
    {
        this.scopes = scopes;
        this.log = log;
        var db = new SqliteConnectionStringBuilder(config.GetConnectionString("LinuxMadeSane") ?? "Data Source=data/linuxmadesane.db");
        path = Path.GetFullPath(db.DataSource, environment.ContentRootPath) + ".login-style";
        try
        {
            if (File.Exists(path)) local = LoginBrand.Preset(File.ReadAllText(path).Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogWarning("Could not load the login design. Using LMS Classic.");
        }
    }

    public LoginBrand Local => local;
    public LoginBrand? Managed => remote is { } active && active.ExpiresUtc > DateTimeOffset.UtcNow ? active.Brand : null;
    public LoginBrand Current => Managed ?? local;

    public async Task SaveAsync(string id, ISavedCredentialAccessContext access, CancellationToken token = default)
    {
        if (await access.GetAuthenticatedUserIdAsync(token) is null) throw new UnauthorizedAccessException();
        var selected = LoginBrand.Preset(id);
        await changes.WaitAsync(token);
        try
        {
            if (Managed is not null) throw new InvalidOperationException("Your organisation manages the login design in Portal.");
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temporary, selected.Style, token);
                File.Move(temporary, path, overwrite: true);
                local = selected;
            }
            finally { File.Delete(temporary); }
        }
        finally { changes.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try { await RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogDebug("Portal login design refresh unavailable ({ErrorType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var registration = provider.GetRequiredService<PortalAddonBootstrapService>();
        var settings = await registration.StatusAsync(ct);
        if (settings is not { IsEnabled: true, PortalInstanceId: Guid instance, PortalOrganizationId: Guid org,
                PortalApiKeyId: not null, PortalApiSecretReference: not null } ||
            !Uri.TryCreate(settings.PortalBaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            origin.GetLeftPart(UriPartial.Authority) != registration.PortalUrl)
        {
            remote = null;
            return;
        }
        if (remote?.OrganisationId != org || remote?.InstanceId != instance) remote = null;
        var secret = await provider.GetRequiredService<ISecretStore>().ResolveSecretAsync(settings.PortalApiSecretReference, ct);
        if (string.IsNullOrEmpty(secret)) { remote = null; return; }
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("PortalActivation");
        client.MaxResponseContentBufferSize = 160 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/api/licenses/branding"));
        request.Headers.Add("X-LMS-Portal-Instance-Id", instance.ToString());
        request.Headers.Add("X-LMS-Portal-Api-Key-Id", settings.PortalApiKeyId);
        request.Headers.Add("X-LMS-Portal-Api-Secret", secret);
        using var response = await client.SendAsync(request, ct);
        if ((int)response.StatusCode is 204 or 401 or 403 or 404) { remote = null; return; }
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PortalLoginBrand>(ct);
        if (result?.InstanceId != instance || result.OrganisationId != org || result.Brand is null ||
            result.ExpiresUtc <= DateTimeOffset.UtcNow) { remote = null; return; }
        var current = await registration.StatusAsync(ct);
        if (current?.PortalInstanceId != instance || current.PortalOrganizationId != org ||
            !current.IsEnabled || current.PortalApiKeyId != settings.PortalApiKeyId) { remote = null; return; }
        var expiry = DateTimeOffset.UtcNow.AddMinutes(15);
        remote = result with { Brand = result.Brand.ValidateCustom(), ExpiresUtc = result.ExpiresUtc < expiry ? result.ExpiresUtc : expiry };
    }
}
