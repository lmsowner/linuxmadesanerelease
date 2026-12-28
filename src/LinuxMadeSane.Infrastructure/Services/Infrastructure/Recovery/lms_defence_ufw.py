"""LMS Active Defence. Only operate on UFW application profiles created by this helper."""
import fcntl
import ipaddress
import json
import os
from pathlib import Path
import re
import subprocess
import socket
import sys
import syslog
import tempfile
import time
import uuid

ROOT = Path("/var/lib/lms-active-defence")
POLICY = Path("/etc/linuxmadesane/active-defence.json")
UNITS = Path("/etc/systemd/system")
PROFILES = Path("/etc/ufw/applications.d")
UNIT = "linux-made-sane-defence-expiry"
STATE = ROOT / "actions.json"
HELPER = ROOT / "recovery.py"
MAX_ACTIONS = 32


def run(*args):
    p = subprocess.run(args, capture_output=True, timeout=12, text=True, env={"PATH":"/usr/sbin:/usr/bin:/sbin:/bin","LC_ALL":"C"})
    if p.returncode:
        raise ValueError(args[0] + " could not complete the requested operation")
    return p.stdout.strip()


def atomic(path, text, mode=0o600):
    fd, temp = tempfile.mkstemp(dir=path.parent)
    try:
        with os.fdopen(fd, "w") as output:
            os.fchmod(output.fileno(), mode)
            output.write(text)
            output.flush()
            os.fsync(output.fileno())
        os.replace(temp, path)
        directory = os.open(path.parent, os.O_RDONLY)
        try: os.fsync(directory)
        finally: os.close(directory)
    finally:
        Path(temp).unlink(missing_ok=True)


def save(actions):
    if actions: atomic(STATE, json.dumps(actions))
    else: STATE.unlink(missing_ok=True)


def audit(message):
    syslog.openlog("lms-active-defence")
    syslog.syslog(syslog.LOG_AUTHPRIV | syslog.LOG_NOTICE, message)


def policy():
    if not POLICY.exists():
        return {"mode":"Monitor"}
    info = POLICY.stat()
    if info.st_uid != 0 or info.st_mode & 0o022 or info.st_size > 12000:
        raise ValueError("The Active Defence policy must be root-owned and writable only by root")
    with POLICY.open() as f: config = json.load(f)
    if config.get("mode") not in ("Monitor", "Protect", "Lockdown"):
        raise ValueError("Invalid Active Defence mode")
    return config


def networks(config, key):
    values = config.get(key, [])
    if not isinstance(values, list) or not 1 <= len(values) <= 16:
        raise ValueError("Configure " + key + " before enabling containment")
    return [ipaddress.ip_network(x) for x in values]


def same_range(left, right):
    return left.version == right.version and left.overlaps(right)


def endpoint(text):
    ip, sep, port = text.rpartition(":")
    address = ipaddress.ip_address(ip.strip("[]").split("%")[0])
    return getattr(address, "ipv4_mapped", None) or address, int(port)


