// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.RateLimiting;
using LinuxMadeSane.NativeWorkspace;

namespace LinuxMadeSane.Web.NativeWorkspace;

// The outer tab owns the authenticated Workspace socket. Never serve backend HTML,
// script, headers or cookies as an LMS response. Only the opaque child renders them.
internal sealed class WebProxyWindow
{
    internal static string ShellPolicy(HostString host) =>
        $"default-src 'none'; frame-src https://{host}/application-workspace/web/frame; script-src 'self'; style-src 'self'; connect-src wss://{host}; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    internal static IResult Frame(HttpContext c)
    {
        c.Response.Headers.ContentSecurityPolicy =
            "sandbox allow-scripts allow-forms; default-src 'none'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'; " +
            $"script-src 'unsafe-inline' blob: https://{c.Request.Host}/scripts/workspace-proxy-frame.js; " +
            "worker-src 'none'; connect-src blob: data:; style-src 'unsafe-inline' blob:; img-src data: blob:; font-src data: blob:; media-src blob:";
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content("<!doctype html><meta charset=utf-8><script src=/scripts/workspace-proxy-frame.js?v=1></script>", "text/html");
    }

    private sealed record Call(int Id, string Kind, string? Url, string? Method, Dictionary<string,string>? Headers,
        byte[]? Body, string[]? Protocols, bool Text);
    private sealed record Pending(CancellationTokenSource Stop, ClientWebSocket? Socket, Task Task);
    private const int MaxReply = 12 * 1024 * 1024;

