"""End-to-end unit and integration tests for the ODT-Telemetry host pipeline."""

from __future__ import annotations

import csv
import json
import math
import sqlite3
import subprocess
import sys
import tempfile
import threading
import unittest
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

# Ensure `telem` package is importable regardless of working directory.
TOOLS_DIR = Path(__file__).resolve().parents[2]
REPO_ROOT = Path(__file__).resolve().parents[5]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from telem import ETW_PROVIDER_GUID, WPRP_PATH  # noqa: E402
from telem.bundle import build_bundle, query_duckdb_json  # noqa: E402
from telem.cli import main as cli_main  # noqa: E402
from telem.etw import parse_butterfly_html, process_sym_prof  # noqa: E402
from telem.harvester import harvest_raid_review  # noqa: E402
from telem.presentmon import normalize_presentmon_csv  # noqa: E402
from telem.report import generate_report  # noqa: E402
from telem.watch import create_watch_server  # noqa: E402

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
    "ragdolls_active", "animators_active", "smoothie_lod_skipped",
]


def _make_frame_row(
    *,
    qpc: int,
    frame: int,
    time_s: float,
    phase_idx: int,
    is_settle: int,
    dt_ms: float,
    shadow_casters: int = 3500,
    draw_calls: int = 2800,
    gc_gen0_delta: int = 0,
    cam_turn_deg: float = 0.05,
    clouds: float = 0.25,
    bots_alive: int = 8,
    bots_combat: int = 2,
    bots_visible: int = 1,
) -> list[object]:
    return [
        qpc, frame, f"{time_s:.6f}", phase_idx, is_settle,
        f"{dt_ms:.4f}", f"{dt_ms * 0.92:.4f}", draw_calls, draw_calls // 4, shadow_casters, draw_calls // 2, 42,
        1, f"{dt_ms * 0.55:.4f}", f"{dt_ms * 0.25:.4f}", f"{dt_ms * 0.30:.4f}",
        "0.0000", "0.0000", "0.0000", "0.1000",
        "0.2000", "0.8000", f"{dt_ms * 0.25:.4f}", "0.6000", f"{dt_ms * 0.55:.4f}",
        gc_gen0_delta, "1420.50", 1, 0, f"{cam_turn_deg:.4f}",
        "10.000", "1.500", "-20.000", "90.00", "0.00",
        "42.50", f"{clouds:.4f}", "0.0100", "0.0000", "1.0000", 2,
        4, "120.0", "2.000", 0,
        bots_alive, bots_alive, bots_combat, bots_visible,
        min(bots_alive, 3), min(bots_alive, 6), 0, 0,
        1, bots_alive, 0,
    ]


class _MockJitClient:
    def __init__(self, mapping: dict[str, str]) -> None:
        self.mapping = {k.lower(): v for k, v in mapping.items()}
        self.calls: list[list[str]] = []

    def jit_resolve(self, addresses: list[str], *, signature: bool = False, chunk_size: int = 2000) -> dict[str, object]:
        addrs = list(addresses)
        self.calls.append(addrs)
        resolved = {}
        found = 0
        for a in addrs:
            hit = self.mapping.get(a.lower(), "?")
            resolved[a] = hit
            if hit != "?":
                found += 1
        return {"requested": len(addrs), "found": found, "resolved": resolved}


