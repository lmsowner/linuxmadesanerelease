"""LMS Active Defence nftables adapter. All commands run locally with fixed executables."""
import collections
import ipaddress
import json
import os
import re
import shutil
import subprocess
import sys
import time

TABLE = "lms_network_threat"
OWNER = "linuxmadesane-network-threat-v1"
MODES = {"Disabled", "Monitor", "Block"}
DIRECTIONS = ("Inbound", "Outbound", "Forwarded")
PATH = "/usr/sbin:/usr/bin:/sbin:/bin"
LIMIT = 96


def run(argv, data=None):
    return subprocess.run(argv, input=data, text=True, capture_output=True, timeout=12,
                          env={"PATH": PATH, "LC_ALL": "C"})


def checked(argv, data=None):
    result = run(argv, data)
    if result.returncode:
        raise ValueError(argv[0] + " could not complete " + argv[1])
    return result.stdout


def owned():
    tables = json.loads(checked(["nft", "-j", "list", "tables"]))["nftables"]
    if not any(t.get("table", {}).get("family") == "inet" and t["table"]["name"] == TABLE for t in tables):
        return False
    table = json.loads(checked(["nft", "-t", "-j", "list", "table", "inet", TABLE]))["nftables"]
    if not any(t.get("table", {}).get("comment") == OWNER for t in table):
        raise ValueError("An unrelated nftables table uses the LMS name")
    return True


def networks(values, version):
    return [str(n) for n in ipaddress.collapse_addresses(n for n in values if n.version == version)]


def leased_elements(items, version, now):
    # Merge overlapping prefixes into disjoint intervals while preserving each indicator's expiry.
    changes = collections.defaultdict(collections.Counter)
    for network, expiry, _ in items:
        if network.version != version:
            continue
        ttl = min(180, int(expiry-now))
        changes[int(network.network_address)][ttl] += 1
        changes[int(network.broadcast_address)+1][ttl] -= 1
    active = collections.Counter()
    result = []
    start = None
    ttl = 0
    ip = ipaddress.IPv4Address if version == 4 else ipaddress.IPv6Address
    for point, delta in sorted(changes.items()):
        active.update(delta)
        new_ttl = max((t for t, count in active.items() if count), default=0)
        if new_ttl != ttl:
            if ttl:
                result.extend(f"{n} timeout {ttl}s" for n in ipaddress.summarize_address_range(ip(start), ip(point-1)))
            start, ttl = point, new_ttl
    return result


