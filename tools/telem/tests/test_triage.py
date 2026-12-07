"""Unit and integration tests for multi-replay triage (`telem.triage`)."""

from __future__ import annotations

import csv
import io
import json
import random
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

TOOLS_DIR = Path(__file__).resolve().parents[2]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from telem.cli import main as cli_main  # noqa: E402
from telem.triage import detect_periodic_hitches, run_triage  # noqa: E402

FRAMES_HEADER = [
    "qpc_ticks", "frame", "time_s", "phase_idx", "is_settle",
    "dt_ms", "main_thread_ms", "draw_calls", "setpass", "shadow_casters", "batches", "skinned_meshes",
    "cam_count", "main_total_ms", "main_cull_ms", "main_draw_ms",
    "optic_total_ms", "optic_cull_ms", "optic_draw_ms", "other_cams_ms",
    "stage_early_ms", "stage_fixed_ms", "stage_update_ms", "stage_prelate_ms", "stage_postlate_ms",
    "gc_gen0_delta", "mono_heap_mb", "gc_mode", "is_scoped", "cam_turn_deg",
    "pos_x", "pos_y", "pos_z", "yaw", "pitch",
    "sun_alt", "clouds", "fog", "rain", "sun_intensity", "sun_shadows",
    "shadow_cascades", "shadow_dist", "lod_bias", "indoor",
    "bots_alive", "bots_active", "bots_combat", "bots_visible",
    "bots_30m", "bots_80m", "bots_loading", "bots_delayed",
    "ragdolls_active", "animators_active", "smoothie_lod_skipped", "distant_shadow_rem",
]


def _make_frames_csv(
    *,
    duration_sec: float = 120.0,
    base_dt_ms: float = 16.0,
    spike_map: dict[int, float] | None = None,
    mono_mb: float = 4000.0,
    bots_alive: int = 8,
) -> str:
    """Generate a compact frames.csv spanning duration_sec with optional spikes keyed by integer second."""
    buf = io.StringIO()
    w = csv.writer(buf, lineterminator="\n")
    w.writerow(FRAMES_HEADER)
    spikes = spike_map or {}
    qpc = 500_000_000_000
    t_s = 0.0
    frame = 1
    # Emit ~10 synthetic rows/sec so frames.csv stays fast in tests while covering the full window.
    step_s = 0.1
    total_steps = int(duration_sec / step_s) + 1
    for step in range(total_steps):
        sec_idx = int(round(t_s))
        dt = base_dt_ms
        if abs(t_s - sec_idx) < 1e-6 and sec_idx in spikes:
            dt = spikes[sec_idx]
        w.writerow([
            qpc, frame, f"{t_s:.4f}", -1, 0,
            f"{dt:.3f}", f"{dt * 0.9:.3f}", 2400, 600, 1200, 1200, 30,
            1, "6.0", "2.5", "3.5",
            "0.0", "0.0", "0.0", "0.1",
            "0.2", "0.5", "3.0", "0.4", "6.5",
            0, f"{mono_mb:.2f}", 0, 0, "0.0",
            "0", "0", "0", "0", "0",
            "45", "0.2", "0.01", "0.0", "1.0", 2,
            2, "60.0", "2.0", 0,
            bots_alive, bots_alive, 1, 1,
            2, 4, 0, 0,
            1, bots_alive, 0, 0,
        ])
        qpc += int(step_s * 10_000_000)
        t_s += step_s
        frame += 1
    return buf.getvalue()


def _build_replay_files(
    *,
    capture_id: str,
    captured_at_utc: str,
    map_name: str,
    in_raid: bool,
    mono_mb: float,
    private_mb: float,
    ws_mb: float,
    system_ram_mb: float = 32641.0,
    gpu_vram_mb: float = 8018.0,
    non_stream_mb: float = 4200.0,
    est_gpu_mb: float = 7400.0,
    rt_mb: float = 1800.0,
    tex2d_streaming: int = 4000,
    tex2d_nonstream: int = 3000,
    mip_anomalies: list[str] | None = None,
    mods: list[dict[str, object]] | None = None,
    server_mods: list[dict[str, object]] | None = None,
    harmony: dict[str, object] | None = None,
    errors: dict[str, object] | None = None,
    hangs: dict[str, object] | None = None,
    session_raids: list[dict[str, object]] | None = None,
    spike_map: dict[int, float] | None = None,
    events: list[dict[str, object]] | None = None,
) -> dict[str, str]:
    files: dict[str, str] = {}
    files["frames.csv"] = _make_frames_csv(spike_map=spike_map, mono_mb=mono_mb)
    files["replay_manifest.json"] = json.dumps({
        "capture_id": capture_id,
        "captured_at_utc": captured_at_utc,
        "logs": {"eft_log_dir": "log_2026.12.06_13-00-00_0.16.9.5.40743"},
    })
    files["status.json"] = json.dumps({
        "captured_at_utc": captured_at_utc,
        "status": {
            "pid": 1234,
            "map": map_name,
            "screen": "BattleUI" if in_raid else "MainMenu",
            "in_raid": in_raid,
            "gc": {"mode": "Disabled" if in_raid else "Enabled", "mono_heap_mb": mono_mb},
            "bots": {"alive": 10 if in_raid else 0},
        },
        "system": {
            "cpu": "AMD Ryzen 7 9800X3D",
            "cpu_cores": 16,
            "gpu": "NVIDIA GeForce RTX 3070",
            "gpu_vram_mb": gpu_vram_mb,
            "gpu_api": "Direct3D11",
            "system_ram_mb": system_ram_mb,
            "os": "Windows 11",
            "unity_version": "2022.3.43f1",
            "display": {"width": 2560, "height": 1440, "refresh_hz": 144.0},
            "eft_graphics": {"texture_quality": 1, "shadows_quality": 0, "mip_streaming": True, "dlss_mode": "Quality"},
            "memory": {
                "mono_heap_mb": mono_mb,
                "process_private_mb": private_mb,
                "process_working_set_mb": ws_mb,
            },
        },
    })
    files["snapshots/mipstreaming.json"] = json.dumps({
        "anomaly_count": len(mip_anomalies or []),
        "anomalies": mip_anomalies or [],
        "estimated_total_gpu_mb": est_gpu_mb,
        "unity": {"streaming_active": True, "budget_mb": 5600.0, "gpu_vram_mb": gpu_vram_mb},
        "memory": {
            "current_texture_mb": est_gpu_mb - rt_mb,
            "non_streaming_mb": non_stream_mb,
            "streaming_headroom_mb": 5600.0 - non_stream_mb,
            "streaming_texture_count": tex2d_streaming,
            "non_streaming_texture_count": tex2d_nonstream,
        },
    })
    files["snapshots/scene.json"] = json.dumps({
        "render_textures": {"total_count": 200, "total_mb": rt_mb},
    })
    mods_payload: dict[str, object] = {
        "count": len(mods or []),
        "mods": mods or [],
    }
    if server_mods is not None:
        mods_payload["server_mods"] = server_mods
    files["snapshots/mods.json"] = json.dumps(mods_payload)
    if harmony is not None:
        files["snapshots/harmony.json"] = json.dumps(harmony)
    if errors is not None:
        files["snapshots/errors.json"] = json.dumps(errors)
    if hangs is not None:
        files["snapshots/hangs.json"] = json.dumps(hangs)
    if session_raids is not None:
        files["snapshots/session_raids.json"] = json.dumps({"raids": session_raids})
    if events:
        files["events.jsonl"] = "\n".join(json.dumps(e) for e in events) + "\n"
    return files


