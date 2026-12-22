# SPT-Telemetry

> **Release (`2.0.3`)** - Built for **SPT 4.1.x** (`4.1.7` tested, Unity 2022.3.43f1, BepInEx 5).

One-button last-60-seconds Shadowplay-style bug reports, crash capture, and deep performance diagnostics for SPT modders - built to replace endless log-hunting and guesswork with 1μs answers.

---

## How to Use & Send a Report (for Players)

No extra apps, no setup, and no tweaking needed:

1. **Install**: Download `SPT-Telemetry-<version>.zip` from Releases and extract the `BepInEx` folder into your SPT folder (next to `EscapeFromTushonka.exe`).
2. **Play normally**: Leave it installed 24/7. Everything mod-dev related and heavy is off by default (no open network ports, virtually zero FPS impact - `~0.004 ms/frame = 0.1 FPS at 167 FPS`).
3. **Press `F10` when something goes wrong**: Hit a stutter, freeze, FPS drop, error, or weird mod bug? Press **`F10`** once - a small banner in the top-left confirms your report is saved. *(If the game crashed straight to desktop, just launch the game again and a `CrashReport-...zip` is created automatically.)*
4. **Drop the `.zip` into Discord or GitHub**: Open `BepInEx\plugins\ODT-Telemetry\captures\`, grab the newest `.zip`, and upload it with your bug report. Want to see what broke yourself? Open the `.zip` and double-click **`REPORT.html`** to open it in any browser.

**Your privacy is protected automatically**: OS usernames, folder paths, PC names, profile names/IDs, tokens, sensitive config entries, and external server addresses are stripped from every file inside the `.zip` (including `REPORT.html` and crash dumps).

---

## For Mod Developers

- **A real-time debugging and microsecond-precision (`μs`) performance profiling toolkit.** Inspect live game and mod state without restarting, run automated A/B benchmarks on any setting, time individual C# methods or track exact Mono memory allocations in real time, and optionally combine everything with Windows CPU callstacks and GPU timings in one report.
- Ships with [`AGENTS.md`](https://github.com/odt1/SPT-Telemetry/blob/main/AGENTS.md) and [`skills/spt-telemetry/SKILL.md`](https://github.com/odt1/SPT-Telemetry/blob/main/skills/spt-telemetry/SKILL.md) so coding agents (Codex, Claude Code, Antigravity, OpenCode, etc.) can inspect, profile, and verify fixes using the exact same commands.

---

## Why This Exists (The Problems It Solves)

Troubleshooting a modded SPT install usually fails for the same four reasons:

- **"My game stuttered / dropped FPS / broke" has no context**: A raw `LogOutput.log` alone rarely shows *when* frames spiked, whether you were CPU-bound, GPU-bound, out of VRAM, or hit by a garbage-collection pause - and long raids bury the real error under thousands of spam lines.
- **200+ mod lists turn bug reports into blind binary-search**: Asking players *"what did you change?"* or *"remove half your mods and test again"* wastes hours on both sides.
- **Hard crashes vanish before a plugin can log them**: When the game crashes to desktop during startup or mid-raid, normal C# logs often cut off right before the crash with no clue what happened last.
- **Performance fixes get judged on vibes instead of numbers**: Without repeatable before/after measurements on the same scene, weather, and bot load, it is easy to chase placebo tweaks or miss regressions.

## What It Does

- **Turns one `F10` press into a complete, readable report**: Saves the last 60 seconds of frame-by-frame performance, a 1-hour session health timeline (catching slow leaks that started 20 minutes earlier), all active mod configs, errors, snapshots, and cleaned game/server logs into one `.zip` with an interactive offline **`REPORT.html`** and a short plain-English **`SUMMARY.md`**.
- **Catches crashes from the very first second of boot**: Survives startup crashes, mid-raid crashes to desktop, freezes, and Linux/Proton crashes, then packages a shareable `CrashReport-<timestamp>.zip` automatically on the next launch.
- **Narrows down the culprit fast**: Highlights every mod added, removed, updated, or reconfigured since your last clean session, checks for known mod conflicts and install mistakes (like OneDrive folders, duplicate DLLs, or overlays), groups overlapping mods by gameplay system, and separates real mod errors from harmless base-game noise.
- **Gives mod authors zero-install triage and live profiling**: Drag any player `.zip` onto standalone `telem.exe` to open `REPORT.html` in under a second (zero Python or runtime installs), or flip on live tools in `F12` for automated A/B FPS benchmarks, per-pass GPU/shader profiling, C# method timing, memory allocation profiling, and AI-agent debugging.

---

## Modder Quickstart (`telem.exe`)

Extract `SPT-Telemetry-Host/telem.exe` anywhere on Windows x64 (standalone native binary - no Python, no .NET runtime, no packages needed):

- **Instant drag-and-drop triage**: Drag any player `.zip`, capture folder, folder of multiple `.zip`s, or raw crash dump onto `telem.exe` to generate and open `REPORT.html` immediately.
- **Offline CLI forensics**:
  ```powershell
  .\telem.exe report path\to\replay.zip --html
  .\telem.exe triage path\to\player_zips\ --html
  .\telem.exe diff baseline.zip degraded.zip
  .\telem.exe explain path\to\replay.zip --top 5
  .\telem.exe crash path\to\CrashReport.zip --symbols srv*C:\symbols --html
  .\telem.exe errors path\to\replay.zip --exclude-noise --dedupe
  .\telem.exe harmony path\to\replay.zip --subsystems
  .\telem.exe configs path\to\replay.zip --changed-only
  ```
- **Live profiling & A/B benchmarking**: Enable **`Control Plane -> Enable HTTP Control Plane`** (and **`Enable Remote Control`** for actions/benchmarks/probes) live in `F12` without restarting, then run:
  ```powershell
  .\telem.exe doctor
  .\telem.exe status
  .\telem.exe snap mods,errors,memory,mipstreaming --summary
  .\telem.exe inspect EFT.GameWorld.MainPlayer.Location Camera.main.farClipPlane --non-public
  .\telem.exe gpuprobe --duration 4 --camera "FPS Camera"
  .\telem.exe probe bot_update --duration 5
  .\telem.exe alloc --duration 8
  .\telem.exe capture --duration 15 --tag streets --wpr --presentmon
  .\telem.exe bench --preset enginefixes_ab.json
  ```

---

## How It Works (Under the Hood)

Every measurement comes directly from Unity, Mono, BepInEx, Harmony, D3D11, and Windows OS ground truth - no cooperation or integration is required from other mods.

- **Lightweight 24/7 Client Recorder (`ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`)**: Maintains a zero-allocation 70-column trailing 60-second frame ring (including per-stage Unity `PlayerLoop` and present-wait splits at `~0.004 ms/frame`) alongside a 1-hour 10-second `session_heartbeat.csv` ring (~30 KB). On `F10`, collects live snapshots across 15 diagnostic domains (`mods`, `configs`, `harmony` with 18-subsystem grouping, `errors` with throwing-frame vs wrapper attribution and killed-coroutine detection, `hangs`, `memory`/pools, `mipstreaming`, `scene`/duplicate RenderTextures, `bots`/ragdolls/physics, `culling`, `session_raids`), collapses spam in game/BepInEx/server logs, scrubs private data in-process, and writes `SUMMARY.md` + `REPORT.html` + `.zip` off the main thread.
- **3-Layer Crash, Freeze & Hitch Watchdog (`ODT-Telemetry.Preloader.dll` + `OdtHangWatch.dll`)**: The BepInEx preloader loads `OdtHangWatch.dll` before plugins initialize, writes boot and scene breadcrumbs into a 64 KB memory-mapped `blackbox.bin` flight recorder that survives hard crashes, monitors main-thread stalls (`>= 250 ms` hitches, `>= 2,000 ms` freezes, sustained low-FPS bursts, and `15 s` deadlocks), and chains `SetUnhandledExceptionFilter` (never VEH/VCH, so normal Mono exceptions stay untouched) to write `crash_raw.json` directly from native Win32. Offline `telem crash` correlates symbols (`dbghelp.dll`), `Iced` x64 instruction disassembly, and Windows GPU driver TDR resets (Event 4101).
- **Live Profiling & A/B Engine (`OdtAllocProf.dll`, `gpuprobe`, `probe`, `bench`)**:
  - `gpuprobe` attaches a non-stalling 4-frame D3D11 timestamp query ring plus time-boxed `ID3D11DeviceContext` vtable counters (`Dispatch*`, `Draw*`, `Map`/`UpdateSubresource`/`Copy*`, UAV hazards) and managed `ComputeBuffer` caller attribution.
  - `probe` attaches temporary time-boxed Harmony timers (`0%` overhead when idle); `alloc` attaches a native Mono allocation profiler (`OdtAllocProf.dll`) for exact per-type/per-stack `MB/s`.
  - `bench` runs bracketed flanking-baseline sweeps (`Base_0 -> Test_0 -> Base_1`) with weather/camera locking (or deterministic `camera_pan`), paired screenshots, `BattleUI`/screen-change/GPU-clock/bot-drift/physics-drift confound checks, `SAIN`/`ORBIT`-aware `PauseAI`, automatic bracketed delta tables, and guaranteed rollback on finish, abort, or disconnect.
- **Standalone NativeAOT Host (`telem.exe`)**: Single x64 binary sharing the exact same analysis, `known_issues.json`, `SignalAnalyzer`, `PrivacyScrubber`, and HTML renderer as the client plugin. Optionally orchestrates Windows Performance Recorder (`--wpr`, `cpu` or `deep` profile with automatic live Mono JIT + EngineFixes cave symbolization), Intel PresentMon (`--presentmon`), and DuckDB (`telem sql`).

### Safe Defaults & Hotkeys (`F12`)

- **`F10`** (always active): Save a privacy-scrubbed `.zip` report of the last 60 seconds + 1-hour session timeline.
- **`Shift+F10`** (requires `Enable HTTP Control Plane`): Trigger a coordinated `telem.exe watch` capture without Alt-Tabbing.
- **`Ctrl+F10`** (requires `Enable Remote Control`): Start or abort the configured in-game A/B benchmark preset.
- **Off by default for 24/7 player safety**: `Enable HTTP Control Plane` (`127.0.0.1:7777`, loopback + strict CSRF checks when enabled), `Enable Remote Control`, `Auto Save Freeze Dumps To Disk` (fatal 15 s deadlocks and crashes still save automatically), and `Enable Post-Raid Static Leak Scan`.

### Optional External Tools & Building From Source

- **Optional tools** (only for deep OS profiling or ad-hoc SQL): DuckDB (`winget install DuckDB.cli`), Windows Performance Toolkit (`winget install Microsoft.WindowsADK`, Admin PowerShell for `--wpr`), Intel PresentMon 2.x (`--presentmon`).
- **Build from source** (.NET 10 SDK + VS C++ Build Tools for NativeAOT; MSYS2 UCRT64 `gcc` only if editing `Native/*.c`):
  ```powershell
  dotnet build Preloader\Telemetry.Preloader.csproj -c Debug
  dotnet build Client\Telemetry.Client.csproj -c Debug
  dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64
  dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj
  pwsh -NoProfile -File tools\package.ps1
  ```

### Deep Docs

- [`AGENTS.md`](https://github.com/odt1/SPT-Telemetry/blob/main/AGENTS.md) & [`skills/spt-telemetry/SKILL.md`](https://github.com/odt1/SPT-Telemetry/blob/main/skills/spt-telemetry/SKILL.md) - AI agent entry point and runbook
- [`docs/WORKFLOWS.md`](https://github.com/odt1/SPT-Telemetry/blob/main/docs/WORKFLOWS.md) - Profiling playbooks and offline symbol setup
- [`docs/HTTP_API.md`](https://github.com/odt1/SPT-Telemetry/blob/main/docs/HTTP_API.md) - Loopback API, snapshots, actions, mutators, and benchmark specs
- [`docs/DATA_SCHEMA.md`](https://github.com/odt1/SPT-Telemetry/blob/main/docs/DATA_SCHEMA.md) - Frame/heartbeat/crash schemas and SQL cookbook
- [`docs/ARCHITECTURE.md`](https://github.com/odt1/SPT-Telemetry/blob/main/docs/ARCHITECTURE.md) & [`docs/PLAYER_BUG_REPORT_MODE.md`](https://github.com/odt1/SPT-Telemetry/blob/main/docs/PLAYER_BUG_REPORT_MODE.md) - Internal architecture and 24/7 player mode spec

## License

MIT License - see [`LICENSE`](https://github.com/odt1/SPT-Telemetry/blob/main/LICENSE).
