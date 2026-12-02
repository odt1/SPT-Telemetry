"""Command-line interface for ODT-Telemetry (`just telem ...`)."""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime
from pathlib import Path
from typing import Any

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
    __package__ = "telem"

from . import (
    DEFAULT_CAPTURES_DIR,
    DEFAULT_HOST,
    DEFAULT_PORT,
    DEFAULT_SPT_ROOT,
    DEFAULT_WATCH_PORT,
    get_qpc_frequency,
)
from .bundle import build_bundle, run_duckdb_sql
from .client import TelemetryClient, TelemetryClientError
from .etw import cancel_wpr, process_etl, start_wpr, stop_wpr
from .harvester import harvest_all
from .presentmon import PresentMonSession, normalize_presentmon_csv
from .report import generate_report
from .watch import run_coordinated_capture, run_watch_server


def _print_json(obj: Any) -> None:
    print(json.dumps(obj, indent=2, ensure_ascii=False))


def _parse_kv_params(pairs: list[str] | None) -> dict[str, str]:
    params: dict[str, str] = {}
    for item in pairs or []:
        if "=" in item:
            k, v = item.split("=", 1)
            params[k.strip()] = v.strip()
        elif item.strip():
            params[item.strip()] = "true"
    return params


def _wait_for_file_ready(path: Path, timeout_sec: float = 10.0) -> bool:
    deadline = time.monotonic() + timeout_sec
    last_size = -1
    stable_ticks = 0
    while time.monotonic() < deadline:
        if path.is_file():
            sz = path.stat().st_size
            if sz > 0 and sz == last_size:
                stable_ticks += 1
                if stable_ticks >= 2:
                    return True
            else:
                last_size = sz
                stable_ticks = 0
        time.sleep(0.15)
    return path.is_file() and path.stat().st_size > 0


def _cmd_status(args: argparse.Namespace, client: TelemetryClient) -> int:
    _print_json(client.get_status())
    return 0


def _cmd_caps(args: argparse.Namespace, client: TelemetryClient) -> int:
    _print_json(client.get_capabilities())
    return 0


def _cmd_snap(args: argparse.Namespace, client: TelemetryClient) -> int:
    params = _parse_kv_params(args.param)
    data = client.get_snapshot(args.domain, params=params or None)
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"Saved snapshot '{args.domain}' -> {out_path}")
    else:
        _print_json(data)
    return 0


def _cmd_action(args: argparse.Namespace, client: TelemetryClient) -> int:
    body: dict[str, Any] = {}
    if args.file:
        body = json.loads(Path(args.file).read_text(encoding="utf-8-sig"))
    elif args.json:
        body = json.loads(args.json)
    data = client.post_action(args.domain, args.verb, body=body)
    _print_json(data)
    return 0


def _cmd_capture(args: argparse.Namespace, client: TelemetryClient) -> int:
    snaps = [s.strip() for s in (args.snapshots or "").split(",") if s.strip()]
    res = run_coordinated_capture(
        client,
        duration=args.duration,
        tag=args.tag,
        enable_player_loop=not args.no_player_loop,
        enable_etw=not args.no_etw,
        enable_presentmon=not args.no_presentmon,
        enable_harvest=not args.no_harvest,
        snapshots=snaps,
        spt_root=Path(args.spt_root),
    )
    if args.print_report:
        print("\n" + Path(res["report_md"]).read_text(encoding="utf-8"))
    return 0


