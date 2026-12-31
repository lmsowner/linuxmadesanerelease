// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LinuxMadeSane.Tests.Security;

public sealed class ManagedInstallationPolicyTests
{
    private sealed class Settings : IOptionsMonitor<ApplicationUpdateOptions>
    {
        public ApplicationUpdateOptions CurrentValue { get; } = new();
        public ApplicationUpdateOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ApplicationUpdateOptions, string?> listener) => null;
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException("Unexpected network request");
        }
    }

    [Fact]
    public async Task InstallationPermissionIsIndependentFromScheduledChecksAndBlocksAllCommands()
    {
        using var handler = new NoNetwork();
        using var client = new HttpClient(handler);
        var settings = new Settings();
        settings.CurrentValue.Enabled = false;
        var service = new ApplicationUpdateService(client, settings, NullLogger<ApplicationUpdateService>.Instance);
        Assert.True(service.AllowsManagedInstallation);
        settings.CurrentValue.AllowManagedInstallation = false;
        settings.CurrentValue.InstallAutomatically = true;
        foreach (var command in new[] { "", "exit 1" })
        {
            settings.CurrentValue.UpdateCommand = command;
            var result = await service.InstallLatestAsync();
            Assert.Equal(ApplicationUpdateState.Failed, result.State);
            Assert.Contains("disabled", result.Summary);
            Assert.Null(result.LastInstallStartedAtUtc);
        }
        Assert.Equal(0, handler.Calls);
    }
}
