# Data Schema & Parsing Guide

Every capture folder under `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` is self-contained and designed to be read by humans (`report.md`), scripts (`report.json`, Parquet), or SQL (`capture.duckdb`).

## Capture Directory Layout

| File / Folder | Producer | Description |
|---|---|---|
| `frames.csv` / `frames.parquet` | `RingRecorder` -> `bundle.py` | 66-column per-frame telemetry on hardware QPC ticks (legacy 56/57-column captures auto-project safe defaults) |
| `events.jsonl` | `EventBus` | QPC-stamped discrete events (phase flips, config changes, rate-limited Unity/BepInEx errors, GCMode flips, hitches, replay flushes, leak scans) |
| `phases.json` | `BenchRunner` | Executed A/B phase schedule with settle/measure QPC boundaries and mutations |
| `presentmon.csv` / `presentmon_norm.csv` / `presentmon.parquet` | `PresentMon` -> `presentmon.py` | Hardware CPU/GPU busy/wait, display latency, present mode, dropped frames |
| `trace.etl` / `etw_samples.csv` / `etw_samples.parquet` | `wpr` -> `etw.py` | Symbolized Native C++ + `NativeCave` + `DynamicCode` + live-resolved `MonoJIT` CPU samples |
| `etw_butterfly.json` | `etw.py` | Exclusive/inclusive CPU call-tree summary (with entry boilerplate stripped) |
| `capture.duckdb` | `bundle.py` | DuckDB database with tables `phases`, `frames`, `presentmon`, `etw_samples` and views `v_frames_gpu`, `v_phase_summary`, `v_etw_hotspots` |
| `manifest.json` | `bundle.py` | Capture metadata (`qpc_freq`, frame counts, optional stream flags, warnings) |
| `report.md` / `report.json` | `report.py` | Executive verdict, confound checks, A/B flanking diffs, scoped/unscoped split, bot OLS, ETW movers, snapshot summaries |
| `snapshots/*.json` | `ReplaySnapshotBundler` / `cli.py` / `watch.py` | Raw domain snapshots (`errors.json`, `hangs.json`, `session_raids.json`, `bots.json`, `player_state.json`, `mods.json`, `configs_changed.json`, `harmony.json`, `leaks.json`, `mipstreaming.json`, `culling.json`, `memory.json`, `shadows.json`, `scene.json`, `ui.json`) |
| `status.json` / `replay_manifest.json` | `ReplaySnapshotBundler` | Live status, hardware/display/EFT graphics/memory info, sibling server mods inventory, and replay triage summary written on `F10` / `/capture/flush` |
| `SUMMARY.md` | `ReplaySnapshotBundler` | Plain-English triage summary (hardware, RAM/VRAM health, FPS/hitch stats, top attributed errors, freeze/hitch watchdog stacks, cross-raid summary, and key warnings) written on `F10` / `/capture/flush` |
| `<capture_id>.zip` | `ReplaySnapshotBundler` | Privacy-scrubbed shareable archive written alongside the capture folder in `captures/` when `Archive Replay As Zip` is enabled (default `true`) |
| `logs/` | `ReplaySnapshotBundler` | In-game background copy of Unity `Player.log`, `Player-prev.log`, BepInEx `LogOutput.log`, and EFT's newest `Logs/log_*/*.log` files (head+tail preserved, consecutive duplicate spam lines collapsed, plus `logs/logs_manifest.json`) |
| `logs_slice/` | `harvester.py` | Host-harvested `LogOutput.log`, `*application.log` GC lines, `Player.log`, WER dump inventory, WAL-safe `raid_review.json`, and `ModProfiler` metadata |

> **Raw `F10` instant replays**: Pressing `F10` in-game writes `frames.csv`, `events.jsonl`, `status.json`, `replay_manifest.json`, `SUMMARY.md`, live domain `snapshots/*.json` (including `hangs.json` and `session_raids.json`), head+tail spam-collapsed `logs/`, and a privacy-scrubbed `<capture_id>.zip` archive in `captures/` without needing the host CLI. Run `.\telem.ps1 report latest --rebuild --print` (or `.\telem.ps1 report path\to\replay.zip --print`) at any time to also generate `capture.duckdb`, Parquet files, and `report.md`.

## `frames` / `frames.csv` Schema (66 Columns)

All floating-point timings are in **milliseconds** (`-1` marks unavailable counters such as `main_thread_ms`, `render_thread_ms`, `stage_*_ms` when `PlayerLoop` timing is disabled or silent, or `vram_*`/`gpu_*` when unavailable; `distant_shadow_rem` is `-1` when not applicable).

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
| `gc_mode` | `INTEGER` | `1` = `GarbageCollector.Mode.Enabled`, `0` = `Disabled` or `Manual` |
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

### Render Thread, Present Wait & 2 Hz GPU/VRAM Telemetry (Columns 58–66)