def preflight(config, scope, ports, lockdown, exclusions):
    recovery_port = config.get("recoveryPort", 22)
    protected = config.get("protectedPorts", [])
    if isinstance(exclusions,dict):
        protected = protected + exclusions["ports"]
        exclusions = exclusions["addresses"]
    if not isinstance(protected, list) or any(type(p) != int or not 1 <= p <= 65535 for p in protected):
        raise ValueError("Invalid management port configuration")
    if type(recovery_port) != int or not 1 <= recovery_port <= 65535:
        raise ValueError("Invalid recovery port")
    if not 1 <= len(ports) <= 8 or any(type(p) != int or not 1 <= p <= 65535 for p in ports):
        raise ValueError("Select between one and eight TCP ports")
    if set(ports).intersection(protected) or lockdown and set(ports).intersection([22, 80, 443, 5080, 5443, recovery_port]):
        raise ValueError("A selected port is reserved for management or an Edge Gateway route")
    listen_rows = run("ss","-Hltpn").splitlines()
    for port in ports:
        listeners = [row for row in listen_rows if row.split()[3].rpartition(":")[2] == str(port)]
        if not listeners: raise ValueError("The configured TCP port has no listening service")
        owners = set()
        for row in listeners:
            pids = re.findall(r"pid=(\d+)", row)
            if not pids: raise ValueError("Cannot verify the service owning the configured port")
            for pid in pids:
                owners.add(Path(os.readlink("/proc/"+pid+"/exe")).name.lower())
        if lockdown and (owners.intersection({"sshd","sshd-session","systemd","systemd-socket-proxyd","cloudflared","tailscaled","caddy","nginx","haproxy","traefik","apache2","httpd","dotnet","docker-proxy"}) or
                         any(name.startswith(("linuxmadesane","linux-made-sane")) for name in owners)):
            raise ValueError("A management, proxy or socket-activated service owns a selected port")
        if not lockdown:
            if owners == {"systemd"}:
                ssh_ports = {int(line.split()[1]) for line in run("sshd","-T").splitlines() if line.startswith("port ")}
                if port not in ssh_ports: raise ValueError("The socket is not a configured SSH port")
            elif not owners.issubset({"sshd","systemd"}) or "sshd" not in owners:
                raise ValueError("The protected SSH port must be served by OpenSSH")
    trusted = networks(config,"managementSources")
    allowed = networks(config,"containmentSources")
    # Exclusions also protect connected overlay networks and local interfaces.
    reserved = ["127.0.0.0/8","169.254.0.0/16","100.64.0.0/10","::1/128","fe80::/10","fd7a:115c:a1e0::/48","224.0.0.0/4","ff00::/8"]
    local = json.loads(run("ip","-j","address","show"))
    for iface in local:
        for addr in iface.get("addr_info", []):
            reserved.append(addr["local"])
    if not all(any(net.version == a.version and net.subnet_of(a) for a in allowed) for net in scope):
        raise ValueError("Source is outside the authorised containment policy")
    if any(same_range(net, safe) for net in scope for safe in [*trusted, *map(ipaddress.ip_network, reserved + exclusions)]):
        raise ValueError("The proposed change overlaps a management or excluded address")
    if not run("ufw","status").startswith("Status: active"):
        raise ValueError("Active Defence requires an already active UFW firewall")
    recovery = False
    for line in run("ss","-Htn","state","established").splitlines():
        fields = line.split()
        local_ip, port = endpoint(fields[-2])
        remote, _ = endpoint(fields[-1])
        if any(remote.version == n.version and remote in n for n in scope) and port in ports:
            raise ValueError("The proposed change targets an established connection")
        if port == recovery_port and any(remote.version == t.version and remote in t for t in trusted):
            recovery = True
    if not recovery:
        raise ValueError("Open a recovery connection from a configured trusted address before containment")
    return [*map(str, trusted), *reserved, *exclusions]


def watchdog(source):
    if not HELPER.exists() or HELPER.read_text() != source:
        atomic(HELPER, source)
    service = "[Unit]\nDescription=LMS containment expiry and rollback\nAfter=ufw.service\n[Service]\nType=oneshot\nExecStart=/usr/bin/python3 -I " + str(HELPER) + " expire\n"
    timer = "[Unit]\nDescription=LMS containment recovery watchdog\n[Timer]\nOnBootSec=10s\nOnUnitActiveSec=10s\nAccuracySec=1s\n[Install]\nWantedBy=timers.target\n"
    for suffix, contents in ((".service", service), (".timer", timer)):
        path = UNITS / (UNIT + suffix)
        if not path.exists() or path.read_text() != contents:
            atomic(path, contents, 0o644)
            run("systemctl","daemon-reload")
    run("systemctl","enable","--now",UNIT+".timer")
    run("systemctl","is-active","--quiet",UNIT+".timer")


def profile(action):
    return "LMSDefence-" + action["id"]


def active_rules(action):
    return [line for line in run("ufw","show","added").splitlines() if profile(action) in line.split()]


def table_name(action):
    if not re.fullmatch("[a-f0-9]{32}", action["id"]):
        raise ValueError("Invalid SSH protection identifier")
    return "lms_ssh_" + action["id"]


def nft_batch(lines):
    result = subprocess.run(["nft", "-f", "-"], input="\n".join(lines) + "\n",
                            capture_output=True, text=True, timeout=30)
    if result.returncode:
        raise ValueError("nftables could not apply the SSH protection rules")


