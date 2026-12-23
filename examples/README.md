# Examples (SPT-Telemetry v3.0 / SPT 5.0)

Copy-ready templates, drop-in integration code, and runnable scripts for SPT 5.0 mod developers (see [docs/EXAMPLES.md](../docs/EXAMPLES.md) for 12 full end-to-end showcase walkthroughs):

- [`TelemetryBusBridge.cs`](TelemetryBusBridge.cs) - Drop-in zero-dependency soft bridge to `OdtTelemetry.TelemetryBus` (register custom snapshots, actions, benchmark mutators, native code caves, and timeline/ETW events without adding a DLL reference or `[BepInDependency]`; see [`docs/MOD_INTEGRATION.md`](../docs/MOD_INTEGRATION.md)).
- [`presets/ab_config_toggle.json`](presets/ab_config_toggle.json) - Bracketed interleaved A/B benchmark template toggling any BepInEx 6 plugin's `ConfigEntry` keys with locked clear weather and per-phase settle overrides.
- [`presets/probe_custom_mod.json`](presets/probe_custom_mod.json) - Time-boxed surgical `ModulePatch` probe template targeting custom mod methods and hot `UnityEngine.Physics.Raycast` overloads with sampled caller stacks.
- [`sql/cookbook.sql`](sql/cookbook.sql) - Ready-to-run DuckDB SQL queries over `telem.exe sql` views (`frames`, `events`, `session_heartbeat` including `coreclr_heap_mb` and `il2cpp_pool_live`).
- [`scripts/quick_ab_test.ps1`](scripts/quick_ab_test.ps1) - End-to-end scripted PowerShell workflow (`doctor --json` -> `status` -> pose save/load -> `bench --validate` + `bench --preset` -> `report --html` -> `diff`).
- [`scripts/parse_report.py`](scripts/parse_report.py) - Zero-dependency Python script showing how to invoke `telem.exe report <capture> --json`, inspect Boehm/CoreCLR/`Il2CppObjectPool`/frametime metrics and findings, and enforce `--max-p95-ms` / `--fail-on-high` CI gates.
