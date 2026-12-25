# Workflows & Playbooks (SPT 5.0 / v3.0)

Step-by-step guides written for **zero-context usage** by any SPT 5.0 mod developer or AI coding agent: from turning on live tools in 10 seconds to live IL2CPP inspection, shader profiling, leak hunting, automated multi-raid soaks, and deep Windows ETW traces.

---

## 1. The 5-Minute Live Mod-Development Loop (No Restart Required)

Traditional IL2CPP modding wastes hours restarting `EscapeFromTarkov.exe` just to check a field value, inspect an object, or test an idea. Use this loop instead:

1. **Enable dev tools in memory**: In-game, press `~` (EFT console) and type:
   ```text
   telem.dev on
   ```
   This enables HTTP `:7777`, Remote Control, and Live C# Eval **in memory only** (`DevSessionOverride`). Your `com.odt.telemetry.cfg` is never touched, and everything reverts cleanly to safe `false` defaults on next launch. (Alternatively toggle individual switches live in BepInEx `F12` -> `Control Plane`.)
2. **Verify connection and discover mounted tools**:
   ```powershell
   .\telem.exe doctor --json
   .\telem.exe caps --summary
   ```
3. **Inspect live IL2CPP class layouts and RVAs**:
   ```powershell
   .\telem.exe type EFT.Player --filter ManualUpdate
   .\telem.exe rva 0x6C2000 0x25F0FA0
   ```
   Prints live `Il2CppClass*`, instance size, inheritance chain, real native byte offsets (`0x...`), and method RVAs + vtable slots directly from the running IL2CPP VM.
4. **Point-and-click inspection with `UnityExplorerXDX` (`F7`)**:
   - Press `F7` in-game, pick any 3D object or UI panel with **Mouse Inspector**, then dump it from your terminal:
     ```powershell
     .\telem.exe inspect '@ue' --summary
     .\telem.exe type '@ue' --no-methods
     .\telem.exe inspect '@ue[0].transform.position' '@camera.farClipPlane'
     ```
   - Or push any object found by Telemetry directly into a UnityExplorer tab:
     ```powershell
     .\telem.exe ue inspect '@camera'
     ```
5. **Prototype C# expressions live on the Unity main thread (`telem eval`)** (note: `UnityExplorerXDX`'s `Mono.CSharp` REPL compiles C# 5 syntax, so use `string.Format` and explicit `!= null` checks instead of `$""` or `?.`):
   ```powershell
   @'
   var cm = EFT.CameraControl.CameraManager.Instance;
   var cam = cm != null ? cm.Camera : null;
   cam != null ? string.Format("{0} far={1} fov={2}", cam.name, cam.farClipPlane, cam.fieldOfView) : "no camera"
   '@ | .\telem.exe eval
   ```
   Add `--inspect` to open the returned object directly in UnityExplorer, or `--using EFT.Visual,RenderStackStructure` to import extra namespaces.
6. **Hide UnityExplorer before measuring FPS**:
   ```powershell
   .\telem.exe ue ui --hide
   ```

> **Windows PowerShell 5.1 quoting note**: PS 5.1 strips unescaped `"` passed to native `.exe` arguments and treats bare `@` as variable splatting. Always quote `'@ue'` / `'@camera'`, use `key=value` syntax on `telem action`, or pipe JSON/C# via `@' ... '@ | .\telem.exe ...`.

---

## 2. Manual Hotkey Workflow (Everyday Play & Bug Capture)

Best when playing normally and catching intermittent stutters, freezes, or bugs:

