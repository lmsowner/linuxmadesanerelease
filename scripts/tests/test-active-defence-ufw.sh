#!/usr/bin/env bash

# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.

# Isolated Linux integration test. All firewall changes occur inside a disposable container.
set -euo pipefail
cd "$(dirname "$0")/../.."
qa=$(mktemp -d)
prefix=lms-defence-test-$$
target=$prefix-server
manager=$prefix-admin
testclient=$prefix-client
network=$prefix-network
image=$prefix:local
cleanup() {
    docker rm -f "$target" "$manager" "$testclient" >/dev/null 2>&1 || true
    docker network rm "$network" >/dev/null 2>&1 || true
    docker image rm "$image" >/dev/null 2>&1 || true
    rm -rf "$qa"
}
trap cleanup EXIT
docker build -q -t "$image" - <<'DOCKERFILE'
FROM ubuntu:24.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -qq -y ufw iproute2 python3 systemd openssh-server >/dev/null && rm -rf /var/lib/apt/lists/*
DOCKERFILE
docker network create --internal "$network" >/dev/null
docker run -d --rm --name "$target" --network "$network" --privileged --cgroupns=private --tmpfs /run --tmpfs /run/lock "$image" /lib/systemd/systemd >/dev/null
docker run -d --rm --name "$manager" --network "$network" "$image" sleep 900 >/dev/null
docker run -d --rm --name "$testclient" --network "$network" "$image" sleep 900 >/dev/null
for i in {1..20}; do docker exec "$target" systemctl show-environment >/dev/null 2>&1 && break; sleep 1; done
docker exec "$target" ufw --force enable
ip() { docker inspect -f "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}" "$1"; }
managed=$(ip "$target")
trusted=$(ip "$manager")
client=$(ip "$testclient")
docker cp "$PWD/src/LinuxMadeSane.Infrastructure/Services/Infrastructure/Recovery/lms_defence_ufw.py" "$target:/tmp/helper.py"
docker exec "$target" sh -c 'mkdir -p /etc/linuxmadesane; systemctl start ssh.socket; ufw allow 22/tcp; ufw allow 23456/tcp; ufw allow 23457/tcp'
docker exec "$manager" ssh-keygen -q -t ed25519 -N '' -f /tmp/qa
docker exec "$manager" cat /tmp/qa.pub | docker exec -i "$target" sh -c 'mkdir -p -m700 /root/.ssh; cat >>/root/.ssh/authorized_keys; chmod 600 /root/.ssh/authorized_keys'
docker exec "$manager" ssh -i /tmp/qa -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o ControlPersist=900 -M -S /tmp/qa-ssh -fnN "root@$managed"
docker exec -d "$target" /usr/sbin/sshd -D -p 23456 -o PidFile=/run/lms-test-sshd.pid
docker exec -d "$target" python3 -m http.server 23457
request() { { printf '[]\n'; cat src/LinuxMadeSane.Infrastructure/Services/Infrastructure/Recovery/lms_defence_ufw.py; } | docker exec -i "$target" python3 -I /tmp/helper.py "$@"; }
policy=$(printf '{"mode":"Lockdown","managementSources":["%s"],"recoveryPort":22,"sshPort":23456,"containmentSources":["%s"],"lockdownPorts":[23457],"blockSeconds":30,"maxBlockSeconds":90,"escalate":true}' "$trusted" "$client")
if request block "$client"; then exit 15; fi
# Runtime management inventory takes priority over a conflicting lockdown setting.
if printf '{"addresses":[],"ports":[23457]}\n' | docker exec -i "$target" python3 -I /tmp/helper.py configure "$policy"; then exit 17; fi
request configure "$policy"
if request portal-block "$client"; then exit 16; fi
can_connect() { docker exec "$testclient" python3 -c "import socket;socket.create_connection(('$managed',$1),1).close()" >/dev/null 2>&1; }
rules() { docker exec "$target" ufw show added; }
rules >"$qa"/rules-before
docker exec "$target" ufw status | grep -q 'Status: active'
can_connect 23456
can_connect 23457
if request block "$trusted"; then exit 10; fi
# Simulate process death after UFW has installed the rule, before the post-change check.
docker exec -i "$target" sh -c 'cat >/tmp/crash.py' <<'PYTHON'
import importlib.util, os, sys
spec = importlib.util.spec_from_file_location("helper","/tmp/helper.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)
original = h.preflight
calls = []
def crash(*args):
    if calls: os._exit(99)
    calls.append(True)
    original(*args)
h.preflight = crash
h.main()
PYTHON
{ printf '[]\n'; cat src/LinuxMadeSane.Infrastructure/Services/Infrastructure/Recovery/lms_defence_ufw.py; } | docker exec -i "$target" python3 -I /tmp/crash.py block "$client" && exit 14

if can_connect 23456; then exit 11; fi
docker exec "$manager" ssh -S /tmp/qa-ssh "root@$managed" true
docker exec "$target" systemctl is-active linux-made-sane-defence-expiry.timer
for i in {1..32}; do if can_connect 23456; then break; fi; sleep 1; done
can_connect 23456
request block "$client"
id=$(docker exec "$target" python3 -c 'import json;a=json.load(open("/var/lib/lms-active-defence/actions.json"))[0];print(a["id"])')
request extend "$id"
request remove "$id"
request lockdown
if can_connect 23457; then exit 12; fi
id=$(docker exec "$target" python3 -c 'import json;print(json.load(open("/var/lib/lms-active-defence/actions.json"))[0]["id"])')
docker exec "$manager" ssh -i /tmp/qa -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null "root@$managed" true
request confirm "$id"
docker exec "$target" python3 -I /var/lib/lms-active-defence/recovery.py expire
if can_connect 23457; then exit 13; fi
request remove "$id"
can_connect 23457
rules >"$qa"/rules-after
diff -u "$qa"/rules-before "$qa"/rules-after