def geo_networks(source, kind, code):
    try:
        import location
        db = location.Database(location.DATABASE_PATH)
    except (ImportError, OSError) as exc:
        raise ValueError("Install IPFire location with its Python bindings and update its database on this machine") from exc
    if not 0 <= time.time() - db.created_at <= 45 * 86400:
        raise ValueError("Update the IPFire location database on this machine")
    with open(os.path.join(os.path.dirname(location.DATABASE_PATH), "signing-key.pem")) as key:
        if not db.verify(key): raise ValueError("The IPFire location database signature could not be verified")
    try: entry = db.lookup(source)
    except OSError: entry = None
    if not entry or not entry.country_code:
        raise ValueError("This machine cannot determine the country for this source")
    if kind == "country":
        if entry.country_code != code:
            raise ValueError("The machine and Portal disagree about the source country")
        countries = [code]
    else:
        country = db.get_country(entry.country_code)
        if not country or country.continent_code != code:
            raise ValueError("The machine and Portal disagree about the source region")
        countries = [c.code for c in db.countries if c.continent_code == code]
    if not countries:
        raise ValueError("No countries match the selected region")
    return location_intervals(db.networks, set(countries))


def location_intervals(records, selected):
    # libloc enumerates the prefix tree parent-first. Emit disjoint ranges
    # using the most specific country's verdict, including nested exclusions.
    stack = []
    cursor = 0
    family = None
    def advance(stop):
        nonlocal cursor
        while stack and cursor < stop:
            end, include = stack[-1]
            limit = min(end, stop)
            if include and cursor < limit: yield family, cursor, limit - 1
            cursor = limit
            if cursor == end: stack.pop()
        cursor = stop
    def segments():
        nonlocal family
        for record in records:
            if record.family != family:
                if stack: yield from advance(stack[0][0])
                family = record.family
            start = int.from_bytes(socket.inet_pton(family, record.first_address), "big")
            end = int.from_bytes(socket.inet_pton(family, record.last_address), "big") + 1
            yield from advance(start)
            while stack and stack[-1][0] == start: stack.pop()
            if stack and end > stack[-1][0]: raise ValueError("Invalid geographic prefix ordering")
            stack.append((end, record.country_code in selected))
        if stack: yield from advance(stack[0][0])
    pending = None
    for fam, start, last in segments():
        if pending and pending[0] == fam and pending[2] + 1 == start:
            pending = (fam, pending[1], last)
        else:
            if pending: yield pending
            pending = (fam, start, last)
    if pending: yield pending


def address_sets(lines, table, name, nets):
    # Chunk element statements within one atomic nft transaction.
    chunks = {4: [], 6: []}
    for version, typ in ((4, "ipv4_addr"), (6, "ipv6_addr")):
        lines.append(f"add set inet {table} {name}{version} {{ type {typ}; flags interval; auto-merge; }}")
    def flush(version):
        items = chunks[version]
        if items:
            lines.append(f"add element inet {table} {name}{version} {{ " + ", ".join(items) + " }")
            items.clear()
    count = 0
    for item in nets:
        if isinstance(item, tuple):
            family, first, last = item
            version, address = (4, ipaddress.IPv4Address) if family == socket.AF_INET else (6, ipaddress.IPv6Address)
            value = str(address(first)) if first == last else f"{address(first)}-{address(last)}"
        else:
            net = ipaddress.ip_network(str(item))
            version, value = net.version, str(net)
        count += 1
        if count > 300000:
            raise ValueError("The location exceeds this machine's SSH protection limit")
        chunks[version].append(value)
        if len(chunks[version]) >= 512: flush(version)
    flush(4)
    flush(6)
    if count == 0: raise ValueError("No addresses are available for this SSH protection scope")


