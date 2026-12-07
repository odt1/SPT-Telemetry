"""Compact, AI-first Markdown + JSON report generator backed by capture.duckdb."""

from __future__ import annotations

import json
import math
import random
import statistics
from collections import Counter
from pathlib import Path
from typing import Any

from .bundle import FRAMES_SCHEMA_COLS, build_bundle, query_duckdb_json


_NVML_THROTTLE_BITS: tuple[tuple[int, str], ...] = (
    (0x001, "gpu_idle"),
    (0x002, "app_clocks"),
    (0x004, "sw_power_cap"),
    (0x008, "hw_slowdown"),
    (0x010, "sync_boost"),
    (0x020, "sw_thermal"),
    (0x040, "hw_thermal"),
    (0x080, "hw_power_brake"),
    (0x100, "display_clock"),
    (0x200, "board_limit"),
    (0x400, "reliability"),
)


def _format_nvml_throttle_mask(mask: int | None) -> str:
    if not mask:
        return "none"
    val = int(mask)
    if val <= 0:
        return "none"
    names = [label for bit, label in _NVML_THROTTLE_BITS if val & bit]
    known = sum(bit for bit, _ in _NVML_THROTTLE_BITS)
    unknown = val & ~known
    if unknown:
        names.append(f"0x{unknown:x}")
    return ",".join(names) if names else f"0x{val:x}"


def _is_headless_status(status_data: Any) -> bool:
    """Return True if a /status or status.json dict indicates a headless client."""
    if not isinstance(status_data, dict):
        return False
    if status_data.get("is_headless"):
        return True
    inner = status_data.get("status")
    if isinstance(inner, dict) and inner.get("is_headless"):
        return True
    sys_info = status_data.get("system")
    if isinstance(sys_info, dict):
        if sys_info.get("is_headless"):
            return True
        if str(sys_info.get("gpu_api") or "").strip().lower() == "null":
            return True
    return False


def generate_report(capture_dir: Path, *, rebuild_bundle: bool = False) -> dict[str, Any]:
    """Generate compact AI-first report.md (~100-200 lines) and report.json for capture_dir."""
    capture_dir = Path(capture_dir).resolve()
    db_path = capture_dir / "capture.duckdb"
    if rebuild_bundle or not db_path.is_file():
        manifest = build_bundle(capture_dir)
    else:
        manifest_path = capture_dir / "manifest.json"
        manifest = _load_json(manifest_path) if manifest_path.is_file() else None
        if not isinstance(manifest, dict):
            manifest = build_bundle(capture_dir)
        elif manifest.get("frames_schema_cols") != FRAMES_SCHEMA_COLS and (capture_dir / "frames.csv").is_file():
            manifest = build_bundle(capture_dir)

    overall = _query_overall_metrics(db_path)
    phase_rows = query_duckdb_json(db_path, "SELECT * FROM v_phase_summary ORDER BY phase_idx;")
    etw_hotspots = _query_etw_hotspots(db_path)
    etw_role_totals = _query_etw_role_totals(db_path)
    phases_meta = _load_json(capture_dir / "phases.json")
    butterfly = _load_json(capture_dir / "etw_butterfly.json")
    status_file = _load_json(capture_dir / "status.json")
    is_headless = (
        bool(manifest.get("is_headless"))
        or _is_headless_status(manifest.get("status_at_start"))
        or _is_headless_status(status_file)
    )

    ab_diffs = _compute_ab_diffs(db_path, phases_meta, phase_rows) if phases_meta else []
    etw_phase_deltas = _compute_etw_phase_deltas(db_path, phases_meta) if (phases_meta and manifest.get("has_etw")) else []
    bot_ols = _compute_bot_scaling_ols(db_path)
    scoped_split = _compute_scoped_split(db_path)
    domain_highlights = _collect_domain_highlights(capture_dir)
    verdict = _classify_verdict(overall, etw_hotspots, manifest, etw_role_totals=etw_role_totals)
    confounds = _refine_confounds_for_phases(dict(manifest.get("confounds", {})), phases_meta, phase_rows)
    baseline_stability = _compute_baseline_stability(phases_meta, phase_rows) if phases_meta else None
    transient_bursts = _detect_transient_bursts(
        db_path,
        phases_meta,
        phase_rows,
        domain_highlights,
        has_etw=bool(manifest.get("has_etw")),
    )
    if baseline_stability is not None:
        confounds["baseline_stability"] = baseline_stability
        confounds["baseline_drift_warn"] = bool(baseline_stability["warn"])
    if transient_bursts is not None:
        confounds["transient_bursts"] = transient_bursts
        confounds["engine_burst_warn"] = bool(transient_bursts["warn"])
    if ab_diffs and transient_bursts:
        _attach_burst_flags_to_ab_diffs(ab_diffs, phases_meta, transient_bursts)

    report_data: dict[str, Any] = {
        "capture_id": manifest.get("capture_id", capture_dir.name),
        "capture_dir": str(capture_dir),
        "qpc_freq": manifest.get("qpc_freq"),
        "is_headless": is_headless,
        "verdict": verdict,
        "overall": overall,
        "confounds": confounds,
        "phases_summary": phase_rows,
        "ab_diffs": ab_diffs,
        "scoped_split": scoped_split,
        "etw_hotspots": etw_hotspots,
        "etw_phase_deltas": etw_phase_deltas,
        "etw_butterfly_summary": _summarize_butterfly(butterfly) if butterfly else None,
        "bot_scaling_ols": bot_ols,
        "domains": domain_highlights,
    }

    md = _render_markdown(report_data, manifest)
    md_path = capture_dir / "report.md"
    json_path = capture_dir / "report.json"
    md_path.write_text(md, encoding="utf-8")
    json_path.write_text(json.dumps(report_data, indent=2), encoding="utf-8")

    return {
        "report_md": str(md_path),
        "report_json": str(json_path),
        "data": report_data,
        "markdown": md,
    }


def _query_overall_metrics(db_path: Path) -> dict[str, Any]:
    col_rows = query_duckdb_json(db_path, "PRAGMA table_info('v_frames_gpu');")
    cols = {str(r.get("name") or "").lower() for r in col_rows}

    def _opt(col: str, expr: str, null_sql: str = "NULL::DOUBLE") -> str:
        return expr if col in cols else null_sql

    sql = f"""
        WITH m AS (
            SELECT
                *,
                ABS(dt_ms - LAG(dt_ms) OVER (PARTITION BY phase_idx ORDER BY frame, qpc_ticks)) AS abs_dt_delta
            FROM v_frames_gpu
            WHERE is_settle = 0
        )
        SELECT
            COUNT(*)::BIGINT AS n,
            AVG(dt_ms) AS mean_dt,
            QUANTILE_CONT(dt_ms, 0.50) AS p50_dt,
            QUANTILE_CONT(dt_ms, 0.95) AS p95_dt,
            QUANTILE_CONT(dt_ms, 0.99) AS p99_dt,
            AVG(abs_dt_delta) AS mean_abs_jitter,
            AVG(CASE WHEN main_thread_ms >= 0 THEN main_thread_ms END) AS mean_main_thread,
            QUANTILE_CONT(CASE WHEN main_thread_ms >= 0 THEN main_thread_ms END, 0.50) AS p50_main_thread,
            AVG(main_total_ms) AS mean_main_total,
            AVG(main_cull_ms) AS mean_main_cull,
            AVG(main_draw_ms) AS mean_main_draw,
            AVG(optic_total_ms) AS mean_optic_total,
            AVG(optic_cull_ms) AS mean_optic_cull,
            AVG(optic_draw_ms) AS mean_optic_draw,
            AVG(other_cams_ms) AS mean_other_cams,
            AVG(CASE WHEN stage_early_ms >= 0 THEN stage_early_ms END) AS stage_early_ms,
            AVG(CASE WHEN stage_fixed_ms >= 0 THEN stage_fixed_ms END) AS stage_fixed_ms,
            AVG(CASE WHEN stage_update_ms >= 0 THEN stage_update_ms END) AS stage_update_ms,
            AVG(CASE WHEN stage_prelate_ms >= 0 THEN stage_prelate_ms END) AS stage_prelate_ms,
            AVG(CASE WHEN stage_postlate_ms >= 0 THEN stage_postlate_ms END) AS stage_postlate_ms,
            AVG(CASE WHEN stage_early_ms >= 0 AND stage_fixed_ms >= 0 AND stage_update_ms >= 0 AND stage_prelate_ms >= 0 AND stage_postlate_ms >= 0 THEN stage_early_ms + stage_fixed_ms + stage_update_ms + stage_prelate_ms + stage_postlate_ms END) AS mean_sim_ms,
            AVG(CASE WHEN stage_postlate_ms >= 0 THEN GREATEST(0.0, stage_postlate_ms - COALESCE(main_total_ms, 0) - COALESCE(optic_total_ms, 0) - COALESCE(other_cams_ms, 0)) END) AS mean_postlate_wait,
            {_opt("render_thread_ms", "AVG(CASE WHEN render_thread_ms >= 0 THEN render_thread_ms END)")} AS mean_render_thread_ms,
            {_opt("stage_present_wait_ms", "AVG(CASE WHEN stage_present_wait_ms >= 0 THEN stage_present_wait_ms END)")} AS mean_present_wait_ms,
            {_opt("vram_local_mb", "AVG(CASE WHEN vram_local_mb >= 0 THEN vram_local_mb END)")} AS mean_vram_local_mb,
            {_opt("vram_local_mb", "MAX(CASE WHEN vram_local_mb >= 0 THEN vram_local_mb END)")} AS peak_vram_local_mb,
            {_opt("vram_nonlocal_mb", "MAX(CASE WHEN vram_nonlocal_mb >= 0 THEN vram_nonlocal_mb END)")} AS peak_vram_nonlocal_mb,
            {_opt("vram_budget_mb", "AVG(CASE WHEN vram_budget_mb > 0 THEN vram_budget_mb END)")} AS mean_vram_budget_mb,
            {_opt("gpu_util_pct", "AVG(CASE WHEN gpu_util_pct >= 0 THEN gpu_util_pct END)")} AS mean_gpu_util_pct,
            {_opt("gpu_clock_mhz", "AVG(CASE WHEN gpu_clock_mhz > 0 THEN gpu_clock_mhz END)")} AS mean_gpu_clock_mhz,
            {_opt("gpu_temp_c", "MAX(CASE WHEN gpu_temp_c > 0 THEN gpu_temp_c END)")} AS peak_gpu_temp_c,
            {_opt("gpu_throttle_mask", "SUM(CASE WHEN gpu_throttle_mask > 0 THEN 1 ELSE 0 END)::BIGINT", "0::BIGINT")} AS gpu_throttled_frames,
            {_opt("gpu_throttle_mask", "BIT_OR(gpu_throttle_mask)", "0::UBIGINT")} AS gpu_throttle_mask_or,
            AVG(CASE WHEN draw_calls >= 0 THEN draw_calls END) AS mean_draw_calls,
            AVG(CASE WHEN setpass >= 0 THEN setpass END) AS mean_setpass,
            AVG(CASE WHEN shadow_casters >= 0 THEN shadow_casters END) AS mean_shadow_casters,
            AVG(CASE WHEN batches >= 0 THEN batches END) AS mean_batches,
            AVG(CASE WHEN skinned_meshes >= 0 THEN skinned_meshes END) AS mean_skinned_meshes,
            SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END)::BIGINT AS gc_frames,
            AVG(mono_heap_mb) AS mono_heap_mb,
            AVG(is_scoped) AS scoped_frac,
            AVG(bots_alive) AS bots_alive_mean,
            QUANTILE_CONT(cpu_busy_ms, 0.50) AS p50_cpu_busy,
            QUANTILE_CONT(cpu_wait_ms, 0.50) AS p50_cpu_wait,
            QUANTILE_CONT(gpu_busy_ms, 0.50) AS p50_gpu_busy,
            QUANTILE_CONT(gpu_wait_ms, 0.50) AS p50_gpu_wait,
            QUANTILE_CONT(gpu_time_ms, 0.50) AS p50_gpu_time,
            QUANTILE_CONT(display_latency_ms, 0.50) AS p50_display_latency,
            SUM(CASE WHEN dropped = 1 THEN 1 ELSE 0 END)::BIGINT AS dropped_frames
        FROM m;
        """
    rows = query_duckdb_json(db_path, sql)
    ov = rows[0] if rows else {}
    p50 = _f(ov.get("p50_dt"))
    mean = _f(ov.get("mean_dt"))
    ov["fps_p50"] = round(1000.0 / p50, 1) if p50 and p50 > 0.01 else 0.0
    ov["fps_mean"] = round(1000.0 / mean, 1) if mean and mean > 0.01 else 0.0
    return ov


