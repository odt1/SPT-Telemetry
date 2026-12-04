# Data Schema & Parsing Guide

Every capture folder under `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` is self-contained and designed to be read by humans (`report.md`), scripts (`report.json`, Parquet), or SQL (`capture.duckdb`).

## Capture Directory Layout

| File / Folder | Producer | Description |
|---|---|---|
| `frames.csv` / `frames.parquet` | `RingRecorder` -> `bundle.py` | 57-column per-frame telemetry on hardware QPC ticks |
| `events.jsonl` | `EventBus` | QPC-stamped discrete events (phase flips, config changes, rate-limited Unity/BepInEx errors, GCMode flips, hitches, replay flushes, leak scans) |
| `phases.json` | `BenchRunner` | Executed A/B phase schedule with settle/measure QPC boundaries and mutations |
| `presentmon.csv` / `presentmon_norm.csv` / `presentmon.parquet` | `PresentMon` -> `presentmon.py` | Hardware CPU/GPU busy/wait, display latency, present mode, dropped frames |
| `trace.etl` / `etw_samples.csv` / `etw_samples.parquet` | `wpr` -> `etw.py` | Symbolized Native C++ + `NativeCave` + `DynamicCode` + live-resolved `MonoJIT` CPU samples |
| `etw_butterfly.json` | `etw.py` | Exclusive/inclusive CPU call-tree summary (with entry boilerplate stripped) |
| `capture.duckdb` | `bundle.py` | DuckDB database with tables `phases`, `frames`, `presentmon`, `etw_samples` and views `v_frames_gpu`, `v_phase_summary`, `v_etw_hotspots` |
| `manifest.json` | `bundle.py` | Capture metadata (`qpc_freq`, frame counts, optional stream flags, warnings) |
| `report.md` / `report.json` | `report.py` | Executive verdict, confound checks, A/B flanking diffs, scoped/unscoped split, bot OLS, ETW movers, snapshot summaries |
| `snapshots/*.json` | `ReplaySnapshotBundler` / `cli.py` / `watch.py` | Raw domain snapshots (`errors.json`, `bots.json`, `player_state.json`, `mods.json`, `configs_changed.json`, `harmony.json`, `leaks.json`, `mipstreaming.json`, `shadows.json`, `scene.json`, `ui.json`) |
| `status.json` / `replay_manifest.json` | `ReplaySnapshotBundler` | Live status, hardware/display/EFT graphics/memory info, and replay triage summary written on `F10` / `/capture/flush` |
| `logs/` | `ReplaySnapshotBundler` | In-game background copy of Unity `Player.log` (and `Player-prev.log`), BepInEx `LogOutput.log`, and EFT's newest `Logs/log_*/*.log` files (safely tail-capped) |
| `logs_slice/` | `harvester.py` | Host-harvested `LogOutput.log`, `*application.log` GC lines, `Player.log`, WER dump inventory, WAL-safe `raid_review.json`, and `ModProfiler` metadata |

> **Raw `F10` instant replays**: Pressing `F10` in-game writes `frames.csv`, `events.jsonl`, `status.json`, `replay_manifest.json`, live domain `snapshots/*.json`, and `logs/` (`Player.log`, `LogOutput.log`, latest EFT debug logs) without needing the host CLI. Run `.\telem.ps1 report latest --rebuild --print` at any time to also generate `capture.duckdb`, Parquet files, and `report.md`.

## `frames` / `frames.csv` Schema (57 Columns)

All floating-point timings are in **milliseconds** (`-1` marks unavailable counters such as `main_thread_ms` or `stage_*_ms` when `PlayerLoop` timing is disabled; `distant_shadow_rem` is `-1` when not applicable).

