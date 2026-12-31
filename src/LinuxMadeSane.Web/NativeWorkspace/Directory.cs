// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Text.Json;
using System.Net.WebSockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.NativeWorkspace;

namespace LinuxMadeSane.Web.NativeWorkspace;

public record Published(string Name,bool Favourite=false,long Opened=0,string? Icon=null);
public record Registration(Guid Id,Guid Owner,string Machine,string Key,Guid? Desktop,Dictionary<string,Published> Apps);
public record Tile(Entry App,Published? Published);
public record HostCard(Guid Id,string Machine,string State,string Fingerprint,Tile[] Apps,string? Error,Guid? Desktop,bool Inventory=false,long ClientBuild=0,long PendingBuild=0,
    bool Shared=false, bool SharedResume=false);
internal record BrowserWindow(string Target, Guid Host, string Item, string Name, string Machine);
public record Candidate(Guid Id,string Machine,string Fingerprint);
internal sealed record Pending(Guid Id,Guid Owner,string Binding,Guid? Desktop,string Hash,DateTimeOffset Until)
{
    internal Greeting? Proposed;
    internal bool Accepted;
}
internal sealed class CloseRequest(string item,Guid instance,DateTimeOffset until)
{
    public readonly string Item=item;
    public readonly Guid Instance=instance;
    public readonly DateTimeOffset Until=until;
    public bool Sent;
    public readonly TaskCompletionSource<bool> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
}
internal sealed class Connection(Registration host)
{
    internal Registration Host=host;
    internal readonly SemaphoreSlim ResumeGate=new(1,1);
    internal Entry[] Items=[];
    internal CloseRequest? Closing;
    internal bool Inventory;
    internal long ClientBuild,PendingBuild;
    internal string State="Connecting";
    internal string? Error;
    internal DateTimeOffset Seen=DateTimeOffset.UtcNow;
    internal readonly CancellationTokenSource Stop=new();
    internal bool Ready=>State=="Ready" && Seen>DateTimeOffset.UtcNow.AddSeconds(-8)&&!Stop.IsCancellationRequested;
}
internal sealed record Visit(Guid Id,Guid Owner,string Binding,DateTimeOffset UserRevision,DateTimeOffset Until,Guid Host,string Item,string Codec,bool AsAdmin=false)
{
    internal bool Attempted;
    internal string? Ticket;
    internal DateTimeOffset TicketExpiry;
}
internal sealed class Link(Visit visit,Connection control)
{
    internal readonly Guid Id=Guid.NewGuid();
    internal readonly Visit Visit=visit;
    internal readonly Connection Control=control;
    internal readonly TaskCompletionSource<WebSocket> Socket=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly CancellationTokenSource Stop=CancellationTokenSource.CreateLinkedTokenSource(control.Stop.Token);
    internal bool Offered, ReconnectOnly;
    // UAC temporarily switches to a secure desktop. Only an unattached,
    // one-use request can wait for the ordinary desktop to return.
    internal bool AwaitingConsent => Visit.AsAdmin && Offered && !Socket.Task.IsCompleted && !Stop.IsCancellationRequested;
    internal readonly TaskCompletionSource<bool> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
}

