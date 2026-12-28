// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LinuxMadeSane.NativeWorkspace;

// Only opaque catalogue identities cross the boundary. Paths, PIDs and HWNDs stay local.
public record Invitation(string Origin,Guid Host,string InstanceKey,string Secret,string? Certificate);
public record Greeting(Guid Host,Guid View,string Nonce,string Key,string Machine);
public record Challenge(string Nonce,string Signature);
public record Proof(string Signature,string Secret);
public record Entry(string Id,string Name,string Kind,string? Icon,bool Running,string? Restriction=null,bool CanElevate=false,Guid? CloseKey=null);
public record Status(string State,Entry[]? Items=null,string? Error=null,Guid Failed=default,bool Inventory=false,long ClientBuild=0,long PendingBuild=0);
public record Order(string State,Guid View=default,string? Item=null,string? Codec=null,bool ReconnectOnly=false,bool AsAdmin=false,long PackageRevision=0);
public static class Wire
{
    public const string Root="/application-workspace";
    public const string Agent=Root+"/agent";
    public static string Random()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Fingerprint(string key)=>Hash(key)[..24];
    public static string Transcript(string origin,string instanceKey,Greeting greeting,string challenge,string role)=>
        JsonSerializer.Serialize(new object[]{"lms-window-v1",role,origin,instanceKey,greeting,challenge});
    public static bool Verify(string pub,string data,string signature)
    {
        using var key=ECDsa.Create();
        var bytes=Convert.FromBase64String(pub);
        key.ImportSubjectPublicKeyInfo(bytes,out var read);
        return read==bytes.Length&&key.KeySize==256&&key.VerifyData(Encoding.UTF8.GetBytes(data),Convert.FromBase64String(signature),HashAlgorithmName.SHA256);
    }
    public static async Task Send(WebSocket socket,object value,CancellationToken token)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(value);
        if(bytes.Length>3_000_000)throw new InvalidDataException();
        await socket.SendAsync(bytes.AsMemory(),WebSocketMessageType.Text,true,token);
    }
    public static async Task<T> Read<T>(WebSocket socket,CancellationToken token,int limit=8192)
    {
        byte[] chunk=new byte[Math.Min(limit,16384)];
        using var result=new MemoryStream();
        while(true){
            var msg=await socket.ReceiveAsync(chunk.AsMemory(),token);
            if(msg.MessageType!=WebSocketMessageType.Text||result.Length+msg.Count>limit)throw new InvalidDataException();
            result.Write(chunk,0,msg.Count);
            if(msg.EndOfMessage)return JsonSerializer.Deserialize<T>(result.GetBuffer().AsSpan(0,(int)result.Length))??throw new InvalidDataException();
        }
    }
}