def _cmd_bench(args: argparse.Namespace, client: TelemetryClient) -> int:
    qpc_freq = get_qpc_frequency()
    try:
        env = client.get_status_envelope()
        if isinstance(env.get("qpc_freq"), int) and env["qpc_freq"] > 0:
            qpc_freq = env["qpc_freq"]
    except TelemetryClientError:
        pass

    start_res = client.bench_run(args.preset)
    cap_dir = Path(start_res.get("capture_dir") or "")
    if not str(cap_dir):
        raise RuntimeError(f"bench/run did not return capture_dir: {start_res}")
    cap_dir.mkdir(parents=True, exist_ok=True)
    print(
        f"[bench] Started '{args.preset}' ({start_res.get('total_phases', '?')} phases, "
        f"~{start_res.get('estimated_sec', '?')}s) -> {cap_dir}",
        flush=True,
    )

    warnings: list[str] = []
    pm_session = PresentMonSession()
    pm_started = False
    if args.presentmon:
        pm_res = pm_session.start(cap_dir / "presentmon.csv")
        pm_started = bool(pm_res.get("started"))
        if pm_res.get("warning"):
            warnings.append(pm_res["warning"])
            print(f"[bench] WARN: {pm_res['warning']}", flush=True)

    wpr_started = False
    if args.etw:
        wpr_res = start_wpr()
        wpr_started = bool(wpr_res.get("started"))
        if wpr_res.get("warning"):
            warnings.append(wpr_res["warning"])
            print(f"[bench] WARN: {wpr_res['warning']}", flush=True)

    last_phase_msg = ""
    try:
        while True:
            st = client.bench_status()
            if not st.get("running"):
                last_res = st.get("last_result") or {}
                print(
                    f"[bench] Completed ({last_res.get('status', 'done')}, "
                    f"{last_res.get('frames', '?')} frames, "
                    f"{last_res.get('phases_completed', '?')} phases).",
                    flush=True,
                )
                break
            msg = (
                f"[bench] Phase {int(st.get('phase_index', 0)) + 1}/{st.get('total_phases', '?')}: "
                f"{st.get('phase_name', '?')} ({'SETTLE' if st.get('in_settle') else 'MEAS'})"
            )
            if msg != last_phase_msg:
                print(msg, flush=True)
                last_phase_msg = msg
            time.sleep(max(0.15, float(args.poll)))
    except KeyboardInterrupt:
        print("\n[bench] Interrupted; aborting benchmark cleanly...", flush=True)
        try:
            client.bench_abort("cli_interrupt")
        except Exception:
            pass
        if wpr_started:
            cancel_wpr()
        if pm_started:
            pm_session.stop()
        return 130

    # Optional post-bench snapshots.
    snaps = [s.strip() for s in (args.snapshots or "").split(",") if s.strip()]
    if snaps:
        snaps_dir = cap_dir / "snapshots"
        snaps_dir.mkdir(parents=True, exist_ok=True)
        for dom in snaps:
            try:
                snap_data = client.get_snapshot(dom)
                (snaps_dir / f"{dom}.json").write_text(json.dumps(snap_data, indent=2), encoding="utf-8")
            except TelemetryClientError as exc:
                warnings.append(f"Snapshot '{dom}' failed: {exc}")

    if pm_started:
        pm_stop = pm_session.stop()
        if pm_stop.get("warning"):
            warnings.append(pm_stop["warning"])
        pm_csv = cap_dir / "presentmon.csv"
        if pm_csv.is_file() and pm_csv.stat().st_size > 0:
            norm = normalize_presentmon_csv(pm_csv, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
            print(f"[bench] PresentMon normalized: {norm.get('rows', 0)} presents", flush=True)

    phases_path = cap_dir / "phases.json"
    phases_meta = json.loads(phases_path.read_text(encoding="utf-8-sig")) if phases_path.is_file() else None

    if wpr_started:
        etl_path = cap_dir / "trace.etl"
        wpr_stop = stop_wpr(etl_path)
        if wpr_stop.get("ok"):
            print("[bench] Processing WPR trace + live JIT resolve...", flush=True)
            etw_res = process_etl(etl_path, cap_dir, client=client, phases=phases_meta, qpc_freq=qpc_freq)
            jit = etw_res.get("jit") or {}
            print(
                f"[bench] ETW processed: {etw_res.get('sample_rows', 0)} samples, "
                f"JIT resolved {jit.get('found', 0)}/{jit.get('requested', 0)}",
                flush=True,
            )
        elif wpr_stop.get("warning"):
            warnings.append(wpr_stop["warning"])
            print(f"[bench] WARN: {wpr_stop['warning']}", flush=True)

    if not args.no_harvest:
        try:
            harvest_all(cap_dir, spt_root=Path(args.spt_root))
        except Exception as exc:
            warnings.append(f"Harvester warning: {exc}")

    _wait_for_file_ready(cap_dir / "frames.csv", timeout_sec=10.0)
    build_bundle(cap_dir, qpc_freq=qpc_freq, metadata={"warnings": warnings})
    rep = generate_report(cap_dir, rebuild_bundle=False)
    print(f"[bench] Report written: {rep['report_md']}\n", flush=True)
    print(rep["markdown"])
    return 0


def _cmd_probe(args: argparse.Namespace, client: TelemetryClient) -> int:
    start_res = client.probe_run(
        args.preset,
        duration_sec=args.duration,
        capture_callers=args.callers,
        save_dir=args.save_dir,
    )
    print(
        f"[probe] Started '{start_res.get('name', args.preset)}' "
        f"({start_res.get('patched', '?')} patched targets, {start_res.get('duration_sec', args.duration)}s)...",
        flush=True,
    )
    for w in start_res.get("warnings") or []:
        print(f"[probe] WARN: {w}", flush=True)

    while True:
        st = client.probe_status()
        if not st.get("running"):
            result = st.get("last_result") or {}
            break
        time.sleep(0.25)

    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"[probe] Saved JSON -> {out_path}")

    methods = result.get("methods") or []
    print(
        f"\nProbe `{result.get('name', '?')}` — {result.get('frames', 0)} frames "
        f"({result.get('elapsed_sec', 0)}s, stack_walks={result.get('stack_walks', 0)})"
    )
    print(f"{'Label':<36} {'Calls/f':>8} {'Incl ms/f':>10} {'Self ms/f':>10} {'Avg us':>9} {'MaxF ms':>8}  Top Caller")
    print("-" * 112)
    for m in methods:
        callers = m.get("top_callers") or []
        top_c = f"{callers[0]['caller']} ({callers[0]['calls']})" if callers else "-"
        label = str(m.get("label") or m.get("method") or "")
        if len(label) > 36:
            label = label[:33] + "..."
        print(
            f"{label:<36} {float(m.get('calls_per_frame', 0)):>8.2f} "
            f"{float(m.get('inclusive_ms_per_frame', 0)):>10.4f} "
            f"{float(m.get('self_ms_per_frame', 0)):>10.4f} "
            f"{float(m.get('avg_us_per_call', 0)):>9.2f} "
            f"{float(m.get('max_frame_ms', 0)):>8.2f}  {top_c}"
        )
    return 0