def rules(policy, entries, exceptions, ports, replace, now, aliases=()):
    lines = ["delete table inet " + TABLE] if replace else []
    lines.extend(["table inet " + TABLE + " {", 'comment "' + OWNER + '"'])
    # Kernel expiry is an independent fail-open lease. The running observer renews it.
    current = [(ipaddress.ip_network(a), expiry, block) for a, expiry, block in entries if expiry > now]
    for net, _, _ in current:
        if (net.prefixlen < (24 if net.version == 4 else 64) or not net.network_address.is_global
                or net.is_multicast or not net.broadcast_address.is_global):
            raise ValueError("Unacceptable indicator network")
    for version, datatype in [(4,"ipv4_addr"),(6,"ipv6_addr")]:
        for name, items in [("watch", current), ("deny", [x for x in current if x[2]])]:
            items = [x for x in items if x[0].version == version]
            elements = leased_elements(items, version, now)
            lines.append(f"set {name}{version} {{ type {datatype}; flags interval,timeout; timeout 180s;")
            if elements:
                lines.append("elements = { " + ", ".join(elements) + " }")
            lines.append("}")
        lines.append(f"set protect{version} {{ type {datatype}; flags interval;")
        elements = networks(exceptions, version)
        if elements:
            lines.append("elements = { " + ", ".join(elements) + " }")
        lines.append("}")
    if len(aliases) > 32 or sum(len(a["entries"]) for a in aliases) > 65536:
        raise ValueError("Address list budget exceeded")
    for index, alias in enumerate(aliases):
        if not re.fullmatch("[a-z][a-z0-9_-]{0,23}", alias["name"]) or any(
                alias[d] not in ("Allow", "Block", "Log", "Off") for d in DIRECTIONS):
            raise ValueError("Invalid network address list")
        nets = [ipaddress.ip_network(n) for n in alias["entries"]]
        if any(n.prefixlen == 0 for n in nets): raise ValueError("Unrestricted address list")
        for version, datatype in ((4,"ipv4_addr"),(6,"ipv6_addr")):
            elems = networks(nets, version)
            lines.append(f"set list{index}_{version} {{ type {datatype}; flags interval,timeout; timeout 180s;")
            if elems: lines.append("elements = { " + ", ".join(elems) + " }")
            lines.append("}")
    safe_ports = ", ".join(str(p) for p in sorted(set(ports)))
    for direction, hook, sides in [("Inbound","input",["saddr"]), ("Outbound","output",["daddr"]), ("Forwarded","forward",["daddr","saddr"])]:
        mode = policy[direction]
        if mode not in MODES:
            raise ValueError("Unknown network policy")
        active_aliases = [(i,a) for i,a in enumerate(aliases) if a[direction] != "Off"]
        if mode == "Disabled" and not active_aliases:
            continue
        # Each endpoint has its own chain so an allowed forwarded source cannot
        # bypass an independent block on its destination.
        for side in sides:
            if not active_aliases: continue
            lines.append(f"chain aliases_{hook}_{side} {{")
            for version, family in ((4,"ip"),(6,"ip6")):
                peer = f"{family} {side}"
                for expr in (f"{peer} @protect{version}", 'iifname "lo"', 'oifname "lo"',
                             'iifname "tailscale0"', 'oifname "tailscale0"', 'udp dport { 7844, 41641 }', 'tcp dport 7844'):
                    lines.append(expr + " return")
                if direction == "Inbound":
                    lines.append(f"ct state established meta l4proto {{ tcp, udp }} th dport {{ {safe_ports} }} return")
                for action in ("Allow", "Log", "Block"):
                    for index, alias in active_aliases:
                        if alias[direction] != action: continue
                        match = f"{peer} @list{index}_{version}"
                        prefix = f"LMSLIST {alias['name']} {direction} {action} "
                        lines.append(f'{match} limit rate 6/minute burst 3 packets log prefix "{prefix}"')
                        if action == "Allow": lines.append(match + " counter return")
                        elif action == "Block": lines.append(match + " counter drop")
            lines.append("}")
        lines += [f"chain {hook} {{", f"type filter hook {hook} priority -5; policy accept;", "ct direction reply return"]
        if active_aliases:
            for side in sides: lines.append(f"jump aliases_{hook}_{side}")
        if mode == "Disabled":
            lines.append("}")
            continue
        for ver, family in [(4,"ip"),(6,"ip6")]:
            for side in sides:
                match = f"{family} {side} @watch{ver}"
                code = hook[0].upper() + ("S" if side == "saddr" else "D")
                # Exceptions are observed. No accept decision overrides later UFW or Docker chains.
                exceptions_for_peer = [f"{family} {side} @protect{ver}",
                             'iifname "tailscale0"', 'oifname "tailscale0"', 'iifname "lo"', 'oifname "lo"',
                             "udp dport { 7844, 41641 }", "tcp dport 7844"]
                exceptions_for_peer.extend(f"{family} {side} @list{i}_{ver}" for i,a in active_aliases if a[direction] == "Allow")
                if direction == "Inbound":
                    exceptions_for_peer.append(f"ct state established meta l4proto {{ tcp, udp }} th dport {{ {safe_ports} }}")
                for expr in exceptions_for_peer:
                    for state in ("new","established"):
                        if "ct state established" in expr and state == "new":
                            continue
                        lines.append(f'{match} {expr} ct state {state} limit rate 10/minute log prefix "LMSATP {code} exempt-{state} "')
                    lines.append(f'{match} {expr} return')
                for state in ["new","established"]:
                    if mode == "Block":
                        deny = f"{family} {side} @deny{ver} ct state {state}"
                        lines.append(f'{deny} limit rate 20/minute burst 10 packets log prefix "LMSATP {code} drop-{state} "')
                        lines.append(f"{deny} counter drop")
                    lines.append(f'{match} ct state {state} limit rate 20/minute burst 10 packets log prefix "LMSATP {code} seen-{state} "')
                    lines.append(f"{match} ct state {state} return")
        lines.append("}")
    return "\n".join(lines + ["}", ""])


