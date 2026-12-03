"""Cross-capture comparison (frametime, PlayerLoop stages, cameras, counters, and ETW movers)."""

from __future__ import annotations

import math
from pathlib import Path
from typing import Any, Sequence

from .bundle import build_bundle, query_duckdb_json


def _ensure_bundle(capture_dir: Path) -> Path:
    cap = Path(capture_dir).resolve()
    db_path = cap / "capture.duckdb"
    if not db_path.is_file():
        build_bundle(cap)
    return db_path


def _phase_filter_sql(phases: Sequence[int] | None, *, column: str = "phase_idx") -> str:
    if not phases:
        return ""
    vals = ", ".join(str(int(p)) for p in phases)
    return f" AND {column} IN ({vals})"


def _query_slice_metrics(db_path: Path, phases: Sequence[int] | None) -> dict[str, Any]:
    filt = _phase_filter_sql(phases)
    rows = query_duckdb_json(
        db_path,
        f"""
        WITH m AS (
            SELECT
                *,
                ABS(dt_ms - LAG(dt_ms) OVER (PARTITION BY phase_idx ORDER BY frame, qpc_ticks)) AS abs_dt_delta
            FROM v_frames_gpu
            WHERE is_settle = 0{filt}
        )
        SELECT
            COUNT(*)::BIGINT AS n,
            AVG(dt_ms) AS mean_dt,
            QUANTILE_CONT(dt_ms, 0.50) AS p50_dt,
            QUANTILE_CONT(dt_ms, 0.95) AS p95_dt,
            QUANTILE_CONT(dt_ms, 0.99) AS p99_dt,
            AVG(abs_dt_delta) AS jitter_ms,
            QUANTILE_CONT(cpu_busy_ms, 0.50) AS p50_cpu_busy,
            QUANTILE_CONT(gpu_busy_ms, 0.50) AS p50_gpu_busy,
            AVG(main_total_ms) AS main_total_ms,
            AVG(main_cull_ms) AS main_cull_ms,
            AVG(main_draw_ms) AS main_draw_ms,
            AVG(optic_total_ms) AS optic_total_ms,
            AVG(optic_cull_ms) AS optic_cull_ms,
            AVG(optic_draw_ms) AS optic_draw_ms,
            AVG(other_cams_ms) AS other_cams_ms,
            AVG(CASE WHEN stage_early_ms >= 0 THEN stage_early_ms END) AS stage_early_ms,
            AVG(CASE WHEN stage_fixed_ms >= 0 THEN stage_fixed_ms END) AS stage_fixed_ms,
            AVG(CASE WHEN stage_update_ms >= 0 THEN stage_update_ms END) AS stage_update_ms,
            AVG(CASE WHEN stage_prelate_ms >= 0 THEN stage_prelate_ms END) AS stage_prelate_ms,
            AVG(CASE WHEN stage_postlate_ms >= 0 THEN stage_postlate_ms END) AS stage_postlate_ms,
            AVG(CASE WHEN draw_calls >= 0 THEN draw_calls END) AS draw_calls,
            AVG(CASE WHEN setpass >= 0 THEN setpass END) AS setpass,
            AVG(CASE WHEN shadow_casters >= 0 THEN shadow_casters END) AS shadow_casters,
            AVG(CASE WHEN skinned_meshes >= 0 THEN skinned_meshes END) AS skinned_meshes,
            AVG(is_scoped) AS scoped_frac,
            MIN(clouds) AS cloud_min,
            MAX(clouds) AS cloud_max
        FROM m;
        """,
    )
    row = rows[0] if rows else {}
    p50 = _f(row.get("p50_dt"))
    row["fps_p50"] = round(1000.0 / p50, 1) if p50 and p50 > 0.01 else 0.0
    return row


def _query_slice_etw(db_path: Path, phases: Sequence[int] | None) -> dict[tuple[str, str, str], int]:
    filt = _phase_filter_sql(phases)
    rows = query_duckdb_json(
        db_path,
        f"""
        SELECT thread_role, module, symbol, SUM(samples)::BIGINT AS samples
        FROM v_etw_hotspots
        WHERE thread_role IN ('Main', 'Render', 'JobWorker'){filt}
        GROUP BY thread_role, module, symbol;
        """,
    )
    out: dict[tuple[str, str, str], int] = {}
    for r in rows:
        key = (str(r["thread_role"]), str(r["module"]), str(r["symbol"]))
        out[key] = int(r.get("samples") or 0)
    return out