### Timing & Phase Identity (Columns 1–7)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `qpc_ticks` | `BIGINT` | Hardware `QueryPerformanceCounter` tick at frame commit (join key for PresentMon & ETW) |
| `frame` | `INTEGER` | Unity `Time.frameCount` |
| `time_s` | `DOUBLE` | Elapsed seconds since capture start |
| `phase_idx` | `INTEGER` | Benchmark phase index (`0..2K`), or `-1` for non-benchmark captures |
| `is_settle` | `INTEGER` | `1` during phase settle window (excluded from `v_phase_summary`), `0` during measured window |
| `dt_ms` | `DOUBLE` | Frame-to-frame wall-clock delta in ms (`1000 / dt_ms` = instantaneous FPS) |
| `main_thread_ms` | `DOUBLE` | Unity `ProfilerRecorder("Main Thread")` frame time in ms (1-frame aligned; `-1` if unavailable) |

### Render Counters (Columns 8–12, 1-Frame Aligned)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `draw_calls` | `INTEGER` | `Draw Calls Count` |
| `setpass` | `INTEGER` | `SetPass Calls Count` |
| `shadow_casters` | `INTEGER` | `Shadow Casters Count` (watch this during sun-shadow & culling sweeps) |
| `batches` | `INTEGER` | `Batches Count` |
| `skinned_meshes` | `INTEGER` | `Skinned Mesh Renderers Count` (correlates with nearby bots/players) |

### Camera & `PlayerLoop` Breakdown (Columns 13–25)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `cam_count` | `INTEGER` | Number of cameras rendered this frame (`>1` during PiP scoping or secondary cameras) |
| `main_total_ms`, `main_cull_ms`, `main_draw_ms` | `DOUBLE` | `FPS Camera` total, cull (`onPreCull->onPreRender`), and render submit (`onPreRender->onPostRender`) |
| `optic_total_ms`, `optic_cull_ms`, `optic_draw_ms` | `DOUBLE` | `BaseOpticCamera` (PiP scope) total, cull, and draw submission times (`0` when unscoped) |
| `other_cams_ms` | `DOUBLE` | Sum of all other cameras (icon, reflection, weapon, overlay) |
| `stage_early_ms` | `DOUBLE` | `PlayerLoop.EarlyUpdate` duration |
| `stage_fixed_ms` | `DOUBLE` | `PlayerLoop.FixedUpdate` duration (physics, `Physics.Simulate`) |
| `stage_update_ms` | `DOUBLE` | `PlayerLoop.Update` duration (scripts, bot AI updates, mod `Update()`) |
| `stage_prelate_ms` | `DOUBLE` | `PlayerLoop.PreLateUpdate` duration (animators, IK, `LateUpdate`, arms/physics sync) |
| `stage_postlate_ms` | `DOUBLE` | `PlayerLoop.PostLateUpdate` duration (camera rendering, culling, present submission) |

### GC, Player Pose & Scope State (Columns 26–35)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `gc_gen0_delta` | `INTEGER` | Gen0 GC collections that completed on this frame (`>0` = GC pause frame) |
| `mono_heap_mb` | `DOUBLE` | `Profiler.GetMonoUsedSizeLong()` in MiB |
| `gc_mode` | `INTEGER` | `(int)GarbageCollector.GCMode` (`0`=Disabled, `1`=Enabled, `2`=Manual) |
| `is_scoped` | `INTEGER` | `1` when aiming through a PiP optic (`OpticCamera` active), `0` otherwise |
| `cam_turn_deg` | `DOUBLE` | Angular camera rotation delta in degrees between frames (confound detector) |
| `pos_x`, `pos_y`, `pos_z`, `yaw`, `pitch` | `DOUBLE` | Player world coordinates and look angles |

