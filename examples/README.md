# Examples

Copy-ready templates and runnable scripts for `SPT-Telemetry`:

- [`presets/ab_config_toggle.json`](presets/ab_config_toggle.json) - Bracketed interleaved A/B benchmark template toggling any BepInEx plugin's `ConfigEntry` keys with locked clear weather and per-phase settle overrides.
- [`presets/probe_custom_mod.json`](presets/probe_custom_mod.json) - Time-boxed surgical Harmony probe template targeting custom mod methods and `UnityEngine.Physics.Raycast` with sampled caller stacks.
- [`sql/cookbook.sql`](sql/cookbook.sql) - Ready-to-run DuckDB SQL queries for phase summaries, hitch spikes, scoped vs. unscoped splits, Main-thread native + Mono JIT hotspots, GC correlation, and 10-second endurance buckets.
- [`scripts/quick_ab_test.ps1`](scripts/quick_ab_test.ps1) - End-to-end scripted PowerShell workflow (`doctor` -> `status` -> pose save/load -> elevated `bench --etw --presentmon` -> SQL hotspots -> `compare`).
- [`scripts/parse_report.py`](scripts/parse_report.py) - Zero-dependency Python script showing how to parse `report.json`, inspect confound warnings, enforce optional `--max-regression-ms` CI gates, and query `capture.duckdb` directly.
