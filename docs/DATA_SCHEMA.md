# Data Schema & Parsing Guide (v2.0)

Every capture folder or `.zip` under `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` is self-contained and readable directly by humans (`SUMMARY.md`, `REPORT.html`), `telem.exe` (with zero Python or DuckDB required), or optional SQL (`telem sql`).

## Capture & Replay Bundle Layout

| File / Folder | Producer | Description |
|---|---|---|
| `SUMMARY.md` | `SummaryMarkdownRenderer` (`Telemetry.Shared`) | Slim inverted-pyramid plain-English triage card: hardware/affinity/EngineFixes status, prioritized Key Findings (`known_issues.json` + universal signal rules), What Changed Since Last Clean Session, performance/memory/VRAM/pool/mip snapshot, top real errors (`COROUTINE_KILLED` flagged), recent timeline, sampled per-mod CPU, Subsystem Suspects, cross-raid ledger, and previous session / crash summary |
| `REPORT.html` | `ReportHtmlRenderer` (`Telemetry.Shared`) | Self-contained offline dark-mode HTML dashboard (zero CDN/network requests, XSS-safe embedded `BundleSummary` JSON, symptom picker, interactive frametime + 1-hour session heartbeat SVG charts, searchable full configs, Harmony collision browser, errors/stacks, copyable Discord/GitHub summary) |
| `frames.csv` | `RingRecorder` | 70-column per-frame telemetry on hardware QPC ticks (legacy 56/57/66-column captures auto-project safe defaults) |
| `session_heartbeat.csv` | `SessionHeartbeatRing` | 1-hour rolling 10-second heartbeat ring (360 slots, ~30 KB) recording FPS p50/p95, private RAM, Mono heap, DXGI local/non-local VRAM, loaded AssetBundles, `ObjectsFactory` pools, mip uploads, bots, physics bodies, and real error total |
| `events.jsonl` | `EventBus` | QPC-stamped discrete events (screen/phase flips, `ConfigFile.SettingChanged`, `OnPlayerDeadStatic`, rate-limited errors, GCMode flips, hitches, replay flushes, leak scans) |
| `status.json` / `replay_manifest.json` | `ReplaySnapshotBundler` | Live status, hardware/display/affinity/`eft_graphics`/`eft_game` (`auto_empty_working_set`, `only_physical_cores`)/`wine_proton`/memory/VRAM summary, sibling server mods inventory, and session diff |
| `snapshots/*.json` | `ReplaySnapshotBundler` / `LiveOrchestrator` | Full domain snapshots: `mods.json` (with `native_hooks` + `install_hygiene`), full `configs.json` (+ legacy `configs_changed.json` sidecar), `harmony.json` (with `all_targets`, `same_type_overlaps`, `subsystem_suspects`), `errors.json` (with `throwing_frame_patchers`, `ancestor_dmd_patchers`, `is_noise`, `kills_coroutine`, `first_chance_samples`), `hangs.json`, `session_raids.json`, `bots.json` (with `active_ragdolls`, `recent_deaths`, ORBIT dormancy, SAIN vision staleness), `player_state.json`, `leaks.json` (with `high_risk_prepass`), `mipstreaming.json` (with rolling 10 s/60 s upload ring + `dormant_nonstream_mb`), `culling.json` (with `disabler_culling_audit`), `memory.json` (with `objects_factory`, `dependency_graph`, `physics_extensions`, `cloth`, `environment_manager`, `mod_contributors`), `shadows.json`, `scene.json` (with `temporal_state` + `duplicate_render_textures`), `ui.json`, and optional `gpuprobe.json` |
| `crash_raw.json` | `OdtHangWatch.dll` (`hangwatch_crash.c`) | Written directly from native Win32 on fatal unhandled crash: exception code/name, fault address, registers, 32 instruction bytes around `RIP`, raw stack frames + module list, `blackbox.bin` breadcrumbs, active plugin, phase, and Wine/Proton marker; symbolized offline by `telem crash` |
| `phases.json` | `BenchRunner` | Executed A/B phase schedule with settle/measure QPC boundaries, mutations, optional `camera_pan`, and per-phase screenshot paths |
| `presentmon.csv` / `trace.etl` | Optional `PresentMon` / `wpr` | Optional hardware CPU/GPU busy timings and Windows 1 kHz ETW CPU/CSwitch traces |
| `logs/` | `ReplaySnapshotBundler` | Head+tail preserved, consecutive duplicate spam-collapsed copies of `LogOutput.log`, `Player.log`, `Player-prev.log`, latest EFT `Logs/log_*/*.log`, and sibling server `spt*.log` tail |
| `<capture_id>.zip` / `CrashReport-<ts>.zip` | `ReplaySnapshotBundler` | Privacy-scrubbed shareable archive written alongside captures (`Archive Replay As Zip = true`, `Scrub Personal Paths And Profile IDs = true`) |

