// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.NativeWorkspace;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Web.Services;
using LinuxMadeSane.Web.Services.RemoteDesktop;
using LinuxMadeSane.Web.Workspace;
using System.Security.Cryptography;

namespace LinuxMadeSane.Web.NativeWorkspace;

internal static class Transport
{
    static readonly SemaphoreSlim Handshakes=new(32);
    static async Task<bool> OwnerEnabled(IServiceScopeFactory factory, Guid owner, CancellationToken token)
    {
        // The paired device has proved its own key. A network-owned host has
        // no personal account. Each browser is separately checked below.
        if (owner == Guid.Empty) return true;
        await using var scope = factory.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<ISecurityUserStore>().GetAsync(owner, token);
        return user?.IsEnabled == true;
    }
    // Only the device path runs outside the interactive CE login redirect.
    internal static async Task Agent(HttpContext context,string origin){
        if(!context.Request.IsHttps||"https://"+context.Request.Host!=origin||WorkspaceEndpoints.OnHost(context)||
           !context.WebSockets.IsWebSocketRequest||context.Request.Headers.ContainsKey("Origin")||
           context.WebSockets.WebSocketRequestedProtocols is not ["lms-native-v1"]||!Handshakes.Wait(0)){
            context.Response.StatusCode=403;return;
        }
        bool held=true;
        try{
            var services=context.RequestServices;
            var registry=services.GetRequiredService<ApplicationDirectory>();
            var factory=services.GetRequiredService<IServiceScopeFactory>();
            using var socket=await context.WebSockets.AcceptWebSocketAsync("lms-native-v1");
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            stop.CancelAfter(10000);
            var token=stop.Token;
            var g=await Wire.Read<Greeting>(socket,token);
            if(g.Nonce.Length!=64||g.Key.Length>220||g.Machine.Length is <1 or >64||g.Machine.Any(char.IsControl))return;
            var identity=services.GetRequiredService<LocalInstanceIdentityService>();
            var ce=await identity.GetOrCreateAsync(token);
            var nonce=Wire.Random();
            string Payload(string role)=>Wire.Transcript(origin,ce.PublicKey,g,nonce,role);
            await Wire.Send(socket,new Challenge(nonce,Convert.ToBase64String(await identity.SignAsync(ce,Payload("server"),token))),token);
            var proof=await Wire.Read<Proof>(socket,token);
            if(!Wire.Verify(g.Key,Payload("agent"),proof.Signature)||!registry.Start(g,proof.Secret,out var pending)){
                await Wire.Send(socket,new Order("Denied"),token);return;
            }
            Handshakes.Release();held=false;
            if(g.View!=Guid.Empty){
                var view=registry.Attach(g,socket);
                if(view==null)return;
                try{
                    await Wire.Send(socket,new Order("Attached",view.Id,view.Visit.Item,view.Visit.Codec,view.ReconnectOnly,view.Visit.AsAdmin),token);
                    view.Ready.TrySetResult(true);
                    stop.CancelAfter(Timeout.Infinite);
                    using var both=CancellationTokenSource.CreateLinkedTokenSource(token,view.Stop.Token);
                    await Task.Delay(Timeout.Infinite,both.Token);
                }finally{view.Stop.Cancel();}
                return;
            }
            while(pending!=null&&registry.Waiting(pending)){
                stop.CancelAfter(10000);
                await Wire.Send(socket,new Order("Pending"),token);
                await Wire.Read<Status>(socket,token);
            }
            var control=registry.Connect(g);
            if(control==null){await Wire.Send(socket,new Order("Denied"),token);return;}
            try{
                using var connected=CancellationTokenSource.CreateLinkedTokenSource(token,control.Stop.Token);
                var ct=connected.Token;
                DateTimeOffset check=DateTimeOffset.MinValue;
                long revision=0;
                var package=new FileInfo(Path.Combine(services.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
                    "Resources","ApplicationWorkspace",Endpoints.Client));
                await Wire.Send(socket,new Order("Approved"),ct);
                while(true){
                    stop.CancelAfter(9000);
                    var status=await Wire.Read<Status>(socket,ct,3_000_000);
                    if(DateTimeOffset.UtcNow>=check){
                        if(!await OwnerEnabled(factory,control.Host.Owner,ct))return;
                        check=DateTimeOffset.UtcNow.AddSeconds(4);
                        // A change is only a prompt to fetch the signed manifest.
                        // The timestamp is never an install decision or a URL.
                        package.Refresh();
                        revision=package.Exists ? package.LastWriteTimeUtc.Ticks : 0;
                    }
                    var order=registry.Poll(control,status);
                    if(order.State=="Live" && status.ClientBuild>0)order=order with{PackageRevision=revision};
                    await Wire.Send(socket,order,ct);
                    await Task.Delay(150,ct);
                }
            }finally{registry.Disconnect(control);}
        }catch(Exception ex)when(ex is not OutOfMemoryException){
            context.RequestServices.GetRequiredService<ILogger<ApplicationDirectory>>().LogDebug("Agent closed ({Failure})",ex.GetType().Name);
        }finally{if(held)Handshakes.Release();}
    }
    internal static async Task Browser(HttpContext context,ApplicationDirectory registry,Visit visit){
        var web=context.WebSockets;
        if(!web.IsWebSocketRequest||web.WebSocketRequestedProtocols is not ["windowlab",var raw]||raw.Length!=64||
          registry.Redeem(visit,raw) is not {} link){context.Response.StatusCode=403;return;}
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,link.Stop.Token);
        try{
            using var browser=await web.AcceptWebSocketAsync("windowlab");
            stop.CancelAfter(TimeSpan.FromSeconds(visit.AsAdmin ? 90 : 25));
            var ct=stop.Token;
            var host=await link.Socket.Task.WaitAsync(ct);
            await link.Ready.Task.WaitAsync(ct);
            var remaining=visit.Until-DateTimeOffset.UtcNow;
            if(remaining<=TimeSpan.Zero)return;
            stop.CancelAfter(remaining);
            var factory = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
            var address = context.Connection.RemoteIpAddress?.ToString();
            var hostname = context.Request.Host.Host;
            async Task<bool> ValidViewer()
            {
                await using var scope = factory.CreateAsyncScope();
                var valid = await RemoteDesktopAuthorizer.ValidViewerAsync(
                    scope.ServiceProvider.GetRequiredService<ISecurityUserStore>(),
                    scope.ServiceProvider.GetService<ITrustedNetworkAccessService>(),
                    visit.Owner, visit.UserRevision, address, hostname, ct);
                if (!valid) registry.Logout(visit.Binding);
                return valid;
            }
            async Task Monitor()
            {
                do { await Task.Delay(4000, ct); } while (await ValidViewer());
            }
            if (!await ValidViewer()) return;
            var input=Forward(browser,host,true,visit.Codec,ct);
            var graphics=Forward(host,browser,false,visit.Codec,ct);
            var monitor=Monitor();
            await Task.WhenAny(input,graphics,monitor);
            stop.Cancel();browser.Abort();host.Abort();
            await Task.WhenAll(input,graphics,monitor);
        }catch(Exception ex)when(ex is not OutOfMemoryException){
            context.RequestServices.GetRequiredService<ILogger<ApplicationDirectory>>().LogDebug("Window closed ({Failure})",ex.GetType().Name);
        }finally{registry.End(link);}
    }
    static async Task Forward(WebSocket source,WebSocket target,bool input,string codec,CancellationToken token){
        byte[] buffer=new byte[input?1024:65536];
        int total=0,count=0;
        long reset=Environment.TickCount64;
        while(true){
            var message=await source.ReceiveAsync(buffer.AsMemory(),token);
            if(message.MessageType==WebSocketMessageType.Close)return;
            int n=message.Count;
            total=checked(total+n);
            if(input){
                if(!message.EndOfMessage||message.MessageType!=WebSocketMessageType.Text||n==0)return;
                if(Environment.TickCount64-reset>1000){reset=Environment.TickCount64;count=0;}
                if(++count>250)return;
                var command=Encoding.UTF8.GetString(buffer,0,n);
                var op=command.Split(',')[0];
                if(op=="v")continue;
                if(op=="au" && command is not ("au,0" or "au,1"))return;
                if(op is not ("au" or "a" or "kf" or "take" or "release" or "resize" or "text" or "key" or "click" or "press" or "lift" or "wheel" or "move" or "up" or "down"))return;
            }else if(message.MessageType==WebSocketMessageType.Text){
                if(!message.EndOfMessage||n>4096)return;
                using var doc=JsonDocument.Parse(buffer.AsMemory(0,n));
                var obj=doc.RootElement;
                if(obj.GetProperty("t").GetString() is not ("state" or "hello" or "paused"))return;
            }else if(total==n && n>0 && buffer[0]==2){
                // Single Opus packet. Never accept audio or binary uploads from a viewer.
                if(!message.EndOfMessage || n is <2 or >1276)return;
            }else if(total>52000000||total==n&&(n==0||codec!="png"&&buffer[0]!=1))return;
            using var send=CancellationTokenSource.CreateLinkedTokenSource(token);
            send.CancelAfter(5000);
            await target.SendAsync(buffer.AsMemory(0,n),message.MessageType,message.EndOfMessage,send.Token);
            if(message.EndOfMessage)total=0;
        }
    }
}
