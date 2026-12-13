# Design Spec & Roadmap: End-User Player Bug-Reporting Mode

> **Status (`2.0.0`)**: Universal 24/7 player mode is **shipped**. Safe defaults (`Enable HTTP Control Plane = false`, `Enable Remote Control = false`, `Enable Post-Raid Static Leak Scan = false`), **M3** (in-process `PrivacyScrubber` covering Windows + Linux/Wine paths and `REPORT.html`, slim inverted-pyramid `SUMMARY.md`, interactive offline `REPORT.html`, head+tail spam-collapsed logs including sibling server `spt*.log`, and automatic `.zip` bundling on `F10`), **M6** (native `OdtHangWatch.dll` Freeze, Hitch & Low-FPS Burst Watchdog), **M7** (3-layer Crash Watchdog with early-boot `ODT-Telemetry.Preloader.dll`, 64 KB mmap `blackbox.bin`, chained `SetUnhandledExceptionFilter` + `AddVectoredContinueHandler`, automatic next-launch `CrashReport-<ts>.zip`, and offline `telem crash` symbolization + `Iced` x64 disassembly + TDR Event 4101), **M8** (`SessionHistoryStore` "What Changed Since Last Clean Session" mod & config hash diff), **M10** (`FirstChanceException` / `UnobservedTaskException` rate & attribution + 70-column `first_chance_exc_rate`), **M11** (2 Hz DXGI/NVML + 1-hour 10-second `session_heartbeat.csv` memory/VRAM/pool/error ring + `OdtGpu_GetDeviceRemovedReason` TDR detection), **M12** (`native_hooks` root proxy DLLs + injected overlays & `install_hygiene` audit), **M13** (declarative offline `known_issues.json` + universal `SignalAnalyzer` + `SubsystemSuspects` rules engine), **M15** (reflection-based `ModContributors` zero-dependency hook), and standalone zero-install NativeAOT `telem.exe` with Explorer drag-and-drop `REPORT.html` are all **shipped**.

## 1. Problem Statement & Universal Design

In a 200+ mod SPT install, mod authors cannot expect third-party mods to adopt custom telemetry APIs, and end players cannot be asked to install Python, DuckDB, or debuggers before sharing a bug report. `SPT-Telemetry` v2.0 solves this universally by deriving all evidence from Unity, Mono, EFT, Harmony, BepInEx, D3D11, and OS ground truth:

- **24/7 safe client plugin + early-boot preloader**: Zero open local ports by default, zero remote control, zero post-raid scan stutters, and continuous low-overhead flight recording (`frames.csv` 60 s high-res ring + `session_heartbeat.csv` 1-hour 10 s ring + 64 KB mmap `blackbox.bin`).
- **Two-tier human output inside every `.zip`**: A slim inverted-pyramid `SUMMARY.md` for instant Discord/GitHub reading AND a self-contained offline `REPORT.html` dashboard (symptom filter, interactive charts, session diff, subsystem suspects, searchable configs/Harmony/errors) that anyone can open by double-clicking or dragging a `.zip` onto `telem.exe`.
- **Survives hard crashes before `Plugin.Awake()`**: `BepInEx/patchers/ODT-Telemetry.Preloader.dll` loads `OdtHangWatch.dll` before plugin initialization via `LoadLibraryW` and tracks active plugin loading via BepInEx's public `ILogListener`, capturing native/managed crashes on both Windows and Linux/Wine/Proton.

## 2. Shipped `2.0.0` Defaults & Runtime Footprint