| Column | DuckDB Type | Meaning |
|---|---|---|
| `render_thread_ms` | `DOUBLE` | Unity `ProfilerRecorder("Render Thread")` frame time in ms (1-frame aligned; `-1` if unavailable) |
| `stage_present_wait_ms` | `DOUBLE` | `FinishFrameRendering` / `PresentAfterDraw` duration minus cameras rendered inside that span (ms; `-1` if unavailable) |
| `vram_local_mb` | `DOUBLE` | 2 Hz DXGI 1.4 local dedicated VRAM usage in MiB (`-1` if unavailable) |
| `vram_nonlocal_mb` | `DOUBLE` | 2 Hz DXGI 1.4 non-local (shared system RAM spillover) usage in MiB (`-1` if unavailable) |
| `vram_budget_mb` | `DOUBLE` | 2 Hz DXGI 1.4 local VRAM budget in MiB (`-1` if unavailable) |
| `gpu_util_pct` | `INTEGER` | 2 Hz NVML GPU utilization percent (`0..100`, `-1` if unavailable or non-NVIDIA) |
| `gpu_clock_mhz` | `INTEGER` | 2 Hz NVML graphics clock in MHz (`-1` if unavailable) |
| `gpu_temp_c` | `INTEGER` | 2 Hz NVML GPU core temperature in Celsius (`-1` if unavailable) |
| `gpu_throttle_mask` | `UBIGINT` | 2 Hz NVML `nvmlDeviceGetCurrentClocksEventReasons` bitmask (`0x001..0x400`, `0` if none/unavailable) |

## `presentmon` & `etw_samples` Schemas

- **`presentmon`**: `cpu_start_qpc` (`BIGINT`), `frame_time_ms`, `cpu_busy_ms`, `cpu_wait_ms`, `gpu_latency_ms`, `gpu_time_ms`, `gpu_busy_ms`, `gpu_wait_ms`, `display_latency_ms` (`DOUBLE`), `present_mode` (`VARCHAR`), `dropped` (`INTEGER`, `0`/`1`).
- **`etw_samples`**: `qpc_ticks` (`BIGINT`), `tid` (`INTEGER`), `thread_role` (`Main` | `Render` | `JobWorker` | `Other`), `phase_idx` (`INTEGER`), `module` (`UnityPlayer.dll`, `mono-2.0-bdwgc.dll`, `MonoJIT`, `NativeCave`, `DynamicCode`, etc.), `symbol` (`VARCHAR`), `raw_addr` (`VARCHAR`), `is_jit` (`INTEGER`, `1` for `MonoJIT` only, `0` for native PE modules, `NativeCave`, and `DynamicCode`), `is_noise` (`INTEGER`), `weight` (`BIGINT`).

## Pre-Built DuckDB Views (`capture.duckdb`)