def scoped_block(actions, config, value, exclusions, script):
    if config["mode"] not in ("Protect", "Lockdown") or not config.get("allowPortalBlocks"):
        raise ValueError("Enable Protect and allow approved Portal blocks in the machine's local containment policy")
    data = json.loads(value)
    source = str(ipaddress.ip_address(data["Source"]))
    kind, target = data["Kind"], data["Target"]
    port = config.get("sshPort", 22)
    seconds = config.get("blockSeconds", 600)
    if kind == "ip":
        return dispatch("portal-block", source, exclusions, script)
    if not config.get("allowScopedSsh"):
        raise ValueError("Enable expanded SSH protection in the machine's local containment policy")
    if kind == "range":
        net = ipaddress.ip_network(target)
        if net.prefixlen == 0 or ipaddress.ip_address(source) not in net:
            raise ValueError("Enter a CIDR range containing the observed source")
        return dispatch("portal-block", str(net), exclusions, script)
    if kind not in ("country","region","gate","admit"):
        raise ValueError("Unknown SSH protection action")
    safe = preflight(config, [], [port], False, exclusions)
    now = int(time.time())
    if kind == "admit":
        action = next((a for a in actions if a["type"] == "gate" and a["until"] > now), None)
        if not action: raise ValueError("There is no active SSH approval window on this machine")
        version = ipaddress.ip_address(source).version
        table = table_name(action)
        seconds = min(600, action["until"] - now)
        nft_batch([f"add element inet {table} guests{version} {{ {source} timeout {seconds}s }}"])
        audit("Approved SSH source " + source + " for " + str(seconds) + "s")
        return {}
    if kind != "gate":
        if not re.fullmatch("[A-Z]{2}", target): raise ValueError("Invalid geographic scope")
        preflight(config, [ipaddress.ip_network(source)], [port], False, exclusions)
        nets = geo_networks(source, kind, target)
    label = "Unrecognised SSH sources" if kind == "gate" else kind.title() + " " + target
    if any(a["type"] == kind and a["sources"] == [label] for a in actions):
        raise ValueError("This SSH protection scope already exists. Review active blocks on the machine")
    if len(actions) >= MAX_ACTIONS: raise ValueError("Local containment limit reached")
    action = {"id":uuid.uuid4().hex,"type":kind,"sources":[label],"created":now,"until":now+seconds,"ports":[port]}
    table = table_name(action)
    lines = [f"create table inet {table}", f"add chain inet {table} input {{ type filter hook input priority -5; policy accept; }}"]
    address_sets(lines, table, "trusted", safe)
    address_sets(lines, table, "eligible", networks(config, "containmentSources"))
    if kind != "gate": address_sets(lines, table, "geo", nets)
    for version, family, typ in ((4, "ip", "ipv4_addr"), (6, "ip6", "ipv6_addr")):
        rule = f"add rule inet {table} input ct state new tcp dport {port} {family} saddr"
        lines.append(f"{rule} @trusted{version} return")
        if kind == "gate":
            lines.append(f"add set inet {table} guests{version} {{ type {typ}; flags timeout; size 1024; }}")
            lines.append(f"{rule} @guests{version} return")
        match = f"{rule} @eligible{version}"
        if kind != "gate": match += f" {family} saddr @geo{version}"
        else: lines.append(match + ' limit rate 2/minute burst 2 packets log prefix "LMS-SSH-APPROVAL "')
        lines.append(match + " counter drop")
    watchdog(script)
    actions.append(action)
    save(actions)
    try:
        nft_batch(lines)
        run("nft","list","chain","inet",table,"input")
        preflight(config, [], [port], False, exclusions)
    except BaseException:
        action["until"] = now
        save(actions)
        remove(actions, action)
        raise
    audit("Verified SSH protection " + label)
    return {}


def remove(actions, action):
    if action["type"] in ("country","region","gate"):
        table = table_name(action)
        if "table inet " + table in run("nft","list","tables").splitlines():
            run("nft","delete","table","inet",table)
        actions.remove(action)
        save(actions)
        audit("Removed SSH protection " + table)
        return
    label = profile(action)
    for net in action["sources"]:
        if any(("from "+net+" ") in line or ("/32 " in net+" " and "from "+net[:-3]+" " in line)
               or (net.endswith("/128") and "from "+net[:-4]+" " in line) for line in active_rules(action)):
            run("ufw","--force","delete","deny","in","from",net,"to","any","app",label)
    if active_rules(action):
        raise ValueError("UFW still reports an owned rule; recovery will retry")
    (PROFILES / label).unlink(missing_ok=True)
    actions.remove(action)
    save(actions)
    audit("Removed " + label)


