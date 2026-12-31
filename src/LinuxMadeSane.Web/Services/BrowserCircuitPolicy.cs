// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using Microsoft.AspNetCore.Components.Server;

namespace LinuxMadeSane.Web.Services;

internal static class BrowserCircuitPolicy
{
    // Bound abandoned component trees without shortening the normal reconnect window.
    public static void Apply(CircuitOptions options, IConfiguration configuration)
    {
        var value = configuration["BrowserCircuits:MaxDisconnected"];
        if (int.TryParse(value, out var limit) && limit is >= 1 and <= 100)
            options.DisconnectedCircuitMaxRetained = limit;
    }
}
