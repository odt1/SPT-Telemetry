"""DuckDB 2.0+ bundle builder: CSV -> Parquet, ASOF JOIN views, and manifest generation."""

from __future__ import annotations

import csv
import json
import math
import subprocess
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from . import find_duckdb_exe, get_qpc_frequency
from .presentmon import normalize_presentmon_csv

_CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

# Explicit 66-column schema matching Client/Core/RingRecorder.cs verbatim so 0-row
# header-only frames.csv never fails DuckDB type inference with Binder Error.
_FRAMES_COLS = [
    ("qpc_ticks", "BIGINT"),
    ("frame", "INTEGER"),
    ("time_s", "DOUBLE"),
    ("phase_idx", "INTEGER"),
    ("is_settle", "INTEGER"),
    ("dt_ms", "DOUBLE"),
    ("main_thread_ms", "DOUBLE"),
    ("draw_calls", "INTEGER"),
    ("setpass", "INTEGER"),
    ("shadow_casters", "INTEGER"),
    ("batches", "INTEGER"),
    ("skinned_meshes", "INTEGER"),
    ("cam_count", "INTEGER"),
    ("main_total_ms", "DOUBLE"),
    ("main_cull_ms", "DOUBLE"),
    ("main_draw_ms", "DOUBLE"),
    ("optic_total_ms", "DOUBLE"),
    ("optic_cull_ms", "DOUBLE"),
    ("optic_draw_ms", "DOUBLE"),
    ("other_cams_ms", "DOUBLE"),
    ("stage_early_ms", "DOUBLE"),
    ("stage_fixed_ms", "DOUBLE"),
    ("stage_update_ms", "DOUBLE"),
    ("stage_prelate_ms", "DOUBLE"),
    ("stage_postlate_ms", "DOUBLE"),
    ("gc_gen0_delta", "INTEGER"),
    ("mono_heap_mb", "DOUBLE"),
    ("gc_mode", "INTEGER"),
    ("is_scoped", "INTEGER"),
    ("cam_turn_deg", "DOUBLE"),
    ("pos_x", "DOUBLE"),
    ("pos_y", "DOUBLE"),
    ("pos_z", "DOUBLE"),
    ("yaw", "DOUBLE"),
    ("pitch", "DOUBLE"),
    ("sun_alt", "DOUBLE"),
    ("clouds", "DOUBLE"),
    ("fog", "DOUBLE"),
    ("rain", "DOUBLE"),
    ("sun_intensity", "DOUBLE"),
    ("sun_shadows", "INTEGER"),
    ("shadow_cascades", "INTEGER"),
    ("shadow_dist", "DOUBLE"),
    ("lod_bias", "DOUBLE"),
    ("indoor", "INTEGER"),
    ("bots_alive", "INTEGER"),
    ("bots_active", "INTEGER"),
    ("bots_combat", "INTEGER"),
    ("bots_visible", "INTEGER"),
    ("bots_30m", "INTEGER"),
    ("bots_80m", "INTEGER"),
    ("bots_loading", "INTEGER"),
    ("bots_delayed", "INTEGER"),
    ("ragdolls_active", "INTEGER"),
    ("animators_active", "INTEGER"),
    ("smoothie_lod_skipped", "INTEGER"),
    ("distant_shadow_rem", "INTEGER"),
    ("render_thread_ms", "DOUBLE"),
    ("stage_present_wait_ms", "DOUBLE"),
    ("vram_local_mb", "DOUBLE"),
    ("vram_nonlocal_mb", "DOUBLE"),
    ("vram_budget_mb", "DOUBLE"),
    ("gpu_util_pct", "INTEGER"),
    ("gpu_clock_mhz", "INTEGER"),
    ("gpu_temp_c", "INTEGER"),
    ("gpu_throttle_mask", "UBIGINT"),
]

