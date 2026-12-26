// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RemoteDesktop;
using LinuxMadeSane.Infrastructure.Services.RemoteDesktop;
namespace LinuxMadeSane.Web.Services.RemoteDesktop;

public sealed class RemoteDesktopBridge(IServiceScopeFactory scopes, RemoteDesktopStorageSettings paths,
    RemoteDesktopSessionRegistry sessions, RemoteDesktopTrustedAccess trusted,
    ILogger<RemoteDesktopBridge> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1,1);
    private WebApplication? listener;
    private string key = "";
    public string SocketPath => Path.Combine(paths.RuntimeDirectory, "bridge.sock");
    internal string ServiceKey => key;
    public async Task EnsureListeningAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (listener is not null) return;
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("The remote desktop engine is installed on the Linux LMS host.");
            Directory.CreateDirectory(paths.ConfigurationDirectory); Directory.CreateDirectory(paths.RuntimeDirectory);
            File.SetUnixFileMode(paths.RuntimeDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var metadata = Path.Combine(paths.ConfigurationDirectory, "bridge.json");
            using var scope = scopes.CreateScope(); var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            var reference = File.Exists(metadata) ? JsonSerializer.Deserialize<BridgeMetadata>(await File.ReadAllTextAsync(metadata, token))?.SecretReference : null;
            key = !string.IsNullOrWhiteSpace(reference) ? await secrets.ResolveSecretAsync(reference, token) ?? "" : "";
            if (key.Length == 0)
            {
                key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                reference = await secrets.StoreSecretAsync(key, "Guacamole internal bridge service", token);
                await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(new BridgeMetadata(reference, "1.6.0")), token);
            }
            if (File.Exists(SocketPath)) File.Delete(SocketPath);
            var builder = WebApplication.CreateSlimBuilder();
            // No TCP listener, public route, separate login or identity store.
            builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(o => { o.ListenUnixSocket(SocketPath); o.Limits.MaxRequestBodySize = 4096; });
            var app = builder.Build();
            app.MapPost("/redeem", context => HandleAsync(context, redeem: true));
            app.MapPost("/validate", context => HandleAsync(context, redeem: false));
            await app.StartAsync(token);
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            listener = app;
        }
        finally { gate.Release(); }
    }
    private async Task HandleAsync(HttpContext context, bool redeem)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var expected = Encoding.UTF8.GetBytes("Bearer " + key); var supplied = Encoding.UTF8.GetBytes(authorization);
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected)) { context.Response.StatusCode = 401; return; }
        try
        {
            var request = await context.Request.ReadFromJsonAsync<BridgeRequest>(context.RequestAborted) ?? throw new UnauthorizedAccessException();
            var session = redeem ? sessions.Consume(request.Grant ?? "", request.UserId, request.ConnectionId, request.SessionId) : sessions.Get(request.SessionId);
            using var scope = scopes.CreateScope();
            if (session is null || !await scope.ServiceProvider.GetRequiredService<RemoteDesktopAuthorizer>().ValidAsync(session, context.RequestAborted)) throw new UnauthorizedAccessException();
            object response;
            if (!redeem) response = new { valid = true };
            else
            {
                var connection = session.Connection;
                var target = session.ManagedTransport is { } managed
                    ? System.Net.IPAddress.Parse(managed.Hostname)
                    : await RemoteDesktopConnections.ResolveTargetAsync(connection.Hostname, context.RequestAborted);
                // The published connection names the dedicated credential. Workspace
                // viewers never become credential-store principals.
                var credentialOwner = session.WorkspaceSessionId.HasValue || session.ApplicationOnly
                    ? connection.OwnerUserId : session.UserId;
                using var access = trusted.Enter(credentialOwner);
                var temporary = session.ManagedTransport?.ShareLease;
                var credential = temporary is null
                    ? await scope.ServiceProvider.GetRequiredService<ISavedConnectionCredentialService>().ResolveAsync(credentialOwner, connection.CredentialId, context.RequestAborted) ?? throw new UnauthorizedAccessException()
                    : new LinuxMadeSane.Application.Contracts.SavedConnectionCredential(
                        new(Guid.Empty, "Active desktop share", RemoteDesktopConnections.CredentialKind(connection.Protocol), connection.Hostname, 0,
                            temporary.Username, "", "", true, false, false, DateTimeOffset.UtcNow), temporary.Password, "", "");
                if (credential.Summary.Kind != RemoteDesktopConnections.CredentialKind(connection.Protocol) || string.IsNullOrEmpty(credential.Password)) throw new UnauthorizedAccessException();
                if (RemoteDesktopConnections.RequiresAppleAuth(connection) && session.ManagedTransport?.RequiresAppleAuth != true)
                    throw new UnauthorizedAccessException();
                var transportConnection = session.ApplicationOnly
                    ? connection with { Options = connection.Options with { Clipboard = false, Drive = false, Audio = true } }
                    : connection;
                var parameters = BuildParameters(transportConnection, session.Id, target.ToString(), credential);
                if (session.ManagedTransport is { } transport)
                {
                    parameters["port"] = transport.Port.ToString();
                    // This private relay carries remote traffic inside the authenticated SSH channel.
                    if (connection.Protocol == RemoteDesktopProtocol.Rdp)
                    { parameters["security"] = "nla"; parameters["ignore-cert"] = "true"; }
                }
                var label = "Workspace user";
                if (session.WorkspaceSessionId is null)
                {
                    var user = session.UserId == Guid.Empty ? null : await scope.ServiceProvider.GetRequiredService<ISecurityUserStore>().GetAsync(session.UserId, context.RequestAborted) ?? throw new UnauthorizedAccessException();
                    label = user?.Email ?? "Trusted LMS administrator";
                }
                if (session.WorkspaceSessionId.HasValue) logger.LogInformation("Workspace viewer {User} opened desktop {Connection} in session {Session}", session.UserId, connection.Id, session.Id);
                response = new { protocol = connection.Protocol == RemoteDesktopProtocol.Rdp ? "rdp" : "vnc", parameters, userLabel = label };
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
            context.Response.ContentType = "application/json"; context.Response.ContentLength = bytes.Length;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or JsonException or System.Net.Sockets.SocketException)
        {
            // Never log exception bodies: backend failures could include protocol data.
            logger.LogWarning("Remote desktop bridge request rejected ({FailureType}).", ex.GetType().Name);
            context.Response.StatusCode = 403;
        }
    }
    internal static Dictionary<string,string> BuildParameters(RemoteDesktopConnection c, Guid session, string target, LinuxMadeSane.Application.Contracts.SavedConnectionCredential credential)
    {
        string Flag(bool flag) => flag ? "true" : "false";
        var o = c.Options;
        var p = new Dictionary<string,string> { ["hostname"] = target, ["port"] = c.Port.ToString(), ["password"] = credential.Password,
            ["color-depth"] = o.ColourDepth.ToString(), ["disable-copy"] = Flag(!o.Clipboard), ["disable-paste"] = Flag(!o.Clipboard || o.ReadOnly) };
        if (c.Protocol == RemoteDesktopProtocol.Rdp)
        {
            p["username"] = credential.Summary.Username; p["domain"] = credential.Summary.Domain;
            p["security"] = o.SecurityMode; p["ignore-cert"] = Flag(o.AcceptUntrustedCertificate);
            p["width"] = o.Width.ToString(); p["height"] = o.Height.ToString(); p["resize-method"] = o.ResizeMethod;
            p["disable-audio"] = Flag(!o.Audio); p["enable-drive"] = Flag(o.Drive);
            if (o.Drive) { p["drive-path"] = "/tmp/lms-rd/" + session.ToString("N"); p["create-drive-path"] = "true"; p["drive-name"] = "LMS temporary files"; }
        }
        else
        {
            RemoteDesktopConnections.RequireAppleUsername(c, credential.Summary.Username);
            if (!string.IsNullOrWhiteSpace(credential.Summary.Username)) p["username"] = credential.Summary.Username;
            if (RemoteDesktopConnections.RequiresAppleAuth(c)) AppleScreenSharing.ValidateCredential(credential.Summary.Username, credential.Password);
            p["read-only"] = Flag(o.ReadOnly);
            p["force-lossless"] = Flag(o.VncLossless);
            // Leave stock negotiation untouched unless a compatibility option was selected.
            if (o.VncEncoding != "auto" || !o.VncCopyRect)
            {
                var encodings = o.VncEncoding switch
                {
                    "zrle" => "zrle hextile raw",
                    "hextile" => "hextile raw",
                    "raw" => "raw",
                    _ => "zrle ultra hextile zlib corre rre raw"
                };
                p["encodings"] = (o.VncCopyRect ? "copyrect " : "") + encodings;
            }
            // Share the existing console resolution. Some VNC servers never
            // acknowledge a client resize; libvncclient then suppresses further
            // framebuffer requests, leaving input live but the display frozen.
            p["disable-display-resize"] = "true";
        }
        return p;
    }
    public async ValueTask DisposeAsync() { if (listener is not null) { await listener.StopAsync(); await listener.DisposeAsync(); } gate.Dispose(); }
    private sealed record BridgeMetadata(string SecretReference, string Version);
    private sealed record BridgeRequest(Guid SessionId, Guid UserId, Guid ConnectionId, string? Grant);
}
