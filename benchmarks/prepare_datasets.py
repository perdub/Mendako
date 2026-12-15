#!/usr/bin/env python3
"""Prepare Tranco 1M + blocklist datasets and benchmark TLS certificates."""

from __future__ import annotations

import argparse
import io
import os
import random
import subprocess
import urllib.request
import zipfile
from pathlib import Path

TRANCO_URLS = [
    "https://tranco-list.eu/top-1m.csv.zip",
    "https://s3-us-west-1.amazonaws.com/umbrella-static/top-1m.csv.zip",
]

BLOCKLIST_URLS = [
    "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/domains/pro.mini.txt",
    "https://small.oisd.nl/domainswild2",
]


def download_bytes(urls: list[str], timeout: int = 45) -> bytes | None:
    headers = {"User-Agent": "mendako-bench/1.0"}
    for url in urls:
        try:
            req = urllib.request.Request(url, headers=headers)
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.read()
        except Exception as exc:
            print(f"[warn] failed to download {url}: {exc}")
    return None


def load_tranco_domains(cache_dir: Path, limit: int) -> list[str]:
    raw_file = cache_dir / "tranco_1m.txt"
    if not raw_file.exists():
        data = download_bytes(TRANCO_URLS)
        domains: list[str] = []
        if data:
            with zipfile.ZipFile(io.BytesIO(data)) as zf:
                csv_name = zf.namelist()[0]
                with zf.open(csv_name) as fp:
                    for line_bytes in fp:
                        line = line_bytes.decode("utf-8", errors="ignore").strip()
                        if not line or "," not in line:
                            continue
                        _, domain = line.split(",", 1)
                        domain = domain.strip().strip(".").lower()
                        if "." in domain and " " not in domain:
                            domains.append(domain)
        if not domains:
            print("[warn] using deterministic synthetic fallback domains for Tranco 1M")
            domains = [f"site{i}.cdn{i % 250}.example.net" for i in range(max(limit, 120_000))]
        raw_file.write_text("\n".join(domains) + "\n", encoding="utf-8")

    result: list[str] = []
    with raw_file.open("r", encoding="utf-8") as fp:
        for line in fp:
            d = line.strip()
            if d:
                result.append(d)
                if len(result) >= limit:
                    break
    return result


def load_blocklist_domains(cache_dir: Path, limit: int) -> list[str]:
    raw_file = cache_dir / "blocklist_raw.txt"
    if not raw_file.exists():
        data = download_bytes(BLOCKLIST_URLS)
        domains: list[str] = []
        seen: set[str] = set()
        if data:
            for raw_line in data.decode("utf-8", errors="ignore").splitlines():
                line = raw_line.strip().lower()
                if not line or line.startswith(("#", "!", ";", "[", "@@")):
                    continue
                if line.startswith("||"):
                    line = line[2:].split("^", 1)[0].split("$", 1)[0]
                elif line.startswith("*."):
                    line = line[2:]
                line = line.strip(".")
                if (
                    line
                    and "." in line
                    and " " not in line
                    and "*" not in line
                    and "/" not in line
                    and line not in seen
                ):
                    seen.add(line)
                    domains.append(line)
        if not domains:
            print("[warn] using synthetic fallback blocklist")
            domains = [f"ads{i}.tracker{i % 500}.doubleclick-bench.invalid" for i in range(max(limit, 50_000))]
        raw_file.write_text("\n".join(domains) + "\n", encoding="utf-8")

    result: list[str] = []
    with raw_file.open("r", encoding="utf-8") as fp:
        for line in fp:
            d = line.strip()
            if d:
                result.append(d)
                if len(result) >= limit:
                    break
    return result


def generate_certs(certs_dir: Path) -> None:
    certs_dir.mkdir(parents=True, exist_ok=True)
    cert_pem = certs_dir / "bench-cert.pem"
    key_pem = certs_dir / "bench-key.pem"
    cert_pfx = certs_dir / "bench-cert.pfx"
    if cert_pem.exists() and key_pem.exists() and cert_pfx.exists():
        return

    ext_cfg = certs_dir / "openssl.cnf"
    ext_cfg.write_text(
        "[req]\n"
        "distinguished_name=dn\n"
        "x509_extensions=v3_req\n"
        "prompt=no\n"
        "[dn]\n"
        "CN=dns.bench.local\n"
        "[v3_req]\n"
        "subjectAltName=DNS:dns.bench.local,DNS:localhost,IP:127.0.0.1\n",
        encoding="utf-8",
    )

    subprocess.run(
        [
            "openssl",
            "req",
            "-x509",
            "-newkey",
            "ec",
            "-pkeyopt",
            "ec_paramgen_curve:prime256v1",
            "-nodes",
            "-keyout",
            str(key_pem),
            "-out",
            str(cert_pem),
            "-days",
            "30",
            "-config",
            str(ext_cfg),
        ],
        check=True,
    )
    subprocess.run(
        [
            "openssl",
            "pkcs12",
            "-export",
            "-out",
            str(cert_pfx),
            "-inkey",
            str(key_pem),
            "-in",
            str(cert_pem),
            "-passout",
            "pass:mendako",
        ],
        check=True,
    )
    os.chmod(cert_pem, 0o644)
    os.chmod(key_pem, 0o644)
    os.chmod(cert_pfx, 0o644)


