// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services.SshForwards;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Tests;

public sealed class VirtualGuestConnectionsTests
{
    private const string Address = "192.168.122.203";
    private static readonly GuestInfo Guest = new(Guid.NewGuid(), "lab", "running", "Linux", 1, 1024, 4, 1,
        ["192.168.122.1"], ["default"], false, true);

    [Fact]
    public void RejectsHostLocalSpecialPublicAndMalformedAddresses()
    {
        const string rows = """
            vnet0 mac ipv4 192.168.122.203/24
            vnet0 mac ipv4 192.168.122.203/24
            vnet0 mac ipv4 192.168.122.1/24
            vnet0 other ipv4 10.0.0.55/24
            vnet0 mac ipv6 ::ffff:192.168.122.1/128
            vnet0 mac ipv4 127.0.0.1/8
            vnet0 mac ipv4 169.254.169.254/16
            vnet0 mac ipv4 203.0.113.2/24
            vnet0 mac ipv4 invalid/16
            vnet0 mac ipv6 fd00::4/64
            vnet0 mac ipv6 fe80::4/64
            vnet0 mac ipv6 ::1/128
            """;
        Assert.Equal([Address, "fd00::4"], GuestConnections.LeaseAddresses(rows, [IPAddress.Parse("192.168.122.1")], ["mac"]));
    }

