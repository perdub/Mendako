#!/usr/bin/env python3
"""Server adapters & resource monitors for Mendako, AdGuard, Pi-hole, Technitium, CoreDNS, Unbound."""

from __future__ import annotations

import base64
import http.cookiejar
import json
import os
import re
import shutil
import socket
import struct
import subprocess
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from dataclasses import dataclass, field
from pathlib import Path


@dataclass
class ServerEndpoint:
    name: str
    display_name: str
    udp_port: int
    tcp_port: int
    dot_port: int | None
    doh_url: str | None
    doq_port: int | None
    host: str = "127.0.0.1"


@dataclass
class ServerInstance:
    endpoint: ServerEndpoint
    mode: str  # "process" or "docker"
    process: subprocess.Popen[str] | None = None
    container_id: str | None = None
    data_dir: Path | None = None
    startup_ms: float = 0.0
    idle_rss_mb: float = 0.0
    extra_cleanup: list[str] = field(default_factory=list)

    def stop(self) -> None:
        if self.process is not None:
            try:
                self.process.terminate()
                self.process.wait(timeout=8)
            except Exception:
                try:
                    self.process.kill()
                except Exception:
                    pass
            self.process = None

        if self.container_id:
            subprocess.run(
                ["docker", "rm", "-f", self.container_id],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                check=False,
            )
            self.container_id = None


