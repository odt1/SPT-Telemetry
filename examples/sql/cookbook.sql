-- SPT-Telemetry DuckDB SQL Cookbook
-- Run any single query via:
--   .\telem.ps1 sql latest "<QUERY>"
-- Or open capture.duckdb interactively:
--   duckdb <capture_dir>\capture.duckdb

-- 1. Per-phase frametime, PlayerLoop, camera, and GPU summary
SELECT
    phase_idx,
    phase_name,
    is_baseline,
    n,
    ROUND(p50_dt, 2) AS p50_ms,
    ROUND(p95_dt, 2) AS p95_ms,
    ROUND(p99_dt, 2) AS p99_ms,
    ROUND(mean_main_cull + mean_main_draw, 2) AS main_cam_ms,
    ROUND(mean_optic, 2) AS optic_ms,
    ROUND(mean_stage_fixed, 2) AS fixed_ms,
    ROUND(mean_stage_update, 2) AS update_ms,
    ROUND(mean_stage_prelate, 2) AS prelate_ms,
    ROUND(mean_stage_postlate, 2) AS postlate_ms,
    ROUND(p50_cpu_busy, 2) AS cpu_busy_ms,
    ROUND(p50_gpu_busy, 2) AS gpu_busy_ms,
    ROUND(mean_shadow_casters, 0) AS shadow_casters,
    gc_frames
FROM v_phase_summary
ORDER BY phase_idx;

-- 2. Worst 15 hitch frames with correlated PlayerLoop stages, GC, bots, and GPU busy time
SELECT
    frame,
    ROUND(time_s, 2) AS t_s,
    phase_idx,
    ROUND(dt_ms, 2) AS dt_ms,
    ROUND(main_thread_ms, 2) AS main_ms,
    ROUND(stage_fixed_ms, 2) AS fixed_ms,
    ROUND(stage_update_ms, 2) AS update_ms,
    ROUND(stage_prelate_ms, 2) AS prelate_ms,
    ROUND(stage_postlate_ms, 2) AS postlate_ms,
    gc_gen0_delta AS gc0,
    is_scoped,
    bots_alive,
    shadow_casters,
    ROUND(cpu_busy_ms, 2) AS pm_cpu_ms,
    ROUND(gpu_busy_ms, 2) AS pm_gpu_ms
FROM v_frames_gpu
WHERE is_settle = 0
ORDER BY dt_ms DESC
LIMIT 15;

-- 3. Scoped vs. Unscoped breakdown on any mixed capture
SELECT
    is_scoped,
    COUNT(*) AS frames,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(QUANTILE_CONT(dt_ms, 0.95), 2) AS p95_ms,
    ROUND(AVG(main_cull_ms), 2) AS main_cull,
    ROUND(AVG(main_draw_ms), 2) AS main_draw,
    ROUND(AVG(optic_cull_ms), 2) AS optic_cull,
    ROUND(AVG(optic_draw_ms), 2) AS optic_draw,
    ROUND(AVG(shadow_casters), 0) AS shadow_casters,
    ROUND(AVG(draw_calls), 0) AS draw_calls,
    ROUND(QUANTILE_CONT(gpu_busy_ms, 0.50), 2) AS p50_gpu_ms
FROM v_frames_gpu
WHERE is_settle = 0
GROUP BY is_scoped
ORDER BY is_scoped;

-- 4. Top 20 Main-thread CPU hotspots (Native C++ + live-resolved Mono C# JIT + NativeCave)
SELECT
    phase_name,
    module,
    symbol,
    is_jit,
    samples,
    pct_role
FROM v_etw_hotspots
WHERE thread_role = 'Main'
ORDER BY samples DESC
LIMIT 20;

-- 5. Top 20 resolved C# / JIT hotspots only across all thread roles
WITH role_totals AS (
    SELECT
        thread_role,
        module,
        symbol,
        SUM(samples) AS total_samples,
        ROUND(100.0 * SUM(samples) / NULLIF(SUM(SUM(samples)) OVER (PARTITION BY thread_role), 0), 2) AS pct_of_role
    FROM v_etw_hotspots
    GROUP BY thread_role, module, symbol
)
SELECT
    thread_role,
    module,
    symbol,
    total_samples,
    pct_of_role
FROM role_totals
WHERE module IN ('MonoJIT', 'NativeCave', 'DynamicCode')
ORDER BY total_samples DESC
LIMIT 20;

-- 6. Check whether GC frames explain p99 spikes
SELECT
    CASE WHEN gc_gen0_delta > 0 THEN 'GC_Frame' ELSE 'Normal' END AS bucket,
    COUNT(*) AS frames,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(QUANTILE_CONT(dt_ms, 0.95), 2) AS p95_ms,
    ROUND(MAX(dt_ms), 2) AS max_ms
FROM v_frames_gpu
WHERE is_settle = 0
GROUP BY 1;

-- 7. Frametime trajectory in 10-second buckets (detect late-raid degradation or heap climb)
SELECT
    CAST(FLOOR(time_s / 10.0) * 10 AS INTEGER) AS bucket_s,
    COUNT(*) AS frames,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(1000.0 / NULLIF(QUANTILE_CONT(dt_ms, 0.50), 0), 1) AS p50_fps,
    ROUND(AVG(bots_alive), 1) AS bots_alive,
    ROUND(AVG(mono_heap_mb), 1) AS heap_mb,
    ROUND(AVG(clouds), 2) AS clouds,
    SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END) AS gc_frames
FROM v_frames_gpu
WHERE is_settle = 0
GROUP BY 1
ORDER BY 1;
