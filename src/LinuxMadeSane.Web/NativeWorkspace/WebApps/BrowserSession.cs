// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using LinuxMadeSane.NativeWorkspace;
using Microsoft.Playwright;
using Input = LinuxMadeSane.Web.NativeWorkspace.WebWindow.Input;

namespace LinuxMadeSane.Web.NativeWorkspace;

// One private browser per Workspace session. Only the display and input loops
// belong to the viewer WebSocket. A detached page has no access to its old viewer.
internal sealed class BrowserSession(string? fixtureExecutable) : IAsyncDisposable
{
    private readonly CancellationTokenSource dead = new();
    private readonly TaskCompletionSource<WebOrigin> liveUpdates = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAsyncDisposable? isolation;
    private IPlaywright? driver;
    private IBrowser? browser;
    private IPage? page;
    private int blocked, historyChanged;
    internal bool Alive => browser?.IsConnected == true && page is { IsClosed: false } && !dead.IsCancellationRequested;

    private async Task StartAsync(WebPublication app, int[] reservedPorts, int width, int height, Func<Task> onPull, CancellationToken token)
    {
        var executable = fixtureExecutable;
        if (executable == null)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            var sandbox = new BrowserSandbox();
            isolation = sandbox;
            await sandbox.PrepareAsync(app, onPull, token);
            executable = sandbox.Executable;
        }
        driver = await Playwright.CreateAsync();
        token.ThrowIfCancellationRequested();
        browser = await driver.Chromium.LaunchAsync(new()
        {
            // Keep Chromium's own scrollbars, including those in nested panels.
            IgnoreDefaultArgs = ["--hide-scrollbars"],
            ChromiumSandbox = true, ExecutablePath = executable, Headless = true, Timeout = 20000,
            Args = WebWindow.NetworkOptions(app, isolated: isolation != null)
        });
        token.ThrowIfCancellationRequested();
        browser.Disconnected += (_, _) => dead.Cancel();
        var context = await browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            AcceptDownloads = false, ServiceWorkers = ServiceWorkerPolicy.Block,
            Permissions = [], BypassCSP = false, IgnoreHTTPSErrors = false
        });
        page = await context.NewPageAsync();
        page.SetDefaultTimeout(8000);
        page.Crash += (_, _) => dead.Cancel();
        page.Close += (_, _) => dead.Cancel();
        context.Page += (_, extra) =>
        {
            if (extra == page) return;
            Interlocked.Exchange(ref blocked, 1);
            _ = ClosePopupAsync(extra);
        };
        // EventSource may be requested directly or redirected below RouteAsync.
        // Observe the first eligible origin without probing it or changing the live allowlist.
        void Observe(Uri target)
        {
            if (!liveUpdates.Task.IsCompleted && app.EventService(target, reservedPorts) is { } service)
                liveUpdates.TrySetResult(service);
        }
        page.Response += (_, reply) =>
        {
            if (reply.Status is 301 or 302 or 303 or 307 or 308 && reply.Request.ResourceType == "eventsource" &&
                reply.Headers.TryGetValue("location", out var location) &&
                Uri.TryCreate(reply.Url, UriKind.Absolute, out var source) && app.Origin.Allows(source) &&
                Uri.TryCreate(source, location, out var destination)) Observe(destination);
        };
        await context.RouteAsync("**/*", route =>
        {
            if (Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var url) && app.Allows(url))
                return route.ContinueAsync();
            if (url != null && route.Request.ResourceType == "eventsource") Observe(url);
            Interlocked.Exchange(ref blocked, 1);
            return route.AbortAsync();
        });
        // Leave in-app WebSockets in Chromium so their normal cookie and origin checks apply.
        page.FrameNavigated += (_, frame) =>
        {
            if (frame != page.MainFrame) return;
            if (!Uri.TryCreate(frame.Url, UriKind.Absolute, out var u) || !app.Allows(u)) dead.Cancel();
            else Interlocked.Exchange(ref historyChanged, 1);
        };
        page.FileChooser += (_, _) => Interlocked.Exchange(ref blocked, 1);
    }

    internal async Task<bool> RunAsync(WebPublication app, WebSocket socket, int[] reservedPorts,
        Func<WebOrigin, CancellationToken, Task<string?>> offerService, CancellationToken token)
    {
        if (page == null && OperatingSystem.IsLinux() && File.Exists("/proc/meminfo") &&
            long.TryParse((await File.ReadAllLinesAsync("/proc/meminfo", token)).FirstOrDefault(s => s.StartsWith("MemAvailable:"))?
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out var kb) && kb < 768 * 1024)
        {
            await Wire.Send(socket, new { error = "Not enough free memory for another web app." }, token);
            return false;
        }

        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(8));
        var viewport = await Wire.Read<Input>(socket, handshake.Token);
        if (viewport.Kind != "size") return false;
        var (width, height) = WebWindow.Viewport(viewport.X, viewport.Y);
        var resuming = page != null;
        if (!resuming)
        {
            try
            {
                await StartAsync(app, reservedPorts, width, height,
                    () => Wire.Send(socket, new { navigation = "Opening web app… Downloading the isolated browser for first use." }, token), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                await Wire.Send(socket, new { error = "Could not start the isolated browser. Check Docker and access to the browser image." }, token);
                return false;
            }
        }
        if (page == null || !Alive) return false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, dead.Token);
        stop.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = stop.Token;
        Interlocked.Exchange(ref historyChanged, 1);
        // Resize the content surface, not Chromium's outer window. The latter can include
        // browser chrome and minimum window sizes, leaving a stale or cropped screencast.
        // This session uses the existing private Playwright pipe. No client commands pass through.
        var display = await page.Context.NewCDPSessionAsync(page);
        Task SetDisplayAsync() => display.SendAsync("Emulation.setDeviceMetricsOverride", new()
        {
            ["width"] = width, ["height"] = height,
            ["screenWidth"] = width, ["screenHeight"] = height,
            ["deviceScaleFactor"] = 1, ["mobile"] = false
        });
        await SetDisplayAsync();
        // The .NET screencast callback in the pinned SDK stalls after five frames.
        // Acknowledge every frame through the same private page session, even if superseded.
        async Task AcknowledgeAsync(JsonElement frame)
        {
            try
            {
                await display.SendAsync("Page.screencastFrameAck", new() { ["sessionId"] = frame.GetProperty("sessionId").GetInt32() });
            }
            catch (PlaywrightException) when (ct.IsCancellationRequested || page.IsClosed) { }
        }
        var frames = Channel.CreateBounded<JsonElement>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest },
            dropped => _ = AcknowledgeAsync(dropped));
        display.Event("Page.screencastFrame").OnEvent += (_, message) =>
        {
            if (message is { } frame) frames.Writer.TryWrite(frame.Clone());
        };
        Task StartFramesAsync() => display.SendAsync("Page.startScreencast", new()
        {
            ["format"] = "jpeg", ["quality"] = 85, ["maxWidth"] = 1920, ["maxHeight"] = 1080,
            ["maxFramesInFlight"] = 2
        });
        await StartFramesAsync();
        if (!resuming)
        {
            IResponse? response;
            try
            {
                response = await page.GotoAsync(app.Url, new() { WaitUntil = WaitUntilState.Commit, Timeout = 16000 });
            }
            catch (PlaywrightException e) when (!token.IsCancellationRequested)
            {
                var message = e.Message.Contains("ERR_CERT_", StringComparison.Ordinal)
                    ? "LMS could not verify the site's TLS certificate. Check its hostname and certificate chain."
                    : "The web app did not open. Check the service and any redirects to other addresses.";
                await Wire.Send(socket, new { error = message }, token);
                return false;
            }
            if (response == null || !app.Allows(new Uri(response.Url))) return false;
        }

        // The frame pump and the input loop can both report state. Only one write may
        // be in flight on the socket, and navigation replies must never drop with a frame.
        using var writer = new SemaphoreSlim(1, 1);
        async Task SendAsync(object message)
        {
            await writer.WaitAsync(ct);
            try
            {
                if (message is byte[] jpeg)
                    await socket.SendAsync(jpeg.AsMemory(), WebSocketMessageType.Binary, true, ct);
                else
                    await Wire.Send(socket, message, ct);
            }
            finally { writer.Release(); }
        }

        async Task<(bool Back, bool Forward)> AvailableHistoryAsync()
        {
            // The initial about:blank is not an app destination. Send only availability,
            // never the history entries, page titles or private URLs.
            if (await display.SendAsync("Page.getNavigationHistory") is not { } history) return default;
            var index = history.GetProperty("currentIndex").GetInt32();
            var entries = history.GetProperty("entries");
            bool Allowed(int i) => i >= 0 && i < entries.GetArrayLength() &&
                Uri.TryCreate(entries[i].GetProperty("url").GetString(), UriKind.Absolute, out var uri) && app.Allows(uri);
            return (Allowed(index - 1), Allowed(index + 1));
        }

        async Task NavigateAsync(string command)
        {
            try
            {
                if (command != "reload")
                {
                    var history = await AvailableHistoryAsync();
                    if (command == "back" ? !history.Back : !history.Forward)
                    {
                        await SendAsync(new { navigation = command == "back" ? "No previous page" : "No next page" });
                        return;
                    }
                }
                _ = command switch
                {
                    "back" => await page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit }),
                    "forward" => await page.GoForwardAsync(new() { WaitUntil = WaitUntilState.Commit }),
                    _ => await page.ReloadAsync(new() { WaitUntil = WaitUntilState.Commit })
                };
                await SendAsync(new { navigation = command == "reload" ? "Reloaded" : "Private session" });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is PlaywrightException or TimeoutException)
            {
                await SendAsync(new { navigation = "Page navigation failed. Check the service and try again." });
            }
        }

        // Retain the newest image while waiting for the viewer. A completed
        // WebSocket write alone only means the OS accepted the bytes.
        const int maxOutstanding = 2;
        using var frameSlots = new SemaphoreSlim(maxOutstanding, maxOutstanding);
        long activeUntil = 0;
        async Task Show()
        {
            string? shown = null;
            var slotHeld = false;
            long lastSent = 0;
            while (!ct.IsCancellationRequested)
            {
                if (viewport.FrameAck && !slotHeld)
                {
                    await frameSlots.WaitAsync(ct);
                    slotHeld = true;
                }
                // Throttle passive animation, but let scrolling and dragging run
                // at up to 30 fps. Never sleep after a frame while the page is idle.
                if (!await frames.Reader.WaitToReadAsync(ct)) return;
                var now = Environment.TickCount64;
                var delay = lastSent + (now < Volatile.Read(ref activeUntil) ? 33 : 80) - now;
                if (delay > 0) await Task.Delay((int)delay, ct);
                var frame = await frames.Reader.ReadAsync(ct);
                await AcknowledgeAsync(frame);
                var surface = frame.GetProperty("metadata");
                if (surface.GetProperty("deviceWidth").GetDouble() != width ||
                    surface.GetProperty("deviceHeight").GetDouble() != height) continue;
                if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var current) || !app.Allows(current)) continue;
                var origin = current.GetLeftPart(UriPartial.Authority);
                if (shown != origin)
                {
                    await SendAsync(new { origin });
                    shown = origin;
                }
                if (Interlocked.Exchange(ref historyChanged, 0) != 0)
                {
                    var history = await AvailableHistoryAsync();
                    await SendAsync(new { canBack = history.Back, canForward = history.Forward });
                }
                if (Interlocked.Exchange(ref blocked, 0) != 0)
                    await SendAsync(new { warning = "An outside address, pop-up or file picker was blocked." });
                var data = frame.GetProperty("data").GetBytesFromBase64();
                if (data.Length is 0 or > 3_000_000) continue;
                slotHeld = false;
                lastSent = Environment.TickCount64;
                await SendAsync(data);
            }
        }

        // Chromium waits for its compositor on wheel events. Read ahead so
        // successive deltas can be combined while it is handling the last one.
        var inputs = Channel.CreateBounded<Input>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
        async Task Receive()
        {
            long interval = Environment.TickCount64;
            var count = 0;
            while (!ct.IsCancellationRequested)
            {
                var input = await Wire.Read<Input>(socket, ct);
                if (input.Kind == "received" && viewport.FrameAck)
                {
                    if (frameSlots.CurrentCount == maxOutstanding) return;
                    frameSlots.Release();
                    continue; // Frames alone must not extend the idle timeout.
                }
                var now = Environment.TickCount64;
                if (now - interval >= 1000) { interval = now; count = 0; }
                if (++count > 240) return;
                if (count == 1) stop.CancelAfter(TimeSpan.FromMinutes(15));
                if (input.Kind is "scroll" or "down" or "up" or "touchStart" or "touchMove" or "touchEnd" or "press")
                    Volatile.Write(ref activeUntil, now + 350);
                await inputs.Writer.WriteAsync(input, ct);
            }
        }

        var touching = false;
        MouseButton? heldButton = null;
        var heldKeys = new HashSet<string>();
        var modifiers = 0;
        async Task ReleaseInputAsync()
        {
            if (heldButton is { } held) await page.Mouse.UpAsync(new() { Button = held });
            if (touching) await display.SendAsync("Input.dispatchTouchEvent", new() { ["type"] = "touchCancel", ["touchPoints"] = Array.Empty<object>() });
            foreach (var key in heldKeys) await page.Keyboard.UpAsync(key);
        }
        async Task Control()
        {
            while (!ct.IsCancellationRequested)
            {
                var input = await inputs.Reader.ReadAsync(ct);
                while (inputs.Reader.TryPeek(out var nextInput) && input.TryMerge(nextInput, out var merged))
                {
                    inputs.Reader.TryRead(out _);
                    input = merged;
                }
                if (heldButton != null && input.Kind == "move")
                    Volatile.Write(ref activeUntil, Environment.TickCount64 + 350);
                switch (input.Kind)
                {
                    case "size":
                        var next = WebWindow.Viewport(input.X, input.Y);
                        if (next == (width, height)) break;
                        // Chromium can keep emitting frames for the old surface after a resize.
                        // Reattach capture to the new viewport without replacing the tab or session.
                        await display.SendAsync("Page.stopScreencast");
                        (width, height) = next;
                        await SetDisplayAsync();
                        await StartFramesAsync();
                        break;
                    case "move" or "down" or "up":
                        await page.Mouse.MoveAsync(Math.Clamp(input.X, 0, width - 1), Math.Clamp(input.Y, 0, height - 1));
                        var button = input.Key == "right" ? MouseButton.Right : MouseButton.Left;
                        if (input.Kind != "move") heldButton = input.Kind == "down" ? button : null;
                        if (input.Kind == "down") await page.Mouse.DownAsync(new() { Button = button, ClickCount = input.Count == 2 ? 2 : 1 });
                        if (input.Kind == "up") await page.Mouse.UpAsync(new() { Button = button, ClickCount = input.Count == 2 ? 2 : 1 });
                        break;
                    case "touchStart" or "touchMove" or "touchEnd" or "touchCancel":
                        if ((input.Kind == "touchStart") == touching) break;
                        touching = input.Kind is "touchStart" or "touchMove";
                        await display.SendAsync("Input.dispatchTouchEvent", new()
                        {
                            ["type"] = input.Kind,
                            ["touchPoints"] = touching
                                ? new[] { new { x = Math.Clamp(input.X, 0, width - 1), y = Math.Clamp(input.Y, 0, height - 1) } }
                                : Array.Empty<object>()
                        });
                        break;
                    case "scroll":
                        var dx = Math.Clamp(input.X, -1800, 1800);
                        var dy = Math.Clamp(input.Y, -1800, 1800);
                        if (input.Left is int left && input.Top is int top)
                        {
                            // Hit-test the actual panel in one call. Moving the
                            // pointer first costs a second Chromium round trip.
                            await display.SendAsync("Input.dispatchMouseEvent", new()
                            {
                                ["type"] = "mouseWheel", ["x"] = Math.Clamp(left, 0, width - 1),
                                ["y"] = Math.Clamp(top, 0, height - 1), ["deltaX"] = dx, ["deltaY"] = dy,
                                ["modifiers"] = modifiers
                            });
                        }
                        else await page.Mouse.WheelAsync(dx, dy);
                        break;
                    case "text" when input.Key is { Length: > 0 and <= 1024 }: await page.Keyboard.InsertTextAsync(input.Key); break;
                    case "press" or "release" when WebWindow.SafeKey(input.Key):
                        var mask = input.Key switch { "Alt" => 1, "Control" => 2, "Shift" => 8, _ => 0 };
                        modifiers = input.Kind == "press" ? modifiers | mask : modifiers & ~mask;
                        if (input.Kind == "press")
                        {
                            heldKeys.Add(input.Key!);
                            await page.Keyboard.DownAsync(input.Key!);
                        }
                        else
                        {
                            heldKeys.Remove(input.Key!);
                            await page.Keyboard.UpAsync(input.Key!);
                        }
                        break;
                    case "back" or "forward" or "reload": await NavigateAsync(input.Kind); break;
                    default: return;
                }
            }
        }
        async Task NotifyAsync()
        {
            var service = await liveUpdates.Task.WaitAsync(ct);
            string? offer = null;
            try { offer = await offerService(service, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                // Fail closed if discovery is unavailable. Keep the rest of the app usable.
            }
            await SendAsync(new { liveUpdatesBlocked = true, service = offer == null ? null : service.Address, offer });
        }
        var notification = NotifyAsync();
        var loops = new[] { Show(), Receive(), Control() };
        var park = false;
        try
        {
            await Task.WhenAny(loops);
            // A normal browser close detaches the display. End session, malformed
            // input, timeouts and failed access checks must destroy the browser.
            park = !ct.IsCancellationRequested && socket.CloseStatus is
                WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable or WebSocketCloseStatus.Empty;
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(loops.Append(notification)); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or PlaywrightException or InvalidDataException or JsonException) { }
        }
        if (!park || !Alive) return false;
        await display.SendAsync("Page.stopScreencast");
        // Only release input that was held at detach, without generating extra keystrokes.
        await ReleaseInputAsync();
        await display.DetachAsync();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await dead.CancelAsync();
        try
        {
            if (browser != null) await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { }
        finally
        {
            try { driver?.Dispose(); }
            finally
            {
                if (isolation != null) await isolation.DisposeAsync();
                dead.Dispose();
            }
        }
    }

    private static async Task ClosePopupAsync(IPage page)
    {
        try { await page.CloseAsync(); } catch (PlaywrightException) { }
    }

}