class TelemetryPipelineTests(unittest.TestCase):
    def test_wprp_xml_and_wpr_profiledetails(self) -> None:
        self.assertTrue(WPRP_PATH.is_file(), f"Missing WPR profile: {WPRP_PATH}")
        tree = ET.parse(WPRP_PATH)
        root = tree.getroot()
        self.assertEqual(root.tag, "WindowsPerformanceRecorder")
        self.assertIn(root.attrib.get("Version"), ("1", "1.0"))

        profile = root.find(".//Profile[@Id='ODT_EFT_CPU.Light.File']")
        self.assertIsNotNone(profile)
        assert profile is not None
        self.assertEqual(profile.attrib.get("Name"), "ODT_EFT_CPU")
        self.assertEqual(profile.attrib.get("LoggingMode"), "File")
        self.assertEqual(profile.attrib.get("DetailLevel"), "Light")

        sys_keywords = {el.attrib["Value"] for el in root.findall(".//SystemProvider/Keywords/Keyword")}
        for expected in ("SampledProfile", "CSwitch", "ReadyThread", "Loader", "ProcessThread"):
            self.assertIn(expected, sys_keywords)

        sys_stacks = {el.attrib["Value"] for el in root.findall(".//SystemProvider/Stacks/Stack")}
        self.assertIn("SampledProfile", sys_stacks)
        self.assertIn("ReadyThread", sys_stacks)

        ev_providers = [el.attrib.get("Name", "") for el in root.findall(".//EventProvider")]
        self.assertTrue(
            any(ETW_PROVIDER_GUID.lower() in name.lower() for name in ev_providers),
            f"Expected provider GUID {ETW_PROVIDER_GUID} in {ev_providers}",
        )

        # Validate schema with real Windows wpr.exe.
        res = subprocess.run(
            ["wpr.exe", "-profiledetails", f"{WPRP_PATH}!ODT_EFT_CPU"],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=20,
            check=False,
        )
        self.assertEqual(res.returncode, 0, f"wpr -profiledetails failed:\n{res.stdout}\n{res.stderr}")
        self.assertIn("ODT_EFT_CPU.Light.File", res.stdout)
        self.assertIn(ETW_PROVIDER_GUID.lower(), res.stdout.lower())

    def test_full_ab_duckdb_jit_etw_presentmon_report_pipeline(self) -> None:
        qpc_freq = 10_000_000
        base_qpc = 500_000_000_000

        with tempfile.TemporaryDirectory(prefix="odt_telem_test_") as tmp:
            cap_dir = Path(tmp) / "20261202-120000_tarkovstreets_bench_sun"
            cap_dir.mkdir(parents=True, exist_ok=True)

            # 1. Synthetic frames.csv + PresentMon 2.6.0 raw CSV + phases.json.
            phase_specs = [
                (0, "Base_0", True, 14.0, 0.08, 4000, 3000, 7.5),
                (1, "SunOff", False, 10.0, 0.08, 200, 1400, 5.2),
                (2, "Base_1", True, 14.4, 0.08, 4000, 3000, 7.7),
                (3, "JitterBad", False, 14.0, 4.00, 3800, 2900, 7.6),  # Alternates 10 / 18 -> 8 ms jitter!
                (4, "Base_2", True, 14.0, 0.08, 4000, 3000, 7.5),
            ]

            frame_rows: list[list[object]] = []
            pm_rows: list[list[object]] = []
            executed_phases: list[dict[str, object]] = []

            cur_qpc = base_qpc
            frame_no = 100
            time_s = 0.0

            for pidx, pname, is_base, mean_dt, alt_amp, sc, dc, gpu_busy in phase_specs:
                settle_start = cur_qpc
                for s in range(5):
                    dt = mean_dt
                    frame_rows.append(
                        _make_frame_row(
                            qpc=cur_qpc, frame=frame_no, time_s=time_s,
                            phase_idx=pidx, is_settle=1, dt_ms=dt,
                            shadow_casters=sc, draw_calls=dc,
                        )
                    )
                    cur_qpc += int(dt * qpc_freq / 1000.0)
                    time_s += dt / 1000.0
                    frame_no += 1

                meas_start = cur_qpc
                for i in range(40):
                    sign = 1.0 if (i % 2 == 0) else -1.0
                    dt = mean_dt + sign * alt_amp
                    gc_d = 1 if (pidx == 2 and i == 10) else 0
                    frame_rows.append(
                        _make_frame_row(
                            qpc=cur_qpc, frame=frame_no, time_s=time_s,
                            phase_idx=pidx, is_settle=0, dt_ms=dt,
                            shadow_casters=sc, draw_calls=dc,
                            gc_gen0_delta=gc_d,
                        )
                    )
                    # PresentMon row shifted by +1.5 ms (+15,000 QPC ticks) to exercise ASOF JOIN tolerance.
                    pm_rows.append([
                        "EscapeFromTarkov.exe", 12345, cur_qpc + 15_000,
                        f"{dt:.3f}", f"{dt * 0.90:.3f}", "0.400",
                        "1.200", f"{gpu_busy + 0.5:.3f}", f"{gpu_busy:.3f}", "0.500",
                        f"{dt * 1.4:.3f}", "Hardware: Independent Flip", "0",
                    ])
                    cur_qpc += int(dt * qpc_freq / 1000.0)
                    time_s += dt / 1000.0
                    frame_no += 1

                meas_end = cur_qpc - 1
                executed_phases.append({
                    "Index": pidx,
                    "Name": pname,
                    "IsBaseline": is_base,
                    "SettleStartQpc": settle_start,
                    "MeasureStartQpc": meas_start,
                    "MeasureEndQpc": meas_end,
                    "Mutations": [] if is_base else [{"target": "eft:SunLight.shadows", "value": "None"}],
                })

            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerows(frame_rows)

            with (cap_dir / "presentmon.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow([
                    "Application", "ProcessID", "CPUStartQPC",
                    "FrameTime", "CPUBusy", "CPUWait",
                    "GPULatency", "GPUTime", "GPUBusy", "GPUWait",
                    "DisplayLatency", "PresentMode", "Dropped",
                ])
                w.writerows(pm_rows)

            norm_res = normalize_presentmon_csv(
                cap_dir / "presentmon.csv",
                cap_dir / "presentmon_norm.csv",
                qpc_freq=qpc_freq,
            )
            self.assertTrue(norm_res["ok"])
            self.assertEqual(norm_res["rows"], len(pm_rows))

            phases_obj = {"experiment": {"name": "sun_shadows"}, "aborted": False, "phases": executed_phases}
            (cap_dir / "phases.json").write_text(json.dumps(phases_obj, indent=2), encoding="utf-8")

            # 2. Synthetic xperf dumper sym_prof.txt with ODT_ETW marker, JIT hex IPs, and ETW noise.
            p0_mid = (executed_phases[0]["MeasureStartQpc"] + executed_phases[0]["MeasureEndQpc"]) // 2
            p1_mid = (executed_phases[1]["MeasureStartQpc"] + executed_phases[1]["MeasureEndQpc"]) // 2
            marker_trace_us = 1_000_000
            p0_us = marker_trace_us + int((p0_mid - base_qpc) * 1_000_000 / qpc_freq)
            p1_us = marker_trace_us + int((p1_mid - base_qpc) * 1_000_000 / qpc_freq)

            sym_lines = [
                "BeginHeader",
                "EndHeader",
                f'UnknownEvent/Crimson, {marker_trace_us}, EscapeFromTarkov.exe (12345), 1001, 0, "ODT_ETW|kind=CaptureStart|qpc={base_qpc}|frame=100|phase=0|settle=1|detail=test"',
            ]
            # Base_0: heavy shadows + JIT bot tick + noise lines
            for i in range(18):
                sym_lines.append(
                    f"SampledProfile, {p0_us + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!CullShadowCasters, 1, Unbatched"
                )
            for i in range(10):
                sym_lines.append(
                    f"SampledProfile, {p0_us + 100 + i}, EscapeFromTarkov.exe (12345), 1001, 0x000001a2b3c40010, 2, EscapeFromTarkov.exe!WinMain, !0x000001a2b3c40010, 1, Unbatched"
                )
            for i in range(6):
                sym_lines.append(
                    f"SampledProfile, {p0_us + 200 + i}, EscapeFromTarkov.exe (12345), 1002, 0x00007ffe90291000, 4, UnityPlayer.dll!GfxDeviceWorker::Run, d3d11.dll!DrawIndexed, 1, Unbatched"
                )
            # Noise samples (must be stripped from hotspots and counted in confounds!)
            for i in range(5):
                sym_lines.append(
                    f"SampledProfile, {p0_us + 300 + i}, EscapeFromTarkov.exe (12345), 1001, 0xfffff80412340000, 2, EscapeFromTarkov.exe!WinMain, ntoskrnl.exe!EtwpTraceStackWalk, 1, Unbatched"
                )
            for i in range(4):
                sym_lines.append(
                    f"SampledProfile, {p0_us + 350 + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44500000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!SendMessageToEveryone, 1, Unbatched"
                )
            # SunOff: CullShadowCasters drops sharply, JIT stays steady
            for i in range(3):
                sym_lines.append(
                    f"SampledProfile, {p1_us + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!CullShadowCasters, 1, Unbatched"
                )
            for i in range(12):
                sym_lines.append(
                    f"SampledProfile, {p1_us + 100 + i}, EscapeFromTarkov.exe (12345), 1001, 0x000001a2b3c40020, 2, EscapeFromTarkov.exe!WinMain, !0x000001a2b3c40020, 1, Unbatched"
                )

            sym_prof_path = cap_dir / "sym_prof.txt"
            sym_prof_path.write_text("\n".join(sym_lines) + "\n", encoding="utf-8")

            # Synthetic butterfly HTML with xperf's real unclosed `<tr><tr class='fu'>` quirk.
            bf_html = cap_dir / "butterfly_main.html"
            bf_html.write_text(
                """<html><body>
                <a id='TblME'></a><table><tbody>
                <tr><td>UnityPlayer.dll</td><td>80</td><td>80.0%</td></tr>
                <tr><td>ntoskrnl.exe</td><td>20</td><td>20.0%</td></tr>
                </tbody></table>
                <a id='TblSI'></a><table><tbody>
                <tr><td>UnityPlayer.dll!CullShadowCasters</td><td>45</td><td>45.0%</td><td>0x1000</td><td>0x1200</td><td>512</td></tr>
                <tr><td>ntoskrnl.exe!EtwpTraceStackWalk</td><td>10</td><td>10.0%</td><td>0x2000</td><td>0x2100</td><td>256</td></tr>
                </tbody></table>
                <a id='TblSN'></a><table><tbody>
                <tr><td>UnityPlayer.dll!CullShadowCasters</td><td>45</td><td>45.0%</td><td></td><td>18</td><td>0x1000</td><td>0x1200</td><td>512</td></tr>
                <tr><tr class='fu'><td>&nbsp;--&gt; UnityPlayer.dll!Camera::Render</td><td>45</td><td>45.0%</td><td>100.0%</td></tr>
                <tr><tr class='fi'><td>&nbsp;Self</td><td>18</td><td>18.0%</td><td>40.0%</td></tr>
                </tbody></table>
                <a id='TblSE'></a><table><tbody>
                <tr><td>UnityPlayer.dll!CullShadowCasters</td><td>18</td><td>18.0%</td><td>45</td><td>0x1000</td><td>0x1200</td><td>512</td></tr>
                </tbody></table></body></html>""",
                encoding="utf-8",
            )

            mock_client = _MockJitClient({
                "0x000001a2b3c40010": "SAIN.Components.BotComponent:Update",
                "0x000001a2b3c40020": "EFT.BotOwner:UpdateManual",
            })

            etw_res = process_sym_prof(
                sym_prof_path,
                cap_dir,
                client=mock_client,
                pid=12345,
                phases=phases_obj,
                qpc_freq=qpc_freq,
                butterfly_html_path=bf_html,
            )
            self.assertTrue(etw_res["ok"])
            self.assertEqual(etw_res["jit"]["found"], 2)
            self.assertTrue((cap_dir / "jit_symbols.json").is_file())
            self.assertTrue((cap_dir / "etw_butterfly.json").is_file())

            bf_parsed = parse_butterfly_html(bf_html)
            self.assertEqual(bf_parsed["total_hits"], 100)
            self.assertEqual(bf_parsed["noise_hits"], 10)
            self.assertEqual(bf_parsed["steady_hits"], 90)
            self.assertEqual(
                bf_parsed["top_inclusive"][0]["callers"][0]["name"],
                "UnityPlayer.dll!Camera::Render",
            )

            # 3. Synthetic domain snapshots + events.jsonl.
            snaps = cap_dir / "snapshots"
            snaps.mkdir(parents=True, exist_ok=True)
            (snaps / "shadows.json").write_text(
                json.dumps({
                    "sun": {"shadows": "Soft", "intensity": 1.0},
                    "quality_settings": {"shadowCascades": 4, "shadowDistance": 120.0},
                    "caster_census": {"total_casters": 4012, "by_layer": {"Default": 2500, "Foliage": 900}},
                }),
                encoding="utf-8",
            )
            (snaps / "harmony.json").write_text(
                json.dumps({
                    "total_patched_methods": 184,
                    "collisions": [{"method": "Player.Update", "owners": ["modA", "modB"]}],
                    "gshared_hazards": [{"method": "ComponentSystem`2.Update"}],
                    "inline_suspects": [{"method": "SSAA.RenderImage", "il_size": 24}],
                }),
                encoding="utf-8",
            )
            (cap_dir / "events.jsonl").write_text(
                json.dumps({"QpcTicks": p0_mid, "Kind": "hitch", "Domain": "recorder", "Data": {"dt_ms": 42.1}}) + "\n",
                encoding="utf-8",
            )

            # 4. Run REAL duckdb.exe bundle build!
            manifest = build_bundle(cap_dir, qpc_freq=qpc_freq)
            self.assertTrue((cap_dir / "frames.parquet").is_file())
            self.assertTrue((cap_dir / "presentmon.parquet").is_file())
            self.assertTrue((cap_dir / "etw_samples.parquet").is_file())
            self.assertTrue((cap_dir / "capture.duckdb").is_file())
            self.assertTrue((cap_dir / "manifest.json").is_file())
            self.assertEqual(manifest["measured_frames"], 200)
            self.assertEqual(manifest["presentmon_matched_frames"], 200)
            self.assertEqual(manifest["confounds"]["gc_frames"], 1)
            self.assertEqual(manifest["confounds"]["etw_noise_samples"], 9)
            self.assertEqual(manifest["confounds"]["etw_alttab_samples"], 4)
            self.assertEqual(manifest["confounds"]["etw_stackwalk_samples"], 5)

            # Verify DuckDB views directly.
            db = cap_dir / "capture.duckdb"
            v_fg = query_duckdb_json(db, "SELECT COUNT(*) AS n, COUNT(gpu_busy_ms) AS pm_n FROM v_frames_gpu WHERE is_settle = 0;")
            self.assertEqual(v_fg[0]["n"], 200)
            self.assertEqual(v_fg[0]["pm_n"], 200)

            v_ps = query_duckdb_json(db, "SELECT phase_idx, n, p50_dt, mean_abs_jitter, p50_gpu_busy FROM v_phase_summary ORDER BY phase_idx;")
            self.assertEqual(len(v_ps), 5)
            self.assertAlmostEqual(v_ps[1]["p50_dt"], 10.0, delta=0.2)

            v_etw = query_duckdb_json(db, "SELECT module, symbol, is_jit, samples FROM v_etw_hotspots;")
            syms = {r["symbol"] for r in v_etw}
            self.assertIn("SAIN.Components.BotComponent:Update", syms)
            self.assertIn("EFT.BotOwner:UpdateManual", syms)
            self.assertNotIn("EtwpTraceStackWalk", syms)
            self.assertNotIn("SendMessageToEveryone", syms)

            # 5. Run report.py and verify report.md + report.json numbers!
            rep = generate_report(cap_dir, rebuild_bundle=False)
            self.assertTrue((cap_dir / "report.md").is_file())
            self.assertTrue((cap_dir / "report.json").is_file())

            data = rep["data"]
            md = rep["markdown"]
            diffs_by_name = {d["name"]: d for d in data["ab_diffs"]}
            self.assertIn("SunOff", diffs_by_name)
            self.assertIn("JitterBad", diffs_by_name)

            sun = diffs_by_name["SunOff"]
            # Flanking baseline mean of Base_0 (14.0) & Base_1 (14.4) = 14.2 -> SunOff (10.0) delta = -4.2 ms!
            self.assertAlmostEqual(sun["delta_median_ms"], -4.2, delta=0.2)
            self.assertLess(sun["ci95_hi_ms"], -3.5)
            self.assertAlmostEqual(sun["delta_shadow_casters"], -3800.0, delta=5.0)
            self.assertAlmostEqual(sun["delta_draw_calls"], -1600.0, delta=5.0)
            self.assertAlmostEqual(sun["delta_gpu_ms"], -2.4, delta=0.2)
            self.assertFalse(sun["sawtooth_jitter_warn"])

            jit_bad = diffs_by_name["JitterBad"]
            self.assertTrue(jit_bad["sawtooth_jitter_warn"])
            self.assertGreaterEqual(jit_bad["jitter_ratio"], 10.0)

            self.assertIn("SAWTOOTH_JITTER", md)
            self.assertIn("SAIN.Components.BotComponent:Update", md)
            self.assertIn("EFT.BotOwner:UpdateManual", md)
            self.assertIn("UnityPlayer.dll!Camera::Render", md)
            self.assertIn("Harmony Audit", md)
            self.assertIn("Shadows", md)

            # Verify CLI `sql` and `scripts/telem.ps1` wrapper end-to-end.
            self.assertEqual(cli_main(["report", str(cap_dir)]), 0)
            ps1 = REPO_ROOT / "scripts" / "telem.ps1"
            ps_res = subprocess.run(
                [
                    "pwsh", "-NoProfile", "-File", str(ps1),
                    "sql", str(cap_dir), "SELECT COUNT(*) AS n FROM v_phase_summary;", "--json",
                ],
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                timeout=20,
                check=False,
            )
            self.assertEqual(ps_res.returncode, 0, f"telem.ps1 failed:\n{ps_res.stdout}\n{ps_res.stderr}")
            parsed_ps = json.loads(ps_res.stdout)
            self.assertEqual(parsed_ps[0]["n"], 5)

    def test_bot_scaling_ols_regression_and_no_optional_files(self) -> None:
        qpc_freq = 10_000_000
        base_qpc = 700_000_000_000

        with tempfile.TemporaryDirectory(prefix="odt_telem_ols_") as tmp:
            cap_dir = Path(tmp) / "20261202-121000_customs_bots"
            cap_dir.mkdir(parents=True, exist_ok=True)

            rows = []
            cur_qpc = base_qpc
            time_s = 0.0
            for i in range(120):
                bots_alive = i % 21  # 0..20
                bots_combat = (i * 3) % (bots_alive + 1) if bots_alive > 0 else 0
                shadow_casters = 2000 + ((i * 73) % 1500)
                # Exact synthetic ground truth: 6.0 + 0.35*alive + 0.15*combat + 0.001*shadows + tiny noise
                noise = 0.02 * math.sin(i * 1.7)
                dt = 6.0 + 0.35 * bots_alive + 0.15 * bots_combat + 0.001 * shadow_casters + noise
                rows.append(
                    _make_frame_row(
                        qpc=cur_qpc, frame=i + 1, time_s=time_s,
                        phase_idx=-1, is_settle=0, dt_ms=dt,
                        shadow_casters=shadow_casters, draw_calls=2000,
                        bots_alive=bots_alive, bots_combat=bots_combat,
                        bots_visible=0,  # Constant zero -> must be dropped gracefully!
                    )
                )
                cur_qpc += int(dt * qpc_freq / 1000.0)
                time_s += dt / 1000.0

            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerows(rows)

            # Build and report with NO presentmon and NO etw -> verifies clean NULL fallback.
            manifest = build_bundle(cap_dir, qpc_freq=qpc_freq)
            self.assertFalse(manifest["has_presentmon"])
            self.assertFalse(manifest["has_etw"])

            rep = generate_report(cap_dir, rebuild_bundle=False)
            ols = rep["data"]["bot_scaling_ols"]
            self.assertIsNotNone(ols)
            self.assertGreater(ols["r2"], 0.999)
            self.assertAlmostEqual(ols["coefficients"]["intercept"], 6.0, delta=0.05)
            self.assertAlmostEqual(ols["coefficients"]["bots_alive"], 0.35, delta=0.01)
            self.assertAlmostEqual(ols["coefficients"]["bots_combat"], 0.15, delta=0.01)
            self.assertAlmostEqual(ols["coefficients"]["shadow_casters"], 0.001, delta=0.0002)
            self.assertIn("bots_visible", ols["dropped_collinear_or_constant"])
            self.assertIn("Bot-Scaling OLS Regression", rep["markdown"])

    def test_raid_review_wal_safe_copy(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_rr_") as tmp:
            spt_root = Path(tmp) / "SPT"
            rr_dir = spt_root / "SPT_Runtime" / "user" / "mods" / "RaidReview" / "data"
            rr_dir.mkdir(parents=True, exist_ok=True)
            db_path = rr_dir / "raid_review_mod.db"

            conn = sqlite3.connect(str(db_path))
            conn.execute("PRAGMA journal_mode=WAL;")
            conn.execute("CREATE TABLE raid (raidId TEXT, location TEXT, time INTEGER);")
            conn.execute("CREATE TABLE kills (raidId TEXT, victim TEXT, time INTEGER);")
            conn.execute("CREATE TABLE airdrop_flight (raidId TEXT, startTime INTEGER);")
            conn.execute("INSERT INTO raid VALUES ('r1', 'tarkovstreets', 1700000100);")
            conn.execute("INSERT INTO kills VALUES ('r1', 'Scav_01', 1700000120);")
            conn.execute("INSERT INTO airdrop_flight VALUES ('r1', 1700000150);")
            conn.commit()

            try:
                logs_dir = Path(tmp) / "out_logs"
                logs_dir.mkdir(parents=True, exist_ok=True)
                res = harvest_raid_review(spt_root, logs_dir)
                self.assertTrue(res["found"])
                self.assertTrue(res["has_latest_raid"])
                self.assertEqual(res["table_counts"].get("kills"), 1)
                self.assertEqual(res["table_counts"].get("airdrop_flight"), 1)
                exported = json.loads((logs_dir / "raid_review.json").read_text(encoding="utf-8"))
                self.assertEqual(exported["latest_raid"]["location"], "tarkovstreets")
            finally:
                conn.close()

    def test_watch_server_health_endpoint(self) -> None:
        srv = create_watch_server(host="127.0.0.1", port=0, game_port=1)
        port = srv.server_address[1]
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/health", timeout=3) as resp:
                self.assertEqual(resp.status, 200)
                body = json.loads(resp.read().decode("utf-8"))
                self.assertTrue(body["ok"])
                self.assertFalse(body["busy"])
        finally:
            srv.shutdown()
            srv.server_close()


if __name__ == "__main__":
    unittest.main()
