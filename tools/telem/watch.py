"""Coordinated capture runner and lightweight 127.0.0.1:7778 watch daemon for Shift+F9 triggers."""

from __future__ import annotations

import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any, Sequence

from . import (
    DEFAULT_CAPTURES_DIR,
    DEFAULT_HOST,
    DEFAULT_PORT,
    DEFAULT_SPT_ROOT,
    DEFAULT_WATCH_PORT,
    WPRP_PATH,
    get_qpc_frequency,
)
from .bundle import build_bundle
from .client import TelemetryClient, TelemetryClientError
from .etw import cancel_wpr, process_etl, start_wpr, stop_wpr
from .harvester import harvest_all
from .presentmon import PresentMonSession, normalize_presentmon_csv
from .report import generate_report


def run_coordinated_capture(
    client: TelemetryClient,
    *,
    duration: float = 15.0,
    tag: str = "capture",
    enable_player_loop: bool = True,
    enable_etw: bool = True,
    enable_presentmon: bool = True,
    enable_harvest: bool = True,
    snapshots: Sequence[str] = (),
    spt_root: Path = DEFAULT_SPT_ROOT,
    wprp_path: Path = WPRP_PATH,
    log: Any = None,
) -> dict[str, Any]:
    """Run a full synchronized capture: in-game ring + WPR + PresentMon + snapshots + JIT + DuckDB + report."""
    emit = log or (lambda msg: print(msg, flush=True))
    warnings: list[str] = []

    qpc_freq = get_qpc_frequency()
    status_data: dict[str, Any] = {}
    try:
        env = client.get_status_envelope()
        status_data = env.get("data") or {}
        if isinstance(env.get("qpc_freq"), int) and env["qpc_freq"] > 0:
            qpc_freq = env["qpc_freq"]
    except TelemetryClientError as exc:
        raise RuntimeError(f"ODT-Telemetry control plane unreachable: {exc}") from exc

    cap = client.capture_start(tag=tag, enable_player_loop=enable_player_loop)
    cap_dir = Path(cap.get("directory") or cap.get("Directory") or "")
    if not str(cap_dir):
        raise RuntimeError(f"capture_start did not return a capture directory: {cap}")
    cap_dir.mkdir(parents=True, exist_ok=True)
    emit(f"[telem] Capture started: {cap.get('id', cap_dir.name)} ({cap_dir})")

    pm_session = PresentMonSession()
    pm_started = False
    if enable_presentmon:
        pm_res = pm_session.start(cap_dir / "presentmon.csv")
        pm_started = bool(pm_res.get("started"))
        if pm_res.get("warning"):
            warnings.append(pm_res["warning"])
            emit(f"[telem] WARN: {pm_res['warning']}")

    wpr_started = False
    if enable_etw:
        wpr_res = start_wpr(wprp_path=wprp_path)
        wpr_started = bool(wpr_res.get("started"))
        if wpr_res.get("warning"):
            warnings.append(wpr_res["warning"])
            emit(f"[telem] WARN: {wpr_res['warning']}")

    # Capture requested domain snapshots inside snapshots/<domain>.json.
    snap_list = [s.strip() for s in snapshots if s and s.strip()]
    if snap_list:
        snaps_dir = cap_dir / "snapshots"
        snaps_dir.mkdir(parents=True, exist_ok=True)
        for dom in snap_list:
            try:
                snap_data = client.get_snapshot(dom)
                (snaps_dir / f"{dom}.json").write_text(json.dumps(snap_data, indent=2), encoding="utf-8")
                emit(f"[telem] Snapshot saved: snapshots/{dom}.json")
            except TelemetryClientError as exc:
                msg = f"Snapshot '{dom}' failed: {exc}"
                warnings.append(msg)
                emit(f"[telem] WARN: {msg}")

    # Wait for requested capture duration cleanly (Ctrl+C stops early without losing data).
    wait_sec = max(0.5, float(duration))
    emit(f"[telem] Recording for {wait_sec:.1f}s...")
    deadline = time.monotonic() + wait_sec
    try:
        while True:
            rem = deadline - time.monotonic()
            if rem <= 0:
                break
            time.sleep(min(0.25, rem))
    except KeyboardInterrupt:
        emit("[telem] Interrupted early; stopping capture cleanly...")

    try:
        stop_info = client.capture_stop()
        emit(f"[telem] Capture stopped ({stop_info.get('frame_count', '?')} frames).")
    except Exception as exc:
        if wpr_started:
            cancel_wpr()
        if pm_started:
            pm_session.stop()
        raise RuntimeError(f"capture_stop failed: {exc}") from exc

    if pm_started:
        pm_stop = pm_session.stop()
        if pm_stop.get("warning"):
            warnings.append(pm_stop["warning"])
            emit(f"[telem] WARN: {pm_stop['warning']}")
        pm_csv = cap_dir / "presentmon.csv"
        if pm_csv.is_file() and pm_csv.stat().st_size > 0:
            norm = normalize_presentmon_csv(pm_csv, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
            emit(f"[telem] PresentMon normalized: {norm.get('rows', 0)} presents")

    etw_info: dict[str, Any] | None = None
    if wpr_started:
        etl_path = cap_dir / "trace.etl"
        wpr_stop = stop_wpr(etl_path)
        if wpr_stop.get("ok"):
            emit(f"[telem] WPR trace saved ({etl_path.name}); running xperf -quiet + live JIT resolve...")
            etw_info = process_etl(
                etl_path,
                cap_dir,
                client=client,
                qpc_freq=qpc_freq,
            )
            jit = etw_info.get("jit") or {}
            emit(
                f"[telem] ETW processed: {etw_info.get('sample_rows', 0)} samples, "
                f"JIT resolved {jit.get('found', 0)}/{jit.get('requested', 0)}"
            )
            for w in etw_info.get("warnings") or []:
                warnings.append(w)
        elif wpr_stop.get("warning"):
            warnings.append(wpr_stop["warning"])
            emit(f"[telem] WARN: {wpr_stop['warning']}")

    if enable_harvest:
        try:
            harvest_all(cap_dir, spt_root=spt_root)
            emit("[telem] Forensic logs/crashes/RaidReview harvested.")
        except Exception as exc:
            msg = f"Harvester warning: {exc}"
            warnings.append(msg)
            emit(f"[telem] WARN: {msg}")

    manifest = build_bundle(
        cap_dir,
        qpc_freq=qpc_freq,
        metadata={
            "tag": tag,
            "status_at_start": status_data,
            "warnings": warnings,
        },
    )
    rep = generate_report(cap_dir, rebuild_bundle=False)
    emit(f"[telem] Report ready: {rep['report_md']}")

    return {
        "capture_dir": str(cap_dir),
        "capture_id": manifest.get("capture_id"),
        "report_md": rep["report_md"],
        "report_json": rep["report_json"],
        "warnings": warnings,
        "manifest": manifest,
    }


def create_watch_server(
    *,
    host: str = DEFAULT_HOST,
    port: int = DEFAULT_WATCH_PORT,
    game_port: int = DEFAULT_PORT,
    duration: float = 15.0,
    snapshots: Sequence[str] = ("shadows", "bots"),
    enable_etw: bool = True,
    enable_presentmon: bool = True,
    enable_harvest: bool = True,
    captures_dir: Path = DEFAULT_CAPTURES_DIR,
    spt_root: Path = DEFAULT_SPT_ROOT,
) -> ThreadingHTTPServer:
    """Create a ThreadingHTTPServer listening on 127.0.0.1:<port> for Shift+F9 POST /trigger."""
    busy_lock = threading.Lock()
    state: dict[str, Any] = {"busy": False, "last_report": None, "last_error": None}
    default_snaps = tuple(s.strip() for s in snapshots if s and s.strip())

    def _run_job(req_payload: dict[str, Any]) -> None:
        try:
            tag = str(req_payload.get("tag") or "hotkey")
            dur = float(req_payload.get("duration") or duration)
            snaps_raw = req_payload.get("snapshots")
            snaps = tuple(snaps_raw) if isinstance(snaps_raw, list) else default_snaps
            client = TelemetryClient(host=DEFAULT_HOST, port=game_port)
            res = run_coordinated_capture(
                client,
                duration=dur,
                tag=tag,
                enable_etw=enable_etw,
                enable_presentmon=enable_presentmon,
                enable_harvest=enable_harvest,
                snapshots=snaps,
                spt_root=spt_root,
            )
            state["last_report"] = res["report_md"]
            state["last_error"] = None
            print(f"[watch] DONE -> {res['report_md']}", flush=True)
        except Exception as exc:
            state["last_error"] = str(exc)
            print(f"[watch] ERROR: {exc}", file=sys.stderr, flush=True)
        finally:
            state["busy"] = False
            busy_lock.release()

    class _WatchHandler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args: Any) -> None:
            return

        def _send_json(self, code: int, obj: dict[str, Any]) -> None:
            raw = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self) -> None:
            if self.path.rstrip("/") in ("", "/health", "/status"):
                self._send_json(
                    200,
                    {
                        "ok": True,
                        "busy": state["busy"],
                        "captures_dir": str(captures_dir),
                        "last_report": state["last_report"],
                        "last_error": state["last_error"],
                    },
                )
            else:
                self._send_json(404, {"ok": False, "error": f"Not found: {self.path}"})

        def do_POST(self) -> None:
            if self.path.rstrip("/") != "/trigger":
                self._send_json(404, {"ok": False, "error": f"Not found: {self.path}"})
                return

            length = int(self.headers.get("Content-Length") or 0)
            body_raw = self.rfile.read(length).decode("utf-8", errors="replace") if length > 0 else ""
            try:
                payload = json.loads(body_raw) if body_raw.strip() else {}
                if not isinstance(payload, dict):
                    payload = {}
            except Exception:
                payload = {}

            if not busy_lock.acquire(blocking=False):
                self._send_json(409, {"ok": False, "error": "Capture already in progress"})
                return

            state["busy"] = True
            print(
                f"[watch] Trigger received (map={payload.get('map', '?')}, tag={payload.get('tag', 'hotkey')})",
                flush=True,
            )
            t = threading.Thread(target=_run_job, args=(payload,), daemon=True)
            t.start()
            self._send_json(202, {"ok": True, "status": "accepted"})

    return ThreadingHTTPServer((host, int(port)), _WatchHandler)


def run_watch_server(**kwargs: Any) -> int:
    """Start watch daemon and block until Ctrl+C."""
    srv = create_watch_server(**kwargs)
    host, port = srv.server_address
    print(
        f"[watch] Listening on http://{host}:{port}/trigger "
        f"(duration={kwargs.get('duration', 15.0)}s, snapshots={kwargs.get('snapshots', ('shadows', 'bots'))})",
        flush=True,
    )
    print("[watch] Press Shift+F9 in EFT to trigger a zero-Alt-Tab deep capture. Ctrl+C to stop.", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n[watch] Shutting down...", flush=True)
    finally:
        srv.server_close()
    return 0
