# SPT-Telemetry

> **Release (`2.0.0`)** - Built for **SPT 4.1.x** (`4.1.6` tested, Unity 2022.3.43f1, BepInEx 5).

`SPT-Telemetry` is a universal client diagnostics suite (`ODT-Telemetry.dll`, early-boot preloader `ODT-Telemetry.Preloader.dll`, native helpers `OdtHangWatch.dll` + `OdtAllocProf.dll`) and a **self-contained native host binary (`telem.exe`)** with **zero Python, .NET runtime, or external tool requirements**.

- **For end players**: Leave it installed 24/7 with safe default settings (zero open network ports, no remote control, no post-raid scan stutters). Press **`F10`** once whenever a stutter, freeze, error, or mod bug happens to generate a privacy-scrubbed `.zip` containing a slim plain-English `SUMMARY.md` and an interactive offline `REPORT.html` you can double-click in any browser. If the game hard-crashes before reaching the main menu or mid-raid, the next launch automatically packages a `CrashReport-<timestamp>.zip` with crash breadcrumbs, faulting instruction/stack, and session diff.
- **For mod authors & community helpers**: Drag and drop any player `.zip`, capture folder, or `crash_raw.json` straight onto `telem.exe` to open `REPORT.html` instantly in your browser - zero installs, zero AI agent required, and zero third-party mod cooperation needed. Every diagnostic comes directly from Unity, Mono, the base game, Harmony, BepInEx, D3D11, and OS ground truth.
- **For performance engineers & shader modders**: Profile live game and mod state without restarting, run automated bracketed A/B benchmarks (with deterministic camera pans and paired per-phase screenshots), measure per-stage CPU + RenderThread + D3D11 GPU pass timings and `ComputeBuffer` upload/readback costs (`gpuprobe`), time individual C# methods (`probe`) or live Mono allocations (`alloc`), and optionally correlate Windows ETW (`wpr`) CPU callstacks and Intel PresentMon timings on one hardware clock.
- **For AI coding agents**: Ships with [`AGENTS.md`](AGENTS.md) and [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md) so coding agents can inspect live state, diff captures, explain spike frames, symbolize native crashes, and verify fixes using the exact same `telem.exe` CLI.

## What You Can Do With It