def _write_replay_dir(dest: Path, files: dict[str, str]) -> Path:
    dest.mkdir(parents=True, exist_ok=True)
    for rel, content in files.items():
        target = dest / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")
    return dest


def _write_replay_zip(zip_path: Path, files: dict[str, str], *, wrap_dir: str = "") -> Path:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for rel, content in files.items():
            arc = f"{wrap_dir}/{rel}" if wrap_dir else rel
            zf.writestr(arc, content)
    return zip_path


class TriageTests(unittest.TestCase):
    def test_multi_zip_and_dir_chronological_sorting_in_memory_and_growth(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_multi_") as tmp:
            root = Path(tmp)

            # Create 3 replays out of chronological order: 2 zips (root-level & wrapped) + 1 directory.
            f_raid3 = _build_replay_files(
                capture_id="20261206-140000_bigmap_replay",
                captured_at_utc="2026-12-06T14:00:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=7200.0,
                private_mb=36000.0,
                ws_mb=12000.0,
                non_stream_mb=5500.0,
                est_gpu_mb=8500.0,
                tex2d_streaming=6000,
                tex2d_nonstream=5000,
                harmony={"total_patched_methods": 205, "total_collisions": 12},
                session_raids=[
                    {"raid_index": 1, "map": "bigmap", "load_sec": 35.0, "mono_heap_mb": 4800.0, "process_private_mb": 26000.0, "non_streaming_vram_mb": 4100.0},
                    {"raid_index": 2, "map": "tarkovstreets", "load_sec": 62.4, "mono_heap_mb": 7200.0, "process_private_mb": 36000.0, "non_streaming_vram_mb": 5500.0},
                ],
            )
            f_raid1 = _build_replay_files(
                capture_id="20261206-130000_bigmap_replay",
                captured_at_utc="2026-12-06T13:00:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=4800.0,
                private_mb=26000.0,
                ws_mb=20000.0,
                non_stream_mb=4100.0,
                est_gpu_mb=6900.0,
                tex2d_streaming=4000,
                tex2d_nonstream=3000,
                harmony={"total_patched_methods": 200, "total_collisions": 10},
            )
            f_raid2 = _build_replay_files(
                capture_id="20261206-133000_tarkovstreets_replay",
                captured_at_utc="2026-12-06T13:30:00Z",
                map_name="tarkovstreets",
                in_raid=True,
                mono_mb=6000.0,
                private_mb=31000.0,
                ws_mb=15000.0,
                non_stream_mb=4800.0,
                est_gpu_mb=7700.0,
                tex2d_streaming=5000,
                tex2d_nonstream=4000,
                harmony={"total_patched_methods": 202, "total_collisions": 11},
            )

            z3 = _write_replay_zip(root / "raid3_replay.zip", f_raid3, wrap_dir="20261206-140000_bigmap_replay")
            z1 = _write_replay_zip(root / "sub" / "raid1_replay.zip", f_raid1)
            d2 = _write_replay_dir(root / "unpacked" / "20261206-133000_tarkovstreets_replay", f_raid2)

            res = run_triage([root])
            self.assertEqual(res["replay_count"], 3)
            ordered_ids = [r["capture_id"] for r in res["replays"]]
            self.assertEqual(
                ordered_ids,
                [
                    "20261206-130000_bigmap_replay",
                    "20261206-133000_tarkovstreets_replay",
                    "20261206-140000_bigmap_replay",
                ],
            )
            # Ensure .zip archives were read purely in-memory with zero extracted directories created!
            self.assertFalse((root / "raid3_replay").exists())
            self.assertFalse((root / "sub" / "raid1_replay").exists())

            # Check growth deltas (First -> Last)
            g = res["growth_deltas"]
            self.assertAlmostEqual(g["private_ram_mb"]["delta"], 10000.0, delta=0.5)
            self.assertAlmostEqual(g["mono_heap_mb"]["delta"], 2400.0, delta=0.5)
            self.assertAlmostEqual(g["non_streaming_vram_mb"]["delta"], 1400.0, delta=0.5)
            self.assertEqual(g["tex2d_count"]["delta"], 4000.0)
            self.assertEqual(g["harmony_patched_count"]["delta"], 5.0)

            # Check session_raids ledger parsed cleanly
            self.assertEqual(len(res["session_raids"]), 2)
            md = res["markdown"]
            self.assertIn("Chronological Trend Table", md)
            self.assertIn("Session Raid Progression", md)
            self.assertIn("+10000.0", md)

            # Also verify CLI `triage --out` and `--json`
            out_md = root / "triage_report.md"
            buf = io.StringIO()
            with mock.patch("sys.stdout", buf):
                rc = cli_main(["triage", str(z3), str(z1), str(d2), "--out", str(out_md), "--json"])
            self.assertEqual(rc, 0)
            self.assertTrue(out_md.is_file())
            parsed_cli = json.loads(buf.getvalue())
            self.assertEqual(parsed_cli["replay_count"], 3)

    def test_periodic_hitch_detector_synthetic_30s_vs_random_spikes(self) -> None:
        # 1. Synthetic 30.00 s periodic spikes (interleaved with smaller unrelated micro-hitches!)
        spikes_30s = [
            {"time_s": 10.00, "dt_ms": 310.0, "frame": 100, "gc_gen0_delta": 0},
            {"time_s": 22.40, "dt_ms": 62.0, "frame": 224, "gc_gen0_delta": 0},
            {"time_s": 40.01, "dt_ms": 295.0, "frame": 400, "gc_gen0_delta": 0},
            {"time_s": 57.10, "dt_ms": 58.0, "frame": 571, "gc_gen0_delta": 0},
            {"time_s": 70.00, "dt_ms": 320.0, "frame": 700, "gc_gen0_delta": 0},
            {"time_s": 100.01, "dt_ms": 305.0, "frame": 1000, "gc_gen0_delta": 0},
        ]
        events = [
            {"time_s": 10.02, "frame": 100, "kind": "hitch", "domain": "recorder", "data": {}},
            {"time_s": 40.02, "frame": 400, "kind": "hitch", "domain": "recorder", "data": {}},
            {"time_s": 70.01, "frame": 700, "kind": "hitch", "domain": "recorder", "data": {}},
            {"time_s": 100.02, "frame": 1000, "kind": "hitch", "domain": "recorder", "data": {}},
        ]
        hangs_raw = {
            "events": [
                {"time_s": 40.01, "frame": 400, "top_frame": "RaidProfiler.CsvWriter:Flush", "duration_ms": 295.0},
                {"time_s": 70.00, "frame": 700, "top_frame": "RaidProfiler.CsvWriter:Flush", "duration_ms": 320.0},
            ]
        }
        pats = detect_periodic_hitches(
            spikes_30s,
            median_dt_ms=16.0,
            duration_sec=120.0,
            events=events,
            hangs_raw=hangs_raw,
        )
        self.assertTrue(pats, "Expected 30.00s periodic hitch pattern to be detected")
        best = pats[0]
        self.assertAlmostEqual(best["period_sec"], 30.0, delta=0.1)
        self.assertLess(best["cv_pct"], 1.0)
        self.assertEqual(best["intervals_count"], 3)
        self.assertEqual(best["correlations"]["events"].get("hitch"), 4)
        self.assertEqual(best["correlations"]["hangs"].get("RaidProfiler.CsvWriter:Flush"), 2)

        # 2. Random non-periodic spikes must NOT trigger a false periodic alert!
        rng = random.Random(1337)
        t_cur = 2.0
        random_spikes: list[dict[str, object]] = []
        for idx in range(18):
            t_cur += rng.uniform(1.8, 14.5)
            random_spikes.append({
                "time_s": round(t_cur, 3),
                "dt_ms": round(rng.uniform(55.0, 220.0), 1),
                "frame": idx * 100,
                "gc_gen0_delta": 0,
            })
        pats_rand = detect_periodic_hitches(random_spikes, median_dt_ms=16.0, duration_sec=t_cur + 5.0)
        self.assertEqual(pats_rand, [], f"False periodic pattern detected on random spikes: {pats_rand}")

    def test_known_conflict_hazard_rules_hangs_and_error_attribution(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_rules_") as tmp:
            root = Path(tmp)
            files = _build_replay_files(
                capture_id="20261206-150000_tarkovstreets_replay",
                captured_at_utc="2026-12-06T15:00:00Z",
                map_name="tarkovstreets",
                in_raid=True,
                mono_mb=6800.0,
                private_mb=34500.0,  # > 32641 physical -> RAM_COMMIT_EXCEEDS_PHYSICAL
                ws_mb=12000.0,       # < 65% of private -> WORKING_SET_TRIMMED
                system_ram_mb=32641.0,
                gpu_vram_mb=8018.0,
                non_stream_mb=5300.0,
                est_gpu_mb=8400.0,   # > 8018 -> VRAM_OVERSUBSCRIBED
                mip_anomalies=["VRAM_OVERSUBSCRIBED", "LOW_STREAMING_HEADROOM", "HIGH_UPLOAD_CHURN"],
                mods=[
                    {"guid": "com.SPT.core", "name": "SPT.Core", "version": "4.1.6"},
                    {"guid": "com.odt.enginefixes", "name": "EngineFixes", "version": "0.21.4"},
                    {"guid": "com.tominocz.smoothie", "name": "Smoothie", "version": "1.1.12"},
                    {"guid": "com.natan.transitramcleaner", "name": "Transit RAM Cleaner", "version": "1.0.1"},
                    {"guid": "com.lu7e.raidprofiler", "name": "Raid Profiler", "version": "1.2.0"},
                    {"guid": "com.ffloridamann.realsoundsimulation", "name": "FFloridaMann-RealSoundSimulation", "version": "0.9.3"},
                ],
                server_mods=[
                    {"guid": "ghostfenixx-svm", "name": "ServerValueModifier", "version": "1.9.0"},
                ],
                harmony={
                    "total_patched_methods": 3500,
                    "total_collisions": 12,
                    "gshared_hazards_count": 1,
                    "per_owner_counts": {"com.lu7e.raidprofiler.session": 3100, "com.odt.enginefixes": 130},
                    "async_transpiler_hazards": [
                        {"target": "Assembly-CSharp:EFT.Player+<RunAsync>d__42.MoveNext", "owners": ["com.example.asyncmod"]},
                    ],
                    "collisions": [
                        {
                            "target": "Assembly-CSharp:EFT.Player.Update",
                            "owners": ["modA", "modB"],
                            "risk_flags": ["multi_transpiler"],
                        }
                    ],
                },
                errors={
                    "total_errors": 12,
                    "distinct_error_keys": 1,
                    "errors": [
                        {
                            "source": "unity:Exception",
                            "type_or_prefix": "NullReferenceException: Object reference not set",
                            "attributed_assembly": "BadMod",
                            "top_mod_frame": "DMD<EFT.Player::Update>",
                            "count": 12,
                            "harmony_patchers": ["com.badmod.patch", "com.othermod.patch"],
                        }
                    ],
                },
                hangs={
                    "freeze_count": 3,
                    "hitch_count": 11,
                    "total_events": 14,
                    "max_duration_ms": 2150.0,
                    "top_stacks": [
                        {"top_frame": "RaidProfiler.CsvWriter:Flush", "count": 9, "max_ms": 2150.0},
                    ],
                },
                spike_map={10: 310.0, 40: 305.0, 70: 315.0, 100: 300.0},
            )
            z = _write_replay_zip(root / "20261206-150000_tarkovstreets_replay.zip", files)

            res = run_triage([z])
            rule_ids = {f["id"] for f in res["findings"]}
            for expected_rule in (
                "CONFLICT_SMOOTHIE_ENGINEFIXES",
                "CONFLICT_ENGINEFIXES_MEMORY_OVERLAP",
                "HAZARD_PROFILER_ACTIVE",
                "CONFLICT_F10_HOTKEY",
                "HAZARD_SVM_SERVER_MOD",
                "RAM_COMMIT_EXCEEDS_PHYSICAL",
                "WORKING_SET_TRIMMED",
                "VRAM_OVERSUBSCRIBED",
                "LOW_STREAMING_HEADROOM",
                "HIGH_UPLOAD_CHURN",
                "HARMONY_ASYNC_TRANSPILER_HAZARD",
                "HARMONY_GSHARED_HAZARD",
                "HARMONY_HIGH_RISK_COLLISIONS",
                "WATCHDOG_FREEZES_DETECTED",
            ):
                self.assertIn(expected_rule, rule_ids, f"Missing expected rule {expected_rule} in {rule_ids}")

            self.assertEqual(res["top_errors"][0]["dmd_targets"], ["EFT.Player::Update"])
            self.assertEqual(res["top_errors"][0]["harmony_patchers"], ["com.badmod.patch", "com.othermod.patch"])
            self.assertEqual(res["hangs_summary"]["freeze_count"], 3)
            self.assertEqual(res["hangs_summary"]["hitch_count"], 11)

            md = res["markdown"]
            self.assertIn("Smoothie + EngineFixes", md)
            self.assertIn("Raid Profiler", md)
            self.assertIn("RealSoundSimulation", md)
            self.assertIn("Server Value Modifier", md)
            self.assertIn("DMD=`EFT.Player::Update`", md)
            self.assertIn("patchers=`com.badmod.patch, com.othermod.patch`", md)
            self.assertIn("RaidProfiler.CsvWriter:Flush", md)
            self.assertIn("Actionable Findings / Next Steps", md)

    def test_exact_csharp_hangwatchdog_sessionledger_and_status_server_mods_schemas(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_cs_schema_") as tmp:
            root = Path(tmp)
            files = _build_replay_files(
                capture_id="20261206-160000_bigmap_replay",
                captured_at_utc="2026-12-06T16:00:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=5100.0,
                private_mb=18000.0,
                ws_mb=15000.0,
                system_ram_mb=65462.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=4200.0,
                est_gpu_mb=7200.0,
                hangs={
                    "enabled": True,
                    "native_loaded": True,
                    "running": True,
                    "total_hitches": 4,
                    "total_freezes": 1,
                    "freeze_dumps_written": 1,
                    "events": [
                        {
                            "kind": "freeze",
                            "duration_ms": 2610.5,
                            "frame": 400,
                            "sample_count": 32,
                            "threads": [
                                {
                                    "role": "main",
                                    "unique_stacks": [
                                        {
                                            "count": 32,
                                            "frames": [
                                                {"module": "ntdll.dll", "symbol": "ntdll.dll+0x9aa44", "ip": "0x7ffa0001"},
                                                {"module": "KERNELBASE.dll", "symbol": "KERNELBASE.dll+0x1234", "ip": "0x7ffa0002"},
                                                {"module": "", "is_jit": True, "symbol": "SomeMod.StallHelper:BlockMainThread", "ip": "0x1a000100"},
                                            ],
                                        }
                                    ],
                                }
                            ],
                        }
                    ],
                },
            )
            # Overwrite status.json with exact ReplaySnapshotBundler.cs server_mods structure
            st = json.loads(files["status.json"])
            st["server_mods"] = {
                "found": True,
                "count": 2,
                "mods": [
                    {"name": "ODT-Softcore", "version": "4.0.0", "author": "ODT"},
                    {"name": "GhostFenixx-SVM", "version": "1.9.2", "author": "GhostFenixx"},
                ],
            }
            files["status.json"] = json.dumps(st)
            # Overwrite session_raids.json with exact SessionRaidLedger.cs DTO shape (raids + current_raid + end_non_streaming_mb)
            files["snapshots/session_raids.json"] = json.dumps({
                "session_start_utc": "2026-12-06T15:00:00Z",
                "raids_completed": 1,
                "raids": [
                    {
                        "raid_index": 1,
                        "map": "bigmap",
                        "load_sec": 34.5,
                        "end_mono_heap_mb": 4600.0,
                        "end_private_mb": 16000.0,
                        "end_non_streaming_mb": 3950.0,
                    }
                ],
                "current_raid": {
                    "raid_index": 2,
                    "map": "tarkovstreets",
                    "load_sec": 58.2,
                    "end_mono_heap_mb": 5100.0,
                    "end_private_mb": 18000.0,
                    "end_non_streaming_mb": 4200.0,
                },
            })
            z = _write_replay_zip(root / "20261206-160000_bigmap_replay.zip", files)

            res = run_triage([z])
            self.assertEqual(res["hardware"]["server_mod_count"], 2)
            rule_ids = {f["id"] for f in res["findings"]}
            self.assertIn("HAZARD_SVM_SERVER_MOD", rule_ids)
            self.assertIn("WATCHDOG_FREEZES_DETECTED", rule_ids)
            self.assertEqual(res["hangs_summary"]["freeze_count"], 1)
            self.assertEqual(res["hangs_summary"]["hitch_count"], 4)
            # OS wait frames (ntdll/KERNELBASE) must be skipped to surface the managed frame!
            self.assertEqual(res["hangs_summary"]["top_hotspots"][0]["frame"], "SomeMod.StallHelper:BlockMainThread")
            # Session raid ledger must include BOTH completed raid 1 and active current_raid 2 with end_non_streaming_mb!
            self.assertEqual(len(res["session_raids"]), 2)
            self.assertEqual(res["session_raids"][0]["non_streaming_vram_mb"], 3950.0)
            self.assertEqual(res["session_raids"][1]["map"], "tarkovstreets")
            self.assertEqual(res["session_raids"][1]["non_streaming_vram_mb"], 4200.0)

    def test_session_dedup_runtime_frame_skip_and_64gb_free_ram_guard(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_dedup_") as tmp:
            root = Path(tmp)
            sleep_ev = {
                "kind": "freeze",
                "start_qpc": 900001,
                "duration_ms": 2500.1,
                "frame": 1200,
                "sample_count": 12,
                "threads": [
                    {
                        "role": "main",
                        "unique_stacks": [
                            {
                                "count": 12,
                                "frames": [
                                    {"module": "ntdll.dll", "symbol": "ntdll.dll+0x9aa44", "ip": "0x7ffa0001"},
                                    {"module": "KERNELBASE.dll", "symbol": "KERNELBASE.dll+0x1234", "ip": "0x7ffa0002"},
                                    {"module": "mono-2.0-bdwgc.dll", "symbol": "mono-2.0-bdwgc.dll+0x84261", "ip": "0x7ff90001"},
                                    {"module": "", "is_jit": True, "symbol": "(wrapper managed-to-native) System.Threading.Thread:SleepInternal", "ip": "0x1a000010"},
                                    {"module": "", "is_jit": True, "symbol": "System.Threading.Thread:Sleep", "ip": "0x1a000020"},
                                    {"module": "", "is_jit": True, "symbol": "OdtTelemetry.Core.HangWatchdog:SimulateManagedSleepHang", "ip": "0x1a000030"},
                                ],
                            }
                        ],
                    }
                ],
            }
            cull_ev = {
                "kind": "freeze",
                "start_qpc": 900002,
                "duration_ms": 2890.0,
                "frame": 1500,
                "sample_count": 8,
                "threads": [
                    {
                        "role": "main",
                        "unique_stacks": [
                            {
                                "count": 8,
                                "frames": [
                                    {"module": "UnityPlayer.dll", "symbol": "UnityPlayer.dll+0x1234", "ip": "0x7ff80001"},
                                    {"module": "", "is_jit": True, "symbol": "(wrapper managed-to-native) UnityEngine.Object:FindObjectsOfType", "ip": "0x1a000110"},
                                    {"module": "", "is_jit": True, "symbol": "PerfectCullingCrossSceneSampler:method_0", "ip": "0x1a000120"},
                                ],
                            }
                        ],
                    }
                ],
            }

            def _patch_64gb_status(files: dict[str, str], log_dir: str, pid: int) -> None:
                man = json.loads(files["replay_manifest.json"])
                man["logs"]["eft_log_dir"] = log_dir
                files["replay_manifest.json"] = json.dumps(man)
                st = json.loads(files["status.json"])
                st["status"]["pid"] = pid
                st["system"]["pid"] = pid
                st["system"]["system_ram_mb"] = 65128.0
                st["system"]["memory"]["system_ram_avail_mb"] = 28370.0
                st["system"]["memory"]["system_memory_load_pct"] = 56
                st["system"]["memory"]["commit_charge_mb"] = 62900.0
                files["status.json"] = json.dumps(st)

            # Session A: 2 replays from same game process (cumulative counts grow 1->2 freezes, 5->7 errors)
            f_a1 = _build_replay_files(
                capture_id="20261206-214641_Shoreline_replay",
                captured_at_utc="2026-12-06T21:46:41Z",
                map_name="Shoreline",
                in_raid=True,
                mono_mb=3200.0,
                private_mb=31800.0,
                ws_mb=8700.0,
                system_ram_mb=65128.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=2000.0,
                est_gpu_mb=6000.0,
                errors={"total_errors": 5, "distinct_error_keys": 1, "errors": [{"source": "nlog:Default", "type_or_prefix": "node null", "attributed_assembly": "(nlog)", "count": 5}]},
                hangs={"enabled": True, "total_freezes": 1, "total_hitches": 20, "events": [sleep_ev]},
            )
            _patch_64gb_status(f_a1, "log_2026.12.06_21-43-50_0.16.9.5.40743", 41512)

            f_a2 = _build_replay_files(
                capture_id="20261206-214807_Shoreline_replay",
                captured_at_utc="2026-12-06T21:48:07Z",
                map_name="Shoreline",
                in_raid=True,
                mono_mb=3400.0,
                private_mb=31900.0,
                ws_mb=8800.0,
                system_ram_mb=65128.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=2050.0,
                est_gpu_mb=6100.0,
                errors={"total_errors": 7, "distinct_error_keys": 1, "errors": [{"source": "nlog:Default", "type_or_prefix": "node null", "attributed_assembly": "(nlog)", "count": 7}]},
                hangs={"enabled": True, "total_freezes": 2, "total_hitches": 26, "events": [sleep_ev, cull_ev]},
            )
            _patch_64gb_status(f_a2, "log_2026.12.06_21-43-50_0.16.9.5.40743", 41512)

            # Session B: separate game launch with 1 freeze and 4 of the same error
            f_b1 = _build_replay_files(
                capture_id="20261206-221500_Shoreline_replay",
                captured_at_utc="2026-12-06T22:15:00Z",
                map_name="Shoreline",
                in_raid=True,
                mono_mb=3100.0,
                private_mb=31500.0,
                ws_mb=8600.0,
                system_ram_mb=65128.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=2000.0,
                est_gpu_mb=6000.0,
                errors={"total_errors": 4, "distinct_error_keys": 1, "errors": [{"source": "nlog:Default", "type_or_prefix": "node null", "attributed_assembly": "(nlog)", "count": 4}]},
                hangs={"enabled": True, "total_freezes": 1, "total_hitches": 3, "events": [sleep_ev]},
            )
            _patch_64gb_status(f_b1, "log_2026.12.06_22-10-00_0.16.9.5.40743", 52000)

            z_a1 = _write_replay_zip(root / "a1.zip", f_a1)
            z_a2 = _write_replay_zip(root / "a2.zip", f_a2)
            z_b1 = _write_replay_zip(root / "b1.zip", f_b1)

            res = run_triage([z_a1, z_a2, z_b1])
            rule_ids = {f["id"] for f in res["findings"]}
            # 64 GB host with 28.3 GB free physical RAM (56% load) must NOT false-alarm on RAM/WS rules!
            self.assertNotIn("RAM_COMMIT_EXCEEDS_PHYSICAL", rule_ids)
            self.assertNotIn("WORKING_SET_TRIMMED", rule_ids)
            # Same-session cumulative dedup: Session A max (2 freezes, 26 hitches, 7 errors) + Session B (1, 3, 4)
            self.assertEqual(res["hangs_summary"]["sessions_with_hangs"], 2)
            self.assertEqual(res["hangs_summary"]["freeze_count"], 3)
            self.assertEqual(res["hangs_summary"]["hitch_count"], 29)
            self.assertEqual(res["top_errors"][0]["count"], 11)
            self.assertEqual(res["top_errors"][0]["sessions_seen"], 2)
            # Runtime/wrapper/Thread.Sleep frames skipped -> real C# callers surfaced, deduplicated per session
            hotspots = {h["frame"]: h["count"] for h in res["hangs_summary"]["top_hotspots"]}
            self.assertEqual(hotspots.get("OdtTelemetry.Core.HangWatchdog:SimulateManagedSleepHang"), 24)  # 12 (A) + 12 (B), NOT 36!
            self.assertEqual(hotspots.get("PerfectCullingCrossSceneSampler:method_0"), 8)

    def test_h17_zip_bomb_rejection_and_h18_windows_backslash_zip_with_macosx(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_zip_h17_h18_") as tmp:
            root = Path(tmp)

            # 1. H18: Windows backslash-packed zip + __MACOSX noise directory must read cleanly in-memory!
            files = _build_replay_files(
                capture_id="20261206-170000_woods_replay",
                captured_at_utc="2026-12-06T17:00:00Z",
                map_name="woods",
                in_raid=True,
                mono_mb=3500.0,
                private_mb=15000.0,
                ws_mb=12000.0,
                errors={"total_errors": 2, "distinct_error_keys": 1, "errors": [{"source": "unity:Error", "type_or_prefix": "BackslashTest", "attributed_assembly": "TestAsm", "count": 2}]},
            )
            win_zip = root / "win_backslash.zip"
            with zipfile.ZipFile(win_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("__MACOSX\\._20261206-170000_woods_replay", "junk")
                zf.writestr("20261206-170000_woods_replay\\", "")
                for rel, content in files.items():
                    win_arc = "20261206-170000_woods_replay\\" + rel.replace("/", "\\")
                    zf.writestr(win_arc, content)

            res = run_triage([win_zip])
            self.assertEqual(res["replay_count"], 1)
            self.assertEqual(res["replays"][0]["map"], "woods")
            self.assertEqual(res["top_errors"][0]["type_or_prefix"], "BackslashTest")
            self.assertEqual(res["top_errors"][0]["count"], 2)

            # 2. H17: Zip bomb exceeding MAX_TEXT_BYTES (32 MB) in status.json rejected cleanly!
            bomb_json_zip = root / "bomb_json.zip"
            with zipfile.ZipFile(bomb_json_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("frames.csv", ",".join(FRAMES_HEADER) + "\n")
                zf.writestr("status.json", b"{" + b" " * (33 * 1024 * 1024) + b"}")
            with self.assertRaises(ValueError):
                run_triage([bomb_json_zip])

            # 3. H17: Zip bomb exceeding MAX_STREAM_BYTES (64 MB) in frames.csv rejected cleanly!
            bomb_csv_zip = root / "bomb_csv.zip"
            with zipfile.ZipFile(bomb_csv_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("frames.csv", (",".join(FRAMES_HEADER) + "\n").encode("utf-8") + b"0," * (33 * 1024 * 1024))
            with self.assertRaises(ValueError):
                run_triage([bomb_csv_zip])

    def test_h20_error_buckets_boot_epoch_dedup_mono_used_vram_and_periodic_perf(self) -> None:
        import time

        with tempfile.TemporaryDirectory(prefix="odt_triage_h20_") as tmp:
            root = Path(tmp)

            # 1. Mixed logdir + logless replays from SAME launch (boot_ts within +/-15s) -> ONE session,
            #    plus PID-reused replay hours later (different boot_ts, even with higher uptime!) -> SECOND session!
            #    Also test sibling error buckets in the same replay summing cleanly with replays_seen <= replay_count,
            #    Mono Used preferred over Reserved, BUDGET_STARVED NOT triggering VRAM_OVERSUBSCRIBED,
            #    and dxgi_over evidence string!
            f_s1_log = _build_replay_files(
                capture_id="20261206-100500_bigmap_replay",
                captured_at_utc="2026-12-06T10:05:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=3000.0,
                private_mb=18000.0,
                ws_mb=15000.0,
                system_ram_mb=65536.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=4000.0,
                est_gpu_mb=7000.0,
                mip_anomalies=["BUDGET_STARVED", "DESIRED_EXCEEDS_BUDGET"],
                errors={
                    "total_errors": 17,
                    "distinct_error_keys": 2,
                    "errors": [
                        {"source": "unity:Exception", "type_or_prefix": "NullReferenceException", "attributed_assembly": "ModX", "top_mod_frame": "ModX:A", "count": 10},
                        {"source": "unity:Exception", "type_or_prefix": "NullReferenceException", "attributed_assembly": "ModX", "top_mod_frame": "ModX:B", "count": 7},
                    ],
                },
            )
            st1 = json.loads(f_s1_log["status.json"])
            st1["status"]["pid"] = 4242
            st1["system"]["pid"] = 4242
            st1["system"]["uptime_sec"] = 300.0  # boot_ts = 10:00:00
            st1["system"]["app_version"] = "0.16.9.40743"
            st1["system"]["memory"]["mono_used_mb"] = 2850.0
            st1["system"]["memory"]["mono_heap_mb"] = 6400.0  # Reserved much higher than Used!
            st1["system"]["memory"]["pagefile_total_mb"] = 81920.0
            f_s1_log["status.json"] = json.dumps(st1)
            f_s1_log["replay_manifest.json"] = json.dumps({
                "capture_id": "20261206-100500_bigmap_replay",
                "captured_at_utc": "2026-12-06T10:05:00Z",
                "logs": {"eft_log_dir": "log_2026.12.06_10-00-00"},
            })

            # Second replay from SAME launch, NO eft_log_dir (logless), uptime=902s -> boot_ts = 09:59:58 (delta 2s <= 15s)
            f_s1_nolog = _build_replay_files(
                capture_id="20261206-101500_bigmap_replay",
                captured_at_utc="2026-12-06T10:15:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=3100.0,
                private_mb=18500.0,
                ws_mb=15500.0,
                system_ram_mb=65536.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=4000.0,
                est_gpu_mb=7000.0,
                mip_anomalies=["BUDGET_STARVED"],
                errors={
                    "total_errors": 20,
                    "distinct_error_keys": 2,
                    "errors": [
                        {"source": "unity:Exception", "type_or_prefix": "NullReferenceException", "attributed_assembly": "ModX", "top_mod_frame": "ModX:A", "count": 12},
                        {"source": "unity:Exception", "type_or_prefix": "NullReferenceException", "attributed_assembly": "ModX", "top_mod_frame": "ModX:B", "count": 8},
                    ],
                },
            )
            st2 = json.loads(f_s1_nolog["status.json"])
            st2["status"]["pid"] = 4242
            st2["system"]["pid"] = 4242
            st2["system"]["uptime_sec"] = 902.0  # boot_ts = 09:59:58
            st2["system"]["memory"]["mono_used_mb"] = 2950.0
            st2["system"]["memory"]["mono_heap_mb"] = 6500.0
            f_s1_nolog["status.json"] = json.dumps(st2)
            f_s1_nolog["replay_manifest.json"] = json.dumps({
                "capture_id": "20261206-101500_bigmap_replay",
                "captured_at_utc": "2026-12-06T10:15:00Z",
            })

            # Third replay: PID 4242 reused 4 hours later with HIGHER uptime (1200s > 902s) -> DIFFERENT boot_ts -> Session 2!
            f_s2_reuse = _build_replay_files(
                capture_id="20261206-142000_bigmap_replay",
                captured_at_utc="2026-12-06T14:20:00Z",
                map_name="bigmap",
                in_raid=True,
                mono_mb=3200.0,
                private_mb=24000.0,  # +6000 MB vs first replay, but DIFFERENT session -> must NOT trigger leak rec!
                ws_mb=19000.0,
                system_ram_mb=65536.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=4000.0,
                est_gpu_mb=7000.0,
                errors={
                    "total_errors": 5,
                    "distinct_error_keys": 1,
                    "errors": [
                        {"source": "unity:Exception", "type_or_prefix": "NullReferenceException", "attributed_assembly": "ModX", "top_mod_frame": "ModX:A", "count": 5},
                    ],
                },
            )
            st3 = json.loads(f_s2_reuse["status.json"])
            st3["status"]["pid"] = 4242
            st3["system"]["pid"] = 4242
            st3["system"]["uptime_sec"] = 1200.0  # boot_ts = 14:00:00 (4h later!)
            st3["system"]["memory"]["mono_used_mb"] = 3050.0
            st3["system"]["memory"]["mono_heap_mb"] = 6600.0
            f_s2_reuse["status.json"] = json.dumps(st3)
            f_s2_reuse["replay_manifest.json"] = json.dumps({
                "capture_id": "20261206-142000_bigmap_replay",
                "captured_at_utc": "2026-12-06T14:20:00Z",
            })

            z1 = _write_replay_zip(root / "s1_log.zip", f_s1_log)
            z2 = _write_replay_zip(root / "s1_nolog.zip", f_s1_nolog)
            z3 = _write_replay_zip(root / "s2_reuse.zip", f_s2_reuse)

            res = run_triage([z1, z2, z3])
            # Sibling buckets summed per replay (10+7=17, 12+8=20), deduped across mixed log/logless Session 1 -> max=20,
            # plus Session 2 PID-reused launch (5) -> total 25!
            top_err = res["top_errors"][0]
            self.assertEqual(top_err["count"], 25)
            self.assertEqual(top_err["sessions_seen"], 2)
            self.assertEqual(top_err["replays_seen"], 3)
            self.assertLessEqual(top_err["replays_seen"], res["replay_count"])

            # Mono Used (2850 / 2950 / 3050) preferred over Reserved (6400 / 6500 / 6600)
            self.assertEqual(res["replays"][0]["mono_heap_mb"], 2850.0)
            self.assertEqual(res["hardware"]["eft_version"], "0.16.9.40743")
            self.assertEqual(res["hardware"]["pagefile_mb"], 81920.0)

            # BUDGET_STARVED + DESIRED_EXCEEDS_BUDGET must NOT trigger VRAM_OVERSUBSCRIBED; routes to LOW_STREAMING_HEADROOM!
            rule_ids = {f["id"] for f in res["findings"]}
            self.assertNotIn("VRAM_OVERSUBSCRIBED", rule_ids)
            self.assertIn("LOW_STREAMING_HEADROOM", rule_ids)

            # Cross-session RAM delta (+6000 MB) must NOT fire leak action recommendation!
            self.assertFalse(res["growth_deltas"]["private_ram_mb"]["comparable_same_session"])
            self.assertNotIn("Private RAM grew by", res["markdown"])

            # Verify dxgi_over evidence prints `dxgi usage/budget MB`
            f_dxgi = _build_replay_files(
                capture_id="20261206-150000_streets_dxgi",
                captured_at_utc="2026-12-06T15:00:00Z",
                map_name="tarkovstreets",
                in_raid=True,
                mono_mb=3000.0,
                private_mb=15000.0,
                ws_mb=14000.0,
                system_ram_mb=65536.0,
                gpu_vram_mb=16000.0,
                non_stream_mb=2000.0,
                est_gpu_mb=6000.0,
            )
            mip = json.loads(f_dxgi["snapshots/mipstreaming.json"])
            mip["dxgi_vram"] = {"local_usage_mb": 14800.0, "local_budget_mb": 14100.0}
            f_dxgi["snapshots/mipstreaming.json"] = json.dumps(mip)
            res_dxgi = run_triage([_write_replay_zip(root / "dxgi.zip", f_dxgi)])
            vram_f = next(f for f in res_dxgi["findings"] if f["id"] == "VRAM_OVERSUBSCRIBED")
            self.assertIn("dxgi 14800/14100 MB", vram_f["detail"])

            # 2. O(1) periodic hitch performance on >400 distinct clustered spikes + burst frame correlation
            spikes_400: list[dict[str, object]] = []
            # Embedded 30s major spikes (250 ms) with multi-frame burst (error on non-peak burst frame f+5)
            for idx in range(10):
                t = 10.0 + idx * 30.0
                spikes_400.append({"time_s": t, "dt_ms": 250.0, "frame": 1000 + idx * 300, "gc_gen0_delta": 0})
                spikes_400.append({"time_s": t + 0.05, "dt_ms": 110.0, "frame": 1005 + idx * 300, "gc_gen0_delta": 0})
            # 400 well-spaced background micro-spikes (>0.75s apart so >400 distinct clusters hit the 150 cap)
            rng = random.Random(42)
            t_bg = 315.0
            for idx in range(400):
                t_bg += rng.uniform(1.1, 2.9)
                spikes_400.append({
                    "time_s": round(t_bg, 3),
                    "dt_ms": round(rng.uniform(55.0, 85.0), 1),
                    "frame": 50000 + idx,
                    "gc_gen0_delta": 0,
                })
            t0 = time.perf_counter()
            pats = detect_periodic_hitches(
                spikes_400,
                median_dt_ms=16.0,
                duration_sec=t_bg + 10.0,
                errors_raw={"errors": [{"attributed_assembly": "BurstMod", "first_frame": 1005, "last_frame": 1006}]},
            )
            elapsed = time.perf_counter() - t0
            self.assertLess(elapsed, 1.5, f"Periodic hitch detector too slow on 400+ spikes: {elapsed:.2f}s")
            pat_30 = next((p for p in pats if abs(p["period_sec"] - 30.0) <= 0.2), None)
            self.assertIsNotNone(pat_30, f"Expected 30s periodic pattern to be recovered from 400+ spikes; got {pats}")
            assert pat_30 is not None
            # Burst frame 1005 (5 frames away from peak 1000) was preserved and correlated with BurstMod!
            self.assertEqual(pat_30["correlations"]["errors"].get("BurstMod"), 1)

            # 3. Harmonic dedup must NOT drop disjoint timers (overlap == 0): 10s timer + offset 20s timer both kept!
            disjoint_spikes: list[dict[str, object]] = []
            for idx in range(6):
                disjoint_spikes.append({"time_s": 5.0 + idx * 10.0, "dt_ms": 200.0, "frame": 100 + idx * 100, "gc_gen0_delta": 0})
            for idx in range(5):
                disjoint_spikes.append({"time_s": 10.0 + idx * 20.0, "dt_ms": 210.0, "frame": 5000 + idx * 200, "gc_gen0_delta": 0})
            pats_disjoint = detect_periodic_hitches(disjoint_spikes, median_dt_ms=16.0, duration_sec=120.0)
            periods = [round(p["period_sec"], 1) for p in pats_disjoint]
            self.assertIn(10.0, periods, f"Expected 10s timer in {periods}")
            self.assertIn(20.0, periods, f"Expected disjoint 20s timer to survive harmonic dedup in {periods}")

    def test_low_fps_burst_per_mod_cpu_and_client_mod_gpu_inventory_in_triage(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_burst_mods_") as tmp:
            root = Path(tmp)
            files = _build_replay_files(
                capture_id="20261207-230000_woods_replay",
                captured_at_utc="2026-12-07T23:00:00Z",
                map_name="woods",
                in_raid=True,
                mono_mb=3200.0,
                private_mb=16000.0,
                ws_mb=13000.0,
                mods=[
                    {"guid": "com.odt.enginefixes", "name": "ODT-EngineFixes", "version": "0.21.4", "enabled": True},
                    {"guid": "com.example.heavyradar", "name": "HeavyRadar", "version": "1.2.0", "enabled": True},
                ],
                hangs={
                    "enabled": True,
                    "total_freezes": 0,
                    "total_hitches": 0,
                    "total_bursts": 2,
                    "mod_cpu_summary": {
                        "total_main_samples": 32,
                        "total_worker_samples": 64,
                        "by_plugin": [
                            {
                                "guid": "com.example.heavyradar",
                                "name": "HeavyRadar",
                                "assembly": "HeavyRadar",
                                "main_inclusive_pct": 62.5,
                                "main_self_pct": 43.8,
                                "worker_inclusive_pct": 0.0,
                            }
                        ],
                    },
                    "events": [
                        {
                            "kind": "low_fps_burst",
                            "duration_ms": 640.0,
                            "frame": 5000,
                            "sample_count": 16,
                            "threads": [
                                {
                                    "tid": 100,
                                    "role": "main",
                                    "sample_count": 16,
                                    "unique_stacks": [
                                        {
                                            "count": 10,
                                            "pct": 62.5,
                                            "frames": [
                                                {"ip": "0x1", "module": None, "is_jit": True, "symbol": "HeavyRadar.Overlay:Update", "mod_guid": "com.example.heavyradar"}
                                            ],
                                        }
                                    ],
                                }
                            ],
                        }
                    ],
                },
            )
            mods_obj = json.loads(files["snapshots/mods.json"])
            mods_obj["root_graphics_dlls"] = [{"name": "dxgi.dll", "size_bytes": 123456}]
            files["snapshots/mods.json"] = json.dumps(mods_obj)
            scene_obj = json.loads(files["snapshots/scene.json"])
            scene_obj["mod_gpu_footprint"] = [
                {
                    "mod_guid": "com.example.heavyradar",
                    "mod_name": "HeavyRadar",
                    "active_cameras": 1,
                    "target_rt_mb": 32.0,
                    "render_hooks": ["RadarCam:Overlay(OnRenderImage)"],
                }
            ]
            files["snapshots/scene.json"] = json.dumps(scene_obj)

            zpath = _write_replay_zip(root / "woods_burst.zip", files)
            res = run_triage([zpath])
            self.assertEqual(res["hangs_summary"]["burst_count"], 2)
            self.assertEqual(res["hangs_summary"]["mod_cpu_plugins"][0]["guid"], "com.example.heavyradar")
            md = res["markdown"]
            self.assertIn("low_fps_bursts=`2`", md)
            self.assertIn("com.example.heavyradar", md)
            self.assertIn("Active Client Plugins (2)", md)
            self.assertIn("dxgi.dll", md)
            self.assertIn("Mod GPU Footprint", md)
            # Burst window duration (640 ms) must not be reported as a stall duration; WATCHDOG_LOW_FPS_BURSTS_DETECTED must fire.
            self.assertIsNone(res["hangs_summary"]["max_duration_ms"])
            self.assertIn("Hangs (F/H/B)", md)
            self.assertTrue(any(f["id"] == "WATCHDOG_LOW_FPS_BURSTS_DETECTED" for f in res["findings"]))

    def test_multi_session_mod_cpu_merge_empty_latest_override_and_new_snapshots(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_triage_multisess_") as tmp:
            root = Path(tmp)
            # Session 1: heavy plugin A + dxgi.dll + GPU footprint
            f1 = _build_replay_files(
                capture_id="20261207-220000_woods_replay",
                captured_at_utc="2026-12-07T22:00:00Z",
                map_name="woods",
                in_raid=True,
                mono_mb=2500.0,
                private_mb=12000.0,
                ws_mb=10000.0,
                mods=[
                    {"guid": "com.example.moda", "name": "ModA", "version": "1.0.0", "enabled": True},
                    {"guid": "com.example.modb", "name": "ModB", "version": "1.0.0", "enabled": False},
                ],
                hangs={
                    "enabled": True,
                    "total_freezes": 0,
                    "total_hitches": 0,
                    "total_bursts": 1,
                    "events": [
                        {
                            "kind": "low_fps_burst",
                            "start_qpc": 1000,
                            "duration_ms": 640.0,
                            "threads": [
                                {
                                    "role": "main",
                                    "unique_stacks": [
                                        {
                                            "count": 12,
                                            "frames": [
                                                {"symbol": "ModA.Tick:Update", "module": "", "category": "plugin", "mod_guid": "com.example.moda", "mod_name": "ModA"},
                                            ],
                                        }
                                    ],
                                }
                            ],
                        }
                    ],
                },
            )
            st1 = json.loads(f1["status.json"])
            st1["system"]["pid"] = 1111
            st1["system"]["uptime_sec"] = 400.0
            f1["status.json"] = json.dumps(st1)
            m1 = json.loads(f1["snapshots/mods.json"])
            m1["root_graphics_dlls"] = [{"name": "dxgi.dll", "size_bytes": 100}]
            f1["snapshots/mods.json"] = json.dumps(m1)
            s1 = json.loads(f1["snapshots/scene.json"])
            s1["mod_gpu_footprint"] = [{"mod_guid": "com.example.moda", "active_cameras": 1, "target_rt_mb": 16.0, "render_hooks": []}]
            f1["snapshots/scene.json"] = json.dumps(s1)

            # Session 2 (different PID): heavy plugin B, NO dxgi.dll (explicit empty []), patchers, disabled mod, culling/memory/ui snapshots.
            f2 = _build_replay_files(
                capture_id="20261207-230000_customs_replay",
                captured_at_utc="2026-12-07T23:00:00Z",
                map_name="customs",
                in_raid=True,
                mono_mb=2600.0,
                private_mb=12500.0,
                ws_mb=10500.0,
                mods=[
                    {"guid": "com.example.moda", "name": "ModA", "version": "1.0.0", "enabled": True},
                    {"guid": "com.example.modb", "name": "ModB", "version": "1.0.0", "enabled": False},
                ],
                hangs={
                    "enabled": True,
                    "total_freezes": 0,
                    "total_hitches": 0,
                    "total_bursts": 1,
                    "events": [
                        {
                            "kind": "low_fps_burst",
                            "start_qpc": 2000,
                            "duration_ms": 640.0,
                            "threads": [
                                {
                                    "role": "main",
                                    "unique_stacks": [
                                        {
                                            "count": 8,
                                            "frames": [
                                                {"symbol": "ModB.AI:Scan", "module": "", "category": "plugin", "mod_guid": "com.example.modb", "mod_name": "ModB"},
                                            ],
                                        }
                                    ],
                                }
                            ],
                        }
                    ],
                },
            )
            st2 = json.loads(f2["status.json"])
            st2["system"]["pid"] = 2222
            st2["system"]["uptime_sec"] = 500.0
            f2["status.json"] = json.dumps(st2)
            m2 = json.loads(f2["snapshots/mods.json"])
            m2["root_graphics_dlls"] = []
            m2["patchers"] = [{"name": "SPT.PrePatch.dll"}]
            f2["snapshots/mods.json"] = json.dumps(m2)
            s2 = json.loads(f2["snapshots/scene.json"])
            s2["mod_gpu_footprint"] = []
            f2["snapshots/scene.json"] = json.dumps(s2)
            f2["snapshots/culling.json"] = json.dumps({"anomaly_count": 1, "anomalies": ["PERFECT_CULLING_ACTIVE_CELL_NULL"]})
            f2["snapshots/memory.json"] = json.dumps({"anomaly_count": 1, "anomalies": ["ASSET_BUNDLES_HIGH"]})
            f2["snapshots/ui.json"] = json.dumps({"mod_ui_canvases": [{"mod_guid": "com.example.moda", "canvas_name": "ModACanvas", "nested_canvases": 1}]})

            z1 = _write_replay_zip(root / "s1.zip", f1)
            z2 = _write_replay_zip(root / "s2.zip", f2)
            res = run_triage([z1, z2])

            # Multi-session mod_cpu_plugins must retain BOTH ModA (12/20 = 60%) and ModB (8/20 = 40%).
            by_g = {p["guid"]: p for p in res["hangs_summary"]["mod_cpu_plugins"]}
            self.assertIn("com.example.moda", by_g)
            self.assertIn("com.example.modb", by_g)
            self.assertAlmostEqual(by_g["com.example.moda"]["main_inclusive_pct"], 60.0, places=1)
            self.assertAlmostEqual(by_g["com.example.modb"]["main_inclusive_pct"], 40.0, places=1)

            # Explicit empty [] in latest replay must NOT resurrect stale dxgi.dll or mod_gpu_footprint from session 1.
            self.assertEqual(res["client_mods_summary"]["root_graphics_dlls"], [])
            self.assertEqual(res["client_mods_summary"]["mod_gpu_footprint"], [])
            self.assertEqual(len(res["client_mods_summary"]["patchers"]), 1)
            self.assertEqual(len(res["client_mods_summary"]["mod_ui_canvases"]), 1)

            finding_ids = {f["id"] for f in res["findings"]}
            self.assertIn("CULLING_DIAG_ANOMALIES", finding_ids)
            self.assertIn("MEMORY_DIAG_ANOMALIES", finding_ids)
            self.assertIn("[disabled]", res["markdown"])
            self.assertIn("SPT.PrePatch.dll", res["markdown"])
            self.assertIn("ModACanvas", res["markdown"])


if __name__ == "__main__":
    unittest.main()