FRAMES_SCHEMA_COLS = len(_FRAMES_COLS)
_FRAMES_COL_MAP = dict(_FRAMES_COLS)
_FRAMES_MISSING_DEFAULTS = {
    "distant_shadow_rem": "CAST(-1 AS INTEGER)",
    "smoothie_lod_skipped": "CAST(0 AS INTEGER)",
    "render_thread_ms": "CAST(-1.0 AS DOUBLE)",
    "stage_present_wait_ms": "CAST(-1.0 AS DOUBLE)",
    "vram_local_mb": "CAST(-1.0 AS DOUBLE)",
    "vram_nonlocal_mb": "CAST(-1.0 AS DOUBLE)",
    "vram_budget_mb": "CAST(-1.0 AS DOUBLE)",
    "gpu_util_pct": "CAST(-1 AS INTEGER)",
    "gpu_clock_mhz": "CAST(-1 AS INTEGER)",
    "gpu_temp_c": "CAST(-1 AS INTEGER)",
    "gpu_throttle_mask": "CAST(0 AS UBIGINT)",
}

_PM_COLS = [
    ("cpu_start_qpc", "BIGINT"),
    ("frame_time_ms", "DOUBLE"),
    ("cpu_busy_ms", "DOUBLE"),
    ("cpu_wait_ms", "DOUBLE"),
    ("gpu_latency_ms", "DOUBLE"),
    ("gpu_time_ms", "DOUBLE"),
    ("gpu_busy_ms", "DOUBLE"),
    ("gpu_wait_ms", "DOUBLE"),
    ("display_latency_ms", "DOUBLE"),
    ("present_mode", "VARCHAR"),
    ("dropped", "INTEGER"),
]


def _sql_path(path: Path) -> str:
    """Format a filesystem path safely as a DuckDB single-quoted string literal."""
    return str(path.resolve()).replace("\\", "/").replace("'", "''")


def _sql_str(text: str) -> str:
    return "'" + str(text).replace("'", "''") + "'"


def _sql_float_or_null(val: Any) -> str:
    if val is None or isinstance(val, bool):
        return "NULL"
    try:
        num = float(val)
    except (TypeError, ValueError):
        return "NULL"
    return str(num) if math.isfinite(num) else "NULL"


def _read_csv_header(path: Path) -> list[str]:
    with path.open("r", encoding="utf-8-sig", errors="replace", newline="") as fh:
        row = next(csv.reader(fh), None)
    if not row or not any(c.strip() for c in row):
        return []
    return [c.strip() for c in row]


def _build_phases_table_sql(phases_path: Path) -> str:
    """Materialize phases.json into a DuckDB `phases` table (empty if phases.json is absent)."""
    ddl = """
    CREATE OR REPLACE TABLE phases (
        phase_idx INTEGER,
        phase_name VARCHAR,
        is_baseline INTEGER,
        settle_sec DOUBLE,
        measure_sec DOUBLE,
        settle_start_qpc BIGINT,
        measure_start_qpc BIGINT,
        measure_end_qpc BIGINT
    );
    """
    if not phases_path.is_file():
        return ddl
    try:
        raw = json.loads(phases_path.read_text(encoding="utf-8-sig"))
    except Exception:
        return ddl
    phase_list = raw.get("phases") if isinstance(raw, dict) else (raw if isinstance(raw, list) else [])
    exp = raw.get("experiment") if isinstance(raw, dict) and isinstance(raw.get("experiment"), dict) else {}
    def_settle = exp.get("settle_sec", exp.get("SettleSec"))
    def_measure = exp.get("measure_sec", exp.get("MeasureSec"))

    rows_sql: list[str] = []
    for p in phase_list or []:
        if not isinstance(p, dict):
            continue
        raw_idx = p.get("Index", p.get("index"))
        if raw_idx is None or isinstance(raw_idx, bool):
            continue
        try:
            idx = int(raw_idx)
        except (TypeError, ValueError):
            continue
        name = str(p.get("Name", p.get("name", f"Phase_{idx}")))
        is_base = 1 if bool(p.get("IsBaseline", p.get("is_baseline", p.get("baseline", False)))) else 0
        s_sec = p.get("SettleSec", p.get("settle_sec", def_settle))
        m_sec = p.get("MeasureSec", p.get("measure_sec", def_measure))
        try:
            raw_s_qpc = p.get("SettleStartQpc", p.get("settle_start_qpc", 0))
            raw_ms_qpc = p.get("MeasureStartQpc", p.get("measure_start_qpc", 0))
            raw_me_qpc = p.get("MeasureEndQpc", p.get("measure_end_qpc", 0))
            if any(isinstance(v, bool) for v in (raw_s_qpc, raw_ms_qpc, raw_me_qpc)):
                continue
            s_qpc = int(raw_s_qpc or 0)
            ms_qpc = int(raw_ms_qpc or 0)
            me_qpc = int(raw_me_qpc or 0)
        except (TypeError, ValueError):
            continue
        s_sql = _sql_float_or_null(s_sec)
        m_sql = _sql_float_or_null(m_sec)
        rows_sql.append(
            f"({idx}, {_sql_str(name)}, {is_base}, {s_sql}, {m_sql}, {s_qpc}, {ms_qpc}, {me_qpc})"
        )
    if not rows_sql:
        return ddl
    return ddl + "INSERT INTO phases VALUES\n  " + ",\n  ".join(rows_sql) + ";\n"


