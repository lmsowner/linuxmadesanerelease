// Copyright (c) 2026 LMS Developer. See LICENSE.
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.NativeWorkspace;
using LinuxMadeSane.Web.NativeWorkspace;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public class WorkspaceIconTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublishedIconSurvivesDisconnectAndRestartWithoutSessionState(bool iconAtPublish)
    {
        var db = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        using var keeper = new SqliteConnection(db);
        keeper.Open();
        using var services = new ServiceCollection()
            .AddDbContext<LinuxMadeSaneDbContext>(o => o.UseSqlite(db)).BuildServiceProvider();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var directory = new ApplicationDirectory(factory);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var host = directory.Invite(owner, "session", null, "secret");
        var greeting = new Greeting(host, Guid.Empty, "nonce", "key", "PC");
        Assert.True(directory.Start(greeting, "secret", out _));
        Assert.True(directory.Approve(owner, "session", host, Wire.Fingerprint("key")));
        var connection = directory.Connect(greeting)!;
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var app = new Entry(new string('a',64), "Editor", "Start menu", png, true,
            CanElevate:true, CloseKey:Guid.NewGuid());
        directory.Poll(connection, new("Ready", [app with { Icon = iconAtPublish ? png : null }]));
        Assert.True(directory.Change(owner, host, "publish", app.Id));
        if (!iconAtPublish)
            directory.Poll(connection, new("Ready", [app]));
        directory.Poll(connection, new("Ready", [app with { Icon = null }, app with { Id = new string('b',64) }]));
        Assert.Equal(png, directory.List(viewer).Single().Apps.Single().App.Icon);
        // Repeated inventories should not rewrite the registration.
        using var command = keeper.CreateCommand();
        command.CommandText = "CREATE TRIGGER no_write BEFORE UPDATE ON native_application_hosts BEGIN SELECT RAISE(ABORT, 'unexpected write'); END";
        command.ExecuteNonQuery();
        directory.Poll(connection, new("Ready", [app]));
        command.CommandText = "DROP TRIGGER no_write";
        command.ExecuteNonQuery();
        const string replacement = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
        directory.Poll(connection, new("Ready", [app with { Icon = replacement }]));
        directory.Poll(connection, new("Disconnected", []));
        directory.Disconnect(connection);
        foreach (var registry in new[] { directory, new ApplicationDirectory(factory) })
        foreach (var account in new[] { owner, viewer })
        {
            var card = Assert.Single(registry.List(account));
            Assert.Equal("Offline", card.State);
            Assert.Equal(new Entry(app.Id, app.Name, "Unavailable", replacement, false), Assert.Single(card.Apps).App);
        }
        Assert.True(directory.Change(owner, host, "unpublish", app.Id));
        Assert.Empty(new ApplicationDirectory(factory).List(owner).Single().Apps);
    }
}
