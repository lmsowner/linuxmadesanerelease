# Copyright (c) 2026 LMS Developer. All rights reserved.
"""One owned nftables table. Test sets expire in the kernel even when LMS stops."""
import ipaddress
import json
import pwd
import re
import subprocess
import sys

TABLE = 'inet lms_lan_isolation'


def command(*args, data=None):
    return subprocess.run(args, input=data, check=True, text=True, capture_output=True, timeout=5).stdout


def networks():
    values = ['10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '169.254.0.0/16',
              '224.0.0.0/4', '255.255.255.255/32', 'fc00::/7', 'fe80::/10', 'ff00::/8']
    for version in ('-4', '-6'):
        for route in json.loads(command('/usr/sbin/ip', '-j', version, 'route', 'show')):
            if route.get('gateway') or route.get('dev') == 'lo' or route.get('dst', 'default') == 'default':
                continue
            network = ipaddress.ip_network(route['dst'], strict=False)
            if network.prefixlen >= (8 if network.version == 4 else 24):
                values.append(str(network))
    parsed = [ipaddress.ip_network(v) for v in values]
    return [list(ipaddress.collapse_addresses(n for n in parsed if n.version == family)) for family in (4, 6)]


def rules(identifier, peers, temporary, ranges, timeout=120):
    if not re.fullmatch('[0-9a-f]{32}', identifier):
        raise ValueError()
    tag = ('test_' if temporary else 'kept_') + identifier
    lines = [f'create table {TABLE}', f'add chain {TABLE} {tag}']
    for family, addresses in zip([4, 6], ranges):
        expiry = f',timeout; timeout {timeout}s' if temporary else ''
        lines.append(f'add set {TABLE} lan{family} {{ type ipv{family}_addr; flags interval{expiry}; }}')
        lines.append(f'add element {TABLE} lan{family} {{ ' + ', '.join(map(str, addresses)) + ' }')
    for hook in ['output', 'forward']:
        lines.append(f'add chain {TABLE} {hook} {{ type filter hook {hook} priority 5; policy accept; }}')
        start = f'add rule {TABLE} {hook} '
        lines.append(start + 'ct direction reply ct state established,related return')
        if hook == 'output':
            lines.append(start + 'oifname "lo" return')
            lines.append(start + 'udp sport 68 udp dport 67 return')
            lines.append(start + 'udp sport 546 udp dport 547 return')
            lines.append(start + 'meta l4proto ipv6-icmp icmpv6 type { nd-router-solicit, nd-neighbor-solicit, nd-neighbor-advert } return')
            if peers:
                uid = pwd.getpwnam('linuxmadesane').pw_uid
                for peer in peers:
                    ip = ipaddress.ip_address(peer)
                    family = 'ip' if ip.version == 4 else 'ip6'
                    lines.append(start + f'{family} daddr {ip} tcp dport 5444 meta skuid {uid} socket cgroupv2 level 2 "system.slice/linux-made-sane.service" return')
        lines.extend([start + 'ip daddr @lan4 counter drop', start + 'ip6 daddr @lan6 counter drop'])
    return '\n'.join(lines) + '\n'


def status():
    tables = json.loads(command('/usr/sbin/nft', '-j', 'list', 'tables'))['nftables']
    if not any(t.get('table', {}).get('name') == TABLE.split()[1] and t['table']['family'] == 'inet' for t in tables):
        return 'off'
    data = json.loads(command('/usr/sbin/nft', '-j', 'list', 'table', *TABLE.split()))['nftables']
    tags = [e['chain']['name'] for e in data if 'chain' in e and re.fullmatch('(test|kept)_[0-9a-f]{32}', e['chain']['name'])]
    if len(tags) != 1:
        raise ValueError()
    if tags[0].startswith('test_') and not any(obj.get('set', {}).get('elem') for obj in data):
        return 'expired'
    return tags[0]


def main():
    req = json.load(sys.stdin)
    action, identifier, peers = req['action'], req['id'], req['peers']
    previous = status()
    if action == 'status':
        print(previous)
        return
    batch = '' if previous == 'off' else f'delete table {TABLE}\n'
    if action == 'start' and previous in ('off', 'expired'):
        batch += rules(identifier, peers, True, networks())
    elif action == 'keep' and previous == 'test_' + identifier:
        batch += rules(identifier, peers, False, networks())
    elif action != 'remove' or previous not in ('test_' + identifier, 'kept_' + identifier):
        raise ValueError()
    command('/usr/sbin/nft', '-c', '-f', '-', data=batch)
    command('/usr/sbin/nft', '-f', '-', data=batch)
    print(status())


if __name__ == '__main__':
    main()