def zipf_weights(n: int, s: float = 1.05) -> list[float]:
    return [1.0 / ((i + 1) ** s) for i in range(n)]


def main() -> None:
    parser = argparse.ArgumentParser(description="Prepare DNS benchmark datasets & certs")
    parser.add_argument("--out-dir", type=Path, default=Path("benchmarks/work"))
    parser.add_argument("--mode", choices=["quick", "full"], default="full")
    parser.add_argument("--seed", type=int, default=42)
    args = parser.parse_args()

    rng = random.Random(args.seed)
    work_dir = args.out_dir.resolve()
    datasets_dir = work_dir / "datasets"
    cache_dir = work_dir / "cache"
    certs_dir = work_dir / "certs"
    datasets_dir.mkdir(parents=True, exist_ok=True)
    cache_dir.mkdir(parents=True, exist_ok=True)

    generate_certs(certs_dir)

    tranco_limit = 150_000 if args.mode == "full" else 30_000
    block_limit = 120_000 if args.mode == "full" else 25_000

    tranco = load_tranco_domains(cache_dir, tranco_limit)
    blocked = load_blocklist_domains(cache_dir, block_limit)
    blocked_set = set(blocked)
    clean_domains = [d for d in tranco if d not in blocked_set]

    # Write uniform blocklist formats for every server
    (datasets_dir / "blocklist.txt").write_text("\n".join(blocked) + "\n", encoding="utf-8")
    (datasets_dir / "blocklist_adblock.txt").write_text(
        "\n".join(f"||{d}^" for d in blocked) + "\n", encoding="utf-8"
    )
    (datasets_dir / "blocklist_hosts.txt").write_text(
        "\n".join(f"0.0.0.0 {d}" for d in blocked) + "\n", encoding="utf-8"
    )
    (datasets_dir / "blocklist_unbound.conf").write_text(
        "\n".join(f'local-zone: "{d}." always_nxdomain' for d in blocked) + "\n",
        encoding="utf-8",
    )

    # 1. Cold dataset: unique domains (85% clean Tranco + 15% blocked) shuffled
    cold_count = 80_000 if args.mode == "full" else 12_000
    cold_clean_n = min(len(clean_domains), int(cold_count * 0.85))
    cold_block_n = min(len(blocked), cold_count - cold_clean_n)
    cold_sample = clean_domains[:cold_clean_n] + blocked[:cold_block_n]
    rng.shuffle(cold_sample)
    (datasets_dir / "cold_queries.txt").write_text(
        "\n".join(f"{d} A" for d in cold_sample) + "\n", encoding="utf-8"
    )

    # 2. Hot Zipf dataset: 5k pool (85% clean + 15% blocked) sampled with Zipf skew
    pool_size = 5_000 if args.mode == "full" else 1_500
    pool_clean_n = min(len(clean_domains), int(pool_size * 0.85))
    pool_block_n = min(len(blocked), pool_size - pool_clean_n)
    hot_pool = clean_domains[:pool_clean_n] + blocked[:pool_block_n]
    rng.shuffle(hot_pool)
    weights = zipf_weights(len(hot_pool))
    hot_total = 100_000 if args.mode == "full" else 20_000
    hot_stream = rng.choices(hot_pool, weights=weights, k=hot_total)
    (datasets_dir / "hot_zipf_queries.txt").write_text(
        "\n".join(f"{d} A" for d in hot_stream) + "\n", encoding="utf-8"
    )

    # 3. Filter stress dataset: 50% blocked / 50% clean
    stress_half = 25_000 if args.mode == "full" else 5_000
    stress_sample = clean_domains[:stress_half] + blocked[:stress_half]
    rng.shuffle(stress_sample)
    (datasets_dir / "filter_stress_queries.txt").write_text(
        "\n".join(f"{d} A" for d in stress_sample) + "\n", encoding="utf-8"
    )

    print(
        f"Prepared datasets in {datasets_dir}: "
        f"blocklist={len(blocked)}, cold={len(cold_sample)}, hot_pool={len(hot_pool)}, hot_stream={len(hot_stream)}"
    )


if __name__ == "__main__":
    main()