// Single CE process. The durable owner/key/publication snapshot is committed before
// the in-memory authority changes. Challenges, leases and window handles never persist.
public sealed class ApplicationDirectory
{
    readonly string db;
    readonly Dictionary<Guid,Registration> saved=[];
    readonly Dictionary<Guid,Pending> invitations=[];
    readonly Dictionary<Guid,Connection> connected=[];
    readonly Dictionary<Guid,Visit> visits=[];
    readonly Dictionary<Guid,Link> links=[];
    readonly object gate=new();
    private readonly NotificationEvents? notices;
    public ApplicationDirectory(IServiceScopeFactory factory, NotificationEvents? notices = null)
    {
        this.notices = notices;
        using var scope=factory.CreateScope();
        db=scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().Database.GetConnectionString()!;
        using var con=new SqliteConnection(db);con.Open();
        using var command=con.CreateCommand();
        command.CommandText="CREATE TABLE IF NOT EXISTS native_application_hosts (Id TEXT PRIMARY KEY, Data TEXT NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText="SELECT Data FROM native_application_hosts";
        using var r=command.ExecuteReader();
        while(r.Read()){
            var host=JsonSerializer.Deserialize<Registration>(r.GetString(0))!;
            saved.Add(host.Id,host);
        }
    }
    void Commit(Registration host,bool remove=false)
    {
        using var con=new SqliteConnection(db);con.Open();
        using var cmd=con.CreateCommand();
        cmd.CommandText=remove?"DELETE FROM native_application_hosts WHERE Id=$id":
            "INSERT INTO native_application_hosts (Id,Data) VALUES($id,$data) ON CONFLICT(Id) DO UPDATE SET Data=excluded.Data";
        cmd.Parameters.AddWithValue("$id",host.Id.ToString("N"));
        if(!remove)cmd.Parameters.AddWithValue("$data",JsonSerializer.Serialize(host));
        cmd.ExecuteNonQuery();
        if(remove)saved.Remove(host.Id);
        else{
            saved[host.Id]=host;
            if(connected.TryGetValue(host.Id,out var active))active.Host=host;
        }
    }
    static DateTimeOffset Now=>DateTimeOffset.UtcNow;
    void Trim(){
        foreach(var p in invitations.Values.Where(x=>x.Until<=Now).ToArray())invitations.Remove(p.Id);
        foreach(var v in visits.Values.Where(x=>x.Until<=Now).ToArray())visits.Remove(v.Id);
    }
    internal Guid Invite(Guid owner,string binding,Guid? desktop,string secret)
    {
        lock(gate){
            Trim();
            if(invitations.Values.Count(p=>p.Owner==owner)>=5)throw new InvalidOperationException("Too many pending hosts. Wait five minutes.");
            var id=Guid.NewGuid();
            invitations.Add(id,new(id,owner,binding,desktop,Wire.Hash(secret),Now.AddMinutes(5)));
            return id;
        }
    }
    internal Candidate[] Candidates(Guid owner,string binding){
        lock(gate){
            Trim();
            return invitations.Values.Where(p=>p.Owner==owner&&p.Binding==binding&&p.Proposed!=null&&!p.Accepted)
                .Select(p=>new Candidate(p.Id,p.Proposed!.Machine,Wire.Fingerprint(p.Proposed.Key))).ToArray();
        }
    }
    internal bool Approve(Guid owner,string binding,Guid id,string fingerprint){
        lock(gate){
            Trim();
            if(!invitations.TryGetValue(id,out var p)||p.Owner!=owner||p.Binding!=binding||p.Accepted||
                p.Proposed is not {} g||Wire.Fingerprint(g.Key)!=fingerprint)return false;
            Commit(new(id,owner,g.Machine,g.Key,p.Desktop,[]));
            p.Accepted=true;
            return true;
        }
    }
    internal bool Start(Greeting g,string secret,out Pending? pending){
        lock(gate){
            Trim();
            pending=null;
            if(saved.TryGetValue(g.Host,out var s))return s.Key==g.Key&&s.Machine==g.Machine;
            if(g.View!=Guid.Empty||!invitations.TryGetValue(g.Host,out var p)||p.Proposed!=null||p.Hash!=Wire.Hash(secret))return false;
            p.Proposed=g;pending=p;return true;
        }
    }
    internal bool Waiting(Pending p){lock(gate){return invitations.ContainsKey(p.Id)&&p.Until>Now&&!p.Accepted;}}
    internal Connection? Connect(Greeting g){
        lock(gate){
            if(!saved.TryGetValue(g.Host,out var s)||s.Key!=g.Key||s.Machine!=g.Machine)return null;
            invitations.Remove(g.Host);
            if(connected.Remove(g.Host,out var old))old.Stop.Cancel();
            return connected[g.Host]=new(s);
        }
    }
    internal void Disconnect(Connection c){
        lock(gate){
            c.Stop.Cancel();
            if(connected.GetValueOrDefault(c.Host.Id)==c)connected.Remove(c.Host.Id);
        }
    }
    static bool CanClose(Connection c,string item,Guid key)=>c.Ready&&key!=Guid.Empty&&
        c.Host.Apps.ContainsKey(item)&&c.Items.Any(i=>i.Id==item&&i.Running&&i.Restriction==null&&i.CloseKey==key);
    internal Task<bool>? ForceClose(Guid owner,Guid host,string item,Guid key){
        lock(gate){
            if(!connected.TryGetValue(host,out var c)||c.Host.Owner!=owner||
               c.Closing!=null||!CanClose(c,item,key))return null;
            var pending=c.Closing=new(item,key,Now.AddSeconds(5));
            return pending.Result.Task;
        }
    }
    // Keep only published icons, within a per-host budget. Missing artwork in
    // partial inventories must not erase the last image or imply availability.
    const int IconBudget = 1024 * 1024;
    static int RemainingIconSpace(Dictionary<string,Published> apps) =>
        IconBudget - apps.Values.Sum(app => app.Icon?.Length ?? 0);

