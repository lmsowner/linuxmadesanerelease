# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.
"""Root-owned systemd Accept=yes handler. No web, configuration or plugin imports."""
import grp
import json
import os
import pwd
import re
import socket
import struct
import subprocess
import sys
import time

REQUEST = re.compile(rb"LMS/1 (ROTATE|SYNC) local-journal ([0-9a-f]{32})\n")
MAX_BYTES = 64
# Transport access to the socket does not grant either operation.
ACTIONS = {
    "rotate": ("lms-journal-operators", "--rotate", "rotated"),
    "sync": ("lms-journal-sync", "--sync", "synced"),
}


def peer_uid(connection):
    credentials = connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i"))
    return struct.unpack("3i", credentials)[1]


def permitted(uid, operation="rotate"):
    # Require an explicitly listed local operator. A primary group, inherited
    # descriptor or web claim alone is insufficient.
    if uid <= 0 or operation not in ACTIONS:
        return False
    try:
        user = pwd.getpwuid(uid).pw_name
        return (user not in ("linuxmadesane", "linuxmadesane-runner", "nobody")
                and user in grp.getgrnam(ACTIONS[operation][0]).gr_mem)
    except (KeyError, OSError):
        return False


def audit(uid, operation, request, state):
    print(json.dumps(dict(operation=operation, resource="local-journal", uid=uid,
                          request=request, state=state, utc=int(time.time()))), file=sys.stderr, flush=True)


def read_request(connection):
    deadline = time.monotonic() + 2
    payload = bytearray()
    while len(payload) <= MAX_BYTES:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return None
        connection.settimeout(remaining)
        chunk = connection.recv(MAX_BYTES + 1 - len(payload))
        if not chunk:
            match = REQUEST.fullmatch(payload)
            return (match[1].decode("ascii").lower(), match[2].decode("ascii")) if match else None
        payload.extend(chunk)
    return None


def handle(connection):
    uid = -1
    operation, request = "invalid", None
    try:
        uid = peer_uid(connection)
        operation, request = read_request(connection) or ("invalid", None)
    except OSError:
        pass
    outcome = "denied"
    if request and permitted(uid, operation):
        _, flag, success = ACTIONS[operation]
        audit(uid, operation, request, "accepted")
        try:
            result = subprocess.run(
                ["/usr/bin/journalctl", flag], timeout=10, check=False,
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                cwd="/", env={"PATH": "/usr/bin", "LC_ALL": "C"}, close_fds=True)
            outcome = success if result.returncode == 0 else "unknown"
        except subprocess.TimeoutExpired:
            outcome = "unknown"
        except OSError:
            outcome = "unavailable"
    audit(uid, operation, request, outcome)
    try:
        connection.settimeout(1)
        connection.sendall(f"{request or '-'} {outcome}\n".encode("ascii"))
    except OSError:
        audit(uid, operation, request, "reply-lost")


if __name__ == "__main__":
    if len(sys.argv) != 1 or not sys.flags.isolated or os.geteuid() != 0 or sys.platform != "linux":
        sys.exit(1)
    with socket.socket(fileno=0) as client:
        if client.family != socket.AF_UNIX or client.type != socket.SOCK_STREAM:
            sys.exit(1)
        handle(client)
