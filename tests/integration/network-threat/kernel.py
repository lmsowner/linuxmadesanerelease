"""Run only in a disposable privileged container started with --network none."""
import importlib.util
import ctypes
from pathlib import Path
import socket
import subprocess
import time
import unittest
from unittest.mock import patch
import json
import tempfile

adapter = next((Path(__file__).resolve().parents[3] / "src").rglob("lms_network_threat.py"))
spec = importlib.util.spec_from_file_location("network_threat", adapter)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


def cmd(*args, success=True):
    p = subprocess.run(args, capture_output=True, text=True, timeout=10)
    if success and p.returncode:
        raise AssertionError(f"{args}: {p.stderr}")
    return p


class KernelTests(unittest.TestCase):
    def setUp(self):
        self.assertTrue(Path("/.dockerenv").exists())
        self.assertFalse(cmd("ip", "route", "show", "default").stdout.strip(), "Use --network none")
        libc = ctypes.CDLL(None, use_errno=True)
        self.assertEqual(libc.unshare(0x40000000), 0, "Cannot create disposable network namespace")
        cmd("ip", "link", "set", "lo", "up")
        self.addCleanup(lambda: cmd("nft", "delete", "table", "inet", module.TABLE, success=False))
        cmd("nft","add","table","inet","administrator")
        self.addCleanup(lambda: cmd("nft","delete","table","inet","administrator"))
        self.req = dict(attach=True, policy={k:"Monitor" for k in module.DIRECTIONS},
                        management=["10.0.0.8"], exceptions=[], ports=[],
                        entries=[["11.212.81.2/32",int(time.time())+3600,True],
                                 ["2600:1234:feed::2/128",int(time.time())+3600,True]])

    def connect(self,name,host,ip):
        cmd("ip","netns","add",name)
        self.addCleanup(lambda: cmd("ip","netns","delete",name))
        cmd("ip","link","add",name+"h","type","veth","peer","name","peer","netns",name)
        self.addCleanup(lambda: cmd("ip","link","delete",name+"h",success=False))
        cmd("ip","address","add",host+"/24","dev",name+"h")
        cmd("ip","link","set",name+"h","up")
        cmd("ip","-n",name,"address","add",ip+"/24","dev","peer")
        cmd("ip","-n",name,"link","set","peer","up")
        cmd("ip","-n",name,"route","add","default","via",host)

    def ping(self, target, ns=None):
        args=["ip","netns","exec",ns] if ns else []
        return cmd(*args,"ping","-n","-W","1","-c","1",target,success=False).returncode==0

    def test_modes_and_coexistence(self):
        self.connect("external","11.212.81.1","11.212.81.2")
        self.connect("container","10.77.3.1","10.77.3.2")
        cmd("sysctl","-qw","net.ipv4.ip_forward=1")
        cmd("iptables","-N","DOCKER-USER")
        cmd("iptables","-I","FORWARD","-j","DOCKER-USER")
        cmd("ufw","--force","enable")
        cmd("ufw","default","allow","routed")
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.2"))
        self.assertTrue(self.ping("11.212.81.1","external"))
        self.assertTrue(self.ping("11.212.81.2","container"))
        for direction in module.DIRECTIONS:
            self.req["policy"]={d:("Block" if d==direction else "Monitor") for d in module.DIRECTIONS}
            module.reconcile(self.req)
            self.assertEqual(self.ping("11.212.81.2"),direction!="Outbound",direction)
            self.assertEqual(self.ping("11.212.81.1","external"),direction!="Inbound",direction)
            self.assertEqual(self.ping("11.212.81.2","container"),direction!="Forwarded",direction)
        before=cmd("nft","-t","list","table","inet",module.TABLE).stdout
        self.req["entries"].append(["0.0.0.0/0",int(time.time())+60,True])
        # Test rejection with an overbroad non-local subnet as well.
        self.req["entries"].append(["23.0.0.0/8",int(time.time())+60,True])
        with self.assertRaises(ValueError): module.reconcile(self.req)
        self.assertEqual(before,cmd("nft","-t","list","table","inet",module.TABLE).stdout)
        self.req["entries"]=self.req["entries"][:2]
        self.req["exceptions"]=["11.212.81.2"]
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.2","container"))
        self.req["attach"]=False
        module.reconcile(self.req)
        self.assertFalse(module.owned())
        cmd("nft","list","table","inet","administrator")
        cmd("iptables","-S","DOCKER-USER")
        self.assertIn("Status: active",cmd("ufw","status").stdout)

    def test_dnat_and_ipv6(self):
        self.connect("external","11.212.81.1","11.212.81.2")
        self.connect("container","10.77.3.1","10.77.3.2")
        cmd("sysctl","-qw","net.ipv4.ip_forward=1")
        cmd("iptables","-t","nat","-A","PREROUTING","-i","externalh","-p","icmp","-j","DNAT","--to-destination","10.77.3.2")
        self.req["policy"]["Forwarded"]="Block"
        module.reconcile(self.req)
        self.assertFalse(self.ping("11.212.81.1","external"))
        self.req["policy"]["Forwarded"]="Monitor"
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.1","external"))
        cmd("ip","-6","addr","add","2600:1234:feed::1/64","dev","externalh","nodad")
        cmd("ip","-n","external","-6","addr","add","2600:1234:feed::2/64","dev","peer","nodad")
        self.assertTrue(self.ping("2600:1234:feed::2"))
        self.req["policy"]["Outbound"]="Block"
        module.reconcile(self.req)
        self.assertFalse(self.ping("2600:1234:feed::2"))
        self.assertTrue(self.ping("2600:1234:feed::1","external"))

    def test_named_lists_have_independent_direction_and_allow_precedence(self):
        self.connect("external","11.212.81.1","11.212.81.2")
        self.connect("internal","10.77.3.1","10.77.3.2")
        cmd("sysctl","-qw","net.ipv4.ip_forward=1")
        self.req.update(entries=[],policy={d:"Disabled" for d in module.DIRECTIONS}, aliases=[
            dict(name="deny-peer",entries=["11.212.81.2/32"],Inbound="Log",Outbound="Block",Forwarded="Block"),
            dict(name="internal",entries=["10.77.3.2/32"],Inbound="Off",Outbound="Off",Forwarded="Allow")])
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.1","external"))
        self.assertFalse(self.ping("11.212.81.2"))
        self.assertFalse(self.ping("11.212.81.2","internal"))
        self.req["aliases"].append(dict(name="exception",entries=["11.212.81.2"],Inbound="Off",Outbound="Allow",Forwarded="Off"))
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.2"))
        self.assertFalse(self.ping("11.212.81.2","internal"))
        active = cmd("nft","list","table","inet",module.TABLE).stdout
        self.assertIn("LMSLIST deny-peer Inbound Log ",active)
        self.assertIn("LMSLIST deny-peer Forwarded Block ",active)
        self.req["attach"]=False
        module.reconcile(self.req)
        self.assertTrue(self.ping("11.212.81.2","internal"))

    def test_nested_country_networks_honour_more_specific_exclusions(self):
        from types import SimpleNamespace
        spec = importlib.util.spec_from_file_location("ssh_geo",adapter.with_name("lms_defence_ufw.py"))
        ssh = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(ssh)
        def entry(first,last,country):
            return SimpleNamespace(family=socket.AF_INET,first_address=f"192.0.2.{first}",last_address=f"192.0.2.{last}",country_code=country)
        tree = [entry(0,255,"GB"),entry(0,63,"NL"),entry(8,15,"GB"),entry(64,127,"GB"),entry(128,191,None)]
        start = int.from_bytes(socket.inet_aton("192.0.2.0"),"big")
        ranges = [(a-start,b-start) for _,a,b in ssh.location_intervals(tree,{"GB"})]
        self.assertEqual([(8,15),(64,127),(192,255)],ranges)

    def test_ssh_approval_window_requires_admission_and_releases(self):
        ssh_spec = importlib.util.spec_from_file_location("ssh_defence",adapter.with_name("lms_defence_ufw.py"))
        ssh = importlib.util.module_from_spec(ssh_spec)
        ssh_spec.loader.exec_module(ssh)
        self.connect("newpeer","11.212.81.1","11.212.81.2")
        program = "import socket; s=socket.socket(); s.bind(('11.212.81.1',2222)); s.listen(); print('ready',flush=True); exec('while True: s.accept()[0].close()')"
        server = subprocess.Popen(["python3","-c",program],stdout=subprocess.PIPE,text=True)
        self.addCleanup(lambda: (server.terminate(),server.wait(timeout=5),server.stdout.close()))
        self.assertEqual("ready",server.stdout.readline().strip())
        def connects():
            return cmd("ip","netns","exec","newpeer","python3","-c",
                       "import socket; socket.create_connection(('11.212.81.1',2222),0.6).close()",success=False).returncode == 0
        trusted = ["127.0.0.1"]
        config = dict(mode="Protect",allowPortalBlocks=True,allowScopedSsh=True,sshPort=2222,
                      blockSeconds=60,containmentSources=["11.212.81.0/24"])
        with tempfile.TemporaryDirectory() as tmp, patch.object(ssh,"STATE",Path(tmp)/"state"), patch.object(
                ssh,"watchdog"), patch.object(ssh,"preflight",return_value=trusted), patch.object(ssh,"audit"):
            actions = []
            def request(kind):
                return ssh.scoped_block(actions,config,json.dumps(dict(Kind=kind,Source="11.212.81.2",Target="11.212.81.2")),[],"")
            self.assertTrue(connects())
            request("gate")
            self.assertFalse(connects())
            request("admit")
            self.assertTrue(connects())
            ssh.remove(actions,actions[0])
            self.assertTrue(connects())
            with self.assertRaisesRegex(ValueError,"no active"): request("admit")

    def test_independent_expiry(self):
        self.connect("external","11.212.81.1","11.212.81.2")
        self.req["policy"]["Outbound"]="Block"
        self.req["entries"]=[["11.212.81.2/32",int(time.time())+4,True],["11.212.81.3/32",int(time.time())+3600,True]]
        module.reconcile(self.req)
        self.assertFalse(self.ping("11.212.81.2"))
        time.sleep(4)
        self.assertTrue(self.ping("11.212.81.2"))
        cmd("ip","-n","external","addr","add","11.212.81.3/24","dev","peer")
        self.assertFalse(self.ping("11.212.81.3"))

    def test_passive_socket_owner_and_reply_direction(self):
        self.connect("external","11.212.81.1","11.212.81.2")
        cmd("nft","add","chain","inet","administrator","tracking","{ type filter hook output priority filter; policy accept; }")
        cmd("nft","add","rule","inet","administrator","tracking","ct","state","established","counter")
        # A single held TCP connection gives conntrack and ss the same live tuple.
        program = ("import socket,time; s=socket.socket(); s.bind(('11.212.81.2',44000)); "
                   "s.listen(); print('ready',flush=True); c,_=s.accept(); c.sendall(b'x'); time.sleep(12)")
        server = subprocess.Popen(["ip","netns","exec","external","python3","-c",program],stdout=subprocess.PIPE,text=True)
        try:
            self.assertEqual(server.stdout.readline().strip(),"ready")
            with socket.create_connection(("11.212.81.2",44000), timeout=3) as client:
                self.assertEqual(client.recv(1),b"x")
                self.req["attach"]=False
                output=module.observe(self.req)
                events=[e for e in output["events"] if e["destinationPort"]==44000]
                self.assertEqual(len(events),1,output)
                self.assertEqual(events[0]["direction"],"Outbound")
                self.assertEqual(events[0]["action"],"permitted")
                self.assertGreater(events[0]["pid"],0)
                self.assertFalse(any(e["direction"]=="Inbound" for e in output["events"]))
        finally:
            server.terminate()
            server.wait(timeout=3)
            server.stdout.close()

    def test_collision(self):
        cmd("nft","add","table","inet",module.TABLE)
        with self.assertRaisesRegex(ValueError,"unrelated"): module.reconcile(self.req)
        cmd("nft","list","table","inet",module.TABLE)

    def test_read_evidence(self):
        t=module.tuples("tcp 6 20 ESTABLISHED src=10.0.0.2 dst=11.212.81.2 sport=11000 dport=4444 src=11.212.81.2 dst=10.0.0.2 sport=4444 dport=11000")
        self.assertEqual(t[-1],"established")
        e=module.kernel("LMSATP OD drop-new SRC=2600:0000:0000:0000:0000:0000:0000:0001 DST=2600:1234:feed::2 PROTO=TCP SPT=40123 DPT=6344")
        self.assertEqual((e[1],e[6],e[-1]),("2600::1","blocked","2600:1234:feed::2"))
        self.assertIsNone(module.kernel("untrusted message"))

if __name__ == "__main__":
    unittest.main()
