// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Infrastructure.Services.SshForwards;
using System.Text;
using System.Text.Json;

namespace LinuxMadeSane.Web.Services.Virtualisation;

internal static class GuestIdentity
{
    internal static string PublicKey(JsonElement result)
    {
        var bytes = result.GetProperty("buf-b64").GetBytesFromBase64();
        if (bytes.Length is > 0 and < 1024 && result.GetProperty("count").GetInt32() == bytes.Length)
        {
            var blob = SshForwardStore.ParsePublicHostKey(Encoding.ASCII.GetString(bytes));
            return "ssh-ed25519 " + Convert.ToBase64String(blob);
        }
        throw new InvalidOperationException("The guest did not supply an Ed25519 public host key.");
    }

    // The guest agent is reached through libvirt, independently of guest IP, DNS and SSH.
    // No caller can choose a file, command or mode. No trust is stored until explicit confirmation.
    internal static async Task<string> ReadAsync(Guid id, VirtualCommand cmd)
    {
        async Task<JsonElement> Agent(string operation, object args)
        {
            var json = JsonSerializer.Serialize(new { execute = operation, arguments = args });
            var response = await cmd.Run("virsh", ["--connect", "qemu:///system", "qemu-agent-command",
                id.ToString(), "--timeout", "4", json], "Read public SSH identity from the guest agent", 6);
            using var doc = JsonDocument.Parse(response);
            return doc.RootElement.GetProperty("return").Clone();
        }
        var handle = (await Agent("guest-file-open", new { path = "/etc/ssh/ssh_host_ed25519_key.pub", mode = "r" })).GetInt64();
        try { return PublicKey(await Agent("guest-file-read", new { handle, count = 1024 })); }
        finally
        {
            var cleanup = JsonSerializer.Serialize(new { execute = "guest-file-close", arguments = new { handle } });
            await cmd.Run("virsh", ["--connect", "qemu:///system", "qemu-agent-command", id.ToString(), "--timeout", "4", cleanup],
                "Close public host key", 6);
        }
    }
}
