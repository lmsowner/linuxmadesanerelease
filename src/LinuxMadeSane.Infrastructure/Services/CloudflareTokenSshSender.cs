// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Globalization;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services.SshForwards;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed record CloudflareTokenDelivery(string Outcome, int? CloudflareStatus = null);

public interface ICloudflareTokenSender
{
    Task<CloudflareTokenDelivery> SendAsync(ManagedHost destination, CommandExecutionInput tokenInput,
        Func<string, CancellationToken, Task<CommandExecutionInput?>> resolveSudoPassword, bool confirmed, CancellationToken cancellation);
}

public sealed class CloudflareTokenSshSender(ManagedHostSshConnectionFactory connections,
    SshForwardStore store) : ICloudflareTokenSender
{
    public const string SocketPath = "/run/linuxmadesane/edge-gateway/token.sock";
    private const string Command = "/usr/bin/curl -q --silent --max-time 65 --noproxy '*' --proto '=http' " +
        "--unix-socket " + SocketPath + " --data-binary @- --max-filesize 256 --write-out '\\n%{http_code}' http://localhost/token";

    public async Task<CloudflareTokenDelivery> SendAsync(ManagedHost destination, CommandExecutionInput tokenInput,
        Func<string, CancellationToken, Task<CommandExecutionInput?>> resolveSudoPassword, bool confirmed, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Share the token from an installed Linux LMS server.");
        SshForwardDefinition.Host(destination.Hostname, "destination");
        var credentials = await connections.ResolveStoredCredentialsAsync(destination, cancellation);
        var command = confirmed ? Command + "?replace=confirmed" : Command;
        var result = await PrivilegedSshInput.SendAsync(store, destination, credentials, command, tokenInput.Content,
            async (username, ct) => (await resolveSudoPassword(username, ct))?.Content, cancellation);
        if (result.SudoDenied && result.Code != 0) return new("administrator");
        if (result.Code is 7 or 127) return new("unavailable");
        if (result.Code == 28) return new("unconfirmed");
        if (result.Code != 0) return new("connection");
        return ParseReply(result.Reply);
    }

    internal static CloudflareTokenDelivery ParseReply(string reply)
    {
        // Older receivers sent an empty body. An updated receiver sends only the
        // upstream HTTP status on a provider failure. Never display remote stdout.
        var lines = reply.Trim().Split('\n');
        if (lines is [var upstream, "502"] && upstream.Length == 3 &&
            int.TryParse(upstream, NumberStyles.None, CultureInfo.InvariantCulture, out var status) && status is >= 100 and <= 599)
            return new("provider", status);
        if (lines.Length != 1) return new("unconfirmed");
        return new(lines[0] switch
        {
            "201" => "saved", "200" => "unchanged", "400" => "malformed", "409" => "incompatible",
            "412" => "empty", "422" => "legacy", "428" => "confirmation", "503" => "offline", "504" => "provider-timeout",
            "500" => "storage", _ => "unconfirmed"
        });
    }
}