def reconcile(req):
    if not shutil.which("nft", path=PATH):
        raise ValueError("nftables userspace unavailable")
    disabled = os.path.exists("/etc/linuxmadesane/disable-network-threat")
    if disabled or not req["attach"]:
        if owned():
            checked(["nft","delete","table","inet",TABLE])
        if disabled and req["attach"]:
            raise ValueError("Kernel observation disabled by local emergency switch")
        return
    if any(shutil.which(name,path=PATH) and "legacy" in checked([name,"--version"]) for name in ("iptables","ip6tables")):
        raise ValueError("Legacy iptables backend: use passive monitoring")
    modes = req["policy"]
    aliases = req.get("aliases", [])
    if ("Block" in modes.values() or any(a[d]=="Block" for a in aliases for d in DIRECTIONS)) and not req["management"]:
        raise ValueError("Configure a trusted recovery IP or CIDR before blocking")
    ports = set([22,53,80,443,5080,5443,7844,41641] + req["ports"])
    if any(type(p) != int or not 1 <= p <= 65535 for p in ports):
        raise ValueError("Invalid protected port")
    local = [ipaddress.ip_address(a["local"]) for link in json.loads(checked(["ip","-j","address","show"])) for a in link.get("addr_info",[])]
    entries = [e for e in req["entries"] if not any(ip in ipaddress.ip_network(e[0]) for ip in local)]
    exceptions = [ipaddress.ip_network(e,strict=False) for e in req["management"] + req["exceptions"]] + [ipaddress.ip_network(ip) for ip in local]
    # Keep the host's active resolvers and gateway reachable even if an upstream list is poisoned.
    with open("/etc/resolv.conf", encoding="ascii", errors="replace") as resolver:
        for address in re.findall(r"^nameserver\s+([^\s%]+)", resolver.read(16384), re.M):
            try: exceptions.append(ipaddress.ip_network(address))
            except ValueError: pass
    for family in ("-4", "-6"):
        for route in json.loads(checked(["ip", "-j", family, "route", "show", "default"])):
            if "gateway" in route: exceptions.append(ipaddress.ip_network(route["gateway"]))
    batch = rules(modes,entries,exceptions,ports,owned(),int(time.time()),aliases)
    checked(["nft","-c","-f","-"],batch)
    checked(["nft","-f","-"],batch)
    try:
        active=json.loads(checked(["nft","-j","-t","list","table","inet",TABLE]))["nftables"]
        installed={r["chain"]["hook"] for r in active if "hook" in r.get("chain",{})}
        expected={hook for d,hook in zip(DIRECTIONS,("input","output","forward")) if modes[d]!="Disabled" or any(a[d]!="Off" for a in aliases)}
        if installed != expected:
            raise ValueError("Network hook verification failed")
    except (ValueError, KeyError, OSError, subprocess.SubprocessError):
        if owned(): checked(["nft","delete","table","inet",TABLE])
        raise


def tuples(line):
    # conntrack emits original and reply tuples in that order, including pre-NAT addresses.
    fields = collections.defaultdict(list)
    for k,v in re.findall(r"\b(src|dst|sport|dport)=([^\s]+)",line):
        fields[k].append(v)
    if len(fields["src"]) != 2 or len(fields["dst"]) != 2:
        return None
    proto = re.search(r"\b(tcp|udp|icmpv6|icmp)\b",line)
    if not proto:
        return None
    return (fields["src"][0],fields["dst"][0],int((fields["sport"] or [0])[0]),int((fields["dport"] or [0])[0]),
            proto[1],fields["src"][1],"established" if "ESTABLISHED" in line or "[ASSURED]" in line else "attempted")


