#!/usr/bin/env python3
"""Fixed-workload latency and throughput benchmark for OrdersApi."""

from __future__ import annotations

import argparse
from datetime import date
import json
import math
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parent.parent
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def _free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def _request(url: str, method: str = "GET", payload: dict | None = None, headers: dict | None = None) -> tuple[int, bytes]:
    hdr = {"Accept": "application/json"}
    if headers:
        hdr.update(headers)
    body = None
    if payload is not None:
        hdr["Content-Type"] = "application/json"
        body = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(url, data=body, headers=hdr, method=method)
    with OPENER.open(req, timeout=10) as resp:
        return resp.status, resp.read()


def _percentile(samples: list[float], pct: float) -> float:
    ordered = sorted(samples)
    idx = min(len(ordered) - 1, max(0, math.ceil(pct * len(ordered)) - 1))
    return ordered[idx]


def run_benchmark(iterations: int = 100, warmup: int = 15) -> tuple[list[dict], str]:
    port = _free_port()
    base = f"http://127.0.0.1:{port}"
    subprocess.run(
        ["dotnet", "build", str(ROOT / "src/OrdersApi/OrdersApi.csproj"), "--configuration", "Release"],
        cwd=ROOT, check=True, stdout=subprocess.DEVNULL,
    )

    with tempfile.TemporaryDirectory() as td:
        env = {**os.environ, "ConnectionStrings__Orders": f"Data Source={Path(td) / 'bench.db'}", "ASPNETCORE_ENVIRONMENT": "Development"}
        proc = subprocess.Popen(
            ["dotnet", "run", "--no-build", "--configuration", "Release", "--project", str(ROOT / "src/OrdersApi/OrdersApi.csproj"), "--urls", base],
            cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        try:
            for _ in range(60):
                try:
                    code, _ = _request(f"{base}/healthz")
                    if code == 200:
                        break
                except Exception:
                    time.sleep(0.25)
            else:
                raise RuntimeError("OrdersApi failed to become healthy within 15s")

            # Seed one authorised Open Banking consent for payment benchmark
            _, raw_consent = _request(
                f"{base}/openbanking/v1/consents",
                method="POST",
                payload={"accountId": "customer_demo", "permissions": ["ReadAccounts", "WritePayments"]},
                headers={"Authorization": "Bearer dev-token"},
            )
            consent_id = json.loads(raw_consent)["id"]

            workloads = [
                ("GET /healthz", "GET", "/healthz", None, None),
                ("POST /api/orders", "POST", "/api/orders", {"customerName": "BenchCo", "items": [{"productName": "Node", "quantity": 2, "unitPrice": 15.0}]}, None),
                ("POST /api/countryrules/evaluate", "POST", "/api/countryrules/evaluate", {"countryCode": "at", "netAmount": 100.0, "uidNumber": "ATU12345678"}, None),
                ("POST /openbanking/v1/payments", "POST", "/openbanking/v1/payments", {"consentId": consent_id, "accountId": "customer_demo", "amountCents": 1, "currency": "USD"}, {"Authorization": "Bearer dev-token"}),
            ]

            rows: list[dict] = []
            for label, method, path, payload, extra_hdr in workloads:
                for i in range(warmup):
                    hdr = dict(extra_hdr or {})
                    if "payments" in path:
                        hdr["Idempotency-Key"] = f"warm-{i}"
                    _request(base + path, method=method, payload=payload, headers=hdr)

                lat_ms: list[float] = []
                ok = 0
                t_wall0 = time.perf_counter()
                for i in range(iterations):
                    hdr = dict(extra_hdr or {})
                    if "payments" in path:
                        hdr["Idempotency-Key"] = f"bench-{i}"
                    t0 = time.perf_counter()
                    code, _ = _request(base + path, method=method, payload=payload, headers=hdr)
                    lat_ms.append((time.perf_counter() - t0) * 1000.0)
                    if 200 <= code < 300:
                        ok += 1
                wall_s = max(time.perf_counter() - t_wall0, 1e-9)
                rows.append({
                    "endpoint": label,
                    "requests": iterations,
                    "ok": ok,
                    "p50_ms": _percentile(lat_ms, 0.50),
                    "p95_ms": _percentile(lat_ms, 0.95),
                    "rps": iterations / wall_s,
                })
        finally:
            proc.terminate()
            proc.wait(timeout=5)

    lines = [
        "| Endpoint | Requests | Pass | p50 (ms) | p95 (ms) | Throughput (req/s) |",
        "|---|---:|---:|---:|---:|---:|",
    ]
    for r in rows:
        lines.append(
            f"| `{r['endpoint']}` | {r['requests']} | {r['ok']}/{r['requests']} | {r['p50_ms']:.2f} | {r['p95_ms']:.2f} | {r['rps']:.1f} |"
        )
    return rows, "\n".join(lines) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description="Benchmark OrdersApi HTTP endpoints.")
    parser.add_argument("--iterations", type=int, default=100)
    parser.add_argument("--out", default="")
    args = parser.parse_args()

    _, table = run_benchmark(iterations=args.iterations)
    md = (
        f"# OrdersApi Benchmark Results ({date.today().isoformat()})\n\n"
        f"Command: `python3 bench/run_bench.py --iterations {args.iterations} --out results/{date.today().isoformat()}.md`\n\n"
        + table
    )
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(md, encoding="utf-8")
    print(table)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
