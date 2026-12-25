# Data Schema & Parsing Guide (v3.0 / SPT 5.0)

Every capture folder or `.zip` under `<SPT5_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` is self-contained and readable directly by humans (`SUMMARY.md`, `REPORT.html`), `telem.exe` (zero Python or DuckDB required), or optional SQL (`telem sql`). Legacy SPT 4.1 bundles remain 100% readable offline.

## Capture & Replay Bundle Layout

| File / Folder | Producer | Description |
|---|---|---|
| `SUMMARY.md` | `SummaryMarkdownRenderer` (`Telemetry.Shared`) | Inverted-pyramid plain-English triage card: hardware/affinity, prioritized Key Findings (`known_issues.json` + universal signal rules + IL2CPP patch-health rules), What Changed Since Last Clean Session, performance/memory/Boehm/CoreCLR/Il2CppPool/VRAM/pool/mip snapshot, `IL2CPP Runtime / Patch Health` (`ModulePatch.Missing`, `SharedBodyGuard`, `[InlinedInto]`, `ClassInjector`), top real errors (`COROUTINE_KILLED` flagged), recent timeline, sampled per-mod CPU, Subsystem Suspects, cross-raid ledger, and previous session / crash summary |
| `REPORT.html` | `ReportHtmlRenderer` (`Telemetry.Shared`) | Self-contained offline dark-mode HTML dashboard (zero CDN/network requests, XSS-safe embedded `BundleSummary` JSON, symptom picker, interactive frametime + 1-hour session heartbeat charts including CoreCLR heap & `Il2CppObjectPool` live counts, `SetPass` fallback on Unity 6, IL2CPP patch health badge, searchable configs/Harmony/errors, copyable Discord/GitHub summary) |
| `frames.csv` | `RingRecorder` | 70-column per-frame telemetry on hardware QPC ticks (legacy 56/57/66-column captures auto-project safe defaults) |
| `session_heartbeat.csv` | `SessionHeartbeatRing` | 19-column, 1-hour rolling 10-second heartbeat ring (360 slots, ~32 KB) adding `coreclr_heap_mb` and `il2cpp_pool_live` (backwards-compatible with legacy 17-column 4.1 CSVs) |
| `events.jsonl` | `EventBus` | QPC-stamped discrete events (screen/phase flips, `ConfigFile.SettingChanged`, `OnPlayerDeadStatic`, rate-limited errors, GCMode flips, hitches, replay flushes, `TelemetryBus.EmitEvent`, leak scans) |
| `status.json` / `replay_manifest.json` | `ReplaySnapshotBundler` | Live status, hardware/display/affinity/`eft_graphics`/`eft_game`/`wine_proton`/memory/VRAM summary, sibling `SPT_Runtime\user\mods` inventory, and session diff |
| `snapshots/*.json` | `ReplaySnapshotBundler` / `LiveOrchestrator` | All 17 built-in domain snapshots (`mods`, `configs`, `player_state`, `il2cpp`, `ue`, `shadows`, `scene`, `mipstreaming`, `culling`, `memory`, `bots`, `harmony`, `leaks`, `errors`, `hangs`, `session_raids`, `ui`), optional `gpuprobe.json`, plus `ext_<name>.json` for every `TelemetryBus`-registered external snapshot |
| `crash_raw.json` | `OdtHangWatch.dll` (`hangwatch_crash.c`) | Written directly from native Win32 on fatal unhandled crash: exception code/name, fault address, registers, 32 instruction bytes around `RIP`, raw stack frames + module list, `blackbox.bin` breadcrumbs, active plugin, phase, and Wine/Proton marker; symbolized offline by `telem crash` |
| `phases.json` | `BenchRunner` | Executed A/B phase schedule with settle/measure QPC boundaries, mutations, `unity_explorer_ui_open` confound flag, optional `camera_pan`, and per-phase screenshot paths |
| `presentmon.csv` / `trace.etl` / `etw_butterfly.json` | Optional `PresentMon` / `wpr` | Optional hardware CPU/GPU busy timings, Windows 1 kHz ETW trace (including CoreCLR `.NET 10` JIT/Loader rundown), and live-resolved IL2CPP/NativeCave/PDB butterfly rollup |
| `logs/` | `ReplaySnapshotBundler` | Head+tail preserved, consecutive duplicate spam-collapsed copies of `LogOutput.log`, `Player.log`, `Player-prev.log`, SPT 5.0 **`tushonka.log` & `tushonka.fault.*.log`**, latest EFT `Logs/log_*/*.log`, and sibling server `SPT_Runtime\user\logs\spt\*.log` tail |
| `<capture_id>.zip` / `CrashReport-<ts>.zip` | `ReplaySnapshotBundler` | Privacy-scrubbed shareable archive written alongside captures (`Archive Replay As Zip = true`, `Scrub Personal Paths And Profile IDs = true`) |