def kernel(line):
    m = re.match(r"LMSATP (IS|OD|FS|FD) (exempt|(?:exempt|seen|drop)-(?:new|established)) ",line)
    if not m:
        return None
    f = dict(re.findall(r"\b(SRC|DST|PROTO|SPT|DPT)=([^\s]+)",line))
    if not {"SRC","DST","PROTO"} <= f.keys():
        return None
    f["SRC"] = str(ipaddress.ip_address(f["SRC"]))
    f["DST"] = str(ipaddress.ip_address(f["DST"]))
    direction={"I":"Inbound","O":"Outbound","F":"Forwarded"}[m[1][0]]
    action="blocked" if m[2].startswith("drop") else "excepted" if m[2].startswith("exempt") else "observed"
    state="established" if m[2].endswith("established") else "attempted"
    return (direction,f["SRC"],f["DST"],int(f.get("SPT",0)),int(f.get("DPT",0)),f["PROTO"].lower(),action,state,f["SRC" if m[1][1]=="S" else "DST"])


def observe(req):
    rows=collections.Counter()
    health="Monitoring"
    # Prefix lookup is bounded by supported prefix widths, independent of feed size.
    lookup = {}
    for address, expiry, _ in req["entries"]:
        if expiry > time.time():
            net=ipaddress.ip_network(address)
            lookup.setdefault((net.version,net.prefixlen),set()).add(int(net.network_address))
    def matches(s):
        ip=ipaddress.ip_address(s)
        return any(ip.version==v and ((int(ip) >> (ip.max_prefixlen-p)) << (ip.max_prefixlen-p)) in group for (v,p),group in lookup.items())
    if req["attach"]:
        start=int(req["start"])
        result=run(["journalctl","-k","--no-pager","-o","cat","--grep=^LMSATP ","-n","257",f"--since=@{start}",f"--until=@{start+59}.999999"])
        if result.returncode != 0 and not (result.returncode == 1 and not result.stderr.strip()):
            raise ValueError("Cannot read kernel traffic observations")
        log = result.stdout
        for line in log.splitlines():
            event=kernel(line)
            if event and matches(event[-1]): rows[event]+=1
        if len(log.splitlines())>256: health="Rate-limited sample"
    elif lookup:
        sampled = False
        local={a["local"] for l in json.loads(checked(["ip","-j","address","show"])) for a in l.get("addr_info",[])}
        # Bound reads even if conntrack holds millions of connections.
        if not shutil.which("conntrack",path=PATH):
            return {"health":"Passive monitoring needs conntrack or kernel observation","events":[]}
        for family in ["ipv4","ipv6"]:
            with subprocess.Popen(["conntrack","-L","-f",family],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True,env={"PATH":PATH,"LC_ALL":"C"}) as proc:
                try:
                    for i,line in enumerate(proc.stdout):
                        if i>=4096:
                            health="Connection table sample limited"; break
                        t=tuples(line)
                        if not t: continue
                        sampled = True
                        src,dst,sp,dp,proto,reply_src,state=t
                        direction="Outbound" if src in local else "Inbound" if dst in local and reply_src in local else "Forwarded"
                        if req["policy"][direction]=="Disabled": continue
                        peers=[src] if direction=="Inbound" else [dst] if direction=="Outbound" else [dst,src]
                        for peer in peers:
                            if matches(peer): rows[(direction,src,dst,sp,dp,proto,"permitted" if state=="established" else "observed",state,peer)]+=1;break
                finally:
                    proc.stdout.close()
                    if proc.poll() is None and health=="Connection table sample limited": proc.kill()
                    if proc.wait(timeout=3) and health!="Connection table sample limited": health="Connection tracking unavailable"
        if not sampled and health=="Monitoring": health="No tracked connections sampled"
    if len(rows)>LIMIT: health="Event sample limited"
    events=[]
    for t,count in sorted(rows.items(),key=lambda r:(r[0][0]!="Outbound",-r[1]))[:LIMIT]:
        direction,src,dst,sp,dp,proto,action,state,peer=t
        events.append(dict(direction=direction,source=src,destination=dst,sourcePort=sp,destinationPort=dp,protocol=proto,
                           action=action,state=state,peer=peer,count=min(513,count)))
    for event in [e for e in events if e["direction"]=="Outbound" and e["protocol"] in ("tcp","udp")][:8]:
        # Exact tuple only. Short-lived contacts and shared sockets often have no provable owner.
        try:
            source = ipaddress.ip_address(event["source"])
            dest = ipaddress.ip_address(event["destination"])
            args=["ss","-Hnpe","-t" if event["protocol"]=="tcp" else "-u","src",str(source),"sport","=",":"+str(event["sourcePort"]),
                  "dst",str(dest),"dport","=",":"+str(event["destinationPort"])]
            owners=set(re.findall(r"pid=([0-9]+)",checked(args)))
            if len(owners)==1:
                pid=int(owners.pop())
                proc="/proc/"+str(pid)
                event["executable"]=os.readlink(proc+"/exe")[:240]
                event["pid"]=pid
                with open(proc+"/status") as status:
                    uid=re.search(r"^Uid:\s+\d+\s+(\d+)",status.read(16384),re.M)
                    if uid: event["uid"]=int(uid[1])
                with open(proc+"/cgroup") as groups:
                    path=groups.read(8192)
                units=re.findall(r"/([a-zA-Z0-9@_.:-]+\.service)(?:/|$)",path,re.M)
                if units: event["service"]=units[-1][:100]
                container=re.search(r"/(?:docker-|cri-containerd-)?([0-9a-f]{64})(?:\.scope)?(?:/|$)",path,re.M)
                if container: event["container"]=container[1]
        except (OSError, ValueError, subprocess.SubprocessError):
            pass
    forwarded = [e for e in events if e["direction"] == "Forwarded"]
    if forwarded and shutil.which("docker", path=PATH):
        # Read only the network endpoint summary. Never inspect container environments.
        try:
            ids = checked(["docker","network","ls","-q","--filter","driver=bridge"]).split()[:32]
            endpoints = collections.defaultdict(set)
            if ids:
                data = checked(["docker","network","inspect","--format","{{json .Containers}}",*ids])
                for line in data.splitlines():
                    for ident, endpoint in (json.loads(line) or {}).items():
                        if not re.fullmatch(r"[0-9a-f]{64}",ident): continue
                        for field in ("IPv4Address","IPv6Address"):
                            if endpoint.get(field):
                                endpoints[str(ipaddress.ip_interface(endpoint[field]).ip)].add(ident)
            for event in forwarded:
                owners = endpoints[event["source"]] | endpoints[event["destination"]]
                if len(owners) == 1: event["container"] = next(iter(owners))
        except (OSError, ValueError, subprocess.SubprocessError):
            pass
    return {"health":health,"events":events}