    void RememberIcons(Registration host, Entry[] items)
    {
        Dictionary<string,Published>? updated = null;
        int? remaining = null;
        foreach (var item in items)
        {
            if (item.Icon is not { } icon || !host.Apps.TryGetValue(item.Id, out var app) ||
                icon == app.Icon) continue;
            remaining ??= RemainingIconSpace(host.Apps);
            int growth = icon.Length - (app.Icon?.Length ?? 0);
            if (growth > remaining) continue;
            remaining -= growth;
            updated ??= new(host.Apps);
            updated[item.Id] = app with { Icon = icon };
        }
        if (updated != null) Commit(host with { Apps = updated });
    }

    internal Order Poll(Connection c,Status status){
        lock(gate){
            if(c.Stop.IsCancellationRequested)throw new OperationCanceledException();
            c.Seen=Now;
            c.ClientBuild=status.ClientBuild;
            c.PendingBuild=status.PendingBuild;
            c.State=status.State is "Ready" or "Locked" or "Disconnected" or "Unavailable" ?status.State:"Unavailable";
            bool Waiting(Visit visit) => c.State=="Locked" && visit.AsAdmin &&
                links.Values.Any(l=>l.Control==c && l.Visit.Id==visit.Id && l.AwaitingConsent);
            if(!c.Ready)Cancel(v=>v.Host==c.Host.Id && !Waiting(v));
            if(status.Items!=null){
                if(status.Items.Length>2048||status.Items.Any(i=>i.Id.Length!=64||!i.Id.All(char.IsAsciiHexDigit)||
                   i.Name.Length is <1 or >160||i.Name.Any(char.IsControl)||i.Restriction is not (null or "Approve on PC" or "Attach on PC" or "Open on PC")||i.Kind is not ("Start menu" or "Running window" or "Built in" or "Manual" or "Windows apps")||
                   (i.Icon!=null&&(i.Icon.Length>16000||!i.Icon.StartsWith("iVBOR")||i.Icon.Any(x=>!char.IsAsciiLetterOrDigit(x)&&x is not ('/' or '+' or '=')))))||
                   status.Items.DistinctBy(i=>i.Id).Count()!=status.Items.Length)throw new InvalidDataException();
                RememberIcons(c.Host, status.Items);
                c.Items=status.Items;
                c.Inventory=status.Inventory;
            }
            if(c.Closing is {} close){
                if(!close.Sent && Now<close.Until && CanClose(c,close.Item,close.Instance)){
                    close.Sent=true;
                    Cancel(v=>v.Host==c.Host.Id && v.Item==close.Item);
                    return new("ForceClose",close.Instance,close.Item);
                }
                // The agent takes a fresh snapshot after attempting a close.
                bool stopped=close.Sent&&c.Ready&&status.Items!=null&&
                    c.Items.Any(i=>i.Id==close.Item&&!i.Running);
                c.Closing=null;
                close.Result.TrySetResult(stopped);
            }
            if(status.Failed!=Guid.Empty&&links.TryGetValue(status.Failed,out var failed)&&failed.Control==c){
                failed.Stop.Cancel();c.Error="Window unavailable. Check the session and the approved application on the host.";
            }
            foreach(var link in links.Values.Where(x=>x.Control==c)){
                if(Waiting(link.Visit))continue;
                if(!c.Ready||!c.Items.Any(i=>i.Id==link.Visit.Item && i.Restriction==null)){link.Stop.Cancel();continue;}
                if(link.Offered||link.Stop.IsCancellationRequested)continue;
                if(link.Visit.AsAdmin && (link.Visit.Attempted || !c.Items.Any(i=>i.Id==link.Visit.Item && i.CanElevate && !i.Running))){
                    link.Stop.Cancel(); continue;
                }
                link.Offered=true;
                link.ReconnectOnly=link.Visit.Attempted||c.Items.Any(i=>i.Id==link.Visit.Item&&i.Running);
                link.Visit.Attempted=true;
                return new("Open",link.Id,link.Visit.Item,link.Visit.Codec,link.ReconnectOnly,link.Visit.AsAdmin);
            }
            return new("Live");
        }
    }
    // CE has one catalogue per instance. A published app can resume its paired
    // session for any authorised CE viewer. Only the pairing owner can resume
    // the desktop without requesting a particular app.
    static bool CanResume(Registration host, Guid viewer, string? item) =>
        item == null ? host.Owner == viewer : host.Apps.ContainsKey(item);

    internal bool CanResumeDesktop(Guid host, string? item, Guid viewer, Guid desktop, Guid desktopOwner)
    {
        lock (gate)
            return saved.TryGetValue(host, out var s) && s.Desktop == desktop && s.Owner == desktopOwner &&
                CanResume(s, viewer, item);
    }

