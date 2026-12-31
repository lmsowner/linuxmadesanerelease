// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Web;

public sealed class LocalListedDeleteTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ManagedHostFileAccessService files = new(
        new LocalFileBrowsingService(NullLogger<LocalFileBrowsingService>.Instance, null!), null!, null!, null!);
    private readonly ManagedHost host = AiLocalMachine.CreateManagedHost();
    private readonly ManagedHostConnectionProfile profile = new("", null, false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnchangedItemCanBeDeleted(bool directory)
    {
        var path = Path.Combine(root, "entry");
        if (directory) Directory.CreateDirectory(path);
        else await File.WriteAllTextAsync(path, "old");
        var item = Assert.Single(await files.ListItemsAsync(host, root, profile));
        await files.DeleteListedItemAsync(host, item, profile);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task ChangedOrUnverifiableItemSurvives()
    {
        var path = Path.Combine(root, "entry");
        await File.WriteAllTextAsync(path, "old");
        var item = Assert.Single(await files.ListItemsAsync(host, root, profile));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            files.DeleteListedItemAsync(host, item with { SizeUnavailable = true }, profile));
        await File.AppendAllTextAsync(path, " changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.DeleteListedItemAsync(host, item, profile));
        Assert.Equal("old changed", await File.ReadAllTextAsync(path));
        File.Delete(path);
        Directory.CreateDirectory(path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.DeleteListedItemAsync(host, item, profile));
        Assert.True(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListedTransferRechecksMetadataBeforeWriting(bool move)
    {
        var source = Path.Combine(root, "source");
        var target = Path.Combine(root, "target");
        await File.WriteAllTextAsync(source, "old");
        var snapshot = Assert.Single(await files.ListItemsAsync(host, root, profile));
        await File.AppendAllTextAsync(source, " changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            files.TransferListedItemAsync(host, snapshot, target, move, profile));
        Assert.False(File.Exists(target));
        Assert.Equal("old changed", await File.ReadAllTextAsync(source));
        var current = Assert.Single(await files.ListItemsAsync(host, root, profile));
        await files.TransferListedItemAsync(host, current, target, move, profile);
        Assert.Equal("old changed", await File.ReadAllTextAsync(target));
        Assert.Equal(!move, File.Exists(source));
    }

    public void Dispose() => Directory.Delete(root, true);
}
