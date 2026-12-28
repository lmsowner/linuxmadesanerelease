// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Cryptography;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.JSInterop;

namespace LinuxMadeSane.Web.Services;

internal sealed class HostRebootMonitor
{
    // The gateway already forwards this anonymous path to LMS before sign-in.
    internal const string ProbePath = EdgeGatewayAuthenticationPaths.Availability + "/boot";
    private readonly ITimeLimitedDataProtector protector;
    private readonly Guid? bootId;

    public HostRebootMonitor(IDataProtectionProvider provider) : this(provider, ReadBootId()) { }

    internal HostRebootMonitor(IDataProtectionProvider provider, Guid? bootId)
    {
        this.bootId = bootId;
        protector = provider.CreateProtector("LMS.HostRebootMonitor.v1").ToTimeLimitedDataProtector();
    }

    // A fresh, installation-bound comparison value carries only the Linux boot ID.
    // It is never accepted as a credential or as a request to perform an operation.
    internal string? CreateMarker() => bootId is { } id
        ? protector.Protect(id.ToString("N"), TimeSpan.FromMinutes(15))
        : null;

    internal bool? HasRebooted(string? marker)
    {
        if (bootId is null || marker is not { Length: > 0 and <= 512 }) return null;
        try
        {
            return Guid.TryParseExact(protector.Unprotect(marker), "N", out var previous)
                ? previous != bootId : null;
        }
        catch (CryptographicException) { return null; }
    }

    internal async Task RequestAsync(IJSRuntime js, Func<Task> request)
    {
        // Wait for the browser to take over before the command can drop the circuit.
        await js.InvokeVoidAsync("lmsRestart.beginReboot", ProbePath, CreateMarker());
        try
        {
            await request();
        }
        catch
        {
            try { await js.InvokeVoidAsync("lmsRestart.cancel"); }
            catch (JSException) { /* The server may already be stopping. */ }
            throw;
        }
    }

    private static Guid? ReadBootId()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(), out var id) ? id : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