def compare_captures(
    cap_a: Path,
    cap_b: Path,
    *,
    phases_a: Sequence[int] | None = None,
    phases_b: Sequence[int] | None = None,
    top_n: int = 12,
) -> dict[str, Any]:
    """Compare frametime, PlayerLoop stages, cameras, render counters, and ETW movers across two captures."""
    dir_a = Path(cap_a).resolve()
    dir_b = Path(cap_b).resolve()
    db_a = _ensure_bundle(dir_a)
    db_b = _ensure_bundle(dir_b)

    met_a = _query_slice_metrics(db_a, phases_a)
    met_b = _query_slice_metrics(db_b, phases_b)

    n_a = int(met_a.get("n") or 0)
    n_b = int(met_b.get("n") or 0)

    etw_a = _query_slice_etw(db_a, phases_a)
    etw_b = _query_slice_etw(db_b, phases_b)

    role_tot_a: dict[str, int] = {}
    role_tot_b: dict[str, int] = {}
    for (role, _m, _s), cnt in etw_a.items():
        role_tot_a[role] = role_tot_a.get(role, 0) + cnt
    for (role, _m, _s), cnt in etw_b.items():
        role_tot_b[role] = role_tot_b.get(role, 0) + cnt

    etw_movers: dict[str, list[dict[str, Any]]] = {}
    if etw_a or etw_b:
        for role in ("Main", "Render", "JobWorker"):
            keys = {k for k in etw_a if k[0] == role} | {k for k in etw_b if k[0] == role}
            ta = role_tot_a.get(role, 0)
            tb = role_tot_b.get(role, 0)
            movers: list[dict[str, Any]] = []
            for key in keys:
                sa = etw_a.get(key, 0)
                sb = etw_b.get(key, 0)
                if sa < 10 and sb < 10:
                    continue
                pa = (100.0 * sa / ta) if ta > 0 else 0.0
                pb = (100.0 * sb / tb) if tb > 0 else 0.0
                spkf_a = (1000.0 * sa / n_a) if n_a > 0 else 0.0
                spkf_b = (1000.0 * sb / n_b) if n_b > 0 else 0.0
                movers.append(
                    {
                        "thread_role": role,
                        "module": key[1],
                        "symbol": key[2],
                        "samples_a": sa,
                        "samples_b": sb,
                        "pct_a": round(pa, 2),
                        "pct_b": round(pb, 2),
                        "delta_pct": round(pb - pa, 2),
                        "spkf_a": round(spkf_a, 1),
                        "spkf_b": round(spkf_b, 1),
                        "delta_spkf": round(spkf_b - spkf_a, 1),
                    }
                )
            movers.sort(key=lambda m: (abs(m["delta_spkf"]), abs(m["delta_pct"])), reverse=True)
            if movers:
                etw_movers[role] = movers[: max(1, int(top_n))]

    metric_rows: list[dict[str, Any]] = []
    specs = [
        ("p50 dt (ms)", "p50_dt", 2),
        ("p50 FPS", "fps_p50", 1),
        ("p95 dt (ms)", "p95_dt", 2),
        ("Jitter (ms)", "jitter_ms", 2),
        ("PresentMon CPU Busy (ms)", "p50_cpu_busy", 2),
        ("PresentMon GPU Busy (ms)", "p50_gpu_busy", 2),
        ("Main Camera Total (ms)", "main_total_ms", 2),
        ("  Main Cull (ms)", "main_cull_ms", 2),
        ("  Main Draw (ms)", "main_draw_ms", 2),
        ("Optic Camera Total (ms)", "optic_total_ms", 2),
        ("  Optic Cull (ms)", "optic_cull_ms", 2),
        ("  Optic Draw (ms)", "optic_draw_ms", 2),
        ("Other Cameras (ms)", "other_cams_ms", 2),
        ("Stage Early (ms)", "stage_early_ms", 2),
        ("Stage Fixed (ms)", "stage_fixed_ms", 2),
        ("Stage Update (ms)", "stage_update_ms", 2),
        ("Stage PreLate (ms)", "stage_prelate_ms", 2),
        ("Stage PostLate (ms)", "stage_postlate_ms", 2),
        ("Draw Calls", "draw_calls", 0),
        ("SetPass Calls", "setpass", 0),
        ("Shadow Casters", "shadow_casters", 0),
        ("Skinned Meshes", "skinned_meshes", 0),
    ]
    for label, key, digits in specs:
        va = _f(met_a.get(key))
        vb = _f(met_b.get(key))
        if va is None and vb is None:
            continue
        delta = (vb - va) if (va is not None and vb is not None) else None
        metric_rows.append(
            {
                "label": label,
                "key": key,
                "a": round(va, digits) if va is not None else None,
                "b": round(vb, digits) if vb is not None else None,
                "delta": round(delta, digits) if delta is not None else None,
                "digits": digits,
            }
        )

    data: dict[str, Any] = {
        "capture_a": {"id": dir_a.name, "dir": str(dir_a), "phases": list(phases_a) if phases_a else None, "n": n_a, "metrics": met_a},
        "capture_b": {"id": dir_b.name, "dir": str(dir_b), "phases": list(phases_b) if phases_b else None, "n": n_b, "metrics": met_b},
        "metric_diffs": metric_rows,
        "etw_movers": etw_movers,
    }
    data["markdown"] = _render_compare_markdown(data)
    return data