## `frames.csv` Schema (70 Columns)

All floating-point timings are in **milliseconds** (`-1` marks unavailable counters). On Unity 6 Release builds, `draw_calls` may read `-1` while `setpass`, `shadow_casters`, and `skinned_meshes` remain populated; `SUMMARY.md`, `REPORT.html`, and `BenchRunner` automatically fall back to `SetPass` when `draw_calls` is `-1`.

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
| `draw_calls` | `INTEGER` | `Draw Calls Count` (`-1` when unavailable on Unity 6 Release; use `setpass`) |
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
| `gc_gen0_delta` | `INTEGER` | GC collections completed on this frame (`>0` = CoreCLR Gen0 or Boehm GC pause frame) |
| `mono_heap_mb` | `DOUBLE` | Game Boehm GC used heap (`il2cpp_gc_get_used_size`) in MiB (column name preserved for schema compatibility with 4.1 bundles) |
| `gc_mode` | `INTEGER` | `1` = `GarbageCollector.Mode.Enabled`, `0` = `Disabled` or `Manual` |
| `is_scoped` | `INTEGER` | `1` when aiming through a PiP optic, `0` otherwise |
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

### Bots, Animators & Extra Counters (Columns 46-57, 2 Hz)

| Column | Type | Meaning |
|---|---|---|
| `bots_alive`, `bots_active`, `bots_combat`, `bots_visible` | `INTEGER` | Live bot counts across AI states |
| `bots_30m`, `bots_80m` | `INTEGER` | Bots within 30 m / 80 m of the local player |
| `bots_loading`, `bots_delayed` | `INTEGER` | Pending bot spawner queue depths |
| `ragdolls_active`, `animators_active` | `INTEGER` | Active ragdoll physics bodies and enabled bot animators |
| `smoothie_lod_skipped` | `INTEGER` | Legacy compatibility slot (`0` on SPT 5.0) |
| `distant_shadow_rem` | `INTEGER` | Remaining `DistantShadow` queue items (`-1` if absent) |

### Render Thread, Present Wait & 2 Hz GPU/VRAM Telemetry (Columns 58-66)

| Column | Type | Meaning |
|---|---|---|
| `render_thread_ms` | `DOUBLE` | Unity `ProfilerRecorder("Render Thread")` frame time in ms (`-1` if unavailable) |
| `stage_present_wait_ms` | `DOUBLE` | `FinishFrameRendering` / `PresentAfterDraw` duration minus cameras rendered inside that span |
| `vram_local_mb`, `vram_nonlocal_mb`, `vram_budget_mb` | `DOUBLE` | 2 Hz DXGI 1.4 local dedicated VRAM, shared RAM spillover, and OS budget in MiB (`-1` if unavailable) |
| `gpu_util_pct`, `gpu_clock_mhz`, `gpu_temp_c`, `gpu_throttle_mask` | `INTEGER`/`UBIGINT` | 2 Hz NVML GPU utilization %, clock MHz, temp C, and throttle bitmask (`-1`/`0` if unavailable) |

### Physics, Dormancy & Exception Rate Telemetry (Columns 67-70, 2 Hz)

