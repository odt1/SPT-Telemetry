# Architecture (v2.0)

`SPT-Telemetry` v2.0 is built around a **single shared C# core** (`Shared/Telemetry.Shared.csproj`, multi-targeted to `netstandard2.1` + `net10.0`) powering both the in-game BepInEx client plugin (`Client/`, `ODT-Telemetry.dll`) and the **self-contained NativeAOT host executable** (`Host/`, `telem.exe`). Every DTO, heuristic threshold, signal detector, known-issue rule, Markdown renderer, and offline HTML renderer lives in one place, eliminating client/host schema drift and removing the legacy Python/DuckDB runtime dependency.

```mermaid
flowchart LR
    subgraph Shared["Telemetry.Shared (netstandard2.1 + net10.0)"]
        DTO["BundleSummary & Wire DTOs (SnakeCaseLower)"]
        HEU["DiagHeuristics + SignalAnalyzer + KnownIssuesEngine"]
        REN["SummaryMarkdownRenderer + ReportHtmlRenderer"]
    end

    subgraph Game["EscapeFromTarkov.exe (Unity 2022.3.43f1 / Mono)"]
        PRE["ODT-Telemetry.Preloader.dll (BepInEx/patchers, early boot)"]
        HW["OdtHangWatch.dll (Hang + Crash blackbox.bin + D3D11 GPU Probe)"]
        AP["OdtAllocProf.dll (Mono BDWGC alloc hook)"]
        RR["RingRecorder (70-col 36k ring) + SessionHeartbeatRing (1 hr)"]
        DOM["11x ITelemetryDomain + SessionRaidLedger + SessionHistoryStore"]
        BR["BenchRunner (A/B + camera_pan + screenshots)"]
        GP["GpuProbeRunner (4-frame D3D11 TS + ComputeBuffer callers)"]
        SP["SurgicalProbeRunner (time-boxed Harmony)"]
        RSB["ReplaySnapshotBundler + PrivacyScrubber (F10 + Auto CrashReport zip)"]
        HTTP["LoopbackServer (opt-in 127.0.0.1:7777)"]
        PRE --> HW
        RR --> RSB
        DOM --> RR
        DOM --> RSB
        GP --> HW
        HTTP --> DOM
        HTTP --> BR
        HTTP --> GP
        HTTP --> SP
        HTTP --> AP
        Shared --> RSB
    end

    subgraph Host["telem.exe (NativeAOT win-x64, zero runtime deps)"]
        CS["CaptureStore (dir / .zip / raw logs)"]
        FOR["DiffEngine + WaitsAndExplain + LogAndTimelineQuery + CrashSymbolizer"]
        ORC["LiveOrchestrator (capture / bench / gpuprobe / smoke / watch / harvest)"]
        CS --> FOR
        Shared --> FOR
        ORC <--> HTTP
    end
```

## 1. Shared C# Library (`Shared/Telemetry.Shared.csproj`)

`Telemetry.Shared` compiles to both `netstandard2.1` (deployed alongside `ODT-Telemetry.dll` as `ODT-Telemetry.Shared.dll`) and `net10.0` (linked directly into NativeAOT `telem.exe` with zero trim/AOT warnings):

