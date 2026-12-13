# Examples

Copy-ready templates and runnable scripts for `SPT-Telemetry` v2.0:

- [`presets/ab_config_toggle.json`](presets/ab_config_toggle.json) - Bracketed interleaved A/B benchmark template toggling any BepInEx plugin's `ConfigEntry` keys with locked clear weather and per-phase settle overrides.
- [`presets/probe_custom_mod.json`](presets/probe_custom_mod.json) - Time-boxed surgical Harmony probe template targeting custom mod methods and `UnityEngine.Physics.Raycast` with sampled caller stacks.
- [`sql/cookbook.sql`](sql/cookbook.sql) - Ready-to-run DuckDB SQL queries over `telem.exe sql` views (`frames`, `events`, `session_heartbeat`) for phase summaries, hitch spikes, scoped vs. unscoped splits, GC correlation, 10-second endurance buckets, and 1-hour session heartbeat trends.
- [`scripts/quick_ab_test.ps1`](scripts/quick_ab_test.ps1) - End-to-end scripted PowerShell workflow (`doctor --json` -> `status` -> pose save/load -> `bench --validate` + `bench --preset` -> `report --html` -> `diff`).
- [`scripts/parse_report.py`](scripts/parse_report.py) - Zero-dependency Python script showing how to invoke `telem.exe report <capture> --json`, inspect findings and memory/frametime metrics, and enforce optional `--max-p95-ms` / `--fail-on-high` CI gates.