## `frames.csv` Schema (70 Columns)

All floating-point timings are in **milliseconds** (`-1` marks unavailable counters).

### Timing & Phase Identity (Columns 1-7)

| Column | Type | Meaning |
|---|---|---|
| `qpc_ticks` | `BIGINT` | Hardware `QueryPerformanceCounter` tick at frame commit (join key for PresentMon, ETW, and `gpuprobe`) |
| `frame` | `INTEGER` | Unity `Time.frameCount` |
| `time_s` | `DOUBLE` | Elapsed seconds since capture start |
| `phase_idx` | `INTEGER` | Benchmark phase index (`0..2K`), or `-1` for non-benchmark captures |
| `is_settle` | `INTEGER` | `1` during phase settle window (excluded from benchmark deltas), `0` during measured window |
| `dt_ms` | `DOUBLE` | Frame-to-frame wall-clock delta in ms (`1000 / dt_ms` = instantaneous FPS) |
| `main_thread_ms` | `DOUBLE` | Unity `ProfilerRecorder("Main Thread")` frame time in ms (1-frame aligned; `-1` if unavailable) |

### Render Counters (Columns 8-12, 1-Frame Aligned)

| Column | Type | Meaning |
|---|---|---|
| `draw_calls` | `INTEGER` | `Draw Calls Count` |
| `setpass` | `INTEGER` | `SetPass Calls Count` |
| `shadow_casters` | `INTEGER` | `Shadow Casters Count` |
| `batches` | `INTEGER` | `Batches Count` |
| `skinned_meshes` | `INTEGER` | `Skinned Mesh Renderers Count` |

### Camera & `PlayerLoop` Breakdown (Columns 13-25)

| Column | Type | Meaning |
|---|---|---|
| `cam_count` | `INTEGER` | Number of cameras rendered this frame (`>1` during PiP scoping or secondary cameras) |
| `main_total_ms`, `main_cull_ms`, `main_draw_ms` | `DOUBLE` | `FPS Camera` total, cull (`onPreCull->onPreRender`), and render submit (`onPreRender->onPostRender`) |
| `optic_total_ms`, `optic_cull_ms`, `optic_draw_ms` | `DOUBLE` | `BaseOpticCamera` (PiP scope) total, cull, and draw submission times (`0` when unscoped) |
| `other_cams_ms` | `DOUBLE` | Sum of all other cameras (icon, reflection, weapon, overlay) |
| `stage_early_ms` | `DOUBLE` | `PlayerLoop.EarlyUpdate` duration |
| `stage_fixed_ms` | `DOUBLE` | `PlayerLoop.FixedUpdate` duration (`Physics.Simulate`, ragdolls) |
| `stage_update_ms` | `DOUBLE` | `PlayerLoop.Update` duration (scripts, bot AI updates, mod `Update()`) |
| `stage_prelate_ms` | `DOUBLE` | `PlayerLoop.PreLateUpdate` duration (animators, IK, `LateUpdate`, arms/physics sync) |
| `stage_postlate_ms` | `DOUBLE` | `PlayerLoop.PostLateUpdate` duration (camera rendering, culling, present submission) |

### GC, Player Pose & Scope State (Columns 26-35)

