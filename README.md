# ODT-Telemetry

Standalone SPT 4.1 client telemetry, bracketed A/B benchmarking, surgical profiling, and diagnostics platform paired with a zero-dependency host orchestrator (`just telem`) that unifies in-game frame counters, Unity camera and `PlayerLoop` timings, PresentMon GPU/Present metrics, and symbolized Native C++ + Mono C# JIT ETW traces into a single DuckDB capture bundle.

## Architecture

- **Shared QPC clock**: Every frame row, event, native ETW marker (`advapi32.dll` `EventWriteString` under provider `{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}`), and PresentMon 2.6.0 record uses Windows `QueryPerformanceCounter` ticks so DuckDB joins frames, GPU busy time, and CPU stacks cleanly.
- **Zero-alloc flight recorder**: Preallocated circular buffer (`36,000` frames by default) recording `dt_ms`, `ProfilerRecorder` render counters (1-frame lag aligned), nested camera cull/draw spans (`FPS Camera`, `BaseOpticCamera`, and nested shadow/icon cameras), optional 5-phase `PlayerLoop` timings, GC/heap stats, and 2 Hz weather/shadow/bot world scalars.
- **Pluggable domain registry (`ITelemetryDomain`)**: Self-describing domains (`core`, `render_shadows`, `raid`, `menu`, `bots`, `harmony`, `watchdogs`, `ui`) exposed over loopback `http://127.0.0.1:7777` without Alt-Tabbing out of `EscapeFromTushonka.exe`.
- **Declarative bracketed A/B runner**: Expands JSON presets into flanking-baseline interleaved sweeps (`Base_0 -> T0 -> Base_1 -> ...`) across any BepInEx plugin config, Unity `QualitySettings`, sun light, weather, or bot AI toggle, supporting optional preset `"weather"` pre-conditions and per-phase `settle_sec`/`measure_sec` overrides while pausing `SaveOnConfigSet` and guaranteeing full rollback on completion, abort, or unload.
- **Time-boxed surgical probes**: Attaches temporary Harmony hooks using a thread-local nesting stack (zero `__state` conflicts, `gshared` collision guard, inline warnings) for a few seconds and unpatches cleanly with zero permanent detour residue.
- **Live Mono JIT & native cave resolution**: Resolves raw ETW JIT addresses via `mono_jit_info_table_find` and labels registered native code caves (such as `Smoothie` `EnginePatch`/`MonoPatch` pages) and private executable pages (`DynamicCode`) while the client is still running, merging C# frames with offline `UnityPlayer.dll` and `mono-2.0-bdwgc.dll` symbols into one unified profile.

## In-Game Hotkeys (Configurable in F12)

- `F10`: Flush trailing instant-replay ring buffer (`60 s` default) + events into `BepInEx/plugins/ODT-Telemetry/captures/`.
- `Shift+F10`: Signal `just telem watch` on `127.0.0.1:7778` to run a coordinated WPR + PresentMon + live JIT capture without Alt-Tab.
- `Ctrl+F10`: Run the configured JSON A/B benchmark preset from `presets/` (`sun_shadows.json` by default).

## Common Host Commands

```powershell
just telem status
just telem caps
just telem snap shadows
just telem snap bots
just telem snap harmony
just telem snap leaks
@'
{"save":"streets_lexos_sun"}
'@ | just telem action raid pose --file -
@'
{"cloud_density":-1.0,"hour":12.0}
'@ | just telem action weather set --file -
just telem capture --duration 15 --tag streets_sun --snapshots shadows,bots
just telem bench sun_shadows.json --etw --presentmon
just telem probe bot_update --duration 5
just telem probe physics_casts --duration 5 --callers
# `capture`, `bench`, and `probe` default to `--delay 3` + `--beep` + foreground-window check; pass `--delay 0` / `--no-beep` to skip.
just telem report latest --rebuild --print
just telem compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
just telem sql latest "SELECT phase_name, p50_dt, p95_dt FROM v_phase_summary"
just telem smoke --location tarkovstreets --duration 600
just telem watch
```

## Build & Tests

```powershell
just build Telemetry
dotnet build mods/Telemetry/Client/Telemetry.Client.csproj -c Release
python -m unittest discover -s mods/Telemetry/tools/telem/tests -v
```
