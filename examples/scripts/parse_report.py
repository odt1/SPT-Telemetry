r"""Zero-dependency Python example: parse report.json, check confounds, and query capture.duckdb.

Usage:
    python examples/scripts/parse_report.py latest
    python examples/scripts/parse_report.py C:\Games\SPT\BepInEx\plugins\ODT-Telemetry\captures\<capture>
    python examples/scripts/parse_report.py latest --max-regression-ms 0.5
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

# Make the repo's zero-dependency `telem` package importable from any working directory.
REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

from telem import resolve_default_captures_dir  # noqa: E402
from telem.bundle import query_duckdb_json  # noqa: E402
from telem.cli import _resolve_capture_dir  # noqa: E402

_CONFOUND_WARN_KEYS = (
    ("camera_turn_warn", lambda c: f"Camera turn max={c.get('max_cam_turn_deg')} deg"),
    ("clouds_crossed_0_4", lambda c: f"Clouds crossed 0.4 ({c.get('cloud_min')}..{c.get('cloud_max')})"),
    ("clouds_range_warn", lambda c: f"Cloud range={c.get('cloud_range')} ({c.get('cloud_min')}..{c.get('cloud_max')})"),
    ("sun_shadows_inactive_clouds", lambda c: f"Sun shadows inactive (clouds >= 0.4, mean shadow casters={c.get('mean_shadow_casters')})"),
    ("gc_warn", lambda c: f"Mono GC collections: {c.get('gc_frames')} frames ({c.get('gc_gen0_total')} gen0)"),
    ("bots_swing_warn", lambda c: f"Bot count swing: {c.get('bots_min')}..{c.get('bots_max')} (delta={c.get('bots_swing')})"),
    ("baseline_drift_warn", lambda c: f"Baseline drift spread={(c.get('baseline_stability') or {}).get('spread_ms')} ms"),
    ("engine_burst_warn", lambda c: f"Transient engine bursts: {len((c.get('transient_bursts') or {}).get('items') or [])}"),
)


def main() -> int:
    parser = argparse.ArgumentParser(description="Parse SPT-Telemetry report.json and query capture.duckdb.")
    parser.add_argument("capture", help="Capture folder path or 'latest' / 'latest~N'")
    parser.add_argument(
        "--captures-dir",
        default=str(resolve_default_captures_dir()),
        help="Captures root used to resolve 'latest' aliases",
    )
    parser.add_argument(
        "--max-regression-ms",
        type=float,
        default=None,
        help="Optional CI regression gate: exit non-zero if any A/B test phase slows down by more than this ms",
    )
    args = parser.parse_args()

    cap_dir = _resolve_capture_dir(args.capture, Path(args.captures_dir))
    report_path = cap_dir / "report.json"
    db_path = cap_dir / "capture.duckdb"
    if not report_path.is_file():
        print(f"report.json not found in {cap_dir}. Run `telem report {cap_dir} --rebuild` first.", file=sys.stderr)
        return 2

    report = json.loads(report_path.read_text(encoding="utf-8-sig"))
    verdict = report.get("verdict") or {}
    reasons = "; ".join(verdict.get("reasons") or [])
    print(f"Capture       : {report.get('capture_id') or cap_dir.name}")
    print(f"Verdict       : {verdict.get('classification', 'unknown')} — {reasons}")

    confounds = report.get("confounds") or {}
    active_warnings = [fmt(confounds) for key, fmt in _CONFOUND_WARN_KEYS if confounds.get(key)]
    if active_warnings:
        print(f"Confounds ({len(active_warnings)}):")
        for msg in active_warnings:
            print(f"  - {msg}")
    else:
        print("Confounds     : none detected")

    ab_diffs = report.get("ab_diffs") or []
    failed_gate = False
    if ab_diffs:
        print("\nFlanking-Baseline A/B Deltas:")
        for d in ab_diffs:
            delta = float(d.get("delta_median_ms", 0.0))
            ci_lo = d.get("ci95_lo_ms")
            ci_hi = d.get("ci95_hi_ms")
            flags = ",".join(d.get("flags") or []) or "-"
            ci_str = f"[{ci_lo:+.2f}, {ci_hi:+.2f}]" if ci_lo is not None and ci_hi is not None else "n/a"
            print(
                f"  - {d.get('name', '?'):<24} delta={delta:+.3f} ms  95%CI={ci_str:<16}  "
                f"dCPU={float(d.get('delta_cpu_busy_ms') or 0):+.2f}  "
                f"dGPU={float(d.get('delta_gpu_ms') or 0):+.2f}  "
                f"dShadowC={float(d.get('delta_shadow_casters') or 0):+.0f}  flags={flags}"
            )
            if args.max_regression_ms is not None and delta > args.max_regression_ms:
                failed_gate = True

    if db_path.is_file():
        rows = query_duckdb_json(
            db_path,
            """
            SELECT module, symbol, is_jit, SUM(samples) AS samples
            FROM v_etw_hotspots
            WHERE thread_role = 'Main'
            GROUP BY module, symbol, is_jit
            ORDER BY samples DESC
            LIMIT 8;
            """,
        )
        if rows:
            print("\nTop 8 Main-Thread ETW Hotspots (from capture.duckdb):")
            for r in rows:
                tag = "[JIT]" if r.get("is_jit") else "[NAT]"
                print(f"  - {tag} {r.get('module')}!{r.get('symbol')}  ({r.get('samples')} samples)")

    if failed_gate:
        print(f"\nFAIL: At least one phase exceeded --max-regression-ms {args.max_regression_ms}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