def run_duckdb_sql(
    db_path: Path,
    sql: str,
    *,
    readonly: bool = False,
    json_output: bool = False,
    timeout: int = 120,
) -> subprocess.CompletedProcess[str]:
    """Execute SQL against duckdb CLI via stdin (safe from shell quoting traps)."""
    cmd = [find_duckdb_exe()]
    if readonly:
        cmd.append("-readonly")
    if json_output:
        cmd.append("-json")
    cmd.append(str(db_path))

    return subprocess.run(
        cmd,
        input=sql,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        creationflags=_CREATE_NO_WINDOW,
        check=False,
    )


def query_duckdb_json(db_path: Path, sql: str, *, timeout: int = 60) -> list[dict[str, Any]]:
    """Run a read-only SQL query on capture.duckdb and return parsed JSON rows."""
    res = run_duckdb_sql(db_path, sql, readonly=True, json_output=True, timeout=timeout)
    if res.returncode != 0:
        raise RuntimeError(f"DuckDB query failed (rc={res.returncode}): {res.stderr.strip()}")
    raw = res.stdout.strip()
    if not raw:
        return []
    parsed = json.loads(raw)
    return parsed if isinstance(parsed, list) else []


def build_bundle(
    capture_dir: Path,
    *,
    qpc_freq: int | None = None,
    metadata: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """
    Build Parquet files + capture.duckdb views + manifest.json inside capture_dir.

    - frames.csv -> frames.parquet + table `frames`
    - presentmon_norm.csv (or raw presentmon.csv auto-normalized) -> presentmon.parquet + table `presentmon`
    - etw_samples.csv -> etw_samples.parquet + table `etw_samples`
    - Views: `v_frames_gpu` (ASOF JOIN within ±50 ms QPC ticks), `v_phase_summary`, `v_etw_hotspots`
    """
    capture_dir = Path(capture_dir).resolve()
    frames_csv = capture_dir / "frames.csv"
    if not frames_csv.is_file():
        raise FileNotFoundError(f"frames.csv not found in {capture_dir}")

    existing_manifest: dict[str, Any] = {}
    manifest_path = capture_dir / "manifest.json"
    if manifest_path.is_file():
        try:
            loaded_manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
            if isinstance(loaded_manifest, dict):
                existing_manifest = loaded_manifest
        except Exception:
            existing_manifest = {}

    raw_freq = qpc_freq if qpc_freq else existing_manifest.get("qpc_freq")
    try:
        freq = int(raw_freq) if (raw_freq and not isinstance(raw_freq, bool)) else 0
    except (TypeError, ValueError):
        freq = 0
    if freq <= 0:
        freq = get_qpc_frequency()
    tol_ticks = max(1, int(round(0.050 * freq)))  # ±50 ms QPC tolerance window

    # Auto-normalize raw presentmon.csv if presentmon_norm.csv does not exist yet.
    pm_raw_csv = capture_dir / "presentmon.csv"
    pm_norm_csv = capture_dir / "presentmon_norm.csv"
    if not pm_norm_csv.is_file() and pm_raw_csv.is_file() and pm_raw_csv.stat().st_size > 0:
        normalize_presentmon_csv(pm_raw_csv, pm_norm_csv, qpc_freq=freq)

    has_presentmon = _csv_has_data_rows(pm_norm_csv)
    etw_csv = capture_dir / "etw_samples.csv"
    has_etw = _csv_has_data_rows(etw_csv)

    frames_pq = capture_dir / "frames.parquet"
    pm_pq = capture_dir / "presentmon.parquet"
    etw_pq = capture_dir / "etw_samples.parquet"
    db_path = capture_dir / "capture.duckdb"

    # Inspect actual frames.csv header so legacy 56/57-column captures remain 100% compatible with
    # the 66-column canonical schema (missing newer columns project safe defaults).
    # Never interpolate untrusted header strings into DuckDB SQL: only allowlisted canonical
    # column names are emitted verbatim; unknown/duplicate headers receive safe positional names.
    csv_cols = _read_csv_header(frames_csv)
    if not csv_cols:
        csv_cols = [name for name, _ in _FRAMES_COLS]
    seen_cols: set[str] = set()
    read_col_defs: list[str] = []
    for idx, raw_name in enumerate(csv_cols):
        name = raw_name.strip()
        if name in _FRAMES_COL_MAP and name not in seen_cols:
            read_col_defs.append(f"'{name}': '{_FRAMES_COL_MAP[name]}'")
            seen_cols.add(name)
        else:
            read_col_defs.append(f"'_extra_{idx}': 'VARCHAR'")
    read_col_types = ", ".join(read_col_defs)
    select_exprs: list[str] = []
    for name, dtype in _FRAMES_COLS:
        if name in seen_cols:
            select_exprs.append(f'"{name}"')
        else:
            default_expr = _FRAMES_MISSING_DEFAULTS.get(name, f"CAST(NULL AS {dtype})")
            select_exprs.append(f'{default_expr} AS "{name}"')
    frames_select = ",\n            ".join(select_exprs)

    sql_parts: list[str] = [
        "SET preserve_insertion_order = false;",
        # 0. Phases metadata table (always created, even when phases.json is absent)
        _build_phases_table_sql(capture_dir / "phases.json"),
        # 1. Frames table + Parquet (explicit schema handles 0-row header-only & legacy CSVs safely)
        f"""
        CREATE OR REPLACE TABLE frames AS
        SELECT
            {frames_select}
        FROM read_csv(
            '{_sql_path(frames_csv)}',
            header=true,
            columns={{{read_col_types}}},
            nullstr=''
        );
        COPY frames TO '{_sql_path(frames_pq)}' (FORMAT PARQUET, COMPRESSION ZSTD);
        """,
    ]

    # 2. PresentMon table + Parquet + v_frames_gpu view
    if has_presentmon:
        pm_col_types = ", ".join(f"'{name}': '{dtype}'" for name, dtype in _PM_COLS)
        le_aliases = ",\n            ".join(f"p_le.{c} AS _le_{c}" for c, _ in _PM_COLS)
        ge_aliases = ",\n            ".join(f"p_ge.{c} AS _ge_{c}" for c, _ in _PM_COLS)
        excl_cols = ", ".join(
            ["_le_ok", "_ge_ok", "_le_dist", "_ge_dist", "_pick"]
            + [f"_le_{c}" for c, _ in _PM_COLS]
            + [f"_ge_{c}" for c, _ in _PM_COLS]
        )
        pick_exprs = ",\n        ".join(
            f"CASE _pick WHEN 1 THEN _le_{c} WHEN 2 THEN _ge_{c} ELSE NULL END AS {c}"
            for c, _ in _PM_COLS
        )
        sql_parts.append(
            f"""
            CREATE OR REPLACE TABLE presentmon AS
            SELECT * FROM read_csv(
                '{_sql_path(pm_norm_csv)}',
                header=true,
                columns={{{pm_col_types}}},
                nullstr=''
            )
            WHERE cpu_start_qpc IS NOT NULL
            ORDER BY cpu_start_qpc;
            COPY presentmon TO '{_sql_path(pm_pq)}' (FORMAT PARQUET, COMPRESSION ZSTD);

            CREATE OR REPLACE VIEW v_frames_gpu AS
            WITH matched AS (
                SELECT
                    f.*,
                    (p_le.cpu_start_qpc IS NOT NULL AND (f.qpc_ticks - p_le.cpu_start_qpc) <= {tol_ticks}) AS _le_ok,
                    (p_ge.cpu_start_qpc IS NOT NULL AND (p_ge.cpu_start_qpc - f.qpc_ticks) <= {tol_ticks}) AS _ge_ok,
                    (f.qpc_ticks - p_le.cpu_start_qpc) AS _le_dist,
                    (p_ge.cpu_start_qpc - f.qpc_ticks) AS _ge_dist,
                    {le_aliases},
                    {ge_aliases}
                FROM frames f
                ASOF LEFT JOIN presentmon p_le ON f.qpc_ticks >= p_le.cpu_start_qpc
                ASOF LEFT JOIN presentmon p_ge ON f.qpc_ticks <= p_ge.cpu_start_qpc
            ),
            picked AS (
                SELECT
                    *,
                    CASE
                        WHEN _le_ok AND _ge_ok THEN (CASE WHEN _le_dist <= _ge_dist THEN 1 ELSE 2 END)
                        WHEN _le_ok THEN 1
                        WHEN _ge_ok THEN 2
                        ELSE 0
                    END AS _pick
                FROM matched
            )
            SELECT
                * EXCLUDE ({excl_cols}),
                {pick_exprs}
            FROM picked;
            """
        )
    else:
        null_pm_exprs = ",\n        ".join(f"CAST(NULL AS {dtype}) AS {c}" for c, dtype in _PM_COLS)
        sql_parts.append(
            f"""
            DROP TABLE IF EXISTS presentmon;
            CREATE OR REPLACE VIEW v_frames_gpu AS
            SELECT
                f.*,
                {null_pm_exprs}
            FROM frames f;
            """
        )

    # 3. v_phase_summary view (includes phase_name/is_baseline from phases + PlayerLoop/optic breakdowns)
    sql_parts.append(
        """
        CREATE OR REPLACE VIEW v_phase_summary AS
        WITH measured AS (
            SELECT
                *,
                ABS(dt_ms - LAG(dt_ms) OVER (PARTITION BY phase_idx ORDER BY frame, qpc_ticks)) AS abs_dt_delta
            FROM v_frames_gpu
            WHERE is_settle = 0
        ),
        grouped AS (
            SELECT
                phase_idx,
                COUNT(*)::BIGINT AS n,
                AVG(dt_ms) AS mean_dt,
                QUANTILE_CONT(dt_ms, 0.50) AS p50_dt,
                QUANTILE_CONT(dt_ms, 0.95) AS p95_dt,
                QUANTILE_CONT(dt_ms, 0.99) AS p99_dt,
                AVG(abs_dt_delta) AS mean_abs_jitter,
                AVG(CASE WHEN main_thread_ms >= 0 THEN main_thread_ms END) AS mean_main_thread,
                AVG(main_cull_ms) AS mean_main_cull,
                AVG(main_draw_ms) AS mean_main_draw,
                AVG(optic_total_ms) AS mean_optic,
                AVG(optic_cull_ms) AS mean_optic_cull,
                AVG(optic_draw_ms) AS mean_optic_draw,
                AVG(other_cams_ms) AS mean_other_cams,
                AVG(CASE WHEN stage_early_ms >= 0 THEN stage_early_ms END) AS mean_stage_early,
                AVG(CASE WHEN stage_fixed_ms >= 0 THEN stage_fixed_ms END) AS mean_stage_fixed,
                AVG(CASE WHEN stage_update_ms >= 0 THEN stage_update_ms END) AS mean_stage_update,
                AVG(CASE WHEN stage_prelate_ms >= 0 THEN stage_prelate_ms END) AS mean_stage_prelate,
                AVG(CASE WHEN stage_postlate_ms >= 0 THEN stage_postlate_ms END) AS mean_stage_postlate,
                AVG(CASE WHEN stage_early_ms >= 0 AND stage_fixed_ms >= 0 AND stage_update_ms >= 0 AND stage_prelate_ms >= 0 AND stage_postlate_ms >= 0 THEN stage_early_ms + stage_fixed_ms + stage_update_ms + stage_prelate_ms + stage_postlate_ms END) AS mean_sim_ms,
                AVG(CASE WHEN stage_postlate_ms >= 0 THEN GREATEST(0.0, stage_postlate_ms - COALESCE(main_total_ms, 0) - COALESCE(optic_total_ms, 0) - COALESCE(other_cams_ms, 0)) END) AS mean_postlate_wait,
                AVG(CASE WHEN render_thread_ms >= 0 THEN render_thread_ms END) AS mean_render_thread_ms,
                AVG(CASE WHEN stage_present_wait_ms >= 0 THEN stage_present_wait_ms END) AS mean_present_wait_ms,
                AVG(CASE WHEN vram_local_mb >= 0 THEN vram_local_mb END) AS mean_vram_local_mb,
                MAX(CASE WHEN vram_local_mb >= 0 THEN vram_local_mb END) AS peak_vram_local_mb,
                MAX(CASE WHEN vram_nonlocal_mb >= 0 THEN vram_nonlocal_mb END) AS peak_vram_nonlocal_mb,
                AVG(CASE WHEN vram_budget_mb > 0 THEN vram_budget_mb END) AS mean_vram_budget_mb,
                AVG(CASE WHEN gpu_util_pct >= 0 THEN gpu_util_pct END) AS mean_gpu_util_pct,
                AVG(CASE WHEN gpu_clock_mhz > 0 THEN gpu_clock_mhz END) AS mean_gpu_clock_mhz,
                MAX(CASE WHEN gpu_temp_c > 0 THEN gpu_temp_c END) AS peak_gpu_temp_c,
                SUM(CASE WHEN gpu_throttle_mask > 0 THEN 1 ELSE 0 END)::BIGINT AS gpu_throttled_frames,
                BIT_OR(gpu_throttle_mask) AS gpu_throttle_mask_or,
                AVG(CASE WHEN shadow_casters >= 0 THEN shadow_casters END) AS mean_shadow_casters,
                AVG(CASE WHEN draw_calls >= 0 THEN draw_calls END) AS mean_draw_calls,
                AVG(CASE WHEN setpass >= 0 THEN setpass END) AS mean_setpass,
                AVG(CASE WHEN batches >= 0 THEN batches END) AS mean_batches,
                AVG(CASE WHEN skinned_meshes >= 0 THEN skinned_meshes END) AS mean_skinned_meshes,
                AVG(is_scoped) AS scoped_frac,
                MAX(CASE WHEN distant_shadow_rem >= 0 THEN distant_shadow_rem END) AS max_distant_shadow_rem,
                SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END)::BIGINT AS gc_frames,
                MAX(cam_turn_deg) AS max_cam_turn,
                MIN(clouds) AS cloud_min,
                MAX(clouds) AS cloud_max,
                AVG(bots_alive) AS bots_alive_mean,
                MIN(bots_alive) AS bots_alive_min,
                MAX(bots_alive) AS bots_alive_max,
                QUANTILE_CONT(cpu_busy_ms, 0.50) AS p50_cpu_busy,
                QUANTILE_CONT(cpu_wait_ms, 0.50) AS p50_cpu_wait,
                QUANTILE_CONT(gpu_busy_ms, 0.50) AS p50_gpu_busy,
                QUANTILE_CONT(gpu_wait_ms, 0.50) AS p50_gpu_wait,
                QUANTILE_CONT(gpu_time_ms, 0.50) AS p50_gpu_time,
                QUANTILE_CONT(display_latency_ms, 0.50) AS p50_display_latency
            FROM measured
            GROUP BY phase_idx
        )
        SELECT
            g.phase_idx,
            COALESCE(p.phase_name, CASE WHEN g.phase_idx < 0 THEN 'All' ELSE 'Phase_' || CAST(g.phase_idx AS VARCHAR) END) AS phase_name,
            COALESCE(p.is_baseline, 0)::INTEGER AS is_baseline,
            g.* EXCLUDE (phase_idx)
        FROM grouped g
        LEFT JOIN phases p ON g.phase_idx = p.phase_idx
        ORDER BY g.phase_idx;
        """
    )

    # 4. ETW samples table + Parquet + v_etw_hotspots view
    if has_etw:
        sql_parts.append(
            f"""
            CREATE OR REPLACE TABLE etw_samples AS
            SELECT * FROM read_csv(
                '{_sql_path(etw_csv)}',
                header=true,
                columns={{
                    'qpc_ticks': 'BIGINT',
                    'tid': 'INTEGER',
                    'thread_role': 'VARCHAR',
                    'phase_idx': 'INTEGER',
                    'module': 'VARCHAR',
                    'symbol': 'VARCHAR',
                    'raw_addr': 'VARCHAR',
                    'is_jit': 'INTEGER',
                    'is_noise': 'INTEGER',
                    'weight': 'BIGINT'
                }}
            );
            COPY etw_samples TO '{_sql_path(etw_pq)}' (FORMAT PARQUET, COMPRESSION ZSTD);

            CREATE OR REPLACE VIEW v_etw_hotspots AS
            WITH agg AS (
                SELECT
                    phase_idx,
                    thread_role,
                    module,
                    symbol,
                    MAX(is_jit)::INTEGER AS is_jit,
                    SUM(weight)::BIGINT AS samples
                FROM etw_samples
                WHERE is_noise = 0
                GROUP BY phase_idx, thread_role, module, symbol
            )
            SELECT
                a.phase_idx,
                COALESCE(p.phase_name, CASE WHEN a.phase_idx < 0 THEN 'All' ELSE 'Phase_' || CAST(a.phase_idx AS VARCHAR) END) AS phase_name,
                COALESCE(p.is_baseline, 0)::INTEGER AS is_baseline,
                a.thread_role,
                a.module,
                a.symbol,
                a.is_jit,
                a.samples,
                ROUND(100.0 * a.samples / NULLIF(SUM(a.samples) OVER (PARTITION BY a.phase_idx, a.thread_role), 0), 3) AS pct_role
            FROM agg a
            LEFT JOIN phases p ON a.phase_idx = p.phase_idx
            ORDER BY a.phase_idx, a.thread_role, a.samples DESC;
            """
        )
    else:
        sql_parts.append(
            """
            DROP TABLE IF EXISTS etw_samples;
            CREATE OR REPLACE VIEW v_etw_hotspots AS
            SELECT
                CAST(NULL AS INTEGER) AS phase_idx,
                CAST(NULL AS VARCHAR) AS phase_name,
                CAST(NULL AS INTEGER) AS is_baseline,
                CAST(NULL AS VARCHAR) AS thread_role,
                CAST(NULL AS VARCHAR) AS module,
                CAST(NULL AS VARCHAR) AS symbol,
                CAST(NULL AS INTEGER) AS is_jit,
                CAST(NULL AS BIGINT) AS samples,
                CAST(NULL AS DOUBLE) AS pct_role
            WHERE 1 = 0;
            """
        )

    # Remove stale db file if rebuilding from scratch so no orphan WAL remains.
    if db_path.is_file():
        db_path.unlink()
    wal_path = Path(f"{db_path}.wal")
    if wal_path.is_file():
        wal_path.unlink()

    full_sql = "\n".join(sql_parts)
    res = run_duckdb_sql(db_path, full_sql, readonly=False, json_output=False)
    if res.returncode != 0:
        raise RuntimeError(f"DuckDB bundle build failed (rc={res.returncode}): {res.stderr.strip()}")

    # Query overall summary & confounds from the newly built capture.duckdb.
    overall = query_duckdb_json(
        db_path,
        """
        SELECT
            COUNT(*)::BIGINT AS total_frames,
            SUM(CASE WHEN is_settle = 0 THEN 1 ELSE 0 END)::BIGINT AS measured_frames,
            MIN(time_s) AS start_time_s,
            MAX(time_s) AS end_time_s,
            MAX(cam_turn_deg) AS max_cam_turn_deg,
            MIN(clouds) AS cloud_min,
            MAX(clouds) AS cloud_max,
            SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END)::BIGINT AS gc_frames,
            SUM(gc_gen0_delta)::BIGINT AS gc_gen0_total,
            MIN(bots_alive) AS bots_min,
            MAX(bots_alive) AS bots_max,
            AVG(CASE WHEN shadow_casters >= 0 THEN shadow_casters END) AS mean_shadow_casters,
            MAX(CASE WHEN distant_shadow_rem >= 0 THEN distant_shadow_rem END) AS max_distant_shadow_rem,
            COUNT(cpu_start_qpc)::BIGINT AS presentmon_matched_frames
        FROM v_frames_gpu
        WHERE is_settle = 0;
        """,
    )
    ov = overall[0] if overall else {}

    etw_noise_info = {"total_noise": 0, "alttab_noise": 0, "stackwalk_noise": 0}
    if has_etw:
        etw_rows = query_duckdb_json(
            db_path,
            """
            SELECT
                COALESCE(SUM(CASE WHEN is_noise = 1 THEN weight ELSE 0 END), 0)::BIGINT AS total_noise,
                COALESCE(SUM(CASE WHEN symbol LIKE '%PlayerWindowActivated%' OR symbol LIKE '%SendMessageToEveryone%' THEN weight ELSE 0 END), 0)::BIGINT AS alttab_noise,
                COALESCE(SUM(CASE WHEN symbol LIKE '%EtwpTraceStackWalk%' OR symbol LIKE '%RtlpUnwindPrologue%' OR symbol LIKE '%RtlpLookupFunctionEntryForStackWalks%' OR symbol LIKE '%RtlpxVirtualUnwind%' OR symbol LIKE '%RtlpWalkFrameChain%' OR symbol LIKE '%Rtlp%Unwind%' THEN weight ELSE 0 END), 0)::BIGINT AS stackwalk_noise
            FROM etw_samples;
            """,
        )
        if etw_rows:
            etw_noise_info = {k: int(v or 0) for k, v in etw_rows[0].items()}

    cloud_min = float(ov.get("cloud_min") or 0.0)
    cloud_max = float(ov.get("cloud_max") or 0.0)
    cloud_range = cloud_max - cloud_min
    clouds_crossed_04 = cloud_min < 0.4 < cloud_max
    max_cam_turn = float(ov.get("max_cam_turn_deg") or 0.0)
    gc_frames = int(ov.get("gc_frames") or 0)
    bots_swing = int((ov.get("bots_max") or 0) - (ov.get("bots_min") or 0))

    confounds = {
        "camera_turn_warn": max_cam_turn > 2.0,
        "max_cam_turn_deg": round(max_cam_turn, 3),
        "clouds_crossed_0_4": clouds_crossed_04,
        "clouds_range_warn": cloud_range > 0.05 or clouds_crossed_04,
        "cloud_min": round(cloud_min, 4),
        "cloud_max": round(cloud_max, 4),
        "cloud_range": round(cloud_range, 4),
        "sun_shadows_inactive_clouds": cloud_min >= 0.4,
        "mean_shadow_casters": round(float(ov["mean_shadow_casters"]), 1) if ov.get("mean_shadow_casters") is not None else None,
        "max_distant_shadow_rem": int(ov["max_distant_shadow_rem"]) if ov.get("max_distant_shadow_rem") is not None else None,
        "gc_warn": gc_frames > 0,
        "gc_frames": gc_frames,
        "gc_gen0_total": int(ov.get("gc_gen0_total") or 0),
        "bots_swing_warn": bots_swing > 2,
        "bots_min": int(ov.get("bots_min") or 0),
        "bots_max": int(ov.get("bots_max") or 0),
        "bots_swing": bots_swing,
        "etw_noise_warn": etw_noise_info["total_noise"] > 0,
        "etw_noise_samples": etw_noise_info["total_noise"],
        "etw_alttab_samples": etw_noise_info["alttab_noise"],
        "etw_stackwalk_samples": etw_noise_info["stackwalk_noise"],
    }

    inventory = sorted(
        str(p.relative_to(capture_dir)).replace("\\", "/")
        for p in capture_dir.rglob("*")
        if p.is_file()
    )

    manifest = dict(existing_manifest)
    if metadata:
        manifest.update(metadata)
    manifest.update(
        {
            "capture_id": manifest.get("capture_id") or capture_dir.name,
            "capture_dir": str(capture_dir),
            "bundled_at": datetime.now(timezone.utc).isoformat(),
            "qpc_freq": freq,
            "frames_schema_cols": FRAMES_SCHEMA_COLS,
            "asof_tolerance_ticks": tol_ticks,
            "has_presentmon": has_presentmon,
            "has_etw": has_etw,
            "has_phases": (capture_dir / "phases.json").is_file(),
            "measured_frames": int(ov.get("measured_frames") or 0),
            "presentmon_matched_frames": int(ov.get("presentmon_matched_frames") or 0),
            "duration_sec": round(
                max(0.0, float(ov.get("end_time_s") or 0.0) - float(ov.get("start_time_s") or 0.0)),
                3,
            ),
            "confounds": confounds,
            "files": inventory,
        }
    )

    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    return manifest


def _csv_has_data_rows(path: Path) -> bool:
    if not path.is_file() or path.stat().st_size == 0:
        return False
    with path.open("r", encoding="utf-8-sig", errors="replace") as fh:
        header = fh.readline()
        if not header.strip():
            return False
        for line in fh:
            if line.strip():
                return True
    return False
