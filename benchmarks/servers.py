#!/usr/bin/env python3
"""Server adapters & resource monitors for Mendako, AdGuard, Pi-hole, Technitium, CoreDNS, Unbound."""

from __future__ import annotations

import base64
import csv
import http.cookiejar
import json
import os
import platform
import re
import shutil
import signal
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
from typing import Any


def parse_cpu_list(cpu_spec: str) -> list[int]:
    cpus: list[int] = []
    for part in cpu_spec.split(","):
        part = part.strip()
        if not part:
            continue
        if "-" in part:
            a, b = part.split("-", 1)
            cpus.extend(range(int(a), int(b) + 1))
        else:
            cpus.append(int(part))
    return sorted(set(cpus)) or [0]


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
    server_cpus: str = "0"
    process: subprocess.Popen[str] | None = None
    container_id: str | None = None
    container_pid: int | None = None
    data_dir: Path | None = None
    startup_ms: float = 0.0
    idle_rss_mb: float = 0.0
    http_session: HttpSession | None = None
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
        self, method: str, path: str, body: dict | list | None = None, timeout: int = 45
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
    last_rcode = None
    while time.perf_counter() < deadline:
        ok, rcode = probe_udp_dns(host, port, "allowed-probe.example.com", timeout=1.0)
        if ok and rcode == 0:
            return (time.perf_counter() - t0) * 1000.0
        if ok:
            last_rcode = rcode
        time.sleep(0.25)
    raise RuntimeError(f"DNS server on {host}:{port} did not return NOERROR within {timeout_s}s (last_rcode={last_rcode})")


def wait_for_blocklist_active(
    host: str,
    port: int,
    blocked_domain: str | None,
    timeout_s: float = 20.0,
) -> None:
    """Wait until a sample blocked domain stops returning the mock upstream IP or confirms block."""
    if not blocked_domain:
        return
    deadline = time.perf_counter() + timeout_s
    while time.perf_counter() < deadline:
        ok, rcode = probe_udp_dns(host, port, blocked_domain, timeout=1.0)
        if ok and rcode in (3, 5):  # NXDOMAIN / REFUSED
            return
        if ok and rcode == 0:
            # Could be 0.0.0.0 null-IP blocking (CoreDNS hosts / AdGuard null)
            pkt = build_dns_query(blocked_domain)
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.settimeout(1.0)
            try:
                sock.sendto(pkt, (host, port))
                resp, _ = sock.recvfrom(4096)
                # mock upstream always returns 93.184.216.34 (0x5db8d822); blocked null-IP does not
                if b"\x5d\xb8\xd8\x22" not in resp:
                    return
            except Exception:
                pass
            finally:
                sock.close()
        time.sleep(0.35)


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


def resolve_instance_root_pid(instance: ServerInstance) -> int | None:
    if instance.process is not None:
        return instance.process.pid
    if instance.container_pid and Path(f"/proc/{instance.container_pid}").exists():
        return instance.container_pid
    if instance.container_id:
        try:
            out = subprocess.check_output(
                ["docker", "inspect", "-f", "{{.State.Pid}}", instance.container_id],
                text=True,
                stderr=subprocess.DEVNULL,
                timeout=3,
            ).strip()
            pid = int(out)
            if pid > 0:
                instance.container_pid = pid
                return pid
        except Exception:
            pass
    return None


def read_proc_stat_cores(core_ids: list[int]) -> dict[int, tuple[int, int, int, int]]:
    """Return per-core (user_nice, sys_irq, softirq, total) jiffies from /proc/stat."""
    wanted = {f"cpu{c}": c for c in core_ids}
    out: dict[int, tuple[int, int, int, int]] = {}
    try:
        for line in Path("/proc/stat").read_text(encoding="utf-8", errors="ignore").splitlines():
            parts = line.split()
            if not parts or parts[0] not in wanted:
                continue
            cid = wanted[parts[0]]
            vals = [int(x) for x in parts[1:9]]
            while len(vals) < 8:
                vals.append(0)
            user_nice = vals[0] + vals[1]
            sys_irq = vals[2] + vals[5]
            softirq = vals[6]
            total = sum(vals[:8])
            out[cid] = (user_nice, sys_irq, softirq, total)
    except Exception:
        pass
    return out