- **Interactive offline `REPORT.html` + slim `SUMMARY.md`**: Every `F10` `.zip` and every `telem.exe report` / drag-and-drop run produces a single self-contained dark-mode HTML dashboard (symptom picker for *"Stutters/Freezes"*, *"FPS drop"*, *"Errors/Broken Mod"*, *"Crash"*, *"Memory/VRAM"*, *"Visuals/Textures"*, *"AI/Bots"*, *"Physics/Ragdolls"*, *"Mod Conflicts"*, interactive frametime + 1-hour session heartbeat charts, *"What Changed Since Last Clean Session"* diff, Subsystem Suspects table for narrowing 200+ mods by engine domain, searchable full configs, Harmony collision browser, and copyable Discord/GitHub summary) alongside a concise inverted-pyramid `SUMMARY.md`.
- **Universal 3-Layer Crash Watchdog (including early-boot & Linux/Wine/Proton crashes)**: `BepInEx/patchers/ODT-Telemetry.Preloader.dll` loads `OdtHangWatch.dll` before plugins even initialize, maintains a 64 KB file-backed memory-mapped `blackbox.bin` flight recorder that survives hard crashes and power loss, hooks fatal unhandled exceptions via chained `SetUnhandledExceptionFilter` (re-chained after Unity/Mono init; never VEH or VCH, so Mono's normal null-reference signals stay untouched), writes `crash_raw.json` directly from native Win32, auto-packages `CrashReport-<timestamp>.zip` on next launch, and symbolizes crashes offline via `telem crash` (WDK `dbghelp.dll` PDB lookup + `Iced` x64 faulting-instruction disassembly + Windows TDR Event 4101 detection).
- **One-key bug report `.zip` (`F10`, zero setup)**: Continuously records a 70-column trailing 60-second frametime ring plus a 1-hour 10-second `session_heartbeat.csv` ring (~30 KB) so slow multi-raid memory/FPS regressions are captured even if they began 20 minutes before pressing `F10`. Bundles `SUMMARY.md`, `REPORT.html`, `frames.csv`, `session_heartbeat.csv`, `events.jsonl`, `status.json`, full live diagnostic snapshots (full `configs.json`, `harmony.json` with `all_targets` + `subsystem_suspects`, `errors.json` separating throwing-frame patchers from ancestor `DMD` frames and highlighting `COROUTINE_KILLED` failures, `hangs.json`, `memory.json` with `ObjectsFactory` pools and `DependencyGraph`, `mipstreaming.json` with rolling 10 s/60 s upload rates, `scene.json` with duplicate RenderTexture detection, `bots.json` with ORBIT dormancy + ragdoll/physics + SAIN vision coroutine staleness, `culling.json` with `DisablerCullingObject` lock parity, `session_raids.json`), and head+tail spam-collapsed game/BepInEx/Unity/server logs into one privacy-scrubbed `.zip`.
- **Universal zero-cooperation conflict & blind-spot forensics**: Built-in declarative rules (`known_issues.json`), universal signal analysis (continuous periodic frametime wave detection, sustained step-change detection, periodic micro-stutter detector, covariate-matched `telem diff`), Subsystem Suspects grouping across 18 engine subsystems, `FirstChanceException` / `UnobservedTaskException` tracking, `native_hooks` (root proxy DLLs + injected overlays like ReShade/RTSS/Discord/SpecialK) + `install_hygiene` checks, and `telem explain` / `telem waits` / `telem butterfly` spike & wait-chain attribution.
- **Per-Stage CPU + RenderThread + D3D11 GPU & `ComputeBuffer` Profiler (`gpuprobe`)**: Designed for post-processing and compute shader work (such as `XeGTAO`, temporal `NRD`, TAA, and custom `CommandBuffer` passes): attaches a 4-frame non-stalling D3D11 timestamp ring (`D3D11_QUERY_TIMESTAMP`) plus time-boxed `ID3D11DeviceContext` vtable counters (`Dispatch`, `DispatchIndirect`, `Draw*`, `Map`, `UpdateSubresource`, `CopyResource`, `CopySubresourceRegion`, UAV read-after-write hazards) and managed `ComputeBuffer` caller attribution, reporting exact per-stage RT CPU ms, GPU p50/p95 ms, upload/readback KB, buffer CPU ms, dispatch dimensions, and GPU clock-boost confound checks.
- **Automated A/B benchmarks, surgical Harmony probes & live Mono allocation profiling**: Run flanking-baseline `Base_0 -> Test_0 -> Base_1` sweeps with optional deterministic `camera_pan` and paired per-phase screenshots (`capture_screenshots`), attach 5-second Harmony timers (`probe`), or profile exact per-type/per-stack Mono `MB/s` allocations (`alloc`) with zero lasting runtime residue.

## For Players: 24/7 Bug Reporting (No Tools Needed)

You do **not** need Python, DuckDB, .NET, PowerShell, or Administrator access to use `SPT-Telemetry`:

1. Download `SPT-Telemetry-<version>.zip` from GitHub Releases and extract the `BepInEx/` folder into your SPT install folder (it installs `BepInEx/patchers/ODT-Telemetry.Preloader.dll` and `BepInEx/plugins/ODT-Telemetry/`).
2. Play normally. With the default settings, zero local network ports are opened, remote control is disabled, and heavy post-raid static reflection scans stay off.
3. Hit a stutter, freeze, error, or mod bug? Press **`F10`** once. A brief top-left banner confirms the save. (If the game hard-crashes to desktop, simply launch the game again and `CrashReport-<timestamp>.zip` is packaged automatically.)
4. Open `BepInEx/plugins/ODT-Telemetry/captures/` and drag the newest `<timestamp>_<map>_replay.zip` (or `CrashReport-<timestamp>.zip`) into Discord or a GitHub issue. You can also extract and double-click `REPORT.html` inside the `.zip` to inspect the diagnosis yourself.

Personal paths (Windows `C:\Users\...`, Linux `/home/...`, Wine/Proton `Z:\home\...`, custom install root), machine names, profile IDs/names, session tokens, sensitive config values, and non-loopback server URLs/IPs are automatically redacted across every artifact inside the `.zip` (including `REPORT.html`, `SUMMARY.md`, `configs.json`, `crash_raw.json`, and all logs).

## For Mod Authors & Helpers: Zero-Install Triage (`telem.exe`)

Extract `SPT-Telemetry-Host/telem.exe` anywhere on Windows x64 (no Python, no .NET runtime, no `pip`, no DuckDB required):

- **GUI drag-and-drop**: Drag any player `.zip`, extracted capture folder, folder of multiple `.zip`s, or `crash_raw.json` onto `telem.exe`. It generates and opens `REPORT.html` in your default browser in under a second.
- **CLI forensics (works identically on `.zip`, folders, raw-log bundles, or `latest[~N]`)**:
  ```powershell
  .\telem.exe report path\to\replay.zip --html
  .\telem.exe triage path\to\user_zips_folder\ --html
  .\telem.exe diff baseline.zip degraded.zip
  .\telem.exe explain path\to\replay.zip --top 5
  .\telem.exe crash path\to\CrashReport.zip --symbols srv*C:\symbols --html
  .\telem.exe errors path\to\replay.zip --exclude-noise --dedupe
  .\telem.exe harmony path\to\replay.zip --subsystems
  .\telem.exe configs path\to\replay.zip --changed-only
  .\telem.exe logs path\to\replay.zip --file all --grep "NullReference" --around-frame 12345
  ```

## Safe Defaults & `F12` Settings

All sensitive or heavy features are **off by default** so end users can run the plugin safely 24/7. Modders can toggle the `Control Plane` switches **live in BepInEx `F12`** (or `BepInEx/config/com.odt.telemetry.cfg`) without restarting the game:

| `F12` Setting | Default | What It Controls |
|---|---|---|
| `Control Plane -> Enable HTTP Control Plane` | `false` | Opens the loopback-only `127.0.0.1:7777` HTTP server for `status`, `caps`, `snap`, `capture`, `flush`, `watch`, and live ETW JIT symbolization, and enables `Shift+F10`. Leave `false` for zero open ports. |
| `Control Plane -> Enable Remote Control` | `false` | Enables game/config control actions (`/action/*`: inspect, pose, bots, weather, raid/menu control, live config edits), A/B benchmarks (`/bench/run`, `Ctrl+F10`), surgical Harmony probes (`/probe/run`), GPU/ComputeBuffer probes (`/gpuprobe/run`), and Mono allocation profiling (`/alloc/run`). Turning it off live immediately aborts active runs and restores all overrides. |
| `Flight Recorder -> Archive Replay As Zip` | `true` | Automatically packages every `F10` (and `/capture/flush`) replay into a single shareable `<capture_id>.zip` inside `captures/` on a background thread. |
| `Flight Recorder -> Scrub Personal Paths And Profile IDs` | `true` | Redacts Windows/Linux/Wine usernames, install root paths, machine names, profile IDs/nicknames, session tokens, sensitive config keys, and non-loopback server URLs/IPs across every file inside archived `.zip` bundles. |
| `Flight Recorder -> Always Time PlayerLoop Stages` | `true` | Continuously times Unity `PlayerLoop` stages (`EarlyUpdate`, `FixedUpdate`, `Update`, `PreLateUpdate`, `PostLateUpdate`) and `FinishFrameRendering` present-wait splits (~0.004 ms/f overhead). |
| `Watchdogs -> Enable Freeze And Hitch Watchdog` | `true` | Runs the native Win32 watchdog thread (`OdtHangWatch.dll`) for hitches (`>= 250 ms`), freezes (`>= 2,000 ms`), low-FPS bursts (`>= 50 ms` for `>= 3 s`), and the 64 KB mmap crash black box (`blackbox.bin`). Toggleable live in `F12`. |
| `Watchdogs -> Auto Save Freeze Dumps To Disk` | `false` | Keeps recovered freezes, hitches, and bursts in memory for `F10` bundles by default; unrecovered 15 s deadlocks and hard crashes still write `hang_raw.json` / `crash_raw.json` directly from native Win32. |
| `Watchdogs -> Enable Post-Raid Static Leak Scan` | `false` | Walks loaded plugin assemblies after raid exit to find retained raid objects (`Player`, `BotOwner`, airdrops) with an uncapped high-risk pre-pass. Off by default for zero post-raid stutter; available on demand via `snap leaks --param now=true` or `smoke --check-leaks`. |

Even when enabled, the loopback server (`:7777`) and watch daemon (`:7778`) enforce strict loopback-only CSRF checks (`Host`, `Origin`, `Sec-Fetch-Site`, `Referer`, `Content-Type: application/json`, and `OPTIONS` rejection).

### In-Game Hotkeys (`F12 -> Hotkeys`)

- **`F10`** - Always active. Flushes the trailing 60-second ring, 1-hour session heartbeat, live snapshots, `SUMMARY.md`, `REPORT.html`, and debug logs into a privacy-scrubbed `<capture_id>.zip`.
- **`Shift+F10`** - Requires `Enable HTTP Control Plane`. Signals a running `telem.exe watch` daemon (`127.0.0.1:7778`) to run a coordinated deep capture without Alt-Tabbing.
- **`Ctrl+F10`** - Requires `Enable Remote Control`. Starts or aborts the configured A/B benchmark preset (`sun_shadows.json` by default).

## Prerequisites

### For Players & Triage (`F10` Bug Reports, `REPORT.html`, `telem.exe` Forensics)

- **Windows 10/11 (x64)** (or Wine/Proton on Linux for the client plugin) and an **SPT 4.1.x** install (`4.1.6` tested).
- **Zero external runtimes or packages required.** `telem.exe` is a standalone NativeAOT x64 binary.

### Optional External Tools (Only When You Need Deep OS Traces or Ad-Hoc SQL)

- **DuckDB CLI (`duckdb.exe`)**: Optional; only needed for `telem sql <cap> "<SQL>"`. Install via `winget install DuckDB.cli`.
- **Windows Performance Toolkit (`wpr.exe` and `xperf.exe`)**: Optional; only needed for `--wpr` ETW CPU traces, `telem waits`, `telem butterfly`, and offline PDB symbolization (`dbghelp.dll`). Install via Windows ADK (`winget install Microsoft.WindowsADK`, select **Windows Performance Toolkit**). Capturing requires an **Administrator PowerShell**.
- **Intel PresentMon 2.x CLI (`PresentMon-2.6.0-x64.exe`+)**: Optional; only needed for `--presentmon` hardware CPU/GPU busy timelines. Available from [GameTechDev/PresentMon](https://github.com/GameTechDev/PresentMon/releases).

### Only If Building From Source

- **.NET 10 SDK** (`winget install Microsoft.DotNet.SDK.10`) + **Visual Studio 2022/2026 C++ Build Tools** (for NativeAOT `telem.exe` linking).
- **MSYS2 UCRT64 `gcc`** (only if modifying `Native/*.c`; prebuilt `Native/OdtAllocProf.dll` and `Native/OdtHangWatch.dll` are checked in).

## Installation

### Option A: Release ZIP (No .NET SDK Needed)

1. Download `SPT-Telemetry-<version>.zip` from GitHub Releases and extract into your SPT root folder:
   - `BepInEx/patchers/ODT-Telemetry.Preloader.dll` installs the early-boot crash watchdog preloader.
   - `BepInEx/plugins/ODT-Telemetry/` installs `ODT-Telemetry.dll`, `ODT-Telemetry.Shared.dll`, `OdtAllocProf.dll`, `OdtHangWatch.dll`, and `presets/*.json`.
   - `SPT-Telemetry-Host/` installs standalone `telem.exe`, `telem.ps1`, `AGENTS.md`, `skills/`, `docs/`, and `examples/`.
2. (Modders only) Verify your environment:
   ```powershell
   .\SPT-Telemetry-Host\telem.exe doctor
   ```

### Option B: Clone and Build From Source

```powershell
git clone https://github.com/odt1/SPT-Telemetry.git
cd SPT-Telemetry

# Build client plugin + shared library + preloader (pass -p:SptPath="D:\Games\SPT" if not in C:\Games\SPT)
dotnet build Preloader\Telemetry.Preloader.csproj -c Debug -p:SptPath="D:\Games\SPT"
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptPath="D:\Games\SPT"

# Publish self-contained NativeAOT telem.exe (from VS Developer PowerShell / devshell)
dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64

# Run offline C# + Shared + Host + NativeAOT golden-zip test suite (35 checks)
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Rebuild native DLLs (only after editing Native/*.c; verifies zero msvcrt.dll imports)
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Package release ZIP -> dist/SPT-Telemetry-2.0.0.zip
pwsh -NoProfile -File tools\package.ps1
```

## Modder Quickstart & Core Commands

`telem.ps1` automatically resolves the local `telem.exe` binary (or falls back to `dotnet run` in a source checkout). Launch the game, enable **`Enable HTTP Control Plane`** (and **`Enable Remote Control`** for actions/benches/probes) live in BepInEx **`F12`**, then run:

```powershell
# 1. Built-in zero-context CLI help & environment/connectivity check
.\telem.exe --help
.\telem.exe help domains
.\telem.exe doctor

# 2. Live status, capabilities, and multi-domain snapshots
.\telem.exe status
.\telem.exe caps
.\telem.exe snap mods,errors,memory,mipstreaming --summary
.\telem.exe snap harmony --param collisions_only=true
.\telem.exe snap leaks --param now=true

# 3. Batched live runtime object & member inspection (supports non-public fields and indexing)
.\telem.exe inspect EFT.GameWorld.MainPlayer.Location Camera.main.farClipPlane --non-public

# 4. Per-stage GPU + RenderThread + ComputeBuffer profiler (great for XeGTAO / NRD / post-FX shaders)
.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"

# 5. Time-boxed surgical Harmony C# method probe & native Mono allocation profiler
.\telem.exe probe bot_update --duration 5
.\telem.exe alloc --duration 8

# 6. Live capture, A/B benchmark preset validation & execution, or multi-raid soak smoke test
.\telem.exe capture --duration 15 --tag streets_sun --wpr --presentmon
.\telem.exe bench --list
.\telem.exe bench --validate sun_shadows.json
.\telem.exe bench --preset sun_shadows.json
.\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks

# 7. Universal offline forensics (accepts .zip, folder, raw logs, bare name, or latest[~N])
.\telem.exe list
.\telem.exe report latest --html
.\telem.exe triage path\to\player_zips\ --html
.\telem.exe diff baseline.zip degraded.zip --only perf,memory,scene,mipstreaming,configs,errors,harmony
.\telem.exe explain latest --top 5
.\telem.exe waits latest --tid main --min-gap-ms 10
.\telem.exe butterfly latest --module UnityPlayer
.\telem.exe crash path\to\CrashReport.zip --symbols srv*C:\symbols --html
.\telem.exe sql latest --schema
```

> **Windows PowerShell 5.1 quoting note**: PowerShell 5.1 strips unescaped double quotes passed to native commands. Whenever passing JSON bodies to `action` or `bench`, pipe via stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`) or pass `--file path.json`.

### Environment Variables (Optional Overrides)

| Variable | Default | Purpose |
|---|---|---|
| `TELEM_SPT_PATH` / `SPT_PATH` | Auto-detected from parent dir, else `C:\Games\SPT` | SPT install root for log harvesting, crash symbol paths, and default captures directory |
| `TELEM_CAPTURES_DIR` | `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures` | Where `latest` / `latest~N` aliases and captures resolve |
| `TELEM_SYMBOLS_PATH` | `srv*C:\symbols` | Offline `_NT_SYMBOL_PATH` for `xperf -quiet` and `telem crash` PDB symbolization |
| `TELEM_DUCKDB_EXE` | Auto-discovered on `PATH` | Custom path to optional `duckdb.exe` |
| `TELEM_PRESENTMON_EXE` | Auto-discovered on `PATH` or `Program Files\Intel\PresentMon\...` | Custom path to optional `PresentMon-*-x64.exe` |
| `TELEM_WPR_EXE` / `TELEM_XPERF_EXE` | Auto-discovered on `PATH` or Windows Performance Toolkit dir | Custom paths to optional WPR / xperf |

## Documentation Index

| Document | Purpose |
|---|---|
| [`AGENTS.md`](AGENTS.md) | Zero-setup entry point and operational rules for AI coding agents |
| [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md) | Portable agent skill / runbook |
| [`docs/WORKFLOWS.md`](docs/WORKFLOWS.md) | Step-by-step playbooks for manual, scripted, and agent profiling + offline symbol setup |
| [`docs/HTTP_API.md`](docs/HTTP_API.md) | Complete `127.0.0.1:7777` HTTP/JSON API, snapshots, actions, `gpuprobe`, batched `inspect`, mutators, and preset specs |
| [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md) | Full 70-column frame schema, `session_heartbeat.csv`, `crash_raw.json`, `BundleSummary`, and SQL cookbook |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Internal design: Shared C# core, NativeAOT `telem.exe`, 3-layer crash watchdog, `gpuprobe`, ring recorder, A/B runner, and live JIT resolver |
| [`docs/PLAYER_BUG_REPORT_MODE.md`](docs/PLAYER_BUG_REPORT_MODE.md) | Design spec & shipped v2.0 milestone status for 24/7 player mode |
| [`examples/`](examples/) | Template A/B preset, custom probe preset, DuckDB SQL cookbook, and scripts |

## License

MIT License - see [`LICENSE`](LICENSE).
