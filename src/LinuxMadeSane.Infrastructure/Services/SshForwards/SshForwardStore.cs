// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Buffers.Binary;
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.Security;
namespace LinuxMadeSane.Infrastructure.Services.SshForwards;
public sealed record SshForwardStorageSettings(string DirectoryPath);
public sealed class SshForwardStore(SshForwardStorageSettings settings,
    NotificationEvents? notices = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string DirectoryPath => settings.DirectoryPath;
    // Accept only an Ed25519 public host key read independently at the guest
    // console. Use the same locked, mismatch-rejecting trust file as SSH/SFTP.
    public Task ConfirmConsoleKeyAsync(System.Net.IPAddress address, int port, string line, CancellationToken token)
    {
        if (port is < 1 or > 65535) throw new InvalidOperationException("Choose a valid SSH port.");
        var blob = ParsePublicHostKey(line);
        return Task.Run(() => new ManagedSshHostTrust(DirectoryPath, address.ToString(), port).Verify(blob), token);
    }

    // A connection review must never silently recreate a removed trust entry.
    public Task<bool> HasConsoleKeyAsync(System.Net.IPAddress address, int port, string line, CancellationToken token)
    {
        if (port is < 1 or > 65535) throw new InvalidOperationException("Choose a valid SSH port.");
        var blob = ParsePublicHostKey(line);
        return Task.Run(() => new ManagedSshHostTrust(DirectoryPath, address.ToString(), port).IsRecorded(blob), token);
    }

    public static byte[] ParsePublicHostKey(string line)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // The SSH wire format uses two length-prefixed strings.
        var blob = new byte[4 + 11 + 4 + 32];
        if (parts.Length < 2 || parts[0] != "ssh-ed25519" ||
            !Convert.TryFromBase64String(parts[1], blob, out var count) || count != blob.Length ||
            BinaryPrimitives.ReadUInt32BigEndian(blob) != 11 ||
            !blob.AsSpan(4, 11).SequenceEqual("ssh-ed25519"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(15)) != 32)
            throw new InvalidOperationException("Paste the Ed25519 public host key from the machine’s console.");
        return blob;
    }

    private string PathName => Path.Combine(DirectoryPath, "ssh-forwards.json");
    private readonly SemaphoreSlim diagnosticGate = new(1, 1);
    private string DiagnosticPath(Guid id) => Path.Combine(DirectoryPath, "ssh-forward-" + id.ToString("N") + "-diagnostics.json");
    public async Task<IReadOnlyList<SshForwardDiagnostic>> ReadDiagnosticsAsync(Guid id, CancellationToken token)
    {
        var path = DiagnosticPath(id);
        return File.Exists(path) ? JsonSerializer.Deserialize<SshForwardDiagnostic[]>(await File.ReadAllTextAsync(path, token), Json) ?? [] : [];
    }
    public async Task ClearDiagnosticsAsync(Guid id, CancellationToken token)
    {
        await diagnosticGate.WaitAsync(token);
        try { File.Delete(DiagnosticPath(id)); }
        finally { diagnosticGate.Release(); }
    }
    public async Task AppendDiagnosticAsync(Guid id, SshForwardDiagnostic entry, CancellationToken token)
    {
        await diagnosticGate.WaitAsync(token);
        var temporary = DiagnosticPath(id) + "." + Guid.NewGuid().ToString("N");
        try
        {
            // Keep the latest detail for each event type, rather than an accumulating retry log.
            entry = entry with { Detail = entry.Detail.Length > 4000 ? entry.Detail[..4000] : entry.Detail };
            var entries = (await ReadDiagnosticsAsync(id, token)).Where(x => x.State != entry.State).Append(entry).TakeLast(10).ToArray();
            Directory.CreateDirectory(DirectoryPath);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(entries, Json), token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, DiagnosticPath(id), true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); diagnosticGate.Release(); }
    }
    public async Task<IReadOnlyList<SshPortForward>> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(PathName)) return [];
        return JsonSerializer.Deserialize<SshPortForward[]>(await File.ReadAllTextAsync(PathName, token), Json)
            ?? throw new InvalidOperationException("The SSH forwards file is unreadable. Existing settings have not been replaced.");
    }
    public async Task WriteAsync(IEnumerable<SshPortForward> rules, CancellationToken token)
    {
        Directory.CreateDirectory(DirectoryPath);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = PathName + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(rules, Json), token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, PathName, true);
            notices?.Count(Notice.SshForward);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