def _cmd_flush(args: argparse.Namespace, client: TelemetryClient) -> int:
    cap = client.capture_flush(seconds=args.seconds, tag=args.tag)
    cap_dir = Path(cap.get("directory") or "")
    print(f"[flush] Flushed {cap.get('frame_count', '?')} frames -> {cap_dir}", flush=True)

    if str(cap_dir) and _wait_for_file_ready(cap_dir / "frames.csv", timeout_sec=10.0):
        if args.harvest:
            harvest_all(cap_dir, spt_root=Path(args.spt_root))
        if not args.no_bundle:
            build_bundle(cap_dir)
            rep = generate_report(cap_dir, rebuild_bundle=False)
            print(f"[flush] Report written: {rep['report_md']}", flush=True)
    return 0


def _cmd_harvest(args: argparse.Namespace, _client: TelemetryClient) -> int:
    if args.out:
        out_dir = Path(args.out)
    else:
        stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        out_dir = Path(args.captures_dir) / f"{stamp}_harvest"
    summary = harvest_all(out_dir, spt_root=Path(args.spt_root))
    print(f"[harvest] Saved to {out_dir / 'logs_slice'}")
    _print_json(summary)
    return 0


def _cmd_bundle(args: argparse.Namespace, client: TelemetryClient) -> int:
    cap_dir = Path(args.capture_dir).resolve()
    etl_path = cap_dir / "trace.etl"
    if etl_path.is_file() and not (cap_dir / "etw_samples.csv").is_file():
        live_client = client if client.is_reachable(timeout=1.0) else None
        phases_path = cap_dir / "phases.json"
        phases = json.loads(phases_path.read_text(encoding="utf-8-sig")) if phases_path.is_file() else None
        process_etl(etl_path, cap_dir, client=live_client, phases=phases)
    manifest = build_bundle(cap_dir)
    _print_json(manifest)
    return 0


def _cmd_report(args: argparse.Namespace, _client: TelemetryClient) -> int:
    cap_dir = Path(args.capture_dir).resolve()
    rep = generate_report(cap_dir, rebuild_bundle=args.rebuild)
    print(f"Report written: {rep['report_md']}")
    if args.print_report:
        print("\n" + rep["markdown"])
    return 0