def alias_log():
    result = run(["journalctl", "-k", "--no-pager", "-o", "json", "--output-fields=MESSAGE", "--since=-24h",
                  "--grep=^LMSLIST ", "-n", "80"])
    if result.returncode and not (result.returncode == 1 and not result.stderr.strip()):
        raise ValueError("Cannot read the kernel journal")
    rows = []
    for line in result.stdout.splitlines():
        if not line.startswith("{") or len(line)>12000: continue
        entry = json.loads(line)
        msg = entry.get("MESSAGE", "")
        match = re.match(r"^LMSLIST ([a-z][a-z0-9_-]{0,23}) (Inbound|Outbound|Forwarded) (Allow|Log|Block) ",msg)
        if not match: continue
        fields = dict(re.findall(r"\b(SRC|DST|PROTO|DPT)=([^\s]+)",msg))
        try:
            rows.append(dict(time=int(entry["__REALTIME_TIMESTAMP"])//1000000, alias=match[1], direction=match[2],
                             action=match[3], source=str(ipaddress.ip_address(fields["SRC"])),
                             destination=str(ipaddress.ip_address(fields["DST"])), protocol=fields.get("PROTO","")[:12],
                             port=int(fields.get("DPT",0))))
        except (ValueError,KeyError): continue
    return rows[::-1]


if __name__=="__main__":
    try:
        request=json.load(sys.stdin)
        if sys.argv[1]=="apply": reconcile(request)
        elif sys.argv[1]=="list-log": print(json.dumps(alias_log()))
        elif sys.argv[1]=="observe": print(json.dumps(observe(request)))
        else: raise ValueError("Unknown operation")
    except (OSError,ValueError,KeyError,subprocess.SubprocessError) as error:
        sys.exit(str(error)[:180])
