// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.

namespace LinuxMadeSane.Web.NativeWorkspace;

internal sealed class WebWindow
{
    // A separate, short-lived Chromium process per window. No shared browser profile,
    // debugging port, cookie forwarding or script execution on the LMS origin.
    // Only the disposable integration fixture injects a local executable.
    internal string? FixtureExecutable { get; init; }
    internal bool Installed => FixtureExecutable != null || OperatingSystem.IsLinux() && BrowserSandbox.Installed;
    internal BrowserSession CreateSession() => new(FixtureExecutable);

    internal static string[] NetworkOptions(WebPublication app, bool isolated = false)
    {
        // Chromium can follow redirects below Playwright's request interception layer.
        // Only exact approved hosts and ports can make a direct connection. Remove the
        // implicit localhost exception and make the default proxy unresolvable.
        var targets = app.Origins.Select(o => o.Uri).ToArray();
        var exceptions = string.Join(';', targets.Select(u => $"{u.Host}:{u.Port}"));
        // In Docker the only network interface is loopback. Each approved host:port
        // maps to its own local listener, preserving the original URL, Host and TLS.
        var pins = isolated
            ? targets.Select((u, i) => $"MAP {u.Host}:{u.Port} 127.0.0.1:{12000 + i}")
            : app.Origins.Select(o => $"MAP {o.Uri.Host} {(o.Target.Contains(':') ? $"[{o.Target}]" : o.Target)}").Distinct();
        return [
            "--proxy-server=http://blocked.invalid:1",
            "--proxy-bypass-list=<-loopback>;" + exceptions,
            "--host-resolver-rules=" + string.Join(", ", pins.Append("MAP * ~NOTFOUND")),
            "--disable-background-networking", "--disable-extensions", "--disable-quic",
            "--disable-dev-shm-usage", "--disable-sync", "--disable-breakpad",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            "--disable-features=WebUSB,WebBluetooth,WebHID,WebSerial,DirectSockets"
        ];
    }

    internal static (int Width, int Height) Viewport(int width, int height)
    {
        // Fit within the capture budget without stretching wide or portrait windows.
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var scale = Math.Min(1, Math.Min(1920d / width, 1080d / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    internal static bool SafeKey(string? key) => key is { Length: 1 } && key[0] is >= ' ' and <= '~' && key != "+" ||
        key is "Tab" or "Enter" or "Backspace" or "Delete" or "Escape" or "Shift" or "Control" or "Alt" or
            "ArrowLeft" or "ArrowUp" or "ArrowRight" or "ArrowDown" or "Home" or "End" or "PageUp" or "PageDown" or "Insert";

    internal sealed record Input(string Kind, int X = 0, int Y = 0, string? Key = null, int Count = 0,
        int? Left = null, int? Top = null, bool FrameAck = false)
    {
        public bool TryMerge(Input next, out Input merged)
        {
            merged = next;
            if (Kind != next.Kind) return false;
            if (Kind is "move" or "touchMove") return true;
            if (Kind != "scroll" || Left != next.Left || Top != next.Top) return false;
            // Preserve direction changes at scroll boundaries and the per-event
            // safety limit. Large gestures are split, never silently truncated.
            static bool Combines(int a, int b) => (a == 0 || b == 0 || Math.Sign(a) == Math.Sign(b)) &&
                (long)a + b is >= -1800 and <= 1800;
            if (!Combines(X, next.X) || !Combines(Y, next.Y)) return false;
            merged = this with { X = X + next.X, Y = Y + next.Y };
            return true;
        }
    }
}
