// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Models;

public static class SshAuthorizedKeyInstallCommandBuilder
{
    public static string Build(string publicKey)
    {
        var entry = publicKey.Trim();
        if (entry.Length == 0 || entry.Any(c => char.IsControl(c) && c != '\t'))
            throw new ArgumentException("Choose one OpenSSH public key.");
        // Whitespace inside a quoted authorized_keys option is significant.
        var normalizedKey = SshKeyMaterialClassifier.LooksLikePublicKey(entry) ? NormalizeSingleLine(entry) : entry;
        var quotedKey = QuoteShellSingle(normalizedKey);
        return $"(set -eu; public_key={quotedKey}; " + """
            fingerprint=$(printf '%s\n' "$public_key" | ssh-keygen -E sha256 -lf - | awk 'NR==1 {print $2}'); test -n "$fingerprint";
            auth_dir="$HOME/.ssh"; auth_file="$auth_dir/authorized_keys"; umask 077; mkdir -p "$auth_dir"; chmod 700 "$auth_dir";
            exec 9>>"$auth_file"; chmod 600 "$auth_file";
            if command -v flock >/dev/null; then flock -w 15 9; else
            lock="$auth_dir/.lms-authorized-keys.lock"; mkdir "$lock" || { echo 'Another key installation is in progress.' >&2; exit 1; }; trap 'rmdir "$lock"' EXIT; fi;
            if ssh-keygen -E sha256 -lf "$auth_file" 2>/dev/null | awk -v key="$fingerprint" '$2==key {found=1} END {exit !found}'; then
            echo 'LMS public key already installed'; else
            if [ -s "$auth_file" ] && [ "$(tail -c 1 "$auth_file" | wc -l)" -eq 0 ]; then printf '\n' >&9; fi;
            printf '%s\n' "$public_key" >&9; echo 'LMS public key installed'; fi)
            """.ReplaceLineEndings(" ");
    }

    private static string NormalizeSingleLine(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string QuoteShellSingle(string value) =>
        $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";
}