| Column | Type | Meaning |
|---|---|---|
| `gc_gen0_delta` | `INTEGER` | Gen0 GC collections completed on this frame (`>0` = GC pause frame) |
| `mono_heap_mb` | `DOUBLE` | `Profiler.GetMonoUsedSizeLong()` in MiB |
| `gc_mode` | `INTEGER` | `1` = `GarbageCollector.Mode.Enabled`, `0` = `Disabled` or `Manual` |
| `is_scoped` | `INTEGER` | `1` when aiming through a PiP optic (`OpticCamera` active), `0` otherwise |
| `cam_turn_deg` | `DOUBLE` | Angular camera rotation delta in degrees between frames |
| `pos_x`, `pos_y`, `pos_z`, `yaw`, `pitch` | `DOUBLE` | Player world coordinates and look angles |

### Weather, Sun Shadows & Lighting (Columns 36-45, 2 Hz)

| Column | Type | Meaning |
|---|---|---|
| `sun_alt` | `DOUBLE` | Sun altitude in degrees |
| `clouds` | `DOUBLE` | `WeatherController` cloudiness (`>= 0.4` turns sun shadows off in EFT) |
| `fog`, `rain`, `sun_intensity` | `DOUBLE` | Current fog, rain, and sun light intensity |
| `sun_shadows` | `INTEGER` | `(int)LightShadows` (`0`=None, `1`=Hard, `2`=Soft, `-1`=unknown) |
| `shadow_cascades` | `INTEGER` | Active `QualitySettings.shadowCascades` (`1`, `2`, `4`) |
| `shadow_dist` | `DOUBLE` | Active `QualitySettings.shadowDistance` in meters |
| `lod_bias` | `DOUBLE` | Active `QualitySettings.lodBias` |
| `indoor` | `INTEGER` | `1`=indoor, `0`=outdoor, `-1`=unknown |

### Bots, Animators & Mod Counters (Columns 46-57, 2 Hz)

| Column | Type | Meaning |
|---|---|---|
| `bots_alive`, `bots_active`, `bots_combat`, `bots_visible` | `INTEGER` | Live bot counts across AI states |
| `bots_30m`, `bots_80m` | `INTEGER` | Bots within 30 m / 80 m of the local player |
| `bots_loading`, `bots_delayed` | `INTEGER` | Pending bot spawner queue depths |
| `ragdolls_active`, `animators_active` | `INTEGER` | Active ragdoll physics bodies and enabled bot animators |
| `smoothie_lod_skipped` | `INTEGER` | Optional external LOD-skip counter (`0` when absent) |
| `distant_shadow_rem` | `INTEGER` | Remaining `DistantShadow` queue items (`-1` if absent) |

### Render Thread, Present Wait & 2 Hz GPU/VRAM Telemetry (Columns 58-66)

| Column | Type | Meaning |
|---|---|---|
| `render_thread_ms` | `DOUBLE` | Unity `ProfilerRecorder("Render Thread")` frame time in ms (1-frame aligned; `-1` if unavailable) |
| `stage_present_wait_ms` | `DOUBLE` | `FinishFrameRendering` / `PresentAfterDraw` duration minus cameras rendered inside that span |
| `vram_local_mb` | `DOUBLE` | 2 Hz DXGI 1.4 local dedicated VRAM usage in MiB (`-1` if unavailable) |
| `vram_nonlocal_mb` | `DOUBLE` | 2 Hz DXGI 1.4 non-local (shared RAM spillover) usage in MiB (`-1` if unavailable) |
| `vram_budget_mb` | `DOUBLE` | 2 Hz DXGI 1.4 local VRAM budget in MiB (`-1` if unavailable) |
| `gpu_util_pct` | `INTEGER` | 2 Hz NVML GPU utilization percent (`0..100`, `-1` if unavailable) |
| `gpu_clock_mhz` | `INTEGER` | 2 Hz NVML graphics clock in MHz (`-1` if unavailable) |
| `gpu_temp_c` | `INTEGER` | 2 Hz NVML GPU core temperature in Celsius (`-1` if unavailable) |
| `gpu_throttle_mask` | `UBIGINT` | 2 Hz NVML clocks-event throttle bitmask (`0` if none/unavailable) |