class HttpSession:
    def __init__(self, base_url: str) -> None:
        self.base_url = base_url.rstrip("/")
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar))

    def request_json(
        self, method: str, path: str, body: dict | list | None = None, timeout: int = 15
    ) -> dict | list | None:
        data = None
        headers = {}
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(
            f"{self.base_url}{path}", data=data, headers=headers, method=method
        )
        with self.opener.open(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", errors="ignore")
            return json.loads(raw) if raw.strip() else None


def build_dns_query(domain: str, qtype: int = 1) -> bytes:
    txid = 0x1234
    header = struct.pack("!HHHHHH", txid, 0x0100, 1, 0, 0, 0)
    qname = b"".join(
        bytes([len(part)]) + part.encode("ascii")
        for part in domain.strip(".").split(".")
        if part
    ) + b"\x00"
    return header + qname + struct.pack("!HH", qtype, 1)


def probe_udp_dns(host: str, port: int, domain: str = "google.com", timeout: float = 1.5) -> tuple[bool, int | None]:
    pkt = build_dns_query(domain)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(timeout)
    try:
        sock.sendto(pkt, (host, port))
        resp, _ = sock.recvfrom(4096)
        if len(resp) >= 4:
            flags = struct.unpack("!H", resp[2:4])[0]
            rcode = flags & 0x0F
            return True, rcode
    except Exception:
        return False, None
    finally:
        sock.close()
    return False, None


def wait_for_dns(host: str, port: int, timeout_s: float = 60.0) -> float:
    t0 = time.perf_counter()
    deadline = t0 + timeout_s
    while time.perf_counter() < deadline:
        ok, _ = probe_udp_dns(host, port, "example.com", timeout=1.0)
        if ok:
            return (time.perf_counter() - t0) * 1000.0
        time.sleep(0.25)
    raise RuntimeError(f"DNS server on {host}:{port} did not become ready within {timeout_s}s")


def wait_for_http(url: str, timeout_s: float = 60.0) -> None:
    deadline = time.perf_counter() + timeout_s
    while time.perf_counter() < deadline:
        try:
            with urllib.request.urlopen(url, timeout=1.5) as resp:
                if resp.status < 500:
                    return
        except urllib.error.HTTPError as err:
            if err.code < 500:
                return
        except Exception:
            pass
        time.sleep(0.25)
    raise RuntimeError(f"HTTP endpoint {url} did not become ready within {timeout_s}s")


def parse_size_to_mb(token: str) -> float:
    m = re.match(r"^\s*([0-9.]+)\s*([a-zA-Z]+)\s*$", token)
    if not m:
        return 0.0
    val = float(m.group(1))
    unit = m.group(2).lower()
    if unit in ("b",):
        return val / (1024 * 1024)
    if unit in ("kb", "kib"):
        return val / 1024.0
    if unit in ("mb", "mib"):
        return val
    if unit in ("gb", "gib"):
        return val * 1024.0
    return val


def read_pid_tree_stats(root_pid: int) -> tuple[float, float]:
    """Return (rss_mb, total_cpu_jiffies) across process and children via /proc."""
    pids = {root_pid}
    try:
        for entry in os.listdir("/proc"):
            if not entry.isdigit():
                continue
            stat_path = Path(f"/proc/{entry}/stat")
            try:
                content = stat_path.read_text(encoding="utf-8", errors="ignore")
                rparen = content.rfind(")")
                fields = content[rparen + 2 :].split()
                ppid = int(fields[1])
                if ppid in pids:
                    pids.add(int(entry))
            except Exception:
                continue
    except Exception:
        pass

    rss_kb = 0
    jiffies = 0.0
    for pid in pids:
        try:
            status_txt = Path(f"/proc/{pid}/status").read_text(encoding="utf-8", errors="ignore")
            for line in status_txt.splitlines():
                if line.startswith("VmRSS:"):
                    rss_kb += int(line.split()[1])
                    break
            stat_txt = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8", errors="ignore")
            rparen = stat_txt.rfind(")")
            fields = stat_txt[rparen + 2 :].split()
            jiffies += float(fields[11]) + float(fields[12])
        except Exception:
            continue
    return rss_kb / 1024.0, jiffies


def sample_docker_stats(container_id: str) -> tuple[float, float] | None:
    try:
        out = subprocess.check_output(
            [
                "docker",
                "stats",
                "--no-stream",
                "--format",
                "{{.CPUPerc}}|{{.MemUsage}}",
                container_id,
            ],
            text=True,
            stderr=subprocess.DEVNULL,
            timeout=5,
        ).strip()
        if "|" not in out:
            return None
        cpu_raw, mem_raw = out.split("|", 1)
        cpu_pct = float(cpu_raw.strip().rstrip("%"))
        mem_used = mem_raw.split("/")[0].strip()
        rss_mb = parse_size_to_mb(mem_used)
        return cpu_pct, rss_mb
    except Exception:
        return None


class ResourceSampler:
    def __init__(self, instance: ServerInstance, interval: float = 0.5) -> None:
        self.instance = instance
        self.interval = interval
        self.stop_event = threading.Event()
        self.cpu_samples: list[float] = []
        self.rss_samples: list[float] = []
        self.thread = threading.Thread(target=self._run, daemon=True)
        self._clk_tck = os.sysconf(os.sysconf_names["SC_CLK_TCK"]) if hasattr(os, "sysconf") else 100

    def start(self) -> None:
        self.thread.start()

    def stop(self) -> tuple[float, float]:
        self.stop_event.set()
        self.thread.join(timeout=6)
        avg_cpu = sum(self.cpu_samples) / len(self.cpu_samples) if self.cpu_samples else 0.0
        peak_rss = max(self.rss_samples) if self.rss_samples else self.instance.idle_rss_mb
        return avg_cpu, peak_rss

    def _run(self) -> None:
        prev_jiffies = None
        prev_ts = None
        while not self.stop_event.is_set():
            if self.instance.mode == "docker" and self.instance.container_id:
                res = sample_docker_stats(self.instance.container_id)
                if res is not None:
                    self.cpu_samples.append(res[0])
                    self.rss_samples.append(res[1])
            elif self.instance.process is not None:
                now = time.perf_counter()
                rss_mb, jiffies = read_pid_tree_stats(self.instance.process.pid)
                self.rss_samples.append(rss_mb)
                if prev_jiffies is not None and prev_ts is not None and now > prev_ts:
                    delta_j = max(0.0, jiffies - prev_jiffies)
                    cpu_pct = (delta_j / self._clk_tck) / (now - prev_ts) * 100.0
                    self.cpu_samples.append(cpu_pct)
                prev_jiffies = jiffies
                prev_ts = now
            self.stop_event.wait(self.interval)


def get_idle_rss_mb(instance: ServerInstance) -> float:
    if instance.mode == "docker" and instance.container_id:
        res = sample_docker_stats(instance.container_id)
        return res[1] if res else 0.0
    if instance.process is not None:
        rss_mb, _ = read_pid_tree_stats(instance.process.pid)
        return rss_mb
    return 0.0


def start_mendako(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
    mendako_dll: Path,
) -> ServerInstance:
    run_dir = work_dir / f"run_mendako_{uuid.uuid4().hex[:8]}"
    data_dir = run_dir / "data"
    data_dir.mkdir(parents=True, exist_ok=True)
    log_path = run_dir / "mendako.log"

    env = os.environ.copy()
    env["MENDAKO_DATA_DIR"] = str(data_dir)
    env["ASPNETCORE_URLS"] = "http://127.0.0.1:21080;https://127.0.0.1:21443"
    env["ASPNETCORE_ENVIRONMENT"] = "Production"
    env["WebServer__DisableHttpsRedirection"] = "true"
    env["Ingress__Disable"] = "true"
    env["DOTNET_GCHeapHardLimit"] = "0x80000000"  # 2 GB fair cap

    cmd = ["taskset", "-c", server_cpus, "dotnet", str(mendako_dll)]
    log_fp = log_path.open("w", encoding="utf-8")
    t0 = time.perf_counter()
    proc = subprocess.Popen(
        cmd,
        cwd=str(mendako_dll.parent),
        env=env,
        stdout=log_fp,
        stderr=subprocess.STDOUT,
        text=True,
    )

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="mendako",
            display_name="Mendako",
            udp_port=21053,
            tcp_port=21053,
            dot_port=21853,
            doh_url="https://127.0.0.1:21443/dns-query",
            doq_port=21853,
        ),
        mode="process",
        process=proc,
        data_dir=run_dir,
    )

    try:
        wait_for_http("http://127.0.0.1:21080/api/auth/status", timeout_s=60)
        sess = HttpSession("http://127.0.0.1:21080")
        sess.request_json("POST", "/api/auth/setup", {"password": "benchpassword123"})
        sess.request_json("POST", "/api/auth/login", {"password": "benchpassword123"})

        pfx_b64 = base64.b64encode((work_dir / "certs" / "bench-cert.pfx").read_bytes()).decode("ascii")
        sess.request_json(
            "POST",
            "/api/certificates/import",
            {
                "domain": "dns.bench.local",
                "pem": pfx_b64,
                "password": "mendako",
                "setAsAdmin": True,
            },
        )

        # Configure settings cleanly (disable query logging for fair benchmark)
        for key, val in [
            ("dns_listen_address", "127.0.0.1"),
            ("dns_port", "21053"),
            ("dns_dot_port", "21853"),
            ("dns_doq_port", "21853"),
            ("dns_plain_enabled", "true"),
            ("dns_dot_enabled", "true"),
            ("dns_doq_enabled", "true"),
            ("doh_enabled", "true"),
            ("dns_query_logging", "false"),
        ]:
            sess.request_json("PUT", f"/api/settings/{key}", {"value": val})

        # Create virtual domain list backed by local blocklist URL
        sess.request_json(
            "POST",
            "/api/domain-lists",
            {
                "name": "BenchBlocklist",
                "description": "Benchmark blocklist",
                "enabled": True,
                "matchSubdomains": True,
                "autoRefreshEnabled": False,
                "refreshIntervalHours": 24,
                "rawContent": "http://127.0.0.1:20080/blocklist.txt\n",
            },
        )

        # Configure DNS pipeline: Enter -> DomainListFilter -> (Block | Cache -> Upstream)
        enter_id = str(uuid.uuid4())
        filter_id = str(uuid.uuid4())
        block_id = str(uuid.uuid4())
        cache_id = str(uuid.uuid4())
        upstream_id = str(uuid.uuid4())

        pipeline_payload = {
            "enterId": enter_id,
            "nodes": [
                {
                    "id": enter_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsEnter",
                    "isEnter": True,
                    "graphObject": {"position": {"x": 80, "y": 140}},
                    "properties": {},
                    "links": {"Next": filter_id},
                },
                {
                    "id": filter_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsDomainListFilter",
                    "isEnter": False,
                    "graphObject": {"position": {"x": 320, "y": 140}},
                    "properties": {"ListName": "BenchBlocklist"},
                    "links": {"OnMatch": block_id, "Fallback": cache_id},
                },
                {
                    "id": block_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsResponseGenerator",
                    "isEnter": False,
                    "graphObject": {"position": {"x": 580, "y": 40}},
                    "properties": {"Mode": "NxDomain", "ContinueToNext": False},
                    "links": {},
                },
                {
                    "id": cache_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsCacheNode",
                    "isEnter": False,
                    "graphObject": {"position": {"x": 580, "y": 240}},
                    "properties": {"MinTtlSeconds": 5, "MaxTtlSeconds": 3600, "AutoRefreshHotEnabled": False},
                    "links": {"Next": upstream_id},
                },
                {
                    "id": upstream_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsMultiUpstream",
                    "isEnter": False,
                    "graphObject": {"position": {"x": 860, "y": 240}},
                    "properties": {
                        "Upstreams": [f"udp://{upstream_host}:{upstream_port}"],
                        "Strategy": "Sequential",
                        "TimeoutMs": 3000,
                    },
                    "links": {},
                },
            ],
        }
        sess.request_json("PUT", "/api/pipeline?graph=dns", pipeline_payload)
        sess.request_json("POST", "/api/settings/dns-reload", {})

        wait_for_dns("127.0.0.1", 21053, timeout_s=30)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def start_adguard(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
) -> ServerInstance:
    run_dir = work_dir / f"run_adguard_{uuid.uuid4().hex[:8]}"
    conf_dir = run_dir / "conf"
    data_dir = run_dir / "work"
    conf_dir.mkdir(parents=True, exist_ok=True)
    data_dir.mkdir(parents=True, exist_ok=True)

    cfg = conf_dir / "AdGuardHome.yaml"
    cfg.write_text(
        f"""http:
  address: 127.0.0.1:22080
users: []
dns:
  bind_hosts:
    - 127.0.0.1
  port: 22053
  ratelimit: 0
  upstream_dns:
    - {upstream_host}:{upstream_port}
  bootstrap_dns:
    - {upstream_host}:{upstream_port}
  cache_size: 4194304
  cache_ttl_min: 5
  cache_ttl_max: 3600
  blocking_mode: nxdomain
tls:
  enabled: true
  server_name: dns.bench.local
  port_https: 22443
  port_dns_over_tls: 22853
  port_dns_over_quic: 22853
  certificate_path: /bench/certs/bench-cert.pem
  private_key_path: /bench/certs/bench-key.pem
filters:
  - enabled: true
    url: /bench/datasets/blocklist_adblock.txt
    name: BenchBlocklist
    id: 1
querylog:
  enabled: false
statistics:
  enabled: false
schema_version: 28
""",
        encoding="utf-8",
    )

    t0 = time.perf_counter()
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-v",
            f"{conf_dir}:/opt/adguardhome/conf",
            "-v",
            f"{data_dir}:/opt/adguardhome/work",
            "-v",
            f"{work_dir}:/bench:ro",
            "adguard/adguardhome:latest",
        ],
        text=True,
    ).strip()

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="adguard",
            display_name="AdGuard Home",
            udp_port=22053,
            tcp_port=22053,
            dot_port=22853,
            doh_url="https://127.0.0.1:22443/dns-query",
            doq_port=22853,
        ),
        mode="docker",
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 22053, timeout_s=45)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(1.0)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def start_technitium(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
) -> ServerInstance:
    run_dir = work_dir / f"run_technitium_{uuid.uuid4().hex[:8]}"
    data_dir = run_dir / "config"
    data_dir.mkdir(parents=True, exist_ok=True)

    t0 = time.perf_counter()
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-e",
            "DNS_SERVER_ADMIN_PASSWORD=benchpassword123",
            "-e",
            "DNS_SERVER_WEB_SERVICE_HTTP_PORT=23080",
            "-e",
            "DNS_SERVER_PREFER_IPV6=false",
            "-v",
            f"{data_dir}:/etc/dns",
            "-v",
            f"{work_dir}:/bench:ro",
            "technitium/dns-server:latest",
        ],
        text=True,
    ).strip()

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="technitium",
            display_name="Technitium DNS",
            udp_port=23053,
            tcp_port=23053,
            dot_port=23853,
            doh_url="https://127.0.0.1:23443/dns-query",
            doq_port=23853,
        ),
        mode="docker",
        container_id=cid,
        data_dir=run_dir,
    )

    try:
        wait_for_http("http://127.0.0.1:23080/api/user/login", timeout_s=60)
        login_url = (
            "http://127.0.0.1:23080/api/user/login?"
            + urllib.parse.urlencode({"user": "admin", "pass": "benchpassword123"})
        )
        with urllib.request.urlopen(login_url, timeout=10) as resp:
            login_res = json.loads(resp.read().decode("utf-8"))
        token = login_res["token"]

        params = {
            "token": token,
            "dnsServerLocalEndPoints": "127.0.0.1:23053",
            "enableDnsOverHttp": "false",
            "enableDnsOverTls": "true",
            "dnsOverTlsPort": "23853",
            "enableDnsOverHttps": "true",
            "dnsOverHttpsPort": "23443",
            "enableDnsOverQuic": "true",
            "dnsOverQuicPort": "23853",
            "dnsTlsCertificatePath": "/bench/certs/bench-cert.pfx",
            "dnsTlsCertificatePassword": "mendako",
            "forwarders": f"{upstream_host}:{upstream_port}",
            "forwarderProtocol": "Udp",
            "blockListUrls": "http://127.0.0.1:20080/blocklist.txt",
            "qpmLimitRequests": "0",
            "enableLogging": "false",
            "serveStale": "true",
        }
        set_url = "http://127.0.0.1:23080/api/settings/set?" + urllib.parse.urlencode(params)
        with urllib.request.urlopen(set_url, timeout=30) as resp:
            set_res = json.loads(resp.read().decode("utf-8"))
        if set_res.get("status") != "ok":
            raise RuntimeError(f"Technitium settings error: {set_res}")

        wait_for_dns("127.0.0.1", 23053, timeout_s=45)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(2.0)  # let blocklist import settle
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def start_pihole(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
) -> ServerInstance:
    run_dir = work_dir / f"run_pihole_{uuid.uuid4().hex[:8]}"
    etc_dir = run_dir / "etc-pihole"
    etc_dir.mkdir(parents=True, exist_ok=True)

    t0 = time.perf_counter()
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-e",
            "TZ=UTC",
            "-e",
            "FTLCONF_webserver_api_password=benchpassword123",
            "-e",
            "FTLCONF_webserver_port=24080",
            "-e",
            "FTLCONF_dns_port=24053",
            "-e",
            f"FTLCONF_dns_upstreams={upstream_host}#{upstream_port}",
            "-e",
            "FTLCONF_dns_listeningMode=LOCAL",
            "-e",
            "FTLCONF_dns_rateLimit_count=0",
            "-e",
            "FTLCONF_dns_queryLogging=false",
            "-v",
            f"{etc_dir}:/etc/pihole",
            "-v",
            f"{work_dir}:/bench:ro",
            "pihole/pihole:latest",
        ],
        text=True,
    ).strip()

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="pihole",
            display_name="Pi-hole",
            udp_port=24053,
            tcp_port=24053,
            dot_port=None,
            doh_url=None,
            doq_port=None,
        ),
        mode="docker",
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 24053, timeout_s=60)
        # Load benchmark blocklist into Pi-hole gravity
        subprocess.run(
            [
                "docker",
                "exec",
                cid,
                "sh",
                "-c",
                "pihole-FTL sqlite3 /etc/pihole/gravity.db "
                "\"DELETE FROM adlist; INSERT INTO adlist (address, enabled, comment) VALUES ('http://127.0.0.1:20080/blocklist.txt', 1, 'bench');\" "
                "&& pihole -g",
            ],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(1.0)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def start_coredns(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
) -> ServerInstance:
    run_dir = work_dir / f"run_coredns_{uuid.uuid4().hex[:8]}"
    run_dir.mkdir(parents=True, exist_ok=True)
    corefile = run_dir / "Corefile"
    corefile.write_text(
        f""".:25053 {{
    bind 127.0.0.1
    hosts /bench/datasets/blocklist_hosts.txt {{
        fallthrough
    }}
    cache 300
    forward . {upstream_host}:{upstream_port}
}}

tls://.:25853 {{
    bind 127.0.0.1
    tls /bench/certs/bench-cert.pem /bench/certs/bench-key.pem
    hosts /bench/datasets/blocklist_hosts.txt {{
        fallthrough
    }}
    cache 300
    forward . {upstream_host}:{upstream_port}
}}

https://.:25443 {{
    bind 127.0.0.1
    tls /bench/certs/bench-cert.pem /bench/certs/bench-key.pem
    hosts /bench/datasets/blocklist_hosts.txt {{
        fallthrough
    }}
    cache 300
    forward . {upstream_host}:{upstream_port}
}}

quic://.:25853 {{
    bind 127.0.0.1
    tls /bench/certs/bench-cert.pem /bench/certs/bench-key.pem
    hosts /bench/datasets/blocklist_hosts.txt {{
        fallthrough
    }}
    cache 300
    forward . {upstream_host}:{upstream_port}
}}
""",
        encoding="utf-8",
    )

    t0 = time.perf_counter()
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-v",
            f"{corefile}:/Corefile:ro",
            "-v",
            f"{work_dir}:/bench:ro",
            "coredns/coredns:latest",
            "-conf",
            "/Corefile",
        ],
        text=True,
    ).strip()

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="coredns",
            display_name="CoreDNS",
            udp_port=25053,
            tcp_port=25053,
            dot_port=25853,
            doh_url="https://127.0.0.1:25443/dns-query",
            doq_port=25853,
        ),
        mode="docker",
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 25053, timeout_s=30)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def start_unbound(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
) -> ServerInstance:
    run_dir = work_dir / f"run_unbound_{uuid.uuid4().hex[:8]}"
    run_dir.mkdir(parents=True, exist_ok=True)
    conf = run_dir / "unbound.conf"
    conf.write_text(
        f"""server:
    verbosity: 0
    num-threads: 2
    interface: 127.0.0.1@26053
    interface: 127.0.0.1@26853
    interface: 127.0.0.1@26443
    port: 26053
    tls-port: 26853
    https-port: 26443
    tls-service-key: "/bench/certs/bench-key.pem"
    tls-service-pem: "/bench/certs/bench-cert.pem"
    do-ip4: yes
    do-ip6: no
    do-udp: yes
    do-tcp: yes
    do-daemonize: no
    access-control: 127.0.0.0/8 allow
    msg-cache-size: 128m
    rrset-cache-size: 256m
    so-reuseport: yes
    include: "/bench/datasets/blocklist_unbound.conf"

forward-zone:
    name: "."
    forward-addr: {upstream_host}@{upstream_port}
""",
        encoding="utf-8",
    )

    t0 = time.perf_counter()
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-v",
            f"{conf}:/opt/unbound/etc/unbound/unbound.conf:ro",
            "-v",
            f"{work_dir}:/bench:ro",
            "mvance/unbound:latest",
        ],
        text=True,
    ).strip()

    inst = ServerInstance(
        endpoint=ServerEndpoint(
            name="unbound",
            display_name="Unbound",
            udp_port=26053,
            tcp_port=26053,
            dot_port=26853,
            doh_url="https://127.0.0.1:26443/dns-query",
            doq_port=None,
        ),
        mode="docker",
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 26053, timeout_s=45)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


SERVER_STARTERS = {
    "mendako": start_mendako,
    "adguard": start_adguard,
    "technitium": start_technitium,
    "pihole": start_pihole,
    "coredns": start_coredns,
    "unbound": start_unbound,
}


def cleanup_run_dir(inst: ServerInstance) -> None:
    if inst.data_dir and inst.data_dir.exists():
        shutil.rmtree(inst.data_dir, ignore_errors=True)