| View / Table | Purpose |
|---|---|
| `phases` | Benchmark phase definitions (`phase_idx`, `phase_name`, `is_baseline`, `settle_sec`, `measure_sec`, QPC boundaries) |
| `v_frames_gpu` | All 66 `frames` columns `ASOF LEFT JOIN`ed to `presentmon` on nearest `qpc_ticks` within ±50 ms (columns are `NULL` when PresentMon was not captured) |
| `v_phase_summary` | Per-phase aggregates on measured frames (`is_settle = 0`) joined with `phases`: `phase_idx`, `phase_name`, `is_baseline`, `n`, `mean_dt`, `p50_dt`, `p95_dt`, `p99_dt`, `mean_abs_jitter`, `mean_main_thread`, `mean_main_cull`, `mean_main_draw`, `mean_optic`, `mean_optic_cull`, `mean_optic_draw`, `mean_other_cams`, `mean_stage_early`, `mean_stage_fixed`, `mean_stage_update`, `mean_stage_prelate`, `mean_stage_postlate`, `mean_sim_ms`, `mean_postlate_wait`, `mean_render_thread_ms`, `mean_present_wait_ms`, `mean_vram_local_mb`, `peak_vram_local_mb`, `peak_vram_nonlocal_mb`, `mean_vram_budget_mb`, `mean_gpu_util_pct`, `mean_gpu_clock_mhz`, `peak_gpu_temp_c`, `gpu_throttled_frames`, `gpu_throttle_mask_or`, `mean_shadow_casters`, `mean_draw_calls`, `mean_setpass`, `mean_batches`, `mean_skinned_meshes`, `scoped_frac`, `max_distant_shadow_rem`, `gc_frames`, `max_cam_turn`, `cloud_min`, `cloud_max`, `bots_alive_mean`, `bots_alive_min`, `bots_alive_max`, `p50_cpu_busy`, `p50_cpu_wait`, `p50_gpu_busy`, `p50_gpu_wait`, `p50_gpu_time`, and `p50_display_latency` |
| `v_etw_hotspots` | Noise-filtered (`is_noise = 0`) ETW samples joined with `phases` and grouped by `(phase_idx, thread_role, module, symbol)`, exposing `phase_idx`, `phase_name`, `is_baseline`, `thread_role`, `module`, `symbol`, `is_jit`, `samples`, and `pct_role` (% of that thread role's samples in that phase) |

## Parsing `report.json` and `smoke_summary.json`

### Key Top-Level Fields in `report.json`

- `capture_id`, `capture_dir`, `qpc_freq`, `is_headless`: capture name, absolute path, hardware QPC tick frequency, and headless-runtime flag.
- `verdict`: `{"classification": "CPU-Main" | "CPU-Render" | "GPU-Bound" | "Stutter/GC-Bound" | ..., "reasons": [...]}`.
- `overall`: capture-wide frame/stage/camera/counter/PresentMon summary (including `fps_p50`, `fps_mean`, `p50_main_thread`, `mean_sim_ms`, `mean_postlate_wait`, `dropped_frames`).
- `confounds`: dictionary of boolean warning flags (`camera_turn_warn`, `clouds_crossed_0_4`, `clouds_range_warn`, `clouds_intentional_mutation`, `sun_shadows_inactive_clouds`, `sun_shadows_inactive_warn`, `gc_warn`, `bots_swing_warn`, `etw_noise_warn`, `baseline_drift_warn`, `engine_burst_warn`) alongside numeric details (`max_cam_turn_deg`, `cloud_min`, `cloud_max`, `cloud_range`, `mean_shadow_casters`, `max_distant_shadow_rem`, `gc_frames`, `gc_gen0_total`, `bots_min`, `bots_max`, `bots_swing`, `etw_noise_samples`, `etw_alttab_samples`, `etw_stackwalk_samples`, `baseline_stability`, `transient_bursts`).
- `phases_summary`: rows from `v_phase_summary`.
- `ab_diffs`: list of flanking-baseline A/B comparisons (`phase_idx`, `name`, `flanking_baselines`, `flank_spread_ms`, `n_test`, `test_p50_ms`, `base_p50_ms`, `delta_median_ms`, `ci95_lo_ms`, `ci95_hi_ms`, `delta_p95_ms`, `test_jitter_ms`, `base_jitter_ms`, `delta_jitter_ms`, `jitter_ratio`, `delta_cpu_busy_ms`, `delta_gpu_ms`, `delta_main_total_ms`, `delta_optic_total_ms`, `delta_shadow_casters`, `delta_draw_calls`, `delta_setpass`, `flags`: `["BASELINE_DRIFT", "SAWTOOTH_JITTER", "ENGINE_BURST"]`).
- `scoped_split`: present automatically when both `is_scoped = 0` and `is_scoped = 1` have `>= 20` frames.
- `bot_scaling_ols`: OLS regression coefficients (`intercept`, `bots_alive`, `bots_combat`, `bots_visible`, `shadow_casters`, `r2`, `n`) when sufficient variance exists.
- `etw_hotspots`, `etw_phase_deltas`, `etw_butterfly_summary`: per-role hotspots, A/B ETW phase movers, and exclusive call-tree summary.
- `domains`: summarized `shadows`, `bots`, `harmony`, `leaks`, `errors`, `ui`, `mipstreaming`, `culling`, `memory`, `hangs`, `session_raids`, `probes`, `events`, and `harvest` snapshots (plus key previews for other `snapshots/*.json` files).

### Key Top-Level Fields in `smoke_summary.json`

Written by `.\telem.ps1 smoke`:

- Top-level metadata: `smoke_dir`, `location`, `bot_amount`, `difficulty`, `duration_budget_sec`, `is_admin`, `is_headless`, `timeline_samples`, `peak_mono_heap_mb`, `peak_mono_stage`, `gc_mode_transitions`, `stage_digests`, `harvest`.
- `stages`: dictionary of `menu_ui`, `raid_load` (`transition_sec`, `stall_count`, `max_stall_s`), `bots_pause_ab`, `midraid_bots`, `lateraid_bots`, `raid_unload` (`transition_sec`, `stall_count`, `max_stall_s`).
- `heap_slope`: OLS Mono heap slope across endurance (`samples`, `duration_s`, `start_mb`, `end_mb`, `delta_mb`, `slope_mb_per_sec`, `slope_mb_per_min`).
- `ui_captures`: `menu`, `raid_early`, `raid_mid` `RectTransform` and rebuild counts.
- `probes`: `early_bot_update`, `early_physics_casts`, `early_shadow_hooks`, `late_bot_update`, `late_physics_casts`.
- `mipstreaming`: `raid_early` and `post_raid` VRAM/mipmap streaming summaries.
- `post_raid`: `leaks` (`plugins_scanned`, `total_assemblies`, `assemblies_truncated`, `leaks[]`), `resource_deltas`, `errors_unique`, `errors_total`, `gc_mode_flips`, `harmony_collisions`, `harmony_gshared`, `mipstreaming`.

## Querying & Scripting Examples

- **SQL cookbook**: See [`examples/sql/cookbook.sql`](../examples/sql/cookbook.sql) - run any query via `.\telem.ps1 sql latest "<SQL>"` or `duckdb <capture_dir>\capture.duckdb`.
- **Python parser**: See [`examples/scripts/parse_report.py`](../examples/scripts/parse_report.py) - zero-dependency script reading `report.json` and calling `duckdb.exe` to extract top hotspots and validate regression budgets.
- **Direct Parquet analysis**: `frames.parquet`, `presentmon.parquet`, and `etw_samples.parquet` are standard ZSTD-compressed Apache Parquet files readable by DuckDB, Polars, Pandas, or PyArrow directly.