    [Fact]
    public async Task DraftIsOpaqueBoundToAdminAndLeaseAndCanBeDiscarded()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var host = new Host { Actor = null };
        var service = new GuestConnections(host, host, null!, null!, null!, cache);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DraftAsync(Guest, Address, default));
        host.Actor = Guid.Empty;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DraftAsync(Guest, Address, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReadKeyAsync(Guest.Id, Address, default));
        Assert.Equal(0, host.Commands);
        host.Actor = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DraftAsync(Guest, Guest.Addresses[0], default));
        var link = await service.DraftAsync(Guest, Address, default);
        Assert.StartsWith("/edge-gateway#vm-service-", link);
        Assert.DoesNotContain(Address, link);
        var fragment = link[link.IndexOf('#')..];
        var draft = await service.ResolveAsync(fragment, default);
        Assert.Equal(Guest.Id, draft.GuestId);
        Assert.Equal(Address, draft.Address);
        host.Actor = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(fragment, default));
        host.Actor = draft.Administrator;
        host.Lease = "192.168.122.77";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(fragment, default));
        host.Lease = Address;
        host.Managed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(fragment, default));
        host.Managed = true;
        service.Discard(fragment);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveAsync(fragment, default));
    }

    [Fact]
    public void RouteDefaultsOffAndRequiresAuthenticatedHttpAtAnUnchangedDestination()
    {
        var draft = new GuestServiceDraft(Guest.Id, Guest.Name, Address, Guid.Empty);
        var editor = new EdgeGatewayRouteEditor();
        draft.Prepare(editor);
        Assert.Equal(EdgeGatewayAuthMode.RequireMfa, editor.AuthMode);
        Assert.False(editor.Enabled);
        Assert.False(editor.SkipUpstreamTlsVerification);
        Assert.Contains(Guest.Id.ToString(), editor.Notes);
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
        editor.Enabled = true;
        draft.Validate(editor);
        editor.SkipUpstreamTlsVerification = true;
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
        editor.TargetScheme = EdgeGatewayTargetScheme.Http;
        editor.TargetPort = 8080;
        draft.Validate(editor);
        editor.AuthMode = EdgeGatewayAuthMode.PassThrough;
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
        editor.AuthMode = EdgeGatewayAuthMode.RequirePasskey;
        editor.TargetPort = 22;
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
        editor.TargetPort = 80;
        editor.TargetHost = "127.0.0.1";
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
        editor.TargetHost = Address;
        editor.Id = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => draft.Validate(editor));
    }

    [Fact]
    public async Task SharedSshTrustNeverOverwritesAnExistingKey()
    {
        var directory = Directory.CreateTempSubdirectory("lms-vm-host-");
        try
        {
            var trust = new SshForwardStore(new(directory.FullName));
            var address = IPAddress.Parse(Address);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                trust.ConfirmConsoleKeyAsync(address, 22, "ssh-ed25519 AAAA", default));
            Assert.Empty(directory.GetFiles());
            if (!File.Exists("/usr/bin/ssh-keygen")) return;
            var blob = new byte[51];
            "\0\0\0\u000bssh-ed25519\0\0\0 "u8.CopyTo(blob);
            var key = $"ssh-ed25519 {Convert.ToBase64String(blob)} test@lab";
            await trust.ConfirmConsoleKeyAsync(address, 2222, key, default);
            await trust.ConfirmConsoleKeyAsync(address, 2222, key, default);
            var file = Path.Combine(directory.FullName, "known_hosts");
            var original = Assert.Single(await File.ReadAllLinesAsync(file));
            Assert.StartsWith($"[{Address}]:2222 ssh-ed25519 ", original);
            blob[^1] = 1;
            await Assert.ThrowsAsync<Renci.SshNet.Common.SshConnectionException>(() =>
                trust.ConfirmConsoleKeyAsync(address, 2222, $"ssh-ed25519 {Convert.ToBase64String(blob)}", default));
            Assert.Equal(original, Assert.Single(await File.ReadAllLinesAsync(file)));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("denied")]
    [InlineData("actor")]
    [InlineData("address")]
    [InlineData("removed-key")]
    [InlineData("wrong-port")]
    [InlineData("existing")]
    [InlineData("username")]
    public async Task SavesOnlyTheTestedGuestLoginWhileTheLeaseActorAndTrustStillMatch(string scenario)
    {
        if (!File.Exists("/usr/bin/ssh-keygen")) return;
        var directory = Directory.CreateTempSubdirectory("lms-guest-ssh-");
        try
        {
            var host = new Host { Actor = Guid.NewGuid() };
            var saved = new Enrolment();
            var hosts = new ManagedHostService(saved, null!, saved, null!, saved, null!, null!);
            var trust = new SshForwardStore(new(directory.FullName));
            var service = new GuestConnections(host, host, hosts, trust, null!, null!);
            var blob = new byte[51];
            "\0\0\0\u000bssh-ed25519\0\0\0 "u8.CopyTo(blob);
            var key = $"ssh-ed25519 {Convert.ToBase64String(blob)}";
            var login = await service.ConfirmKeyAsync(Guest.Id, Address, 22, key, default);
            Assert.Empty(login.Hosts);
            var editor = new ManagedHostEditor
            {
                Name = Guest.Name, Hostname = Address, Port = 22, Username = "operator",
                PrimaryAuthenticationType = AuthenticationType.PrivateKey, PrivateKey = "synthetic"
            };
            if (scenario == "wrong-port") editor.Port++;
            if (scenario == "existing") editor.Id = Guid.NewGuid();
            if (scenario == "username") editor.Username = "";
            saved.LogIn = () =>
            {
                if (scenario == "actor") host.Actor = Guid.NewGuid();
                if (scenario == "address") host.Lease = "192.168.122.204";
                if (scenario == "removed-key") File.Delete(Path.Combine(directory.FullName, "known_hosts"));
                editor.Username = "changed";
                editor.PrivateKey = "changed";
                editor.Hostname = "other";
                return scenario != "denied";
            };
            Task<GuestHost> Add() => service.AddHostAsync(login, editor, default);
            if (scenario == "success")
            {
                var result = await Add();
                Assert.True(result.Terminal);
                Assert.Equal(result.Id, saved.Host!.Id);
                Assert.Equal("operator", saved.Host.Username);
                Assert.Equal(Address, saved.Host.Hostname);
                Assert.Equal("synthetic", Assert.Single(saved.Secrets).Value);
                Assert.Equal(result, Assert.Single((await service.ConfirmKeyAsync(Guest.Id, Address, 22, key, default)).Hosts));
                host.GuestKey = key;
                Assert.Equal(result, Assert.Single((await service.FindLoginAsync(Guest.Id, Address, default))!.Hosts));
                Assert.Null(await service.FindLoginAsync(Guid.NewGuid(), Address, default));
                blob[^1] = 1;
                host.GuestKey = $"ssh-ed25519 {Convert.ToBase64String(blob)}";
                await Assert.ThrowsAsync<Renci.SshNet.Common.SshConnectionException>(() =>
                    service.FindLoginAsync(Guest.Id, Address, default));
                host.GuestKey = key;
                File.Delete(Path.Combine(directory.FullName, "known_hosts"));
                Assert.Null(await service.FindLoginAsync(Guest.Id, Address, default));
                Assert.False(File.Exists(Path.Combine(directory.FullName, "known_hosts")));
            }
            else
            {
                if (scenario == "actor") await Assert.ThrowsAsync<UnauthorizedAccessException>(Add);
                else await Assert.ThrowsAsync<InvalidOperationException>(Add);
                Assert.Null(saved.Host);
                Assert.Empty(saved.Secrets);
                if (scenario == "removed-key") Assert.False(File.Exists(Path.Combine(directory.FullName, "known_hosts")));
            }
            Assert.Equal(scenario is "wrong-port" or "existing" or "username" ? 0 : 1, saved.Attempts);
        }
        finally { directory.Delete(true); }
    }

    private sealed class Enrolment : IManagedHostStore, ISecretStore, ISshConnectionService
    {
        public ManagedHost? Host;
        public Func<bool> LogIn = () => false;
        public int Attempts;
        public readonly Dictionary<string, string> Secrets = new();
        public Task<HostConnectionTestResult> TestConnectionAsync(ManagedHost host, CancellationToken token)
        {
            Attempts++;
            Assert.Equal("operator", host.Username);
            Assert.Equal(Address, host.Hostname);
            Assert.Equal("synthetic", Secrets[host.PrivateKeySecretReference!]);
            return Task.FromResult(new HostConnectionTestResult(LogIn() ? ConnectionTestStatus.Succeeded :
                ConnectionTestStatus.Failed, "SSH test", null, DateTimeOffset.UtcNow));
        }
        public Task<IReadOnlyList<ManagedHost>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ManagedHost>>(Host == null ? [] : [Host]);
        public Task<ManagedHost?> GetAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public Task SaveAsync(ManagedHost host, CancellationToken token) { Host = host; return Task.CompletedTask; }
        public Task DeleteAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> ResolveSecretAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<SecretReferenceMetadata?> GetMetadataAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token)
        {
            Secrets.Add(purpose, value);
            return Task.FromResult(purpose);
        }
        public Task DeleteSecretAsync(string id, CancellationToken token) { Secrets.Remove(id); return Task.CompletedTask; }
    }

    private sealed class Host : IHostAdministrationContext, ILinuxCommandRunner
    {
        public Guid? Actor { get; set; }
        public bool Managed { get; set; } = true;
        public string Lease { get; set; } = Address;
        public int Commands { get; private set; }
        public string? GuestKey { get; set; }
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult(Actor);
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Commands++;
            Assert.Equal("virsh", request.FileName);
            if (request.Arguments.Contains("qemu-agent-command"))
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(GuestKey!);
                using var operation = System.Text.Json.JsonDocument.Parse(request.Arguments.Last());
                var value = operation.RootElement.GetProperty("execute").GetString() switch
                {
                    "guest-file-open" => "1",
                    "guest-file-read" => $$"""{"count":{{bytes.Length}},"buf-b64":"{{Convert.ToBase64String(bytes)}}"}""",
                    "guest-file-close" => "{}",
                    _ => throw new NotSupportedException()
                };
                return Task.FromResult(new LinuxCommandResult("virsh", 0, """{"return":""" + value + "}", "",
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
            }
            if (request.Arguments.Contains("dumpxml"))
            {
                var xml = $"""
                    <domain><uuid>{Guest.Id}</uuid>
                    <metadata><managed xmlns="urn:linuxmadesane:virtualisation:1"/></metadata>
                    <devices><interface type="network"><mac address="52:54:00:ab:cd:ef"/></interface></devices>
                    </domain>
                    """;
                return Task.FromResult(new LinuxCommandResult("virsh", 0, Managed ? xml : "<domain/>", "",
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
            }
            Assert.Equal(["--readonly", "--connect", "qemu:///system", "domifaddr", Guest.Id.ToString(), "--source", "lease"],
                request.Arguments);
            return Task.FromResult(new LinuxCommandResult("virsh", 0, $"vnet0 52:54:00:ab:cd:ef ipv4 {Lease}/24", "",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
