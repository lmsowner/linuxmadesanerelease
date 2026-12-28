# Guided security checks

Open **Security → Quick check** to see the host's current settings. Choosing a profile only changes the recommendations. The package and vulnerability cards use saved results. Run a fresh check in Updates when the saved information is missing or stale.

- **Low** recommends closing direct root access and requiring LMS sign-in on untrusted networks. You can keep convenient access on a trusted LAN.
- **Medium** adds a default-deny inbound host firewall. Review existing rules and choose the listening ports clients need. Internet-facing hosts get a firewall recommendation at every level.
- **High** adds LMS sign-in on internal networks, key-based SSH defaults, and an optional LAN isolation test. Check individual SSH account exceptions separately.

A private gateway suggests a router. It cannot establish whether a firewall is filtering incoming traffic. Flag forwarding if a router exposes this machine. Check public IPv6, published containers, tunnels, upstream firewalls and access at forwarding destinations independently.

## Test access before keeping a change

1. Have a separate recovery console available. Connect to the host directly. Keep the original browser window and SSH session open.
2. Select **Review test** for one recommendation. If SSH is affected, start a fresh SSH login with a named administrator from the browser's client address. For the key policy, verify a key login. Check sudo access yourself.
3. Start the two-minute test. Open Quick check in a fresh window from the same address. For LMS sign-in, use a private window and authenticate again with a passkey or Authenticator. If prompted, repeat the SSH login from that computer. A reused SSH connection does not provide a new login event.
4. Check the services you rely on and select **Verify and keep** in the new window. If anything fails, revert from the original window or let the test expire. Check the resulting configuration. Use your recovery console if automatic restoration fails.

LMS checks the recent local SSH journal for a completed login with the expected user and address. A jump host, shared NAT, proxy, different address family or unavailable journal can make verification unreliable. A matching address alone does not establish device identity. Existing account-specific SSH requirements can take priority over defaults.

## Ports and address lists

Use **Review firewall ports** on the relevant service or Firewall page. This shows current non-loopback TCP and UDP listeners, including unrelated services. Limit the source to the clients that need access. Check each selection before testing it. Choosing all listeners and any source can expose administrative or temporary services. A standalone import into active UFW uses the shorter firewall rollback timer. Edit or remove old allowances in Firewall after testing replacement ports.

The client shown in **Who can connect** is the source address LMS observed for your browser session. A VPN or proxy can change it. The server interface picker filters the inventory. An **All interfaces** row still grants the selected source access on every server address. **Select shown** adds only the rows matching the current filters. The process and service description come from the socket owner and local service metadata. If ownership is unavailable, verify the service before allowing it.

## Limit access to LMS web addresses

1. Open **Security → Address lists**. Add a list of IP ranges, countries, continents or a feed. Leave the host traffic actions off for an LMS-only list.
2. Under **LMS interface access**, choose **Add rule** and select one or more local IP addresses. These rules follow the selected addresses. Review them after an address change. Lists update with their saved feeds and geographic data.
3. Choose **Allow only** to require a match or leave it empty to retain normal access. **Block** takes precedence. The usual sign-in rules still apply.
4. Start the two-minute test, check each affected address and keep the rules. If the current address is affected, open the provided link in a fresh window on the same device and confirm there. Revert manually or let the test expire to restore saved rules. Keep a separate recovery path.

The filter uses the TCP peer and local destination of new LMS web requests, including Tailscale. It ignores forwarded headers. A proxy can appear as the client. Loopback remains available for recovery and local proxy routes. Apply Edge Gateway policies separately. Existing live connections can continue until reconnect. SSH and other services are unaffected.

Active Defence traffic actions are independent. With firewall hooks enabled they can filter the whole host, with separate exemptions for trusted management networks, loopback and Tailscale.

## Certificate enrolment

The optional peer channel carries signed LMS management checks only. Both hosts need Python 3 and OpenSSL 3.5+ with TLS 1.3, X25519MLKEM768 and ML-DSA-65. Portal, SSH, application and browser traffic keep their existing transports.

1. Establish and verify the management registration in **Hosts**. Sign in with a passkey or Authenticator on both machines.
2. In **Security → Post-quantum protection**, create a certificate on each host. Exchange only the public certificates. Compare each SHA-256 fingerprint using an independently trusted channel.
3. On the receiving host, save its private listener address and enrol the incoming registration with the source IP and certificate. Only allow TCP 5444 from intended peers. Blocked CIDRs take precedence.
4. On the sending host, enrol the outgoing registration with the destination IP and certificate. Select **Verify**. Repeat in the other direction if needed.

A pinned registration requires a matching certificate and a valid signed management response. If a registration changes, verify it and enrol again. Removing a pin permits the standard signed transport again. Revoke the underlying registration to remove trust. Certificates are valid for one year. Plan replacement before expiry. Protect the local private key and the LMS data directory.

The signed HTTPS endpoint and the certificate listener each apply a one-minute cooldown after 20 failed checks from a source in a minute. Other clients have separate failure histories. Shared source addresses can share the cooldown. The HTTPS endpoint caps concurrent checks at 12 per address and 64 overall. The private listener limits concurrent exchanges to two per address and eight total, and limits attempts to 60 per address and 240 total in ten seconds. These are capacity limits for management checks. They do not limit dashboard traffic or protect an upstream connection against saturation.

## Optional LAN isolation

High can test an nftables restriction on outgoing and forwarded traffic to private, shared, link-local, multicast and detected local ranges. It can interrupt local DNS, storage, SSH, container networking and forwarding. Replies and essential network setup remain possible. Check routes again after network changes. This control cannot contain a privileged process that can change the host firewall or protect against every route to a LAN service.

Choose no peers to apply no management exceptions. Each selected outgoing peer needs a verified certificate before the test and again before confirmation. The exception requires the LMS service account, the LMS systemd cgroup, the selected address and TCP 5444. No general SSH exception is added. The kernel expires test sets automatically. **Keep until reboot** keeps this table for the running boot only. **Stop isolation** removes it earlier. Check host-specific firewall persistence tools separately.