1. **Instant Hitch Replay (`F10`, always active)**:
   - Play normally; the zero-alloc ring buffer continuously holds the last 5 minutes (36,000 frames) plus a 1-hour 10-second session heartbeat.
   - Right after a stutter, error, or bug, press **`F10`**. A top-left HUD banner confirms the save: Telemetry writes `SUMMARY.md`, offline interactive `REPORT.html`, `frames.csv`, `session_heartbeat.csv`, `events.jsonl`, `status.json`, all 17 `snapshots/*.json` (plus any `TelemetryBus` `ext_*.json`), head+tail spam-collapsed logs (including `tushonka.log` and sibling server `spt*.log`), and a privacy-scrubbed `<capture_id>.zip` in `BepInEx\plugins\ODT-Telemetry\captures\`.
   - Open `REPORT.html` directly, drag the `.zip` onto `telem.exe`, or run `.\telem.exe report latest --html` / `.\telem.exe explain latest --top 5`.
2. **Zero-Alt-Tab Deep ETW + PresentMon Capture (`Shift+F10`)**:
   - Turn on `Enable HTTP Control Plane` in `F12` (or `telem.dev on` in `~`).
   - In an **Administrator PowerShell**, start the background listener once:
     ```powershell
     .\telem.exe watch --duration 15 --wpr --presentmon
     ```
   - Play fullscreen/borderless and press **`Shift+F10`** whenever you hit a slow area.
3. **One-Key A/B Benchmark (`Ctrl+F10`)**:
   - Turn on `Enable Remote Control` in `F12` (or `telem.dev on` in `~`).
   - Choose `Hotkeys -> Default Benchmark Preset` (built-in presets: `unity_shadows_ab.json`, `sun_shadows.json`, `bots_pause_ab.json`, or drop your own `.json` into `BepInEx\plugins\ODT-Telemetry\presets\`).
   - Stand still in raid and press **`Ctrl+F10`** (press again to abort cleanly and roll back all changes).

---

## 3. Repeatable Mod A/B Benchmarking (`telem bench`)

Never trust "feels smoother" numbers. Always compare before/after builds or config toggles with locked weather, locked pose, and interleaved flanking baselines (`Base_0 -> Test_0 -> Base_1`):

1. **Find your mod's exact BepInEx config keys**:
   ```powershell
   .\telem.exe snap configs --guid com.example.mymod
   ```
2. **Save a reproducible raid spot**:
   ```powershell
   .\telem.exe action raid/pose save=factory_gate_sun
   ```
3. **Hide `UnityExplorerXDX`** (prevents `UNITY_EXPLORER_UI_OPEN` IMGUI confound):
   ```powershell
   .\telem.exe ue ui --hide
   ```
4. **Customize [examples/presets/ab_config_toggle.json](../examples/presets/ab_config_toggle.json)**:
   - Keep `"interleave_baselines": true`, `"freeze_cam": true`, `"lock_weather": true`.
   - Lock clear sky (`"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0}`) for rendering/shadow tests so clouds cannot cross `0.4` mid-sweep.
   - Set `"settle_sec"` long enough for your feature to settle (`>= 1.3 s` for weather/sun; `>= 2.0 s` for temporal shaders).
   - For temporal effects (DLSS, TAA, HBAO, SSR, custom shaders), add `"camera_pan": {"enabled": true, "yaw_deg": 45.0, "pitch_deg": 0.0, "ping_pong": true}` and `"capture_screenshots": true`.
5. **Validate and run**:
   ```powershell
   .\telem.exe bench --validate --file my_ab.json
   .\telem.exe bench --file my_ab.json
   ```
6. **Compare two builds or captures**:
   ```powershell
   .\telem.exe diff latest~1 latest
   ```
   See [examples/scripts/quick_ab_test.ps1](../examples/scripts/quick_ab_test.ps1) for a complete runnable script and [examples/scripts/parse_report.py](../examples/scripts/parse_report.py) for automated pass/fail CI gates.

---

## 4. Scenario-Specific Diagnostic Playbooks

### A. EFT 1.3.5.1 `RenderStack`, Shaders & `ComputeBuffer` Optimization

1. **Inspect active RenderStack pipelines**:
   ```powershell
   .\telem.exe snap scene --summary
   ```
   Shows `CameraManagerRs`, `FPS Camera RS` resolution, active upscaler (`DlssUpscaler`, etc.), all `IFeatureRenderer` and `IImageEffect` passes, `RenderStackVolumeSystem` errors, `HiZGpuCulling`, and duplicate `RenderTexture` groups.
2. **Time every GPU pass and find UAV hazards**:
   ```powershell
   .\telem.exe gpuprobe --duration 4 --camera "FPS Camera"
   ```
   Breaks down every `[rs]` `RenderStack` stage (`[rs] Image Effects`, `[rs] HBAO`, `[rs] SSR`, `[rs] DLSS Upscaler`, etc.) into RenderThread CPU ms, hardware D3D11 GPU p50/p95 ms, share %, `Dispatch`/`Draw` counts, upload/readback KB, UAV read-after-write hazards, and managed `ComputeBuffer`/`CommandBuffer.DispatchCompute` callers.
3. **Measure sun shadows & weather cutoffs**:
   ```powershell
   .\telem.exe bench --preset sun_shadows.json
   ```

### B. Hunting Slow C# Methods & CoreCLR / Boehm GC Stutters