def _classify_verdict(
    overall: dict[str, Any],
    etw_hotspots: dict[str, list[dict[str, Any]]],
    manifest: dict[str, Any],
    *,
    etw_role_totals: dict[str, int] | None = None,
) -> dict[str, Any]:
    p50 = _f(overall.get("p50_dt")) or 0.0
    p99 = _f(overall.get("p99_dt")) or 0.0
    gc_frames = int(overall.get("gc_frames") or 0)
    gpu_busy = _f(overall.get("p50_gpu_busy"))
    cpu_busy = _f(overall.get("p50_cpu_busy"))
    main_draw = (_f(overall.get("mean_main_draw")) or 0.0) + (_f(overall.get("mean_optic_draw")) or 0.0)
    main_cull = (_f(overall.get("mean_main_cull")) or 0.0) + (_f(overall.get("mean_optic_cull")) or 0.0)

    reasons: list[str] = []
    if gc_frames > 0 and p50 > 0 and (p99 - p50) >= max(15.0, p50 * 0.8):
        label = "Stutter/GC-Bound"
        reasons.append(f"{gc_frames} GC frames with p99-p50 tail +{p99 - p50:.1f} ms")
    elif gpu_busy is not None and cpu_busy is not None and p50 > 0:
        if gpu_busy >= 0.85 * p50 and gpu_busy > cpu_busy * 1.08:
            label = "GPU-Bound"
            reasons.append(f"p50 gpu_busy {gpu_busy:.2f} ms > cpu_busy {cpu_busy:.2f} ms (p50 dt {p50:.2f} ms)")
        else:
            # Split CPU-Main vs CPU-Render using untruncated ETW thread totals or render-draw ratio.
            if etw_role_totals is not None:
                main_samples = int(etw_role_totals.get("Main") or 0)
                render_samples = int(etw_role_totals.get("Render") or 0)
            else:
                main_samples = sum(int(r.get("samples") or 0) for r in etw_hotspots.get("Main", []))
                render_samples = sum(int(r.get("samples") or 0) for r in etw_hotspots.get("Render", []))
            if render_samples > 0 and render_samples > main_samples * 1.05:
                label = "CPU-Render"
                reasons.append(
                    f"CPU-limited (cpu_busy {cpu_busy:.2f} ms vs gpu_busy {gpu_busy:.2f} ms); "
                    f"Render thread samples ({render_samples}) > Main ({main_samples})"
                )
            elif p50 > 0 and main_draw >= 0.55 * p50 and main_draw > main_cull * 1.2:
                label = "CPU-Render"
                reasons.append(
                    f"CPU-limited (cpu_busy {cpu_busy:.2f} ms vs gpu_busy {gpu_busy:.2f} ms); "
                    f"camera Draw submission {main_draw:.2f} ms dominates frame"
                )
            else:
                label = "CPU-Main"
                reasons.append(
                    f"p50 cpu_busy {cpu_busy:.2f} ms vs gpu_busy {gpu_busy:.2f} ms (p50 dt {p50:.2f} ms)"
                )
    else:
        main_thread_p50 = _f(overall.get("p50_main_thread"))
        main_thread = main_thread_p50 if main_thread_p50 is not None else _f(overall.get("mean_main_thread"))
        has_pm = bool(manifest.get("has_presentmon"))
        if p50 > 0 and main_draw >= 0.55 * p50:
            label = "CPU-Render (No PresentMon)" if not has_pm else "CPU-Render"
            reasons.append(f"Camera Draw submission ({main_draw:.2f} ms) dominates p50 dt ({p50:.2f} ms)")
            if has_pm:
                reasons.append("PresentMon had 0 matched GPU frames")
            else:
                reasons.append("PresentMon absent; run elevated with --presentmon for definitive CPU vs GPU split")
        elif main_thread is not None and p50 > 0 and main_thread >= 0.82 * p50:
            label = "CPU-Main (No PresentMon)" if not has_pm else "CPU-Main"
            pct = min(100.0, 100.0 * main_thread / p50) if main_thread_p50 is not None else 100.0 * main_thread / p50
            reasons.append(f"p50 main thread ({main_thread:.2f} ms) is {pct:.0f}% of p50 dt ({p50:.2f} ms)")
            if has_pm:
                reasons.append("PresentMon had 0 matched GPU frames")
            else:
                reasons.append("PresentMon absent (Unity Main Thread includes present wait); run elevated with --presentmon for CPU vs GPU split")
        elif has_pm:
            label = "Balanced/Mixed"
            reasons.append(
                "PresentMon had 0 matched GPU frames (matched frames had NULL GPU columns or QPC mismatch)"
            )
        else:
            label = "CPU-Main (No PresentMon)"
            reasons.append("PresentMon absent; run with PresentMon for definitive CPU vs GPU split")

    if gc_frames > 0 and label != "Stutter/GC-Bound":
        reasons.append(f"also observed {gc_frames} GC collection frame(s)")

    return {"classification": label, "reasons": reasons}


def _query_etw_role_totals(db_path: Path) -> dict[str, int]:
    rows = query_duckdb_json(
        db_path,
        """
        SELECT thread_role, SUM(samples)::BIGINT AS total_samples
        FROM v_etw_hotspots
        GROUP BY thread_role;
        """,
    )
    return {str(r.get("thread_role") or "Other"): int(r.get("total_samples") or 0) for r in rows}


def _query_etw_hotspots(db_path: Path) -> dict[str, list[dict[str, Any]]]:
    rows = query_duckdb_json(
        db_path,
        """
        WITH agg AS (
            SELECT
                thread_role,
                module,
                symbol,
                MAX(is_jit)::INTEGER AS is_jit,
                SUM(samples)::BIGINT AS samples
            FROM v_etw_hotspots
            GROUP BY thread_role, module, symbol
        ),
        ranked AS (
            SELECT
                thread_role,
                module,
                symbol,
                is_jit,
                samples,
                ROUND(100.0 * samples / NULLIF(SUM(samples) OVER (PARTITION BY thread_role), 0), 2) AS pct_role,
                ROW_NUMBER() OVER (PARTITION BY thread_role ORDER BY samples DESC, symbol ASC) AS rn
            FROM agg
        )
        SELECT thread_role, module, symbol, is_jit, samples, pct_role
        FROM ranked
        WHERE rn <= 20
        ORDER BY thread_role, rn;
        """,
    )
    grouped: dict[str, list[dict[str, Any]]] = {}
    for r in rows:
        role = str(r.get("thread_role") or "Other")
        grouped.setdefault(role, []).append(r)
    return grouped


def _compute_ab_diffs(
    db_path: Path,
    phases_meta: dict[str, Any],
    phase_rows: list[dict[str, Any]],
) -> list[dict[str, Any]]:
    raw_phases = phases_meta.get("phases") or []
    if not raw_phases:
        return []

    by_idx = {int(r["phase_idx"]): r for r in phase_rows if r.get("phase_idx") is not None}

    # Pull raw dt_ms sequences per phase for pure-Python bootstrap 95% CI.
    frame_rows = query_duckdb_json(
        db_path,
        """
        SELECT phase_idx, dt_ms
        FROM v_frames_gpu
        WHERE is_settle = 0 AND phase_idx >= 0 AND dt_ms IS NOT NULL
        ORDER BY phase_idx, frame, qpc_ticks;
        """,
    )
    dt_by_phase: dict[int, list[float]] = {}
    for fr in frame_rows:
        idx = int(fr["phase_idx"])
        dt_by_phase.setdefault(idx, []).append(float(fr["dt_ms"]))

    phase_infos: list[dict[str, Any]] = []
    for p in raw_phases:
        idx = int(p.get("Index", p.get("index", -1)))
        name = str(p.get("Name", p.get("name", f"Phase_{idx}")))
        is_base = bool(p.get("IsBaseline", p.get("is_baseline", p.get("baseline", False))))
        phase_infos.append({"index": idx, "name": name, "is_baseline": is_base})

    rng = random.Random(42)
    results: list[dict[str, Any]] = []

    for pos, info in enumerate(phase_infos):
        if info["is_baseline"]:
            continue
        t_idx = info["index"]
        t_stats = by_idx.get(t_idx)
        t_dts = dt_by_phase.get(t_idx, [])
        if not t_stats or not t_dts:
            continue

        # Locate nearest preceding and following baseline phases.
        prev_base = next((p for p in reversed(phase_infos[:pos]) if p["is_baseline"] and p["index"] in by_idx), None)
        next_base = next((p for p in phase_infos[pos + 1 :] if p["is_baseline"] and p["index"] in by_idx), None)
        flanks = [b for b in (prev_base, next_base) if b is not None]
        if not flanks:
            continue

        flank_stats = [by_idx[b["index"]] for b in flanks]
        flank_dts = [dt_by_phase.get(b["index"], []) for b in flanks if dt_by_phase.get(b["index"])]

        def _base_avg(key: str) -> float | None:
            vals = [_f(s.get(key)) for s in flank_stats]
            vals_clean = [v for v in vals if v is not None]
            return (sum(vals_clean) / len(vals_clean)) if vals_clean else None

        base_p50 = _base_avg("p50_dt") or 0.0
        base_p95 = _base_avg("p95_dt") or 0.0
        base_jit = _base_avg("mean_abs_jitter") or 0.0
        base_cpu = _base_avg("p50_cpu_busy")
        base_gpu = _base_avg("p50_gpu_busy")
        base_draw = _base_avg("mean_main_draw")
        base_main_cull = _base_avg("mean_main_cull")
        base_optic = _base_avg("mean_optic")
        base_sc = _base_avg("mean_shadow_casters")
        base_dc = _base_avg("mean_draw_calls")
        base_sp = _base_avg("mean_setpass")

        t_p50 = _f(t_stats.get("p50_dt")) or 0.0
        t_p95 = _f(t_stats.get("p95_dt")) or 0.0
        t_jit = _f(t_stats.get("mean_abs_jitter")) or 0.0
        t_cpu = _f(t_stats.get("p50_cpu_busy"))
        t_gpu = _f(t_stats.get("p50_gpu_busy"))
        t_draw = _f(t_stats.get("mean_main_draw"))
        t_main_cull = _f(t_stats.get("mean_main_cull"))
        t_optic = _f(t_stats.get("mean_optic"))
        t_sc = _f(t_stats.get("mean_shadow_casters"))
        t_dc = _f(t_stats.get("mean_draw_calls"))
        t_sp = _f(t_stats.get("mean_setpass"))

        base_main_tot = (
            (base_main_cull + base_draw)
            if (base_main_cull is not None and base_draw is not None)
            else None
        )
        t_main_tot = (
            (t_main_cull + t_draw)
            if (t_main_cull is not None and t_draw is not None)
            else None
        )

        flank_p50s = [_f(s.get("p50_dt")) for s in flank_stats]
        flank_p50s_clean = [v for v in flank_p50s if v is not None]
        flank_spread = (
            (max(flank_p50s_clean) - min(flank_p50s_clean))
            if len(flank_p50s_clean) >= 2
            else 0.0
        )
        flank_min = min(flank_p50s_clean) if flank_p50s_clean else 0.0
        baseline_drift_warn = len(flank_p50s_clean) >= 2 and flank_spread > max(0.35, flank_min * 0.04)

        ci_lo, ci_hi = _bootstrap_median_diff_ci(t_dts, flank_dts, rng=rng, n_boot=1000)
        jitter_ratio = (t_jit / base_jit) if base_jit > 1e-6 else 1.0
        sawtooth_warn = jitter_ratio >= 1.5
        flags: list[str] = []
        if sawtooth_warn:
            flags.append("SAWTOOTH_JITTER")
        if baseline_drift_warn:
            flags.append("BASELINE_DRIFT")

        results.append(
            {
                "phase_idx": t_idx,
                "name": info["name"],
                "flanking_baselines": [b["name"] for b in flanks],
                "flanking_indices": [b["index"] for b in flanks],
                "flank_spread_ms": round(flank_spread, 3),
                "baseline_drift_warn": baseline_drift_warn,
                "burst_warn": False,
                "flags": flags,
                "n_test": int(t_stats.get("n") or len(t_dts)),
                "test_p50_ms": round(t_p50, 3),
                "base_p50_ms": round(base_p50, 3),
                "delta_median_ms": round(t_p50 - base_p50, 3),
                "ci95_lo_ms": round(ci_lo, 3),
                "ci95_hi_ms": round(ci_hi, 3),
                "delta_p95_ms": round(t_p95 - base_p95, 3),
                "test_jitter_ms": round(t_jit, 3),
                "base_jitter_ms": round(base_jit, 3),
                "delta_jitter_ms": round(t_jit - base_jit, 3),
                "jitter_ratio": round(jitter_ratio, 2),
                "sawtooth_jitter_warn": sawtooth_warn,
                "delta_cpu_busy_ms": round(t_cpu - base_cpu, 3) if (t_cpu is not None and base_cpu is not None) else None,
                "delta_gpu_ms": round(t_gpu - base_gpu, 3) if (t_gpu is not None and base_gpu is not None) else None,
                "delta_main_draw_ms": round(t_draw - base_draw, 3) if (t_draw is not None and base_draw is not None) else None,
                "delta_main_total_ms": round(t_main_tot - base_main_tot, 3) if (t_main_tot is not None and base_main_tot is not None) else None,
                "delta_optic_total_ms": round(t_optic - base_optic, 3) if (t_optic is not None and base_optic is not None) else None,
                "delta_shadow_casters": round(t_sc - base_sc, 1) if (t_sc is not None and base_sc is not None) else None,
                "delta_draw_calls": round(t_dc - base_dc, 1) if (t_dc is not None and base_dc is not None) else None,
                "delta_setpass": round(t_sp - base_sp, 1) if (t_sp is not None and base_sp is not None) else None,
            }
        )

    return results


def _bootstrap_median_diff_ci(
    test_vals: list[float],
    flank_lists: list[list[float]],
    *,
    rng: random.Random,
    n_boot: int = 1000,
) -> tuple[float, float]:
    """95% percentile bootstrap CI for median(Test) - mean(median(Flank_k)) using stdlib random."""
    if not test_vals or not flank_lists:
        return (0.0, 0.0)
    nt = len(test_vals)
    diffs: list[float] = []
    for _ in range(n_boot):
        t_med = statistics.median(rng.choices(test_vals, k=nt))
        b_meds = [statistics.median(rng.choices(fl, k=len(fl))) for fl in flank_lists]
        diffs.append(t_med - (sum(b_meds) / len(b_meds)))
    diffs.sort()
    lo_idx = max(0, int(0.025 * (n_boot - 1)))
    hi_idx = min(n_boot - 1, int(0.975 * (n_boot - 1)))
    return (diffs[lo_idx], diffs[hi_idx])