def read_pid_tree_detailed(root_pid: int) -> dict[str, Any] | None:
    """Read detailed RSS/HWM/CPU/faults/context-switches/threads for a PID tree from /proc."""
    if not Path(f"/proc/{root_pid}/stat").exists():
        return None
    pids = {root_pid}
    try:
        for entry in os.listdir("/proc"):
            if not entry.isdigit():
                continue
            try:
                content = Path(f"/proc/{entry}/stat").read_text(encoding="utf-8", errors="ignore")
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
    hwm_kb = 0
    threads = 0
    vol_ctx = 0
    nonvol_ctx = 0
    utime = 0.0
    stime = 0.0
    minflt = 0
    majflt = 0
    core_jiffies: dict[int, float] = {}

    for pid in pids:
        try:
            status_txt = Path(f"/proc/{pid}/status").read_text(encoding="utf-8", errors="ignore")
            for line in status_txt.splitlines():
                if line.startswith("VmRSS:"):
                    rss_kb += int(line.split()[1])
                elif line.startswith("VmHWM:"):
                    hwm_kb += int(line.split()[1])
                elif line.startswith("Threads:"):
                    threads += int(line.split()[1])
                elif line.startswith("voluntary_ctxt_switches:"):
                    vol_ctx += int(line.split()[1])
                elif line.startswith("nonvoluntary_ctxt_switches:"):
                    nonvol_ctx += int(line.split()[1])

            stat_txt = Path(f"/proc/{pid}/stat").read_text(encoding="utf-8", errors="ignore")
            rparen = stat_txt.rfind(")")
            fields = stat_txt[rparen + 2 :].split()
            minflt += int(fields[7])
            majflt += int(fields[9])
            utime += float(fields[11])
            stime += float(fields[12])

            task_dir = Path(f"/proc/{pid}/task")
            if task_dir.exists():
                for tid_entry in task_dir.iterdir():
                    try:
                        t_txt = (tid_entry / "stat").read_text(encoding="utf-8", errors="ignore")
                        t_rp = t_txt.rfind(")")
                        tf = t_txt[t_rp + 2 :].split()
                        t_cpu = float(tf[11]) + float(tf[12])
                        t_proc = int(tf[36])
                        core_jiffies[t_proc] = core_jiffies.get(t_proc, 0.0) + t_cpu
                    except Exception:
                        continue
        except Exception:
            continue

    return {
        "rss_mb": rss_kb / 1024.0,
        "hwm_mb": hwm_kb / 1024.0,
        "threads": threads,
        "vol_ctx": vol_ctx,
        "nonvol_ctx": nonvol_ctx,
        "utime": utime,
        "stime": stime,
        "minflt": minflt,
        "majflt": majflt,
        "core_jiffies": core_jiffies,
    }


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
    def __init__(
        self,
        instance: ServerInstance,
        interval: float = 0.25,
        work_dir: Path | None = None,
    ) -> None:
        self.instance = instance
        self.interval = interval
        self.core_ids = parse_cpu_list(instance.server_cpus)
        self.stop_event = threading.Event()
        self.cpu_samples: list[float] = []
        self.cpu_user_samples: list[float] = []
        self.cpu_sys_samples: list[float] = []
        self.rss_samples: list[float] = []
        self.rss_timeline: list[tuple[float, float]] = []
        self.cpu_timeline: list[tuple[float, float]] = []
        self.per_core_samples: dict[int, list[float]] = {c: [] for c in self.core_ids}
        self.per_core_softirq: dict[int, list[float]] = {c: [] for c in self.core_ids}
        self.max_threads = 0
        self.peak_hwm_mb = 0.0
        self.start_snap: dict[str, Any] | None = None
        self.end_snap: dict[str, Any] | None = None
        self.settle_rss_samples: list[float] = []
        self._start_ts = 0.0
        self._load_end_ts = 0.0
        self._clk_tck = os.sysconf(os.sysconf_names["SC_CLK_TCK"]) if hasattr(os, "sysconf") else 100
        self.thread = threading.Thread(target=self._run, daemon=True)

    def start(self) -> None:
        self._start_ts = time.perf_counter()
        self.thread.start()

    def stop(self, settle_secs: float = 0.0) -> dict[str, Any]:
        self._load_end_ts = time.perf_counter()
        if settle_secs > 0:
            root_pid = resolve_instance_root_pid(self.instance)
            deadline = time.perf_counter() + settle_secs
            while time.perf_counter() < deadline:
                if root_pid:
                    snap = read_pid_tree_detailed(root_pid)
                    if snap:
                        self.settle_rss_samples.append(snap["rss_mb"])
                time.sleep(self.interval)

        self.stop_event.set()
        self.thread.join(timeout=6)

        active_dur = max(0.25, self._load_end_ts - self._start_ts)

        avg_cpu = sum(self.cpu_samples) / len(self.cpu_samples) if self.cpu_samples else 0.0
        peak_cpu = max(self.cpu_samples) if self.cpu_samples else 0.0
        avg_user = sum(self.cpu_user_samples) / len(self.cpu_user_samples) if self.cpu_user_samples else 0.0
        avg_sys = sum(self.cpu_sys_samples) / len(self.cpu_sys_samples) if self.cpu_sys_samples else 0.0

        all_rss = self.rss_samples + self.settle_rss_samples
        avg_rss = sum(self.rss_samples) / len(self.rss_samples) if self.rss_samples else self.instance.idle_rss_mb
        peak_rss = max(all_rss) if all_rss else self.instance.idle_rss_mb
        settled_rss = self.settle_rss_samples[-1] if self.settle_rss_samples else (self.rss_samples[-1] if self.rss_samples else avg_rss)
        post_burst_reclaimed_mb = max(0.0, peak_rss - settled_rss) if self.settle_rss_samples else 0.0

        # Calculate OS RSS growth & reclamation rates from RSS trajectory
        pos_deltas = 0.0
        neg_deltas = 0.0
        traj = self.rss_samples + self.settle_rss_samples
        for i in range(1, len(traj)):
            d = traj[i] - traj[i - 1]
            if d > 0:
                pos_deltas += d
            elif d < 0:
                neg_deltas += -d
        total_span = active_dur + (settle_secs if settle_secs > 0 else 0.0)
        rss_alloc_rate_mb_s = pos_deltas / active_dur
        rss_cleanup_rate_mb_s = neg_deltas / max(0.25, total_span)

        # Page faults & context switches rates
        minflt_per_s = 0.0
        majflt_per_s = 0.0
        vol_ctx_per_s = 0.0
        nonvol_ctx_per_s = 0.0
        per_core_thread_pct: dict[str, float] = {}
        if self.start_snap and self.end_snap:
            minflt_per_s = max(0, self.end_snap["minflt"] - self.start_snap["minflt"]) / active_dur
            majflt_per_s = max(0, self.end_snap["majflt"] - self.start_snap["majflt"]) / active_dur
            vol_ctx_per_s = max(0, self.end_snap["vol_ctx"] - self.start_snap["vol_ctx"]) / active_dur
            nonvol_ctx_per_s = max(0, self.end_snap["nonvol_ctx"] - self.start_snap["nonvol_ctx"]) / active_dur
            for c in self.core_ids:
                dj = max(0.0, self.end_snap["core_jiffies"].get(c, 0.0) - self.start_snap["core_jiffies"].get(c, 0.0))
                per_core_thread_pct[str(c)] = round((dj / self._clk_tck) / active_dur * 100.0, 2)

        per_core_sys_pct = {
            str(c): round(sum(vals) / len(vals), 2) if vals else 0.0
            for c, vals in self.per_core_samples.items()
        }
        per_core_softirq_pct = {
            str(c): round(sum(vals) / len(vals), 2) if vals else 0.0
            for c, vals in self.per_core_softirq.items()
        }

        out: dict[str, Any] = {
            "avg_cpu_pct": round(avg_cpu, 2),
            "peak_cpu_pct": round(peak_cpu, 2),
            "cpu_user_pct": round(avg_user, 2),
            "cpu_sys_pct": round(avg_sys, 2),
            "per_core_cpu_pct": per_core_sys_pct or per_core_thread_pct,
            "per_core_sys_pct": per_core_sys_pct,
            "per_core_softirq_pct": per_core_softirq_pct,
            "avg_rss_mb": round(avg_rss, 2),
            "peak_rss_mb": round(peak_rss, 2),
            "settled_rss_mb": round(settled_rss, 2),
            "post_burst_reclaimed_mb": round(post_burst_reclaimed_mb, 2),
            "rss_alloc_rate_mb_s": round(rss_alloc_rate_mb_s, 3),
            "rss_cleanup_rate_mb_s": round(rss_cleanup_rate_mb_s, 3),
            "minflt_per_s": round(minflt_per_s, 1),
            "majflt_per_s": round(majflt_per_s, 2),
            "vol_ctx_per_s": round(vol_ctx_per_s, 1),
            "nonvol_ctx_per_s": round(nonvol_ctx_per_s, 1),
            "max_threads": self.max_threads,
            "load_duration_s": round(active_dur, 2),
            "rss_timeline": [[t, v] for t, v in self.rss_timeline],
            "cpu_timeline": [[t, v] for t, v in self.cpu_timeline],
        }
        return out

    def _run(self) -> None:
        root_pid = resolve_instance_root_pid(self.instance)
        prev_utime: float | None = None
        prev_stime: float | None = None
        prev_ts: float | None = None
        prev_cores = read_proc_stat_cores(self.core_ids)

        while not self.stop_event.is_set():
            now = time.perf_counter()
            cur_cores = read_proc_stat_cores(self.core_ids)
            for c, cur in cur_cores.items():
                prev = prev_cores.get(c)
                if prev is not None:
                    d_tot = max(1, cur[3] - prev[3])
                    d_busy = max(0, (cur[0] + cur[1] + cur[2]) - (prev[0] + prev[1] + prev[2]))
                    d_sirq = max(0, cur[2] - prev[2])
                    self.per_core_samples[c].append(min(100.0, d_busy / d_tot * 100.0))
                    self.per_core_softirq[c].append(min(100.0, d_sirq / d_tot * 100.0))
            prev_cores = cur_cores

            snap = read_pid_tree_detailed(root_pid) if root_pid else None
            if snap is not None:
                if self.start_snap is None:
                    self.start_snap = snap
                self.end_snap = snap
                self.rss_samples.append(snap["rss_mb"])
                self.rss_timeline.append((round(now - self._start_ts, 2), round(snap["rss_mb"], 2)))
                self.max_threads = max(self.max_threads, snap["threads"])
                self.peak_hwm_mb = max(self.peak_hwm_mb, snap["hwm_mb"])
                if prev_utime is not None and prev_stime is not None and prev_ts is not None and now > prev_ts:
                    dt = now - prev_ts
                    u_pct = max(0.0, snap["utime"] - prev_utime) / self._clk_tck / dt * 100.0
                    s_pct = max(0.0, snap["stime"] - prev_stime) / self._clk_tck / dt * 100.0
                    self.cpu_user_samples.append(u_pct)
                    self.cpu_sys_samples.append(s_pct)
                    total_cpu = u_pct + s_pct
                    self.cpu_samples.append(total_cpu)
                    self.cpu_timeline.append((round(now - self._start_ts, 2), round(total_cpu, 2)))
                prev_utime = snap["utime"]
                prev_stime = snap["stime"]
                prev_ts = now
            elif self.instance.mode == "docker" and self.instance.container_id:
                res = sample_docker_stats(self.instance.container_id)
                if res is not None:
                    t_rel = round(now - self._start_ts, 2)
                    self.cpu_samples.append(res[0])
                    self.rss_samples.append(res[1])
                    self.cpu_timeline.append((t_rel, round(res[0], 2)))
                    self.rss_timeline.append((t_rel, round(res[1], 2)))

            self.stop_event.wait(self.interval)


