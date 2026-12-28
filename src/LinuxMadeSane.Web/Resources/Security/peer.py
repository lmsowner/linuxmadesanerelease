# Copyright (c) 2026 LMS Developer. All rights reserved.
"""Private LMS management transport. One bounded JSON request per mutually authenticated connection."""
import base64
import ctypes as c
import hashlib
import struct
import threading
import time
from collections import deque
import ipaddress
import json
import os
import socket
import ssl
import subprocess
import sys
import tempfile
from pathlib import Path

PORT = 5444
LIMIT = 16384
P, S, I, L = c.c_void_p, c.c_char_p, c.c_int, c.c_long
lib = c.CDLL("libssl.so.3")


def bind(name, result, *args):
    fn = getattr(lib, name)
    fn.argtypes, fn.restype = args, result
    return fn


method = bind("TLS_method", P)
ctx_new = bind("SSL_CTX_new", P, P)
ctx_free = bind("SSL_CTX_free", None, P)
ctrl = bind("SSL_CTX_ctrl", L, P, I, L, S)
verify = bind("SSL_CTX_set_verify", None, P, I, P)
trust = bind("SSL_CTX_load_verify_locations", I, P, S, S)
certificate = bind("SSL_CTX_use_certificate_file", I, P, S, I)
key = bind("SSL_CTX_use_PrivateKey_file", I, P, S, I)
new = bind("SSL_new", P, P)
free = bind("SSL_free", None, P)
set_fd = bind("SSL_set_fd", I, P, I)
connect = bind("SSL_connect", I, P)
accept = bind("SSL_accept", I, P)
verified = bind("SSL_get_verify_result", L, P)
group = bind("SSL_get0_group_name", S, P)
peer = bind("SSL_get0_peer_certificate", P, P)
digest = bind("X509_digest", I, P, P, P, c.POINTER(c.c_uint))
sha256 = bind("EVP_sha256", P)
read = bind("SSL_read", I, P, P, I)
write = bind("SSL_write", I, P, S, I)
clear_errors = bind("ERR_clear_error", None)


def require(ok):
    if not ok:
        raise ValueError("Peer authentication failed")


def context(directory, pins, server):
    ctx = ctx_new(method())
    require(ctx)
    try:
        # SSL_CTRL_SET_MIN/MAX_PROTO_VERSION, SET_GROUPS_LIST and SET_SIGALGS_LIST from openssl/ssl.h.
        for code in (123, 124):
            require(ctrl(ctx, code, 0x304, None) == 1)
        require(ctrl(ctx, 92, 0, b"X25519MLKEM768") == 1)
        require(ctrl(ctx, 98, 0, b"mldsa65") == 1)
        verify(ctx, 3 if server else 1, None)
        require(certificate(ctx, os.fsencode(directory / "cert.pem"), 1) == 1)
        require(key(ctx, os.fsencode(directory / "key.pem"), 1) == 1)
        with tempfile.NamedTemporaryFile(dir=directory) as anchors:
            for der in pins:
                anchors.write(ssl.DER_cert_to_PEM_cert(der).encode())
            anchors.flush()
            require(trust(ctx, os.fsencode(anchors.name), None) == 1)
        return ctx
    except Exception:
        ctx_free(ctx)
        raise


def receive(tls):
    data = bytearray()
    buf = c.create_string_buffer(4096)
    while len(data) <= LIMIT:
        n = read(tls, buf, len(buf))
        require(n > 0)
        data.extend(buf.raw[:n])
        if b'\n' in data:
            require(len(data) <= LIMIT and data.index(b'\n') == len(data) - 1)
            return json.loads(data, parse_constant=lambda _: require(False))
    raise ValueError("Message too long")


def send(tls, data):
    raw = json.dumps(data, separators=(',', ':')).encode() + b'\n'
    require(len(raw) <= LIMIT and write(tls, raw, len(raw)) == len(raw))


def exchange(sock, ctx, pins, request=None):
    clear_errors()
    tls = new(ctx)
    require(tls)
    try:
        sock.setblocking(True)
        for opt in (socket.SO_RCVTIMEO, socket.SO_SNDTIMEO):
            sock.setsockopt(socket.SOL_SOCKET, opt, struct.pack("ll", 4, 0))
        require(set_fd(tls, sock.fileno()) == 1)
        require((accept if request is None else connect)(tls) == 1)
        require(verified(tls) == 0 and group(tls) == b'X25519MLKEM768')
        leaf = peer(tls)
        value, size = c.create_string_buffer(32), c.c_uint()
        require(leaf and digest(leaf, sha256(), value, c.byref(size)) == 1 and size.value == 32)
        require(value.raw in pins)
        if request is None:
            message = receive(tls)
            with control:
                print(json.dumps([value.raw.hex().upper(), message, sock.getpeername()[0]]), flush=True)
                response = json.loads(sys.stdin.readline(LIMIT + 1))
            require(response is not None)
            send(tls, response)
        else:
            send(tls, request)
            return receive(tls)
    finally:
        free(tls)