    internal Connection? Resumable(Guid owner,Guid host,string? item){
        lock(gate){
            return connected.TryGetValue(host,out var c) && c.Host.Desktop!=null &&
                CanResume(c.Host,owner,item) && c.State=="Disconnected" &&
                !c.Stop.IsCancellationRequested && c.Seen>Now.AddSeconds(-8) ? c : null;
        }
    }
    internal bool SessionReady(Connection agent){
        lock(gate) return agent.Ready && connected.GetValueOrDefault(agent.Host.Id)==agent;
    }
    internal bool KeepSession(ref Connection agent,ref bool started,ref DateTimeOffset idle){
        lock(gate){
            // An idle updater must release its exclusive lock and control socket
            // before the replacement can authenticate. Hold just the existing RDP
            // transport across that gap. Viewer grants still die with the socket.
            var prior=agent.Host;
            if(!saved.TryGetValue(prior.Id,out var host) || host.Owner!=prior.Owner ||
               host.Key!=prior.Key || host.Desktop==null || host.Desktop!=prior.Desktop)return false;
            if(!connected.TryGetValue(prior.Id,out var current))
                return started && agent.State=="Ready" && Now-agent.Seen<TimeSpan.FromSeconds(45)
                    && Now-idle<TimeSpan.FromMinutes(2);
            agent=current;
            if(current.Stop.IsCancellationRequested || current.Seen<=Now.AddSeconds(-8))return false;
            // Yield to an ordinary RDP login. Never fight a disconnect by redialling.
            if(started && current.State=="Disconnected")return false;
            started |= current.Ready;
            if(links.Values.Any(l=>l.Control==current && !l.Stop.IsCancellationRequested))idle=Now;
            return Now-idle<TimeSpan.FromMinutes(2);
        }
    }
    internal HostCard[] List(Guid owner){
        lock(gate){
            return saved.Values.Where(s => s.Owner == owner || s.Apps.Count > 0).Select(s=>{
                var c=connected.GetValueOrDefault(s.Id);
                var items=(c?.Items??[]).ToDictionary(i=>i.Id);
                foreach (var (id, publication) in s.Apps)
                {
                    if (!items.TryGetValue(id, out var live))
                        items[id] = new(id, publication.Name, "Unavailable", publication.Icon, false);
                    else if (live.Icon == null && publication.Icon != null)
                        items[id] = live with { Icon = publication.Icon };
                }
                var state=c==null||c.Seen<Now.AddSeconds(-8)?"Offline":c.State;
                if (s.Owner != owner)
                {
                    // Never project the inventory, owner's activity, desktop ID, or management controls to a recipient.
                    var tiles = s.Apps.Select(pair =>
                        new Tile(items[pair.Key] with { CanElevate = false, CloseKey = null }, new Published(pair.Value.Name)));
                    return new HostCard(s.Id, s.Machine, state, "", tiles.ToArray(), null, null,
                        Shared: true, SharedResume: s.Desktop.HasValue);
                }
                return new HostCard(s.Id,s.Machine,state,Wire.Fingerprint(s.Key),items.Values.Select(i=>new Tile(i,s.Apps.GetValueOrDefault(i.Id))).ToArray(),c?.Error,s.Desktop,c?.Inventory==true,c?.ClientBuild??0,c?.PendingBuild??0);
            }).ToArray();
        }
    }
    void Cancel(Func<Visit,bool> match){
        foreach(var v in visits.Values.Where(match).ToArray())visits.Remove(v.Id);
        foreach(var l in links.Values.Where(x=>match(x.Visit)))l.Stop.Cancel();
    }
    public void Logout(string binding){
        lock(gate){
            Cancel(x=>x.Binding==binding);
            foreach(var p in invitations.Values.Where(x=>x.Binding==binding).ToArray())invitations.Remove(p.Id);
        }
    }
    internal bool Change(Guid owner,Guid id,string action,string item){
        lock(gate){
            if(!saved.TryGetValue(id,out var s)||s.Owner!=owner)return false;
            if(action=="revoke"){
                Commit(s,true);Cancel(x=>x.Host==id);
                if(connected.Remove(id,out var c))c.Stop.Cancel();
                return true;
            }
            var apps=new Dictionary<string,Published>(s.Apps);
            if(action=="publish"&&connected.TryGetValue(id,out var active)&&active.Ready&&
                active.Items.SingleOrDefault(x=>x.Id==item) is {Restriction:null} entry)
                apps.TryAdd(item, new(entry.Name, Icon: entry.Icon?.Length <= RemainingIconSpace(apps) ? entry.Icon : null));
            else if(action=="unpublish"&&apps.Remove(item)){}
            else if(action=="favourite"&&apps.TryGetValue(item,out var p))apps[item]=p with{Favourite=!p.Favourite};
            else return false;
            Commit(s with{Apps=apps});
            if (apps.Count != s.Apps.Count) notices?.Count(Notice.WorkspaceResource);
            if(action=="unpublish")Cancel(x=>x.Host==id&&x.Item==item);
            return true;
        }
    }
    // Window names are opaque browser targets, never grants or visit URLs.
    internal static string WindowName(Visit v) => "lms-app-" + Wire.Hash("window:" + v.Id)[..32];
    internal BrowserWindow[] Windows(Guid owner, string binding, DateTimeOffset revision)
    {
        lock (gate)
        {
            Trim();
            return links.Values.Where(l => !l.Stop.IsCancellationRequested &&
                    l.Visit.Owner == owner && l.Visit.Binding == binding && l.Visit.UserRevision == revision &&
                    l.Visit.Until > Now && saved.TryGetValue(l.Visit.Host, out var host) && host.Apps.ContainsKey(l.Visit.Item))
                .Select(l => Describe(l.Visit)).ToArray();
        }
    }
    internal BrowserWindow Describe(Visit v)
    {
        lock (gate)
        {
            var host = saved.GetValueOrDefault(v.Host);
            return new(WindowName(v), v.Host, v.Item, host?.Apps.GetValueOrDefault(v.Item)?.Name ?? "Application", host?.Machine ?? "");
        }
    }