def _compute_etw_phase_deltas(db_path: Path, phases_meta: dict[str, Any]) -> list[dict[str, Any]]:
    """Compute top symbol percentage movers between each test phase and flanking baselines."""
    raw_phases = phases_meta.get("phases") or []
    if not raw_phases:
        return []

    rows = query_duckdb_json(
        db_path,
        """
        SELECT phase_idx, thread_role, module, symbol, is_jit, samples, pct_role
        FROM v_etw_hotspots
        WHERE phase_idx >= 0;
        """,
    )
    if not rows:
        return []

    by_phase: dict[int, dict[tuple[str, str, str], tuple[float, int]]] = {}
    role_totals: dict[tuple[int, str], int] = {}
    for r in rows:
        pidx = int(r["phase_idx"])
        role = str(r["thread_role"])
        samp = int(r.get("samples") or 0)
        key = (role, str(r["module"]), str(r["symbol"]))
        by_phase.setdefault(pidx, {})[key] = (float(r.get("pct_role") or 0.0), samp)
        role_totals[(pidx, role)] = role_totals.get((pidx, role), 0) + samp

    phase_infos = [
        {
            "index": int(p.get("Index", p.get("index", -1))),
            "name": str(p.get("Name", p.get("name", ""))),
            "is_baseline": bool(p.get("IsBaseline", p.get("is_baseline", p.get("baseline", False)))),
        }
        for p in raw_phases
    ]

    deltas_out: list[dict[str, Any]] = []
    for pos, info in enumerate(phase_infos):
        if info["is_baseline"] or info["index"] not in by_phase:
            continue
        prev_b = next((p for p in reversed(phase_infos[:pos]) if p["is_baseline"] and p["index"] in by_phase), None)
        next_b = next((p for p in phase_infos[pos + 1 :] if p["is_baseline"] and p["index"] in by_phase), None)
        flanks = [b for b in (prev_b, next_b) if b is not None]
        if not flanks:
            continue

        t_map = by_phase[info["index"]]
        all_keys = set(t_map)
        for b in flanks:
            all_keys.update(by_phase[b["index"]])

        movers: list[dict[str, Any]] = []
        for key in all_keys:
            role = key[0]
            t_pct, t_samples = t_map.get(key, (0.0, 0))
            b_pct = sum(by_phase[b["index"]].get(key, (0.0, 0))[0] for b in flanks) / len(flanks)
            b_samples = sum(by_phase[b["index"]].get(key, (0.0, 0))[1] for b in flanks) / len(flanks)
            t_role_total = role_totals.get((info["index"], role), 0)
            b_role_total = sum(role_totals.get((b["index"], role), 0) for b in flanks) / len(flanks)
            sample_delta = t_samples - b_samples
            if not ((t_role_total >= 20 and b_role_total >= 20) or abs(sample_delta) >= 5):
                continue
            # Normalize by baseline role total so removing a huge bottleneck does not inflate
            # unrelated symbols via denominator shrinkage.
            denom = b_role_total if b_role_total > 0 else max(t_role_total, 1)
            diff = 100.0 * sample_delta / denom
            if abs(diff) >= 0.8 and abs(sample_delta) >= 5:
                movers.append(
                    {
                        "thread_role": role,
                        "module": key[1],
                        "symbol": key[2],
                        "test_pct": round(t_pct, 2),
                        "base_pct": round(b_pct, 2),
                        "delta_pct": round(diff, 2),
                        "test_samples": t_samples,
                        "base_samples": round(b_samples, 1),
                        "delta_samples": round(sample_delta, 1),
                    }
                )
        movers.sort(key=lambda m: (abs(m["delta_samples"]), abs(m["delta_pct"])), reverse=True)
        if movers:
            deltas_out.append({"phase": info["name"], "phase_idx": info["index"], "movers": movers[:8]})

    return deltas_out


def _compute_bot_scaling_ols(db_path: Path) -> dict[str, Any] | None:
    """
    Pure-Python OLS normal equations:
    dt_ms ~ intercept + b_alive*bots_alive + b_combat*bots_combat + b_visible*bots_visible + b_shadow*shadow_casters
    Triggered when N >= 60 non-settle frames and stdev(bots_alive) >= 0.5.
    """
    rows = query_duckdb_json(
        db_path,
        """
        SELECT
            dt_ms,
            bots_alive,
            bots_combat,
            bots_visible,
            CASE WHEN shadow_casters >= 0 THEN shadow_casters ELSE 0 END AS shadow_casters
        FROM v_frames_gpu
        WHERE is_settle = 0 AND dt_ms IS NOT NULL AND bots_alive IS NOT NULL;
        """,
    )
    n = len(rows)
    if n < 60:
        return None

    y = [float(r["dt_ms"]) for r in rows]
    alive = [float(r["bots_alive"]) for r in rows]
    alive_std = statistics.stdev(alive) if n > 1 else 0.0
    if alive_std < 0.5:
        return None

    # Univariate slope dt_ms ~ a + b * bots_alive (robust reference even with correlated covariates).
    y_mean = sum(y) / n
    a_mean = sum(alive) / n
    cov_ay = sum((ai - a_mean) * (yi - y_mean) for ai, yi in zip(alive, y))
    var_a = sum((ai - a_mean) ** 2 for ai in alive)
    uni_slope = cov_ay / var_a if var_a > 1e-12 else 0.0

    candidates = [
        ("bots_alive", alive),
        ("bots_combat", [float(r["bots_combat"] or 0.0) for r in rows]),
        ("bots_visible", [float(r["bots_visible"] or 0.0) for r in rows]),
        ("shadow_casters", [float(r["shadow_casters"] or 0.0) for r in rows]),
    ]

    # Build design matrix dropping constant or nearly collinear columns cleanly.
    selected_names = ["intercept"]
    selected_cols: list[list[float]] = [[1.0] * n]
    dropped: list[str] = []

    for name, col in candidates:
        if statistics.stdev(col) < 1e-6:
            dropped.append(name)
            continue
        trial_cols = selected_cols + [col]
        if _solve_normal_equations(trial_cols, y) is not None:
            selected_names.append(name)
            selected_cols = trial_cols
        else:
            dropped.append(name)

    beta = _solve_normal_equations(selected_cols, y)
    if beta is None:
        return None

    ss_tot = sum((yi - y_mean) ** 2 for yi in y)
    ss_res = 0.0
    for i in range(n):
        pred = sum(beta[j] * selected_cols[j][i] for j in range(len(beta)))
        err = y[i] - pred
        ss_res += err * err
    r2 = 1.0 - (ss_res / ss_tot) if ss_tot > 1e-12 else 0.0
    rmse = math.sqrt(ss_res / n)

    coefs = {name: round(val, 5) for name, val in zip(selected_names, beta)}
    return {
        "n": n,
        "bots_alive_min": int(min(alive)),
        "bots_alive_max": int(max(alive)),
        "bots_alive_std": round(alive_std, 3),
        "r2": round(r2, 4),
        "rmse_ms": round(rmse, 3),
        "univariate_ms_per_bot": round(uni_slope, 4),
        "coefficients": coefs,
        "dropped_collinear_or_constant": dropped,
    }


def _solve_normal_equations(cols: list[list[float]], y: list[float]) -> list[float] | None:
    """Solve (X^T X) beta = X^T y via Gaussian elimination with partial pivoting (pure Python)."""
    p = len(cols)
    n = len(y)
    # Build augmented matrix [X^T X | X^T y].
    aug = [[0.0] * (p + 1) for _ in range(p)]
    for i in range(p):
        ci = cols[i]
        for j in range(i, p):
            cj = cols[j]
            s = sum(a * b for a, b in zip(ci, cj))
            aug[i][j] = s
            aug[j][i] = s
        aug[i][p] = sum(a * b for a, b in zip(ci, y))

    for col_idx in range(p):
        pivot_row = max(range(col_idx, p), key=lambda r: abs(aug[r][col_idx]))
        pivot_val = aug[pivot_row][col_idx]
        if abs(pivot_val) < 1e-9:
            return None
        if pivot_row != col_idx:
            aug[col_idx], aug[pivot_row] = aug[pivot_row], aug[col_idx]

        # Reject severely ill-conditioned pivots relative to diagonal scale.
        row_scale = max(abs(v) for v in aug[col_idx][:p]) or 1.0
        if abs(pivot_val) / row_scale < 1e-10:
            return None

        for r in range(col_idx + 1, p):
            factor = aug[r][col_idx] / pivot_val
            if factor == 0.0:
                continue
            for c in range(col_idx, p + 1):
                aug[r][c] -= factor * aug[col_idx][c]

    beta = [0.0] * p
    for i in range(p - 1, -1, -1):
        rhs = aug[i][p] - sum(aug[i][j] * beta[j] for j in range(i + 1, p))
        beta[i] = rhs / aug[i][i]
    return beta


_BUTTERFLY_BOILERPLATE = (
    "RtlUserThreadStart",
    "BaseThreadInitThunk",
    "__scrt_common_main_seh",
    "UnityMain",
    "MainMessageLoop",
    "***unknown***",
)


_TRANSIENT_BURST_TOKENS = (
    "LzmaDec_DecodeReal",
    "AssetBundleLoadFromFileAsync",
    "distancePointTriangleSquared",
    "ConvertArchive",
    "GarbageCollectSharedAssets",
)

_SHADOW_MUTATOR_TOKENS = (
    "shadow",
    "cascade",
    "sunlight",
    "distantshadow",
    "distantgate",
    "tinyprop",
)


def _compute_baseline_stability(
    phases_meta: dict[str, Any],
    phase_rows: list[dict[str, Any]],
) -> dict[str, Any] | None:
    raw_phases = phases_meta.get("phases") or []
    by_idx = {int(r["phase_idx"]): r for r in phase_rows if r.get("phase_idx") is not None}
    bases: list[dict[str, Any]] = []
    for p in raw_phases:
        if not isinstance(p, dict):
            continue
        is_base = bool(p.get("IsBaseline", p.get("is_baseline", p.get("baseline", False))))
        if not is_base:
            continue
        idx = int(p.get("Index", p.get("index", -1)))
        row = by_idx.get(idx)
        if not row:
            continue
        p50 = _f(row.get("p50_dt"))
        if p50 is None:
            continue
        bases.append(
            {
                "index": idx,
                "name": str(p.get("Name", p.get("name", f"Base_{idx}"))),
                "p50_ms": round(p50, 3),
                "p95_ms": round(_f(row.get("p95_dt")) or 0.0, 3),
                "jitter_ms": round(_f(row.get("mean_abs_jitter")) or 0.0, 3),
            }
        )
    if len(bases) < 2:
        return None
    p50s = [b["p50_ms"] for b in bases]
    jits = [b["jitter_ms"] for b in bases if b["jitter_ms"] > 0]
    p50_min = min(p50s)
    p50_max = max(p50s)
    spread = p50_max - p50_min
    spread_pct = (100.0 * spread / p50_min) if p50_min > 1e-6 else 0.0
    jit_min = min(jits) if jits else 0.0
    jit_max = max(jits) if jits else 0.0
    jit_ratio = (jit_max / jit_min) if jit_min > 0.05 else 1.0
    warn = spread > max(0.35, p50_min * 0.04) or jit_ratio >= 1.8
    return {
        "warn": warn,
        "count": len(bases),
        "p50_min_ms": round(p50_min, 3),
        "p50_max_ms": round(p50_max, 3),
        "spread_ms": round(spread, 3),
        "spread_pct": round(spread_pct, 2),
        "jitter_ratio": round(jit_ratio, 2),
        "baselines": bases,
    }


def _detect_transient_bursts(
    db_path: Path,
    phases_meta: dict[str, Any] | None,
    phase_rows: list[dict[str, Any]],
    domain_highlights: dict[str, Any],
    *,
    has_etw: bool,
) -> dict[str, Any]:
    """Detect per-phase transient engine bursts (streaming LZMA, PhysX spikes, mid-pass DistantShadow)."""
    phase_names: dict[int, str] = {}
    if phases_meta:
        for p in phases_meta.get("phases") or []:
            if isinstance(p, dict):
                idx = int(p.get("Index", p.get("index", -1)))
                phase_names[idx] = str(p.get("Name", p.get("name", f"Phase_{idx}")))
    all_pidxs = sorted(
        int(r["phase_idx"])
        for r in phase_rows
        if r.get("phase_idx") is not None and int(r["phase_idx"]) >= 0
    )

    by_phase: dict[int, list[str]] = {}
    items: list[dict[str, Any]] = []

    if has_etw and len(all_pidxs) >= 2:
        like_clauses = " OR ".join(f"symbol LIKE '%{tok}%'" for tok in _TRANSIENT_BURST_TOKENS)
        rows = query_duckdb_json(
            db_path,
            f"""
            SELECT phase_idx, thread_role, symbol, SUM(samples)::BIGINT AS samples
            FROM v_etw_hotspots
            WHERE phase_idx >= 0 AND ({like_clauses})
            GROUP BY phase_idx, thread_role, symbol;
            """,
        )
        per_sym: dict[tuple[str, str], dict[int, int]] = {}
        for r in rows:
            pidx = int(r["phase_idx"])
            key = (str(r["thread_role"]), str(r["symbol"]))
            per_sym.setdefault(key, {})[pidx] = int(r.get("samples") or 0)

        for (role, sym), counts in per_sym.items():
            for pidx in all_pidxs:
                cnt = counts.get(pidx, 0)
                if cnt < 50:
                    continue
                others = [counts.get(o, 0) for o in all_pidxs if o != pidx]
                med_other = statistics.median(others) if others else 0.0
                if (med_other == 0 and cnt >= 50) or (med_other > 0 and cnt >= max(med_other * 2.5, med_other + 60)):
                    short_sym = sym.split("::")[-1]
                    tag = f"{short_sym} ({cnt}s {role})"
                    by_phase.setdefault(pidx, []).append(tag)
                    items.append(
                        {
                            "phase_idx": pidx,
                            "phase_name": phase_names.get(pidx, f"Phase_{pidx}"),
                            "kind": "etw_burst",
                            "thread_role": role,
                            "symbol": sym,
                            "samples": cnt,
                            "other_median": round(float(med_other), 1),
                        }
                    )

    # Detect mid-pass DistantShadow activity per phase (when distant_shadow_rem was captured).
    ds_active_phases: list[tuple[int, int]] = []
    for r in phase_rows:
        pidx = r.get("phase_idx")
        rem = r.get("max_distant_shadow_rem")
        if pidx is not None and int(pidx) >= 0 and rem is not None and int(rem) > 0:
            ds_active_phases.append((int(pidx), int(rem)))
    if ds_active_phases and len(all_pidxs) >= 2 and len(ds_active_phases) < len(all_pidxs):
        for pidx, rem in ds_active_phases:
            by_phase.setdefault(pidx, []).append(f"DistantShadow pass (rem={rem})")
            items.append(
                {
                    "phase_idx": pidx,
                    "phase_name": phase_names.get(pidx, f"Phase_{pidx}"),
                    "kind": "distant_shadow_pass",
                    "remaining": rem,
                }
            )
    elif (
        not ds_active_phases
        and phases_meta
        and isinstance(domain_highlights.get("shadows"), dict)
        and (domain_highlights["shadows"].get("distant_shadow_rem") or 0) > 0
    ):
        # Legacy 56-column captures without distant_shadow_rem: surface post-bench mid-pass DistantShadow when testing it.
        names_low = " ".join(phase_names.values()).lower()
        if "distant" in names_low:
            rem = int(domain_highlights["shadows"]["distant_shadow_rem"])
            items.append(
                {
                    "phase_idx": -1,
                    "phase_name": "post-bench snapshot",
                    "kind": "distant_shadow_mid_pass",
                    "remaining": rem,
                }
            )

    return {
        "warn": len(items) > 0,
        "by_phase": {str(k): v for k, v in by_phase.items()},
        "items": items,
    }


