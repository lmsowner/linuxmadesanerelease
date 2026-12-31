// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace LinuxMadeSane.Infrastructure.Services.SshForwards;

// The managed SSH and OpenSSH clients share OpenSSH's host-and-port identity namespace.
internal sealed class ManagedSshHostTrust(string directory, string host, int port)
{
    private string FileName => Path.Combine(directory, "known_hosts");
    private string Endpoint
    {
        get
        {
            var name = host.Trim().Trim('[', ']').ToLowerInvariant();
            SshForwardDefinition.Host(name, "SSH server");
            if (name.IndexOfAny(['*', '?', '!', '|', '#']) >= 0)
                throw new InvalidOperationException("Use a single SSH hostname or IP address.");
            return port == 22 ? name : $"[{name}]:{port}";
        }
    }

    // ssh-keygen understands hashed names, aliases, wildcards and non-default ports.
    private string[][] Entries()
    {
        var endpoint = Endpoint;
        if (!File.Exists(FileName)) return [];
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-F", endpoint, "-f", FileName }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot read LMS SSH host identities.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var error = errors.GetAwaiter().GetResult();
        if (process.ExitCode == 1 && output.Length == 0 && error.Length == 0) return [];
        if (process.ExitCode != 0 || error.Length != 0) throw new IOException("Cannot verify the LMS known_hosts file.");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#')).Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToArray();
    }

    public void PreferRecordedAlgorithms(ConnectionInfo info)
    {
        var names = Entries().Where(row => row.Length >= 3 && !row[0].StartsWith('@')).Select(row => row[1]).ToHashSet();
        if (names.Count == 0) return;
        bool Known(string algorithm) => names.Contains(algorithm) ||
            (algorithm is "rsa-sha2-512" or "rsa-sha2-256" && names.Contains("ssh-rsa"));
        var algorithms = info.HostKeyAlgorithms.OrderByDescending(pair => Known(pair.Key)).ToArray();
        info.HostKeyAlgorithms.Clear();
        foreach (var pair in algorithms) info.HostKeyAlgorithms.Add(pair.Key, pair.Value);
    }

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ".host-key.lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 35 or 32)
            { await Task.Delay(40, token).ConfigureAwait(false); }
        }
    }

    internal bool IsRecorded(byte[] key) => MatchesRecordedKey(Entries(), key, Convert.ToBase64String(key));

    internal void Verify(byte[] key)
    {
        var encoded = Convert.ToBase64String(key);
        if (MatchesRecordedKey(Entries(), key, encoded)) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var guard = LockAsync(timeout.Token).GetAwaiter().GetResult();
        if (MatchesRecordedKey(Entries(), key, encoded)) return;
        var length = key.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(key) : 0;
        if (length is <= 0 or > 128 || key.Length <= 4 + length) throw new SshConnectionException("Invalid SSH host public key.");
        var algorithm = Encoding.ASCII.GetString(key, 4, length);
        if (algorithm.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '@' and not '.'))
            throw new SshConnectionException("Invalid SSH host-key algorithm.");
        using var file = new FileStream(FileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (file.Length > 0) { file.Seek(-1, SeekOrigin.End); if (file.ReadByte() != '\n') file.WriteByte((byte)'\n'); }
        file.Write(Encoding.ASCII.GetBytes($"{Endpoint} {algorithm} {encoded}\n"));
        file.Flush(true);
    }

    private bool MatchesRecordedKey(string[][] rows, byte[] key, string encoded)
    {
        if (rows.Any(row => row.Length >= 4 && row[0] == "@revoked" && row[3] == encoded))
            throw new SshConnectionException($"SSH host key revoked for {Endpoint}.");
        if (rows.Any(row => row.Length >= 3 && !row[0].StartsWith('@') && row[2] == encoded)) return true;
        if (rows.Length != 0)
        {
            var fingerprint = Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
            throw new SshConnectionException($"SSH host identity mismatch for {Endpoint}. Presented SHA256:{fingerprint}. Verify the host key at the server console before updating LMS known_hosts.");
        }
        return false;
    }

    // Let OpenSSH negotiate and record the first key itself. Serialize that first write with SSH.NET,
    // then release the lock as soon as it is recorded, even for a long-lived forwarding process.
    internal async Task<Process> StartNativeAsync(Func<Task<Process>> start, CancellationToken token)
    {
        if (Entries().Length != 0) return await start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var guard = await LockAsync(timeout.Token);
        if (Entries().Length != 0) return await start();
        var process = await start();
        try
        {
            while (!process.HasExited && Entries().Length == 0) await Task.Delay(100, timeout.Token);
            return process;
        }
        catch
        {
            if (!process.HasExited) process.Kill(true);
            process.Dispose();
            throw;
        }
    }
}