1. **Find slow C# methods without editing your code**:
   ```powershell
   .\telem.exe probe mods --duration 5
   .\telem.exe probe bot_update --duration 5
   .\telem.exe probe physics_casts --duration 5
   .\telem.exe probe --file examples\presets\probe_custom_mod.json
   ```
   Uses time-boxed `ModulePatch` detours with IL2CPP `SharedBodyAttribute` / `[InlinedIntoAttribute]` guards, native RVA deduplication, and `OdtHang_CaptureBacktrace` native caller unwinding. Automatically unpatches when finished (`0%` idle overhead).
2. **Find CoreCLR `.NET 10` allocation storms and `Il2CppObjectPool` growth**:
   ```powershell
   .\telem.exe alloc --duration 8
   ```
   Subscribes to `Microsoft-Windows-DotNETRuntime` `GCAllocationTick` / `GCStart` / `ExceptionThrown` strictly during the window and reports top allocating .NET types (`MB/s`), GC pause counts, Boehm GC heap delta, and `Il2CppObjectPool` live wrapper delta.

### C. Post-Raid Memory, Pool, MipStreaming & IL2CPP Wrapper Leaks

1. **Inspect current memory, pools, and mip streaming**:
   ```powershell
   .\telem.exe snap memory,il2cpp,mipstreaming,session_raids --summary
   ```
2. **Check for leaked `Il2CppObjectBase` raid wrappers after exiting a raid**: Wait ~5-10 seconds after returning to `MainMenu` / `ExitStatus`, then run:
   ```powershell
   .\telem.exe snap leaks --param now=true --param resources=true
   ```
   Scans every loaded CoreCLR plugin's static fields for retained `Player`, `BotOwner`, `GameWorld`, or destroyed `UnityEngine.Object` wrappers, and verifies post-Gen2-GC `Il2CppObjectPool` live delta.
3. **Automate a full multi-raid soak test**: From `CharacterSelection` (run `.\telem.exe action menu/select_character` first if on boot screen) or `MainMenu` / `HideoutGame`:
   ```powershell
   .\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks
   ```

### D. Triaging Player `.zip`s & Native Hard Crashes

1. **One-command player report triage**:
   ```powershell
   .\telem.exe report path\to\replay.zip --html
   .\telem.exe triage path\to\folder_of_zips\ --html
   ```
   Check **Key Findings**, **IL2CPP Runtime / Patch Health** (`ModulePatch.Missing`, `SharedBodyGuard` skips, `[InlinedInto]` targets, `CoreCLR` heap, `Il2CppObjectPool`), **What Changed Since Last Clean Session**, **Subsystem Suspects**, and **Top Real Errors** (`COROUTINE_KILLED` first, separating depth <= 1 throwing patchers from depth >= 2 ancestor `DMD` wrappers).
2. **Native crash & early-boot crash forensics**:
   ```powershell
   .\telem.exe crash path\to\CrashReport.zip --html
   .\telem.exe logs path\to\CrashReport.zip --file tushonka
   .\telem.exe logs path\to\CrashReport.zip --file Player-prev
   ```
   `telem crash` symbolizes `GameAssembly.dll+0xRVA` frames offline via `MethodAddressToToken.db` (or `methods.tsv`), resolves Windows/CoreCLR/native DLL PDBs via `dbghelp.dll`, disassembles the 64 bytes around `RIP` with `Iced`, reads `blackbox_<pid>.bin` breadcrumbs, and checks Windows Event Log Display Event `4101` for GPU driver TDR resets within `+-10 min`.
3. **If the game crashed before bundling**:
   ```powershell
   .\telem.exe harvest
   ```
   Collects `LogOutput.log`, `Player.log`, `Player-prev.log`, `tushonka.log`, `tushonka.fault.*.log`, newest EFT `Logs/log_*/*`, sibling server `spt*.log`, and any pending `crash_raw*.json` with EFT closed.

### E. Native Binary Analysis Loop: Static Disassembler/Decompiler + Live `telem nprobe`

When analyzing native hotspots in `UnityPlayer.dll` or `GameAssembly.dll`, pair static whole-binary proof in your disassembler/decompiler (Ghidra, Binary Ninja, IDA Pro, etc.) with live runtime distributions via `telem nprobe`:

1. **Discover and inspect live bytes safely (`nprobe peek`)**: Read globals, struct fields via pointer chains, or function prologues (`auto_patch_len` and `probeable` check) without touching executable code:
   ```powershell
   .\telem.exe nprobe peek UnityPlayer.dll!0x0F94950 --bytes 24
   .\telem.exe nprobe peek UnityPlayer.dll!0x14DF88C --chain 0x8,0x10 --bytes 32
   ```
