# Copyright (c) 2026 LMS Developer. All rights reserved.
"""Run only through test-security-profiles.sh inside a disposable network namespace."""
import json
import os
import select
import subprocess as sp
import sys
import time
from pathlib import Path

if os.readlink('/proc/self/ns/net') == os.readlink('/proc/1/ns/net') or os.geteuid() != 0:
    sys.exit('Requires a disposable network namespace')
if set(os.listdir('/sys/class/net')) != {'lo'}:
    # sysfs can still reflect the outer namespace. Check the actual links via netlink.
    if {e['ifname'] for e in json.loads(sp.check_output(['ip', '-j', 'link']))} != {'lo'}:
        sys.exit('Expected only loopback')
from peer import Admission
from isolation import command, rules, status, networks, TABLE

first = '192.0.2.3'
second = '192.0.2.4'
policy = Admission([(first, b'a'), (second, b'b'), ('198.51.100.3', b'c')], ['198.51.100.0/24'])
assert not policy.admit('198.51.100.3', 0)
assert not policy.admit('192.0.2.5', 0)
for tick in range(240):
    assert policy.admit(first, tick * 0.25)
for tick in range(20):
    assert policy.admit(first, 60 + tick)
    policy.failed(first, 60 + tick)
assert not policy.admit(first, 138)
assert policy.admit(second, 138)
assert policy.admit(first, 139)
for i in range(59):
    assert policy.admit(first, 139)
assert not policy.admit(first, 139)
assert policy.admit(first, 149)
print('Enrolled addresses, CIDR deny precedence, normal traffic, burst limits and failure cooldown passed')


def cmd(action, name):
    return [sys.executable, '-I', 'peer.py', action, name]


def call(key, pin):
    data = json.dumps(["127.0.0.1", [certs[pin]], {"test": 42}]) + chr(10)
    client = sp.Popen(cmd("send", key), stdin=sp.PIPE, stdout=sp.PIPE, stderr=sp.PIPE, text=True)
    client.stdin.write(data)
    client.stdin.flush()
    return client


certs = {n: sp.check_output(cmd("create", n), text=True).strip() for n in 'abc'}
assert all(Path(n, 'key.pem').stat().st_mode & 0o077 == 0 for n in certs)
server = sp.Popen(cmd("listen", "a"), stdin=sp.PIPE, stdout=sp.PIPE, text=True)
try:
    server.stdin.write(json.dumps(["127.0.0.1", [certs["b"]], [["127.0.0.1"], []]]) + chr(10))
    server.stdin.flush()
    assert server.stdout.readline().strip() == "READY"
    client = call('b', 'a')
    assert select.select([server.stdout], [], [], 5)[0]
    hello = json.loads(server.stdout.readline())
    assert hello[1]["test"] == 42 and hello[2] == '127.0.0.1'
    server.stdin.write(json.dumps({"Success": True}) + chr(10))
    server.stdin.flush()
    assert json.loads(client.communicate(timeout=8)[0])["Success"]
    assert client.returncode == 0
    for who, pin in [('c', 'a'), ('b', 'c')]:
        client = call(who, pin)
        client.communicate(timeout=9)
        assert client.returncode != 0
    print("Mutual ML-DSA + hybrid TLS and wrong server / client pin rejection passed")
finally:
    server.kill()
    server.wait()

assert status() == 'off'
identifier = '0' * 32
for peers in [[], ['10.1.2.3']]:
    batch = rules(identifier, peers, True, networks(), 3)
    command('/usr/sbin/nft', '-f', '-', data=batch)
    assert status() == 'test_' + identifier
    time.sleep(3.3)
    assert status() == 'expired'
    command('/usr/sbin/nft', 'delete', 'table', *TABLE.split())
for action, expected in [('start', 'test_' + identifier), ('keep', 'kept_' + identifier), ('remove', 'off')]:
    args = {'id': identifier, 'action': action, 'peers': []}
    assert command(sys.executable, '-I', 'isolation.py', data=json.dumps(args)).strip() == expected
print('LAN isolation, restricted peer exception syntax, kernel expiry, keep and removal passed')