    internal Visit? Open(Guid owner,string binding,DateTimeOffset revision,DateTimeOffset expires,Guid host,string item,string codec,bool asAdmin=false){
        lock(gate){
            Trim();
            if(expires<=Now||codec is not ("stock" or "patched" or "png")||!saved.TryGetValue(host,out var s)||
                !s.Apps.ContainsKey(item)||asAdmin && s.Owner!=owner||!connected.TryGetValue(host,out var active)||!active.Ready||
                active.Closing?.Item==item || !active.Items.Any(x=>x.Id==item && x.Restriction==null && (!asAdmin || x.CanElevate && !x.Running))||visits.Values.Count(x=>x.Owner==owner)>=64)return null;
            if (s.Owner == owner)
            {
                var apps=new Dictionary<string,Published>(s.Apps){[item]=s.Apps[item] with{Opened=Now.ToUnixTimeSeconds()}};
                Commit(s with{Apps=apps});
            }
            active.Error=null;
            var id=Guid.NewGuid();
            notices?.Count(Notice.WorkspaceOpened);
            return visits[id]=new(id,owner,binding,revision,expires,host,item,codec,asAdmin);
        }
    }
    internal Visit? Get(Guid id,Guid owner,string binding,DateTimeOffset revision){
        lock(gate){
            Trim();
            return visits.TryGetValue(id,out var v)&&v.Owner==owner&&v.Binding==binding&&v.UserRevision==revision?v:null;
        }
    }
    internal string? Issue(Visit v){
        lock(gate){
            if(!visits.ContainsKey(v.Id)||v.Until<=Now||v.AsAdmin && v.Attempted||links.Values.Any(x=>x.Visit.Id==v.Id))return null;
            var secret=Wire.Random();
            v.Ticket=Wire.Hash(secret);v.TicketExpiry=Now.AddSeconds(20);
            return secret;
        }
    }
    internal Link? Redeem(Visit v,string raw){
        lock(gate){
            if(!visits.ContainsKey(v.Id)||v.Until<=Now||v.TicketExpiry<=Now||v.Ticket!=Wire.Hash(raw)||
                !connected.TryGetValue(v.Host,out var c)||!c.Ready||!c.Host.Apps.ContainsKey(v.Item)||!c.Items.Any(i=>i.Id==v.Item && i.Restriction==null)||
                links.Values.Count(x=>x.Control==c)>=6||links.Values.Any(x=>x.Visit.Host==v.Host&&x.Visit.Item==v.Item))return null;
            v.Ticket=null;
            var link=new Link(v,c);
            links.Add(link.Id,link);
            return link;
        }
    }
    internal Link? Attach(Greeting g,WebSocket socket){
        lock(gate){
            if(!links.TryGetValue(g.View,out var l)||!l.Offered||l.Control.Host.Id!=g.Host||l.Control.Host.Key!=g.Key||
                !l.Control.Ready||l.Visit.Until<=Now||l.Stop.IsCancellationRequested||!l.Socket.TrySetResult(socket))return null;
            return l;
        }
    }
    internal void End(Link l){lock(gate){links.Remove(l.Id);l.Stop.Cancel();}}
}
