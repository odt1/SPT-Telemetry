"""Staged 10-minute systems smoke test: Menu UI + Raid Loading + Bots + Endurance + Post-Raid Leaks."""

from __future__ import annotations

import csv
import ctypes
import json
import shutil
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from . import (
    DEFAULT_CAPTURES_DIR,
    DEFAULT_SPT_ROOT,
    get_qpc_frequency,
)
from .bundle import build_bundle
from .client import TelemetryClient, TelemetryClientError
from .etw import cancel_wpr, process_etl, start_wpr, stop_wpr
from .harvester import harvest_all
from .presentmon import PresentMonSession, normalize_presentmon_csv
from .report import _format_dxgi_vram, _summarize_mipstreaming, generate_report
from .watch import (
    check_target_foreground,
    is_headless_status,
    run_coordinated_capture,
    safe_snapshot_path,
    wait_pre_start_delay,
)


def _is_admin() -> bool:
    if sys.platform != "win32":
        return False
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def _wait_for_file(path: Path, timeout_sec: float = 10.0) -> bool:
    deadline = time.monotonic() + timeout_sec
    last_size = -1
    stable = 0
    while time.monotonic() < deadline:
        if path.is_file():
            sz = path.stat().st_size
            if sz > 0 and sz == last_size:
                stable += 1
                if stable >= 2:
                    return True
            else:
                last_size = sz
                stable = 0
        time.sleep(0.15)
    return path.is_file() and path.stat().st_size > 0


