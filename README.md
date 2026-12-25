# SPT-Telemetry

> **v3.0 (`3.0.2`)** - Built for **SPT 5.0.x** (Unity `6000.5.7f1` IL2CPP, `BepInXDX` / BepInEx 6, CoreCLR `.NET 10`), with full backwards-compatible offline analysis for legacy SPT 4.1 bundles.

One-button last-60-seconds bug reports, early-boot crash capture, microsecond performance profiling, live IL2CPP inspection, and automated A/B benchmarking for SPT 5.0 players and mod developers.

> **Mod developers - start here**: Head straight to **[docs/EXAMPLES.md](docs/EXAMPLES.md)** for 12 practical, copy-ready real-world walkthroughs (live IL2CPP discovery and zero-restart C# prototyping, memory/wrapper leak hunting, player `.zip` triage, shader/GPU profiling, placebo-free A/B benchmarks, native x64 probing, multi-thread ETW, and `TelemetryBus` integration) before reading the reference docs below.

---

## For Players: How to Install & Send a Report

No extra apps, no runtimes, and no configuration needed:

1. **Install**: Download `SPT-Telemetry-<version>.zip` from Releases and extract the `BepInEx` folder into your SPT 5.0 folder (next to `EscapeFromTushonka.exe` and `SPT_Runtime`).
2. **Play normally**: Leave it installed 24/7. Everything developer-focused or heavy is turned **off by default** (zero open network ports, zero remote control, `< 0.05 ms/frame` flight recorder overhead).
3. **Press `F10` when something goes wrong**: Hit a stutter, freeze, FPS drop, error, or mod bug? Press **`F10`** once. A small banner in the top-left confirms your report is saved. *(If the game crashed to desktop, launch the game again and a `CrashReport-<timestamp>.zip` is created automatically on startup.)*
4. **Share the `.zip`**: Open `BepInEx\plugins\ODT-Telemetry\captures\`, grab the newest `.zip`, and attach it to your Discord or GitHub bug report. Want to inspect it yourself? Open the `.zip` and double-click **`REPORT.html`** in any browser.

**Upgrading from `3.0.0` or `3.0.1`**: `3.0.2` removes the bundled `Newtonsoft.Json.dll` (now using built-in `.NET 10` `System.Text.Json`) so it can never shadow `BepInEx\interop\Newtonsoft.Json.dll`. The preloader removes any leftover `BepInEx\plugins\ODT-Telemetry\Newtonsoft.Json.dll` automatically before plugins load, or you can delete that file manually after extracting.

**Coop / FIKA & Headless compatibility**: When running on a FIKA server with mod-check enabled, add `"com.odt.telemetry"` to `client.mods.optional` in the FIKA server config so individual players can install Telemetry without requiring every peer to match. Multi-instance FIKA Headless setups use per-PID blackbox files (`blackbox_<pid>.bin`) and default their HTTP control plane to port `7779` (auto-stepping if occupied, or configurable via `-telem-port=<port>`) so the game client keeps `7777` and `telem watch` keeps `7778`.

**Automatic privacy protection**: OS usernames, Windows/Linux/Wine user paths, install folders, machine names, profile IDs and nicknames, tokens, sensitive config values, and external server addresses are redacted automatically from every file inside the `.zip` (including `REPORT.html`, logs, and crash dumps).

---

## For Mod Developers: Start With `docs/EXAMPLES.md`

**Best starting point**: Read **[docs/EXAMPLES.md](docs/EXAMPLES.md)** first. It walks through 12 complete, real-world scenarios showing everything `telem.exe` can do in practice (from zero-rebuild live IL2CPP prototyping and `UnityExplorerXDX` inspection to leak hunting, GPU pass profiling, native x64 probes, and plugging your own mod into `F10` reports).

Extract `SPT-Telemetry-Host/telem.exe` anywhere on Windows x64. It is a single self-contained native executable (no Python, no .NET runtime, and no external packages required). Quick command cheat sheet below:

### 1. Offline Bug-Report & Crash Triage (Zero Game Connection Needed)

Drop any player `.zip`, capture directory, folder of multiple `.zip`s, or `crash_raw.json` directly onto **`telem.exe`** in Windows Explorer to generate and open **`REPORT.html`** immediately, or run from PowerShell:

```powershell
.\telem.exe report path\to\replay.zip --html
.\telem.exe triage path\to\player_zips\ --html
.\telem.exe diff baseline.zip degraded.zip
.\telem.exe explain path\to\replay.zip --top 5
.\telem.exe crash path\to\CrashReport.zip --html
.\telem.exe errors path\to\replay.zip --exclude-noise --dedupe
.\telem.exe harmony path\to\replay.zip --subsystems
.\telem.exe configs path\to\replay.zip --changed-only
.\telem.exe logs path\to\replay.zip --file tushonka
```

**Zero-PDB crash symbolization**: On SPT 5.0 IL2CPP, `telem crash` and `telem rva` resolve `GameAssembly.dll+0xRVA` frames directly from `BepInEx\interop\MethodAddressToToken.db` (already present in every SPT 5.0 install), combined with `dbghelp.dll` PDB lookup for native DLLs, `Iced` x64 disassembly around `RIP`, and Windows Event Log Display Event `4101` GPU TDR checks.

### 2. Live Inspection, IL2CPP RE, & Prototyping (No Restart Loop)

In-game, open the `~` console and run **`telem.dev on`** (enables HTTP `:7777`, Remote Control, and Live C# Eval **strictly in memory** without touching `com.odt.telemetry.cfg`, auto-reverting on exit; or toggle individual switches in BepInEx `F12` -> `Control Plane`). Then run from any normal non-elevated PowerShell window:

```powershell
# 1. Verify connectivity and see every mounted snapshot, action, and mutator
.\telem.exe doctor --json
.\telem.exe caps --summary

# 2. Discover & inspect live IL2CPP class layouts (real native field offsets 0x..., method RVAs, vtable slots)
.\telem.exe type --assemblies
.\telem.exe type --search HealthController
.\telem.exe type EFT.Player --filter ManualUpdate
.\telem.exe rva 0x6C2000 0x25F0FA0

# 3. Inspect live runtime objects and whatever you clicked in F7 UnityExplorerXDX
.\telem.exe inspect '@ue' --summary
.\telem.exe inspect '@camera.farClipPlane' '@player.Position'
.\telem.exe ue inspect '@camera'

# 4. Prototype a one-off C# snippet live on the Unity main thread via UnityExplorerXDX REPL
@'
UnityEngine.QualitySettings.shadowDistance
'@ | .\telem.exe eval

# 5. Query any of the 17 diagnostic snapshots live
.\telem.exe snap mods,il2cpp,errors,memory,scene,mipstreaming --summary
```

> **Windows PowerShell 5.1 tip**: Quote `@` shorthands (`'@ue'`, `'@camera'`), use `key=value` syntax on `telem action` (`.\telem.exe action raid/pose save=spot1`), or pipe JSON/C# via a single-quoted here-string (`@' ... '@ | .\telem.exe eval`), because PS 5.1 strips unescaped double quotes passed to native `.exe` arguments.

### 3. Microsecond Profiling & Repeatable A/B Benchmarks

```powershell
# Per-pass D3D11 GPU timestamps, RenderThread CPU ms, Dispatch/Draw counts, and UAV hazards
.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"

# Time-boxed ModulePatch C# method profiler (0% idle overhead, auto-unpatches on finish)
.\telem.exe probe bot_update --duration 5
.\telem.exe probe --file examples\presets\probe_custom_mod.json

# Time-boxed native x64 counter/histogram probe & crash-proof memory peek (pairs with Ghidra / Binary Ninja / IDA Pro)
.\telem.exe nprobe peek UnityPlayer.dll!0x0F94950 --bytes 24
.\telem.exe nprobe UnityPlayer.dll!0x0F94950 --sample '[rcx+0x18]:u32' --duration 3 --allow-jmp

# Time-boxed CoreCLR .NET 10 EventListener + Boehm GC + Il2CppObjectPool allocation profiler
.\telem.exe alloc --duration 8

# Repeatable flanking-baseline A/B sweep (Base_0 -> Test_0 -> Base_1) with automatic rollback
.\telem.exe bench --validate unity_shadows_ab.json
.\telem.exe bench --preset unity_shadows_ab.json

# Automated multi-raid load/soak/unload + post-raid static IL2CPP wrapper leak check
.\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks

# Deep Windows ETW CPU + CoreCLR JIT/Loader + Intel PresentMon capture (Administrator PowerShell)
.\telem.exe capture --duration 15 --tag streets_etw --wpr --presentmon
.\telem.exe butterfly latest --tid render --top 25
.\telem.exe butterfly latest --tid workers --top 25
.\telem.exe butterfly latest --tid all --top 25
```

### 4. Plug Your Own Mod Into Telemetry (`TelemetryBus`)

You do not even need a compile-time reference to `ODT-Telemetry.dll`. Add a single `public static object GetTelemetryState()` method to your `BasePlugin` class and Telemetry automatically discovers it, exposes it at `telem snap <yourmod>`, and includes it in every `F10` report (`snapshots/ext_<yourmod>.json`). For custom actions, benchmark mutators, ETW markers, and native code-cave registration, see [docs/MOD_INTEGRATION.md](docs/MOD_INTEGRATION.md) and copy [examples/TelemetryBusBridge.cs](examples/TelemetryBusBridge.cs).

### 5. AI Coding Agent Ready

Ships with [AGENTS.md](AGENTS.md) and [skills/spt-telemetry/SKILL.md](skills/spt-telemetry/SKILL.md) so coding agents (Antigravity, Claude Code, Codex, OpenCode, etc.) can inspect live objects, dump IL2CPP offsets, profile hot loops, triage player `.zip`s, and prove A/B gains using the exact same CLI commands.

---

## What It Measures Under the Hood

Every measurement comes from Unity 6, IL2CPP, CoreCLR `.NET 10`, BepInXDX, Harmony, D3D11, and Windows OS ground truth:

- **24/7 Client Recorder (`ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`)**: Zero-allocation 70-column trailing 60-second frame ring (Unity 6 `PlayerLoop` stages, `PresentWait`, `SetPass`/`ShadowCasters`, Boehm + CoreCLR GC tracking, DXGI VRAM, NVML GPU clock/temp/throttle) plus a 19-column 1-hour `session_heartbeat.csv` ring (including `coreclr_heap_mb` and `il2cpp_pool_live`). Mounts **14 domains / 17 snapshots / 27 live actions**, including EFT 1.3.5.1 `RenderStack` pipelines, `HiZGpuCulling`, `MipStreaming`, `ObjectsFactory` pools, `il2cpp` runtime/patch health (`ModulePatch.Missing`, `SharedBodyGuard`, `[InlinedInto]`, `ClassInjector`), and soft-coupled `UnityExplorerXDX` integration.
- **3-Layer Crash, Freeze & Hitch Watchdog (`ODT-Telemetry.Preloader.dll` + `OdtHangWatch.dll`)**: BepInEx 6 `BasePatcher` preloader loads `OdtHangWatch.dll` before plugins initialize, records boot/scene breadcrumbs into a 64 KB memory-mapped `blackbox.bin`, samples main-thread hitches (`>= 250 ms`), freezes (`>= 2,000 ms`), and sustained low-FPS bursts, and chains `SetUnhandledExceptionFilter` (never VEH/VCH) to write `crash_raw.json` directly from native Win32. Also harvests SPT 5.0 loader logs (`tushonka.log`, `tushonka.fault.*.log`).
- **Five Zero-Idle-Overhead Profilers & Runners**: `gpuprobe` (4-frame non-stalling D3D11 GPU timestamps + `ID3D11DeviceContext` vtable counters + `ComputeBuffer` caller attribution), `probe` (time-boxed `ModulePatch` method profiler with `SharedBody`/`[InlinedInto]` guards), `nprobe` (triple-gated native x64 counter/histogram probe + SEH-free `ReadProcessMemory` live peek for static disassembler/decompiler workflows such as Ghidra, Binary Ninja, or IDA Pro), `alloc` (zero-native-DLL CoreCLR `.NET 10` `EventListener` + Boehm GC & `Il2CppObjectPool` delta profiler), and `bench` (bracketed flanking-baseline A/B sweeps with `camera_pan`, paired screenshots, `UNITY_EXPLORER_UI_OPEN`/`GPU_CLOCK_CONFOUND` guards, and guaranteed rollback).
- **Standalone NativeAOT Host (`telem.exe`)**: Shares one `net10.0` library (`Shared/Telemetry.Shared.csproj`) with the plugin so offline `SUMMARY.md`, `REPORT.html`, `SignalAnalyzer`, `KnownIssuesEngine`, and `PrivacyScrubber` never drift.

### Safe Defaults, Hotkeys (`F12`), & In-Game `~` Console Commands

- **`F10`** (always active): Flush a privacy-scrubbed replay `.zip` with `SUMMARY.md` and `REPORT.html`.
- **`Shift+F10`** (requires `Enable HTTP Control Plane`): Trigger `telem.exe watch` without Alt-Tabbing.
- **`Ctrl+F10`** (requires `Enable Remote Control`): Start or abort the configured benchmark preset.
- **`~` Console Commands**: `telem.status`, `telem.flush [seconds]`, `telem.dev [on|off|status]` (in-memory only, never saved to `.cfg`), `telem.http [on|off|status]`, `telem.remote [on|off|status]`, `telem.eval [on|off|status]`, `telem.bench [preset|abort|status]`, and `telem.ue`.
- **Off by default for 24/7 safety**: `Enable HTTP Control Plane`, `Enable Remote Control`, `Enable Live C# Eval` (triple-gated), `Auto Save Freeze Dumps To Disk`, and `Enable Post-Raid Static Leak Scan`.

### Optional External Tools & Building From Source

- **Optional external tools**: DuckDB (`winget install DuckDB.cli`, only for `telem sql`), Windows Performance Toolkit (`winget install Microsoft.WindowsADK`, Admin PowerShell only for `--wpr` / `waits` / `butterfly`), Intel PresentMon 2.x (Admin PowerShell only for `--presentmon`).
- **Build from source** (`.NET 10+` SDK + VS C++ Build Tools for NativeAOT; MSYS2 UCRT64 `gcc` only if editing `Native/*.c`):
  ```powershell
  dotnet build Preloader\Telemetry.Preloader.csproj -c Debug
  dotnet build Client\Telemetry.Client.csproj -c Debug
  devshell; dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64
  dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj
  devshell; pwsh -NoProfile -File tools\package.ps1
  ```

### Documentation Map

- [docs/EXAMPLES.md](docs/EXAMPLES.md) - 12 real-world showcase cases for mod developers (live IL2CPP prototyping, leak hunting, player `.zip` triage, micro-stutters, GPU/RenderStack shaders, placebo-free A/B benches, native `nprobe` + ETW, and `TelemetryBus`)
- [docs/WORKFLOWS.md](docs/WORKFLOWS.md) - Step-by-step developer playbooks (live dev loop, IL2CPP RE, shaders, memory leaks, A/B benchmarks, ETW)
- [docs/MOD_INTEGRATION.md](docs/MOD_INTEGRATION.md) - Plug your own mod into Telemetry via zero-dep reflection or `TelemetryBus`
- [docs/HTTP_API.md](docs/HTTP_API.md) - Complete loopback HTTP API, all 17 snapshots, all 27 actions, `LiveInspector`, and `ExperimentSpec`
- [docs/DATA_SCHEMA.md](docs/DATA_SCHEMA.md) - Capture `.zip` layout, 70-column `frames.csv`, 19-column `session_heartbeat.csv`, `BundleSummary` JSON, and SQL cookbook
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) - Internal SPT 5.0 IL2CPP + CoreCLR `.NET 10` + NativeAOT architecture
- [docs/PLAYER_BUG_REPORT_MODE.md](docs/PLAYER_BUG_REPORT_MODE.md) - 24/7 player safety defaults, crash watchdog layers, and privacy scrubbing rules
- [AGENTS.md](AGENTS.md) & [skills/spt-telemetry/SKILL.md](skills/spt-telemetry/SKILL.md) - Zero-context AI coding agent entry point and runbook

## License

MIT License - see [LICENSE](LICENSE).
