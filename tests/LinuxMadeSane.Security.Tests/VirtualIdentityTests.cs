// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using System.Text;
using System.Text.Json;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualIdentityTests
{
    private static JsonElement Result(string value) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
        { ["buf-b64"] = Encoding.ASCII.GetBytes(value), ["count"] = value.Length });

    [Fact]
    public void ReadsOnlyAPublicEd25519HostKeyAndStripsGuestComment()
    {
        var blob = new byte[51];
        blob[3] = 11;
        "ssh-ed25519"u8.CopyTo(blob.AsSpan(4));
        blob[18] = 32;
        var line = "ssh-ed25519 " + Convert.ToBase64String(blob);
        Assert.Equal(line, GuestIdentity.PublicKey(Result(line + " user@host\n")));
        foreach (var bad in new[] { "ssh-rsa bad", "ssh-ed25519 malformed", "PRIVATE KEY", line + new string('z', 2000) })
            Assert.Throws<InvalidOperationException>(() => GuestIdentity.PublicKey(Result(bad)));
    }
}