def _cmd_sql(args: argparse.Namespace, _client: TelemetryClient) -> int:
    cap_dir = Path(args.capture_dir).resolve()
    db_path = cap_dir if cap_dir.suffix.lower() == ".duckdb" else (cap_dir / "capture.duckdb")
    if not db_path.is_file():
        raise FileNotFoundError(f"capture.duckdb not found at {db_path}")
    res = run_duckdb_sql(db_path, args.query, readonly=True, json_output=args.json)
    if res.stdout:
        print(res.stdout, end="")
    if res.stderr:
        print(res.stderr, file=sys.stderr, end="")
    return res.returncode


def _cmd_watch(args: argparse.Namespace, _client: TelemetryClient) -> int:
    snaps = tuple(s.strip() for s in (args.snapshots or "").split(",") if s.strip())
    return run_watch_server(
        host=DEFAULT_HOST,
        port=args.watch_port,
        game_port=args.port,
        duration=args.duration,
        snapshots=snaps,
        enable_etw=not args.no_etw,
        enable_presentmon=not args.no_presentmon,
        enable_harvest=not args.no_harvest,
        captures_dir=Path(args.captures_dir),
        spt_root=Path(args.spt_root),
    )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="telem",
        description="ODT-Telemetry host orchestrator, ETW/PresentMon capture, DuckDB bundler, and AI-first analyzer.",
    )
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="In-game control plane port (default: 7777)")
    parser.add_argument(
        "--captures-dir",
        default=str(DEFAULT_CAPTURES_DIR),
        help=f"Captures directory (default: {DEFAULT_CAPTURES_DIR})",
    )
    parser.add_argument(
        "--spt-root",
        default=str(DEFAULT_SPT_ROOT),
        help=f"SPT install root for log harvesting (default: {DEFAULT_SPT_ROOT})",
    )

    sub = parser.add_subparsers(dest="command", required=True)

    p_status = sub.add_parser("status", help="Fetch live /status from EFT")
    p_status.set_defaults(func=_cmd_status)

    p_caps = sub.add_parser("caps", help="Fetch /capabilities catalog from EFT")
    p_caps.set_defaults(func=_cmd_caps)

    p_snap = sub.add_parser("snap", help="Fetch /snapshot/<domain>")
    p_snap.add_argument("domain", help="Snapshot domain (e.g. core, mods, configs, shadows, scene, bots, harmony, leaks, errors, ui)")
    p_snap.add_argument("--out", help="Write snapshot JSON to file")
    p_snap.add_argument("--param", action="append", help="Query parameter k=v (repeatable)")
    p_snap.set_defaults(func=_cmd_snap)

    p_act = sub.add_parser("action", help="Invoke POST /action/<domain>/<verb>")
    p_act.add_argument("domain", help="Target domain (e.g. raid, weather, bots, core, menu)")
    p_act.add_argument("verb", help="Action verb (e.g. pose, freeze_cam, set, lock, clear, pause_ai, spawn)")
    p_act.add_argument("--json", help="Inline JSON request body")
    p_act.add_argument("--file", help="Path to JSON file for request body")
    p_act.set_defaults(func=_cmd_action)

    p_cap = sub.add_parser("capture", help="Run a coordinated live capture (frames + WPR + PresentMon + JIT + DuckDB + report)")
    p_cap.add_argument("--duration", type=float, default=15.0, help="Capture duration in seconds (default: 15)")
    p_cap.add_argument("--tag", default="capture", help="Capture tag (default: capture)")
    p_cap.add_argument("--no-etw", action="store_true", help="Skip WPR/xperf ETW capture")
    p_cap.add_argument("--no-presentmon", action="store_true", help="Skip PresentMon GPU/Present capture")
    p_cap.add_argument("--no-harvest", action="store_true", help="Skip forensic log/RaidReview harvesting")
    p_cap.add_argument("--no-player-loop", action="store_true", help="Do not attach PlayerLoop stage markers")
    p_cap.add_argument("--snapshots", default="", help="Comma-separated snapshot domains to collect (e.g. shadows,bots)")
    p_cap.add_argument("--print", dest="print_report", action="store_true", help="Print report.md to stdout when done")
    p_cap.set_defaults(func=_cmd_capture)

    p_bench = sub.add_parser("bench", help="Run a bracketed interleaved A/B benchmark preset or JSON spec")
    p_bench.add_argument("preset", help="Preset filename (e.g. sun_shadows.json) or path to ExperimentSpec JSON")
    p_bench.add_argument("--etw", action="store_true", help="Also record WPR ETW trace + live JIT resolve")
    p_bench.add_argument("--presentmon", action="store_true", help="Also record PresentMon GPU/Present metrics")
    p_bench.add_argument("--no-harvest", action="store_true", help="Skip forensic log/RaidReview harvesting")
    p_bench.add_argument("--snapshots", default="", help="Comma-separated post-bench snapshot domains")
    p_bench.add_argument("--poll", type=float, default=0.5, help="Status poll interval in seconds (default: 0.5)")
    p_bench.set_defaults(func=_cmd_bench)

    p_probe = sub.add_parser("probe", help="Run a time-boxed surgical Harmony probe preset or JSON spec")
    p_probe.add_argument("preset", help="Probe preset name (e.g. bot_update, physics_casts, ui_rebuild) or JSON path")
    p_probe.add_argument("--duration", type=float, default=None, help="Probe duration override in seconds")
    p_probe.add_argument("--callers", action="store_true", help="Capture sampled caller stacks")
    p_probe.add_argument("--save-dir", default=None, help="Optional capture directory to save probe JSON")
    p_probe.add_argument("--out", default=None, help="Optional output file path for probe JSON")
    p_probe.set_defaults(func=_cmd_probe)

    p_flush = sub.add_parser("flush", help="Flush trailing ring buffer to disk and bundle")
    p_flush.add_argument("--seconds", type=float, default=60.0, help="Trailing seconds to flush (default: 60)")
    p_flush.add_argument("--tag", default="replay", help="Capture tag (default: replay)")
    p_flush.add_argument("--harvest", action="store_true", help="Also harvest logs, crashes, and RaidReview")
    p_flush.add_argument("--no-bundle", action="store_true", help="Skip DuckDB bundle and report generation")
    p_flush.set_defaults(func=_cmd_flush)

    p_harv = sub.add_parser("harvest", help="Harvest logs, WER dumps, RaidReview DB, and ModProfiler summary")
    p_harv.add_argument("--out", default=None, help="Target output directory")
    p_harv.set_defaults(func=_cmd_harvest)

    p_bun = sub.add_parser("bundle", help="Build Parquet files + capture.duckdb + manifest.json for a capture dir")
    p_bun.add_argument("capture_dir", help="Path to capture directory containing frames.csv")
    p_bun.set_defaults(func=_cmd_bundle)

    p_rep = sub.add_parser("report", help="Generate report.md and report.json for a capture dir")
    p_rep.add_argument("capture_dir", help="Path to capture directory")
    p_rep.add_argument("--rebuild", action="store_true", help="Rebuild capture.duckdb before generating report")
    p_rep.add_argument("--print", dest="print_report", action="store_true", help="Print report.md to stdout")
    p_rep.set_defaults(func=_cmd_report)

    p_sql = sub.add_parser("sql", help="Run a read-only SQL query against capture.duckdb via duckdb.exe")
    p_sql.add_argument("capture_dir", help="Path to capture directory or capture.duckdb file")
    p_sql.add_argument("query", help="SQL query string")
    p_sql.add_argument("--json", action="store_true", help="Emit JSON output")
    p_sql.set_defaults(func=_cmd_sql)

    p_watch = sub.add_parser("watch", help="Run host watch daemon (127.0.0.1:7778) for Shift+F9 zero-Alt-Tab captures")
    p_watch.add_argument("--port", dest="watch_port", type=int, default=DEFAULT_WATCH_PORT, help="Watch listener port (default: 7778)")
    p_watch.add_argument("--duration", type=float, default=15.0, help="Capture duration in seconds (default: 15)")
    p_watch.add_argument("--snapshots", default="shadows,bots", help="Comma-separated snapshot domains (default: shadows,bots)")
    p_watch.add_argument("--no-etw", action="store_true", help="Skip WPR/xperf ETW capture")
    p_watch.add_argument("--no-presentmon", action="store_true", help="Skip PresentMon GPU/Present capture")
    p_watch.add_argument("--no-harvest", action="store_true", help="Skip forensic log harvesting")
    p_watch.set_defaults(func=_cmd_watch)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    client = TelemetryClient(host=DEFAULT_HOST, port=args.port)
    try:
        return int(args.func(args, client))
    except TelemetryClientError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