| Subsystem | Shipped `2.0.0` Default | 24/7 Runtime Overhead |
|---|---|---|
| **Loopback HTTP Server (`127.0.0.1:7777`)** | **Disabled** (`Enable HTTP Control Plane = false`, `Enable Remote Control = false`; live-toggleable in `F12`) | `0.00 ms/f`, `0 B` |
| **Flight Recorder (`RingRecorder`)** | Full 70 cols, 36k frames (~7.8 MB), 7 `ProfilerRecorder`s, 3 camera hooks, 2 Hz DXGI/NVML/physics/dormancy scalars | `< 0.05 ms/f`, `0 B/f` alloc |
| **Session Heartbeat Ring (`SessionHeartbeatRing`)** | 360 slots at 10 s cadence (1 full hour of RAM, Mono, VRAM, bundles, `ObjectsFactory` pools, mip uploads, bots, physics, real errors; ~30 KB) | `~0.00 ms/f` (0.1 Hz) |
| **`PlayerLoop` Stage Timing** | **Enabled** (`Always Time PlayerLoop Stages = true`; ~0.004 ms/f measured across 16 ETW traces) | `~0.004 ms/f`, `0 B/f` |
| **Passive Watchdogs** (`Application.logMessageReceivedThreaded`, BepInEx `ILogListener`, EFT NLog, `FirstChanceException`, `UnobservedTaskException`, `GCModeChanged`, `PlayerLoop.SetPlayerLoop`) | **Enabled** (purely event-driven, throwing-frame vs ancestor `DMD` split, `COROUTINE_KILLED` detection, multiline NLog dedupe) | `~0.00 ms/f` idle |
| **Freeze, Hitch & Crash Watchdog (`OdtHangWatch.dll` + `ODT-Telemetry.Preloader.dll`, M6 + M7)** | **Enabled** (lock-free ~5 ns heartbeat, 64 KB mmap `blackbox.bin`, chained `SetUnhandledExceptionFilter` + `AddVectoredContinueHandler`, never first-chance VEH) | `~0.000005 ms/f`, `0 B/f` |
| **Post-Raid Static Leak Scan** | **Disabled** (`Enable Post-Raid Static Leak Scan = false`; opt-in in `F12` or on-demand via `snap leaks --param now=true`, with uncapped Phase 0 high-risk `ServerAirDrop`/singleton pre-pass) | `0 ms` post-raid |
| **On-Demand `F10` / Auto Crash Bundle (M3 + M7)** | Writes `SUMMARY.md`, `REPORT.html`, `frames.csv`, `session_heartbeat.csv`, `events.jsonl`, `status.json`, full `snapshots/*.json` (including full `configs.json`), head+tail spam-collapsed `logs/` (including sibling server `spt*.log`), and privacy-scrubbed `<capture_id>.zip` / `CrashReport-<ts>.zip` | Async background worker on `F10` or post-crash launch |

## 3. Automatic Privacy & PII Scrubbing Rules (`PrivacyScrubber.cs`)

Before any text artifact (`SUMMARY.md`, `REPORT.html`, `configs.json`, `crash_raw.json`, `snapshots/*.json`, `events.jsonl`, `logs/*`) enters a `.zip`, a single shared `PrivacyScrubber` pass redacts:

1. **Windows, Linux, and Wine/Proton user paths**: `C:\Users\<user>`, `/home/<user>`, and `Z:\home\<user>` replaced with `<REDACTED>`.
2. **Custom install root & machine name**: SPT install path replaced with `<SPT_ROOT>` and `Environment.MachineName` replaced with `<HOST>`.
3. **Profile & session identifiers**: Active `Profile.Id`, `Profile.Nickname`, `PHPSESSID=...`, `Authorization:` / bearer / webhook tokens.
4. **Sensitive config entries**: Any `ConfigEntry` whose key/section matches `token`, `secret`, `password`, `apikey`, `webhook`, `cookie`, `ip`, or `host` (preserving loopback `127.0.0.1` / `localhost`).
5. **Non-loopback URLs / IPs**: External IPv4 addresses and non-localhost URLs masked while preserving version strings and loopback addresses.

## 4. Implementation Milestones Checklist

