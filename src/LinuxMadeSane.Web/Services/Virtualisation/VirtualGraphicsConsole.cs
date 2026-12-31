// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public static class VirtualGraphicsConsole
{
    internal sealed record Display(Guid Actor, string? Peer, string Host, Guid Connection, DateTimeOffset Deadline)
    {
        internal int Instance { get; set; }
        internal bool Matches(HttpContext context) =>
            Connection != Guid.Empty && DateTimeOffset.UtcNow < Deadline && Viewer(context) == Actor &&
            Peer == context.Connection.RemoteIpAddress?.ToString() && Host == context.Request.Host.Value &&
            Guid.TryParseExact(context.Request.Headers["X-LMS-Display"], "D", out var id) && id == Connection;
    }
    private static readonly ConcurrentDictionary<Guid, Display> Open = new();

    public static void MapVirtualGraphicsConsole(this WebApplication app)
    {
        app.MapMethods("/api/virtualisation/{guest:guid}/graphics", ["GET", "CONNECT"], Stream);
        app.MapPost("/api/virtualisation/{guest:guid}/graphics/force-stop", ForceStop);
        app.MapPost("/api/virtualisation/{guest:guid}/graphics/reset", Reset);
        app.MapPost("/api/virtualisation/{guest:guid}/graphics/eject", Eject);
    }

    private static Task<IResult> ForceStop(HttpContext context, Guid guest, IAntiforgery csrf,
        VirtualOperations operations, CancellationToken token) =>
        Control(context, guest, csrf, operations, GuestAction.ForceStop, token);

    private static Task<IResult> Reset(HttpContext context, Guid guest, IAntiforgery csrf,
        VirtualOperations operations, CancellationToken token) =>
        Control(context, guest, csrf, operations, GuestAction.Reset, token);

    private static Task<IResult> Eject(HttpContext context, Guid guest, IAntiforgery csrf,
        VirtualOperations operations, CancellationToken token) =>
        Control(context, guest, csrf, operations, GuestAction.Eject, token);

    private static async Task<IResult> Control(HttpContext context, Guid guest, IAntiforgery csrf, VirtualOperations operations,
        GuestAction action, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Open.TryGetValue(guest, out var display) || !display.Matches(context)) return Results.StatusCode(403);
        try
        {
            await csrf.ValidateRequestAsync(context);
            if (context.RequestServices.GetRequiredService<AuthenticationStateProvider>() is IHostEnvironmentAuthenticationStateProvider state)
                state.SetAuthenticationState(Task.FromResult(new AuthenticationState(context.User)));
            var review = await operations.ReviewAsync(new GuestRequest(guest, action) { Instance = display.Instance }, token);
            if (!Open.TryGetValue(guest, out var current) || !ReferenceEquals(current, display) || !display.Matches(context))
                return Results.StatusCode(403);
            await operations.ConfirmAsync(review.Id, token);
            if (action == GuestAction.Eject)
            {
                for (int i = 0; i < 15; i++)
                {
                    await Task.Delay(300, token);
                    if (!display.Matches(context) || !Open.TryGetValue(guest, out current) || !ReferenceEquals(current, display))
                        return Results.StatusCode(403);
                    var job = (await operations.HistoryAsync(token)).FirstOrDefault(j => j.Id == review.Id);
                    if (job?.Status == "Completed") return Results.NoContent();
                    if (job?.Status == "Failed") return Results.Conflict();
                }
            }
            return Results.Accepted();
        }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
        catch (InvalidOperationException) { return Results.Conflict(); }
    }

    internal static bool SameOrigin(HttpContext context) =>
        context.Request.IsHttps && context.Request.Host.HasValue &&
        context.Request.Headers.Origin.ToString().Equals($"https://{context.Request.Host}", StringComparison.OrdinalIgnoreCase) &&
        context.Request.Headers["Sec-Fetch-Site"] != "cross-site" &&
        !ManagementAccess.Delegated(context) && !ManagementAccess.ExplicitSession(context);

    internal static string? PrivateDisplay(Guid guest, string xml)
    {
        var domain = InventoryReader.Xml(xml);
        if (guest == Guid.Empty || domain?.Name != "domain" ||
            !Guid.TryParse(domain.Element("uuid")?.Value, out var id) || id != guest ||
            !int.TryParse(domain.Attribute("id")?.Value, out var number) || number < 1 ||
            domain.Element("metadata")?.Element(System.Xml.Linq.XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) == null ||
            domain.Element("name")?.Value is not string name || !Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,62}\z"))
            return null;

        var displays = domain.Element("devices")?.Elements("graphics").ToArray();
        if (displays is not [var display] || (string?)display.Attribute("type") != "vnc" ||
            display.Attribute("port") != null || display.Attribute("listen") != null ||
            display.Elements("listen").ToArray() is not [var listener] || (string?)listener.Attribute("type") != "socket")
            return null;
        // libvirt shortens long domain names to 20 ASCII characters for runtime paths.
        var socket = $"/var/lib/libvirt/qemu/domain-{number}-{name[..Math.Min(20, name.Length)]}/vnc.sock";
        return (string?)display.Attribute("socket") == socket && (string?)listener.Attribute("socket") == socket ? socket : null;
    }

    internal static ProcessStartInfo Connector(string socket, bool useSocat)
    {
        // Never open a caller-supplied port or run the relay as root.
        var info = new ProcessStartInfo("/usr/bin/sudo")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = "/", UseShellExecute = false
        };
        // Only the exact path checked by PrivateDisplay may enter socat's address syntax.
        if (!Regex.IsMatch(socket, @"\A/var/lib/libvirt/qemu/domain-[1-9][0-9]*-[a-zA-Z0-9][a-zA-Z0-9_.-]{0,19}/vnc\.sock\z"))
            throw new ArgumentException("Invalid guest display path.", nameof(socket));
        string[] transport = useSocat
            ? ["/usr/bin/socat", "STDIO", "UNIX-CONNECT:" + socket]
            : ["/usr/bin/nc.openbsd", "-N", "-U", socket];
        foreach (var arg in new[] { "-n", "-u", "libvirt-qemu", "--" }.Concat(transport))
            info.ArgumentList.Add(arg);
        return info;
    }

    internal static Guid? Viewer(HttpContext context)
    {
        if (!SameOrigin(context)) return null;
        if (context.User.Identity?.IsAuthenticated == true) return ManagementAccess.UserId(context.User);
        return ManagementAccess.TrustedLan(context) && context.Connection.RemoteIpAddress != null ? Guid.Empty : null;
    }

    private static async Task Stream(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.WebSockets.IsWebSocketRequest
            || !Guid.TryParse(context.Request.RouteValues["guest"]?.ToString(), out var guest)
            || Viewer(context) is not Guid actor)
        {
            context.Response.StatusCode = 403;
            return;
        }
        var services = context.RequestServices;
        var policy = services.GetRequiredService<TrustedNetworkAccessTrialService>();
        var revision = policy.PolicyRevision;
        var peer = context.Connection.RemoteIpAddress?.ToString();
        var host = context.Request.Host.Host;
        DateTimeOffset updated = default;
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        if (actor != Guid.Empty)
        {
            var auth = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (!auth.Succeeded || ManagementAccess.UserId(auth.Principal) != actor ||
                auth.Properties?.IssuedUtc is not { } issued || auth.Properties.ExpiresUtc is not { } expires ||
                await services.GetRequiredService<ISecurityUserStore>().GetAsync(actor, context.RequestAborted) is not { IsEnabled: true } user)
            {
                context.Response.StatusCode = 401;
                return;
            }
            updated = user.UpdatedAtUtc;
            var maximum = issued.AddMinutes(SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(user.SessionLifetimeMinutes));
            deadline = new[] { maximum, expires, deadline }.Min();
        }
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) { context.Response.StatusCode = 401; return; }
        // Older viewers may still display the screen, but cannot issue a hard reset.
        Guid.TryParseExact(context.Request.Query["connection"], "D", out var connection);
        var display = new Display(actor, peer, context.Request.Host.Value, connection, deadline);
        if (!Open.TryAdd(guest, display)) { context.Response.StatusCode = 409; return; }
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("VirtualGraphicsConsole");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lifetime.CancelAfter(remaining);
        var token = lifetime.Token;
        try
        {
            var runner = services.GetRequiredService<ILinuxCommandRunner>();
            var result = await runner.RunAsync(new LinuxCommandRequest("virsh",
                ["--readonly", "--connect", "qemu:///system", "dumpxml", guest.ToString("D")],
                true, TimeSpan.FromSeconds(5), "Check guest display") { OutputTailCharacters = 256 * 1024 }, false, token);
            // Recent Ubuntu releases may confine netcat away from libvirt's private mount namespace.
            var useSocat = File.Exists("/usr/bin/socat");
            if (result.ExitCode != 0 || result.StreamingOutputTruncated ||
                PrivateDisplay(guest, result.StandardOutput) is not string socket ||
                (!useSocat && !File.Exists("/usr/bin/nc.openbsd")) || !await Valid())
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (int.TryParse((string?)InventoryReader.Xml(result.StandardOutput)?.Attribute("id"), out var instance))
                display.Instance = instance;
            using var browser = await context.WebSockets.AcceptWebSocketAsync();
            using var relay = Process.Start(Connector(socket, useSocat)) ?? throw new InvalidOperationException();
            log.LogInformation("Graphics console opened by {Actor} on guest {Guest}", actor, guest);
            var tasks = new[] { Upload(browser, relay.StandardInput.BaseStream, token),
                Download(browser, relay.StandardOutput.BaseStream, token), Monitor() };
            try { await Task.WhenAny(tasks); }
            finally
            {
                lifetime.Cancel();
                browser.Abort();
                relay.StandardInput.Close();
                log.LogInformation("Graphics console closed for {Actor} on guest {Guest}", actor, guest);
                await Task.WhenAll(tasks);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = 503;
        }
        finally { Open.TryRemove(guest, out _); }

        async Task<bool> Valid()
        {
            await using var scope = services.CreateAsyncScope();
            return policy.PolicyRevision == revision && await RemoteDesktopAuthorizer.ValidViewerAsync(
                scope.ServiceProvider.GetRequiredService<ISecurityUserStore>(),
                scope.ServiceProvider.GetRequiredService<ITrustedNetworkAccessService>(), actor, updated, peer, host, token);
        }
        async Task Monitor()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(token))
                if (!await Valid()) return;
        }
    }

    internal static async Task Upload(WebSocket browser, Stream input, CancellationToken token)
    {
        var data = new byte[16384];
        while (true)
        {
            var part = await browser.ReceiveAsync(data.AsMemory(), token);
            if (part.MessageType != WebSocketMessageType.Binary) return;
            await input.WriteAsync(data.AsMemory(0, part.Count), token);
            await input.FlushAsync(token);
        }
    }

    internal static async Task Download(WebSocket browser, Stream output, CancellationToken token)
    {
        var data = new byte[16384];
        while (await output.ReadAsync(data.AsMemory(), token) is > 0 and var count)
            await browser.SendAsync(data.AsMemory(0, count), WebSocketMessageType.Binary, true, token);
    }
}