### v2.0 Physics, Dormancy & Exception Rate Telemetry (Columns 67-70, 2 Hz)

| Column | Type | Meaning |
|---|---|---|
| `physics_bodies` | `INTEGER` | Total active `PhysicsExtensions` / ragdoll bodies (`-1` if unavailable) |
| `physics_sim_active` | `INTEGER` | `1` when physics simulation is actively running (`Physics.autoSimulation` or active bodies), `0` otherwise (`-1` if unavailable) |
| `bots_dormant` | `INTEGER` | Dormant bots count via cached ORBIT `IsBotDormant` delegate (`-1` if ORBIT is not loaded) |
| `first_chance_exc_rate` | `INTEGER` | Swallowed `AppDomain.FirstChanceException` count per second over the last 0.5 s window (`-1` if unavailable) |

## `session_heartbeat.csv` Schema (17 Columns, 10 s x 360 Slots)

`utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total`

## Canonical `BundleSummary` JSON (`telem report <cap> --json`)

All JSON keys use `snake_case` (`SnakeCaseLower`):

- `schema_version` (`"2.0"`), `source_kind` (`"replay"` | `"capture"` | `"crash"` | `"triage"` | `"raw_logs"`).
- `system`: `capture_id`, `captured_utc`, `map`, `in_raid`, `is_headless`, `eft_version`, `unity_version`, `telemetry_version`, `os_version`, `wine_proton`, `cpu`, `cpu_logical_cores`, `active_logical_cores`, `process_affinity_mask`, `only_physical_cores_setting`, `auto_empty_working_set`, `gpu`, `gpu_vram_mb`, `system_ram_mb`, `display_resolution`, `fps_limit`, `client_mods_count`, `server_mods_count`, `native_hooks[]`, `engine_fixes_banner`, `engine_fixes_disabled_all`.
- `frames`: `count`, `duration_s`, `p50_dt_ms`, `p95_dt_ms`, `p99_dt_ms`, `max_dt_ms`, `fps_p50`, `main_thread_p50_ms`, `render_thread_p50_ms`, `stage_*_mean_ms`, `present_wait_ge2_pct`, `sawtooth_median_delta_ms`, `lag1_autocorr`, `gc_frames`, `warmup_p50_ms`, `steady_p50_ms`, `unscoped_p50_ms`, `scoped_p50_ms`, `draw_calls_mean`, `gpu_util_mean_pct`, `gpu_clock_median_mhz`.
- `memory`: `process_private_mb`, `mono_used_mb`, `dxgi_local_mb`, `dxgi_budget_mb`, `dxgi_nonlocal_mb`, `gc_mode`, `asset_bundles_loaded`, `objects_factory_pools_total`, `objects_factory_stale_cross_raid`, `objects_factory_zombies`, `mip_budget_mb`, `mip_desired_mb`, `mip_current_mb`, `mip_dormant_nonstream_mb`, `mip_upload_rate_10s`, `duplicate_rt_groups`, `active_cloth_count`.
- `findings[]`, `step_transitions[]`, `periodic_waves[]`, `periodic_spikes[]`, `top_spikes[]`, `top_errors[]`, `subsystem_suspects[]`, `harmony_collisions[]`, `mod_cpu_summary[]`, `raid_ledger[]`, `timeline[]`, `session_heartbeat[]`, `session_diff`, `crash`, `gpu_probe`, `mods[]`, `configs[]`.

## Ad-Hoc SQL (`telem sql`)

When optional `duckdb.exe` is installed on `PATH`, `telem sql <cap> --schema` prints the available tables/CSV views inside `<cap>` (works directly on `.zip` archives by materializing `frames.csv` / `session_heartbeat.csv` / `capture.duckdb` on demand), and `telem sql <cap> "<SQL>" [--json]` runs read-only queries.