def _save_json(path: Path, data: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")


def _safe_snapshot(client: TelemetryClient, domain: str, out_path: Path, *, params: dict[str, Any] | None = None, log: Any = None) -> dict[str, Any] | None:
    emit = log or (lambda m: print(m, flush=True))
    try:
        data = client.get_snapshot(domain, params=params)
        _save_json(out_path, data)
        return data if isinstance(data, dict) else {"value": data}
    except Exception as exc:
        emit(f"[smoke] WARN: snapshot '{domain}' failed: {exc}")
        return None


def _run_ui_capture(client: TelemetryClient, out_path: Path, *, duration_sec: float = 4.0, log: Any = None) -> dict[str, Any] | None:
    emit = log or (lambda m: print(m, flush=True))
    try:
        client.post_action("ui", "capture", {"duration_sec": float(duration_sec)})
        time.sleep(float(duration_sec) + 0.4)
        deadline = time.monotonic() + max(10.0, float(duration_sec) + 10.0)
        snap: dict[str, Any] | None = None
        while True:
            snap = _safe_snapshot(client, "ui", out_path, log=emit)
            if not isinstance(snap, dict) or not snap.get("running"):
                break
            if time.monotonic() >= deadline:
                emit("[smoke] WARN: ui/capture still running after timeout; using latest snapshot.")
                break
            time.sleep(0.35)
        return snap
    except Exception as exc:
        emit(f"[smoke] WARN: ui/capture failed: {exc}")
        return None


def _run_probe(client: TelemetryClient, preset: str, out_path: Path, *, duration_sec: float = 5.0, capture_callers: bool | None = None, log: Any = None) -> dict[str, Any] | None:
    emit = log or (lambda m: print(m, flush=True))
    try:
        client.probe_run(preset, duration_sec=duration_sec, capture_callers=capture_callers)
        deadline = time.monotonic() + max(15.0, duration_sec + 20.0)
        result: dict[str, Any] = {}
        while time.monotonic() < deadline:
            st = client.probe_status()
            if not st.get("running"):
                result = st.get("last_result") or {}
                break
            time.sleep(0.3)
        _save_json(out_path, result)
        top = (result.get("methods") or [])[:3]
        top_s = ", ".join(f"{m.get('label')}={float(m.get('inclusive_ms_per_frame') or 0):.3f}ms/f" for m in top)
        emit(f"[smoke] Probe '{preset}' done ({result.get('frames', 0)}f): {top_s or 'no hits'}")
        return result
    except Exception as exc:
        emit(f"[smoke] WARN: probe '{preset}' failed: {exc}")
        return None


def _run_bench_stage(
    client: TelemetryClient,
    preset: str,
    *,
    enable_etw: bool,
    enable_presentmon: bool,
    snapshots: tuple[str, ...],
    captures_root: Path,
    qpc_freq: int,
    pid: int | None,
    is_headless: bool = False,
    status_at_start: dict[str, Any] | None = None,
    log: Any = None,
) -> dict[str, Any] | None:
    emit = log or (lambda m: print(m, flush=True))
    warnings: list[str] = []
    pm_session = PresentMonSession()
    pm_active = False
    wpr_active = False
    bench_active = False
    staging_dir: Path | None = None
    staged_pm_csv: Path | None = None

    try:
        if enable_presentmon or enable_etw:
            stamp = datetime.now().strftime("%Y%m%d-%H%M%S_%f")
            staging_dir = captures_root / f"_staging_{stamp}"
            staging_dir.mkdir(parents=True, exist_ok=True)
        if enable_presentmon and staging_dir is not None:
            staged_pm_csv = staging_dir / "presentmon.csv"
            pm_res = pm_session.start(staged_pm_csv, pid=pid)
            pm_active = bool(pm_res.get("started"))
            if pm_res.get("warning"):
                warnings.append(pm_res["warning"])
                emit(f"[smoke] WARN: {pm_res['warning']}")
        if enable_etw:
            wpr_res = start_wpr()
            wpr_active = bool(wpr_res.get("started"))
            if wpr_res.get("warning"):
                warnings.append(wpr_res["warning"])
                emit(f"[smoke] WARN: {wpr_res['warning']}")

        start_res = client.bench_run(preset)
        bench_active = True
        raw_dir = str(start_res.get("capture_dir") or "").strip()
        if not raw_dir:
            raise RuntimeError(f"bench_run('{preset}') did not return capture_dir: {start_res}")
        cap_dir = Path(raw_dir).resolve()
        emit(f"[smoke] Bench '{preset}' started ({start_res.get('total_phases', '?')} phases, ~{start_res.get('estimated_sec', '?')}s) -> {cap_dir.name}")
        while True:
            st = client.bench_status()
            if not st.get("running"):
                bench_active = False
                break
            time.sleep(0.5)

        if pm_active:
            pm_session.stop()
            pm_active = False
            if staged_pm_csv and staged_pm_csv.is_file():
                dest_pm = cap_dir / "presentmon.csv"
                shutil.move(str(staged_pm_csv), str(dest_pm))
                if dest_pm.stat().st_size > 0:
                    normalize_presentmon_csv(dest_pm, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
        if isinstance(pm_session.stderr_log_path, Path) and pm_session.stderr_log_path.is_file():
            try:
                shutil.move(str(pm_session.stderr_log_path), str(cap_dir / "presentmon_stderr.log"))
            except OSError as exc:
                warnings.append(f"Could not move presentmon_stderr.log: {exc}")

        etl_ready: Path | None = None
        if wpr_active:
            staged_etl = (staging_dir / "trace.etl") if staging_dir is not None else (cap_dir / "trace.etl")
            wpr_stop = stop_wpr(staged_etl, timeout=180)
            wpr_active = False
            if wpr_stop.get("ok") and staged_etl.is_file():
                dest_etl = cap_dir / "trace.etl"
                if staged_etl != dest_etl:
                    shutil.move(str(staged_etl), str(dest_etl))
                etl_ready = dest_etl
            elif wpr_stop.get("warning"):
                warnings.append(wpr_stop["warning"])

        for dom in snapshots:
            _safe_snapshot(client, dom, safe_snapshot_path(cap_dir / "snapshots", dom), log=emit)

        _wait_for_file(cap_dir / "frames.csv", timeout_sec=10.0)
        phases_path = cap_dir / "phases.json"
        phases_meta = json.loads(phases_path.read_text(encoding="utf-8-sig")) if phases_path.is_file() else None
        if etl_ready is not None:
            emit(f"[smoke] Processing ETW + live JIT for {cap_dir.name}...")
            etw_res = process_etl(etl_ready, cap_dir, client=client, pid=pid, phases=phases_meta, qpc_freq=qpc_freq)
            for w in etw_res.get("warnings") or []:
                warnings.append(w)

        build_bundle(
            cap_dir,
            qpc_freq=qpc_freq,
            metadata={
                "is_headless": is_headless,
                "status_at_start": status_at_start or {},
                "warnings": warnings,
            },
        )
        rep = generate_report(cap_dir, rebuild_bundle=False)
        emit(f"[smoke] Bench report ready: {rep['report_md']}")
        return {"capture_dir": str(cap_dir), "report_md": rep["report_md"], "data": rep["data"]}
    except Exception as exc:
        emit(f"[smoke] WARN: bench '{preset}' failed: {exc}")
        return None
    finally:
        if bench_active:
            try:
                client.bench_abort("smoke_cleanup")
            except Exception:
                pass
        if wpr_active:
            cancel_wpr()
        if pm_active or getattr(pm_session, "proc", None) is not None:
            try:
                pm_session.stop()
            except Exception:
                pass
        if staging_dir is not None and staging_dir.exists():
            shutil.rmtree(staging_dir, ignore_errors=True)


def _run_transition_capture(
    client: TelemetryClient,
    *,
    tag: str,
    trigger_fn: Any,
    done_predicate: Any,
    max_sec: float,
    post_done_sec: float,
    enable_etw: bool,
    enable_presentmon: bool,
    captures_root: Path,
    qpc_freq: int,
    pid: int | None,
    is_headless: bool = False,
    status_at_start: dict[str, Any] | None = None,
    timeline_out: Path | None = None,
    log: Any = None,
) -> dict[str, Any]:
    """Capture an arbitrary screen/scene transition (raid load or raid unload) with WPR + PresentMon + stall log."""
    emit = log or (lambda m: print(m, flush=True))
    warnings: list[str] = []
    events: list[dict[str, Any]] = []
    pm_session = PresentMonSession()
    pm_active = False
    wpr_active = False
    cap_active = False
    staging_dir: Path | None = None
    staged_pm_csv: Path | None = None

    t0 = time.monotonic()
    try:
        if enable_presentmon or enable_etw:
            stamp = datetime.now().strftime("%Y%m%d-%H%M%S_%f")
            staging_dir = captures_root / f"_staging_{stamp}"
            staging_dir.mkdir(parents=True, exist_ok=True)
        if enable_presentmon and staging_dir is not None:
            staged_pm_csv = staging_dir / "presentmon.csv"
            pm_res = pm_session.start(staged_pm_csv, pid=pid)
            pm_active = bool(pm_res.get("started"))
            if pm_res.get("warning"):
                warnings.append(pm_res["warning"])
                emit(f"[smoke] WARN: {pm_res['warning']}")
        if enable_etw:
            wpr_res = start_wpr()
            wpr_active = bool(wpr_res.get("started"))
            if wpr_res.get("warning"):
                warnings.append(wpr_res["warning"])
                emit(f"[smoke] WARN: {wpr_res['warning']}")

        cap = client.capture_start(tag=tag, enable_player_loop=True)
        cap_active = True
        raw_dir = str(cap.get("directory") or cap.get("Directory") or "").strip()
        if not raw_dir:
            raise RuntimeError(f"capture_start('{tag}') did not return capture directory: {cap}")
        cap_dir = Path(raw_dir).resolve()
        cap_dir.mkdir(parents=True, exist_ok=True)
        emit(f"[smoke] Transition capture started: {cap_dir.name}")

        t_trigger = time.monotonic()
        trigger_res = trigger_fn()
        events.append({"t_s": round(t_trigger - t0, 2), "event": "trigger", "result": trigger_res})

        done_at: float | None = None
        last_screen = None
        last_map = None
        last_in_raid = None
        deadline = time.monotonic() + float(max_sec)

        while time.monotonic() < deadline:
            poll_start = time.monotonic()
            try:
                st = client.get_status()
                rtt = time.monotonic() - poll_start
                screen = st.get("screen")
                map_id = st.get("map")
                in_raid = bool(st.get("in_raid"))
                gc_info = st.get("gc") or {}
                sys_mem = (st.get("system") or {}).get("memory") if isinstance(st.get("system"), dict) else {}
                mono_val = (sys_mem or {}).get("mono_used_mb")
                if mono_val is None:
                    mono_val = gc_info.get("mono_heap_mb")
                bots_info = st.get("bots") or {}
                changed = (screen != last_screen) or (map_id != last_map) or (in_raid != last_in_raid) or (rtt >= 1.5)
                if changed:
                    ev = {
                        "t_s": round(time.monotonic() - t_trigger, 2),
                        "rtt_s": round(rtt, 2),
                        "screen": screen,
                        "map": map_id,
                        "in_raid": in_raid,
                        "frame": st.get("frame"),
                        "mono_heap_mb": mono_val,
                        "gen0_count": gc_info.get("gen0_count"),
                        "bots_alive": bots_info.get("alive"),
                        "bots_loading": bots_info.get("loading"),
                    }
                    events.append(ev)
                    stall_note = f" [STALL {rtt:.1f}s]" if rtt >= 1.5 else ""
                    emit(
                        f"[smoke] +{ev['t_s']:.1f}s screen={screen} map={map_id} in_raid={in_raid} "
                        f"heap={mono_val}MB bots={bots_info.get('alive')}/{bots_info.get('loading')}{stall_note}"
                    )
                    last_screen, last_map, last_in_raid = screen, map_id, in_raid

                if done_at is None and done_predicate(st):
                    done_at = time.monotonic()
                    emit(f"[smoke] Transition target reached at +{done_at - t_trigger:.1f}s; capturing {post_done_sec:.1f}s settle...")
                if done_at is not None and (time.monotonic() - done_at) >= post_done_sec:
                    break
            except TelemetryClientError as exc:
                rtt = time.monotonic() - poll_start
                events.append({"t_s": round(time.monotonic() - t_trigger, 2), "rtt_s": round(rtt, 2), "event": "poll_stall", "error": str(exc)})
                emit(f"[smoke] +{time.monotonic() - t_trigger:.1f}s main-thread stall/timeout ({rtt:.1f}s): {exc}")
            time.sleep(0.5)

        if done_at is None:
            warnings.append(f"Transition '{tag}' hit max_sec={max_sec}s before predicate completed.")

        stop_info = client.capture_stop()
        cap_active = False
        emit(f"[smoke] Transition capture stopped ({stop_info.get('frame_count', '?')} frames).")

        if pm_active:
            pm_session.stop()
            pm_active = False
            if staged_pm_csv and staged_pm_csv.is_file():
                dest_pm = cap_dir / "presentmon.csv"
                shutil.move(str(staged_pm_csv), str(dest_pm))
                if dest_pm.stat().st_size > 0:
                    normalize_presentmon_csv(dest_pm, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
        if isinstance(pm_session.stderr_log_path, Path) and pm_session.stderr_log_path.is_file():
            try:
                shutil.move(str(pm_session.stderr_log_path), str(cap_dir / "presentmon_stderr.log"))
            except OSError as exc:
                warnings.append(f"Could not move presentmon_stderr.log: {exc}")

        etl_ready: Path | None = None
        if wpr_active:
            staged_etl = (staging_dir / "trace.etl") if staging_dir is not None else (cap_dir / "trace.etl")
            wpr_stop = stop_wpr(staged_etl, timeout=180)
            wpr_active = False
            if wpr_stop.get("ok") and staged_etl.is_file():
                dest_etl = cap_dir / "trace.etl"
                if staged_etl != dest_etl:
                    shutil.move(str(staged_etl), str(dest_etl))
                etl_ready = dest_etl
            elif wpr_stop.get("warning"):
                warnings.append(wpr_stop["warning"])

        _wait_for_file(cap_dir / "frames.csv", timeout_sec=10.0)
        if etl_ready is not None:
            emit(f"[smoke] Processing ETW + live JIT for {cap_dir.name} (this may take 30-90s for raid load)...")
            etw_res = process_etl(etl_ready, cap_dir, client=client, pid=pid, qpc_freq=qpc_freq)
            for w in etw_res.get("warnings") or []:
                warnings.append(w)

        build_bundle(
            cap_dir,
            qpc_freq=qpc_freq,
            metadata={
                "tag": tag,
                "is_headless": is_headless,
                "status_at_start": status_at_start or {},
                "warnings": warnings,
                "transition_events": events,
            },
        )
        rep = generate_report(cap_dir, rebuild_bundle=False)
        elapsed_sec = round((done_at - t_trigger) if done_at is not None else (time.monotonic() - t_trigger), 2)
        summary = {
            "capture_dir": str(cap_dir),
            "report_md": rep["report_md"],
            "completed": done_at is not None,
            "transition_sec": elapsed_sec,
            "stalls": [e for e in events if float(e.get("rtt_s") or 0) >= 1.5],
            "events": events,
            "warnings": warnings,
            "data": rep["data"],
        }
        if timeline_out is not None:
            _save_json(timeline_out, {k: v for k, v in summary.items() if k != "data"})
        emit(f"[smoke] Transition report ready ({elapsed_sec:.1f}s): {rep['report_md']}")
        return summary
    finally:
        if cap_active:
            try:
                client.capture_stop()
            except Exception:
                pass
        if wpr_active:
            cancel_wpr()
        if pm_active or getattr(pm_session, "proc", None) is not None:
            try:
                pm_session.stop()
            except Exception:
                pass
        if staging_dir is not None and staging_dir.exists():
            shutil.rmtree(staging_dir, ignore_errors=True)


def compute_heap_slope_mb_per_sec(timeline: list[dict[str, Any]]) -> dict[str, Any] | None:
    """Ordinary least-squares Mono heap growth slope (MB/sec) across in-raid timeline samples."""
    pts = [
        (float(r["elapsed_s"]), float(r["mono_heap_mb"]))
        for r in timeline
        if r.get("in_raid") and r.get("elapsed_s") is not None and r.get("mono_heap_mb") is not None
    ]
    if len(pts) < 2:
        return None
    n = len(pts)
    t_mean = sum(t for t, _ in pts) / n
    h_mean = sum(h for _, h in pts) / n
    var_t = sum((t - t_mean) ** 2 for t, _ in pts)
    if var_t < 1e-6:
        return None
    cov = sum((t - t_mean) * (h - h_mean) for t, h in pts)
    slope = cov / var_t
    return {
        "samples": n,
        "duration_s": round(pts[-1][0] - pts[0][0], 1),
        "start_mb": round(pts[0][1], 1),
        "end_mb": round(pts[-1][1], 1),
        "delta_mb": round(pts[-1][1] - pts[0][1], 1),
        "slope_mb_per_sec": round(slope, 3),
        "slope_mb_per_min": round(slope * 60.0, 1),
    }


def _record_timeline_point(
    client: TelemetryClient,
    raid_start_mono: float,
    timeline: list[dict[str, Any]],
    timeline_path: Path,
    *,
    log: Any = None,
) -> dict[str, Any] | None:
    emit = log or (lambda m: print(m, flush=True))
    try:
        st = client.get_status()
        perf = st.get("perf") or {}
        gc_i = st.get("gc") or {}
        sys_mem = (st.get("system") or {}).get("memory") if isinstance(st.get("system"), dict) else {}
        mono_val = (sys_mem or {}).get("mono_used_mb")
        if mono_val is None:
            mono_val = gc_i.get("mono_heap_mb")
        bots = st.get("bots") or {}
        env = st.get("environment") or {}
        row = {
            "ts_utc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
            "elapsed_s": round(time.monotonic() - raid_start_mono, 1),
            "in_raid": bool(st.get("in_raid")),
            "screen": st.get("screen"),
            "fps": perf.get("fps"),
            "p50_ms": perf.get("p50_ms"),
            "p95_ms": perf.get("p95_ms"),
            "mono_heap_mb": mono_val,
            "gen0_count": gc_i.get("gen0_count"),
            "gc_mode": gc_i.get("mode"),
            "bots_alive": bots.get("alive"),
            "bots_active": bots.get("active"),
            "bots_combat": bots.get("combat"),
            "bots_visible": bots.get("visible"),
            "bots_loading": bots.get("loading"),
            "ragdolls": bots.get("ragdolls"),
            "animators": bots.get("animators"),
            "clouds": env.get("clouds"),
            "sun_shadows_mode": env.get("sun_shadows_mode"),
        }
        timeline.append(row)
        with timeline_path.open("a", encoding="utf-8") as fh:
            fh.write(json.dumps(row) + "\n")
        emit(
            f"[smoke] T+{row['elapsed_s']:5.1f}s | in_raid={row['in_raid']} | "
            f"{row['fps']} FPS (p50={row['p50_ms']}ms) | bots={row['bots_alive']} "
            f"(act={row['bots_active']}, cbt={row['bots_combat']}, vis={row['bots_visible']}, rag={row['ragdolls']}) | "
            f"heap={row['mono_heap_mb']}MB gen0={row['gen0_count']}"
        )
        return row
    except Exception as exc:
        emit(f"[smoke] WARN: timeline poll failed: {exc}")
        return None


def run_smoke_suite(
    client: TelemetryClient,
    *,
    location: str = "tarkovstreets",
    duration_sec: float = 600.0,
    bot_amount: str = "AsOnline",
    difficulty: str = "AsOnline",
    menu_ui_sec: float = 12.0,
    etw_window_sec: float = 30.0,
    raid_load_max_sec: float = 210.0,
    pre_start_delay: float = 3.0,
    enable_etw: bool = True,
    enable_presentmon: bool = True,
    skip_menu_ui: bool = False,
    skip_leave: bool = False,
    tag: str = "smoke10m",
    captures_dir: Path = DEFAULT_CAPTURES_DIR,
    spt_root: Path = DEFAULT_SPT_ROOT,
    log: Any = None,
) -> dict[str, Any]:
    """Execute staged UI + Raid Loading + Bots + 10-minute Endurance + Post-Raid Leak smoke test."""
    emit = log or (lambda m: print(m, flush=True))

    env = client.get_status_envelope()
    status0 = env.get("data") or {}
    cp = status0.get("control_plane") if isinstance(status0, dict) else None
    if isinstance(cp, dict) and cp.get("remote_control_enabled") is False:
        raise TelemetryClientError(
            "Remote control is disabled on the game client. Enable 'Control Plane -> Enable Remote Control' "
            "in BepInEx F12 config (or com.odt.telemetry.cfg) before running `telem smoke`.",
            status_code=403,
        )
    qpc_freq = int(env.get("qpc_freq") or get_qpc_frequency())
    pid = status0.get("pid") if isinstance(status0.get("pid"), int) else None
    headless = is_headless_status(status0)
    raw_caps = str(status0.get("captures_dir") or "").strip()
    captures_root = Path(raw_caps) if raw_caps else Path(captures_dir)

    if headless:
        emit("[smoke] Headless client detected: skipping PresentMon and foreground-window check")
        enable_presentmon = False

    if (enable_etw or enable_presentmon) and not _is_admin():
        emit("[smoke] WARN: Terminal is NOT elevated (Administrator) - WPR ETW and PresentMon will degrade/skip!")

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    smoke_dir = captures_root / f"{stamp}_{location}_{tag}"
    smoke_dir.mkdir(parents=True, exist_ok=True)
    snaps_dir = smoke_dir / "snapshots"
    probes_dir = smoke_dir / "probes"
    timeline_path = smoke_dir / "timeline.jsonl"
    snaps_dir.mkdir(parents=True, exist_ok=True)
    probes_dir.mkdir(parents=True, exist_ok=True)

    emit(f"[smoke] Master directory: {smoke_dir}")
    emit(f"[smoke] Target: location={location}, bots={bot_amount}/{difficulty}, raid_budget={duration_sec:.0f}s, ETW={enable_etw}, PresentMon={enable_presentmon}")

    if pre_start_delay > 0:
        wait_pre_start_delay(pre_start_delay, label="smoke", log=emit)
        if not headless:
            check_target_foreground(pid, label="smoke", log=emit)

    summary: dict[str, Any] = {
        "smoke_dir": str(smoke_dir),
        "location": location,
        "bot_amount": bot_amount,
        "difficulty": difficulty,
        "duration_budget_sec": duration_sec,
        "is_admin": _is_admin(),
        "is_headless": headless,
        "stages": {},
        "probes": {},
        "ui_captures": {},
        "mipstreaming": {},
    }

    already_in_raid = bool(status0.get("in_raid"))

    # --- Stage 1: Main Menu UI & Startup Baseline ---
    if not already_in_raid and not skip_menu_ui:
        emit("\n=== STAGE 1: Main Menu UI & Startup Audit ===")
        _safe_snapshot(client, "harmony", snaps_dir / "menu_harmony.json", log=emit)
        _safe_snapshot(client, "errors", snaps_dir / "menu_errors.json", log=emit)
        _safe_snapshot(client, "ui", snaps_dir / "menu_ui_before.json", log=emit)
        # Keep WPR ETW clean (no UiDiag Harmony/StackTrace hooks during ETW capture).
        try:
            menu_res = run_coordinated_capture(
                client,
                duration=menu_ui_sec,
                tag=f"{tag}_01_menu_ui",
                pre_start_delay=0.0,
                enable_etw=enable_etw,
                enable_presentmon=enable_presentmon,
                enable_harvest=False,
                snapshots=("ui", "errors"),
                captures_dir=captures_root,
                spt_root=spt_root,
                log=emit,
            )
            summary["stages"]["menu_ui"] = {"capture_dir": menu_res["capture_dir"], "report_md": menu_res["report_md"]}
        except Exception as exc:
            emit(f"[smoke] WARN: Stage 1 menu_ui capture failed: {exc}")
            summary["stages"]["menu_ui"] = {"error": str(exc)}
        # Run time-boxed UI RectTransform/rebuild diagnostics AFTER ETW completes.
        menu_ui_snap = _run_ui_capture(client, snaps_dir / "menu_ui_diag.json", duration_sec=4.0, log=emit)
        if isinstance(menu_ui_snap, dict) and isinstance(menu_ui_snap.get("last_capture"), dict):
            summary["ui_captures"]["menu"] = menu_ui_snap["last_capture"]

    # --- Stage 2: Raid Loading Profile (MainMenu -> Spawn) ---
    if not already_in_raid:
        # Ensure we are on MainMenu before invoking menu/start_raid (give user up to 15s if peeking at Inventory/Settings).
        menu_deadline = time.monotonic() + 15.0
        warned_screen = False
        while time.monotonic() < menu_deadline:
            try:
                cur_screen = client.get_status().get("screen")
                if cur_screen == "MainMenu":
                    break
                if not warned_screen:
                    emit(f"[smoke] Waiting up to 15s for MainMenu before launching raid (currently '{cur_screen}')...")
                    warned_screen = True
            except Exception:
                break
            time.sleep(0.5)

        emit(f"\n=== STAGE 2: Raid Loading Profile ({location}, bots={bot_amount}) ===")
        bosses = bot_amount.strip().lower() not in ("nobots", "none", "off")
        load_res: dict[str, Any] | None = None
        try:
            load_res = _run_transition_capture(
                client,
                tag=f"{tag}_02_raid_load",
                trigger_fn=lambda: client.post_action(
                    "menu",
                    "start_raid",
                    {
                        "location": location,
                        "bot_amount": bot_amount,
                        "difficulty": difficulty,
                        "bosses": bosses,
                    },
                ),
                done_predicate=lambda st: bool(st.get("in_raid")),
                max_sec=raid_load_max_sec,
                post_done_sec=5.0,
                enable_etw=enable_etw,
                enable_presentmon=enable_presentmon,
                captures_root=captures_root,
                qpc_freq=qpc_freq,
                pid=pid,
                is_headless=headless,
                status_at_start=status0,
                timeline_out=smoke_dir / "raid_load_timeline.json",
                log=emit,
            )
            summary["stages"]["raid_load"] = {
                "capture_dir": load_res["capture_dir"],
                "report_md": load_res["report_md"],
                "completed": load_res["completed"],
                "transition_sec": load_res["transition_sec"],
                "stall_count": len(load_res["stalls"]),
                "max_stall_s": max((float(s.get("rtt_s") or 0) for s in load_res["stalls"]), default=0.0),
            }
        except Exception as exc:
            emit(f"[smoke] WARN: Stage 2 raid_load capture failed: {exc}")
            summary["stages"]["raid_load"] = {"completed": False, "error": str(exc)}
        if not load_res or not load_res.get("completed"):
            emit("[smoke] WARN: Raid did not finish loading within timeout; proceeding to harvest & summary.")
            try:
                summary["harvest"] = harvest_all(smoke_dir, spt_root=spt_root)
            except Exception as exc:
                emit(f"[smoke] WARN: harvest failed: {exc}")
            _write_master_report(smoke_dir, summary, [])
            return summary

    # --- Stage 3: Post-Spawn Warmup, Early Raid UI, Bots A/B & Probes ---
    raid_start_mono = time.monotonic()
    timeline: list[dict[str, Any]] = []
    emit("\n=== STAGE 3: Post-Spawn Warmup, In-Raid UI, Bots PauseAI A/B & Probes ===")

    # Let ShadowCasterCulling + initial bot waves settle (~25 s while recording timeline)
    warmup_end = raid_start_mono + min(25.0, max(5.0, duration_sec * 0.08))
    while time.monotonic() < warmup_end:
        row = _record_timeline_point(client, raid_start_mono, timeline, timeline_path, log=emit)
        if row and not row["in_raid"]:
            break
        time.sleep(min(8.0, max(0.5, warmup_end - time.monotonic())))

    try:
        st_now = client.get_status()
    except Exception as exc:
        emit(f"[smoke] WARN: Stage 3 status check failed: {exc}")
        st_now = {}
    if bool(st_now.get("in_raid")):
        _safe_snapshot(client, "shadows", snaps_dir / "raid_early_shadows.json", log=emit)
        _safe_snapshot(client, "scene", snaps_dir / "raid_early_scene.json", log=emit)
        _safe_snapshot(client, "bots", snaps_dir / "raid_early_bots.json", log=emit)
        mip_early = _safe_snapshot(client, "mipstreaming", snaps_dir / "raid_early_mipstreaming.json", log=emit)
        if isinstance(mip_early, dict) and mip_early:
            summary["mipstreaming"]["raid_early"] = _summarize_mipstreaming(mip_early)
        # Seed LeakWatchdogDomain._raidStartResources so post-raid leak scan reports exact Unity resource deltas.
        _safe_snapshot(client, "leaks", snaps_dir / "raid_early_resources.json", params={"resources": "true"}, log=emit)

        ui_early = _run_ui_capture(client, snaps_dir / "raid_early_ui.json", duration_sec=4.0, log=emit)
        if isinstance(ui_early, dict) and isinstance(ui_early.get("last_capture"), dict):
            summary["ui_captures"]["raid_early"] = ui_early["last_capture"]

        # Bots PauseAI A/B sweep with ETW + PresentMon
        bench_res = _run_bench_stage(
            client,
            "bots_pause_ab.json",
            enable_etw=enable_etw,
            enable_presentmon=enable_presentmon,
            snapshots=("bots",),
            captures_root=captures_root,
            qpc_freq=qpc_freq,
            pid=pid,
            is_headless=headless,
            status_at_start=status0,
            log=emit,
        )
        if bench_res:
            summary["stages"]["bots_pause_ab"] = {
                "capture_dir": bench_res["capture_dir"],
                "report_md": bench_res["report_md"],
                "ab_diffs": bench_res["data"].get("ab_diffs"),
            }

        summary["probes"]["early_bot_update"] = _run_probe(client, "bot_update", probes_dir / "early_bot_update.json", duration_sec=5.0, log=emit)
        summary["probes"]["early_physics_casts"] = _run_probe(client, "physics_casts", probes_dir / "early_physics_casts.json", duration_sec=5.0, capture_callers=True, log=emit)
        summary["probes"]["early_shadow_hooks"] = _run_probe(client, "shadow_hooks", probes_dir / "early_shadow_hooks.json", duration_sec=5.0, log=emit)

    # --- Stage 4: 10-Minute Endurance Timeline + Mid-Raid & Late-Raid ETW Windows ---
    emit("\n=== STAGE 4: Endurance Timeline + Mid-Raid & Late-Raid ETW/Bot Windows ===")
    mid_target = duration_sec * 0.48
    late_target = duration_sec * 0.82
    mid_done = False
    late_done = False
    last_deep_snap = time.monotonic()

    try:
        while True:
            elapsed = time.monotonic() - raid_start_mono
            if elapsed >= duration_sec:
                break

            row = _record_timeline_point(client, raid_start_mono, timeline, timeline_path, log=emit)
            if row and not row["in_raid"]:
                emit("[smoke] Raid ended early (player extracted or died); moving to Stage 5.")
                break

            if (time.monotonic() - last_deep_snap) >= 120.0:
                last_deep_snap = time.monotonic()
                snap_tag = f"t{int(elapsed):03d}s"
                _safe_snapshot(client, "bots", snaps_dir / f"raid_{snap_tag}_bots.json", log=emit)
                _safe_snapshot(client, "errors", snaps_dir / f"raid_{snap_tag}_errors.json", log=emit)

            if not mid_done and elapsed >= mid_target and duration_sec >= 90.0:
                mid_done = True
                emit(f"\n--- Mid-Raid ETW+PresentMon Window (T+{elapsed:.0f}s, {etw_window_sec:.0f}s) ---")
                try:
                    mid_res = run_coordinated_capture(
                        client,
                        duration=etw_window_sec,
                        tag=f"{tag}_04_midraid_bots",
                        pre_start_delay=0.0,
                        enable_etw=enable_etw,
                        enable_presentmon=enable_presentmon,
                        enable_harvest=False,
                        snapshots=("bots", "errors", "ui"),
                        captures_dir=captures_root,
                        spt_root=spt_root,
                        log=emit,
                    )
                    summary["stages"]["midraid_bots"] = {"capture_dir": mid_res["capture_dir"], "report_md": mid_res["report_md"]}
                except Exception as exc:
                    emit(f"[smoke] WARN: Mid-raid capture failed: {exc}")
                    summary["stages"]["midraid_bots"] = {"error": str(exc)}
                # Run UI rebuild diagnostics AFTER ETW window finishes so hooks stay out of the ETW trace.
                ui_mid = _run_ui_capture(client, snaps_dir / "raid_mid_ui.json", duration_sec=4.0, log=emit)
                if isinstance(ui_mid, dict) and isinstance(ui_mid.get("last_capture"), dict):
                    summary["ui_captures"]["raid_mid"] = ui_mid["last_capture"]
                continue

            if not late_done and elapsed >= late_target and duration_sec >= 150.0:
                late_done = True
                emit(f"\n--- Late-Raid ETW+PresentMon Window (T+{elapsed:.0f}s, {etw_window_sec:.0f}s) ---")
                try:
                    late_res = run_coordinated_capture(
                        client,
                        duration=etw_window_sec,
                        tag=f"{tag}_05_lateraid_bots",
                        pre_start_delay=0.0,
                        enable_etw=enable_etw,
                        enable_presentmon=enable_presentmon,
                        enable_harvest=False,
                        snapshots=("bots", "shadows", "errors"),
                        captures_dir=captures_root,
                        spt_root=spt_root,
                        log=emit,
                    )
                    summary["stages"]["lateraid_bots"] = {"capture_dir": late_res["capture_dir"], "report_md": late_res["report_md"]}
                except Exception as exc:
                    emit(f"[smoke] WARN: Late-raid capture failed: {exc}")
                    summary["stages"]["lateraid_bots"] = {"error": str(exc)}
                summary["probes"]["late_bot_update"] = _run_probe(client, "bot_update", probes_dir / "late_bot_update.json", duration_sec=5.0, log=emit)
                summary["probes"]["late_physics_casts"] = _run_probe(client, "physics_casts", probes_dir / "late_physics_casts.json", duration_sec=5.0, capture_callers=True, log=emit)
                continue

            sleep_s = min(20.0, max(1.0, duration_sec - (time.monotonic() - raid_start_mono)))
            time.sleep(sleep_s)
    except KeyboardInterrupt:
        emit("\n[smoke] Interrupted during endurance loop; proceeding to post-raid summary & harvest...")

    # --- Stage 5: Raid Unload Profile & Post-Raid 150-Mod Leak Audit ---
    emit("\n=== STAGE 5: Raid Unload & Post-Raid Leak / Error Audit ===")
    try:
        st_end = client.get_status()
        still_in_raid = bool(st_end.get("in_raid"))
    except Exception:
        still_in_raid = False

    if still_in_raid and not skip_leave:
        try:
            unload_res = _run_transition_capture(
                client,
                tag=f"{tag}_06_raid_unload",
                trigger_fn=lambda: client.post_action("menu", "leave_raid", {"exit_status": "Survived"}),
                done_predicate=lambda st: not bool(st.get("in_raid")),
                max_sec=90.0,
                post_done_sec=5.0,
                enable_etw=enable_etw,
                enable_presentmon=enable_presentmon,
                captures_root=captures_root,
                qpc_freq=qpc_freq,
                pid=pid,
                is_headless=headless,
                status_at_start=status0,
                timeline_out=smoke_dir / "raid_unload_timeline.json",
                log=emit,
            )
            summary["stages"]["raid_unload"] = {
                "capture_dir": unload_res["capture_dir"],
                "report_md": unload_res["report_md"],
                "completed": unload_res["completed"],
                "transition_sec": unload_res["transition_sec"],
                "stall_count": len(unload_res["stalls"]),
                "max_stall_s": max((float(s.get("rtt_s") or 0) for s in unload_res["stalls"]), default=0.0),
            }
        except Exception as exc:
            emit(f"[smoke] WARN: Stage 5 raid_unload capture failed: {exc}")
            summary["stages"]["raid_unload"] = {"completed": False, "error": str(exc)}
            try:
                if bool(client.get_status().get("in_raid")):
                    client.post_action("menu", "leave_raid", {"exit_status": "Survived"})
            except Exception:
                pass

    # Collect post-raid 150-mod static leak scan without clobbering an already-completed post_raid_auto scan!
    # LeakWatchdogDomain runs post_raid_auto automatically ~10-25s after !in_raid and clears _trackedTargets;
    # calling ?now=true after that would overwrite last_scan with a 0/0 empty scan.
    leaks_snap = _safe_snapshot(client, "leaks", snaps_dir / "post_raid_leaks.json", params={"resources": "true"}, log=emit)
    if not skip_leave and isinstance(leaks_snap, dict) and leaks_snap.get("pending_post_raid_scan"):
        emit("[smoke] Waiting up to 26s for automatic post-raid GC + 150-mod static leak scan...")
        wait_deadline = time.monotonic() + 26.0
        while time.monotonic() < wait_deadline:
            time.sleep(2.0)
            leaks_snap = _safe_snapshot(client, "leaks", snaps_dir / "post_raid_leaks.json", params={"resources": "true"}, log=emit)
            if not isinstance(leaks_snap, dict) or not leaks_snap.get("pending_post_raid_scan"):
                break
    elif (
        not skip_leave
        and isinstance(leaks_snap, dict)
        and leaks_snap.get("last_scan") is None
        and int(leaks_snap.get("tracked_count") or 0) > 0
    ):
        emit("[smoke] Post-raid auto leak scan is disabled; waiting 10s for scene-unload GC before on-demand leak scan...")
        time.sleep(10.0)
    if isinstance(leaks_snap, dict) and (leaks_snap.get("last_scan") is None or leaks_snap.get("pending_post_raid_scan")):
        leaks_snap = _safe_snapshot(client, "leaks", snaps_dir / "post_raid_leaks.json", params={"now": "true"}, log=emit)

    errors_snap = _safe_snapshot(client, "errors", snaps_dir / "post_raid_errors.json", log=emit)
    harmony_snap = _safe_snapshot(client, "harmony", snaps_dir / "post_raid_harmony.json", log=emit)
    mip_post = _safe_snapshot(client, "mipstreaming", snaps_dir / "post_raid_mipstreaming.json", log=emit)
    if isinstance(mip_post, dict) and mip_post:
        summary["mipstreaming"]["post_raid"] = _summarize_mipstreaming(mip_post)
    summary["post_raid"] = {
        "leaks": (leaks_snap or {}).get("last_scan") if isinstance(leaks_snap, dict) else None,
        "resource_deltas": (leaks_snap or {}).get("resource_deltas") if isinstance(leaks_snap, dict) else None,
        "errors_unique": (errors_snap or {}).get("distinct_error_keys") if isinstance(errors_snap, dict) else None,
        "errors_total": (errors_snap or {}).get("total_errors") if isinstance(errors_snap, dict) else None,
        "gc_mode_flips": (errors_snap or {}).get("gc_mode_flip_count") if isinstance(errors_snap, dict) else None,
        "harmony_collisions": len((harmony_snap or {}).get("collisions") or []) if isinstance(harmony_snap, dict) else None,
        "harmony_gshared": len((harmony_snap or {}).get("gshared_hazards") or []) if isinstance(harmony_snap, dict) else None,
        "mipstreaming": summary["mipstreaming"].get("post_raid"),
    }

    try:
        summary["harvest"] = harvest_all(smoke_dir, spt_root=spt_root)
    except Exception as exc:
        emit(f"[smoke] WARN: harvest failed: {exc}")

    summary["heap_slope"] = compute_heap_slope_mb_per_sec(timeline)
    summary["timeline_samples"] = len(timeline)
    _write_master_report(smoke_dir, summary, timeline)
    emit(f"\n[smoke] COMPLETE -> {smoke_dir / 'smoke_summary.md'}")
    return summary


_GC_MODE_LABELS = {
    "0": "Disabled",
    "1": "Enabled",
    "2": "Manual",
    "disabled": "Disabled",
    "enabled": "Enabled",
    "manual": "Manual",
}


def _normalize_gc_mode(raw: Any) -> str | None:
    if raw is None:
        return None
    s = str(raw).strip()
    if not s:
        return None
    return _GC_MODE_LABELS.get(s.lower(), s)


def _scan_stage_frames_heap_and_gc(cap_dir: Path | None) -> tuple[float | None, list[str]]:
    """Read peak mono_heap_mb and ordered gc_mode transitions from a stage's frames.csv / status.json."""
    if cap_dir is None or not cap_dir.is_dir():
        return (None, [])
    peak_heap: float | None = None
    gc_seq: list[str] = []

    frames_csv = cap_dir / "frames.csv"
    if frames_csv.is_file():
        try:
            with frames_csv.open("r", encoding="utf-8-sig", errors="replace", newline="") as fh:
                reader = csv.DictReader(fh)
                for row in reader:
                    raw_h = (row.get("mono_heap_mb") or "").strip()
                    if raw_h:
                        try:
                            hv = float(raw_h)
                            if hv > 0 and (peak_heap is None or hv > peak_heap):
                                peak_heap = hv
                        except ValueError:
                            pass
                    gm = _normalize_gc_mode(row.get("gc_mode"))
                    if gm and (not gc_seq or gc_seq[-1] != gm):
                        gc_seq.append(gm)
        except OSError:
            pass

    status_json = cap_dir / "status.json"
    if status_json.is_file():
        try:
            st = json.loads(status_json.read_text(encoding="utf-8-sig"))
            st_inner = st.get("status") if isinstance(st.get("status"), dict) else st
            gc_info = st_inner.get("gc") if isinstance(st_inner.get("gc"), dict) else {}
            mem_info = (st.get("system") or {}).get("memory") if isinstance(st.get("system"), dict) else {}
            used_cands = ((mem_info or {}).get("mono_used_mb"), gc_info.get("mono_heap_mb"))
            found_used = False
            for cand in used_cands:
                if isinstance(cand, (int, float)) and not isinstance(cand, bool) and cand > 0:
                    found_used = True
                    if peak_heap is None or float(cand) > peak_heap:
                        peak_heap = float(cand)
            if not found_used and peak_heap is None:
                res_cand = (mem_info or {}).get("mono_heap_mb")
                if isinstance(res_cand, (int, float)) and not isinstance(res_cand, bool) and res_cand > 0:
                    peak_heap = float(res_cand)
            gm = _normalize_gc_mode(gc_info.get("mode") or (mem_info or {}).get("gc_mode"))
            if gm and (not gc_seq or gc_seq[-1] != gm):
                gc_seq.append(gm)
        except Exception:
            pass

    return (round(peak_heap, 1) if peak_heap is not None else None, gc_seq)


def _extract_stage_digest(cap_dir: Path | None) -> dict[str, Any]:
    """Load concise per-stage FPS, CPU/GPU or PostLateWait, top 3 ETW hotspots, and confound warnings."""
    digest: dict[str, Any] = {}
    if cap_dir is None or not cap_dir.is_dir():
        return digest

    rep_path = cap_dir / "report.json"
    if not rep_path.is_file():
        return digest
    try:
        rep = json.loads(rep_path.read_text(encoding="utf-8-sig"))
    except Exception:
        return digest
    if not isinstance(rep, dict):
        return digest

    ov = rep.get("overall") if isinstance(rep.get("overall"), dict) else {}
    cf = rep.get("confounds") if isinstance(rep.get("confounds"), dict) else {}
    hotspots_map = rep.get("etw_hotspots") if isinstance(rep.get("etw_hotspots"), dict) else {}

    digest["fps_p50"] = ov.get("fps_p50")
    digest["p50_dt"] = ov.get("p50_dt")
    digest["p95_dt"] = ov.get("p95_dt")
    digest["p50_cpu_busy"] = ov.get("p50_cpu_busy")
    digest["p50_gpu_busy"] = ov.get("p50_gpu_busy")
    digest["mean_postlate_wait"] = ov.get("mean_postlate_wait")
    digest["mean_sim_ms"] = ov.get("mean_sim_ms")

    # Pick top 3 ETW hotspots (Main thread preferred, fallback to largest sampled role).
    chosen_rows = hotspots_map.get("Main") or []
    if not chosen_rows:
        for role in ("Render", "JobWorker", "Other"):
            if hotspots_map.get(role):
                chosen_rows = hotspots_map[role]
                break
    top_etw: list[str] = []
    for row in chosen_rows[:3]:
        sym = str(row.get("symbol") or "?")
        if len(sym) > 48:
            sym = sym[:45] + "..."
        pct = float(row.get("pct_role") or 0.0)
        top_etw.append(f"`{sym}` ({pct:.1f}%)")
    digest["top_etw"] = top_etw

    warns: list[str] = []
    if cf.get("camera_turn_warn"):
        warns.append(f"cam_turn({float(cf.get('max_cam_turn_deg') or 0):.1f}deg)")
    if cf.get("sun_shadows_inactive_warn"):
        warns.append("sun_shadows_off(clouds>=0.4)")
    elif cf.get("clouds_range_warn"):
        warns.append(f"clouds({float(cf.get('cloud_range') or 0):.2f})")
    if cf.get("gc_warn"):
        warns.append(f"gc({int(cf.get('gc_frames') or 0)}f)")
    if cf.get("bots_swing_warn"):
        warns.append(f"bots_swing({int(cf.get('bots_swing') or 0)})")
    if cf.get("baseline_drift_warn"):
        warns.append("baseline_drift")
    if cf.get("engine_burst_warn"):
        warns.append("engine_burst")
    if int(cf.get("etw_alttab_samples") or 0) > 0:
        warns.append(f"etw_alttab({int(cf.get('etw_alttab_samples') or 0)})")
    digest["confound_warnings"] = warns
    return digest


def _format_truncated_field(item: Any) -> str:
    if isinstance(item, str):
        return item
    if isinstance(item, dict):
        asm = item.get("plugin_assembly") or item.get("assembly") or ""
        typ = item.get("type") or item.get("declaring_type") or ""
        fld = item.get("field") or item.get("name") or ""
        if asm and typ and fld:
            return f"{asm}:{typ}.{fld}"
        if typ and fld:
            return f"{typ}.{fld}"
        return str(fld or typ or asm or item)
    return str(item)


def _format_mip_line(label: str, ms: dict[str, Any]) -> str:
    parts: list[str] = []
    if ms.get("estimated_total_gpu_mb") is not None:
        parts.append(f"est_total_gpu=`{float(ms['estimated_total_gpu_mb']):.0f} MB`")
    if ms.get("current_texture_mb") is not None:
        parts.append(f"tex=`{float(ms['current_texture_mb']):.0f} MB`")
    if ms.get("non_streaming_mb") is not None:
        parts.append(f"non_stream=`{float(ms['non_streaming_mb']):.0f} MB`")
    if ms.get("budget_mb") is not None:
        parts.append(f"budget=`{float(ms['budget_mb']):.0f} MB`")
    if ms.get("streaming_headroom_mb") is not None:
        parts.append(f"headroom=`{float(ms['streaming_headroom_mb']):.0f} MB`")
    dxgi_s = _format_dxgi_vram(ms.get("dxgi_vram"))
    if dxgi_s:
        parts.append(f"dxgi_vram=`{dxgi_s}`")
    anoms = ms.get("anomalies") or []
    parts.append(f"anomalies=`{', '.join(anoms) if anoms else 'none'}`")
    return f"- **VRAM / MipStreaming ({label})**: {', '.join(parts)}"


def _write_master_report(smoke_dir: Path, summary: dict[str, Any], timeline: list[dict[str, Any]]) -> None:
    # Collect per-stage digests, peak Mono heap MB, and gc_mode transitions across all stages + timeline.
    peak_mono_mb: float | None = None
    peak_mono_stage: str | None = None
    stage_gc_transitions: list[str] = []
    stage_digests: dict[str, dict[str, Any]] = {}

    for stage_name, info in (summary.get("stages") or {}).items():
        if not isinstance(info, dict):
            continue
        raw_dir = str(info.get("capture_dir") or "").strip()
        cap_dir = Path(raw_dir) if raw_dir else None
        digest = _extract_stage_digest(cap_dir)
        stage_digests[stage_name] = digest
        stage_peak, gc_seq = _scan_stage_frames_heap_and_gc(cap_dir)
        if stage_peak is not None and (peak_mono_mb is None or stage_peak > peak_mono_mb):
            peak_mono_mb = stage_peak
            peak_mono_stage = stage_name
        if gc_seq:
            stage_gc_transitions.append(f"{stage_name}:{' -> '.join(gc_seq)}")

    timeline_gc_seq: list[str] = []
    for row in timeline:
        mh = row.get("mono_heap_mb")
        if isinstance(mh, (int, float)) and mh > 0:
            if peak_mono_mb is None or float(mh) > peak_mono_mb:
                peak_mono_mb = round(float(mh), 1)
                peak_mono_stage = "endurance_timeline"
        gm = _normalize_gc_mode(row.get("gc_mode"))
        if gm and (not timeline_gc_seq or timeline_gc_seq[-1] != gm):
            timeline_gc_seq.append(gm)
    if timeline_gc_seq:
        stage_gc_transitions.append(f"timeline:{' -> '.join(timeline_gc_seq)}")

    summary["peak_mono_heap_mb"] = peak_mono_mb
    summary["peak_mono_stage"] = peak_mono_stage
    summary["gc_mode_transitions"] = stage_gc_transitions
    summary["stage_digests"] = stage_digests

    _save_json(smoke_dir / "smoke_summary.json", summary)
    headless_note = " | Headless: `True`" if summary.get("is_headless") else ""
    lines = [
        f"# ODT-Telemetry 10-Minute Systems Smoke Test: `{smoke_dir.name}`",
        "",
        f"- **Target**: `{summary['location']}` | Bots: `{summary['bot_amount']}` / `{summary['difficulty']}` | Elevated: `{summary['is_admin']}` | Budget: `{summary['duration_budget_sec']:.0f}s`{headless_note}",
        "",
        "## 1. Stage Reports",
        "| Stage | Result / Duration | FPS (p50 / p95) | CPU / GPU or PostLateWait | Top ETW Hotspots | Confounds | Report |",
        "|---|---|---|---|---|---|---|",
    ]
    for stage_name, info in (summary.get("stages") or {}).items():
        if not isinstance(info, dict):
            continue
        detail = ""
        if "transition_sec" in info:
            detail = f"{info['transition_sec']:.1f}s (completed={info.get('completed')}, stalls={info.get('stall_count', 0)}, max_stall={info.get('max_stall_s', 0):.1f}s)"
        elif "ab_diffs" in info and isinstance(info["ab_diffs"], list):
            detail = "; ".join(f"{d['name']}: {d['delta_median_ms']:+.2f}ms" for d in info["ab_diffs"])
        elif info.get("error") and not info.get("capture_dir"):
            detail = f"ERROR: {info['error']}"
        else:
            detail = Path(info.get("capture_dir", "")).name

        dg = stage_digests.get(stage_name) or {}
        if dg.get("p50_dt") is not None:
            fps_s = f"{float(dg.get('fps_p50') or 0):.1f} ({float(dg['p50_dt']):.2f} / {float(dg.get('p95_dt') or 0):.2f} ms)"
        else:
            fps_s = "n/a"

        if dg.get("p50_cpu_busy") is not None or dg.get("p50_gpu_busy") is not None:
            cpu_b = f"{float(dg['p50_cpu_busy']):.2f}" if dg.get("p50_cpu_busy") is not None else "n/a"
            gpu_b = f"{float(dg['p50_gpu_busy']):.2f}" if dg.get("p50_gpu_busy") is not None else "n/a"
            split_s = f"CPU {cpu_b} / GPU {gpu_b} ms"
        elif dg.get("mean_postlate_wait") is not None:
            sim_part = f", Sim {float(dg['mean_sim_ms']):.2f}" if dg.get("mean_sim_ms") is not None else ""
            split_s = f"PostLateWait {float(dg['mean_postlate_wait']):.2f} ms{sim_part}"
        else:
            split_s = "n/a"

        etw_s = ", ".join(dg.get("top_etw") or []) or "-"
        cf_s = ", ".join(dg.get("confound_warnings") or []) or "clean"
        lines.append(
            f"| `{stage_name}` | {detail} | {fps_s} | {split_s} | {etw_s} | {cf_s} | `{info.get('report_md', '')}` |"
        )

    hs = summary.get("heap_slope")
    lines.extend(["", "## 2. Endurance & Mono Heap Trajectory"])
    if peak_mono_mb is not None:
        stage_lbl = f" (in `{peak_mono_stage}`)" if peak_mono_stage else ""
        lines.append(f"- **Peak Mono Heap**: **`{peak_mono_mb:.1f} MB`**{stage_lbl}")
    if stage_gc_transitions:
        lines.append(f"- **GC Mode Transitions**: {' | '.join(stage_gc_transitions)}")
    if isinstance(hs, dict):
        bots_vals = [int(r["bots_alive"]) for r in timeline if r.get("in_raid") and r.get("bots_alive") is not None]
        fps_vals = [float(r["fps"]) for r in timeline if r.get("in_raid") and r.get("fps") is not None]
        gen0_vals = [int(r["gen0_count"]) for r in timeline if r.get("in_raid") and r.get("gen0_count") is not None]
        lines.extend([
            f"- **Mono Heap**: `{hs['start_mb']} MB -> {hs['end_mb']} MB` (`{hs['delta_mb']:+.1f} MB` over `{hs['duration_s']}s`, OLS slope **`{hs['slope_mb_per_sec']:+.3f} MB/s`** / `{hs['slope_mb_per_min']:+.1f} MB/min`)",
            f"- **In-Raid Gen0 GCs**: `{gen0_vals[-1] - gen0_vals[0] if len(gen0_vals) >= 2 else 0}`",
            f"- **Bots Alive Range**: `{min(bots_vals) if bots_vals else 0}..{max(bots_vals) if bots_vals else 0}` | **FPS Range**: `{min(fps_vals):.1f}..{max(fps_vals):.1f}`" if fps_vals else "- **Bots/FPS**: n/a",
        ])

    if summary.get("ui_captures"):
        lines.extend(["", "## 3. UI Diagnostics Captures"])
        for lbl, cap in summary["ui_captures"].items():
            rt = cap.get("rect_transform_setters") or {}
            rb = cap.get("ui_rebuild_hooks") or {}
            lines.append(
                f"- **`{lbl}`**: `{rt.get('per_frame', '?')}` RectTransform setters/f (`{rt.get('redundant_pct', '?')}%` redundant), "
                f"`{rb.get('per_frame', '?')}` layout/graphic rebuilds/f (`MarkLayout={rb.get('mark_layout_for_rebuild', '?')}`)"
            )

    if summary.get("probes"):
        lines.extend(["", "## 4. Surgical Probes"])
        for pname, pres in summary["probes"].items():
            if not isinstance(pres, dict):
                continue
            top = (pres.get("methods") or [])[:4]
            top_s = ", ".join(f"`{m.get('label')}` ({float(m.get('inclusive_ms_per_frame') or 0):.3f}ms/f, {float(m.get('calls_per_frame') or 0):.1f}c/f)" for m in top)
            lines.append(f"- **`{pname}`** ({pres.get('frames', 0)}f): {top_s or 'no hits'}")

    pr = summary.get("post_raid") or {}
    leak_scan = pr.get("leaks") if isinstance(pr.get("leaks"), dict) else None
    trunc_asms: list[str] = []
    trunc_fields: list[str] = []
    if leak_scan:
        holders = leak_scan.get("leaks") or []
        scanned = leak_scan.get("plugins_scanned")
        total_asm = leak_scan.get("total_assemblies")
        scanned_lbl = f"{scanned}/{total_asm}" if total_asm else f"{scanned}"
        capped = leak_scan.get("assemblies_truncated")
        cap_note = f", asm_capped=`{capped}`" if capped else ""
        leak_str = (
            f"reason=`{leak_scan.get('reason')}`, surviving=`{leak_scan.get('surviving_total')}/{leak_scan.get('tracked_total')}`, "
            f"holders=`{len(holders)}`, scanned=`{scanned_lbl}` assemblies{cap_note}"
        )
        if holders:
            top_h = ", ".join(f"`{h.get('plugin_assembly')}:{h.get('type')}.{h.get('field')}` ({h.get('hit_count')})" for h in holders[:5])
            leak_str += f" - top: {top_h}"
        raw_ta = leak_scan.get("truncated_assemblies") or []
        if isinstance(raw_ta, list):
            trunc_asms = [str(a) for a in raw_ta if a]
        raw_tf = leak_scan.get("truncated_fields") or []
        if isinstance(raw_tf, list):
            trunc_fields = [_format_truncated_field(f) for f in raw_tf if f]
    else:
        leak_str = "none"
    res_deltas = (leak_scan.get("resource_deltas") if leak_scan else None) or pr.get("resource_deltas")
    res_str = ""
    if isinstance(res_deltas, dict):
        res_str = (
            f" | Resource deltas: RT `{res_deltas.get('render_textures', 0):+d}`, Tex2D `{res_deltas.get('textures_2d', 0):+d}`, "
            f"Mat `{res_deltas.get('materials', 0):+d}`, Mesh `{res_deltas.get('meshes', 0):+d}`, Audio `{res_deltas.get('audio_clips', 0):+d}`"
        )
    lines.extend([
        "",
        "## 5. Post-Raid Audit",
        f"- **Errors**: unique=`{pr.get('errors_unique')}`, total=`{pr.get('errors_total')}`, gc_flips=`{pr.get('gc_mode_flips')}`",
        f"- **Harmony**: collisions=`{pr.get('harmony_collisions')}`, gshared=`{pr.get('harmony_gshared')}`",
        f"- **Static Leaks**: {leak_str}{res_str}",
    ])
    if trunc_asms:
        lines.append(f"- **Truncated Leak Assemblies**: {', '.join(f'`{a}`' for a in trunc_asms)}")
    if trunc_fields:
        lines.append(f"- **Truncated Leak Fields**: {', '.join(f'`{f}`' for f in trunc_fields)}")
    mip_map = summary.get("mipstreaming") if isinstance(summary.get("mipstreaming"), dict) else {}
    for mip_lbl in ("raid_early", "post_raid"):
        ms = mip_map.get(mip_lbl)
        if isinstance(ms, dict) and ms:
            lines.append(_format_mip_line(mip_lbl, ms))
    lines.append("")
    (smoke_dir / "smoke_summary.md").write_text("\n".join(lines), encoding="utf-8")
