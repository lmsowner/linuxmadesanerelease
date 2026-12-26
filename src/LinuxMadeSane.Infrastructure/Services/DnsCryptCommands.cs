// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Infrastructure.Services;

// Fixed commands only. Settings travel on stdin, never as executable shell text.
internal static class DnsCryptCommands
{
    public const string Preamble = """
        set -eu
        umask 022
        unit=linux-made-sane-dnscrypt.service
        file=/etc/systemd/system/$unit
        dir=/usr/local/lib/linux-made-sane-dnscrypt
        bin=$dir/dnscrypt-proxy
        conf=/etc/linux-made-sane-dnscrypt.toml
        acl=/etc/linux-made-sane-dnscrypt.nft
        if [ -e "$acl" ] && ! grep -qx 'create table inet lms_dnscrypt' "$acl"; then
            echo "LMS: Existing DNS firewall file is not managed by LMS." >&2
            exit 1
        fi
        fail() { echo "LMS: $*" >&2; exit 1; }
        [ -d /run/systemd/system ] || fail "DNSCrypt requires a Linux host running systemd."
        if [ -e "$file" ]; then
            grep -qx '# Managed by LMS DNSCrypt' "$file" || fail "The DNSCrypt unit belongs to another installation."
        fi
        if [ -e "$conf" ]; then
            grep -q '^# LMS DNSCrypt ' "$conf" || fail "The DNSCrypt configuration belongs to another installation."
        fi
        isolated() {
            systemd-run --quiet --wait --pipe --collect -p DynamicUser=yes -p PrivateTmp=yes -p ProtectHome=yes \
                -p NoNewPrivileges=yes -p RuntimeMaxSec=45s "$@" </dev/null
        }
        policy_active() {
            /usr/sbin/nft list chain inet lms_dnscrypt lms_dns_clients >/dev/null 2>&1
        }
        policy_ready() {
            [ -s "$acl" ] || return 1
            expected=$(grep -c ' counter drop$' "$acl") || return 1
            actual=$(/usr/sbin/nft -n list chain inet lms_dnscrypt lms_dns_clients 2>/dev/null | grep -c ' drop$') || return 1
            [ "$actual" = "$expected" ]
        }
        listeners_ready() {
            if grep -qs '^ExecStartPre=+/usr/sbin/nft ' "$file"; then policy_ready || return 1; fi
            pid=$(systemctl show -p MainPID --value "$unit")
            [ "$pid" != 0 ] || return 1
            sockets=$(ss -H -lnutp "sport = :$1") || return 1
            shift
            for address do
                printf '%s\n' "$sockets" | awk -v ep="$address" -v proc="pid=$pid," '
                    $5 == ep && index($0, proc) { seen[$1]=1 }
                    END { exit !(seen["udp"] && seen["tcp"]) }
                ' || return 1
            done
        }
        probe() {
            timeout 8s systemd-run --quiet --wait --pipe --collect -p DynamicUser=yes -p PrivateTmp=yes -p ProtectHome=yes \
                -p NoNewPrivileges=yes -p RuntimeMaxSec=7s "$bin" -config "$conf" -resolve "example.org,$1" | grep -q '^IPv4 addresses:'
        }
        """;

    public const string Status = """
        if [ -x "$bin" ]; then echo installed; else echo absent; fi
        if systemctl is-active --quiet "$unit"; then
            if grep -qs '^ExecStartPre=+/usr/sbin/nft ' "$file" && ! policy_ready; then echo unprotected; else echo running; fi
        else
            echo stopped
        fi
        if systemctl is-enabled --quiet "$unit" 2>/dev/null; then echo enabled; else echo disabled; fi
        if [ -f "$conf" ]; then head -n 1 "$conf"; fi
        """;

    public const string Test = """
        listeners_ready "$@" || fail "DNS listeners or client restrictions are missing. Apply the settings again."
        probe "$2" || fail "No DNS answer from the saved listener. Check the chosen resolvers, relays and outbound network."
        """;

    public const string Stop = """
        systemctl disable --now "$unit" || fail "Could not stop and disable the LMS DNSCrypt service."
        """;