def _attach_burst_flags_to_ab_diffs(
    ab_diffs: list[dict[str, Any]],
    phases_meta: dict[str, Any] | None,
    transient_bursts: dict[str, Any],
) -> None:
    by_phase = transient_bursts.get("by_phase") or {}
    if not by_phase:
        return
    for d in ab_diffs:
        affected = [int(d["phase_idx"])] + [int(i) for i in (d.get("flanking_indices") or [])]
        burst_notes: list[str] = []
        for pidx in affected:
            for note in by_phase.get(str(pidx), []):
                burst_notes.append(note)
        if burst_notes:
            d["burst_warn"] = True
            d["burst_notes"] = burst_notes
            flags = d.setdefault("flags", [])
            if "ENGINE_BURST" not in flags:
                flags.append("ENGINE_BURST")


def _compute_scoped_split(db_path: Path) -> dict[str, Any] | None:
    """When a capture has both unscoped and scoped measured frames (>=20 each), split & analyze transitions."""
    rows = query_duckdb_json(
        db_path,
        """
        WITH m AS (
            SELECT
                *,
                ABS(dt_ms - LAG(dt_ms) OVER (PARTITION BY phase_idx ORDER BY frame, qpc_ticks)) AS abs_dt_delta
            FROM v_frames_gpu
            WHERE is_settle = 0 AND is_scoped IN (0, 1)
        )
        SELECT
            is_scoped,
            COUNT(*)::BIGINT AS n,
            QUANTILE_CONT(dt_ms, 0.50) AS p50_dt,
            QUANTILE_CONT(dt_ms, 0.95) AS p95_dt,
            AVG(abs_dt_delta) AS jitter_ms,
            QUANTILE_CONT(cpu_busy_ms, 0.50) AS p50_cpu_busy,
            QUANTILE_CONT(gpu_busy_ms, 0.50) AS p50_gpu_busy,
            AVG(main_cull_ms) AS main_cull_ms,
            AVG(main_draw_ms) AS main_draw_ms,
            AVG(optic_cull_ms) AS optic_cull_ms,
            AVG(optic_draw_ms) AS optic_draw_ms,
            AVG(CASE WHEN stage_update_ms >= 0 THEN stage_update_ms END) AS stage_update_ms,
            AVG(CASE WHEN stage_prelate_ms >= 0 THEN stage_prelate_ms END) AS stage_prelate_ms,
            AVG(CASE WHEN stage_postlate_ms >= 0 THEN stage_postlate_ms END) AS stage_postlate_ms,
            AVG(CASE WHEN draw_calls >= 0 THEN draw_calls END) AS draw_calls,
            AVG(CASE WHEN setpass >= 0 THEN setpass END) AS setpass,
            AVG(CASE WHEN shadow_casters >= 0 THEN shadow_casters END) AS shadow_casters
        FROM m
        GROUP BY is_scoped
        ORDER BY is_scoped;
        """,
    )
    by_s = {int(r["is_scoped"]): r for r in rows if r.get("is_scoped") is not None}
    if 0 not in by_s or 1 not in by_s:
        return None
    if int(by_s[0].get("n") or 0) < 20 or int(by_s[1].get("n") or 0) < 20:
        return None

    for r in (by_s[0], by_s[1]):
        p50 = _f(r.get("p50_dt"))
        r["fps_p50"] = round(1000.0 / p50, 1) if p50 and p50 > 0.01 else 0.0

    # Measure 0 -> 1 ADS transition frame spikes (window of 6 frames starting at each transition).
    seq = query_duckdb_json(
        db_path,
        """
        SELECT is_scoped, dt_ms
        FROM v_frames_gpu
        WHERE is_settle = 0
        ORDER BY frame, qpc_ticks;
        """,
    )
    trans_dts: list[float] = []
    trans_count = 0
    for i in range(1, len(seq)):
        if int(seq[i - 1].get("is_scoped") or 0) == 0 and int(seq[i].get("is_scoped") or 0) == 1:
            trans_count += 1
            for j in range(i, min(len(seq), i + 6)):
                val = _f(seq[j].get("dt_ms"))
                if val is not None:
                    trans_dts.append(val)
    trans_dts.sort()
    trans_p95 = trans_dts[min(len(trans_dts) - 1, int(0.95 * (len(trans_dts) - 1)))] if trans_dts else None
    trans_max = trans_dts[-1] if trans_dts else None

    return {
        "unscoped": by_s[0],
        "scoped": by_s[1],
        "transitions_0_to_1": trans_count,
        "transition_p95_ms": round(trans_p95, 2) if trans_p95 is not None else None,
        "transition_max_ms": round(trans_max, 2) if trans_max is not None else None,
    }


def _refine_confounds_for_phases(
    confounds: dict[str, Any],
    phases_meta: dict[str, Any] | None,
    phase_rows: list[dict[str, Any]],
) -> dict[str, Any]:
    """Refine cloud drift for intentional CloudDensity tests & flag sun-dead (>=0.4) shadow benches."""
    if not phases_meta or not phase_rows:
        return confounds
    raw_phases = phases_meta.get("phases") or []
    exp_name = str(
        (phases_meta.get("experiment") or {}).get("name", "")
        if isinstance(phases_meta.get("experiment"), dict)
        else ""
    ).lower()

    mutates_clouds = False
    tests_shadows = any(tok in exp_name for tok in ("shadow", "derp"))
    base_indices: set[int] = set()
    for p in raw_phases:
        if not isinstance(p, dict):
            continue
        idx = int(p.get("Index", p.get("index", -1)))
        is_base = bool(p.get("IsBaseline", p.get("is_baseline", p.get("baseline", False))))
        pname_low = str(p.get("Name", p.get("name", ""))).lower()
        if any(tok in pname_low for tok in _SHADOW_MUTATOR_TOKENS):
            tests_shadows = True
        if is_base:
            base_indices.add(idx)
        else:
            for m in p.get("Mutations") or p.get("mutations") or []:
                if not isinstance(m, dict):
                    continue
                targ = str(m.get("Target") or m.get("target") or "").lower()
                if "clouddensity" in targ:
                    mutates_clouds = True
                if any(tok in targ for tok in _SHADOW_MUTATOR_TOKENS):
                    tests_shadows = True

    if mutates_clouds and base_indices:
        base_rows = [r for r in phase_rows if r.get("phase_idx") is not None and int(r["phase_idx"]) in base_indices]
        c_mins = [_f(r.get("cloud_min")) for r in base_rows]
        c_maxs = [_f(r.get("cloud_max")) for r in base_rows]
        c_mins_clean = [v for v in c_mins if v is not None]
        c_maxs_clean = [v for v in c_maxs if v is not None]
        if c_mins_clean and c_maxs_clean:
            cmin = min(c_mins_clean)
            cmax = max(c_maxs_clean)
            crng = cmax - cmin
            crossed = cmin < 0.4 < cmax
            confounds["clouds_intentional_mutation"] = True
            confounds["cloud_min"] = round(cmin, 4)
            confounds["cloud_max"] = round(cmax, 4)
            confounds["cloud_range"] = round(crng, 4)
            confounds["clouds_crossed_0_4"] = crossed
            confounds["clouds_range_warn"] = crng > 0.05 or crossed

    # Flag shadow/cascade benchmarks locked above EFT's 0.40 cloudiness sun-shadow cutoff.
    cmin_eff = _f(confounds.get("cloud_min"))
    mean_sc = _f(confounds.get("mean_shadow_casters"))
    if tests_shadows and cmin_eff is not None and cmin_eff >= 0.4:
        confounds["sun_shadows_inactive_warn"] = True
        confounds["clouds_range_warn"] = True
    elif tests_shadows and mean_sc is not None and mean_sc == 0.0 and cmin_eff is not None and cmin_eff >= 0.35:
        confounds["sun_shadows_inactive_warn"] = True
        confounds["clouds_range_warn"] = True

    return confounds


def _is_butterfly_boilerplate(name: str) -> bool:
    return any(tok in name for tok in _BUTTERFLY_BOILERPLATE)


def _summarize_butterfly(bf: dict[str, Any]) -> dict[str, Any]:
    def _extract(entries: list[dict[str, Any]], limit: int = 8) -> list[dict[str, Any]]:
        out: list[dict[str, Any]] = []
        for f in entries:
            name = str(f.get("name") or "")
            if not name or _is_butterfly_boilerplate(name):
                continue
            callers = f.get("callers") or []
            top_caller = callers[0]["name"] if callers else None
            out.append(
                {
                    "name": name,
                    "uni_hits": f.get("uni_hits", 0),
                    "excl_hits": f.get("excl_hits", 0),
                    "top_caller": top_caller,
                }
            )
            if len(out) >= limit:
                break
        return out

    return {
        "total_hits": bf.get("total_hits", 0),
        "noise_hits": bf.get("noise_hits", 0),
        "steady_hits": bf.get("steady_hits", 0),
        "top_exclusive": _extract(bf.get("top_exclusive") or []),
        "top_inclusive": _extract(bf.get("top_inclusive") or []),
    }


def _collect_domain_highlights(capture_dir: Path) -> dict[str, Any]:
    out: dict[str, Any] = {}
    snaps_dir = capture_dir / "snapshots"

    if snaps_dir.is_dir():
        for snap_path in sorted(snaps_dir.glob("*.json")):
            dom = snap_path.stem.lower()
            data = _load_json(snap_path)
            if dom == "session_raids":
                raids = _summarize_session_raids(data)
                if raids:
                    out["session_raids"] = raids
                continue
            if dom in ("hangs", "hang"):
                hang_sum = _summarize_hangs(data)
                if hang_sum:
                    out["hangs"] = hang_sum
                continue
            if not isinstance(data, dict):
                continue
            if dom == "shadows":
                out["shadows"] = _summarize_shadows(data)
            elif dom == "bots":
                out["bots"] = _summarize_bots(data)
            elif dom == "harmony":
                out["harmony"] = _summarize_harmony(data)
            elif dom == "leaks":
                out["leaks"] = _summarize_leaks(data)
            elif dom == "errors":
                out["errors"] = _summarize_errors(data)
            elif dom == "ui":
                out["ui"] = _summarize_ui(data)
            elif dom == "mipstreaming":
                out["mipstreaming"] = _summarize_mipstreaming(data)
            elif dom == "culling":
                out["culling"] = _summarize_culling(data)
            elif dom == "memory":
                out["memory"] = _summarize_memory(data)
            else:
                out[dom] = {"keys": list(data.keys())[:10]}

    # Also support root-level hangs.json / hang.json / session_raids.json when not under snapshots/.
    if "hangs" not in out:
        for fname in ("hangs.json", "hang.json"):
            p = capture_dir / fname
            if p.is_file():
                hang_sum = _summarize_hangs(_load_json(p))
                if hang_sum:
                    out["hangs"] = hang_sum
                break
    if "session_raids" not in out:
        p = capture_dir / "session_raids.json"
        if p.is_file():
            raids = _summarize_session_raids(_load_json(p))
            if raids:
                out["session_raids"] = raids

    probes_dir = capture_dir / "probes"
    if probes_dir.is_dir():
        probe_summaries = []
        for pfile in sorted(probes_dir.glob("*.json")):
            pdata = _load_json(pfile)
            if not isinstance(pdata, dict):
                continue
            methods = pdata.get("methods") or []
            probe_summaries.append(
                {
                    "name": pdata.get("name", pfile.stem),
                    "frames": pdata.get("frames", 0),
                    "top_methods": [
                        {
                            "label": m.get("label") or m.get("method"),
                            "incl_ms_f": m.get("inclusive_ms_per_frame", 0),
                            "self_ms_f": m.get("self_ms_per_frame", 0),
                            "calls_f": m.get("calls_per_frame", 0),
                        }
                        for m in methods[:5]
                    ],
                }
            )
        if probe_summaries:
            out["probes"] = probe_summaries

    events_path = capture_dir / "events.jsonl"
    if events_path.is_file():
        counts: Counter[str] = Counter()
        with events_path.open("r", encoding="utf-8", errors="replace") as fh:
            for line in fh:
                line = line.strip()
                if not line:
                    continue
                try:
                    ev = json.loads(line)
                    kind = ev.get("Kind") or ev.get("kind") or "event"
                    counts[str(kind)] += 1
                except Exception:
                    continue
        if counts:
            out["events"] = dict(counts.most_common(12))

    harvest_idx = _load_json(capture_dir / "logs_slice" / "harvest_index.json")
    if isinstance(harvest_idx, dict):
        out["harvest"] = {
            "bepinex_errors": (harvest_idx.get("bepinex_log") or {}).get("error_lines", 0),
            "app_gc_events": (harvest_idx.get("eft_application_log") or {}).get("gc_event_lines", 0),
            "crash_dumps": (harvest_idx.get("crashes") or {}).get("dump_count", 0),
            "event_1000": (harvest_idx.get("crashes") or {}).get("event_1000_count", 0),
            "raid_review_found": (harvest_idx.get("raid_review") or {}).get("found", False),
            "modprofiler_found": (harvest_idx.get("modprofiler") or {}).get("found", False),
        }

    return out