| Column | Type | Meaning |
|---|---|---|
| `physics_bodies` | `INTEGER` | Active `PhysicsExtensions.UpdateController._rigidbodies` count (`-1` if unavailable) |
| `physics_sim_active` | `INTEGER` | `1` when `PhysicsExtensions.Simulation.CanRunSimulate` is true, `0` otherwise (`-1` if unavailable) |
| `bots_dormant` | `INTEGER` | Dormant bot count (`-1` if unused) |
| `first_chance_exc_rate` | `INTEGER` | Swallowed `AppDomain.FirstChanceException` count per second over the last 0.5 s window (`-1` if unavailable) |

## `session_heartbeat.csv` Schema (19 Columns, 10 s x 360 Slots)

`utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total,coreclr_heap_mb,il2cpp_pool_live`

On SPT 5.0, `mono_used_mb` holds the Boehm GC used heap in MiB, `coreclr_heap_mb` holds the CoreCLR `.NET 10` managed heap (`GC.GetTotalMemory(false)`) in MiB, and `il2cpp_pool_live` holds live `Il2CppObjectPool.s_cache` managed wrappers. Legacy 17-column 4.1 heartbeat CSVs parse cleanly with `-1` defaults for the last two columns.

## Canonical `BundleSummary` JSON (`telem report <cap> --json`)

All JSON keys use `snake_case` (`SnakeCaseLower`):

- `schema_version`, `source_kind` (`"replay"` | `"capture"` | `"crash"` | `"triage"` | `"raw_logs"`).
- `system`: `capture_id`, `captured_utc`, `map`, `in_raid`, `is_headless`, `eft_version`, `unity_version`, `telemetry_version`, `os_version`, `wine_proton`, `cpu`, `cpu_logical_cores`, `active_logical_cores`, `process_affinity_mask`, `gpu`, `gpu_vram_mb`, `gpu_api`, `system_ram_mb`, `display_resolution`, `fps_limit`, `client_mods_count`, `server_mods_count`, `native_hooks[]`.
- `frames`: `count`, `duration_sec`, `mean_dt_ms`, `p50_dt_ms`, `p95_dt_ms`, `p99_dt_ms`, `max_dt_ms`, `fps_p50`, `fps_p95`, `main_thread_p50_ms`, `render_thread_p50_ms`, `stage_*_mean_ms`, `gc_gen0_frames`, `scoped_split` (`unscoped_p50_ms`, `scoped_p50_ms`, `delta_p50_ms`), `draw_calls_mean`, `setpass_mean`, `gpu_util_mean_pct`, `gpu_clock_median_mhz`.
- `memory`: `process_private_mb`, `mono_used_mb` (Boehm on SPT 5.0), `coreclr_heap_mb`, `il2cpp_pool_live`, `il2cpp_pool_displaced`, `class_injector_count`, `dxgi_local_mb`, `dxgi_budget_mb`, `dxgi_nonlocal_mb`, `gc_mode`, `asset_bundles_loaded`, `objects_factory_pools_total`, `objects_factory_stale_cross_raid`, `objects_factory_zombies`, `mip_budget_mb`, `mip_desired_mb`, `mip_current_mb`, `mip_dormant_nonstream_mb`, `mip_upload_rate10s`, `duplicate_rt_groups`, `active_cloth_count`.
- **SPT 5.0 IL2CPP patch-health fields**: `module_patch_missing[]`, `shared_body_guard_active_count`, `shared_body_guard_skipped_calls`, `inlined_patched_targets_count`.
- `findings[]`, `step_transitions[]`, `periodic_waves[]`, `periodic_spikes[]`, `top_spikes[]`, `top_errors[]`, `subsystem_suspects[]`, `harmony_collisions[]`, `mod_cpu_summary[]`, `session_raids[]`, `timeline[]`, `session_heartbeat[]`, `session_delta`, `present_mon`, `crash`, `gpu_probe`, `mods[]`, `configs[]`.

## Ad-Hoc SQL (`telem sql`)

When optional `duckdb.exe` is on `PATH`, run `.\telem.exe sql <cap> --schema` and `.\telem.exe sql <cap> "<SQL>" [--json]` directly against any folder or `.zip` archive. Ready-to-run queries live in [examples/sql/cookbook.sql](../examples/sql/cookbook.sql).