2. **Measure live call rates, thread splits, and argument/field histograms (`nprobe`)**: Requires `telem.dev on` (triple-gated). Attaches a stop-the-world RX trampoline for 0.25-15 s, preserves all 15 GPRs + RSP + RFLAGS + XMM0..5, and auto-reverts cleanly:
   ```powershell
   # Measure live CBManager.m_Buffers.size ([rcx+0x18]:u32) distribution at SetCB entry
   .\telem.exe nprobe UnityPlayer.dll!0x0F94950 --sample '[rcx+0x18]:u32' --duration 3 --allow-jmp

   # Measure signed samplerSlot (<0 ratio) or FindPropertyIndex count distribution
   .\telem.exe nprobe UnityPlayer.dll!0x00881D0 --sample 'edx:i32' --duration 3 --allow-jmp

   # Capture top 16 caller sites (auto-resolved to Module+0xRVA, IL2CPP, or NativeCave)
   .\telem.exe nprobe UnityPlayer.dll!0x112D1B0 --sample retaddr --duration 3
   ```
   Pass `--file spec.json` (or pipe JSON via stdin) to probe up to 8 native sites simultaneously in one run. Direct memory dereference expressions (`[reg+off]`, `[[reg+off1]+off2]`) perform fast non-SEH reads after a canonical-address check so hot loops stay near-zero overhead; always verify live pointer chains and offsets with `nprobe peek` before sampling dereferences. Always keep your static disassembler/decompiler as the authority for proving all writers and invalidation paths before shipping a permanent native patch.

### F. Deep Windows ETW CPU Traces (`--wpr`, Optional Admin PowerShell)

1. **Offline PDB cache setup (optional, one-time)**:
   - On SPT 5.0 IL2CPP, `GameAssembly.dll` symbols resolve automatically with **zero PDBs** via `BepInEx\interop\MethodAddressToToken.db`, and CoreCLR `.NET 10` plugin symbols are captured automatically inside `trace.etl` via `tools/eft_cpu.wprp` (`Microsoft-Windows-DotNETRuntime` `0x19` + `DotNETRuntimeRundown` `0x58`/`0x98`).
   - Note that EFT's custom `UnityPlayer.dll` has no public Unity symbol server PDB; cache Windows OS + Direct3D PDBs (`ntdll.dll`, `d3d11.dll`, `dxgi.dll`, `coreclr.dll`) once into `C:\symbols` using `symchk.exe` from the Windows SDK:
     ```powershell
     $symchk = "C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\symchk.exe"
     New-Item -ItemType Directory -Force -Path C:\symbols | Out-Null
     & $symchk "$env:SystemRoot\System32\ntdll.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
     & $symchk "$env:SystemRoot\System32\d3d11.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
     & $symchk "C:\Games\SPT5\dotnet\coreclr.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
     ```
2. **Capture a lean CPU + PresentMon trace (Administrator PowerShell)**:
   ```powershell
   Start-Sleep -Seconds 3; .\telem.exe capture --duration 15 --tag streets_etw --wpr --presentmon
   ```
   Use `--wpr-profile deep` instead of `--wpr` when you also need DiskIO, FileIO, HardFaults, VirtualAllocation, and CPU Frequency/Power for `ETWAnalyzer` or Windows Performance Analyzer (WPA).
3. **Analyze ETW results**:
   ```powershell
   .\telem.exe butterfly latest --module IL2CPP --top 20
   .\telem.exe butterfly latest --tid render --top 25
   .\telem.exe butterfly latest --tid workers --top 25
   .\telem.exe butterfly latest --tid all --top 25
   .\telem.exe butterfly latest --module UnityPlayer --callers --callees
   .\telem.exe waits latest --tid main
   .\telem.exe explain latest --top 5
   ```
   `telem.exe` splits `GameAssembly.dll` into `IL2CPP:<Assembly>` buckets and `***unknown***` into CoreCLR/NativeCave buckets independently with zero double-counting, resolves stripped native and IL2CPP caller/callee chains via `SN` anchors, supports `--tid render`, `--tid workers` (all non-Main/non-Render worker threads combined), `--tid all` (full process rollup with total `CSwitch CPU ms/fr`), or comma-separated numeric TIDs for fast ~2 s per-frame-normalized breakdowns (resolving registered `NativeCaves`, `UnityPlayer.dll` 256B RVA buckets, and offline `GameAssembly.dll` IL2CPP RVAs), and always passes `-quiet` and strictly offline `_NT_SYMBOL_PATH` (`srv*C:\symbols`) to `xperf`.