def _summarize_shadows(data: dict[str, Any]) -> dict[str, Any]:
    sun = data.get("sun") or data.get("sun_light") or data.get("directional_light") or {}
    sun_light = (
        sun.get("light")
        if isinstance(sun, dict) and isinstance(sun.get("light"), dict)
        else (sun if isinstance(sun, dict) else {})
    )
    qs = data.get("quality_settings") or data.get("quality") or {}
    census = (
        data.get("shadow_caster_census")
        or data.get("caster_census")
        or data.get("census")
        or (data.get("shadow_casters") if isinstance(data.get("shadow_casters"), dict) else {})
    )
    total_casters = None
    if isinstance(census, dict):
        for k in ("total_shadow_casters", "total_casters", "total"):
            if census.get(k) is not None:
                total_casters = census[k]
                break
    if total_casters is None:
        for k in ("total_shadow_casters", "shadow_caster_count"):
            if data.get(k) is not None:
                total_casters = data[k]
                break

    by_layer = (census.get("by_layer") if isinstance(census, dict) else None) or data.get("by_layer") or []
    top_layers = []
    if isinstance(by_layer, list):
        valid = [x for x in by_layer if isinstance(x, dict) and int(x.get("count") or 0) > 0]
        top_layers = sorted(valid, key=lambda x: -int(x.get("count") or 0))[:5]
    elif isinstance(by_layer, dict):
        top_layers = [
            {"layer": k, "count": int(v or 0)}
            for k, v in sorted(by_layer.items(), key=lambda kv: -int(kv[1] or 0))[:5]
            if int(v or 0) > 0
        ]
    ds = data.get("distant_shadow") if isinstance(data.get("distant_shadow"), dict) else {}
    lights = data.get("lights") if isinstance(data.get("lights"), dict) else {}
    return {
        "sun_shadows": sun_light.get("shadows") if isinstance(sun_light, dict) else None,
        "sun_intensity": sun_light.get("intensity") if isinstance(sun_light, dict) else None,
        "cascades": qs.get("shadowCascades", qs.get("shadow_cascades")) if isinstance(qs, dict) else None,
        "shadow_distance": qs.get("shadowDistance", qs.get("shadow_distance")) if isinstance(qs, dict) else None,
        "total_casters": total_casters,
        "distant_shadow_rem": ds.get("objects_to_render_info"),
        "inactive_default_mask_lights": lights.get("inactive_default_mask_count"),
        "top_layers": top_layers,
    }


def _summarize_bots(data: dict[str, Any]) -> dict[str, Any]:
    bots = data.get("bots") or []
    spawner = data.get("spawner") if isinstance(data.get("spawner"), dict) else {}
    counts = data.get("counts") if isinstance(data.get("counts"), dict) else {}
    brains: Counter[str] = Counter()
    combat = 0
    for b in bots if isinstance(bots, list) else []:
        if not isinstance(b, dict):
            continue
        if b.get("has_enemy"):
            combat += 1
        bn = b.get("brain") or b.get("brain_name") or b.get("role") or "unknown"
        brains[str(bn)] += 1
    ai_paused = spawner.get("ai_paused") if "ai_paused" in spawner else data.get("ai_paused")
    return {
        "count": counts.get("alive") if counts.get("alive") is not None else (len(bots) if isinstance(bots, list) else data.get("alive", 0)),
        "combat": counts.get("combat") if counts.get("combat") is not None else combat,
        "max_bots": spawner.get("max_bots", spawner.get("MaxBots")) if spawner else None,
        "ai_paused": ai_paused,
        "top_brains": dict(brains.most_common(5)),
    }


def _summarize_harmony(data: dict[str, Any]) -> dict[str, Any]:
    collisions = data.get("collisions") or data.get("multi_mod_collisions") or []
    gshared = data.get("gshared_hazards") or data.get("gshared") or []
    inlines = data.get("inline_suspects") or data.get("jit_inline_suspects") or []
    dep_errs = data.get("chainloader_dependency_errors") or []
    return {
        "total_patched_methods": data.get("total_patched_methods", data.get("patched_methods_count")),
        "collisions_count": data.get("total_collisions", len(collisions) if isinstance(collisions, list) else int(collisions or 0)),
        "gshared_count": data.get("gshared_hazards_count", len(gshared) if isinstance(gshared, list) else int(gshared or 0)),
        "inline_suspects_count": data.get("inline_suspects_count", len(inlines) if isinstance(inlines, list) else int(inlines or 0)),
        "dependency_errors_count": len(dep_errs) if isinstance(dep_errs, list) else 0,
        "top_collisions": collisions[:5] if isinstance(collisions, list) else [],
    }


def _summarize_leaks(data: dict[str, Any]) -> dict[str, Any]:
    last_scan = data.get("last_scan") if isinstance(data.get("last_scan"), dict) else {}
    leaks = last_scan.get("leaks") if "leaks" in last_scan else (data.get("leaks") or data.get("retained") or [])
    if last_scan and last_scan.get("tracked_total") is not None:
        tracked = last_scan.get("tracked_total")
    else:
        tracked = data.get("tracked_count")
    return {
        "leak_count": len(leaks) if isinstance(leaks, list) else int(leaks or 0),
        "tracked_count": tracked,
        "surviving_total": last_scan.get("surviving_total"),
        "top_leaks": leaks[:5] if isinstance(leaks, list) else [],
    }


def _summarize_errors(data: dict[str, Any]) -> dict[str, Any]:
    errs = data.get("errors") or data.get("aggregated") or []
    return {
        "unique_errors": data.get("distinct_error_keys", len(errs) if isinstance(errs, list) else int(errs or 0)),
        "total_count": data.get("total_errors", data.get("total_count")),
        "gc_mode_flips": data.get("gc_mode_flip_count", 0),
        "player_loop_replacements": data.get("player_loop_replacement_count", 0),
        "top_errors": errs[:5] if isinstance(errs, list) else [],
    }


def _summarize_ui(data: dict[str, Any]) -> dict[str, Any]:
    cap = data.get("last_capture") if isinstance(data.get("last_capture"), dict) else {}
    rebuilds = cap.get("ui_rebuild_hooks") if isinstance(cap.get("ui_rebuild_hooks"), dict) else {}
    setters = cap.get("rect_transform_setters") if isinstance(cap.get("rect_transform_setters"), dict) else {}
    mod_canvases = data.get("mod_ui_canvases") if isinstance(data.get("mod_ui_canvases"), list) else []
    return {
        "root_canvas_count": data.get("root_canvas_count"),
        "rebuild_calls": rebuilds.get("mark_layout_for_rebuild", data.get("mark_layout_calls", data.get("rebuild_calls"))),
        "redundant_rect_pct": setters.get("redundant_pct", data.get("redundant_pct", data.get("redundant_rect_pct"))),
        "mod_ui_canvases": mod_canvases[:10],
        "top_offenders": (cap.get("top_entries") or data.get("top_offenders") or data.get("setters") or [])[:5],
    }


def _summarize_culling(data: dict[str, Any]) -> dict[str, Any]:
    anomalies_raw = data.get("anomalies") or []
    anomalies = [str(a) for a in anomalies_raw] if isinstance(anomalies_raw, list) else []
    pc = data.get("perfect_culling") if isinstance(data.get("perfect_culling"), dict) else {}
    lg = data.get("lod_groups") if isinstance(data.get("lod_groups"), dict) else {}
    return {
        "anomaly_count": int(data.get("anomaly_count", len(anomalies)) or 0),
        "anomalies": anomalies,
        "perfect_culling_active": pc.get("exists"),
        "perfect_culling_lod_bias": pc.get("lod_bias"),
        "lod_group_count": lg.get("total_count", lg.get("count")),
    }


def _summarize_memory(data: dict[str, Any]) -> dict[str, Any]:
    anomalies_raw = data.get("anomalies") or []
    anomalies = [str(a) for a in anomalies_raw] if isinstance(anomalies_raw, list) else []
    gc_info = data.get("gc") if isinstance(data.get("gc"), dict) else {}
    ab_info = data.get("asset_bundles") if isinstance(data.get("asset_bundles"), dict) else {}
    mn_info = data.get("managed_and_native") if isinstance(data.get("managed_and_native"), dict) else {}
    return {
        "anomaly_count": int(data.get("anomaly_count", len(anomalies)) or 0),
        "anomalies": anomalies,
        "gc_mode": gc_info.get("current_mode", gc_info.get("gc_mode")),
        "asset_bundle_count": ab_info.get("loaded_count", ab_info.get("count")),
        "dxgi_nonlocal_mb": mn_info.get("dxgi_nonlocal_usage_mb"),
    }


def _summarize_mipstreaming(data: dict[str, Any]) -> dict[str, Any]:
    unity = data.get("unity") if isinstance(data.get("unity"), dict) else {}
    mem = data.get("memory") if isinstance(data.get("memory"), dict) else {}
    dxgi = data.get("dxgi_vram") or mem.get("dxgi_vram") or unity.get("dxgi_vram")
    est_total = (
        data.get("estimated_total_gpu_mb")
        if data.get("estimated_total_gpu_mb") is not None
        else mem.get("estimated_total_gpu_mb")
    )
    anomalies_raw = data.get("anomalies") or []
    anomalies = [str(a) for a in anomalies_raw] if isinstance(anomalies_raw, list) else []
    return {
        "streaming_active": unity.get("streaming_active"),
        "gpu_vram_mb": unity.get("gpu_vram_mb"),
        "budget_mb": unity.get("budget_mb"),
        "current_texture_mb": mem.get("current_texture_mb"),
        "desired_texture_mb": mem.get("desired_texture_mb"),
        "non_streaming_mb": mem.get("non_streaming_mb"),
        "streaming_headroom_mb": mem.get("streaming_headroom_mb"),
        "upload_count": mem.get("upload_count"),
        "estimated_total_gpu_mb": est_total,
        "dxgi_vram": dxgi if isinstance(dxgi, dict) else None,
        "anomaly_count": int(data.get("anomaly_count", len(anomalies)) or 0),
        "anomalies": anomalies,
    }


_HANG_OS_WAIT_MODULES = {"ntdll.dll", "kernelbase.dll", "kernel32.dll", "win32u.dll", "ucrtbase.dll"}
_HANG_GENERIC_WAIT_PREFIXES = (
    "System.Threading.Thread:Sleep",
    "System.Threading.WaitHandle:",
    "System.Threading.Monitor:Enter",
    "System.Threading.Monitor:Wait",
    "System.Threading.Monitor:ObjWait",
    "System.Threading.Monitor:ReliableEnter",
)


def _select_main_hang_thread(threads: list[Any]) -> dict[str, Any] | None:
    """Return the thread entry with role == 'main' (case-insensitive), falling back to threads[0]."""
    first_dict: dict[str, Any] | None = None
    for t in threads:
        if not isinstance(t, dict):
            continue
        if first_dict is None:
            first_dict = t
        if str(t.get("role") or "").strip().lower() == "main":
            return t
    return first_dict


def _extract_frames_top_symbol(frames: list[Any]) -> str | None:
    fallback: str | None = None
    best_non_runtime: str | None = None
    best_non_os: str | None = None
    for fr in frames:
        if not isinstance(fr, dict):
            continue
        sym = str(fr.get("symbol") or "").strip()
        if not sym:
            mod = str(fr.get("module") or "").strip()
            rva = str(fr.get("rva") or "").strip()
            sym = f"{mod}+{rva}" if (mod and rva) else (mod or str(fr.get("ip") or "").strip())
        if not sym:
            continue
        if fallback is None:
            fallback = sym
        mod_low = str(fr.get("module") or "").strip().lower()
        if mod_low in _HANG_OS_WAIT_MODULES:
            continue
        if best_non_os is None:
            best_non_os = sym
        if mod_low == "mono-2.0-bdwgc.dll" or sym.startswith("(wrapper "):
            continue
        if best_non_runtime is None:
            best_non_runtime = sym
        if mod_low != "unityplayer.dll" and not sym.startswith(_HANG_GENERIC_WAIT_PREFIXES):
            return sym
    return best_non_runtime or best_non_os or fallback


def _extract_hang_event_stack_weights(ev: dict[str, Any]) -> list[tuple[str, int]]:
    """Return (top_symbol, sample_weight) pairs for a HangWatchdog event across main thread's unique_stacks."""
    threads = ev.get("threads")
    if isinstance(threads, list) and threads:
        main_t = _select_main_hang_thread(threads)
        stacks = main_t.get("unique_stacks") if isinstance(main_t, dict) else None
        if isinstance(stacks, list) and stacks:
            parsed: list[tuple[str, int | None]] = []
            for st in stacks:
                if not isinstance(st, dict):
                    continue
                frames = st.get("frames")
                if not isinstance(frames, list) or not frames:
                    continue
                sym = _extract_frames_top_symbol(frames)
                if not sym:
                    continue
                raw_cnt = st.get("count")
                cnt: int | None = None
                if raw_cnt is not None and not isinstance(raw_cnt, bool):
                    try:
                        c_val = int(raw_cnt)
                        if c_val > 0:
                            cnt = c_val
                    except (TypeError, ValueError):
                        cnt = None
                parsed.append((sym, cnt))
            if parsed:
                if all(c is None for _, c in parsed):
                    try:
                        fallback_w = max(1, int(ev.get("sample_count") or 1))
                    except (TypeError, ValueError):
                        fallback_w = 1
                    return [(parsed[0][0], fallback_w)] + [(s, 1) for s, _ in parsed[1:]]
                return [(s, c if c is not None else 1) for s, c in parsed]

    top = _extract_hang_event_top_symbol(ev)
    if top:
        try:
            fallback_w = max(1, int(ev.get("sample_count") or 1)) if isinstance(threads, list) else 1
        except (TypeError, ValueError):
            fallback_w = 1
        return [(top, fallback_w)]
    return []