- [ ] **M1 - Optional Ultra-Lite Operating Mode Switch**: Optional `OperatingMode` (`PlayerBugReporter` / `Developer`) to disable continuous `ProfilerRecorder` and camera hooks when extreme sub-0.02 ms idle overhead is requested.
- [ ] **M2 - Optional Ultra-Lite Ring Mode**: Compact `LiteFrameSample` path gated behind M1.
- [x] **M3 - In-Process Privacy Scrubber, Slim `SUMMARY.md`, Interactive `REPORT.html` & Zip Bundler**: Shipped in v1.0 and expanded in v2.0 with Linux/Wine path scrubbing, `REPORT.html` offline dashboard, full `configs.json`, `session_heartbeat.csv`, and sibling server `spt*.log` harvesting.
- [ ] **M4 - Auto-Freeze Full Bundle Trigger**: Native freeze dumps (`hang_raw.json` on 15 s deadlock, opt-in `AutoSaveFreezeDumps`) are shipped; optional full-diagnostic bundle auto-trigger on recovered freezes remains backlog.
- [x] **M5 - Standalone Native Host Binary (`telem.exe`) & Unified Release Packaging**: Shipped in v2.0 (`Host/Telem.Cli.csproj` NativeAOT single-file `telem.exe`, Explorer drag-and-drop `REPORT.html`, zero Python/DuckDB required, updated `tools/package.ps1`).
- [x] **M6 - Native Freeze, Hitch & Low-FPS Burst Watchdog (`OdtHangWatch.dll`)**: Shipped in v1.0, extended in v2.0 with crash and GPU modules.
- [x] **M7 - 3-Layer Crash Watchdog (`Preloader` + `hangwatch_crash.c` + `blackbox.bin` + Auto Next-Launch `CrashReport-<ts>.zip` + Offline `telem crash` Symbolizer)**: Shipped in v2.0 (`dbghelp.dll` PDBs + `Iced` x64 disassembly + Windows TDR Event 4101).
- [x] **M8 - "What Changed Since Last Clean Session" History (`SessionHistoryStore`)**: Shipped in v2.0 (`session_history.jsonl`, tracks last 20 sessions' plugin versions/hashes + `.cfg` SHA-256 hashes + clean-exit flag, rendered automatically in `SUMMARY.md` and `REPORT.html`).
- [ ] **M9 - Client/Server Mod Pairing Data Table**: Server mod inventory is harvested into `status.json` and checked by `known_issues.json`; dedicated client/server pair-manifest table remains backlog.
- [x] **M10 - First-Chance & Unobserved Task Exception Tracking**: Shipped in v2.0 (`AppDomain.FirstChanceException`, `TaskScheduler.UnobservedTaskException`, `first_chance_exc_rate` column in `frames.csv`, attributed samples in `errors.json`).
- [x] **M11 - Memory Pressure, Pool/Bundle, Mip Ring & GPU/TDR Health**: Shipped in v2.0 (`session_heartbeat.csv` 1-hour ring, 2 Hz DXGI/NVML, `ObjectsFactory` pools + `DependencyGraph`, rolling 10 s/60 s mip upload ring, `OdtGpu_GetDeviceRemovedReason`, Windows Event 4101).
- [x] **M12 - Native Hooks & Install Hygiene Audit**: Shipped in v2.0 (`native_hooks` root proxy DLLs + injected overlays + `install_hygiene` OneDrive/Program Files/non-ASCII/duplicate DLL/low disk checks in `CoreDomain` and `known_issues.json`).
- [x] **M13 - Declarative Known-Issues & Universal Signal/Subsystem Rules Engine**: Shipped in v2.0 (`Shared/Resources/known_issues.json`, `KnownIssuesEngine`, `SignalAnalyzer`, `DiagHeuristics`, `SubsystemSuspects`).
- [ ] **M14 - Backend Request Timing & Settings File Harvester**: Backlog (profile/stash size, backend HTTP duration hook, `%APPDATA%` EFT settings copy).
- [x] **M15 - Reflection Mod Contributor Hook (`ModContributors`) & Interactive Triage UI (`REPORT.html`)**: Shipped in v2.0 (zero-dependency `TelemetryContributor` reflection convention in `Client/Core/ModContributors.cs` + interactive `REPORT.html` with copyable Discord/GitHub summary; optional IMGUI "What happened?" prompt on `F10` remains backlog).