- **`Contracts/TelemetryModels.cs`**: Canonical `BundleSummary`, `FrameSummaryDto`, `MemorySummaryDto`, `Finding`, `CrashRawRecord`, `GpuProbeResultDto`, `SubsystemSuspectsDto`, `SessionDeltaSummary`, and `SessionHeartbeatRow`. Wire compatibility between Client (`Newtonsoft.Json` `SnakeCaseNamingStrategy`) and Host (`System.Text.Json` `TelemetryJsonContext` with `SnakeCaseLower`) is enforced by `SharedV2Tests`.
- **`Analysis/DiagHeuristics.cs`**: Single source of truth for mip-streaming calibration, culling/memory thresholds, `ObjectsFactory` pool staleness/zombie rules, duplicate RenderTexture grouping, ragdoll/physics anomalies, `COROUTINE_KILLED` stack detection, benign error noise filtering, and 18-subsystem Harmony classification (plus `Other`).
- **`Analysis/SignalAnalyzer.cs`**: Pure-C# universal signal detectors running on every `frames.csv`: continuous periodic frametime wave detection (FFT/autocorrelation, e.g., catching a 203 ms / 4.9 Hz wave), sustained step-change detection (>= 2 s regime shifts), periodic micro-stutter chains, top-5 spike extraction, and downsampled chart series for `REPORT.html`.
- **`Analysis/KnownIssuesEngine.cs` + `Resources/known_issues.json`**: Declarative offline rules engine evaluating installed client/server mods, config values, Harmony collisions, error signatures, and hardware/OS hazards (for example `HollywoodFX` + `RagdollKinetics`, `EngineFixes` + `Smoothie`, `ModProfiler` left active, SVM present, low-core CPU affinity, `AutoEmptyWorkingSet`, and `COROUTINE_KILLED` fatal mod errors).
- **`Rendering/SummaryMarkdownRenderer.cs` & `ReportHtmlRenderer.cs` + `Resources/report_template.html`**: Generates the slim inverted-pyramid `SUMMARY.md` and the single-file offline dark-mode `REPORT.html` (XSS-safe JSON embedding, zero CDN/network requests, symptom filter, SVG charts, searchable tables).

## 2. Universal 3-Layer Crash Watchdog (Windows + Linux/Wine/Proton)

