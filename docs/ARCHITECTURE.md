# Architecture (v3.0 - SPT 5.0 IL2CPP + CoreCLR .NET 10)

`SPT-Telemetry` v3.0 is built around a **single `net10.0` shared library** (`Shared/Telemetry.Shared.csproj`) powering both the in-game BepInEx 6 IL2CPP plugin (`Client/`, `ODT-Telemetry.dll`) and the **self-contained NativeAOT host executable** (`Host/`, `telem.exe`). Every DTO, heuristic threshold, signal detector, known-issue rule, Markdown renderer, and offline HTML renderer lives in one place, eliminating client/host schema drift and requiring zero Python or DuckDB runtimes.

```mermaid
flowchart LR
    subgraph Shared["Telemetry.Shared (net10.0)"]
        DTO["BundleSummary & Wire DTOs (SnakeCaseLower)"]
        HEU["DiagHeuristics + SignalAnalyzer + KnownIssuesEngine"]
        REN["SummaryMarkdownRenderer + ReportHtmlRenderer"]
    end

    subgraph Game["EscapeFromTarkov.exe (Unity 6000.5.7f1 IL2CPP + CoreCLR .NET 10)"]
        PRE["ODT-Telemetry.Preloader.dll (BepInEx 6 BasePatcher, early boot)"]
        HW["OdtHangWatch.dll (Hang + Crash blackbox.bin + Backtrace + D3D11 GPU Probe + Native Probe)"]
        SYM["Il2CppSymbolResolver (MethodAddressToToken.db + NativeCaves)"]
        RR["RingRecorder (70-col 36k ring) + SessionHeartbeatRing (19-col, 1 hr)"]
        DOM["14x ITelemetryDomain (17 snapshots, 27 actions) + TelemetryBus"]
        UE["UnityExplorerBridgeDomain (soft reflection + triple-gated ue/eval)"]
        BR["BenchRunner (A/B + camera_pan + screenshots)"]
        GP["GpuProbeRunner (4-frame D3D11 TS + ComputeBuffer callers)"]
        SP["SurgicalProbeRunner (time-boxed ModulePatch + SharedBody guard)"]
        NP["NativeProbeRunner (triple-gated x64 counter/histogram probe + safe peek)"]
        AP["AllocProfilerRunner (CoreCLR .NET 10 EventListener + Boehm/Pool deltas)"]
        RSB["ReplaySnapshotBundler + PrivacyScrubber (F10 + Auto CrashReport zip)"]
        HTTP["LoopbackServer (opt-in 127.0.0.1:7777 + DevSessionOverride)"]
        PRE --> HW
        SYM --> HW
        SYM --> SP
        SYM --> NP
        RR --> RSB
        DOM --> RR
        DOM --> RSB
        UE --> DOM
        GP --> HW
        NP --> HW
        HTTP --> DOM
        HTTP --> BR
        HTTP --> GP
        HTTP --> SP
        HTTP --> NP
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

## 1. Shared Core (`Shared/Telemetry.Shared.csproj`)

Compiles once to `net10.0` (deployed as `ODT-Telemetry.Shared.dll` with the plugin and linked directly into NativeAOT `telem.exe` with zero trim/AOT warnings):

- **`Contracts/TelemetryModels.cs`**: Canonical `BundleSummary` including SPT 5.0 fields (`CoreClrHeapMb`, `Il2CppPoolLive`, `ClassInjectorCount`, `ModulePatchMissing`, `SharedBodyGuardActiveCount`, `SharedBodyGuardSkippedCalls`, `InlinedPatchedTargetsCount`, `SetPassMean`), `CrashRawRecord`, `GpuProbeResultDto`, `SubsystemSuspectsDto`, `SessionDeltaSummary`, and 19-column `SessionHeartbeatRow`.
- **`Analysis/DiagHeuristics.cs`**, **`SignalAnalyzer.cs`**, **`KnownIssuesEngine.cs`**: Pure-C# heuristics, continuous periodic frametime wave detection, sustained step-change detection, covariate-matched perf comparison, and SPT 5.0 IL2CPP patch-health findings (`IL2CPP_MODULE_PATCH_MISSING`, `IL2CPP_SHARED_BODY_GUARD_SKIPPED`, `IL2CPP_INLINED_PATCH_TARGETS`).
- **`Rendering/SummaryMarkdownRenderer.cs`** & **`ReportHtmlRenderer.cs` + `report_template.html`**: Generates `SUMMARY.md` and the offline dark-mode `REPORT.html` dashboard (with `Boehm`/`CoreCLR`/`Il2CppPool` metrics, `SetPass` fallback, and `IL2CPP Patch Health` badge).

## 2. Dual-Runtime IL2CPP + CoreCLR `.NET 10` Client Architecture

- **Plugin host (`Client/Plugin.cs`)**: Inherits BepInEx 6 `BasePlugin`, depends on `[BepInDependency("com.sptushonka.core")]`, registers `TelemetryHostBehaviour : MonoBehaviour(IntPtr)` via `AddComponent<TelemetryHostBehaviour>()`, registers `~` console commands via `ConsoleCommandRegistry.RegisterCommandGroup<TelemetryConsoleCommands>()`, and isolates `telem.dev on` behind an in-memory `DevSessionOverride` flag that never touches `ConfigEntry<bool>.Value`.
- **`Il2CppSymbolResolver` (`Client/Core/Il2CppSymbolResolver.cs`)**: Reads `BepInEx\interop\MethodAddressToToken.db` directly in-process to resolve any `GameAssembly.dll` virtual address or RVA to its C# type/method name with **zero PDBs**, tracks `TelemetryBus`-registered native code caves (`NativeCave!`), resolves `OdtHang_CaptureBacktrace` native caller frames, and reads `Il2CppObjectPool` (`s_cache` / `s_displaced`) and Boehm GC (`il2cpp_gc_get_used_size` / `heap_size`).
- **`AllocProfilerRunner` (`Client/Core/AllocProfilerRunner.cs`)**: Replaces legacy Mono `OdtAllocProf.dll` with a pure-managed CoreCLR `.NET 10` `EventListener` subscribing to `Microsoft-Windows-DotNETRuntime` (`GCAllocationTick`, `GCStart`, `ExceptionThrown`) strictly during `telem alloc`, paired with Boehm GC and `Il2CppObjectPool` deltas (`0%` idle overhead).
- **`TelemetryBus` (`Client/Core/TelemetryBus.cs`)**: Public static extensibility API (`RegisterSnapshot`, `RegisterAction`, `RegisterMutator`, `RegisterCaveRange`, `EmitEvent`, `EmitEtwMarker`) plus zero-dependency reflection auto-discovery (`GetTelemetryState()` / `RegisterTelemetrySnapshots(...)`). External snapshots automatically export to `snapshots/ext_<name>.json` on `F10`.

## 3. 3-Layer Crash, Freeze & Hitch Watchdog

1. **Early-Boot Preloader (`Preloader/CrashPreloader.cs` -> `BepInEx/patchers/ODT-Telemetry.Preloader.dll`)**: BepInEx 6 `BasePatcher` that loads `OdtHangWatch.dll` via `LoadLibraryW` before any plugin initializes, opens the 64 KB file-backed memory-mapped `blackbox.bin`, and listens to BepInEx logs (`ILogListener.LogLevelFilter`) to record plugin startup breadcrumbs.
2. **Native Win32 Helper (`Native/OdtHangWatch.c`, `hangwatch_crash.c`, `hangwatch_gpu.c`, `hangwatch_nprobe.c` -> `OdtHangWatch.dll`)**: Compiled via MSYS2 UCRT64 `gcc` (`-O2 -Wall -Wextra -Werror`, verified zero `msvcrt.dll` imports). Chains ONLY `SetUnhandledExceptionFilter` (strictly never VEH or VCH, mandatory for both IL2CPP and CoreCLR exception handling), writes `crash_raw_<ts>.json` directly via Win32 file APIs on fatal crashes, exports `OdtHang_CaptureBacktrace` (`RtlCaptureStackBackTrace`), samples main-thread hitches/freezes/bursts off-thread, queries DXGI 1.4 VRAM & NVML GPU counters, runs the 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiler, and provides the triple-gated time-boxed native x64 counter/histogram probe + `ReadProcessMemory` live memory peek (`OdtNProbe_*`).
3. **Next-Launch Auto-Bundling & Offline Symbolization**: Clean shutdown marks `clean_exit = 1`. Unclean exits or `crash_raw*.json` files auto-package into `CrashReport-<ts>.zip` on next launch. Offline `telem crash` resolves `GameAssembly.dll` via `MethodAddressToToken.db` + `System.Reflection.Metadata` (or `methods.tsv`), native DLLs (`dotnet\`, `EscapeFromTarkov_Data\Plugins\x86_64\`, System32) via WDK `dbghelp.dll`, disassembles faulting `RIP` bytes via `Iced`, and queries Windows Event Log Display Event `4101` for GPU TDRs.

## 4. Fourteen Pluggable Domains (`ITelemetryDomain`)

1. **`CoreDomain`**: `mods`, `configs`, `player_state`, `core/*` actions, IL2CPP-aware batched `LiveInspector` (`@ue`/`@camera`/`@player`/`@gameworld`, `Il2CppSystem.Collections.Generic` indexing), 2 Hz DXGI/NVML polling, and `ModOwnership`.
2. **`Il2CppDiagDomain`**: `il2cpp`, `il2cpp/resolve_rva`, `il2cpp/dump_type` (live `il2cpp_field_get_offset` + enum values + method RVAs + vtable slots), `il2cpp/list_types` (live assembly and type discovery).
3. **`UnityExplorerBridgeDomain`**: Soft-coupled reflection bridge (`ue`, triple-gated `ue/eval`, `ue/inspect`, `ue/hooks`, `ue/ui`, `@ue[N]` lookup, `UNITY_EXPLORER_UI_OPEN` bench guard).
4. **`RaidControlDomain`**: `raid/pose`, `raid/freeze_cam` (`ModulePatch` on `InputManager.Update`/`FixedUpdate`), `raid/ads`, `menu/state`, `menu/leave_raid`.
5. **`MenuAutomationDomain`**: `menu/select_character` (`CharacterSelectionScreenController`), `menu/start_raid` (`AsManaged()` task bridge + `MainMenuShowOperation.HealthController`).
6. **`RenderStackDomain`**: EFT 1.3.5.1 `RenderStack`-native `shadows`, `scene`, `weather/set`, `weather/lock`, `unity:QualitySettings.*`/`eft:*` mutators, `shadow_hooks` probe.
7. **`MipStreamingDomain`**: Unity 6 streaming budget/VRAM, 120-slot 2 Hz upload ring, DXGI oversubscription, 1P weapon/hands audit (`Material.GetTexturePropertyNameIDs(Il2CppSystem.Collections.Generic.List<int>)`), world `Texture2D` census, `TextureQuadTree`.
8. **`CullingDiagDomain`**: `PerfectCullingCrossSceneSampler` (non-blocking `Il2CppSystem.Threading.Monitor.TryEnter`), `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer`, `DisablerCullingObject`, and `HiZGpuCulling`.
9. **`MemoryDiagDomain`**: Win32 RAM, Boehm & CoreCLR GC, DXGI VRAM, `AssetBundle` prefixes, `ObjectsFactory` pools + `DependencyGraph`, `PhysicsExtensions` + `Cloth`, `EnvironmentManagerBase`, `ModContributors`.
10. **`BotsDomain`**: `BotsList._internalStorage`, frustum visibility (`Il2CppStructArray<Plane>`), `ModulePatch` PauseAI (`BotOwner.UpdateManual`/`FixedUpdate` + `AICoreController.Update`), `active_ragdolls`, `recent_deaths`, `LookSensor.HeadPoint`, `bot_update`/`physics_casts` probes.
11. **`HarmonyAuditDomain`**: Collisions, `all_targets`, `same_type_overlaps`, 18-subsystem Suspects, native RVAs, `ModulePatch.Missing`, `SharedBodyGuard`, `[InlinedInto]`, `IL2CPPChainloader` dependency errors.
12. **`ErrorWatchdogDomain`**: Deduplicated Unity/BepInEx errors (attribution computed outside `_errorLock`), `COROUTINE_KILLED`, throwing vs ancestor `DMD` patchers, `FirstChanceException`, `UnobservedTaskException`, passive `GCMode` polling, `watchdogs/clear_errors`.
13. **`LeakWatchdogDomain`**: Slim SPT 5.0 CoreCLR static-field `Il2CppObjectBase` raid wrapper scanner + post-Gen2-GC `Il2CppObjectPool` live delta + Unity resource counts.
14. **`UiDiagDomain`**: Passive zero-hook root `Canvas` census + `Canvas.willRenderCanvasesField` subscriber count.

## 5. Self-Contained NativeAOT Host (`Host/Telem.Cli.csproj` -> `telem.exe`)

Compiles via `.NET 10+` NativeAOT (`~11 MB` single binary, zero trim/AOT warnings, auto-copied to repo and workspace roots):

- **`Program.cs` & `Commands/CliHelp.cs`**: Command dispatch, zero-quote `key=value` action coercion, non-blocking Win32 `PeekNamedPipe` redirected stdin handling, and full embedded help topics (`--help`, `help domains|actions|mutators|env`).
- **`Store/CaptureStore.cs`**: Transparent `CaptureHandle` reading directories, `.zip` archives, raw logs, bare names, and `latest[~N]`.
- **`Forensics/`**: `DiffEngine`, `TriageEngine`, `WaitsAndExplainEngine` (independently scaling `***unknown***` CoreCLR/cave IPs and `GameAssembly.dll` IL2CPP IPs), `LogAndTimelineQuery`, and `CrashSymbolizer`.
- **`Orchestration/LiveOrchestrator.cs`**: Live `capture`, `bench`, `gpuprobe`, `smoke`, `watch`, and `harvest`.
