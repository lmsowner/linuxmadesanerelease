// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Security;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Web.Services;

namespace LinuxMadeSane.Tests.Security;

public sealed class PortalCommandBoundaryTests
{
    [Fact]
    public async Task RestrictedFileRequestsStopBeforeHostResolutionOrJobAdmission()
    {
        var files = new ManagedHostFileAccessService(null!, null!, null!, null!);
        var queue = new FileActionQueueService(null!, null!, null!, null!);
        var guard = new PortalOperationGuard(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), default);
        await guard.RunAsync(async () =>
        {
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => files.ReadFileAsync(null!, "/", null!, 1));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => files.DeleteListedItemAsync(null!, null!, null!));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => files.MoveFolderDuplicatesAsync(null!, null!, null!));
            Assert.Throws<PortalOperationDeniedException>(() => queue.QueueDelete("test", null!));
            Assert.Throws<PortalOperationDeniedException>(() => queue.QueueUpload("test", null!));
            Assert.Throws<PortalOperationDeniedException>(() => queue.TryBeginBrowserDownload("test", Guid.Empty));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => queue.RetryAsync("test", Guid.Empty));
        });
        Assert.Empty(queue.GetJobs("test"));
        await queue.RetryAsync("test", Guid.Empty);
    }

    [Fact]
    public async Task RestrictedCallsStopBeforeCredentialLookupQueueOrStoreAccess()
    {
        // Any use of a dependency before the guard will fail the test.
        var commands = new ManagedHostCommandExecutionService(null!, null!, null!);
        var ssh = new SshCommandExecutionService(null!, null!);
        var runbooks = new RunbookService(null!, null!, null!);
        var fleet = new FleetPackageUpdateService(null!);
        var guard = new PortalOperationGuard(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), default);
        await guard.RunAsync(async () =>
        {
            await Task.Yield();
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => commands.ExecuteAsync(null!, "test"));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => ssh.ExecuteAsync(null!, "test"));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => commands.InstallAsync(null!, "test"));
            Assert.Throws<PortalOperationDeniedException>(() => { _ = commands.InstallForLoginAsync(null!, "test", "fixture", null); });
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => runbooks.RunRunbookAsync(Guid.NewGuid()));
            await Assert.ThrowsAsync<PortalOperationDeniedException>(() => runbooks.SaveRunbookAsync(null!));
            Assert.Throws<PortalOperationDeniedException>(() => fleet.Start([], ai: true));
            Assert.False(fleet.IsRunning);
        });
        Assert.False(fleet.Start([]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => commands.ExecuteAsync(null!, ""));
    }
}