def dispatch(command, value, exclusions, source):
    actions = json.loads(STATE.read_text()) if STATE.exists() else []
    now = int(time.time())
    if command == "expire":
        for action in actions.copy():
            if action["until"] and action["until"] <= now:
                try: remove(actions, action)
                except Exception as error: audit("Recovery pending for " + profile(action) + ": " + str(error))
        return {}
    if command == "remove":
        action = next((a for a in actions if a["id"] == value), None)
        if action: remove(actions, action)
        return {}
    config = policy()
    mode = config["mode"]
    if command == "status":
        return {"mode":mode,"actions":actions,"managementSources":config.get("managementSources",[]),"policy":config}
    if command == "configure":
        # A local administrator supplies only data. The recovery program and commands are fixed.
        new = json.loads(value)
        if not isinstance(new, dict) or set(new) - {"mode","managementSources","containmentSources","recoveryPort","protectedPorts","sshPort","lockdownPorts","blockSeconds","autoLockdownThreshold","allowPortalBlocks","allowScopedSsh","escalate","maxBlockSeconds"}:
            raise ValueError("Unknown containment policy setting")
        if new.get("mode") not in ("Monitor", "Protect", "Lockdown"): raise ValueError("Unknown mode")
        if actions: raise ValueError("Release existing containment before changing policy")
        if new["mode"] != "Monitor":
            allowed = networks(new, "containmentSources")
            trusted = networks(new, "managementSources")
            if new["mode"]=="Lockdown" and any(same_range(a,t) for a in allowed for t in trusted): raise ValueError("Lockdown source ranges must exclude trusted management networks")
            for item, default in (("recoveryPort",22),("sshPort",22),("blockSeconds",600)):
                number = new.get(item,default)
                if type(number) != int or not (30 if item=="blockSeconds" else 1) <= number <= (86400 if item=="blockSeconds" else 65535):
                    raise ValueError("Invalid " + item)
            trigger = new.get("autoLockdownThreshold",0)
            if type(trigger) != int or trigger != 0 and not (new["mode"]=="Lockdown" and 10 <= trigger <= 500):
                raise ValueError("Automatic lockdown requires Lockdown mode and a threshold of 10 to 500 sources")
            limit = new.get("maxBlockSeconds",86400)
            if type(limit) != int or not new.get("blockSeconds",600) <= limit <= 86400 or type(new.get("escalate",False)) != bool:
                raise ValueError("The block limit must cover the initial duration and be at most one day")
            if any(type(new.get(k,False)) != bool for k in ("allowPortalBlocks","allowScopedSsh")): raise ValueError("Invalid Portal policy")
            preflight(new, allowed if new["mode"]=="Lockdown" else [], new.get("lockdownPorts",[]) if new["mode"]=="Lockdown" else [new.get("sshPort",22)], new["mode"]=="Lockdown",exclusions)
        POLICY.parent.mkdir(mode=0o755, parents=True, exist_ok=True)
        atomic(POLICY,json.dumps(new),0o600)
        audit("Local policy set to " + new["mode"])
        return {}
    if command == "extend":
        action = next((a for a in actions if a["id"]==value and a["type"]=="block"),None)
        if not action or action["until"] <= now: raise ValueError("The block has already expired")
        preflight(config,list(map(ipaddress.ip_network,action["sources"])),action["ports"],False,exclusions)
        cap = action["created"] + config.get("maxBlockSeconds",86400)
        until = min(cap,action["until"]+config.get("blockSeconds",600))
        if until <= action["until"]: raise ValueError("The block has reached the local policy limit")
        action["until"] = until
        save(actions)
        audit("Extended " + profile(action))
        return {}
    if command == "confirm":
        action = next((a for a in actions if a["id"] == value and a["type"]=="lockdown"), None)
        if not action or action["until"] <= now or mode != "Lockdown": raise ValueError("No pending lockdown to confirm")
        preflight(config, list(map(ipaddress.ip_network, action["sources"])),action["ports"],True,exclusions)
        if len(active_rules(action)) != len(action["sources"]): raise ValueError("Containment rules could not be verified")
        action["until"] = 0
        save(actions)
        audit("Confirmed lockdown " + profile(action))
        return {}
    if command == "ssh-response":
        return scoped_block(actions, config, value, exclusions, source)
    if command == "portal-block":
        if not config.get("allowPortalBlocks",False): raise ValueError("Portal blocks are disabled by the local policy")
        command = "block"
    if command not in ("block", "lockdown") or mode not in ("Protect", "Lockdown"):
        raise ValueError("The local policy is in Monitor mode")
    lockdown = command == "lockdown"
    if lockdown and mode != "Lockdown": raise ValueError("Lockdown requires explicit local authorisation")
    scope = networks(config, "containmentSources") if lockdown else [ipaddress.ip_network(value)]
    ports = config.get("lockdownPorts", []) if lockdown else [config.get("sshPort",22)]
    seconds = 120 if lockdown else config.get("blockSeconds",600)
    if type(seconds) != int or not 30 <= seconds <= 86400: raise ValueError("Invalid temporary block duration")
    sources = [str(n.network_address) if n.num_addresses == 1 else str(n) for n in scope]
    for action in actions:
        if action["type"] == command and action["sources"] == sources and action["ports"] == ports:
            return {}
    if len(actions) >= MAX_ACTIONS: raise ValueError("Local containment limit reached")
    preflight(config,scope,ports,lockdown,exclusions)
    watchdog(source)
    history_path = ROOT / "block-history.json"
    history = {}
    if not lockdown and config.get("escalate",False):
        if history_path.exists():
            history = {k:v for k,v in json.loads(history_path.read_text()).items() if v[0]>now-86400}
        level = min(8,history.get(sources[0],[0,-1])[1]+1)
        seconds = min(config.get("maxBlockSeconds",86400),seconds*(2**level))
        history[sources[0]] = [now,level]
    action = {"id":uuid.uuid4().hex,"created":now,"type":command,"sources":sources,"ports":ports,"until":now+seconds}
    actions.append(action)
    save(actions)  # Write rollback intent before making any change to UFW.
    label = profile(action)
    try:
        atomic(PROFILES/label, "["+label+"]\ntitle=LMS containment\ndescription=Local LMS defensive policy\nports="+",".join(map(str,ports))+"/tcp\n", 0o644)
        for net in sources:
            run("ufw","prepend","deny","in","from",net,"to","any","app",label,"comment",label)
        if len(active_rules(action)) != len(sources) or label not in run("ufw","status"):
            raise ValueError("The installed firewall rule could not be verified")
        preflight(config,scope,ports,lockdown,exclusions)
        if history:
            atomic(history_path,json.dumps(dict(sorted(history.items(),key=lambda item:item[1][0],reverse=True)[:1024])))
        audit("Verified " + command + " " + label)
    except BaseException:
        action["until"] = now
        save(actions)
        remove(actions,action)
        raise
    return {}