### Weather, Sun Shadows & Lighting (Columns 36–45, 2 Hz)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `sun_alt` | `DOUBLE` | Sun altitude in degrees |
| `clouds` | `DOUBLE` | `WeatherController` cloudiness (`>= 0.4` turns sun shadows off in the base game!) |
| `fog`, `rain`, `sun_intensity` | `DOUBLE` | Current fog, rain, and sun light intensity |
| `sun_shadows` | `INTEGER` | `(int)LightShadows` (`0`=None, `1`=Hard, `2`=Soft, `-1`=unknown) |
| `shadow_cascades` | `INTEGER` | Active `QualitySettings.shadowCascades` (`1`, `2`, `4`) |
| `shadow_dist` | `DOUBLE` | Active `QualitySettings.shadowDistance` in meters |
| `lod_bias` | `DOUBLE` | Active `QualitySettings.lodBias` |
| `indoor` | `INTEGER` | `1`=indoor, `0`=outdoor, `-1`=unknown |

### Bots, Animators & Mod Counters (Columns 46–57, 2 Hz)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `bots_alive`, `bots_active`, `bots_combat`, `bots_visible` | `INTEGER` | Live bot counts across AI states |
| `bots_30m`, `bots_80m` | `INTEGER` | Bots within 30 m / 80 m of the local player |
| `bots_loading`, `bots_delayed` | `INTEGER` | Pending bot spawner queue depths |
| `ragdolls_active`, `animators_active` | `INTEGER` | Active ragdoll physics bodies and enabled bot animators |
| `smoothie_lod_skipped` | `INTEGER` | Optional external LOD-skip counter (0 when not present) |
| `distant_shadow_rem` | `INTEGER` | Remaining `DistantShadow` queue items (`-1` if absent) |

## `presentmon` & `etw_samples` Schemas

- **`presentmon`**: `cpu_start_qpc` (`BIGINT`), `frame_time_ms`, `cpu_busy_ms`, `cpu_wait_ms`, `gpu_latency_ms`, `gpu_time_ms`, `gpu_busy_ms`, `gpu_wait_ms`, `display_latency_ms` (`DOUBLE`), `present_mode` (`VARCHAR`), `dropped` (`INTEGER`, `0`/`1`).
- **`etw_samples`**: `qpc_ticks` (`BIGINT`), `tid` (`INTEGER`), `thread_role` (`Main` | `Render` | `JobWorker` | `Other`), `phase_idx` (`INTEGER`), `module` (`UnityPlayer.dll`, `mono-2.0-bdwgc.dll`, `MonoJIT`, `NativeCave`, `DynamicCode`, etc.), `symbol` (`VARCHAR`), `raw_addr` (`VARCHAR`), `is_jit` (`INTEGER`, `1` for `MonoJIT`/`NativeCave`/`DynamicCode`), `is_noise` (`INTEGER`), `weight` (`BIGINT`).

## Pre-Built DuckDB Views (`capture.duckdb`)