    public const string Remove = """
        if [ -e "$file" ]; then
            systemctl disable --now "$unit"
            systemctl clean --what=state "$unit" || fail "Could not clean DNSCrypt state. The service is stopped."
            rm -f "$file"
            systemctl daemon-reload
        fi
        rm -f "$conf" "$bin" "$acl"
        rmdir "$dir" 2>/dev/null || true
        """;

    private const string PrepareInput = """

        tmp=$(mktemp -d /run/lms-dnscrypt.XXXXXXXX)
        trap 'rm -rf "$tmp"' EXIT
        if [ "$#" -gt 1 ]; then
            IFS= read -r encoded
            printf '%s' "$encoded" | base64 -d >"$tmp/clients.nft"
        fi
        cat >"$tmp/candidate.toml"
        chmod 711 "$tmp"

        """;

    private const string Prepare = PrepareInput + """
        version=2.1.22
        case "$(uname -m)" in
            x86_64) arch=x86_64; sha=240242ade9fcaf4370f4fc4f8da4596bbd7ce07f88e586722aa01d2c627c6e96 ;;
            aarch64|arm64) arch=arm64; sha=771b7dfe2c3123866428a1ff0a72d927459c60f1512baeb224d8662c9df3bead ;;
            *) fail "LMS DNSCrypt supports Linux x64 and ARM64." ;;
        esac
        if [ ! -x "$bin" ] || [ "$(isolated "$bin" -version)" != "$version" ]; then
            url="https://github.com/DNSCrypt/dnscrypt-proxy/releases/download/$version/dnscrypt-proxy-linux_$arch-$version.tar.gz"
            isolated /usr/bin/curl -q -fsSL --proto '=https' --proto-redir '=https' --max-time 40 "$url" >"$tmp/package" ||
                fail "Could not download DNSCrypt. Check curl and outbound HTTPS access to GitHub."
            echo "$sha  $tmp/package" | sha256sum -c --status || fail "DNSCrypt download failed its checksum. Nothing was installed."
            tar -xzOf "$tmp/package" "linux-$arch/dnscrypt-proxy" >"$tmp/binary"
            install -d -m755 "$dir"
            install -m755 "$tmp/binary" "$bin.new"
            mv -f "$bin.new" "$bin"
        fi

        """;

    private const string ListProviders = """
        isolated "$bin" -config "$tmp/candidate.toml" -list-all -include-relays -json ||
            fail "The signed DNSCrypt lists could not be loaded. Check outbound HTTPS and try again."
        """;

    public const string ReadCatalog = PrepareInput + ListProviders;
    public const string Catalog = Prepare + ListProviders;