def _render_compare_markdown(data: dict[str, Any]) -> str:
    a = data["capture_a"]
    b = data["capture_b"]
    pa = f" (phases={a['phases']})" if a["phases"] else ""
    pb = f" (phases={b['phases']})" if b["phases"] else ""
    lines = [
        f"# ODT-Telemetry Compare: `{a['id']}` vs `{b['id']}`",
        "",
        f"- **A**: `{a['id']}`{pa} (N=`{a['n']}`, scoped=`{_fmt_pct(a['metrics'].get('scoped_frac'))}`, clouds=`{_fmt(a['metrics'].get('cloud_min'), 3)}..{_fmt(a['metrics'].get('cloud_max'), 3)}`)",
        f"- **B**: `{b['id']}`{pb} (N=`{b['n']}`, scoped=`{_fmt_pct(b['metrics'].get('scoped_frac'))}`, clouds=`{_fmt(b['metrics'].get('cloud_min'), 3)}..{_fmt(b['metrics'].get('cloud_max'), 3)}`)",
        "",
        "## Frametime, Stages, Cameras & Counters",
        "| Metric | A | B | Δ (B − A) |",
        "|---|---:|---:|---:|",
    ]
    for r in data["metric_diffs"]:
        d = r["digits"]
        lines.append(
            f"| {r['label']} | {_fmt(r['a'], d)} | {_fmt(r['b'], d)} | {_fmt_signed(r['delta'], d)} |"
        )

    if data["etw_movers"]:
        lines.append("")
        lines.append("## ETW Top Movers (Samples / 1k Frames & % Role)")
        for role in ("Main", "Render", "JobWorker"):
            movers = data["etw_movers"].get(role) or []
            if not movers:
                continue
            lines.append(f"### {role} Thread")
            lines.append("| Module | Symbol | A (s/1kf, %) | B (s/1kf, %) | Δ s/1kf | Δ %Role |")
            lines.append("|---|---|---:|---:|---:|---:|")
            for m in movers:
                sym = str(m["symbol"]).replace("|", "\\|")
                if len(sym) > 74:
                    sym = sym[:71] + "..."
                lines.append(
                    f"| `{m['module']}` | `{sym}` | {m['spkf_a']:.1f} ({m['pct_a']:.2f}%) | "
                    f"{m['spkf_b']:.1f} ({m['pct_b']:.2f}%) | {m['delta_spkf']:+.1f} | {m['delta_pct']:+.2f}% |"
                )

    lines.append("")
    return "\n".join(lines)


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
    return "n/a" if v is None else f"{v:.{digits}f}"


def _fmt_signed(val: Any, digits: int = 2) -> str:
    v = _f(val)
    return "n/a" if v is None else f"{v:+.{digits}f}"


def _fmt_pct(val: Any) -> str:
    v = _f(val)
    return "n/a" if v is None else f"{100.0 * v:.0f}%"
