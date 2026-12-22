-- SPT-Telemetry v3.0 (SPT 5.0 IL2CPP + CoreCLR .NET 10) DuckDB SQL Cookbook
-- Run any single query directly against a capture folder OR .zip via:
--   .\telem.exe sql latest "<QUERY>"
-- Inspect available views first via:
--   .\telem.exe sql latest --schema
-- Views auto-registered by `telem sql` over any capture/.zip:
--   frames (70-column frames.csv), events (events.jsonl), session_heartbeat (19-column session_heartbeat.csv)

-- 1. Per-phase frametime, PlayerLoop, camera, and GPU summary (for A/B bench captures)
SELECT
    phase_idx,
    COUNT(*) AS n,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(QUANTILE_CONT(dt_ms, 0.95), 2) AS p95_ms,
    ROUND(QUANTILE_CONT(dt_ms, 0.99), 2) AS p99_ms,
    ROUND(AVG(main_cull_ms + main_draw_ms), 2) AS main_cam_ms,
    ROUND(AVG(optic_total_ms), 2) AS optic_ms,
    ROUND(AVG(stage_fixed_ms), 2) AS fixed_ms,
    ROUND(AVG(stage_update_ms), 2) AS update_ms,
    ROUND(AVG(stage_prelate_ms), 2) AS prelate_ms,
    ROUND(AVG(stage_postlate_ms), 2) AS postlate_ms,
    ROUND(AVG(stage_present_wait_ms), 2) AS present_wait_ms,
    ROUND(AVG(shadow_casters), 0) AS shadow_casters,
    SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END) AS gc_frames
FROM frames
WHERE is_settle = 0
GROUP BY phase_idx
ORDER BY phase_idx;

-- 2. Worst 15 hitch frames with correlated PlayerLoop stages, GC, bots, physics, and VRAM
SELECT
    frame,
    ROUND(time_s, 2) AS t_s,
    phase_idx,
    ROUND(dt_ms, 2) AS dt_ms,
    ROUND(main_thread_ms, 2) AS main_ms,
    ROUND(render_thread_ms, 2) AS rt_ms,
    ROUND(stage_fixed_ms, 2) AS fixed_ms,
    ROUND(stage_update_ms, 2) AS update_ms,
    ROUND(stage_prelate_ms, 2) AS prelate_ms,
    ROUND(stage_postlate_ms, 2) AS postlate_ms,
    gc_gen0_delta AS gc0,
    is_scoped,
    bots_alive,
    physics_bodies,
    shadow_casters,
    ROUND(vram_local_mb, 0) AS vram_mb
FROM frames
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
    ROUND(AVG(setpass), 0) AS setpass_calls,
    ROUND(AVG(draw_calls), 0) AS draw_calls,
    ROUND(AVG(gpu_util_pct), 1) AS gpu_util
FROM frames
WHERE is_settle = 0
GROUP BY is_scoped
ORDER BY is_scoped;

-- 4. Check whether GC frames explain p99 spikes
SELECT
    CASE WHEN gc_gen0_delta > 0 THEN 'GC_Frame' ELSE 'Normal' END AS bucket,
    COUNT(*) AS frames,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(QUANTILE_CONT(dt_ms, 0.95), 2) AS p95_ms,
    ROUND(MAX(dt_ms), 2) AS max_ms
FROM frames
WHERE is_settle = 0
GROUP BY 1;

-- 5. Frametime trajectory in 10-second buckets (detect late-raid degradation or heap climb)
SELECT
    CAST(FLOOR(time_s / 10.0) * 10 AS INTEGER) AS bucket_s,
    COUNT(*) AS frames,
    ROUND(QUANTILE_CONT(dt_ms, 0.50), 2) AS p50_ms,
    ROUND(1000.0 / NULLIF(QUANTILE_CONT(dt_ms, 0.50), 0), 1) AS p50_fps,
    ROUND(AVG(bots_alive), 1) AS bots_alive,
    ROUND(AVG(bots_dormant), 1) AS bots_dormant,
    ROUND(AVG(mono_heap_mb), 1) AS heap_mb,
    ROUND(AVG(clouds), 2) AS clouds,
    SUM(CASE WHEN gc_gen0_delta > 0 THEN 1 ELSE 0 END) AS gc_frames
FROM frames
WHERE is_settle = 0
GROUP BY 1
ORDER BY 1;

-- 6. Long-horizon 1-hour session heartbeat trend (FPS, RAM, Boehm/CoreCLR, Il2CppObjectPool, VRAM, bundles, pools, errors)
SELECT
    utc,
    ROUND(uptime_s / 60.0, 1) AS uptime_min,
    map,
    phase,
    ROUND(fps_p50, 1) AS fps_p50,
    ROUND(ram_private_mb, 0) AS ram_mb,
    ROUND(mono_used_mb, 0) AS boehm_mb,
    ROUND(coreclr_heap_mb, 1) AS coreclr_mb,
    il2cpp_pool_live,
    ROUND(vram_local_mb, 0) AS vram_loc_mb,
    ROUND(vram_nonlocal_mb, 0) AS vram_nonloc_mb,
    asset_bundles,
    objects_factory_pools,
    bots_alive,
    errors_real_total
FROM session_heartbeat
ORDER BY uptime_s;
