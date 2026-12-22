# 24/7 Player Bug-Reporting Mode & Safety Specification (v3.0 / SPT 5.0)

`SPT-Telemetry` v3.0 is designed to stay installed 24/7 on normal player SPT 5.0 installs with zero open network ports, negligible runtime overhead, automatic privacy scrubbing, and instant one-button `F10` / automatic crash reporting.

## 1. Universal Ground-Truth Design

In a heavily modded SPT 5.0 install, mod authors cannot expect every third-party mod to integrate custom logging, and players should never need to install Python, .NET runtimes, or debuggers before sharing a bug report. Telemetry derives evidence directly from Unity `6000.5.7f1`, IL2CPP, CoreCLR `.NET 10`, `BepInXDX`, `ModulePatch` / Harmony, D3D11, and Windows OS ground truth:

- **Safe 24/7 client plugin + early-boot preloader**: Zero open ports by default, zero remote control, zero live C# eval, zero post-raid scan stutters, and continuous low-overhead flight recording (`frames.csv` 60 s high-res ring + `session_heartbeat.csv` 19-column 1-hour ring + 64 KB mmap `blackbox.bin`).
- **Two-tier offline output inside every `.zip`**: Plain-English `SUMMARY.md` for instant Discord/GitHub triage AND self-contained offline dark-mode `REPORT.html` (symptom filter, interactive charts, Boehm/CoreCLR/`Il2CppObjectPool` metrics, `IL2CPP Patch Health`, session diff, subsystem suspects, searchable configs/Harmony/errors).
- **Survives crashes before `Plugin.Load()`**: `BepInEx/patchers/ODT-Telemetry.Preloader.dll` (BepInEx 6 `BasePatcher`) loads `OdtHangWatch.dll` before plugins initialize and records plugin startup breadcrumbs into `blackbox.bin`, capturing native crashes on both Windows and Linux/Wine/Proton and harvesting SPT 5.0 `tushonka.log` / `tushonka.fault.*.log`.

## 2. Shipped v3.0 Defaults & Runtime Footprint

| Subsystem | Shipped v3.0 Default | 24/7 Runtime Overhead |
|---|---|---|
| **Loopback HTTP Server (`127.0.0.1:7777`)** | **Disabled** (`Enable HTTP Control Plane = false`, `Enable Remote Control = false`, `Enable Live C# Eval = false`; live-toggleable in `F12` or in-memory via `~` `telem.dev on`) | `0.00 ms/f`, `0 B` |
| **Flight Recorder (`RingRecorder`)** | 70 cols, 36k frames (~7.8 MB), Unity 6 `ProfilerRecorder`s, camera hooks, 2 Hz DXGI/NVML/physics/weather scalars | `< 0.05 ms/f`, `0 B/f` alloc |
| **Session Heartbeat Ring (`SessionHeartbeatRing`)** | 360 slots x 19 cols at 10 s cadence (1 hour of FPS, RAM, Boehm, CoreCLR, `Il2CppObjectPool`, VRAM, bundles, `ObjectsFactory` pools, mip uploads, bots, physics, real errors; ~32 KB) | `~0.00 ms/f` (0.1 Hz) |
| **`PlayerLoop` Stage Timing** | **Enabled** (`Always Time PlayerLoop Stages = true`) | `~0.004 ms/f`, `0 B/f` |
| **Passive Watchdogs** (`logMessageReceivedThreaded`, BepInEx `ILogListener`, `FirstChanceException`, `UnobservedTaskException`, passive `GCMode` polling) | **Enabled** (attribution computed off-lock so log callbacks never stall main thread; throwing vs ancestor `DMD` split; `COROUTINE_KILLED` detection) | `~0.00 ms/f` idle |
| **Freeze, Hitch & Crash Watchdog (`OdtHangWatch.dll` + `ODT-Telemetry.Preloader.dll`)** | **Enabled** (lock-free ~5 ns heartbeat, 64 KB mmap `blackbox.bin`, chained `SetUnhandledExceptionFilter`, strictly never VEH/VCH) | `~0.000005 ms/f`, `0 B/f` |
| **Post-Raid Static Leak Scan** | **Disabled** (`Enable Post-Raid Static Leak Scan = false`; opt-in in `F12` or on-demand via `snap leaks --param now=true`) | `0 ms` post-raid |
| **On-Demand `F10` / Auto Crash Bundle** | Writes `SUMMARY.md`, `REPORT.html`, `frames.csv`, `session_heartbeat.csv`, `events.jsonl`, `status.json`, all 17 `snapshots/*.json` + `TelemetryBus` `ext_*.json`, head+tail spam-collapsed `logs/` (including `tushonka.log` and `SPT_Runtime\user\logs\spt\*.log`), and privacy-scrubbed `.zip` | Async background worker on `F10` or post-crash launch |

## 3. Automatic Privacy & PII Scrubbing Rules (`PrivacyScrubber.cs`)

Before any text artifact (`SUMMARY.md`, `REPORT.html`, `configs.json`, `crash_raw.json`, `snapshots/*.json`, `events.jsonl`, `logs/*`) enters a `.zip`, a single `PrivacyScrubber` pass redacts:

1. **Windows, Linux, and Wine/Proton user paths**: `C:\Users\<user>`, `/home/<user>`, and `Z:\home\<user>` replaced with `<REDACTED>`.
2. **Custom install root & machine name**: SPT install path replaced with `<SPT_ROOT>` and `Environment.MachineName` replaced with `<HOST>`.
3. **Profile & session identifiers**: Active `Profile.Id`, `Profile.Nickname`, bare 24-hex SPT profile file paths (`user/profiles/<24-hex>.json` -> `user/profiles/<PROFILE_ID>.json`), `PHPSESSID=...`, and `Authorization:` / bearer / webhook tokens.
4. **Sensitive config entries**: Any `ConfigEntry` whose key/section matches `token`, `secret`, `password`, `apikey`, `webhook`, `cookie`, `ip`, or `host` (preserving loopback `127.0.0.1` / `localhost`).
5. **Non-loopback URLs / IPs**: External IPv4 addresses and non-localhost URLs masked to `<REMOTE_IP>` / `<REMOTE_HOST>` while preserving version strings, loopback addresses, and safe public domains (`github.com`, `sp-tushonka.com`, `nuget.sp-tushonka.com`, `sp-mod.com`, `sp-tarkov.com`, `unity3d.com`, `microsoft.com`, `nuget.org`).