def main():
    command = sys.argv[1]
    if command == "status" and not ROOT.exists():
        config = policy()
        return {"mode":config["mode"],"actions":[],"managementSources":config.get("managementSources",[]),"policy":config}
    ROOT.mkdir(mode=0o755, parents=True, exist_ok=True)
    if ROOT.is_symlink() or ROOT.stat().st_uid != 0 or ROOT.stat().st_mode & 0o022:
        raise ValueError("Unsafe recovery directory")
    with (ROOT/"lock").open("a") as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        value = sys.argv[2] if len(sys.argv)>2 else ""
        exclusions = json.loads(sys.stdin.readline()) if command in ("block","portal-block","ssh-response","lockdown","confirm","configure","extend") else []
        source = sys.argv[0] if command not in ("block","portal-block","ssh-response","lockdown") else sys.stdin.read()
        if command in ("block","portal-block","ssh-response","lockdown") and not source.startswith('"""LMS Active Defence.'):
            raise ValueError("Recovery helper unavailable")
        return dispatch(command,value,exclusions,source)


if __name__ == "__main__":
    try: print(json.dumps(main()))
    except Exception as exc:
        audit("Containment request failed: " + str(exc)[:200])
        print(str(exc)[:200], file=sys.stderr)
        sys.exit(1)
