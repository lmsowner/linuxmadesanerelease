// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Text.Json;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.NativeWorkspace;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Web.NativeWorkspace;

// Keep the web catalogue separate from Windows pairings. The only durable data is the
// publication. No browser profiles, input, frames or window tickets are written to it.
internal sealed class WebAppDirectory(IServiceScopeFactory scopes, IDataProtectionProvider protection, TimeProvider clock,
    NotificationEvents? notices = null)
{
    private readonly IDataProtector protector = protection.CreateProtector("Workspace.WebApp.v1");
    // The link carries only a short-lived protected publication ID in its fragment.
    // It can prefill the normal Edge editor, never save or grant access to a route.
    private readonly ITimeLimitedDataProtector draft = protection.CreateProtector("Workspace.BrowserDraft.v1").ToTimeLimitedDataProtector();
    internal const string DraftFragment = "#workspace-route=";

    internal string DraftLink(Guid id) => "/edge-gateway" + DraftFragment +
        draft.Protect(id.ToString("N"), TimeSpan.FromMinutes(10));

    internal WebPublication? ResolveDraft(string fragment)
    {
        if (!fragment.StartsWith(DraftFragment, StringComparison.Ordinal) || fragment.Length > 512) return null;
        try
        {
            var value = draft.Unprotect(fragment[DraftFragment.Length..]);
            return Guid.TryParseExact(value, "N", out var id) ?
                List().FirstOrDefault(app => app.Id == id && app.OpeningKey == null && app.Additional.Length == 0) : null;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, WebPublication> publications = [];
    private readonly Dictionary<string, Ticket> tickets = [];
    private readonly HashSet<Window> windows = [];
    private readonly Dictionary<string, BrowserGrant> browserGrants = [];
    private string? database;

    private record Ticket(Guid App, string Binding, DateTimeOffset Revision, DateTimeOffset Until);
    internal sealed class Window(WebPublication app, string binding, DateTimeOffset revision)
    {
        public WebPublication App { get; } = app;
        public string Binding { get; } = binding;
        public DateTimeOffset Revision { get; } = revision;
        public CancellationTokenSource Stop { get; } = new();
        internal (string Hash, WebOrigin Service)? Offer { get; set; }
        internal BrowserSession? Browser { get; set; }
        internal DateTimeOffset Deadline { get; set; }
        internal DateTimeOffset ResumeUntil { get; set; }
        internal CancellationTokenSource? Detached { get; set; }
        internal string? ClientAddress { get; init; }
        internal string? ClientHost { get; init; }
    }

    internal string? OfferService(Window window, WebOrigin service)
    {
        lock (gate)
        {
            if (!windows.Contains(window) || window.Stop.IsCancellationRequested || window.Offer != null) return null;
            var secret = Wire.Random();
            window.Offer = (Wire.Hash(secret), service);
            return secret;
        }
    }

    // The browser can confirm only what this live window observed. Never take an
    // address from the form. Recheck after async policy checks under the save lock.
    internal WebOrigin? PendingService(WebPublication app, string binding, DateTimeOffset revision, string secret)
    {
        if (secret.Length != 64) return null;
        var hash = Wire.Hash(secret);
        lock (gate)
            return windows.FirstOrDefault(w => w.App == app && w.Binding == binding && w.Revision == revision &&
                !w.Stop.IsCancellationRequested && w.Offer?.Hash == hash)?.Offer?.Service;
    }

    internal bool AllowService(WebPublication app, string binding, DateTimeOffset revision, string secret, WebOrigin service)
    {
        lock (gate)
            return PendingService(app, binding, revision, secret) == service &&
                Save(app with { Additional = [.. app.Additional, service] }, false, app);
    }

    internal bool RemoveService(WebPublication app, string key) =>
        app.Additional.Any(o => o.Key == key) &&
        Save(app with { Additional = app.Additional.Where(o => o.Key != key).ToArray() }, false, app);

    private void Load()
    {
        if (database != null) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().Database.GetConnectionString()!;
        using var con = new SqliteConnection(db);
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS workspace_web_apps (Id TEXT PRIMARY KEY, Data TEXT NOT NULL)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT Id, Data FROM workspace_web_apps";
        using var rows = cmd.ExecuteReader();
        var loaded = new List<WebPublication>();
        while (rows.Read())
        {
            var item = JsonSerializer.Deserialize<WebPublication>(protector.Unprotect(rows.GetString(1)));
            if (item == null || item.Id.ToString("N") != rows.GetString(0)) throw new InvalidDataException();
            loaded.Add(item);
        }
        foreach (var item in loaded) publications[item.Id] = item;
        database = db;
    }

    public WebPublication[] List()
    {
        lock (gate)
        {
            Load();
            return publications.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public bool Change(WebPublication item, bool remove) => Save(item, remove, null);

    public bool SetBrowser(WebPublication current, BrowserProxy? proxy, bool local = false) =>
        (!local || proxy == null) && Save(current with { Browser = proxy, LocalProxy = local }, false, current);

    private bool Save(WebPublication item, bool remove, WebPublication? previous)
    {
        lock (gate)
        {
            Load();
            if (remove || previous != null)
            {
                if (publications.GetValueOrDefault(item.Id) != (previous ?? item)) return false;
            }
            else if (publications.Count >= 128 || publications.Values.Any(x =>
                x.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))) return false;
            if (!remove && item.Browser is { } selected && publications.Values.Any(x =>
                x.Id != item.Id && x.Browser?.Host == selected.Host)) return false;
            using var con = new SqliteConnection(database);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = remove ? "DELETE FROM workspace_web_apps WHERE Id=$id" :
                previous != null ? "UPDATE workspace_web_apps SET Data=$data WHERE Id=$id" :
                "INSERT INTO workspace_web_apps (Id,Data) VALUES ($id,$data)";
            cmd.Parameters.AddWithValue("$id", item.Id.ToString("N"));
            if (!remove) cmd.Parameters.AddWithValue("$data", protector.Protect(JsonSerializer.Serialize(item)));
            if (cmd.ExecuteNonQuery() != 1) return false;
            notices?.Count(Notice.WorkspaceResource);
            if (remove) publications.Remove(item.Id);
            else publications[item.Id] = item;
            if (remove || previous != null)
                Revoke(t => t.App == item.Id, w => w.App.Id == item.Id, g => g.App.Id == item.Id);
            return true;
        }
    }

    private void Revoke(Func<Ticket,bool> match, Func<Window,bool> stop, Func<BrowserGrant,bool> withdraw)
    {
        foreach (var token in browserGrants.Where(x => withdraw(x.Value)).Select(x => x.Key).ToArray()) browserGrants.Remove(token);
        foreach (var token in tickets.Where(t => match(t.Value)).Select(t => t.Key).ToArray()) tickets.Remove(token);
        foreach (var window in windows.Where(stop)) window.Stop.CancelAsync();
    }

    public void Logout(string binding)
    {
        lock (gate) Revoke(t => t.Binding == binding, w => w.Binding == binding, g => g.Binding == binding);
    }

    public string? Issue(WebPublication item, string binding, DateTimeOffset revision)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var token in tickets.Where(t => t.Value.Until <= now).Select(t => t.Key).ToArray()) tickets.Remove(token);
            if (item.Browser != null || publications.GetValueOrDefault(item.Id) != item || tickets.Count >= 64 || tickets.Values.Count(t => t.Binding == binding) >= 6)
                return null;
            var secret = Wire.Random();
            tickets.Add(Wire.Hash(secret), new(item.Id, binding, revision, now.AddSeconds(25)));
            return secret;
        }
    }

    public Window? Redeem(Guid id, string binding, DateTimeOffset revision, string secret,
        string? address = null, string? host = null)
    {
        lock (gate)
        {
            var hash = Wire.Hash(secret);
            if (!tickets.TryGetValue(hash, out var ticket) || ticket.App != id || ticket.Binding != binding ||
                ticket.Revision != revision || !tickets.Remove(hash) || ticket.Until <= clock.GetUtcNow() ||
                !publications.TryGetValue(id, out var item) || item.Browser != null)
                return null;
            var now = clock.GetUtcNow();
            var paused = windows.Where(w => w.Binding == binding && w.Detached != null &&
                    !w.Stop.IsCancellationRequested && w.ResumeUntil > now && w.Browser?.Alive == true)
                .OrderByDescending(w => w.ResumeUntil).ToArray();
            var saved = paused.FirstOrDefault(w => w.App == item && w.Revision == revision &&
                w.ClientAddress == address && w.ClientHost == host);
            if (saved != null)
            {
                var timer = saved.Detached!;
                saved.Detached = null;
                _ = timer.CancelAsync();
                return saved;
            }
            if (windows.Count >= 3 || windows.Count(w => w.Binding == binding) >= 2)
            {
                // An idle browser must not prevent its owner from opening another app.
                if (paused.LastOrDefault() is not { } oldest) return null;
                windows.Remove(oldest);
                _ = oldest.Stop.CancelAsync();
            }
            var active = new Window(item, binding, revision)
            {
                Deadline = now.AddHours(1), ClientAddress = address, ClientHost = host
            };
            windows.Add(active);
            return active;
        }
    }

    // Launch codes and active browser cookies live only in memory, keyed by their digest.
    // They share the existing logout, mode change and unpublish revocation boundary.
    internal sealed record BrowserGrant(WebPublication App, Guid Owner, string Binding, DateTimeOffset Revision,
        string Origin, string Source, DateTimeOffset Expires, DateTimeOffset Until, string? Client = null);

    internal string? IssueBrowser(WebPublication app, Guid owner, string binding, DateTimeOffset revision,
        string origin, string source, DateTimeOffset expires)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in browserGrants.Where(x => x.Value.Until <= now || x.Value.Expires <= now)
                .Select(x => x.Key).ToArray()) browserGrants.Remove(key);
            if (app.Browser == null || publications.GetValueOrDefault(app.Id) != app || expires <= now ||
                browserGrants.Count >= 512 || browserGrants.Values.Count(g => g.Binding == binding && g.Client == null) >= 6)
                return null;
            var code = Wire.Random();
            browserGrants.Add(Wire.Hash(code), new(app, owner, binding, revision, origin, source,
                expires < now.AddHours(1) ? expires : now.AddHours(1), now.AddSeconds(25)));
            return code;
        }
    }

    internal BrowserGrant? FindBrowser(string? secret, string host, string key, string client, string? launchOrigin)
    {
        if (secret?.Length != 64) return null;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (!browserGrants.TryGetValue(Wire.Hash(secret), out var g) ||
                g.App.Browser is not { } proxy || proxy.Key != key || !proxy.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || g.Until <= now || g.Expires <= now ||
                (launchOrigin == null ? g.Client != client : g.Client != null ||
                    !g.Origin.Equals(launchOrigin, StringComparison.OrdinalIgnoreCase))) return null;
            return g;
        }
    }

    internal bool ConfirmBrowser(BrowserGrant g, string secret, string client, out string? cookie)
    {
        lock (gate)
        {
            cookie = null;
            var key = Wire.Hash(secret);
            var now = clock.GetUtcNow();
            // Do not resurrect a logout or a removed app after asynchronous policy checks.
            if (g.Until <= now || g.Expires <= now || !browserGrants.TryGetValue(key, out var live) ||
                live.App != g.App || live.Client != g.Client || live.Binding != g.Binding) return false;
            if (g.Client == null)
            {
                browserGrants.Remove(key);
                foreach (var prior in browserGrants.Where(x => x.Value.Client == client &&
                    x.Value.Binding == g.Binding && x.Value.App.Id == g.App.Id).Select(x => x.Key).ToArray())
                    browserGrants.Remove(prior);
                cookie = Wire.Random();
                key = Wire.Hash(cookie);
            }
            else if (g.Client != client) return false;
            browserGrants[key] = g with { Client = client, Until = now.AddMinutes(15) };
            return true;
        }
    }

    internal bool Park(Window window, Func<CancellationToken, Task<bool>> authorized, CancellationToken shutdown)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (!windows.Contains(window) || window.Detached != null || window.Stop.IsCancellationRequested ||
                window.Browser?.Alive != true || window.Deadline <= now || shutdown.IsCancellationRequested) return false;
            window.Offer = null;
            window.ResumeUntil = now.AddMinutes(5) < window.Deadline ? now.AddMinutes(5) : window.Deadline;
            var timer = window.Detached = CancellationTokenSource.CreateLinkedTokenSource(window.Stop.Token, shutdown);
            timer.CancelAfter(window.ResumeUntil - now);
            // Never retain a request scope or the old viewer socket while detached.
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => WatchAsync(window, timer, authorized));
            return true;
        }
    }

    private async Task WatchAsync(Window window, CancellationTokenSource timer, Func<CancellationToken, Task<bool>> authorized)
    {
        try
        {
            while (!timer.IsCancellationRequested)
            {
                await Task.Delay(4000, timer.Token);
                if (window.Browser?.Alive != true || !await authorized(timer.Token)) break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* End on expiry or a failed access check. */ }
        finally
        {
            bool close;
            lock (gate)
            {
                // Reopening and expiry compete under the same lock. A previous
                // timer cannot close a newly attached viewer or a later pause.
                close = window.Detached == timer;
                if (close) End(window);
                timer.Dispose();
            }
            if (close && window.Browser != null) await window.Browser.DisposeAsync();
        }
    }

    public void End(Window active)
    {
        lock (gate)
        {
            windows.Remove(active);
            active.Stop.Dispose();
        }
    }
}