def _extract_hang_event_top_symbol(ev: dict[str, Any]) -> str | None:
    """Extract the top managed/game symbol from a HangWatchdog event (flat or threads[].unique_stacks[])."""
    for key in ("top_symbol", "top_frame", "frame_name", "symbol", "method"):
        val = ev.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip()
    if isinstance(ev.get("stack"), list) and ev["stack"]:
        return str(ev["stack"][0])
    if isinstance(ev.get("stack"), str) and ev["stack"].strip():
        return ev["stack"].strip().splitlines()[0]

    threads = ev.get("threads")
    if isinstance(threads, list) and threads:
        main_t = _select_main_hang_thread(threads)
        stacks = main_t.get("unique_stacks") if isinstance(main_t, dict) else None
        if isinstance(stacks, list) and stacks:
            best_stack: dict[str, Any] | None = None
            best_cnt = -1
            for st in stacks:
                if not isinstance(st, dict):
                    continue
                raw_cnt = st.get("count")
                try:
                    c_val = int(raw_cnt) if (raw_cnt is not None and not isinstance(raw_cnt, bool)) else 0
                except (TypeError, ValueError):
                    c_val = 0
                if best_stack is None or c_val > best_cnt:
                    best_stack = st
                    best_cnt = c_val
            frames = best_stack.get("frames") if isinstance(best_stack, dict) else None
            if isinstance(frames, list) and frames:
                return _extract_frames_top_symbol(frames)
    return None


def _summarize_hangs(data: Any) -> dict[str, Any]:
    if isinstance(data, list):
        data = {"events": [e for e in data if isinstance(e, dict)]}
    if not isinstance(data, dict):
        return {}
    # Support standalone single-event hang.json emitted by HangWatchdog.WriteFreezeCaptureAsync.
    is_standalone_single = False
    if "events" not in data and "threads" in data and ("kind" in data or "duration_ms" in data):
        is_standalone_single = True
        data = {"events": [data]}

    freezes = data.get("freezes") if isinstance(data.get("freezes"), list) else []
    hitches = data.get("hitches") if isinstance(data.get("hitches"), list) else []
    events = data.get("events") or data.get("recent_events") or data.get("samples") or []
    if not isinstance(events, list):
        events = []

    freeze_count = data.get("total_freezes", data.get("freeze_count", data.get("freezes_count")))
    if freeze_count is None:
        if freezes:
            freeze_count = len(freezes)
        else:
            freeze_count = sum(
                1
                for e in events
                if isinstance(e, dict) and str(e.get("kind") or e.get("severity") or "").lower() == "freeze"
            )

    hitch_count = data.get("total_hitches", data.get("hitch_count", data.get("hitches_count")))
    if hitch_count is None:
        if hitches:
            hitch_count = len(hitches)
        else:
            hitch_count = sum(
                1
                for e in events
                if isinstance(e, dict) and str(e.get("kind") or e.get("severity") or "").lower() == "hitch"
            )

    burst_count = data.get("total_bursts", data.get("burst_count"))
    if burst_count is None:
        burst_count = sum(
            1
            for e in events
            if isinstance(e, dict) and str(e.get("kind") or e.get("severity") or "").lower() == "low_fps_burst"
        )

    total_events = data.get("total_events", data.get("event_count", data.get("total_count")))
    if total_events is None:
        total_events = max(len(events), int(freeze_count or 0) + int(hitch_count or 0) + int(burst_count or 0))

    max_ms = data.get(
        "max_duration_ms",
        data.get("max_stall_ms", data.get("longest_freeze_ms", data.get("worst_ms"))),
    )
    if max_ms is None:
        # Exclude low_fps_burst sampling windows from max stall duration so a 640 ms..9.6 s burst
        # window is never misreported as a single main-thread stall.
        durs = [
            _f(e.get("duration_ms", e.get("stall_ms", e.get("dt_ms"))))
            for e in (events + freezes + hitches)
            if isinstance(e, dict) and str(e.get("kind") or e.get("severity") or "").lower() != "low_fps_burst"
        ]
        durs_clean = [d for d in durs if d is not None]
        max_ms = max(durs_clean) if durs_clean else None

    raw_hotspots = (
        data.get("top_stacks")
        or data.get("hotspots")
        or data.get("stack_hotspots")
        or data.get("top_frames")
        or data.get("stacks")
        or []
    )
    hotspots: list[dict[str, Any]] = []
    if isinstance(raw_hotspots, list) and raw_hotspots:
        for h in raw_hotspots[:10]:
            if isinstance(h, str):
                hotspots.append({"frame": h, "count": 1, "max_ms": None, "total_ms": None})
            elif isinstance(h, dict):
                frame = (
                    h.get("top_symbol")
                    or h.get("top_frame")
                    or h.get("frame")
                    or h.get("symbol")
                    or h.get("method")
                    or h.get("stack")
                    or "(unknown)"
                )
                if isinstance(frame, list):
                    frame = " <- ".join(str(x) for x in frame[:3])
                hotspots.append(
                    {
                        "frame": str(frame),
                        "count": int(h.get("count", h.get("hits", h.get("samples", 1))) or 0),
                        "max_ms": _f(h.get("max_ms", h.get("max_duration_ms", h.get("duration_ms")))),
                        "total_ms": _f(h.get("total_ms", h.get("total_duration_ms"))),
                    }
                )
    elif events or freezes or hitches:
        counts: Counter[str] = Counter()
        max_by_frame: dict[str, float] = {}
        for e in events + freezes + hitches:
            if not isinstance(e, dict):
                continue
            ev_kind = str(e.get("kind") or e.get("severity") or "").lower()
            d = None if ev_kind == "low_fps_burst" else _f(e.get("duration_ms", e.get("stall_ms", e.get("dt_ms"))))
            for fr, weight in _extract_hang_event_stack_weights(e):
                counts[fr] += max(1, weight)
                if d is not None and d > max_by_frame.get(fr, -1.0):
                    max_by_frame[fr] = d
        for key, cnt in counts.most_common(10):
            hotspots.append({"frame": key, "count": cnt, "max_ms": max_by_frame.get(key), "total_ms": None})

    mod_cpu = data.get("mod_cpu_summary") if isinstance(data.get("mod_cpu_summary"), dict) else None
    if mod_cpu is None and is_standalone_single and events and isinstance(events[0], dict):
        ev_attr = events[0].get("mod_cpu_attribution")
        if isinstance(ev_attr, dict):
            mod_cpu = ev_attr
    mod_cpu_plugins = mod_cpu.get("by_plugin") if isinstance(mod_cpu, dict) and isinstance(mod_cpu.get("by_plugin"), list) else []

    return {
        "enabled": data.get("enabled", True),
        "is_standalone_single": is_standalone_single,
        "freeze_count": int(freeze_count or 0),
        "hitch_count": int(hitch_count or 0),
        "burst_count": int(burst_count or 0),
        "total_events": int(total_events or 0),
        "max_duration_ms": round(float(max_ms), 1) if max_ms is not None else None,
        "hotspots": hotspots[:8],
        "mod_cpu_plugins": mod_cpu_plugins[:10],
    }


def _summarize_session_raids(data: Any) -> list[dict[str, Any]]:
    if isinstance(data, list):
        raw_list = list(data)
    elif isinstance(data, dict):
        raw_list = list(data.get("raids") or data.get("entries") or data.get("ledger") or [])
        cur_raid = data.get("current_raid")
        if isinstance(cur_raid, dict):
            raw_list.append(cur_raid)
    else:
        raw_list = []
    if not isinstance(raw_list, list):
        return []
    out: list[dict[str, Any]] = []
    for idx, item in enumerate(raw_list, start=1):
        if not isinstance(item, dict):
            continue
        raid_num = item.get("raid_index", item.get("raid_number", item.get("raid", item.get("index", idx))))
        map_name = item.get("map") or item.get("location") or item.get("location_id") or "unknown"
        load_sec = _f(item.get("load_sec", item.get("load_time_sec", item.get("raid_load_sec", item.get("load_s")))))
        mono_mb = _f(
            item.get(
                "mono_heap_mb",
                item.get("end_mono_heap_mb", item.get("mono_end_mb", item.get("mono_mb"))),
            )
        )
        priv_mb = _f(
            item.get(
                "process_private_mb",
                item.get("private_ram_mb", item.get("end_private_mb", item.get("private_mb"))),
            )
        )
        ns_vram = _f(
            item.get(
                "non_streaming_vram_mb",
                item.get(
                    "end_non_streaming_mb",
                    item.get("non_streaming_mb", item.get("non_streaming_texture_mb", item.get("vram_non_streaming_mb"))),
                ),
            )
        )
        out.append(
            {
                "raid_num": raid_num,
                "map": str(map_name),
                "load_sec": round(load_sec, 1) if load_sec is not None else None,
                "mono_heap_mb": round(mono_mb, 1) if mono_mb is not None else None,
                "private_ram_mb": round(priv_mb, 1) if priv_mb is not None else None,
                "non_streaming_vram_mb": round(ns_vram, 1) if ns_vram is not None else None,
            }
        )
    return out


def _format_dxgi_vram(dxgi: dict[str, Any] | None) -> str:
    if not isinstance(dxgi, dict) or not dxgi:
        return ""
    usage = _f(dxgi.get("usage_mb", dxgi.get("current_usage_mb", dxgi.get("local_usage_mb"))))
    budget = _f(dxgi.get("budget_mb", dxgi.get("local_budget_mb")))
    shared = _f(dxgi.get("nonlocal_usage_mb", dxgi.get("non_local_usage_mb", dxgi.get("shared_usage_mb"))))
    parts: list[str] = []
    if usage is not None and budget is not None:
        parts.append(f"{usage:.0f}/{budget:.0f} MB")
    elif usage is not None:
        parts.append(f"usage={usage:.0f} MB")
    elif budget is not None:
        parts.append(f"budget={budget:.0f} MB")
    if shared is not None and shared > 0:
        parts.append(f"shared={shared:.0f} MB")
    if not parts:
        compact = ", ".join(f"{k}={v}" for k, v in list(dxgi.items())[:4] if v is not None)
        return compact
    return ", ".join(parts)