def get_idle_rss_mb(instance: ServerInstance) -> float:
    pid = resolve_instance_root_pid(instance)
    if pid:
        snap = read_pid_tree_detailed(pid)
        if snap:
            return snap["rss_mb"]
    if instance.mode == "docker" and instance.container_id:
        res = sample_docker_stats(instance.container_id)
        return res[1] if res else 0.0
    return 0.0


MENDAKO_PROFILE_DEFAULTS: dict[str, dict[str, str]] = {
    "performance": {
        "DOTNET_gcServer": "1",
        "DOTNET_GCDynamicAdaptationMode": "1",
        "DOTNET_GCConserveMemory": "0",
        "DOTNET_GCRetainVM": "1",
        "DOTNET_GCHeapHardLimit": "0x40000000",
    },
    "balanced": {
        "DOTNET_gcServer": "1",
        "DOTNET_GCDynamicAdaptationMode": "1",
        "DOTNET_GCConserveMemory": "3",
        "DOTNET_GCRetainVM": "0",
        "DOTNET_GCHeapHardLimit": "0x20000000",
    },
    "low-memory": {
        "DOTNET_gcServer": "0",
        "DOTNET_GCDynamicAdaptationMode": "1",
        "DOTNET_GCConserveMemory": "7",
        "DOTNET_GCRetainVM": "0",
        "DOTNET_GCHeapHardLimit": "0x10000000",
    },
}


