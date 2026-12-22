r"""Zero-dependency Python example: invoke native telem.exe report --json and enforce CI gates.

Usage:
    python examples/scripts/parse_report.py latest
    python examples/scripts/parse_report.py C:\Games\SPT5\BepInEx\plugins\ODT-Telemetry\captures\<capture>.zip
    python examples/scripts/parse_report.py latest --max-p95-ms 20.0 --fail-on-high
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]


def find_telem_exe() -> Path | None:
    candidates = [
        REPO_ROOT / "telem.exe",
        REPO_ROOT / "Host" / "bin" / "Release" / "net10.0" / "win-x64" / "publish" / "telem.exe",
        REPO_ROOT / "Host" / "bin" / "Debug" / "net10.0" / "telem.exe",
    ]
    existing = [p for p in candidates if p.is_file()]
    if not existing:
        return None
    if candidates[0].is_file():
        return candidates[0]
    return max(existing, key=lambda p: p.stat().st_mtime)


def run_report_json(capture: str) -> dict:
    exe = find_telem_exe()
    if exe is None:
        raise FileNotFoundError(f"telem.exe not found under {REPO_ROOT}. Publish Host\\Telem.Cli.csproj first.")
    cmd = [str(exe), "report", capture, "--json"]

    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"telem report failed (rc={proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()}")
    return json.loads(proc.stdout)


def main() -> int:
    parser = argparse.ArgumentParser(description="Parse ODT-Telemetry v3 BundleSummary JSON via telem.exe.")
    parser.add_argument("capture", help="Capture folder, .zip archive, bare name, or 'latest' / 'latest~N'")
    parser.add_argument(
        "--max-p95-ms",
        type=float,
        default=None,
        help="Optional CI gate: exit non-zero if frametime p95 exceeds this ms threshold",
    )
    parser.add_argument(
        "--fail-on-high",
        action="store_true",
        help="Optional CI gate: exit non-zero if any Critical or High finding is triggered",
    )
    args = parser.parse_args()

    try:
        summary = run_report_json(args.capture)
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    sys_info = summary.get("system") or {}
    frames = summary.get("frames") or {}
    mem = summary.get("memory") or {}
    findings = summary.get("findings") or []

    print(f"Capture   : {sys_info.get('capture_id') or args.capture} ({summary.get('source_kind', 'replay')})")
    print(f"Map       : {sys_info.get('map') or 'unknown'} | Mods: {sys_info.get('client_mods_count', 0)}")
    if frames.get("count", 0) > 0:
        print(
            f"Frametime : p50={frames.get('p50_dt_ms', 0):.2f} ms ({frames.get('fps_p50', 0):.1f} FPS), "
            f"p95={frames.get('p95_dt_ms', 0):.2f} ms, max={frames.get('max_dt_ms', 0):.1f} ms "
            f"(n={frames.get('count', 0)})"
        )
    if mem.get("process_private_mb") is not None:
        coreclr = mem.get("coreclr_heap_mb")
        pool_live = mem.get("il2cpp_pool_live")
        gc_label = "Boehm" if (coreclr is not None or pool_live is not None) else "Mono"
        extra = ""
        if coreclr is not None:
            extra += f", CoreCLR={coreclr:.1f} MB"
        if pool_live is not None:
            extra += f", Il2CppPool={pool_live}"
        print(
            f"Memory    : Private={mem.get('process_private_mb'):.0f} MB, "
            f"{gc_label}={mem.get('mono_used_mb') or 0:.0f} MB{extra}, "
            f"DXGI Local={mem.get('dxgi_local_mb') or 0:.0f} MB, "
            f"NonLocal={mem.get('dxgi_nonlocal_mb') or 0:.0f} MB"
        )

    print(
        f"Errors    : {summary.get('real_errors', 0)} real / {summary.get('noise_errors', 0)} noise | "
        f"Freezes={summary.get('gameplay_freezes', 0)} (+{summary.get('loading_stalls', 0)} load)"
    )

    if findings:
        print(f"\nFindings ({len(findings)}):")
        for f in findings[:12]:
            print(f"  - [{f.get('severity', '?')}] {f.get('id', '?')}: {f.get('title', '')}")
    else:
        print("\nFindings  : none")

    failed = False
    p95 = float(frames.get("p95_dt_ms") or 0.0)
    if args.max_p95_ms is not None and frames.get("count", 0) > 0 and p95 > args.max_p95_ms:
        print(f"\nFAIL: p95 frametime {p95:.2f} ms exceeded --max-p95-ms {args.max_p95_ms:.2f}", file=sys.stderr)
        failed = True

    if args.fail_on_high:
        high = [f for f in findings if str(f.get("severity", "")).lower() in ("critical", "high")]
        if high:
            print(f"\nFAIL: {len(high)} Critical/High finding(s) detected.", file=sys.stderr)
            failed = True

    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
