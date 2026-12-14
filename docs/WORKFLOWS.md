# Workflows & Playbooks

This guide covers end-to-end recipes for both human developers (manual hotkeys and PowerShell scripts) and LLM coding agents, plus one-time offline symbol setup for deep ETW stack traces.

## 1. Setting Up Offline Unity and Mono Symbols (Optional, Recommended for `--etw`)

Without PDB symbols, `wpr`/`xperf` shows `UnityPlayer.dll!0x...` for native C++ frames (while live Mono C# JIT methods still resolve via `/jit/resolve`). Caching `UnityPlayer.dll`, `mono-2.0-bdwgc.dll`, and Windows system PDBs once locally makes every ETW capture fast and 100% offline.

1. Install **Debugging Tools for Windows** (included in the Windows SDK, `winget install Microsoft.WindowsSDK.10.0.26100`) to get `symchk.exe`.
2. Create `C:\symbols` and fetch symbols for the SPT client's native engine binaries once:
   ```powershell
   $symchk = "C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\symchk.exe"
   $spt = "C:\Games\SPT"
   New-Item -ItemType Directory -Force -Path C:\symbols | Out-Null

   & $symchk "$spt\UnityPlayer.dll" /s "srv*C:\symbols*https://symbolserver.unity3d.com"
   & $symchk "$spt\MonoBleedingEdge\EmbedRuntime\mono-2.0-bdwgc.dll" /s "srv*C:\symbols*https://symbolserver.unity3d.com"
   & $symchk "$env:SystemRoot\System32\ntdll.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
   & $symchk "$env:SystemRoot\System32\d3d11.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
   ```
3. Verify with `.\telem.exe doctor` - `Offline Symbols` should report cached PDBs. If your cache lives elsewhere, set `$env:TELEM_SYMBOLS_PATH = "srv*D:\MySymbols"`.

`SPT-Telemetry` always passes `srv*C:\symbols` (without an `https://` upstream) to `xperf -quiet -symbols`, guaranteeing offline post-processing never hangs waiting on remote symbol servers.

## 2. Manual / Hotkey Workflow (Fast In-Game Debugging)

Best when playing normally and hunting intermittent stutters, hitches, or quick before/after checks:

1. **Instant Hitch Replay (`F10`)**:
   - Play normally; the zero-alloc ring buffer continuously holds the last 5 minutes (36,000 frames).
   - Right after a stutter, freeze, or bug, press `F10`. The HUD banner confirms the save: `ODT-Telemetry` flushes the trailing 60 seconds (`Flight Recorder -> Replay Flush Seconds`) and the 1-hour `session_heartbeat.csv` along with `SUMMARY.md`, offline interactive `REPORT.html`, live domain `snapshots/*.json`, head+tail spam-collapsed `logs/`, and a privacy-scrubbed `<capture_id>.zip` archive in `captures/`.
   - Later, double-click `REPORT.html` inside the `.zip`, drop the `.zip` onto `telem.exe`, or run `.\telem.exe report latest --html` / `.\telem.exe explain latest --top 5` to inspect GC frames, camera spikes, and `PlayerLoop` stage outliers, or batch-triage multiple replays with `.\telem.exe triage path\to\replays_folder\ --html`.
2. **Zero-Alt-Tab Deep Capture (`Shift+F10`)**:
   - Enable `Control Plane -> Enable HTTP Control Plane` in BepInEx `F12` (disabled by default for end users).
   - Open an **Administrator PowerShell** once before launching the game and run:
     ```powershell
     .\telem.exe watch --duration 15 --wpr --presentmon
     ```
   - Play in fullscreen/borderless. Whenever you encounter a slow spot, press `Shift+F10`. The watch daemon runs WPR + PresentMon + frame capture + live JIT resolve + `SUMMARY.md`/`REPORT.html` bundling while you never leave the game.
3. **One-Key A/B Benchmark (`Ctrl+F10`)**:
   - Enable `Control Plane -> Enable Remote Control` in BepInEx `F12` (disabled by default for end users).
   - Set `Hotkeys -> Default Benchmark Preset` in `F12` (defaults to `sun_shadows.json`, or drop your own `.json` into `BepInEx/plugins/ODT-Telemetry/presets/`).
   - Stand still in raid and press `Ctrl+F10` (press again to abort cleanly and restore all settings).

## 3. Scripted PowerShell Workflow (Repeatable Mod Optimization)

Best when iterating on a mod feature and comparing builds deterministically (enable `Control Plane -> Enable HTTP Control Plane` and `Enable Remote Control` in BepInEx `F12` first):

1. **Inspect your mod's exact BepInEx config keys**:
   ```powershell
   .\telem.exe snap configs --param guid=com.example.mymod
   ```
2. **Save a reproducible raid spot**:
   ```powershell
   @'
   {"save":"streets_lexos_sun"}
   '@ | .\telem.exe action raid/pose --file -
   ```
3. **Copy and customize [`examples/presets/ab_config_toggle.json`](../examples/presets/ab_config_toggle.json)**:
   - Keep `"interleave_baselines": true`, `"freeze_cam": true`, `"lock_weather": true`.
   - Include `"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0}` for any rendering/lighting/shadow test so clouds cannot cross `0.4` mid-sweep.
   - Set `settle_sec` long enough for your feature to finish applying (`>= 1.3 s` for weather/sun; `>= 8-10 s` for multi-frame budgeted state machines).
4. **Validate and run the A/B benchmark**:
   ```powershell
   .\telem.exe bench --validate examples\presets\ab_config_toggle.json
   .\telem.exe bench --file examples\presets\ab_config_toggle.json
   ```
5. **Compare two builds or unscoped vs. scoped captures**:
   ```powershell
   .\telem.exe diff latest~1 latest
   ```
6. See [`examples/scripts/quick_ab_test.ps1`](../examples/scripts/quick_ab_test.ps1) for a complete runnable script and [`examples/scripts/parse_report.py`](../examples/scripts/parse_report.py) for automated pass/fail assertions.

## 4. Autonomous LLM / Coding-Agent Workflow

When working with an AI coding agent in your mod repository:

1. **Install the skill** (optional, or point the agent straight at `SPT-Telemetry`): copy `skills/spt-telemetry/SKILL.md` into your workspace's agent skills directory, or open your agent in `SPT-Telemetry` / `SPT-Telemetry-Host/` where `AGENTS.md` is auto-discovered.
2. **Typical agent loop**:
   - **Orient**: Agent runs `.\telem.exe doctor --json` and `.\telem.exe status` to inspect live state and see whether the current shell is elevated.
   - **Audit**: Agent runs `snap harmony`, `snap errors`, `snap bots`, `snap shadows`, or `snap configs` (non-elevated) to narrow hypotheses without guessing.
   - **Targeted probe**: Agent runs `.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"` for GPU/shader passes, or creates a custom `ProbeSpec` JSON targeting your mod's suspect `Update`/`LateUpdate` methods and runs `.\telem.exe probe --file ... --duration 5` to get exact `ms/frame` and top callers with zero permanent overhead.
   - **Elevated ETW + PresentMon handoff**: Because most agent shells run non-elevated, the agent gives you one copy-paste **Administrator PowerShell** command (`.\telem.exe capture --duration 15 --wpr --presentmon` for lean CPU/CSwitch, or `--wpr-profile deep --presentmon` when Disk/File I/O, hard page faults, `VirtualAlloc`, or CPU frequency/C-state data is needed for `ETWAnalyzer`/WPA). You Alt-Tab to the game, wait for completion, and reply "done".
   - **Analyze & verify**: Agent runs `.\telem.exe report latest --html`, `.\telem.exe explain latest --top 5`, `.\telem.exe butterfly latest --module UnityPlayer`, or ad-hoc `.\telem.exe sql latest "..."` queries to verify whether gains came from `Main`, `Render`, `Optic`, or `GPU`, implements the fix, and re-runs `diff latest~1 latest` to prove the delta statistically.

## 5. Scenario-Specific Playbooks

### Sun Shadows, Culling & PiP Optics

- Run `.\telem.exe bench --preset sun_shadows.json` on a clear sunny outdoor spot to separate `DistantShadow`, shadow distance, cascade count, and overcast cutoff costs.
- For PiP scope optimizations, always benchmark **both unscoped and scoped** (`@' {"aiming":true} '@ | .\telem.exe action raid/ads --file -` or ADS manually before running `derp_scoped.json` / your custom preset), and inspect `optic_total_ms`, `optic_cull_ms`, `optic_draw_ms`, `main_cull_ms`, and `main_draw_ms` in `frames` via `telem sql`.
- If you record a free-play capture where you ADS on and off, `SUMMARY.md` and `REPORT.html` automatically generate a **Scoped vs. Unscoped Split** summary whenever both states have at least 20 frames.

### Bot AI CPU vs. Bot Rendering Cost

- Run `.\telem.exe bench --preset bots_pause_ab.json` at a steady bot count. Because `eft:Bots.PauseAI` pauses AI ticks without despawning bots, `delta median` cleanly isolates AI + raycast CPU from skinning/animator/rendering cost.
- Follow immediately with `.\telem.exe probe bot_update --duration 5` and `.\telem.exe probe physics_casts --duration 5` to see which mod or vanilla subsystem issues the most `Physics.Raycast`/`SphereCast`/`OverlapSphere` calls per frame.

### UI Layout Rebuild Stutters (Main Menu, Inventory, HUD)

- Trigger a 2-second UI rebuild capture while clicking through menus or opening inventory:
  ```powershell
  @'
  {"duration_sec":2.0}
  '@ | .\telem.exe action ui/capture --file -
  Start-Sleep -Seconds 2.5
  .\telem.exe snap ui
  ```
- Inspect `rect_transform_setters.redundant_pct` (redundant setter spam writing unchanged values every frame) and `ui_rebuild_hooks.top_callers` to identify which UI mod is triggering `LayoutRebuilder.MarkLayoutForRebuild` every frame.

### Full-Modlist Stability, Harmony Collisions & Post-Raid Leak Audit

- **Harmony audit**: `.\telem.exe snap harmony --param collisions_only=true --out harmony.json` catches multi-mod prefix short-circuits, stacked transpilers, Mono `gshared` generic traps, and small inlined target methods.
- **Passive watchdogs**: `.\telem.exe snap errors` shows deduplicated exceptions attributed to plugin assemblies, plus any mod flipping `GarbageCollector.GCMode` or replacing Unity's `PlayerLoop`.
- **Post-raid leak scan**: `Watchdogs -> Enable Post-Raid Static Leak Scan` defaults to **`false`** so normal play has zero post-raid stutter. To audit leaks after leaving a raid, either enable `Enable Post-Raid Static Leak Scan` in BepInEx `F12` before the raid (wait ~10-15 s on `MainMenu` for `post_raid_auto`, then run `.\telem.exe snap leaks --param resources=true`), or leave auto-scan off and trigger an on-demand scan ~10 s after returning to `MainMenu`:
  ```powershell
  .\telem.exe snap leaks --param now=true --param resources=true
  ```
  Verify `plugins_scanned == total_assemblies` (every loaded plugin assembly scanned under per-assembly node budgeting) and inspect `leaks[]` for any mod retaining `Player`, `BotOwner`, `GameWorld`, or airdrop references after raid unload. (Avoid calling `--param now=true` after a `post_raid_auto` scan has already completed if you want to preserve its results.)

### Automated Multi-Raid Soak Suite (`smoke`)

From `MainMenu` (or `HideoutGame`) in PowerShell, run:

```powershell
.\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks
```

This single command orchestrates automated multi-raid load, in-raid soak, unload, and post-raid leak verification end-to-end:

1. Triggers `menu/start_raid` for each raid (safely unloading `HideoutGame` if needed) and waits for `in_raid == true`.
2. Soaks in raid for `--raid-sec` seconds while collecting frame vitals, memory/VRAM/pool growth, and errors.
3. Calls `menu/leave_raid`, waits for return to `MainMenu`, and runs post-raid static leak verification (`--check-leaks`) to detect surviving `Player`, `BotOwner`, `GameWorld`, or airdrop references across raids.