def start_mendako(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
    mendako_target: Path | str = "mendako:bench",
    sample_blocked: str | None = None,
    extra_env: dict[str, str] | None = None,
    extra_docker_args: list[str] | None = None,
    extra_cmd_args: list[str] | None = None,
    runtime_profile: str | None = None,
) -> ServerInstance:
    run_dir = work_dir / f"run_mendako_{uuid.uuid4().hex[:8]}"
    data_dir = run_dir / "data"
    data_dir.mkdir(parents=True, exist_ok=True)
    log_path = run_dir / "mendako.log"

    use_process = isinstance(mendako_target, Path) or (
        isinstance(mendako_target, str) and mendako_target.endswith(".dll") and Path(mendako_target).exists()
    )

    ep_name = f"mendako-{runtime_profile}" if runtime_profile else "mendako"
    ep_display = f"Mendako ({runtime_profile})" if runtime_profile else "Mendako"

    t0 = time.perf_counter()
    if use_process:
        dll_path = Path(mendako_target)
        env = os.environ.copy()
        env["MENDAKO_DATA_DIR"] = str(data_dir)
        env["WebServer__HttpPort"] = "21080"
        env["WebServer__HttpsPort"] = "21443"
        env["ASPNETCORE_URLS"] = "http://127.0.0.1:21080;https://127.0.0.1:21443"
        env["ASPNETCORE_ENVIRONMENT"] = "Production"
        env["Logging__LogLevel__Default"] = "Warning"
        env["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning"
        env["WebServer__DisableHttpsRedirection"] = "true"
        env["Ingress__Disable"] = "true"
        env["Dns__ListenAddress"] = "127.0.0.1"
        env["Dns__Port"] = "21053"
        env["Dns__DotPort"] = "21853"
        env["Dns__DoqPort"] = "21853"
        env["Dns__QueryLogging"] = "false"
        env["Metrics__Enabled"] = "false"
        env["DOTNET_TieredPGO"] = "1"
        env["DOTNET_ReadyToRun"] = "1"
        if runtime_profile:
            env["MENDAKO_PROFILE"] = runtime_profile
            env.update(MENDAKO_PROFILE_DEFAULTS[runtime_profile])
        else:
            env["DOTNET_gcServer"] = "1"
            env["DOTNET_GCHeapHardLimit"] = "0x80000000"
        if extra_env:
            env.update(extra_env)

        cmd = ["taskset", "-c", server_cpus, "dotnet", str(dll_path)]
        log_fp = log_path.open("w", encoding="utf-8")
        proc = subprocess.Popen(
            cmd,
            cwd=str(dll_path.parent),
            env=env,
            stdout=log_fp,
            stderr=subprocess.STDOUT,
            text=True,
        )
        inst = ServerInstance(
            endpoint=ServerEndpoint(
                name=ep_name,
                display_name=ep_display,
                udp_port=21053,
                tcp_port=21053,
                dot_port=21853,
                doh_url="https://127.0.0.1:21443/dns-query",
                doq_port=21853,
            ),
            mode="process",
            server_cpus=server_cpus,
            process=proc,
            data_dir=run_dir,
        )
    else:
        image_name = str(mendako_target)
        docker_cmd = [
            "docker",
            "run",
            "-d",
            "--rm",
            "--network=host",
            f"--cpuset-cpus={server_cpus}",
            "--memory=2g",
            "-e", "MENDAKO_DATA_DIR=/data",
            "-e", "WebServer__HttpPort=21080",
            "-e", "WebServer__HttpsPort=21443",
            "-e", "ASPNETCORE_URLS=http://127.0.0.1:21080;https://127.0.0.1:21443",
            "-e", "ASPNETCORE_ENVIRONMENT=Production",
            "-e", "Logging__LogLevel__Default=Warning",
            "-e", "Logging__LogLevel__Microsoft.AspNetCore=Warning",
            "-e", "WebServer__DisableHttpsRedirection=true",
            "-e", "Ingress__Disable=true",
            "-e", "Dns__ListenAddress=127.0.0.1",
            "-e", "Dns__Port=21053",
            "-e", "Dns__DotPort=21853",
            "-e", "Dns__DoqPort=21853",
            "-e", "Dns__QueryLogging=false",
            "-e", "Metrics__Enabled=false",
            "-e", "DOTNET_TieredPGO=1",
            "-e", "DOTNET_ReadyToRun=1",
        ]
        if runtime_profile:
            docker_cmd.extend(["-e", f"MENDAKO_PROFILE={runtime_profile}"])
        else:
            docker_cmd.extend([
                "-e", "DOTNET_gcServer=1",
                "-e", "DOTNET_GCHeapHardLimit=0x80000000",
            ])
        docker_cmd.extend(["-v", f"{data_dir}:/data"])
        if extra_env:
            for k, v in extra_env.items():
                docker_cmd.extend(["-e", f"{k}={v}"])
        if extra_docker_args:
            docker_cmd.extend(extra_docker_args)
        docker_cmd.append(image_name)
        if extra_cmd_args:
            docker_cmd.extend(extra_cmd_args)
        cid = subprocess.check_output(docker_cmd, text=True).strip()
        inst = ServerInstance(
            endpoint=ServerEndpoint(
                name=ep_name,
                display_name=ep_display,
                udp_port=21053,
                tcp_port=21053,
                dot_port=21853,
                doh_url="https://127.0.0.1:21443/dns-query",
                doq_port=21853,
            ),
            mode="docker",
            server_cpus=server_cpus,
            container_id=cid,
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

        # Configure settings cleanly (disable query logging for fair Release preset)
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
            ("metrics_enabled", "false"),
        ]:
            sess.request_json("PUT", f"/api/settings/{key}/set", {"value": val})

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
                    "graphObject": {"position": {"x": 80, "y": 140}},
                    "properties": {},
                    "links": {"Next": filter_id},
                },
                {
                    "id": filter_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsDomainListFilter",
                    "graphObject": {"position": {"x": 320, "y": 140}},
                    "properties": {"ListName": "BenchBlocklist"},
                    "links": {"OnMatch": block_id, "Fallback": cache_id},
                },
                {
                    "id": block_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsResponseGenerator",
                    "graphObject": {"position": {"x": 580, "y": 40}},
                    "properties": {"Mode": "NxDomain", "ContinueToNext": False},
                    "links": {},
                },
                {
                    "id": cache_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsCacheNode",
                    "graphObject": {"position": {"x": 580, "y": 240}},
                    "properties": {"MinTtlSeconds": 5, "MaxTtlSeconds": 3600, "AutoRefreshHotEnabled": False},
                    "links": {"Next": upstream_id},
                },
                {
                    "id": upstream_id,
                    "scriptFullName": "Mendako.Scripts.Default.Dns.DnsMultiUpstream",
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
        sess.request_json("POST", "/api/settings/dns/reload", {})

        wait_for_dns("127.0.0.1", 21053, timeout_s=30)
        wait_for_blocklist_active("127.0.0.1", 21053, sample_blocked, timeout_s=20)
        inst.http_session = sess
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception as exc:
        log_tail = ""
        if inst.container_id:
            try:
                logs_res = subprocess.run(
                    ["docker", "logs", "--tail", "50", inst.container_id],
                    capture_output=True, text=True, timeout=5,
                )
                log_tail = (logs_res.stdout + logs_res.stderr)[-1500:]
            except Exception:
                pass
        inst.stop()
        if not log_tail and log_path.exists():
            log_tail = log_path.read_text(encoding="utf-8", errors="ignore")[-1500:]
        raise RuntimeError(f"{exc}\n--- mendako.log tail ---\n{log_tail}") from exc


def start_adguard(
    work_dir: Path,
    server_cpus: str,
    upstream_host: str,
    upstream_port: int,
    sample_blocked: str | None = None,
) -> ServerInstance:
    run_dir = work_dir / f"run_adguard_{uuid.uuid4().hex[:8]}"
    conf_dir = run_dir / "conf"
    data_dir = run_dir / "work"
    conf_dir.mkdir(parents=True, exist_ok=True)
    data_dir.mkdir(parents=True, exist_ok=True)
    cpu_count = len(parse_cpu_list(server_cpus))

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
  cache_size: 67108864
  cache_ttl_min: 5
  cache_ttl_max: 3600
  cache_optimistic: true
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
            "-e",
            f"GOMAXPROCS={cpu_count}",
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
        server_cpus=server_cpus,
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 22053, timeout_s=45)
        wait_for_blocklist_active("127.0.0.1", 22053, sample_blocked, timeout_s=25)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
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
    sample_blocked: str | None = None,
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
            "-e",
            "DOTNET_gcServer=1",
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
        server_cpus=server_cpus,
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
            "dnssecValidation": "false",
            "allowRecursion": "true",
            "allowRecursionOnlyForPrivateNetworks": "false",
            "qpmLimitRequests": "0",
            "cacheMaximumEntries": "200000",
            "enableLogging": "false",
            "serveStale": "true",
        }
        set_url = "http://127.0.0.1:23080/api/settings/set?" + urllib.parse.urlencode(params)
        with urllib.request.urlopen(set_url, timeout=30) as resp:
            set_res = json.loads(resp.read().decode("utf-8"))
        if set_res.get("status") != "ok":
            raise RuntimeError(f"Technitium settings error: {set_res}")

        wait_for_dns("127.0.0.1", 23053, timeout_s=45)
        wait_for_blocklist_active("127.0.0.1", 23053, sample_blocked, timeout_s=30)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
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
    sample_blocked: str | None = None,
) -> ServerInstance:
    run_dir = work_dir / f"run_pihole_{uuid.uuid4().hex[:8]}"
    etc_dir = run_dir / "etc-pihole"
    etc_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(run_dir, 0o777)
    os.chmod(etc_dir, 0o777)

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
            "FTLCONF_dns_cache_size=100000",
            "-e",
            "FTLCONF_dns_rateLimit_count=0",
            "-e",
            "FTLCONF_dns_rateLimit_interval=0",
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
        server_cpus=server_cpus,
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 24053, timeout_s=60)
        wait_for_http("http://127.0.0.1:24080/api/auth", timeout_s=45)
        # Load benchmark blocklist into Pi-hole gravity
        gravity_res = subprocess.run(
            [
                "docker",
                "exec",
                cid,
                "sh",
                "-c",
                "for i in $(seq 1 20); do [ -f /etc/pihole/gravity.db ] && break; sleep 0.5; done && "
                "pihole-FTL sqlite3 /etc/pihole/gravity.db "
                "\"PRAGMA busy_timeout=5000; PRAGMA foreign_keys=OFF; DELETE FROM gravity; DELETE FROM adlist_by_group; DELETE FROM adlist; "
                "INSERT INTO adlist (address, enabled, comment) VALUES ('http://127.0.0.1:20080/blocklist.txt', 1, 'bench');\" "
                "&& pihole -g",
            ],
            capture_output=True,
            text=True,
        )
        if gravity_res.returncode != 0:
            raise RuntimeError(
                f"pihole gravity setup failed ({gravity_res.returncode}): "
                f"{gravity_res.stdout[-500:]} {gravity_res.stderr[-500:]}"
            )
        wait_for_blocklist_active("127.0.0.1", 24053, sample_blocked, timeout_s=20)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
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
    sample_blocked: str | None = None,
) -> ServerInstance:
    run_dir = work_dir / f"run_coredns_{uuid.uuid4().hex[:8]}"
    run_dir.mkdir(parents=True, exist_ok=True)
    cpu_count = len(parse_cpu_list(server_cpus))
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
            "-e",
            f"GOMAXPROCS={cpu_count}",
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
        server_cpus=server_cpus,
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 25053, timeout_s=30)
        wait_for_blocklist_active("127.0.0.1", 25053, sample_blocked, timeout_s=15)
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
    sample_blocked: str | None = None,
) -> ServerInstance:
    run_dir = work_dir / f"run_unbound_{uuid.uuid4().hex[:8]}"
    run_dir.mkdir(parents=True, exist_ok=True)
    cpu_count = len(parse_cpu_list(server_cpus))
    conf = run_dir / "unbound.conf"
    conf.write_text(
        f"""server:
    verbosity: 0
    num-threads: {cpu_count}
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
    do-not-query-localhost: no
    module-config: "iterator"
    access-control: 127.0.0.0/8 allow
    msg-cache-size: 64m
    rrset-cache-size: 128m
    outgoing-range: 4096
    num-queries-per-thread: 2048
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
        server_cpus=server_cpus,
        container_id=cid,
        data_dir=run_dir,
    )
    try:
        wait_for_dns("127.0.0.1", 26053, timeout_s=45)
        wait_for_blocklist_active("127.0.0.1", 26053, sample_blocked, timeout_s=20)
        inst.startup_ms = (time.perf_counter() - t0) * 1000.0
        time.sleep(0.5)
        inst.idle_rss_mb = get_idle_rss_mb(inst)
        return inst
    except Exception:
        inst.stop()
        raise


def _start_mendako_profile(profile: str):
    """Create a starter for Mendako configured with a specific MENDAKO_PROFILE preset."""
    def _starter(
        work_dir: Path,
        server_cpus: str,
        upstream_host: str,
        upstream_port: int,
        mendako_target: Path | str = "mendako:bench",
        sample_blocked: str | None = None,
    ) -> ServerInstance:
        return start_mendako(
            work_dir,
            server_cpus,
            upstream_host,
            upstream_port,
            mendako_target,
            sample_blocked=sample_blocked,
            runtime_profile=profile,
        )
    return _starter


SERVER_STARTERS = {
    "mendako": start_mendako,
    "mendako-performance": _start_mendako_profile("performance"),
    "mendako-balanced": _start_mendako_profile("balanced"),
    "mendako-low-memory": _start_mendako_profile("low-memory"),
    "adguard": start_adguard,
    "technitium": start_technitium,
    "pihole": start_pihole,
    "coredns": start_coredns,
    "unbound": start_unbound,
}


def cleanup_run_dir(inst: ServerInstance) -> None:
    if inst.data_dir and inst.data_dir.exists():
        shutil.rmtree(inst.data_dir, ignore_errors=True)


def collect_host_info(mendako_image: str | None = None) -> dict[str, Any]:
    """Collect hardware, CPU, and OS specifications of the benchmark runner."""
    info: dict[str, Any] = {
        "hostname": platform.node(),
        "arch": platform.machine(),
        "kernel": platform.release(),
        "os": platform.platform(),
        "cpu_model": platform.processor() or platform.machine(),
        "cpu_vendor": "",
        "cpu_mhz": 0.0,
        "cpu_cores_total": os.cpu_count() or 0,
        "l3_cache": "",
        "hypervisor": "",
        "cpu_flags_isa": [],
        "ram_total_gb": 0.0,
        "dotnet_version": "",
    }
    os_release = Path("/etc/os-release")
    if os_release.exists():
        try:
            for line in os_release.read_text(encoding="utf-8", errors="ignore").splitlines():
                if line.startswith("PRETTY_NAME="):
                    info["os"] = line.split("=", 1)[1].strip().strip('"')
                    break
        except Exception:
            pass
    cpuinfo = Path("/proc/cpuinfo")
    if cpuinfo.exists():
        try:
            mhz_vals: list[float] = []
            for line in cpuinfo.read_text(encoding="utf-8", errors="ignore").splitlines():
                if ":" not in line:
                    continue
                k, v = [p.strip() for p in line.split(":", 1)]
                kl = k.lower()
                if kl == "model name" and v and not info.get("_got_model"):
                    info["cpu_model"] = v
                    info["_got_model"] = True
                elif kl == "vendor_id" and v and not info["cpu_vendor"]:
                    info["cpu_vendor"] = v
                elif kl == "cpu mhz":
                    try:
                        mhz_vals.append(float(v))
                    except ValueError:
                        pass
                elif kl in ("flags", "features") and v and not info["cpu_flags_isa"]:
                    flags = set(v.split())
                    wanted = ("sse4_2", "aes", "avx", "avx2", "avx512f", "sha_ni", "neon", "asimd")
                    info["cpu_flags_isa"] = [f for f in wanted if f in flags]
            if mhz_vals:
                info["cpu_mhz"] = round(sum(mhz_vals) / len(mhz_vals), 1)
            info.pop("_got_model", None)
        except Exception:
            info.pop("_got_model", None)
    try:
        lscpu_res = subprocess.run(["lscpu"], capture_output=True, text=True, timeout=3)
        if lscpu_res.returncode == 0:
            for line in lscpu_res.stdout.splitlines():
                if ":" not in line:
                    continue
                k, v = [p.strip() for p in line.split(":", 1)]
                kl = k.lower()
                if kl == "model name" and v and info["cpu_model"] in ("", platform.machine()):
                    info["cpu_model"] = v
                elif kl == "l3 cache" and v:
                    info["l3_cache"] = v
                elif kl == "hypervisor vendor" and v:
                    info["hypervisor"] = v
                elif kl == "cpu max mhz" and v:
                    try:
                        info["cpu_mhz"] = round(float(v), 1)
                    except ValueError:
                        pass
    except Exception:
        pass
    meminfo = Path("/proc/meminfo")
    if meminfo.exists():
        try:
            for line in meminfo.read_text(encoding="utf-8", errors="ignore").splitlines():
                if line.startswith("MemTotal:"):
                    kb = float(line.split()[1])
                    info["ram_total_gb"] = round(kb / (1024.0 * 1024.0), 2)
                    break
        except Exception:
            pass
    try:
        res = subprocess.run(["dotnet", "--version"], capture_output=True, text=True, timeout=3)
        if res.returncode == 0:
            info["dotnet_version"] = res.stdout.strip()
    except Exception:
        pass
    if not info["dotnet_version"] and mendako_image:
        try:
            res = subprocess.run(
                ["docker", "run", "--rm", "--entrypoint", "dotnet", mendako_image, "--version"],
                capture_output=True, text=True, timeout=10,
            )
            if res.returncode == 0 and res.stdout.strip():
                info["dotnet_version"] = f"{res.stdout.strip()} (container)"
        except Exception:
            pass
    return info
