# Copyright (c) 2026 LMS Developer. See LICENSE.md.
"""One-shot systemd worker. Receives only package names selected by VirtualSetup."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET

os.environ.update(LC_ALL="C", DEBIAN_FRONTEND="noninteractive", NEEDRESTART_MODE="l")
folder = Path("/var/lib/libvirt/images/lms-catalogue")
units = ("libvirtd.socket", "libvirtd-ro.socket", "libvirtd-admin.socket", "libvirtd.service",
         "virtlogd.socket", "virtlogd-admin.socket", "virtlockd.socket", "virtlockd-admin.socket",
         "virtlogd.service", "virtlockd.service")


def stage(name):
    # Only a short stage identifier leaves the worker. Progress is optional,
    # and a lost CE process must never interrupt setup or compensation.
    try:
        target = Path("/run/lms-virtualisation-setup/stage")
        temp = target.with_suffix(".new")
        temp.write_text(name, encoding="ascii")
        temp.chmod(0o644)
        temp.replace(target)
    except OSError:
        pass


def run(*args, optional=False, timeout=45):
    p = subprocess.run(args, stdout=subprocess.PIPE, text=True, timeout=timeout, check=not optional)
    return p.stdout.strip()


def virsh(*args):
    return run("virsh", "--connect", "qemu:///system", *args)


def state(unit):
    return (run("systemctl", "is-active", unit, optional=True) == "active",
            run("systemctl", "is-enabled", unit, optional=True) == "enabled")


def check():
    virsh("list", "--all", "--uuid")
    if ET.fromstring(virsh("capabilities")).find(".//domain[@type='kvm']") is None:
        raise RuntimeError("KVM unavailable")
    if folder.resolve() != folder:
        raise RuntimeError("Indirect storage")
    # Autodestroy ties this transient guest to the virsh connection, even if it exits early.
    with tempfile.TemporaryDirectory() as temp:
        xml = Path(temp) / "check.xml"
        xml.write_text("<domain type='kvm'><name>lms-check-" + uuid.uuid4().hex +
                       "</name><memory unit='MiB'>128</memory><vcpu>1</vcpu>"
                       "<cpu mode='host-passthrough'/><os><type>hvm</type></os></domain>")
        virsh("create", str(xml), "--paused", "--autodestroy")
        stage("disk")
        run("qemu-img", "create", "-f", "qcow2", temp + "/probe", "1M")
        run("qemu-img", "check", temp + "/probe")
    if state("libvirtd.socket") != (True, True):
        raise RuntimeError("Libvirt socket unavailable")


def restore(before, fresh, created, forwarding, routes):
    if created:
        folder.rmdir()  # never remove files placed there by another process
    if fresh and Path("/usr/bin/virsh").exists() and state("libvirtd.socket")[0]:
        if virsh("list", "--all", "--uuid") or virsh("pool-list", "--all", "--uuid"):
            raise RuntimeError("New libvirt resources found")
        networks = virsh("net-list", "--all", "--name").splitlines()
        if networks:
            if networks != ["default"]:
                raise RuntimeError("Additional network found")
            net = ET.fromstring(virsh("net-dumpxml", "default"))
            if (net.find("bridge").get("name") != "virbr0" or
                    net.find("ip").get("address") != "192.168.122.1" or
                    net.find("forward").get("mode") != "nat" or net.get("connections", "0") != "0"):
                raise RuntimeError("Network changed")
            uid = net.findtext("uuid")
            virsh("net-autostart", uid, "--disable")
            if uid in virsh("net-list", "--uuid").splitlines():
                virsh("net-destroy", uid)
    if fresh and not forwarding and Path("/proc/sys/net/ipv4/ip_forward").read_text().strip() == "1":
        if run("ip", "-4", "route", "show", "table", "all") != routes:
            raise RuntimeError("Host routes changed, check forwarding")
        run("sysctl", "-w", "net.ipv4.ip_forward=0")
    # Never stop the control plane of an existing running machine.
    if not fresh and not before["libvirtd.service"][0] and state("libvirtd.service")[0] and virsh("list", "--uuid"):
        raise RuntimeError("Existing machines need libvirt")
    for unit, (active, enabled) in before.items():
        now = state(unit)
        if now[1] and not enabled:
            run("systemctl", "disable", unit)
        if now[0] and not active:
            run("systemctl", "stop", unit)
    for unit, (active, enabled) in before.items():
        if enabled and not state(unit)[1]:
            run("systemctl", "enable", unit)
    if any(state(unit) != prior for unit, prior in before.items()):
        raise RuntimeError("Incomplete service rollback")


def main(packages):
    stage("prepare")
    before = {unit: state(unit) for unit in units}
    fresh = not Path("/usr/sbin/libvirtd").exists() and not any(a or b for a, b in before.values())
    if fresh and (Path("/etc/libvirt/qemu").exists() or Path("/run/libvirt/libvirt-sock").exists()):
        raise RuntimeError("Existing libvirt configuration needs review")
    flags = ["--no-remove", "--no-upgrade", "--no-install-recommends", "install", *packages]
    plan = run("apt-get", "--simulate", *flags).splitlines()
    if any(l.startswith(("Remv ", "Purg ")) or (l.startswith("Inst ") and l.split()[2].startswith("["))
           for l in plan) or sum(l.startswith("Inst ") for l in plan) != sum(l.startswith("Conf ") for l in plan):
        raise RuntimeError("Package plan changed")
    forwarding = Path("/proc/sys/net/ipv4/ip_forward").read_text().strip() == "1"
    routes = run("ip", "-4", "route", "show", "table", "all")
    created = False
    try:
        stage("packages")
        run("apt-get", "-y", *flags, timeout=1200)
        stage("service")
        run("systemctl", "enable", "--now", "libvirtd.socket")
        if folder.resolve() != folder:
            raise RuntimeError("Indirect storage")
        if not folder.exists():
            folder.mkdir(mode=0o755, parents=True)
            created = True
        if not folder.is_dir() or folder.stat().st_uid or folder.stat().st_mode & 0o022:
            raise RuntimeError("Unsafe image storage")
        stage("guest")
        check()
    except Exception:
        import traceback
        traceback.print_exc()
        stage("restore")
        restore(before, fresh, created, forwarding, routes)
        return 42
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