    // One cookie jar and connection pool per explicitly approved destination per window.
    // No proxy environment, automatic redirects, client credentials or DNS re-resolution.
    private static HttpMessageInvoker Client(WebOrigin origin)
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(origin.Target), origin.Uri.Port);
        return new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(6),
            AutomaticDecompression = DecompressionMethods.All, MaxConnectionsPerServer = 8,
            MaxResponseHeadersLength = 32, ActivityHeadersPropagator = null,
            CookieContainer = new CookieContainer(64, 32, 4096),
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(endpoint, ct);
                    return new NetworkStream(socket, ownsSocket:true);
                }
                catch { socket.Dispose(); throw; }
            }
        });
    }

    internal static async Task RunAsync(WebPublication app, WebSocket wire, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var send = new SemaphoreSlim(1);
        using var rate = new FixedWindowRateLimiter(new() { PermitLimit = 240, Window = TimeSpan.FromSeconds(10) });
        var clients = app.Origins.ToDictionary(o => o, Client);
        var pending = new Dictionary<int, Pending>();
        var ct = lifetime.Token;
        async Task Reply(object packet)
        {
            await send.WaitAsync(ct);
            try { await Wire.Send(wire, packet, ct); }
            finally { send.Release(); }
        }
        async Task Serve(Call call, ClientWebSocket? ws, CancellationToken cancel)
        {
            var id = call.Id;
            try
            {
                if (call.Url is not { Length: <= 8192 } || !Uri.TryCreate(call.Url, UriKind.Absolute, out var uri) ||
                    clients.Keys.FirstOrDefault(o => o.Allows(uri)) is not { } target)
                {
                    await Reply(new { id, error = "The app requested a service outside its published addresses." });
                    return;
                }
                if (ws != null)
                {
                    if (uri.Scheme is not ("ws" or "wss")) throw new InvalidDataException();
                    ws.Options.SetRequestHeader("Origin", target.Address);
                    foreach (var protocol in call.Protocols ?? []) ws.Options.AddSubProtocol(protocol);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    await ws.ConnectAsync(uri, clients[target], deadline.Token);
                    await Reply(new { id, connected = true, protocol = ws.SubProtocol });
                    var buffer = new byte[64 * 1024];
                    while (ws.State == WebSocketState.Open)
                    {
                        var result = await ws.ReceiveAsync(buffer.AsMemory(), cancel);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        await Reply(new { id, data = Convert.ToBase64String(buffer, 0, result.Count),
                            text = result.MessageType == WebSocketMessageType.Text, last = result.EndOfMessage });
                    }
                    await Reply(new { id, closed = true });
                    return;
                }
                if (uri.Scheme is not ("http" or "https") ||
                    call.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "PATCH" or "OPTIONS"))
                    throw new InvalidDataException();

                using var request = new HttpRequestMessage(new HttpMethod(call.Method), uri);
                if (call.Body != null)
                {
                    if (call.Method is "GET" or "HEAD") throw new InvalidDataException();
                    request.Content = new ByteArrayContent(call.Body);
                }
                // Only app-supplied fields. Nothing from the enclosing LMS request crosses this boundary.
                foreach (var (key, value) in call.Headers ?? [])
                {
                    if (key.Length > 256 || value is not { Length: <= 8192 } || value.Any(char.IsControl)) throw new InvalidDataException();
                    switch (key.ToLowerInvariant())
                    {
                        case "content-type": request.Content?.Headers.Add(key, value); break;
                        case "accept": case "accept-language": case "range": case "authorization":
                        case "x-requested-with": case "x-csrf-token": case "x-xsrf-token": case "if-match":
                            request.Headers.Add(key, value); break;
                    }
                }
                if (call.Method is not ("GET" or "HEAD")) request.Headers.Add("Origin", target.Address);
                using var response = await clients[target].SendAsync(request, cancel);
                if (response.Content.Headers.ContentLength > MaxReply) throw new InvalidDataException();
                var redirect = response.Headers.Location;
                if (redirect != null && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (!Uri.TryCreate(uri, redirect, out var location) || !target.Allows(location) ||
                        location.Scheme != uri.Scheme) throw new InvalidDataException();
                    await Reply(new { id, status = (int)response.StatusCode, location = location.AbsoluteUri, done = true });
                    return;
                }
                var headers = response.Headers.Concat(response.Content.Headers)
                    .Where(h => h.Key.ToLowerInvariant() is "content-type" or "content-language" or "content-range" or "etag" or "last-modified")
                    .ToDictionary(h => h.Key, h => string.Join(", ", h.Value));
                await Reply(new { id, status = (int)response.StatusCode, headers });
                await using var stream = await response.Content.ReadAsStreamAsync(cancel);
                var bytes = new byte[48 * 1024];
                int length = 0, count;
                while ((count = await stream.ReadAsync(bytes, cancel)) != 0)
                {
                    if ((length += count) > MaxReply) throw new InvalidDataException();
                    await Reply(new { id, data = Convert.ToBase64String(bytes, 0, count) });
                }
                await Reply(new { id, done = true });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                await Reply(new { id, error = "This request could not be proxied. Check the app or use Compatibility Mode." });
            }
        }

        try
        {
            await Reply(new { entry = app.Url });
            while (!ct.IsCancellationRequested)
            {
                lifetime.CancelAfter(TimeSpan.FromMinutes(15));
                var call = await Wire.Read<Call>(wire, ct, 3_000_000);
                using var permit = rate.AttemptAcquire();
                if (call.Id <= 0 || !permit.IsAcquired || call.Body is { Length: > 2 * 1024 * 1024 } ||
                    call.Protocols is { Length: > 16 } || call.Protocols?.Any(p => p is not { Length: <= 256 }) == true ||
                    call.Headers is { Count: > 128 }) break;
                foreach (var (id, item) in pending.Where(pair => pair.Value.Task.IsCompleted).ToArray())
                {
                    pending.Remove(id);
                    item.Stop.Dispose();
                    item.Socket?.Dispose();
                    await item.Task;
                }
                if (call.Kind is "cancel" or "send")
                {
                    if (!pending.TryGetValue(call.Id, out var active)) continue;
                    if (call.Kind == "cancel") await active.Stop.CancelAsync();
                    else if (active.Socket is { State: WebSocketState.Open } ws && call.Body != null)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(8));
                        await ws.SendAsync(call.Body.AsMemory(), call.Text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, deadline.Token);
                    }
                    continue;
                }
                if (call.Kind is not ("http" or "socket") || pending.ContainsKey(call.Id)) break;
                if (pending.Count >= 16 || call.Kind == "socket" && pending.Values.Count(x => x.Socket != null) >= 3)
                {
                    await Reply(new { id = call.Id, error = "Too many simultaneous requests." });
                    continue;
                }
                var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var connection = call.Kind == "socket" ? new ClientWebSocket() : null;
                if (connection == null) stop.CancelAfter(TimeSpan.FromSeconds(45));
                pending.Add(call.Id, new(stop, connection, Serve(call, connection, stop.Token)));
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            foreach (var item in pending.Values) item.Socket?.Dispose();
            foreach (var client in clients.Values) client.Dispose();
            try { await Task.WhenAll(pending.Values.Select(p => p.Task)); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
            foreach (var item in pending.Values) item.Stop.Dispose();
        }
    }
}