1. **Layer 1 - Early-Boot Preloader (`Preloader/CrashPreloader.cs` -> `BepInEx/patchers/ODT-Telemetry.Preloader.dll`)**: Runs before any plugin's `Awake()`. Resolves and loads `OdtHangWatch.dll` via `LoadLibraryW` (avoiding `DllImport` search-path traps), initializes the 64 KB file-backed memory-mapped `blackbox.bin`, registers a public BepInEx `ILogListener` to record each plugin load (`Loading [Name Version]`) into the black box without touching fragile Chainloader internals or Harmony, and seeds the phase as `preloader_init`.
2. **Layer 2 - Native Win32 Crash Handler (`Native/hangwatch_crash.c`, compiled into `OdtHangWatch.dll`)**: Maintains the lock-free 64 KB mmap `blackbox.bin` (ring of breadcrumbs, phase, map, active plugin, frame, RAM/VRAM vitals, `clean_exit` flag). Registers ONLY a chained `SetUnhandledExceptionFilter` (re-chained after Unity/Mono initialization via `OdtCrash_RechainHandlers`, strictly NEVER VEH or VCH because Mono's VEH returns `EXCEPTION_CONTINUE_EXECUTION` on managed `NullReferenceException`s, which triggers VCH on normal handled NREs). On fatal crash, walks the faulting stack with `UNWIND_INFO`, captures registers, module list, and the 32 bytes around `RIP`, and writes `captures/crash_raw_<ts>.json` directly via Win32 `CreateFileW`/`WriteFile` without allocating or calling Mono.
3. **Layer 3 - Next-Launch Auto-Bundling & Offline Symbolization**: On clean shutdown (`OnApplicationQuit`), `Plugin.cs` marks `clean_exit = 1`. On the next launch, if `blackbox.bin` shows an unclean prior exit or an unpackaged `crash_raw*.json` exists, `ReplaySnapshotBundler.PackagePriorCrashReport` automatically packages `CrashReport-<ts>.zip` (including `SUMMARY.md`, `REPORT.html`, `crash_raw.json`, `Player-prev.log`, and recent logs) and flashes a HUD toast. Offline, `telem crash <zip|crash_raw.json>` symbolizes every native frame via WDK `dbghelp.dll` (offline `srv*C:\symbols`), disassembles the faulting instruction bytes via `Iced`, and queries Windows Event Log Event 4101 (`Display` / `nvlddmkm` / `amdkmdag`) for GPU TDR attribution.

## 3. Shared Hardware QPC Clock & 70-Column Flight Recorder (`RingRecorder` + `SessionHeartbeatRing`)

- Every timestamp calls `kernel32.dll!QueryPerformanceCounter` (`Client/Core/QpcClock.cs`), aligning `frames.csv`, `events.jsonl`, `phases.json`, `ODT-SPT-Telemetry` ETW markers (`{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}`), PresentMon, and D3D11 GPU probe timestamps on one hardware clock.
- `RingRecorder` keeps 36,000 preallocated zero-alloc `FrameSample` structs (70 columns: 66 v1 columns plus `physics_bodies`, `physics_sim_active`, `bots_dormant`, `first_chance_exc_rate`).
- `SessionHeartbeatRing` (`Client/Core/SessionHeartbeat.cs`) records 360 snapshots at 10-second intervals (1 full hour, ~30 KB) of FPS p50/p95, private RAM, Mono heap, DXGI local/non-local VRAM, loaded AssetBundles, `ObjectsFactory` pools, mip uploads, bots, physics bodies, and real error count, saved as `session_heartbeat.csv` on `F10`.
- `SessionHistoryStore` (`Client/Core/SessionHistoryStore.cs`) persists compact plugin & `.cfg` hash snapshots to `session_history.jsonl` (last 20 sessions) so every report highlights mods added/removed/updated and configs changed since the last clean session.

## 4. Per-Stage D3D11 GPU & `ComputeBuffer` Profiler (`Native/hangwatch_gpu.c` + `GpuProbeRunner.cs`)

- Discovers the live `ID3D11Device` and `ID3D11DeviceContext` directly from a 1x1 `Texture2D.GetNativeTexturePtr()` (`ID3D11Texture2D::GetDevice` -> `GetImmediateContext`) without hooking DXGI or `Present()`.
- Maintains a 4-frame non-stalling `D3D11_QUERY_TIMESTAMP` + `D3D11_QUERY_TIMESTAMP_DISJOINT` ring (never calls `Flush()` or blocks on frame N), emitting paired begin/end `CommandBuffer.IssuePluginEventAndData` markers around every camera `CameraEvent` stage and each active `CommandBuffer` pass, plus RenderThread QPC timing (`rt_cpu_ms`).
- Optionally attaches time-boxed vtable wrappers on `ID3D11DeviceContext` (`Dispatch`, `DispatchIndirect`, `Draw*`, `Map`, `UpdateSubresource`, `CopyResource`, `CopySubresourceRegion`, `CSSetUnorderedAccessViews`) to attribute dispatches, draw calls, upload/readback bytes, staging CPU ms, and UAV read-after-write hazards to the exact active pass, paired with managed Harmony attribution for `ComputeBuffer.SetData`/`GetData` and `CommandBuffer.DispatchCompute`. Unhooks cleanly when the probe ends.

## 5. Pluggable Domains (`ITelemetryDomain`) & Hardened `LiveInspector`

Eleven built-in domains register snapshots, actions, mutators, and probes in `TelemetryRegistry`:

1. **`CoreDomain`**: `mods` (with `native_hooks` + `install_hygiene`), `configs` (full dump + `changed_only=true`), `player_state`, `core/set_config`, hardened batched `core/inspect` (`LiveInspector.cs`: `queries[]`, `include_non_public`, `max_items`, bracket indexing, `<destroyed Type>`, `instance_id`/`scene`, fuzzy member suggestions), `core/screenshot`, `core/modprofiler`, global `ConfigFile.SettingChanged` event audit, 2 Hz DXGI/NVML polling, and `ModOwnership`.
2. **`RenderShadowsDomain`**: `shadows`, `scene` (with per-camera `temporal_state` jitter/motion-vector/SSAA audit and `DuplicateRenderTextures` anomaly detection), `weather/*`, `unity:QualitySettings.*` / `eft:*` mutators, `shadow_hooks` probe.
3. **`MipStreamingDomain`**: `mipstreaming` with a 120-slot 2 Hz rolling mip upload ring (true 10 s / 60 s upload rates), `dormant_nonstream_mb`, `budget_minus_desired_mb`, 1P weapon mips, GPU-driven census, and `TextureQuadTree` audit.
4. **`CullingDiagDomain`**: `culling` with PerfectCulling, `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, and `DisablerCullingObject` indoor/lock vs camera state mismatch detection.
5. **`MemoryDiagDomain`**: `memory` with Win32/DXGI/GC/`AssetBundle` census, `ObjectsFactory` pools + `DependencyGraph` (`stale_cross_raid_total`, `zombie_total`), `PhysicsExtensions` + active `Cloth` census, `EnvironmentManagerBase`, `mod_contributors` (zero-dep reflection convention), and EngineFixes 0.30.0 health.
6. **`RaidControlDomain`**: `raid/pose`, `raid/freeze_cam`, and `raid/ads` for reproducible benchmark positioning and scoped/unscoped toggles.
7. **`MenuAutomationDomain`**: `menu/state`, `menu/leave_raid`, and `menu/start_raid` (safely supports launching from `HideoutGame`, as `TarkovApplication.LoadMapAndData` automatically unloads the Hideout).
8. **`BotsDomain`**: `bots` with `OnPlayerDeadStatic` death ring, 2 Hz `physics_bodies`/`physics_sim_active`/`bots_dormant` (ORBIT cached delegate), `active_ragdolls` spinning/floating weapon checks, `LookSensor.HeadPoint` staleness (`SAIN_VISION_COROUTINE_DEAD`), FIKA `ObservedPlayerView` fallback, `bots/*` actions, and `bot_update`/`physics_casts` probes.
9. **`HarmonyAuditDomain`**: `harmony` emitting `all_targets`, `same_type_overlaps`, `subsystem_suspects` (18 named engine subsystems plus `Other` + cached IL API touch scanning), collisions, `gshared` hazards, and async transpilers.
10. **`LeakWatchdogDomain`**: `errors` (depth<=1 `throwing_frame_patchers` vs depth>=2 `ancestor_dmd_patchers`, multiline NLog echo dedupe, head-10/tail-6 stack truncation, `UnityEngine (native)` attribution, `is_noise`/`kills_coroutine`, `FirstChanceException`/`UnobservedTaskException`), `leaks` (uncapped Phase 0 targeted high-risk `ServerAirDrop`/singleton pre-pass -> `UNION_CRASH_HAZARD_SERVER_AIRDROP`, plus budgeted Phase 1/2 plugin scans with `LEAK_SCAN_TRUNCATED`), and `watchdogs/clear_errors`.
11. **`UiDiagDomain`**: `ui` and `ui/capture` for root `Canvas` ownership and layout rebuild hotspot attribution.

Four dedicated time-boxed runners sit alongside these domains: **`BenchRunner`** (flanking-baseline A/B runner with `camera_pan` deterministic trajectory + paired per-phase `capture_screenshots`), **`GpuProbeRunner`** (4-frame D3D11 GPU timestamp + `ComputeBuffer` caller profiler), **`SurgicalProbeRunner`** (time-boxed Harmony method profiler), and **`AllocProfilerRunner`** (time-boxed `OdtAllocProf.dll` Mono BDWGC allocation profiler).

## 6. Self-Contained NativeAOT Host (`Host/Telem.Cli.csproj` -> `telem.exe`)

`telem.exe` compiles via .NET 10 NativeAOT (~11.4 MB single executable, ~23 ms startup, zero AOT/trim warnings) and replaces all legacy Python scripts:

- **`Store/CaptureStore.cs`**: Transparent `CaptureHandle` reading unzipped directories, `.zip` archives (including raw-log-only zips), bare capture names, and `latest[~N]` aliases, auto-unwrapping HTTP response envelopes and projecting legacy 56/66-column CSVs into the 70-column v2 schema.
- **`Forensics/DiffEngine.cs` & `TriageEngine.cs`**: Covariate-matched A/B diff (`telem diff`) and multi-zip chronological triage (`telem triage`).
- **`Forensics/WaitsAndExplainEngine.cs`**: Spike-frame explanation (`telem explain`), ETW CSwitch/wait-chain analysis (`telem waits`), ETW butterfly rollup (`telem butterfly`), and optional `duckdb.exe` SQL pass-through (`telem sql`).
- **`Forensics/LogAndTimelineQuery.cs`**: Fast offline drill-downs (`logs`, `timeline`, `errors`, `harmony`, `configs`, `snap --from`).
- **`Forensics/CrashSymbolizer.cs`**: Offline PDB symbolization (`dbghelp.dll`), `Iced` x64 instruction disassembly, and Windows Event 4101 TDR lookup (`telem crash`).
- **`Orchestration/LiveOrchestrator.cs`**: Live `capture`, `bench` (with GPU clock confound check), `gpuprobe`, `smoke`, `watch`, and `harvest`.
