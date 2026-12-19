// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Connect.Protocol.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Services;

internal static class ActiveDefenceBaseline
{
    // stat() only. No private keys, password hashes, sudoers contents or home directory files are read.
    // Fixed, root-owned directories. Do not follow links supplied by local users.
    private static readonly (string Kind, string[] Paths)[] Files =
    [
        ("privileged-account-change", ["@accounts"]),
        ("user-keys-change", ["@userkeys"]),
        ("ssh-policy-change", ["/etc/ssh/sshd_config", "/etc/ssh/sshd_config.d"]),
        ("sudo-policy-change", ["/etc/sudoers", "/etc/sudoers.d"]),
        ("ufw-change", ["/etc/ufw"]),
        ("managed-keys-change", ["/etc/ssh/linuxmadesane/local-users/authorized_keys"])
    ];

    public static async Task<DefenceMinute> ObserveAsync(LinuxMadeSaneDbContext db, ILinuxCommandRunner runner, DefenceMinute minute, CancellationToken ct)
    {
        var signals = minute.Signals.ToList();
        var partial = minute.Limited;
        foreach (var (kind, paths) in Files)
        {
            // Optional components can be absent. Test presence with the privileged runner; a restricted
            // directory must not be mistaken for an empty set based on the LMS process's own access.
            var snapshot = await runner.RunAsync(new("python3", ["-I", "-c", Metadata, ..paths], true,
                TimeSpan.FromSeconds(4), "Observe security configuration metadata") { OutputTailCharacters = 128 }, false, ct);
            var snapshotValue = snapshot.StandardOutput.Trim();
            var writable = snapshotValue.EndsWith(":w", StringComparison.Ordinal);
            var digest = writable ? snapshotValue[..^2] : snapshotValue;
            if (snapshot.ExitCode != 0 || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) { partial = true; continue; }
            await CompareAsync(kind, snapshotValue);
        }
        var listeners = await runner.RunAsync(new("ss", ["-H", "-lntu"], false, TimeSpan.FromSeconds(4), "Observe listening ports")
            { OutputTailCharacters = 100000 }, false, ct);
        if (listeners.ExitCode == 0 && listeners.StandardOutput.Length < 100000)
        {
            var ports = LocalUfwFirewallService.ParseListeningPorts(listeners.StandardOutput);
            var text = string.Join('\n', ports.Select(p => $"{p.Protocol} {p.Port} {p.Destination}").Order(StringComparer.Ordinal));
            await CompareAsync("listener-change", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        }
        else partial = true;

        return minute with { Limited = partial || signals.Count > 24, Signals = signals.Take(24).ToArray() };

        async Task CompareAsync(string kind, string digest)
        {
            var key = "defence:baseline:" + kind;
            var state = await db.InfrastructureStates.FindAsync([key], ct);
            var encoded = JsonSerializer.Serialize(digest);
            if (state?.Json == encoded) return;
            var risk = kind switch
            {
                "ssh-policy-change" => "world-writable-sshd",
                "sudo-policy-change" => "world-writable-sudoers",
                _ => null
            };
            bool newlyUnsafe = risk != null && digest.EndsWith(":w", StringComparison.Ordinal) &&
                JsonSerializer.Deserialize<string>(state?.Json ?? "null")?.EndsWith(":w", StringComparison.Ordinal) != true;
            if (newlyUnsafe)
                signals.Insert(0, new(kind, "", 1) { Risk = risk });

            if (state is null) db.InfrastructureStates.Add(new() { Key = key, Json = encoded, UpdatedAtUtc = DateTimeOffset.UtcNow });
            else
            {
                if (!newlyUnsafe)
                {
                    var label = kind;
                    if (kind == "managed-keys-change" && await db.Database.SqlQuery<int>($"SELECT EXISTS(SELECT 1 FROM local_user_access_policies WHERE julianday(UpdatedAtUtc)>julianday({state.UpdatedAtUtc})) AS Value").SingleAsync(ct) != 0)
                        label = "lms-keys-change";
                    signals.Add(new(label, "", 1));
                }
                state.Json = encoded;
                state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    private const string Metadata = """
        import os, sys, stat, hashlib
        digest = hashlib.sha256()
        def record(path, meta):
            digest.update(os.fsencode(path) + b'\0')
            digest.update(repr((meta.st_dev, meta.st_ino, meta.st_mode, meta.st_uid, meta.st_gid, meta.st_size, meta.st_ctime_ns)).encode() + b'\0')
        paths = sys.argv[1:]
        if paths == ["@accounts"]:
            with open("/etc/group") as groups:
                members = set()
                gids = set()
                for line in groups:
                    name, _, gid, users = line.strip().split(":", 3)
                    if name in ("wheel","sudo","admin") or gid == "0":
                        members.update(users.split(","))
                        gids.add(gid)
                        digest.update(repr((name,gid,sorted(users.split(",")))).encode())
            with open("/etc/passwd") as accounts:
                for line in accounts:
                    user, _, uid, gid, _, home, shell = line.strip().split(":",6)
                    if uid == "0" or gid in gids or user in members:
                        digest.update(repr((user,uid,gid,home,shell)).encode())
            paths = []
        if paths == ["@userkeys"]:
            flags = os.O_DIRECTORY | os.O_NOFOLLOW | os.O_RDONLY
            with open("/etc/passwd") as accounts:
                for index,line in enumerate(accounts):
                    if index >= 2048: sys.exit(2)
                    home = line.rstrip().split(":")[5]
                    if home != "/root" and not (home.startswith("/home/") and home.count("/")==2 and home[6:] not in (".","..","")): continue
                    parent = os.open("/", flags)
                    try:
                        for part in [*home.strip("/").split("/"), ".ssh"]:
                            child = os.open(part, flags, dir_fd=parent)
                            os.close(parent)
                            parent = child
                        for name in ("authorized_keys","authorized_keys2"):
                            try: record(home + "/.ssh/" + name, os.stat(name, dir_fd=parent, follow_symlinks=False))
                            except FileNotFoundError: pass
                    except (FileNotFoundError,NotADirectoryError): pass
                    finally: os.close(parent)
            paths = []
        writable = False
        for path in paths:
            try: meta = os.lstat(path)
            except FileNotFoundError: continue
            if path in ("/etc/ssh/sshd_config", "/etc/sudoers") and stat.S_ISREG(meta.st_mode):
                writable = bool(meta.st_mode & stat.S_IWOTH)
            if stat.S_ISDIR(meta.st_mode):
                with os.scandir(path) as directory:
                    entries = []
                    for entry in directory:
                        if len(entries) >= 2048: sys.exit(2)
                        entries.append(entry.name)
                for name in sorted(entries):
                    item = os.path.join(path, name)
                    record(item, os.lstat(item))
            else: record(path, meta)
        print(digest.hexdigest() + (":w" if writable else ""))
        """;
}