def _render_markdown(r: dict[str, Any], manifest: dict[str, Any]) -> str:
    ov = r["overall"]
    ver = r["verdict"]
    cf = r["confounds"]
    lines: list[str] = []

    lines.append(f"# ODT-Telemetry Report: `{r['capture_id']}`")
    lines.append("")
    lines.append("## 1. Executive Verdict")
    is_headless = bool(r.get("is_headless"))
    has_pm_metrics = ov.get("p50_cpu_busy") is not None or ov.get("p50_gpu_busy") is not None
    if is_headless:
        lines.append(
            f"- **Headless Simulation (`Sim ms`)**: **`{_fmt(ov.get('mean_sim_ms'))} ms`** "
            f"(Early+Fixed+Update+PreLate+PostLate; PostLateWait `{_fmt(ov.get('mean_postlate_wait'))} ms`)"
        )
    lines.append(f"- **Bottleneck**: **{ver['classification']}** - {'; '.join(ver['reasons'])}")
    lines.append(
        f"- **Frametime**: **{ov.get('fps_p50', 0):.1f} FPS** (p50 `{_fmt(ov.get('p50_dt'))} ms`, "
        f"mean `{_fmt(ov.get('mean_dt'))} ms`, p95 `{_fmt(ov.get('p95_dt'))} ms`, "
        f"p99 `{_fmt(ov.get('p99_dt'))} ms`, jitter `{_fmt(ov.get('mean_abs_jitter'))} ms`, N=`{ov.get('n', 0)}`)"
    )

    if has_pm_metrics:
        lines.append(
            f"- **PresentMon (p50)**: cpu_busy `{_fmt(ov.get('p50_cpu_busy'))} ms`, "
            f"cpu_wait `{_fmt(ov.get('p50_cpu_wait'))} ms`, gpu_busy `{_fmt(ov.get('p50_gpu_busy'))} ms`, "
            f"gpu_wait `{_fmt(ov.get('p50_gpu_wait'))} ms`, display_lat `{_fmt(ov.get('p50_display_latency'))} ms`, "
            f"dropped `{ov.get('dropped_frames', 0)}`"
        )
    elif not is_headless and ov.get("mean_postlate_wait") is not None:
        lines.append(
            f"- **PostLateWait (Render/GPU Sync Proxy, no PresentMon)**: `{_fmt(ov.get('mean_postlate_wait'))} ms` "
            f"(Sim ms `{_fmt(ov.get('mean_sim_ms'))} ms`; PostLate minus Main/Optic/Other camera submit)"
        )

    if ov.get("stage_update_ms") is not None:
        sim_part = f" | Sim ms `{_fmt(ov.get('mean_sim_ms'))}`" if ov.get("mean_sim_ms") is not None else ""
        plw_part = f" | PostLateWait `{_fmt(ov.get('mean_postlate_wait'))}`" if ov.get("mean_postlate_wait") is not None else ""
        pw_part = f" | PresentWait `{_fmt(ov.get('mean_present_wait_ms'))}`" if ov.get("mean_present_wait_ms") is not None else ""
        rt_part = f" | RenderThread `{_fmt(ov.get('mean_render_thread_ms'))}`" if ov.get("mean_render_thread_ms") is not None else ""
        lines.append(
            f"- **PlayerLoop Stages (mean ms)**: Early `{_fmt(ov.get('stage_early_ms'))}` | "
            f"Fixed `{_fmt(ov.get('stage_fixed_ms'))}` | Update `{_fmt(ov.get('stage_update_ms'))}` | "
            f"PreLate `{_fmt(ov.get('stage_prelate_ms'))}` | PostLate `{_fmt(ov.get('stage_postlate_ms'))}`{sim_part}{plw_part}{pw_part}{rt_part}"
        )
    elif ov.get("mean_render_thread_ms") is not None:
        lines.append(
            f"- **Render Thread (mean ms)**: `{_fmt(ov.get('mean_render_thread_ms'))} ms` "
            f"(MainThread `{_fmt(ov.get('mean_main_thread'))} ms`)"
        )

    gpu_vram_parts: list[str] = []
    if ov.get("peak_vram_local_mb") is not None:
        bud_s = f"/{_fmt(ov.get('mean_vram_budget_mb'), 0)}" if ov.get("mean_vram_budget_mb") is not None else ""
        nl_s = f", NonLocal peak `{_fmt(ov.get('peak_vram_nonlocal_mb'), 0)} MB`" if ov.get("peak_vram_nonlocal_mb") is not None else ""
        gpu_vram_parts.append(f"DXGI Local peak `{_fmt(ov.get('peak_vram_local_mb'), 0)}{bud_s} MB`{nl_s}")
    if ov.get("mean_gpu_util_pct") is not None or ov.get("mean_gpu_clock_mhz") is not None:
        throt_s = ""
        throt_frames = int(ov.get("gpu_throttled_frames") or 0)
        throt_mask = int(ov.get("gpu_throttle_mask_or") or 0)
        if throt_frames > 0 and throt_mask > 0:
            throt_s = f", throttle=`{_format_nvml_throttle_mask(throt_mask)}` ({throt_frames}f)"
        gpu_vram_parts.append(
            f"NVML GPU util `{_fmt(ov.get('mean_gpu_util_pct'), 0)}%`, "
            f"clock `{_fmt(ov.get('mean_gpu_clock_mhz'), 0)} MHz`, "
            f"peak temp `{_fmt(ov.get('peak_gpu_temp_c'), 0)} C`{throt_s}"
        )
    if gpu_vram_parts:
        lines.append(f"- **2 Hz GPU & VRAM**: {' | '.join(gpu_vram_parts)}")

    lines.append(
        f"- **Cameras (mean ms)**: Main `{_fmt(ov.get('mean_main_total'))}` "
        f"(Cull `{_fmt(ov.get('mean_main_cull'))}` / Draw `{_fmt(ov.get('mean_main_draw'))}`) | "
        f"Optic `{_fmt(ov.get('mean_optic_total'))}` "
        f"(Cull `{_fmt(ov.get('mean_optic_cull'))}` / Draw `{_fmt(ov.get('mean_optic_draw'))}`) | "
        f"Other `{_fmt(ov.get('mean_other_cams'))}`"
    )
    lines.append(
        f"- **Render Counters (mean)**: DrawCalls `{_fmt(ov.get('mean_draw_calls'), 0)}` | "
        f"SetPass `{_fmt(ov.get('mean_setpass'), 0)}` | ShadowCasters `{_fmt(ov.get('mean_shadow_casters'), 0)}` | "
        f"Batches `{_fmt(ov.get('mean_batches'), 0)}` | SkinnedMeshes `{_fmt(ov.get('mean_skinned_meshes'), 0)}` | "
        f"BotsAlive `{_fmt(ov.get('bots_alive_mean'), 1)}`"
    )

    lines.append("")
    lines.append("## 2. Confound Checks")
    cloud_notes: list[str] = []
    if cf.get("clouds_intentional_mutation"):
        cloud_notes.append("baselines only; CloudDensity mutated in test")
    if cf.get("sun_shadows_inactive_warn"):
        cloud_notes.append("clouds >= 0.400 - sun shadows disabled by EFT cutoff!")
    cloud_note_s = f" [{' ; '.join(cloud_notes)}]" if cloud_notes else ""

    checks = [
        (
            "Camera Turn (>2°)",
            "WARN" if cf.get("camera_turn_warn") else "PASS",
            f"max `{cf.get('max_cam_turn_deg', 0):.2f}°`",
        ),
        (
            "Cloudiness (cross 0.4 or range >0.05)",
            "WARN" if cf.get("clouds_range_warn") else "PASS",
            f"`{cf.get('cloud_min', 0):.3f}..{cf.get('cloud_max', 0):.3f}` (Δ`{cf.get('cloud_range', 0):.3f}`, crossed_0.4=`{cf.get('clouds_crossed_0_4', False)}`)"
            + cloud_note_s,
        ),
        (
            "Mono GC Collections",
            "WARN" if cf.get("gc_warn") else "PASS",
            f"`{cf.get('gc_frames', 0)}` frames (`{cf.get('gc_gen0_total', 0)}` gen0)",
        ),
        (
            "Bot Count Swing (>2)",
            "WARN" if cf.get("bots_swing_warn") else "PASS",
            f"`{cf.get('bots_min', 0)}..{cf.get('bots_max', 0)}` (Δ`{cf.get('bots_swing', 0)}`)",
        ),
        (
            "ETW Noise Subtracted",
            "WARN" if cf.get("etw_alttab_samples", 0) > 0 else "PASS",
            f"total `{cf.get('etw_noise_samples', 0)}` (AltTab=`{cf.get('etw_alttab_samples', 0)}`, StackWalk=`{cf.get('etw_stackwalk_samples', 0)}`)",
        ),
    ]
    bs = cf.get("baseline_stability")
    if isinstance(bs, dict):
        base_str = ", ".join(f"{b['name']}={b['p50_ms']:.2f}" for b in bs.get("baselines") or [])
        checks.append(
            (
                "Flanking-Baseline Stability",
                "WARN" if bs.get("warn") else "PASS",
                f"spread `{bs.get('spread_ms', 0):.2f} ms` ({bs.get('spread_pct', 0):.1f}%, jitter_ratio `{bs.get('jitter_ratio', 1):.2f}x`): {base_str}",
            )
        )
    tb = cf.get("transient_bursts")
    if isinstance(tb, dict) and (tb.get("warn") or bs is not None):
        if tb.get("warn"):
            burst_desc = "; ".join(
                f"{it['phase_name']}: {it.get('symbol', it.get('kind'))}"
                + (f" ({it['samples']}s {it['thread_role']})" if it.get("samples") else f" (rem={it.get('remaining')})")
                for it in (tb.get("items") or [])[:6]
            )
            checks.append(("Transient Engine Bursts", "WARN", burst_desc))
        else:
            checks.append(("Transient Engine Bursts", "PASS", "none detected"))
    for label, status, detail in checks:
        lines.append(f"- [{status}] **{label}**: {detail}")

    if r["ab_diffs"]:
        lines.append("")
        lines.append("## 3. Interleaved Bracketed A/B Diffs (vs Flanking Baselines)")
        any_scoped = any((_f(p.get("scoped_frac")) or 0.0) >= 0.1 or (_f(p.get("mean_optic")) or 0.0) >= 0.05 for p in (r.get("phases_summary") or []))
        burst_by_phase = (tb.get("by_phase") or {}) if isinstance(tb, dict) else {}

        if r.get("phases_summary"):
            lines.append("### Per-Phase Summary")
            if is_headless:
                lines.append("| Phase | N | Sim ms | p50 | p95 | Jitter | PostLateWait | Main (C/D) | Notes |")
                lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---|")
            elif has_pm_metrics:
                lines.append("| Phase | N | p50 | p95 | Jitter | Sim ms | PostLateWait | CPU Busy | GPU Busy | Main (C/D) | Optic (C/D) | Draws | ShC | Notes |")
                lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|")
            else:
                lines.append("| Phase | N | p50 | p95 | Jitter | Sim ms | PostLateWait | Main (C/D) | Optic (C/D) | Draws | ShC | Notes |")
                lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|")
            for pr in r["phases_summary"]:
                pidx = pr.get("phase_idx")
                pname = str(pr.get("phase_name") or f"Phase_{pidx}")
                notes: list[str] = []
                if int(pr.get("is_baseline") or 0) == 1:
                    notes.append("BASE")
                for bn in burst_by_phase.get(str(pidx), []):
                    notes.append(f"BURST:{bn}")
                mc = _fmt(pr.get("mean_main_cull"))
                md = _fmt(pr.get("mean_main_draw"))
                oc = _fmt(pr.get("mean_optic_cull")) if pr.get("mean_optic_cull") is not None else _fmt(pr.get("mean_optic"))
                od = _fmt(pr.get("mean_optic_draw")) if pr.get("mean_optic_draw") is not None else "-"
                optic_cell = f"{oc}/{od}" if od != "-" else oc
                sim_s = _fmt(pr.get("mean_sim_ms"))
                plw_s = _fmt(pr.get("mean_postlate_wait"))
                if is_headless:
                    lines.append(
                        f"| `{pname}` | {int(pr.get('n') or 0)} | {sim_s} ms | {_fmt(pr.get('p50_dt'))} ms | "
                        f"{_fmt(pr.get('p95_dt'))} ms | {_fmt(pr.get('mean_abs_jitter'))} ms | "
                        f"{plw_s} ms | {mc}/{md} | {', '.join(notes) or '-'} |"
                    )
                elif has_pm_metrics:
                    lines.append(
                        f"| `{pname}` | {int(pr.get('n') or 0)} | {_fmt(pr.get('p50_dt'))} ms | "
                        f"{_fmt(pr.get('p95_dt'))} ms | {_fmt(pr.get('mean_abs_jitter'))} ms | "
                        f"{sim_s} | {plw_s} | {_fmt(pr.get('p50_cpu_busy'))} | {_fmt(pr.get('p50_gpu_busy'))} | "
                        f"{mc}/{md} | {optic_cell} | {_fmt(pr.get('mean_draw_calls'), 0)} | "
                        f"{_fmt(pr.get('mean_shadow_casters'), 0)} | {', '.join(notes) or '-'} |"
                    )
                else:
                    lines.append(
                        f"| `{pname}` | {int(pr.get('n') or 0)} | {_fmt(pr.get('p50_dt'))} ms | "
                        f"{_fmt(pr.get('p95_dt'))} ms | {_fmt(pr.get('mean_abs_jitter'))} ms | "
                        f"{sim_s} | {plw_s} | {mc}/{md} | {optic_cell} | {_fmt(pr.get('mean_draw_calls'), 0)} | "
                        f"{_fmt(pr.get('mean_shadow_casters'), 0)} | {', '.join(notes) or '-'} |"
                    )
            lines.append("")

        lines.append("### Flanking-Baseline Diffs")
        if any_scoped:
            lines.append("| Phase | Flanks | Test p50 | Δmedian (95% CI) | Δp95 | Δjitter (ratio) | ΔCPU | ΔMain | ΔOptic | ΔGPU | ΔShadowC | ΔDrawC | ΔSetPass | Flag |")
            lines.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|")
        else:
            lines.append("| Phase | Flanks | Test p50 | Δmedian (95% CI) | Δp95 | Δjitter (ratio) | ΔCPU | ΔDraw | ΔGPU | ΔShadowC | ΔDrawC | ΔSetPass | Flag |")
            lines.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|")
        for d in r["ab_diffs"]:
            flanks_str = "+".join(d["flanking_baselines"])
            flag_list = list(d.get("flags") or [])
            if not flag_list and d.get("sawtooth_jitter_warn"):
                flag_list.append("SAWTOOTH_JITTER")
            flag = ",".join(flag_list) if flag_list else "ok"
            if any_scoped:
                lines.append(
                    f"| `{d['name']}` | {flanks_str} | {d['test_p50_ms']:.2f} ms | "
                    f"{d['delta_median_ms']:+.2f} ms [{d['ci95_lo_ms']:+.2f}, {d['ci95_hi_ms']:+.2f}] | "
                    f"{d['delta_p95_ms']:+.2f} ms | {d['delta_jitter_ms']:+.2f} ms ({d['jitter_ratio']:.2f}x) | "
                    f"{_fmt_signed(d.get('delta_cpu_busy_ms'))} | {_fmt_signed(d.get('delta_main_total_ms'))} | "
                    f"{_fmt_signed(d.get('delta_optic_total_ms'))} | {_fmt_signed(d['delta_gpu_ms'])} | "
                    f"{_fmt_signed(d['delta_shadow_casters'], 0)} | {_fmt_signed(d['delta_draw_calls'], 0)} | "
                    f"{_fmt_signed(d.get('delta_setpass'), 0)} | {flag} |"
                )
            else:
                lines.append(
                    f"| `{d['name']}` | {flanks_str} | {d['test_p50_ms']:.2f} ms | "
                    f"{d['delta_median_ms']:+.2f} ms [{d['ci95_lo_ms']:+.2f}, {d['ci95_hi_ms']:+.2f}] | "
                    f"{d['delta_p95_ms']:+.2f} ms | {d['delta_jitter_ms']:+.2f} ms ({d['jitter_ratio']:.2f}x) | "
                    f"{_fmt_signed(d.get('delta_cpu_busy_ms'))} | {_fmt_signed(d.get('delta_main_draw_ms'))} | "
                    f"{_fmt_signed(d['delta_gpu_ms'])} | {_fmt_signed(d['delta_shadow_casters'], 0)} | "
                    f"{_fmt_signed(d['delta_draw_calls'], 0)} | {_fmt_signed(d.get('delta_setpass'), 0)} | {flag} |"
                )

    if r.get("scoped_split"):
        sp = r["scoped_split"]
        u = sp["unscoped"]
        sc = sp["scoped"]
        lines.append("")
        lines.append("## 3b. Scoped vs. Unscoped Split")
        lines.append("| State | N | p50 (FPS) | p95 | Jitter | Main (C/D) | Optic (C/D) | Stages (Upd/PreL/PostL) | Draws | SetPass | ShC |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
        for lbl, row in (("Unscoped (`0`)", u), ("Scoped (`1`)", sc)):
            lines.append(
                f"| {lbl} | {int(row.get('n') or 0)} | {_fmt(row.get('p50_dt'))} ms ({row.get('fps_p50', 0):.1f}) | "
                f"{_fmt(row.get('p95_dt'))} ms | {_fmt(row.get('jitter_ms'))} ms | "
                f"{_fmt(row.get('main_cull_ms'))}/{_fmt(row.get('main_draw_ms'))} | "
                f"{_fmt(row.get('optic_cull_ms'))}/{_fmt(row.get('optic_draw_ms'))} | "
                f"{_fmt(row.get('stage_update_ms'))}/{_fmt(row.get('stage_prelate_ms'))}/{_fmt(row.get('stage_postlate_ms'))} | "
                f"{_fmt(row.get('draw_calls'), 0)} | {_fmt(row.get('setpass'), 0)} | {_fmt(row.get('shadow_casters'), 0)} |"
            )
        dp50 = (_f(sc.get("p50_dt")) or 0.0) - (_f(u.get("p50_dt")) or 0.0)
        dp95 = (_f(sc.get("p95_dt")) or 0.0) - (_f(u.get("p95_dt")) or 0.0)
        ddc = (_f(sc.get("draw_calls")) or 0.0) - (_f(u.get("draw_calls")) or 0.0)
        dsp = (_f(sc.get("setpass")) or 0.0) - (_f(u.get("setpass")) or 0.0)
        dsc = (_f(sc.get("shadow_casters")) or 0.0) - (_f(u.get("shadow_casters")) or 0.0)
        lines.append(
            f"- **Scoped Δ**: `{dp50:+.2f} ms` p50 (`{dp95:+.2f} ms` p95, `{ddc:+.0f}` draws, `{dsp:+.0f}` SetPass, `{dsc:+.0f}` ShadowCasters); "
            f"**ADS transitions (`0→1`)**: `{sp['transitions_0_to_1']}` (p95 `{_fmt(sp.get('transition_p95_ms'))} ms`, max `{_fmt(sp.get('transition_max_ms'))} ms`)"
        )

    if r["bot_scaling_ols"]:
        ols = r["bot_scaling_ols"]
        lines.append("")
        lines.append("## 4. Bot-Scaling OLS Regression")
        lines.append(
            f"- **Model**: `dt_ms ~ intercept + β_i * x_i` (N=`{ols['n']}`, bots `{ols['bots_alive_min']}..{ols['bots_alive_max']}`, "
            f"**R²=`{ols['r2']:.4f}`**, RMSE=`{ols['rmse_ms']:.3f} ms`, univariate=`{ols['univariate_ms_per_bot']:+.4f} ms/bot`)"
        )
        coef_parts = [f"`{k}={v:+.4f}`" for k, v in ols["coefficients"].items()]
        lines.append(f"- **Coefficients**: {', '.join(coef_parts)}")
        if ols["dropped_collinear_or_constant"]:
            lines.append(f"- **Dropped (constant/collinear)**: `{', '.join(ols['dropped_collinear_or_constant'])}`")

    if r["etw_hotspots"] or r["etw_butterfly_summary"]:
        lines.append("")
        lines.append("## 5. Unified Native + Mono JIT CPU Hotspots (Noise Excluded)")
        for role in ("Main", "Render", "JobWorker", "Other"):
            rows = r["etw_hotspots"].get(role) or []
            if not rows:
                continue
            lines.append(f"### {role} Thread (Top {len(rows)})")
            lines.append("| # | Kind | Module | Symbol | Samples | % Role |")
            lines.append("|---:|---|---|---|---:|---:|")
            for idx, row in enumerate(rows[:20], start=1):
                mod_name = str(row.get("module") or "")
                if int(row.get("is_jit") or 0) == 1:
                    kind = "JIT"
                elif mod_name == "NativeCave":
                    kind = "Cave"
                elif mod_name == "DynamicCode":
                    kind = "DynCode"
                else:
                    kind = "Native"
                sym = str(row.get("symbol") or "").replace("|", "\\|")
                if len(sym) > 78:
                    sym = sym[:75] + "..."
                lines.append(
                    f"| {idx} | {kind} | `{row.get('module')}` | `{sym}` | {row.get('samples')} | {float(row.get('pct_role') or 0):.2f}% |"
                )

        if r["etw_phase_deltas"]:
            lines.append("")
            lines.append("### A/B ETW Phase Deltas")
            for pd in r["etw_phase_deltas"]:
                top_str = ", ".join(
                    f"[{m['thread_role']}] `{m['symbol']}` ({m['delta_samples']:+.0f}s, {m['delta_pct']:+.1f}%)"
                    for m in pd["movers"][:5]
                )
                lines.append(f"- **`{pd['phase']}`**: {top_str}")

        if r["etw_butterfly_summary"]:
            bf = r["etw_butterfly_summary"]
            lines.append("")
            lines.append(
                f"### Butterfly Caller Verification (total=`{bf['total_hits']}`, "
                f"noise=`{bf['noise_hits']}`, steady=`{bf['steady_hits']}`)"
            )
            bf_rows = bf.get("top_exclusive") or bf.get("top_inclusive") or []
            for f in bf_rows[:8]:
                caller = f" <- `{f['top_caller']}`" if f.get("top_caller") else ""
                lines.append(f"- `{f['name']}`: excl `{f['excl_hits']}`, incl `{f['uni_hits']}`{caller}")

    if r["domains"]:
        lines.append("")
        lines.append("## 6. Domain & Forensic Highlights")
        doms = r["domains"]
        if "shadows" in doms:
            s = doms["shadows"]
            extra = ""
            if s.get("distant_shadow_rem") is not None:
                extra += f", ds_rem=`{s.get('distant_shadow_rem')}`"
            if s.get("inactive_default_mask_lights"):
                extra += f", inactive_mask_-1_lights=`{s.get('inactive_default_mask_lights')}`"
            lines.append(
                f"- **Shadows**: sun=`{s.get('sun_shadows')}`, cascades=`{s.get('cascades')}`, "
                f"dist=`{s.get('shadow_distance')}`, casters=`{s.get('total_casters')}`{extra}"
            )
        if "bots" in doms:
            b = doms["bots"]
            lines.append(
                f"- **Bots**: count=`{b.get('count')}`, combat=`{b.get('combat')}`, "
                f"max=`{b.get('max_bots')}`, brains=`{b.get('top_brains')}`"
            )
        if "harmony" in doms:
            h = doms["harmony"]
            lines.append(
                f"- **Harmony Audit**: patched=`{h.get('total_patched_methods')}`, "
                f"collisions=`{h.get('collisions_count')}`, gshared=`{h.get('gshared_count')}`, "
                f"inline_suspects=`{h.get('inline_suspects_count')}`"
            )
        if "leaks" in doms:
            lk = doms["leaks"]
            lines.append(
                f"- **Post-Raid Leaks**: static_holders=`{lk.get('leak_count')}`, "
                f"tracked=`{lk.get('tracked_count')}`, surviving=`{lk.get('surviving_total')}`"
            )
        if "errors" in doms:
            er = doms["errors"]
            lines.append(
                f"- **Errors & Watchdogs**: unique=`{er.get('unique_errors')}`, total=`{er.get('total_count')}`, "
                f"gc_flips=`{er.get('gc_mode_flips')}`, playerloop_replacements=`{er.get('player_loop_replacements')}`"
            )
        if "ui" in doms:
            ui = doms["ui"]
            mod_c = ui.get("mod_ui_canvases") or []
            mod_c_s = f", mod_canvases=`{len(mod_c)}`" if mod_c else ""
            lines.append(
                f"- **UI Rebuilds**: canvases=`{ui.get('root_canvas_count')}`, "
                f"mark_layout=`{ui.get('rebuild_calls')}`, redundant_rect_pct=`{ui.get('redundant_rect_pct')}`{mod_c_s}"
            )
        if "culling" in doms:
            cu = doms["culling"]
            cu_anoms = cu.get("anomalies") or []
            lines.append(
                f"- **Culling & LOD**: perfect_culling=`{cu.get('perfect_culling_active')}`, "
                f"lod_groups=`{cu.get('lod_group_count')}`, anomalies=`{', '.join(cu_anoms) if cu_anoms else 'none'}`"
            )
        if "memory" in doms:
            mm = doms["memory"]
            mm_anoms = mm.get("anomalies") or []
            nl_part = f", dxgi_nonlocal=`{_fmt(mm.get('dxgi_nonlocal_mb'), 0)} MB`" if mm.get("dxgi_nonlocal_mb") is not None else ""
            lines.append(
                f"- **Memory & GC**: gc_mode=`{mm.get('gc_mode')}`, asset_bundles=`{mm.get('asset_bundle_count')}`{nl_part}, "
                f"anomalies=`{', '.join(mm_anoms) if mm_anoms else 'none'}`"
            )
        if "mipstreaming" in doms:
            ms = doms["mipstreaming"]
            parts = [
                f"streaming=`{ms.get('streaming_active')}`",
                f"tex=`{_fmt(ms.get('current_texture_mb'), 0)} MB`",
                f"non_stream=`{_fmt(ms.get('non_streaming_mb'), 0)} MB`",
                f"budget=`{_fmt(ms.get('budget_mb'), 0)} MB`",
                f"headroom=`{_fmt(ms.get('streaming_headroom_mb'), 0)} MB`",
            ]
            if ms.get("estimated_total_gpu_mb") is not None:
                parts.append(f"est_total_gpu=`{_fmt(ms.get('estimated_total_gpu_mb'), 0)} MB`")
            dxgi_s = _format_dxgi_vram(ms.get("dxgi_vram"))
            if dxgi_s:
                parts.append(f"dxgi_vram=`{dxgi_s}`")
            anoms = ms.get("anomalies") or []
            parts.append(f"anomalies=`{', '.join(anoms) if anoms else 'none'}`")
            lines.append(f"- **MipStreaming & VRAM**: {', '.join(parts)}")
        if "probes" in doms:
            for pr in doms["probes"]:
                top_m = ", ".join(
                    f"`{m['label']}` ({m['incl_ms_f']} ms/f, {m['calls_f']} calls/f)"
                    for m in pr["top_methods"][:4]
                )
                lines.append(f"- **Probe `{pr['name']}`** ({pr['frames']}f): {top_m}")
        if "events" in doms:
            ev_s = ", ".join(f"{k}={v}" for k, v in list(doms["events"].items())[:8])
            lines.append(f"- **Events**: {ev_s}")
        if "harvest" in doms:
            hv = doms["harvest"]
            lines.append(
                f"- **Harvested Logs**: BepInEx_err=`{hv.get('bepinex_errors')}`, "
                f"app_GC=`{hv.get('app_gc_events')}`, dumps=`{hv.get('crash_dumps')}`, "
                f"ev1000=`{hv.get('event_1000')}`, RaidReview=`{hv.get('raid_review_found')}`, "
                f"ModProfiler=`{hv.get('modprofiler_found')}`"
            )
        if "hangs" in doms:
            hg = doms["hangs"]
            lines.append("")
            lines.append("### Freeze & Hitch Watchdog")
            max_part = f", max_stall=`{hg['max_duration_ms']:.1f} ms`" if hg.get("max_duration_ms") is not None else ""
            burst_part = f", low_fps_bursts=`{hg.get('burst_count', 0)}`" if hg.get("burst_count") else ""
            lines.append(
                f"- **Counts**: freezes=`{hg.get('freeze_count', 0)}`, hitches=`{hg.get('hitch_count', 0)}`{burst_part}, "
                f"total_events=`{hg.get('total_events', 0)}`{max_part}"
            )
            hotspots = hg.get("hotspots") or []
            if hotspots:
                lines.append("| # | Stack Hotspot | Count | Max ms |")
                lines.append("|---:|---|---:|---:|")
                for idx, hs in enumerate(hotspots[:6], start=1):
                    fr = str(hs.get("frame") or "").replace("|", "\\|")
                    if len(fr) > 90:
                        fr = fr[:87] + "..."
                    lines.append(
                        f"| {idx} | `{fr}` | {int(hs.get('count') or 0)} | {_fmt(hs.get('max_ms'), 1)} |"
                    )
            mod_cpu_plugins = hg.get("mod_cpu_plugins") or []
            if mod_cpu_plugins:
                lines.append("")
                lines.append("Per-Mod Sampled CPU Attribution:")
                for mp in mod_cpu_plugins[:6]:
                    lines.append(
                        f"- **{mp.get('name') or mp.get('guid')}** (`{mp.get('guid')}`): "
                        f"Main incl `{_fmt(mp.get('main_inclusive_pct'), 1)}%` (self `{_fmt(mp.get('main_self_pct'), 1)}%`), "
                        f"Worker incl `{_fmt(mp.get('worker_inclusive_pct'), 1)}%`"
                    )
        if "session_raids" in doms and len(doms["session_raids"]) >= 1:
            lines.append("")
            lines.append("### Session Raid Progression")
            lines.append("| Raid # | Map | Load (s) | Mono Heap (MB) | Private RAM (MB) | Non-Streaming VRAM (MB) |")
            lines.append("|---:|---|---:|---:|---:|---:|")
            for sr in doms["session_raids"]:
                lines.append(
                    f"| {sr.get('raid_num')} | `{sr.get('map')}` | {_fmt(sr.get('load_sec'), 1)} | "
                    f"{_fmt(sr.get('mono_heap_mb'), 1)} | {_fmt(sr.get('private_ram_mb'), 1)} | "
                    f"{_fmt(sr.get('non_streaming_vram_mb'), 1)} |"
                )

    lines.append("")
    return "\n".join(lines)


def _load_json(path: Path) -> Any:
    if not path.is_file():
        return None
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except Exception:
        return None


def _f(val: Any) -> float | None:
    if val is None:
        return None
    try:
        v = float(val)
        return None if math.isnan(v) else v
    except (TypeError, ValueError):
        return None


def _fmt(val: Any, digits: int = 2) -> str:
    v = _f(val)
    if v is None:
        return "n/a"
    return f"{v:.{digits}f}"


def _fmt_signed(val: Any, digits: int = 2) -> str:
    v = _f(val)
    if v is None:
        return "n/a"
    return f"{v:+.{digits}f}"