    public const string Apply = Prepare + """
        cat >"$tmp/service" <<'UNIT'
        # Managed by LMS DNSCrypt
        [Unit]
        Description=Linux Made Sane DNSCrypt proxy
        After=network-online.target
        Wants=network-online.target
        StartLimitIntervalSec=120
        StartLimitBurst=3

        [Service]
        ExecStart=/usr/local/lib/linux-made-sane-dnscrypt/dnscrypt-proxy -config /etc/linux-made-sane-dnscrypt.toml
        DynamicUser=yes
        StateDirectory=linux-made-sane-dnscrypt
        StateDirectoryMode=0700
        ProtectSystem=strict
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        NoNewPrivileges=yes
        RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6
        CapabilityBoundingSet=CAP_NET_BIND_SERVICE
        AmbientCapabilities=CAP_NET_BIND_SERVICE
        Restart=on-failure
        RestartSec=10

        [Install]
        WantedBy=multi-user.target
        UNIT
        changed=false
        if [ -s "$tmp/clients.nft" ]; then
            [ -x /usr/sbin/nft ] || fail "Network listeners require nftables to enforce client restrictions. Install nftables on this host first."
            if /usr/sbin/nft list table inet lms_dnscrypt >/dev/null 2>&1; then
                [ -s "$acl" ] && policy_active || fail "A different firewall table already uses the LMS DNSCrypt name."
            fi
            sed "s/inet lms_dnscrypt /inet lms_dnscrypt_check_$$ /g; s/inet lms_dnscrypt$/inet lms_dnscrypt_check_$$/" "$tmp/clients.nft" |
                /usr/sbin/nft --check -f - || fail "The DNS client restrictions could not be verified. No listeners were changed."
            cat >>"$tmp/service" <<'UNIT'

        [Unit]
        After=nftables.service tailscaled.service
        PartOf=nftables.service
        # A VPN address can take longer to appear than the normal startup limit.
        StartLimitIntervalSec=0

        [Service]
        RestartSec=30
        ExecStartPre=+/usr/sbin/nft -f /etc/linux-made-sane-dnscrypt.nft
        ExecStopPost=+/bin/sh -c 'if /usr/sbin/nft list chain inet lms_dnscrypt lms_dns_clients >/dev/null 2>&1; then /usr/sbin/nft delete table inet lms_dnscrypt; fi'
        UNIT
            cmp -s "$tmp/clients.nft" "$acl" || changed=true
        elif [ -s "$acl" ]; then
            changed=true
        fi
        cmp -s "$tmp/service" "$file" || changed=true
        cmp -s "$tmp/candidate.toml" "$conf" || changed=true
        active=false; enabled=false
        systemctl is-active --quiet "$unit" && active=true
        systemctl is-enabled --quiet "$unit" 2>/dev/null && enabled=true
        if ! $changed && $active && listeners_ready "$@"; then
            if ! $enabled; then systemctl enable "$unit"; fi
            exit 0
        fi
        command -v ss >/dev/null || fail "Install iproute2 to check the DNS listener port."
        occupied=$(ss -H -lnutp "sport = :$1") || fail "Unable to check the DNS port."
        oldpid=0
        if $active; then oldpid=$(systemctl show -p MainPID --value "$unit"); fi
        check_ports() {
            shift
            for address do
                if printf '%s\n' "$occupied" | awk -v ep="$address" -v proc="pid=$oldpid," '
                    index($0, proc) { next }
                    { addr=$5; sub(/%[^:]+:/, ":", addr) }
                    addr == ep || addr ~ /^\*:/ || (ep !~ /^\[/ && addr ~ /^0\.0\.0\.0:/) ||
                        (ep ~ /^\[/ && addr ~ /^\[::\]:/) { used=1 }
                    END { exit !used }
                '; then
                    fail "DNS address $address is already in use. Choose a different address or port. Existing services are unchanged."
                fi
            done
        }
        check_ports "$@"
        if [ -s "$acl" ]; then cp "$acl" "$tmp/old-clients"; fi
        if [ -e "$conf" ]; then cp "$conf" "$tmp/previous"; fi
        if [ -e "$file" ]; then cp "$file" "$tmp/old-unit"; fi
        rollback() {
            systemctl stop "$unit" || true
            if ! $enabled; then systemctl disable "$unit" || true; fi
            if [ -f "$tmp/old-clients" ]; then cp "$tmp/old-clients" "$acl"; else rm -f "$acl"; fi
            if [ -f "$tmp/previous" ]; then cp "$tmp/previous" "$conf"; else rm -f "$conf"; fi
            if [ -f "$tmp/old-unit" ]; then cp "$tmp/old-unit" "$file"; else rm -f "$file"; fi
            systemctl daemon-reload
            if $active; then systemctl restart "$unit"; fi
        }
        trap 'rollback; rm -rf "$tmp"' EXIT
        # Stop under the previous unit so its post-stop removes only the old policy.
        if $active; then systemctl stop "$unit"; fi
        if [ -s "$tmp/clients.nft" ]; then install -m644 "$tmp/clients.nft" "$acl"; else rm -f "$acl"; fi
        if ! cmp -s "$tmp/service" "$file"; then
            install -m644 "$tmp/service" "$file"
            systemctl daemon-reload
        fi
        install -m644 "$tmp/candidate.toml" "$conf"
        systemctl reset-failed "$unit" 2>/dev/null || true
        systemctl start "$unit" || fail "DNSCrypt could not start with the selected listener addresses and client restrictions."
        # Bound failed changes to three probes before restoring the old service.
        for attempt in 1 2 3; do
            sleep "$attempt"
            systemctl is-active --quiet "$unit" || fail "DNSCrypt could not start. Check the port and access to the signed lists."
            if listeners_ready "$@" && probe "$2"; then
                systemctl is-active --quiet "$unit" || break
                if ! $enabled; then systemctl enable "$unit"; fi
                trap 'rm -rf "$tmp"' EXIT
                exit 0
            fi
        done
        fail "DNSCrypt did not return a test answer. Check the port, outbound DNSCrypt access and provider selections."
        """;
}