| View / Table | Purpose |
|---|---|
| `phases` | Benchmark phase definitions (`phase_idx`, `phase_name`, `is_baseline`, `settle_sec`, `measure_sec`, QPC boundaries) |
| `v_frames_gpu` | All 57 `frames` columns `ASOF LEFT JOIN`ed to `presentmon` on nearest `qpc_ticks` within ±50 ms (columns are `NULL` when PresentMon was not captured) |
| `v_phase_summary` | Per-phase aggregates on measured frames (`is_settle = 0`) joined with `phases`: `n`, `mean_dt`, `p50_dt`, `p95_dt`, `p99_dt`, `mean_abs_jitter`, `mean_main_thread`, camera cull/draw, 5 `PlayerLoop` stages, render counters, `scoped_frac`, `gc_frames`, `max_cam_turn`, `cloud_min`/`cloud_max`, `bots_alive_mean`, and PresentMon `p50_*` medians |
| `v_etw_hotspots` | Noise-filtered (`is_noise = 0`) ETW samples grouped by `(phase_idx, thread_role, module, symbol)` with `is_jit`, `samples`, and `pct_role` (% of that thread role's samples in that phase) |

## Parsing `report.json` and `smoke_summary.json`

### Key Top-Level Fields in `report.json`

- `capture_id`, `capture_dir`, `qpc_freq`: capture name, absolute path, and hardware QPC tick frequency.
- `verdict`: `{"classification": "CPU-Main" | "CPU-Render" | "GPU-Bound" | "Stutter/GC-Bound" | ..., "reasons": [...]}`.
- `overall`: capture-wide frame/stage/camera/counter/PresentMon summary.
- `confounds`: dictionary of boolean warning flags (`camera_turn_warn`, `clouds_crossed_0_4`, `clouds_range_warn`, `sun_shadows_inactive_clouds`, `gc_warn`, `bots_swing_warn`, `etw_noise_warn`, `baseline_drift_warn`, `engine_burst_warn`) alongside numeric details (`max_cam_turn_deg`, `cloud_min`, `cloud_max`, `gc_frames`, `bots_min`, `bots_max`, `baseline_stability`, `transient_bursts`).
- `phases_summary`: rows from `v_phase_summary`.
- `ab_diffs`: list of flanking-baseline A/B comparisons (`phase_idx`, `name`, `flanking_baselines`, `flank_spread_ms`, `n_test`, `test_p50_ms`, `base_p50_ms`, `delta_median_ms`, `ci95_lo_ms`, `ci95_hi_ms`, `delta_p95_ms`, `test_jitter_ms`, `base_jitter_ms`, `delta_jitter_ms`, `jitter_ratio`, `delta_cpu_busy_ms`, `delta_gpu_ms`, `delta_main_total_ms`, `delta_optic_total_ms`, `delta_shadow_casters`, `delta_draw_calls`, `delta_setpass`, `flags`: `["BASELINE_DRIFT", "SAWTOOTH_JITTER", "ENGINE_BURST"]`).
- `scoped_split`: present automatically when both `is_scoped = 0` and `is_scoped = 1` have `>= 20` frames.
- `bot_scaling_ols`: OLS regression coefficients (`intercept`, `bots_alive`, `bots_combat`, `bots_visible`, `shadow_casters`, `r2`, `n`) when sufficient variance exists.
- `etw_hotspots`, `etw_phase_deltas`, `etw_butterfly_summary`: per-role hotspots, A/B ETW phase movers, and exclusive call-tree summary.
- `domains`: summarized `shadows`, `bots`, `harmony`, `leaks`, `errors`, `ui` snapshots.

### Key Top-Level Fields in `smoke_summary.json`

Written by `.\telem.ps1 smoke`:

- `stages`: dictionary of `menu_ui`, `raid_load` (`transition_sec`, `stall_count`, `max_stall_s`), `bots_pause_ab`, `midraid_bots`, `lateraid_bots`, `raid_unload` (`transition_sec`, `stall_count`, `max_stall_s`).
- `heap_slope`: OLS Mono heap slope across endurance (`start_mb`, `end_mb`, `delta_mb`, `slope_mb_per_sec`, `slope_mb_per_min`).
- `ui_captures`: `menu`, `raid_early`, `raid_mid` `RectTransform` and rebuild counts.
- `probes`: `early_bot_update`, `early_physics_casts`, `late_bot_update`, `late_physics_casts`.
- `post_raid`: `leaks` (`plugins_scanned`, `total_assemblies`, `assemblies_truncated`, `leaks[]`), `resource_deltas`, `errors_unique`, `errors_total`, `gc_mode_flips`, `harmony_collisions`, `harmony_gshared`.

## Querying & Scripting Examples

- **SQL cookbook**: See [`examples/sql/cookbook.sql`](../examples/sql/cookbook.sql) — run any query via `.\telem.ps1 sql latest "<SQL>"` or `duckdb <capture_dir>\capture.duckdb`.
- **Python parser**: See [`examples/scripts/parse_report.py`](../examples/scripts/parse_report.py) — zero-dependency script reading `report.json` and calling `duckdb.exe` to extract top hotspots and validate regression budgets.
- **Direct Parquet analysis**: `frames.parquet`, `presentmon.parquet`, and `etw_samples.parquet` are standard ZSTD-compressed Apache Parquet files readable by DuckDB, Polars, Pandas, or PyArrow directly.