control = threading.Lock()


class Admission:
    def __init__(self, sources, denies):
        self.allowed = {}
        for address, cert in sources:
            self.allowed.setdefault(ipaddress.ip_address(address), set()).add(hashlib.sha256(cert).digest())
        self.denied = [ipaddress.ip_network(value) for value in denies]
        self.recent = {ip: deque() for ip in self.allowed}
        self.total = deque()
        self.failures = {ip: deque(maxlen=20) for ip in self.allowed}
        self.until = {}
        self.lock = threading.Lock()

    def failed(self, address, now):
        ip = ipaddress.ip_address(address)
        with self.lock:
            if ip not in self.allowed or self.until.get(ip, 0) > now:
                return
            history = self.failures[ip]
            history.append(now)
            if len(history) == 20 and now - history[0] < 60:
                self.until[ip] = now + 60
                history.clear()

    def admit(self, address, now):
        ip = ipaddress.ip_address(address)
        if ip not in self.allowed or any(ip in net for net in self.denied):
            return None
        with self.lock:
            if self.until.get(ip, 0) > now:
                return None
        # Separate short capacity ceilings from penalties. Only failures cause cooldown.
        for queue, limit in [(self.recent[ip], 60), (self.total, 240)]:
            while queue and queue[0] <= now - 10:
                queue.popleft()
            if len(queue) >= limit:
                return None
        self.total.append(now)
        self.recent[ip].append(now)
        return self.allowed[ip]


def serve(sock, ctx, pins, slot, capacity, policy, address):
    # Limit the entire exchange, including slow partial reads.
    def expire():
        try:
            sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
    timer = threading.Timer(6, expire)
    try:
        timer.start()
        with sock:
            exchange(sock, ctx, pins)
    except (ValueError, OSError, RecursionError):
        policy.failed(address, time.monotonic())
    finally:
        timer.cancel()
        slot.release()
        capacity.release()


def main():
    import signal
    os.umask(0o077)
    mode, root = sys.argv[1:]
    directory = Path(root)
    if mode == "create":
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        if not (directory / "cert.pem").exists():
            require(not (directory / "key.pem").exists())
            with tempfile.TemporaryDirectory(dir=directory) as temp:
                subprocess.run(["/usr/bin/openssl", "req", "-x509", "-newkey", "ML-DSA-65", "-nodes",
                                "-subj", "/CN=LMS peer", "-days", "365", "-addext", "basicConstraints=critical,CA:FALSE",
                                "-addext", "keyUsage=critical,digitalSignature", "-addext", "extendedKeyUsage=serverAuth,clientAuth",
                                "-keyout", "key.pem", "-out", "cert.pem"], check=True, cwd=temp, capture_output=True)
                for file in ["key.pem", "cert.pem"]:
                    os.replace(Path(temp) / file, directory / file)
        der = ssl.PEM_cert_to_DER_cert((directory / "cert.pem").read_text())
        ctx_free(context(directory, [der], False))
        print(base64.b64encode(der).decode())
        return
    address, certs, message = json.loads(sys.stdin.readline(1024 * 1024))
    ip = ipaddress.ip_address(address)
    pins = [base64.b64decode(text, validate=True) for text in certs]
    ctx = context(directory, pins, mode == "listen")
    hashes = {hashlib.sha256(cert).digest() for cert in pins}
    if mode == "send":
        signal.alarm(8)
        with socket.create_connection((str(ip), PORT), timeout=4) as sock:
            print(json.dumps(exchange(sock, ctx, hashes, message)))
        return
    require(mode == "listen")
    sources, blocked = message
    policy = Admission(zip(sources, pins, strict=True), blocked)
    capacity = threading.BoundedSemaphore(8)
    slots = {ip: threading.BoundedSemaphore(2) for ip in policy.allowed}
    # Terminate if LMS exits, including while no connections are arriving.
    parent = os.getppid()
    require(parent != 1)
    require(c.CDLL(None).prctl(1, signal.SIGTERM, 0, 0, 0) == 0 and os.getppid() == parent)
    with socket.create_server((str(ip), PORT), family=socket.AF_INET if ip.version == 4 else socket.AF_INET6, backlog=8) as listener:
        print("READY", flush=True)
        while True:
            sock, client = listener.accept()
            allowed = policy.admit(client[0], time.monotonic())
            if not allowed or not capacity.acquire(False):
                sock.close()
                continue
            slot = slots[ipaddress.ip_address(client[0])]
            if not slot.acquire(False):
                capacity.release()
                sock.close()
                continue
            threading.Thread(target=serve, args=(sock, ctx, allowed, slot, capacity, policy, client[0]), daemon=True).start()


if __name__ == "__main__":
    main()
