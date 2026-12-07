"""End-to-end unit and integration tests for the ODT-Telemetry host pipeline."""

from __future__ import annotations

import csv
import io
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
from unittest import mock

# Ensure `telem` package is importable regardless of working directory.
TOOLS_DIR = Path(__file__).resolve().parents[2]
MOD_ROOT = Path(__file__).resolve().parents[3]
WORKSPACE_ROOT = MOD_ROOT.parent.parent if (MOD_ROOT.parent.parent / "justfile").is_file() else None
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from telem import ETW_PROVIDER_GUID, WPRP_PATH, find_wpr_exe  # noqa: E402
from telem.bundle import build_bundle, query_duckdb_json  # noqa: E402
from telem.cli import _resolve_capture_dir, build_parser, main as cli_main  # noqa: E402
from telem.client import TelemetryClient, TelemetryClientError, _resolve_spec_body  # noqa: E402
from telem.compare import compare_captures  # noqa: E402
from telem.etw import (  # noqa: E402
    classify_thread_roles,
    parse_butterfly_html,
    parse_etw_samples,
    process_etl,
    process_sym_prof,
)
from telem.harvester import _ERR_LINE_RE, _harvest_crashes, _harvest_modprofiler, harvest_raid_review  # noqa: E402
from telem.presentmon import PresentMonSession, normalize_presentmon_csv  # noqa: E402
from telem.report import (  # noqa: E402
    _classify_verdict,
    _summarize_bots,
    _summarize_leaks,
    _summarize_shadows,
    generate_report,
)
from telem.smoke import compute_heap_slope_mb_per_sec, run_smoke_suite  # noqa: E402
from telem.watch import check_target_foreground, create_watch_server, run_coordinated_capture  # noqa: E402

FRAMES_HEADER_LEGACY_56 = [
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

FRAMES_HEADER = FRAMES_HEADER_LEGACY_56 + ["distant_shadow_rem"]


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
    is_scoped: int = 0,
    optic_cull_ms: float = 0.0,
    optic_draw_ms: float = 0.0,
    distant_shadow_rem: int = 0,
) -> list[object]:
    optic_total = optic_cull_ms + optic_draw_ms
    return [
        qpc, frame, f"{time_s:.6f}", phase_idx, is_settle,
        f"{dt_ms:.4f}", f"{dt_ms * 0.92:.4f}", draw_calls, draw_calls // 4, shadow_casters, draw_calls // 2, 42,
        2 if is_scoped else 1, f"{dt_ms * 0.55:.4f}", f"{dt_ms * 0.25:.4f}", f"{dt_ms * 0.30:.4f}",
        f"{optic_total:.4f}", f"{optic_cull_ms:.4f}", f"{optic_draw_ms:.4f}", "0.1000",
        "0.2000", "0.8000", f"{dt_ms * 0.25:.4f}", "0.6000", f"{dt_ms * 0.55:.4f}",
        gc_gen0_delta, "1420.50", 1, is_scoped, f"{cam_turn_deg:.4f}",
        "10.000", "1.500", "-20.000", "90.00", "0.00",
        "42.50", f"{clouds:.4f}", "0.0100", "0.0000", "1.0000", 2,
        4, "120.0", "2.000", 0,
        bots_alive, bots_alive, bots_combat, bots_visible,
        min(bots_alive, 3), min(bots_alive, 6), 0, 0,
        1, bots_alive, 0, distant_shadow_rem,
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

        # Validate schema with real Windows wpr.exe when installed.
        wpr_exe = find_wpr_exe()
        if Path(wpr_exe).is_file() or subprocess.run(
            ["where", wpr_exe], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False
        ).returncode == 0:
            res = subprocess.run(
                [wpr_exe, "-profiledetails", f"{WPRP_PATH}!ODT_EFT_CPU"],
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

            # 2. Realistic xperf `-a dumper -add_rawdata` output with 64-bit QPC prefix lines,
            # C++ template commas, Mono rundown `!symbol 0x0`, GPU UMD Render thread, and ETW noise.
            p0_mid = (executed_phases[0]["MeasureStartQpc"] + executed_phases[0]["MeasureEndQpc"]) // 2
            p1_mid = (executed_phases[1]["MeasureStartQpc"] + executed_phases[1]["MeasureEndQpc"]) // 2

            sym_lines = [
                "BeginHeader",
                "EndHeader",
            ]
            # Base_0: heavy shadows + C++ template comma symbol + JIT hex IP + Mono rundown + GPU UMD Render + noise
            for i in range(18):
                q = p0_mid + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {1000 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1000 + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!CullShadowCasters, 1, Unbatched"
                )
            # C++ template symbol with embedded `, 5, ` - must stay intact with weight=1 (not 5!)
            sym_lines.append(f"# 2 # 0x{p0_mid + 500:016x} # 1050 # 0")
            sym_lines.append(
                "SampledProfile, 1050, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44205000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!core::hash_set<int, 5, core::hash<int>>::insert, 1, Unbatched"
            )
            # Mono rundown symbol `!::BotDoorsController.Update 0x0` -> MonoJIT, is_jit=1
            for i in range(2):
                q = p0_mid + 600 + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {1060 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1060 + i}, EscapeFromTarkov.exe (12345), 1001, 0x000001a2b3c90000, 2, EscapeFromTarkov.exe!WinMain, !::BotDoorsController.Update 0x0, 1, Unbatched"
                )
            for i in range(10):
                q = p0_mid + 1000 + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {1100 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1100 + i}, EscapeFromTarkov.exe (12345), 1001, 0x000001a2b3c40010, 2, EscapeFromTarkov.exe!WinMain, !0x000001a2b3c40010, 1, Unbatched"
                )
            # Render thread via GPU UMD nvwgf2umx.dll on UnityPlayer.dll!Thread::RunThreadWrapper
            for i in range(6):
                q = p0_mid + 2000 + i * 10
                sym_lines.append(f"# 4 # 0x{q:016x} # {1200 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1200 + i}, EscapeFromTarkov.exe (12345), 1002, 0x00007ffe90291000, 4, UnityPlayer.dll!Thread::RunThreadWrapper, nvwgf2umx.dll!NVAPI_DrawIndexed, 1, Unbatched"
                )
            # Tiny 1-sample Other thread in Base_0 (must be filtered out of A/B ETW phase deltas!)
            sym_lines.append(f"# 5 # 0x{p0_mid + 2500:016x} # 1250 # 0")
            sym_lines.append(
                "SampledProfile, 1250, EscapeFromTarkov.exe (12345), 1099, 0x00007ffe91000000, 5, ntdll.dll!TppWorkerThread, ntdll.dll!OneOffNoiseFunc, 1, Unbatched"
            )
            # Noise samples (must be stripped from hotspots and counted in confounds!)
            for i in range(5):
                q = p0_mid + 3000 + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {1300 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1300 + i}, EscapeFromTarkov.exe (12345), 1001, 0xfffff80412340000, 2, EscapeFromTarkov.exe!WinMain, ntoskrnl.exe!EtwpTraceStackWalk, 1, Unbatched"
                )
            for i in range(4):
                q = p0_mid + 3500 + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {1350 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1350 + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44500000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!SendMessageToEveryone, 1, Unbatched"
                )
            # SunOff: CullShadowCasters drops sharply, JIT stays steady
            for i in range(3):
                q = p1_mid + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {2000 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {2000 + i}, EscapeFromTarkov.exe (12345), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!CullShadowCasters, 1, Unbatched"
                )
            for i in range(12):
                q = p1_mid + 1000 + i * 10
                sym_lines.append(f"# 2 # 0x{q:016x} # {2100 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {2100 + i}, EscapeFromTarkov.exe (12345), 1001, 0x000001a2b3c40020, 2, EscapeFromTarkov.exe!WinMain, !0x000001a2b3c40020, 1, Unbatched"
                )

            sym_prof_path = cap_dir / "sym_prof.txt"
            sym_prof_path.write_text("\n".join(sym_lines) + "\n", encoding="utf-8")

            # Synthetic butterfly HTML with xperf's real unclosed `<tr><tr class='fu'>` quirk + entry boilerplate.
            bf_html = cap_dir / "butterfly_main.html"
            bf_html.write_text(
                """<html><body>
                <a id='TblME'></a><table><tbody>
                <tr><td>UnityPlayer.dll</td><td>80</td><td>80.0%</td></tr>
                <tr><td>ntoskrnl.exe</td><td>20</td><td>20.0%</td></tr>
                </tbody></table>
                <a id='TblSI'></a><table><tbody>
                <tr><td>ntdll.dll!RtlUserThreadStart</td><td>95</td><td>95.0%</td><td>0x0100</td><td>0x0150</td><td>80</td></tr>
                <tr><td>UnityPlayer.dll!UnityMain</td><td>90</td><td>90.0%</td><td>0x0200</td><td>0x0250</td><td>80</td></tr>
                <tr><td>UnityPlayer.dll!MainMessageLoop</td><td>85</td><td>85.0%</td><td>0x0300</td><td>0x0350</td><td>80</td></tr>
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
            # Mono rundown address 0x000001a2b3c90000 must NOT be queried via /jit/resolve!
            self.assertEqual(etw_res["jit"]["requested"], 2)
            self.assertTrue((cap_dir / "jit_symbols.json").is_file())
            self.assertTrue((cap_dir / "etw_butterfly.json").is_file())

            bf_parsed = parse_butterfly_html(bf_html)
            self.assertEqual(bf_parsed["total_hits"], 100)
            self.assertEqual(bf_parsed["noise_hits"], 10)
            self.assertEqual(bf_parsed["steady_hits"], 90)
            cull_bf = next(f for f in bf_parsed["top_exclusive"] if f["name"] == "UnityPlayer.dll!CullShadowCasters")
            self.assertEqual(cull_bf["callers"][0]["name"], "UnityPlayer.dll!Camera::Render")

            # 3. Real C# domain snapshot shapes + events.jsonl.
            snaps = cap_dir / "snapshots"
            snaps.mkdir(parents=True, exist_ok=True)
            (snaps / "shadows.json").write_text(
                json.dumps({
                    "sun": {
                        "is_day": True,
                        "light": {"name": "Sun", "shadows": "Soft", "intensity": 1.15},
                    },
                    "quality": {"shadow_cascades": 4, "shadow_distance": 120.0},
                    "shadow_caster_census": {
                        "total_shadow_casters": 4012,
                        "by_layer": [
                            {"layer": 0, "name": "Default", "count": 2500},
                            {"layer": 15, "name": "Foliage", "count": 900},
                            {"layer": 31, "name": "Empty", "count": 0},
                        ],
                    },
                }),
                encoding="utf-8",
            )
            (snaps / "bots.json").write_text(
                json.dumps({
                    "available": True,
                    "spawner": {"max_bots": 24, "ai_paused": False},
                    "counts": {"alive": 3, "combat": 1},
                    "bots": [
                        {"id": 1, "role": "pmcUSEC", "brain": "PMC", "has_enemy": True},
                        {"id": 2, "role": "pmcBEAR", "brain": "PMC", "has_enemy": False},
                        {"id": 3, "role": "assault", "brain": "Assault", "has_enemy": False},
                    ],
                }),
                encoding="utf-8",
            )
            (snaps / "leaks.json").write_text(
                json.dumps({
                    "in_raid": False,
                    "tracked_count": 0,
                    "last_scan": {
                        "tracked_total": 42,
                        "surviving_total": 3,
                        "leaks": [{"plugin_assembly": "LeakyMod", "field": "_cachedPlayer", "hit_count": 3}],
                    },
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

            v_ps = query_duckdb_json(
                db,
                "SELECT phase_idx, phase_name, is_baseline, n, p50_dt, mean_abs_jitter, mean_stage_update, mean_optic_cull, mean_optic_draw, p50_gpu_busy FROM v_phase_summary ORDER BY phase_idx;",
            )
            self.assertEqual(len(v_ps), 5)
            self.assertEqual(v_ps[0]["phase_name"], "Base_0")
            self.assertEqual(v_ps[0]["is_baseline"], 1)
            self.assertEqual(v_ps[1]["phase_name"], "SunOff")
            self.assertEqual(v_ps[1]["is_baseline"], 0)
            self.assertAlmostEqual(v_ps[1]["p50_dt"], 10.0, delta=0.2)
            self.assertIsNotNone(v_ps[1]["mean_stage_update"])

            v_etw = query_duckdb_json(db, "SELECT phase_name, thread_role, module, symbol, is_jit, samples FROM v_etw_hotspots;")
            by_sym = {r["symbol"]: r for r in v_etw}
            self.assertIn("SAIN.Components.BotComponent:Update", by_sym)
            self.assertIn("EFT.BotOwner:UpdateManual", by_sym)
            self.assertIn("core::hash_set<int, 5, core::hash<int>>::insert", by_sym)
            self.assertEqual(by_sym["core::hash_set<int, 5, core::hash<int>>::insert"]["samples"], 1)
            self.assertIn("::BotDoorsController.Update", by_sym)
            self.assertEqual(by_sym["::BotDoorsController.Update"]["module"], "MonoJIT")
            self.assertEqual(by_sym["::BotDoorsController.Update"]["is_jit"], 1)
            self.assertIn("NVAPI_DrawIndexed", by_sym)
            self.assertEqual(by_sym["NVAPI_DrawIndexed"]["thread_role"], "Render")
            self.assertNotIn("EtwpTraceStackWalk", by_sym)
            self.assertNotIn("SendMessageToEveryone", by_sym)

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

            # Verify domain summaries parsed REAL C# shapes properly!
            self.assertEqual(data["domains"]["shadows"]["sun_shadows"], "Soft")
            self.assertEqual(data["domains"]["shadows"]["sun_intensity"], 1.15)
            self.assertEqual(data["domains"]["shadows"]["total_casters"], 4012)
            self.assertEqual(len(data["domains"]["shadows"]["top_layers"]), 2)
            self.assertEqual(data["domains"]["bots"]["top_brains"], {"PMC": 2, "Assault": 1})
            self.assertEqual(data["domains"]["leaks"]["tracked_count"], 42)
            self.assertEqual(data["domains"]["leaks"]["surviving_total"], 3)

            # Verify ETW phase deltas filtered 1-sample Other noise and printed [Main] role tag!
            delta_syms = {m["symbol"] for pd in data["etw_phase_deltas"] for m in pd["movers"]}
            self.assertNotIn("OneOffNoiseFunc", delta_syms)
            self.assertIn("CullShadowCasters", delta_syms)
            deltas_section = md.split("### A/B ETW Phase Deltas", 1)[1].split("### Butterfly", 1)[0]
            self.assertNotIn("OneOffNoiseFunc", deltas_section)
            self.assertIn("[Main] `CullShadowCasters`", deltas_section)

            # Verify butterfly summary skipped entry boilerplate and preferred top_exclusive!
            bf_sum = data["etw_butterfly_summary"]
            bf_names = [x["name"] for x in bf_sum["top_exclusive"]]
            self.assertIn("UnityPlayer.dll!CullShadowCasters", bf_names)
            self.assertNotIn("ntdll.dll!RtlUserThreadStart", md)
            self.assertNotIn("UnityPlayer.dll!UnityMain", md)
            self.assertNotIn("UnityPlayer.dll!MainMessageLoop", md)

            self.assertIn("SAWTOOTH_JITTER", md)
            self.assertIn("SAIN.Components.BotComponent:Update", md)
            self.assertIn("EFT.BotOwner:UpdateManual", md)
            self.assertIn("UnityPlayer.dll!Camera::Render", md)
            self.assertIn("Harmony Audit", md)
            self.assertIn("Shadows", md)

            # Verify CLI `sql` and standalone `telem.ps1` SQL & comma forwarding!
            self.assertEqual(cli_main(["report", str(cap_dir)]), 0)
            standalone_ps1 = MOD_ROOT / "telem.ps1"
            self.assertTrue(standalone_ps1.is_file(), f"Missing standalone launcher {standalone_ps1}")
            ps_res = subprocess.run(
                [
                    "pwsh", "-NoProfile", "-File", str(standalone_ps1),
                    "sql", str(cap_dir), "SELECT phase_idx, n FROM v_phase_summary WHERE phase_idx IN (0, 1) ORDER BY phase_idx;", "--json",
                ],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                timeout=20,
                check=False,
            )
            self.assertEqual(ps_res.returncode, 0, f"standalone telem.ps1 failed:\n{ps_res.stdout}\n{ps_res.stderr}")
            rows_ps = json.loads(ps_res.stdout)
            self.assertEqual(len(rows_ps), 2)
            self.assertEqual(rows_ps[0]["phase_idx"], 0)
            self.assertEqual(rows_ps[1]["phase_idx"], 1)

            # When running inside the multi-mod workspace, also verify workspace `scripts/telem.ps1` and `just telem`.
            if WORKSPACE_ROOT is not None and (WORKSPACE_ROOT / "scripts" / "telem.ps1").is_file():
                ws_ps1 = WORKSPACE_ROOT / "scripts" / "telem.ps1"
                ws_res = subprocess.run(
                    [
                        "pwsh", "-NoProfile", "-File", str(ws_ps1),
                        "sql", str(cap_dir), "SELECT COUNT(*) AS n FROM v_phase_summary;", "--json",
                    ],
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    timeout=20,
                    check=False,
                )
                self.assertEqual(ws_res.returncode, 0, f"workspace telem.ps1 failed:\n{ws_res.stdout}\n{ws_res.stderr}")
                self.assertEqual(json.loads(ws_res.stdout)[0]["n"], 5)

                just_comma = subprocess.run(
                    [
                        "just", "telem",
                        "sql", str(cap_dir), "SELECT phase_idx, n FROM v_phase_summary WHERE phase_idx IN (0, 1) ORDER BY phase_idx;", "--json",
                    ],
                    cwd=str(WORKSPACE_ROOT),
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    timeout=25,
                    check=False,
                )
                self.assertEqual(just_comma.returncode, 0, f"just telem comma sql failed:\n{just_comma.stdout}\n{just_comma.stderr}")
                rows_jc = json.loads(just_comma.stdout)
                self.assertEqual(len(rows_jc), 2)
                self.assertEqual(rows_jc[0]["phase_idx"], 0)
                self.assertEqual(rows_jc[1]["phase_idx"], 1)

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

    def test_raid_review_wal_safe_copy_and_modprofiler_v2(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_rr_") as tmp:
            spt_root = Path(tmp) / "SPT"
            rr_dir = spt_root / "SPT_Runtime" / "user" / "mods" / "RaidReview" / "data"
            rr_dir.mkdir(parents=True, exist_ok=True)
            db_path = rr_dir / "raid_review_mod.db"

            conn = sqlite3.connect(str(db_path))
            conn.execute("PRAGMA journal_mode=WAL;")
            # Raid id=1 has longer duration `time=900`, raid id=2 is newer with `time=120`.
            # Ordering by `id DESC` must pick raid id=2 (r2), NOT raid id=1!
            conn.execute("CREATE TABLE raid (id INTEGER PRIMARY KEY, raidId TEXT, location TEXT, time INTEGER);")
            conn.execute("CREATE TABLE kills (id INTEGER PRIMARY KEY, raidId TEXT, victim TEXT, time INTEGER);")
            conn.execute("CREATE TABLE airdrop_flight (id INTEGER PRIMARY KEY, raidId TEXT, startTime INTEGER);")
            conn.execute("CREATE TABLE orbit_bot_objective (id INTEGER PRIMARY KEY, raidId TEXT, bot TEXT, goal TEXT);")
            conn.execute("CREATE TABLE player_status (id INTEGER PRIMARY KEY, raidId TEXT, health REAL);")
            conn.execute("CREATE TABLE player (id INTEGER PRIMARY KEY, raidId TEXT, name TEXT);")
            conn.execute("INSERT INTO raid VALUES (1, 'r1', 'bigmap', 900);")
            conn.execute("INSERT INTO raid VALUES (2, 'r2', 'tarkovstreets', 120);")
            conn.execute("INSERT INTO kills VALUES (1, 'r2', 'Scav_01', 15);")
            conn.execute("INSERT INTO airdrop_flight VALUES (1, 'r2', 45);")
            conn.execute("INSERT INTO orbit_bot_objective VALUES (1, 'r2', 'Bot_01', 'Patrol');")
            conn.execute("INSERT INTO player_status VALUES (1, 'r2', 440.0);")
            conn.execute("INSERT INTO player VALUES (1, 'r2', 'DEV1');")
            conn.commit()

            try:
                logs_dir = Path(tmp) / "out_logs"
                logs_dir.mkdir(parents=True, exist_ok=True)
                res = harvest_raid_review(spt_root, logs_dir)
                self.assertTrue(res["found"])
                self.assertTrue(res["has_latest_raid"])
                self.assertEqual(res["table_counts"].get("kills"), 1)
                self.assertEqual(res["table_counts"].get("airdrop_flight"), 1)
                self.assertEqual(res["table_counts"].get("orbit_bot_objective"), 1)
                self.assertEqual(res["table_counts"].get("player_status"), 1)
                self.assertEqual(res["table_counts"].get("player"), 1)
                exported = json.loads((logs_dir / "raid_review.json").read_text(encoding="utf-8"))
                self.assertEqual(exported["latest_raid"]["raidId"], "r2")
                self.assertEqual(exported["latest_raid"]["location"], "tarkovstreets")
            finally:
                conn.close()

            # Verify ModProfiler v2 measurement.* + spikes extraction.
            mp_dir = spt_root / "BepInEx" / "plugins" / "maschine-ModProfiler" / "exports"
            mp_dir.mkdir(parents=True, exist_ok=True)
            (mp_dir / "session.meta.json").write_text(
                json.dumps({
                    "measurement": {
                        "avg_fps": 84.2,
                        "frames": 600,
                        "gc_collections_since_reset": 2,
                        "alloc_mb_s": 14.5,
                        "overhead_floor_us_per_call": 0.42,
                    },
                    "spikes": [{"frame": 10, "dt_ms": 48.0}, {"frame": 99, "dt_ms": 55.0}],
                }),
                encoding="utf-8",
            )
            mp_info = _harvest_modprofiler(spt_root, logs_dir)
            self.assertTrue(mp_info["found"])
            ms = mp_info["meta_summary"]
            self.assertEqual(ms["avg_fps"], 84.2)
            self.assertEqual(ms["frames"], 600)
            self.assertEqual(ms["gc_collections_since_reset"], 2)
            self.assertEqual(ms["alloc_mb_s"], 14.5)
            self.assertEqual(ms["overhead_floor_us_per_call"], 0.42)
            self.assertEqual(ms["spike_count"], 2)

            # Verify benign startup Mono line is NOT matched as an error.
            self.assertIsNone(_ERR_LINE_RE.search("[Info   :   BepInEx] Running under Unity 2022.3.43 (Mono)"))
            self.assertIsNotNone(_ERR_LINE_RE.search("[Error  : FooMod] NullReferenceException"))

    def test_zero_row_frames_csv_bundle_and_report(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_empty_") as tmp:
            cap_dir = Path(tmp) / "20261202-122000_menu_empty"
            cap_dir.mkdir(parents=True, exist_ok=True)
            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                csv.writer(fh, lineterminator="\n").writerow(FRAMES_HEADER)

            manifest = build_bundle(cap_dir, qpc_freq=10_000_000)
            self.assertEqual(manifest["measured_frames"], 0)
            self.assertTrue((cap_dir / "frames.parquet").is_file())
            self.assertTrue((cap_dir / "capture.duckdb").is_file())

            rep = generate_report(cap_dir, rebuild_bundle=False)
            self.assertTrue((cap_dir / "report.md").is_file())
            self.assertEqual(rep["data"]["overall"]["n"], 0)

    def test_etw_rawdata_dumper_cleanup_and_render_cswitch_fallback(self) -> None:
        # 1. Verify cswitch "Render" role fallback is preserved when no thread crosses gfx_hits threshold.
        roles = classify_thread_roles(
            tid_to_role={1001: "Main", 1002: "Render", 1003: "JobWorker"},
            thread_starts={
                1001: "EscapeFromTarkov.exe!WinMain",
                1002: "UnityPlayer.dll!Thread::RunThreadWrapper",
                1003: "nvwgf2umx.dll!OpenAdapter12",
            },
            tid_modules={
                1001: {"UnityPlayer.dll": 50},
                1002: {"UnityPlayer.dll": 30},  # 0% gfx_hits -> must keep cswitch Render fallback!
                1003: {"nvwgf2umx.dll": 20},    # Driver thread start -> stays Other!
            },
            tid_weights={1001: 50, 1002: 30, 1003: 20},
        )
        self.assertEqual(roles[1001], "Main")
        self.assertEqual(roles[1002], "Render")
        self.assertEqual(roles[1003], "Other")

        # 2. Verify process_etl deletes etw_dump.txt and skips `profile -detail` when dumper succeeds.
        with tempfile.TemporaryDirectory(prefix="odt_telem_etl_") as tmp:
            out_dir = Path(tmp)
            etl_path = out_dir / "trace.etl"
            etl_path.write_bytes(b"fake-etl")
            calls: list[list[str]] = []

            def fake_run_xperf(args: list[str], **_kwargs: object) -> subprocess.CompletedProcess[str]:
                calls.append(list(args))
                out_idx = args.index("-o") + 1
                out_file = Path(args[out_idx])
                if "cswitch" in args:
                    out_file.write_text(
                        "100000, EscapeFromTarkov.exe (4242), 1001\n"
                        "40000, EscapeFromTarkov.exe (4242), 1002\n",
                        encoding="utf-8",
                    )
                elif "dumper" in args:
                    self.assertIn("-add_rawdata", args)
                    self.assertIn("-provider", args)
                    self.assertIn("{ce1dbfb4-137e-4da6-87b0-3f59aa102cbc}", args)
                    out_file.write_text(
                        "# 2 # 0x000000746a528800 # 1000 # 0\n"
                        "SampledProfile, 1000, EscapeFromTarkov.exe (4242), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!core::hash_set<int, 5, foo>, 1, Unbatched\n",
                        encoding="utf-8",
                    )
                elif "stack" in args:
                    out_file.write_text("<html><body></body></html>", encoding="utf-8")
                return subprocess.CompletedProcess(args=["xperf.exe", "-quiet", *args], returncode=0, stdout="", stderr="")

            with mock.patch("telem.etw._run_xperf", side_effect=fake_run_xperf):
                res = process_etl(etl_path, out_dir, pid=4242, qpc_freq=10_000_000)

            self.assertTrue(res["ok"])
            self.assertEqual(res["sample_rows"], 1)
            self.assertFalse((out_dir / "etw_dump.txt").exists(), "Temporary etw_dump.txt must be deleted after parsing")
            self.assertFalse(any("profile" in c for c in calls), "profile -detail must NOT run when dumper succeeds")

    def test_presentmon_ms_qpc_timeinqpc_verdict_and_jitter_partition(self) -> None:
        qpc_freq = 10_000_000
        with tempfile.TemporaryDirectory(prefix="odt_telem_pm_") as tmp:
            tdir = Path(tmp)
            # 1. CPUStartQPCTime is in milliseconds -> must multiply by freq/1000 (NOT freq).
            raw_ms = tdir / "pm_ms.csv"
            raw_ms.write_text(
                "Application,CPUStartQPCTime,FrameTime,CPUBusy,CPUWait,GPUBusy,GPUWait,GPUTime,DisplayLatency,PresentMode,Dropped\n"
                "EscapeFromTarkov.exe,50000.0,12.5,10.0,2.5,6.0,0.5,6.5,16.0,Hardware: Independent Flip,0\n",
                encoding="utf-8",
            )
            norm_ms = tdir / "pm_ms_norm.csv"
            res_ms = normalize_presentmon_csv(raw_ms, norm_ms, qpc_freq=qpc_freq)
            self.assertTrue(res_ms["ok"])
            with norm_ms.open("r", encoding="utf-8") as fh:
                row = next(csv.DictReader(fh))
                self.assertEqual(int(row["cpu_start_qpc"]), 500_000_000)

            # 2. v1 TimeInQPC alias preserves raw QPC ticks directly.
            raw_v1 = tdir / "pm_v1.csv"
            raw_v1.write_text(
                "Application,TimeInQPC,MsBetweenPresents,Dropped\n"
                "EscapeFromTarkov.exe,500000015000,14.2,0\n",
                encoding="utf-8",
            )
            norm_v1 = tdir / "pm_v1_norm.csv"
            res_v1 = normalize_presentmon_csv(raw_v1, norm_v1, qpc_freq=qpc_freq)
            self.assertTrue(res_v1["ok"])
            with norm_v1.open("r", encoding="utf-8") as fh:
                row = next(csv.DictReader(fh))
                self.assertEqual(int(row["cpu_start_qpc"]), 500_000_015_000)

            # 3. _classify_verdict: unmatched PresentMon message & untruncated etw_role_totals.
            v_unmatched = _classify_verdict(
                {"p50_dt": 14.0, "p99_dt": 16.0, "gc_frames": 0, "p50_gpu_busy": None, "p50_cpu_busy": None},
                {},
                {"has_presentmon": True, "presentmon_matched_frames": 0},
            )
            self.assertIn("0 matched GPU frames", " ".join(v_unmatched["reasons"]))
            self.assertNotIn("PresentMon absent", " ".join(v_unmatched["reasons"]))

            v_untrunc = _classify_verdict(
                {"p50_dt": 14.0, "p99_dt": 16.0, "gc_frames": 0, "p50_gpu_busy": 6.0, "p50_cpu_busy": 13.0},
                # Top-20 truncated hotspots alone would show Main(100) > Render(50),
                # while true untruncated totals show Render(500) > Main(150)!
                {"Main": [{"samples": 100}], "Render": [{"samples": 50}]},
                {"has_presentmon": True},
                etw_role_totals={"Main": 150, "Render": 500},
            )
            self.assertEqual(v_untrunc["classification"], "CPU-Render")

            # 4. Overall mean_abs_jitter must partition by phase_idx (no cross-phase boundary jump!).
            cap_dir = tdir / "cap_jitter"
            cap_dir.mkdir(parents=True, exist_ok=True)
            rows = []
            q = 100_000_000_000
            for i in range(10):
                rows.append(_make_frame_row(qpc=q + i * 100_000, frame=i, time_s=i * 0.01, phase_idx=0, is_settle=0, dt_ms=10.0))
            for i in range(10):
                rows.append(_make_frame_row(qpc=q + (10 + i) * 100_000, frame=10 + i, time_s=(10 + i) * 0.01, phase_idx=1, is_settle=0, dt_ms=30.0))
            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerows(rows)
            rep = generate_report(cap_dir, rebuild_bundle=True)
            self.assertAlmostEqual(rep["data"]["overall"]["mean_abs_jitter"], 0.0, delta=1e-6)

    def test_domain_snapshot_edge_cases(self) -> None:
        # Shadows with 0 shadow casters preserves integer 0 (not None).
        s = _summarize_shadows({
            "sun": {"light": {"shadows": "None", "intensity": 0.0}},
            "quality": {"shadow_cascades": 0, "shadow_distance": 0.0},
            "shadow_caster_census": {"total_shadow_casters": 0, "by_layer": []},
        })
        self.assertEqual(s["sun_shadows"], "None")
        self.assertEqual(s["total_casters"], 0)

        # Bots when out of raid (no spawner dict) falls back to top-level ai_paused.
        b = _summarize_bots({"available": False, "ai_paused": True, "bots": []})
        self.assertTrue(b["ai_paused"])

        # Leaks prefers last_scan.tracked_total over cleared top-level tracked_count=0.
        lk = _summarize_leaks({"tracked_count": 0, "last_scan": {"tracked_total": 19, "surviving_total": 2, "leaks": []}})
        self.assertEqual(lk["tracked_count"], 19)
        self.assertEqual(lk["surviving_total"], 2)

    def test_cli_probe_callers_stdin_paths_and_watch_start_order(self) -> None:
        parser = build_parser()
        # Probe --callers default must be None (preserving physics_casts CaptureCallers=true).
        a_def = parser.parse_args(["probe", "physics_casts"])
        self.assertIsNone(a_def.callers)
        a_on = parser.parse_args(["probe", "bot_update", "--callers"])
        self.assertIs(a_on.callers, True)
        a_off = parser.parse_args(["probe", "physics_casts", "--no-callers"])
        self.assertIs(a_off.callers, False)

        # Missing local path must fail clearly instead of passing as preset name.
        with self.assertRaises(FileNotFoundError):
            _resolve_spec_body("./typo_missing.json", kind="benchmark", append_json_ext=True)
        # Bare preset name appends .json for bench, inline JSON parses cleanly.
        self.assertEqual(_resolve_spec_body("sun_shadows", kind="benchmark", append_json_ext=True), {"preset": "sun_shadows.json"})
        self.assertEqual(_resolve_spec_body('{"name":"inline"}', kind="benchmark", append_json_ext=True), {"name": "inline"})

        # Verify `--file -` stdin JSON works for action.
        posted: list[tuple[str, str, dict[str, object]]] = []

        class _StubClient:
            def post_action(self, domain: str, verb: str, body: dict[str, object] | None = None) -> dict[str, object]:
                posted.append((domain, verb, body or {}))
                return {"ok": True}

        with mock.patch("telem.cli.TelemetryClient", return_value=_StubClient()), mock.patch.object(
            sys, "stdin", io.StringIO('{"save":"streets_sun"}')
        ):
            rc = cli_main(["action", "raid", "pose", "--file", "-"])
        self.assertEqual(rc, 0)
        self.assertEqual(posted, [("raid", "pose", {"save": "streets_sun"})])

        # Verify watch.run_coordinated_capture starts PresentMon & WPR BEFORE capture_start,
        # collects snapshots AFTER capture_stop, passes status pid to process_etl, and cleans up on error!
        with tempfile.TemporaryDirectory(prefix="odt_telem_order_") as tmp:
            caps_root = Path(tmp) / "captures"
            cap_dir = caps_root / "20261202_test"
            order: list[str] = []
            seen_pid: list[int | None] = []
            seen_pm_pid: list[int | None] = []

            class _FakeClient:
                def get_status_envelope(self) -> dict[str, object]:
                    return {"ok": True, "qpc_freq": 10_000_000, "data": {"pid": 7777, "captures_dir": str(caps_root)}}

                def capture_start(self, tag: str = "capture", enable_player_loop: bool = True) -> dict[str, object]:
                    order.append("capture_start")
                    cap_dir.mkdir(parents=True, exist_ok=True)
                    return {"id": cap_dir.name, "directory": str(cap_dir)}

                def capture_stop(self) -> dict[str, object]:
                    order.append("capture_stop")
                    with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerow(_make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=-1, is_settle=0, dt_ms=10.0))
                    return {"frame_count": 1}

                def get_snapshot(self, domain: str) -> dict[str, object]:
                    order.append(f"snapshot:{domain}")
                    return {"sun": {"light": {"shadows": "Soft", "intensity": 1.0}}, "shadow_caster_census": {"total_shadow_casters": 0, "by_layer": []}}

            class _FakePm:
                def __init__(self) -> None:
                    self.stderr_log_path: Path | None = None
                    self._csv: Path | None = None

                def start(self, output_csv: Path, pid: int | None = None) -> dict[str, object]:
                    order.append("pm_start")
                    seen_pm_pid.append(pid)
                    self._csv = output_csv
                    self.stderr_log_path = output_csv.parent / "presentmon_stderr.log"
                    self.stderr_log_path.write_text("", encoding="utf-8")
                    output_csv.write_text("Application,CPUStartQPC,FrameTime,Dropped\nEscapeFromTarkov.exe,10000000000,10.0,0\n", encoding="utf-8")
                    return {"ok": True, "started": True, "warning": None}

                def stop(self) -> dict[str, object]:
                    order.append("pm_stop")
                    return {"ok": True, "stopped": True, "warning": None}

            def _fake_start_wpr(**_kw: object) -> dict[str, object]:
                order.append("wpr_start")
                return {"ok": True, "started": True, "warning": None}

            def _fake_stop_wpr(etl_path: Path, **_kw: object) -> dict[str, object]:
                order.append("wpr_stop")
                etl_path.write_bytes(b"etl")
                return {"ok": True, "etl_path": str(etl_path), "warning": None}

            def _fake_process_etl(etl_path: Path, out_dir: Path, **kw: object) -> dict[str, object]:
                order.append("process_etl")
                seen_pid.append(kw.get("pid"))  # type: ignore[arg-type]
                return {"ok": True, "sample_rows": 0, "jit": {"found": 0, "requested": 0}, "warnings": []}

            fake_clock = [0.0]

            def _fast_monotonic() -> float:
                fake_clock[0] += 1.0
                return fake_clock[0]

            with (
                mock.patch("telem.watch.PresentMonSession", _FakePm),
                mock.patch("telem.watch.start_wpr", side_effect=_fake_start_wpr),
                mock.patch("telem.watch.stop_wpr", side_effect=_fake_stop_wpr),
                mock.patch("telem.watch.process_etl", side_effect=_fake_process_etl),
                mock.patch("telem.watch.time.monotonic", side_effect=_fast_monotonic),
                mock.patch("telem.watch.time.sleep", return_value=None),
            ):
                run_coordinated_capture(
                    _FakeClient(),  # type: ignore[arg-type]
                    duration=1.0,
                    enable_etw=True,
                    enable_presentmon=True,
                    enable_harvest=False,
                    snapshots=("shadows",),
                    stop_event=None,
                    log=lambda _m: None,
                )

            self.assertEqual(
                order,
                ["pm_start", "wpr_start", "capture_start", "capture_stop", "pm_stop", "wpr_stop", "snapshot:shadows", "process_etl"],
            )
            self.assertEqual(seen_pid, [7777])
            self.assertEqual(seen_pm_pid, [7777])
            self.assertTrue((cap_dir / "presentmon.csv").is_file())
            self.assertTrue((cap_dir / "trace.etl").is_file())
            # Staging folder must be cleaned up after move.
            self.assertEqual(list(caps_root.glob("_staging_*")), [])

            # Verify stop_event.set() skips heavy xperf/harvest post-processing so Ctrl+C exits promptly.
            order.clear()
            stop_ev = threading.Event()
            stop_ev.set()
            harvest_called: list[bool] = []
            with (
                mock.patch("telem.watch.PresentMonSession", _FakePm),
                mock.patch("telem.watch.start_wpr", side_effect=_fake_start_wpr),
                mock.patch("telem.watch.stop_wpr", side_effect=_fake_stop_wpr),
                mock.patch("telem.watch.process_etl", side_effect=_fake_process_etl),
                mock.patch("telem.watch.harvest_all", side_effect=lambda *_a, **_kw: harvest_called.append(True)),
            ):
                stop_res = run_coordinated_capture(
                    _FakeClient(),  # type: ignore[arg-type]
                    duration=1.0,
                    enable_etw=True,
                    enable_presentmon=True,
                    enable_harvest=True,
                    snapshots=("shadows",),
                    stop_event=stop_ev,
                    log=lambda _m: None,
                )
            self.assertNotIn("process_etl", order)
            self.assertEqual(harvest_called, [])
            self.assertTrue(any("skipped xperf" in w.lower() for w in stop_res["warnings"]))

            # Verify cleanup runs if capture_start fails!
            cleanup_events: list[str] = []

            class _FailStartClient(_FakeClient):
                def capture_start(self, tag: str = "capture", enable_player_loop: bool = True) -> dict[str, object]:
                    raise RuntimeError("boom")

            class _TrackPm(_FakePm):
                def stop(self) -> dict[str, object]:
                    cleanup_events.append("pm_stop")
                    return {"ok": True, "stopped": True, "warning": None}

            with (
                mock.patch("telem.watch.PresentMonSession", _TrackPm),
                mock.patch("telem.watch.start_wpr", return_value={"ok": True, "started": True, "warning": None}),
                mock.patch("telem.watch.cancel_wpr", side_effect=lambda: cleanup_events.append("wpr_cancel")),
            ):
                with self.assertRaises(RuntimeError):
                    run_coordinated_capture(
                        _FailStartClient(),  # type: ignore[arg-type]
                        duration=1.0,
                        enable_etw=True,
                        enable_presentmon=True,
                        enable_harvest=False,
                        log=lambda _m: None,
                    )
            self.assertEqual(cleanup_events, ["wpr_cancel", "pm_stop"])
            self.assertEqual(list(caps_root.glob("_staging_*")), [])

    def test_cli_pre_start_delay_defaults_validation_and_ordering(self) -> None:
        parser = build_parser()
        # capture, bench, and probe all default to 3.0s pre-start Alt-Tab delay and accept 0 / custom values.
        self.assertEqual(parser.parse_args(["capture"]).delay, 3.0)
        self.assertEqual(parser.parse_args(["bench", "sun_shadows"]).delay, 3.0)
        self.assertEqual(parser.parse_args(["probe", "physics_casts"]).delay, 3.0)
        self.assertEqual(parser.parse_args(["capture", "--delay", "0"]).delay, 0.0)
        self.assertEqual(parser.parse_args(["bench", "sun_shadows", "--delay", "5.5"]).delay, 5.5)
        self.assertEqual(parser.parse_args(["probe", "physics_casts", "--delay", "0"]).delay, 0.0)

        with self.assertRaises(SystemExit):
            parser.parse_args(["bench", "sun_shadows", "--delay", "-1"])
        with self.assertRaises(SystemExit):
            parser.parse_args(["capture", "--delay", "nan"])

        # Bad bench preset path must fail immediately WITHOUT sleeping.
        with mock.patch("telem.cli.wait_pre_start_delay") as mock_wait:
            rc = cli_main(["bench", "./does_not_exist_preset.json", "--delay", "3"])
        self.assertEqual(rc, 1)
        mock_wait.assert_not_called()

        # Verify bench delay runs AFTER get_status_envelope and BEFORE PresentMon / WPR / bench_run.
        with tempfile.TemporaryDirectory(prefix="odt_telem_delay_") as tmp:
            caps_root = Path(tmp) / "captures"
            cap_dir = caps_root / "20261203_bench_delay"
            order: list[str] = []

            class _FakeBenchClient:
                def get_status_envelope(self) -> dict[str, object]:
                    order.append("get_status_envelope")
                    return {"ok": True, "qpc_freq": 10_000_000, "data": {"pid": 4242, "captures_dir": str(caps_root)}}

                def bench_run(self, spec: dict[str, object]) -> dict[str, object]:
                    order.append("bench_run")
                    cap_dir.mkdir(parents=True, exist_ok=True)
                    with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerow(_make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=0, is_settle=0, dt_ms=10.0))
                    return {"capture_dir": str(cap_dir), "total_phases": 1, "estimated_sec": 1.0}

                def bench_status(self) -> dict[str, object]:
                    return {"running": False, "last_result": {"status": "completed", "frames": 1, "phases_completed": 1}}

            class _FakePm:
                def __init__(self) -> None:
                    self.stderr_log_path = None

                def start(self, output_csv: Path, pid: int | None = None) -> dict[str, object]:
                    order.append(f"pm_start:{pid}")
                    output_csv.write_text("Application,CPUStartQPC,FrameTime,Dropped\n", encoding="utf-8")
                    return {"ok": True, "started": True, "warning": None}

                def stop(self) -> dict[str, object]:
                    return {"ok": True, "stopped": True, "warning": None}

            def _fake_delay(delay_sec: float, *, label: str = "telem", **_kw: object) -> bool:
                order.append(f"delay:{label}:{delay_sec:g}")
                return True

            with (
                mock.patch("telem.cli.TelemetryClient", return_value=_FakeBenchClient()),
                mock.patch("telem.cli.PresentMonSession", _FakePm),
                mock.patch("telem.cli.start_wpr", side_effect=lambda **_kw: (order.append("wpr_start"), {"ok": True, "started": True, "warning": None})[1]),
                mock.patch("telem.cli.stop_wpr", return_value={"ok": False, "warning": None}),
                mock.patch("telem.cli.wait_pre_start_delay", side_effect=_fake_delay),
                mock.patch("telem.cli.check_target_foreground", return_value=None),
                mock.patch("telem.cli._maybe_beep") as mock_beep,
            ):
                rc = cli_main(["bench", "sun_shadows", "--etw", "--presentmon", "--no-harvest", "--delay", "3"])
            self.assertEqual(rc, 0)
            self.assertEqual(order, ["get_status_envelope", "delay:bench:3", "pm_start:4242", "wpr_start", "bench_run"])
            mock_beep.assert_called_once_with(True)

        # Verify probe delay runs AFTER get_status and BEFORE probe_run, and --delay 0 skips both get_status and wait.
        probe_order: list[str] = []

        class _FakeProbeClient:
            def get_status(self) -> dict[str, object]:
                probe_order.append("get_status")
                return {"ok": True, "pid": 4242}

            def probe_run(self, *_a: object, **_kw: object) -> dict[str, object]:
                probe_order.append("probe_run")
                return {"name": "physics_casts", "patched": 1, "duration_sec": 1.0, "warnings": []}

            def probe_status(self) -> dict[str, object]:
                return {"running": False, "last_result": {"name": "physics_casts", "frames": 10, "elapsed_sec": 1.0, "methods": []}}

        with (
            mock.patch("telem.cli.TelemetryClient", return_value=_FakeProbeClient()),
            mock.patch("telem.cli.wait_pre_start_delay", side_effect=lambda d, *, label="probe", **_kw: (probe_order.append(f"delay:{label}:{d:g}"), True)[1]),
            mock.patch("telem.cli.check_target_foreground", return_value=None),
            mock.patch("telem.cli._maybe_beep") as mock_probe_beep,
        ):
            self.assertEqual(cli_main(["probe", "physics_casts", "--delay", "3"]), 0)
        self.assertEqual(probe_order, ["get_status", "delay:probe:3", "probe_run"])
        mock_probe_beep.assert_called_once_with(True)

        probe_order.clear()
        with (
            mock.patch("telem.cli.TelemetryClient", return_value=_FakeProbeClient()),
            mock.patch("telem.cli.wait_pre_start_delay") as mock_wait_zero,
            mock.patch("telem.cli._maybe_beep") as mock_probe_nobeep,
        ):
            self.assertEqual(cli_main(["probe", "physics_casts", "--delay", "0", "--no-beep"]), 0)
        mock_wait_zero.assert_not_called()
        mock_probe_nobeep.assert_called_once_with(False)
        self.assertEqual(probe_order, ["probe_run"])

        # Verify capture forwards pre_start_delay AFTER get_status_envelope and BEFORE pm_start/wpr_start/capture_start.
        with tempfile.TemporaryDirectory(prefix="odt_telem_cap_delay_") as tmp:
            caps_root = Path(tmp) / "captures"
            cap_dir = caps_root / "20261203_cap_delay"
            cap_order: list[str] = []

            class _FakeCapClient:
                def get_status_envelope(self) -> dict[str, object]:
                    cap_order.append("get_status_envelope")
                    return {"ok": True, "qpc_freq": 10_000_000, "data": {"pid": 7777, "captures_dir": str(caps_root)}}

                def capture_start(self, **_kw: object) -> dict[str, object]:
                    cap_order.append("capture_start")
                    cap_dir.mkdir(parents=True, exist_ok=True)
                    return {"id": cap_dir.name, "directory": str(cap_dir)}

                def capture_stop(self) -> dict[str, object]:
                    with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerow(_make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=-1, is_settle=0, dt_ms=10.0))
                    return {"frame_count": 1}

            stop_ev = threading.Event()
            stop_ev.set()
            with (
                mock.patch("telem.watch.wait_pre_start_delay", side_effect=lambda d, **_kw: (cap_order.append(f"delay:{d:g}"), True)[1]),
                mock.patch("telem.watch.check_target_foreground", return_value=None),
                mock.patch("telem.watch.start_wpr", side_effect=lambda **_kw: (cap_order.append("wpr_start"), {"ok": False, "started": False, "warning": None})[1]),
            ):
                run_coordinated_capture(
                    _FakeCapClient(),  # type: ignore[arg-type]
                    duration=1.0,
                    pre_start_delay=3.0,
                    enable_etw=True,
                    enable_presentmon=False,
                    enable_harvest=False,
                    stop_event=stop_ev,
                    log=lambda _m: None,
                )
            self.assertEqual(cap_order, ["get_status_envelope", "delay:3", "wpr_start", "capture_start"])

    def test_legacy_56col_bursts_drift_clouds_caves_scoped_split_latest_and_compare(self) -> None:
        qpc_freq = 10_000_000
        base_qpc = 600_000_000_000

        with tempfile.TemporaryDirectory(prefix="odt_telem_v2_") as tmp:
            caps_root = Path(tmp) / "captures"
            cap_a = caps_root / "20261203-010000_tarkovstreets_bench_drift"
            cap_b = caps_root / "20261203-020000_tarkovstreets_replay_scoped"
            cap_a.mkdir(parents=True, exist_ok=True)
            cap_b.mkdir(parents=True, exist_ok=True)

            # 1. Legacy 56-column frames.csv + drifting Base_0/Base_1/Base_2 + sun-dead clouds (0.405) + ETW bursts + NativeCave/DynamicCode!
            phases = [
                (0, "Base_0", True, 10.4),
                (1, "ExtCascades_2", False, 10.6),
                (2, "Base_1", True, 9.3),
                (3, "ExtClutter_Off", False, 9.6),
                (4, "Base_2", True, 11.8),
            ]
            rows_56: list[list[object]] = []
            exec_phases: list[dict[str, object]] = []
            cur_qpc = base_qpc
            fno = 1
            t_s = 0.0
            for pidx, pname, is_b, dt in phases:
                ms = cur_qpc
                for i in range(30):
                    row57 = _make_frame_row(
                        qpc=cur_qpc, frame=fno, time_s=t_s, phase_idx=pidx, is_settle=0, dt_ms=dt,
                        clouds=0.405, shadow_casters=0, is_scoped=1, optic_cull_ms=1.1, optic_draw_ms=1.3,
                    )
                    rows_56.append(row57[:56])  # Legacy 56 columns!
                    cur_qpc += int(dt * qpc_freq / 1000.0)
                    t_s += dt / 1000.0
                    fno += 1
                me = cur_qpc - 1
                exec_phases.append({
                    "Index": pidx, "Name": pname, "IsBaseline": is_b,
                    "SettleStartQpc": ms, "MeasureStartQpc": ms, "MeasureEndQpc": me,
                    "Mutations": [] if is_b else [{"target": "unity:QualitySettings.shadowCascades", "value": 2}],
                })
            with (cap_a / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER_LEGACY_56)
                w.writerows(rows_56)
            phases_obj = {"experiment": {"name": "derp_scoped"}, "aborted": False, "phases": exec_phases}
            (cap_a / "phases.json").write_text(json.dumps(phases_obj, indent=2), encoding="utf-8")

            # Synthetic sym_prof with: LzmaDec burst in Base_0 (90 samples), PhysX burst in Base_2 (70 samples),
            # Smoothie NativeCave address, RWX DynamicCode address, and truly unknown non-PE address!
            p0_q = (exec_phases[0]["MeasureStartQpc"] + exec_phases[0]["MeasureEndQpc"]) // 2
            p4_q = (exec_phases[4]["MeasureStartQpc"] + exec_phases[4]["MeasureEndQpc"]) // 2
            sym_lines = ["BeginHeader", "EndHeader"]
            for i in range(90):
                q = p0_q + i * 5
                sym_lines.append(f"# 3 # 0x{q:016x} # {1000 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {1000 + i}, EscapeFromTarkov.exe (4242), 2002, 0x00007ffe44201000, 3, UnityPlayer.dll!JobWorker, UnityPlayer.dll!LzmaDec_DecodeReal_3, 1, Unbatched"
                )
            for i in range(70):
                q = p4_q + i * 5
                sym_lines.append(f"# 1 # 0x{q:016x} # {2000 + i} # 0")
                sym_lines.append(
                    f"SampledProfile, {2000 + i}, EscapeFromTarkov.exe (4242), 2001, 0x00007ffe44202000, 1, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!physx::Gu::distancePointTriangleSquared, 1, Unbatched"
                )
            for idx_addr, addr in enumerate(("0x0000000485810129", "0x0000000485820040", "0x0000000485830080")):
                for j in range(15):
                    q = p0_q + 2000 + idx_addr * 500 + j * 5
                    sym_lines.append(f"# 1 # 0x{q:016x} # {3000 + idx_addr * 100 + j} # 0")
                    sym_lines.append(
                        f"SampledProfile, {3000 + idx_addr * 100 + j}, EscapeFromTarkov.exe (4242), 2001, {addr}, 1, EscapeFromTarkov.exe!WinMain, !{addr}, 1, Unbatched"
                    )
            sym_path = cap_a / "sym_prof.txt"
            sym_path.write_text("\n".join(sym_lines) + "\n", encoding="utf-8")

            cave_client = _MockJitClient({
                "0x0000000485810129": "NativeCave!Smoothie.EnginePatch:LodLoop (LOD loop)",
                "0x0000000485820040": "DynamicCode!RWX_0x485820000+0x40",
                # 0x0000000485830080 returns "?" -> must become DynamicCode (NOT MonoJIT)!
            })
            process_sym_prof(sym_path, cap_a, client=cave_client, pid=4242, phases=phases_obj, qpc_freq=qpc_freq)

            rep_a = generate_report(cap_a, rebuild_bundle=True)
            data_a = rep_a["data"]
            md_a = rep_a["markdown"]

            # Verify legacy 56-col frames got default distant_shadow_rem = -1!
            ds_rem = query_duckdb_json(cap_a / "capture.duckdb", "SELECT MIN(distant_shadow_rem) AS m FROM frames;")[0]["m"]
            self.assertEqual(ds_rem, -1)

            # Verify NativeCave + DynamicCode classification (none falsely marked MonoJIT!).
            etw_rows = query_duckdb_json(cap_a / "capture.duckdb", "SELECT module, symbol, is_jit FROM v_etw_hotspots WHERE module IN ('NativeCave','DynamicCode','MonoJIT');")
            mods_by_sym = {r["symbol"]: (r["module"], r["is_jit"]) for r in etw_rows}
            self.assertEqual(mods_by_sym.get("Smoothie.EnginePatch:LodLoop (LOD loop)"), ("NativeCave", 0))
            self.assertEqual(mods_by_sym.get("RWX_0x485820000+0x40"), ("DynamicCode", 0))
            self.assertEqual(mods_by_sym.get("0x0000000485830080"), ("DynamicCode", 0))

            # Verify baseline drift + transient burst + sun-dead clouds confounds all fired!
            self.assertTrue(data_a["confounds"]["baseline_drift_warn"])
            self.assertTrue(data_a["confounds"]["engine_burst_warn"])
            self.assertTrue(data_a["confounds"]["sun_shadows_inactive_warn"])
            self.assertIn("Flanking-Baseline Stability", md_a)
            self.assertIn("Transient Engine Bursts", md_a)
            self.assertIn("LzmaDec_DecodeReal_3", md_a)
            self.assertIn("distancePointTriangleSquared", md_a)
            self.assertIn("BASELINE_DRIFT", md_a)
            self.assertIn("ENGINE_BURST", md_a)
            self.assertIn("Per-Phase Summary", md_a)
            self.assertIn("ΔOptic", md_a)

            # 2. Mixed scoped/unscoped F10 replay capture -> automatic Scoped vs. Unscoped Split!
            rows_b: list[list[object]] = []
            cur_qpc = base_qpc
            t_s = 0.0
            for i in range(60):
                scoped = 1 if i >= 30 else 0
                dt = 8.2 if scoped else 5.5
                if i == 30:
                    dt = 10.5  # ADS transition frame
                rows_b.append(
                    _make_frame_row(
                        qpc=cur_qpc, frame=i + 1, time_s=t_s, phase_idx=-1, is_settle=0, dt_ms=dt,
                        is_scoped=scoped, optic_cull_ms=0.95 if scoped else 0.0, optic_draw_ms=1.15 if scoped else 0.0,
                        draw_calls=6200 if scoped else 3600,
                    )
                )
                cur_qpc += int(dt * qpc_freq / 1000.0)
                t_s += dt / 1000.0
            with (cap_b / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerows(rows_b)

            rep_b = generate_report(cap_b, rebuild_bundle=True)
            sp = rep_b["data"]["scoped_split"]
            self.assertIsNotNone(sp)
            self.assertEqual(sp["transitions_0_to_1"], 1)
            self.assertAlmostEqual(sp["transition_max_ms"], 10.5, delta=0.05)
            self.assertIn("Scoped vs. Unscoped Split", rep_b["markdown"])

            # 3. Verify `latest` / `latest~1` capture alias + `compare` CLI + foreground-window warning!
            self.assertEqual(_resolve_capture_dir("latest", caps_root), cap_b.resolve())
            self.assertEqual(_resolve_capture_dir("latest~1", caps_root), cap_a.resolve())
            cmp_res = compare_captures(cap_a, cap_b, phases_a=[2], top_n=5)
            self.assertIn("ODT-Telemetry Compare", cmp_res["markdown"])
            self.assertEqual(cmp_res["capture_a"]["n"], 30)
            self.assertEqual(cmp_res["capture_b"]["n"], 60)
            self.assertEqual(cli_main(["--captures-dir", str(caps_root), "compare", "latest~1", "latest", "--phases-a", "2"]), 0)

            with mock.patch("telem.watch.get_foreground_pid", return_value=9999):
                fg_msg = check_target_foreground(4242, label="bench", log=lambda _m: None)
            self.assertIsNotNone(fg_msg)
            self.assertIn("NOT the foreground window", fg_msg or "")

            # 4. Verify `smoke` CLI defaults and heap slope math!
            p = build_parser()
            a_smk = p.parse_args(["smoke"])
            self.assertEqual(a_smk.location, "tarkovstreets")
            self.assertEqual(a_smk.duration, 600.0)
            self.assertEqual(a_smk.delay, 3.0)
            self.assertTrue(a_smk.beep)
            slope = compute_heap_slope_mb_per_sec([
                {"in_raid": True, "elapsed_s": 0.0, "mono_heap_mb": 2000.0},
                {"in_raid": True, "elapsed_s": 100.0, "mono_heap_mb": 2460.0},
                {"in_raid": True, "elapsed_s": 200.0, "mono_heap_mb": 2920.0},
            ])
            self.assertIsNotNone(slope)
            assert slope is not None
            self.assertAlmostEqual(slope["slope_mb_per_sec"], 4.6, delta=0.01)

    def test_smoke_suite_stages_stall_survival_and_leak_preservation(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_smoke_") as tmp:
            caps_root = Path(tmp) / "captures"
            spt_root = Path(tmp) / "SPT"
            caps_root.mkdir(parents=True, exist_ok=True)
            spt_root.mkdir(parents=True, exist_ok=True)

            events_log: list[str] = []
            leak_calls: list[dict[str, str] | None] = []

            class _FakeSmokeClient:
                def __init__(self) -> None:
                    self.in_raid = False
                    self.screen = "MainMenu"
                    self.load_polls = 0
                    self.cap_seq = 0
                    self.last_cap_dir: Path | None = None
                    self.heap_mb = 2000.0
                    self.gen0 = 100

                def _write_minimal_frames(self, cap_dir: Path) -> None:
                    cap_dir.mkdir(parents=True, exist_ok=True)
                    with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerow(_make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=-1, is_settle=0, dt_ms=10.0))

                def get_status_envelope(self) -> dict[str, object]:
                    return {
                        "ok": True,
                        "qpc_freq": 10_000_000,
                        "data": {"pid": 4242, "in_raid": self.in_raid, "screen": self.screen, "captures_dir": str(caps_root)},
                    }

                def get_status(self) -> dict[str, object]:
                    if self.screen == "Loading":
                        self.load_polls += 1
                        if self.load_polls == 1:
                            raise TelemetryClientError("MainThreadQueue timeout during scene load")
                        self.in_raid = True
                        self.screen = "BattleUi"
                    self.heap_mb += 5.0
                    self.gen0 += 1
                    return {
                        "pid": 4242,
                        "in_raid": self.in_raid,
                        "screen": self.screen,
                        "map": "tarkovstreets" if self.in_raid else "CommonUIScene",
                        "frame": 1000 + self.gen0,
                        "perf": {"fps": 90.0, "p50_ms": 11.1, "p95_ms": 14.0},
                        "gc": {"mode": "Enabled", "gen0_count": self.gen0, "mono_heap_mb": self.heap_mb},
                        "bots": {"alive": 12 if self.in_raid else 0, "active": 8, "combat": 2, "visible": 1, "loading": 0, "ragdolls": 1, "animators": 12},
                        "environment": {"clouds": -0.5, "sun_shadows_mode": 2},
                    }

                def capture_start(self, tag: str = "capture", enable_player_loop: bool = True) -> dict[str, object]:
                    self.cap_seq += 1
                    d = caps_root / f"20261203-12000{self.cap_seq}_{tag}"
                    d.mkdir(parents=True, exist_ok=True)
                    self.last_cap_dir = d
                    events_log.append(f"capture_start:{tag}")
                    return {"id": d.name, "directory": str(d)}

                def capture_stop(self) -> dict[str, object]:
                    assert self.last_cap_dir is not None
                    self._write_minimal_frames(self.last_cap_dir)
                    events_log.append(f"capture_stop:{self.last_cap_dir.name}")
                    return {"frame_count": 1}

                def post_action(self, domain: str, verb: str, body: dict[str, object] | None = None) -> dict[str, object]:
                    events_log.append(f"action:{domain}/{verb}")
                    if domain == "menu" and verb == "start_raid":
                        self.screen = "Loading"
                        return {"started": True}
                    if domain == "menu" and verb == "leave_raid":
                        self.in_raid = False
                        self.screen = "SessionResult"
                        return {"leaving": True}
                    return {"ok": True}

                def get_snapshot(self, domain: str, params: dict[str, str] | None = None) -> dict[str, object]:
                    if domain == "leaks":
                        leak_calls.append(dict(params) if params else None)
                        if self.in_raid:
                            return {"in_raid": True, "tracked_count": 14, "pending_post_raid_scan": False, "last_scan": None}
                        return {
                            "in_raid": False,
                            "tracked_count": 0,
                            "pending_post_raid_scan": False,
                            "last_scan": {
                                "reason": "post_raid_auto",
                                "tracked_total": 42,
                                "surviving_total": 1,
                                "plugins_scanned": 120,
                                "leaks": [{"plugin_assembly": "LeakMod", "type": "LeakMod.Cache", "field": "_last", "hit_count": 1}],
                                "resource_deltas": {"render_textures": 0, "textures_2d": 2, "materials": 1, "meshes": 0, "audio_clips": 0},
                            },
                        }
                    if domain == "ui":
                        return {
                            "last_capture": {
                                "rect_transform_setters": {"per_frame": 12.5, "redundant_pct": 80.0},
                                "ui_rebuild_hooks": {"per_frame": 2.0, "mark_layout_for_rebuild": 10},
                            }
                        }
                    if domain == "errors":
                        return {"distinct_error_keys": 0, "total_errors": 0, "gc_mode_flip_count": 0}
                    if domain == "harmony":
                        return {"collisions": [], "gshared_hazards": []}
                    return {}

                def bench_run(self, preset: str) -> dict[str, object]:
                    self.cap_seq += 1
                    d = caps_root / f"20261203-12000{self.cap_seq}_bench_{preset}"
                    self._write_minimal_frames(d)
                    events_log.append(f"bench_run:{preset}")
                    return {"capture_dir": str(d), "total_phases": 1, "estimated_sec": 1.0}

                def bench_status(self) -> dict[str, object]:
                    return {"running": False}

                def probe_run(self, preset: str, **_kw: object) -> dict[str, object]:
                    events_log.append(f"probe_run:{preset}")
                    return {"name": preset}

                def probe_status(self) -> dict[str, object]:
                    return {
                        "running": False,
                        "last_result": {"frames": 60, "methods": [{"label": "BotOwner.UpdateManual", "inclusive_ms_per_frame": 1.25, "calls_per_frame": 12.0}]},
                    }

            def _fake_coord(client_obj: object, *, tag: str = "capture", **_kw: object) -> dict[str, object]:
                events_log.append(f"coord:{tag}")
                d = caps_root / f"20261203-120099_{tag}"
                d.mkdir(parents=True, exist_ok=True)
                return {"capture_dir": str(d), "report_md": str(d / "report.md")}

            fake_clock = [0.0]

            def _fake_sleep(sec: float) -> None:
                fake_clock[0] += max(0.5, float(sec))

            def _fake_monotonic() -> float:
                fake_clock[0] += 0.25
                return fake_clock[0]

            client = _FakeSmokeClient()
            with (
                mock.patch("telem.smoke.run_coordinated_capture", side_effect=_fake_coord),
                mock.patch("telem.smoke.time.sleep", side_effect=_fake_sleep),
                mock.patch("telem.smoke.time.monotonic", side_effect=_fake_monotonic),
                mock.patch("telem.smoke.harvest_all", return_value={"ok": True}),
            ):
                # Use short duration_sec=0.05 so Stage 3 warmup & Stage 4 loop complete immediately.
                res = run_smoke_suite(
                    client,  # type: ignore[arg-type]
                    location="tarkovstreets",
                    duration_sec=10.0,
                    pre_start_delay=0.0,
                    enable_etw=False,
                    enable_presentmon=False,
                    captures_dir=caps_root,
                    spt_root=spt_root,
                    log=lambda _m: None,
                )

            # Stage 1 ETW capture must finish BEFORE ui/capture attaches Harmony hooks.
            self.assertLess(events_log.index("coord:smoke10m_01_menu_ui"), events_log.index("action:ui/capture"))
            # Stage 2 survived the simulated main-thread load stall!
            self.assertTrue(res["stages"]["raid_load"]["completed"])
            self.assertIn("max_stall_s", res["stages"]["raid_unload"])
            self.assertGreaterEqual(res["stages"]["raid_unload"]["max_stall_s"], 0.0)
            # Stage 5 preserved post_raid_auto WITHOUT calling ?now=true!
            self.assertEqual(res["post_raid"]["leaks"]["reason"], "post_raid_auto")
            self.assertEqual(res["post_raid"]["leaks"]["tracked_total"], 42)
            self.assertFalse(any(p and p.get("now") == "true" for p in leak_calls))
            self.assertTrue(any(p and p.get("resources") == "true" for p in leak_calls))

            md = (Path(res["smoke_dir"]) / "smoke_summary.md").read_text(encoding="utf-8")
            self.assertIn("post_raid_auto", md)
            self.assertIn("LeakMod:LeakMod.Cache._last", md)
            self.assertIn("Tex2D `+2`", md)

    def test_doctor_command_json_output(self) -> None:
        buf = io.StringIO()
        with mock.patch("sys.stdout", buf):
            rc = cli_main(["--port", "1", "doctor", "--json"])
        self.assertIn(rc, (0, 1))
        data = json.loads(buf.getvalue())
        self.assertIn("version", data)
        self.assertIn("tools", data)
        self.assertIn("duckdb", data["tools"])
        self.assertTrue(data["wprp"]["exists"])
        self.assertIn("control_plane", data)
        self.assertFalse(data["control_plane"]["reachable"])

    def test_alloc_command_formats_report_and_writes_json(self) -> None:
        fake_result = {
            "elapsed_sec": 5.0,
            "frames": 500,
            "fps": 100.0,
            "map": "TarkovStreets",
            "bots_alive": 1,
            "total_bytes": 23_068_672,
            "total_mb": 22.0,
            "mb_per_s": 4.4,
            "total_count": 120_000,
            "count_per_s": 24_000.0,
            "main_bytes": 12_582_912,
            "main_mb_per_s": 2.4,
            "main_count": 70_000,
            "bg_bytes": 10_485_760,
            "bg_mb_per_s": 2.0,
            "bg_count": 50_000,
            "mono_used_start_mb": 4000.0,
            "mono_used_end_mb": 4022.5,
            "mono_used_delta_mb": 22.5,
            "mono_used_delta_mb_per_s": 4.5,
            "gc_gen0_delta": 0,
            "gc_mode_start": "Disabled",
            "by_owner_assembly": [
                {"assembly": "Assembly-CSharp", "est_mb_per_s": 2.4, "main_mb_per_s": 2.4, "bg_mb_per_s": 0.0, "pct": 54.5, "samples": 3000},
                {"assembly": "Satellite.Client", "est_mb_per_s": 2.0, "main_mb_per_s": 0.0, "bg_mb_per_s": 2.0, "pct": 45.5, "samples": 2500},
            ],
            "top_types": [
                {"type": "System.String", "assembly": "mscorlib", "mb_per_s": 2.1, "pct": 47.7, "count_per_s": 18000.0, "avg_bytes": 122.0, "max_bytes": 4096, "main_mb_per_s": 0.5, "bg_mb_per_s": 1.6},
            ],
            "top_stacks": [
                {"type": "System.String", "owner_assembly": "Satellite.Client", "owner_method": "Satellite.Relay:Pump", "is_main": False, "est_mb_per_s": 1.9, "pct": 43.2, "samples": 2100, "frames": ["[Satellite.Client] Satellite.Relay:Pump"]},
            ],
        }
        with tempfile.TemporaryDirectory() as td:
            out_json = Path(td) / "alloc.json"
            buf = io.StringIO()
            with (
                mock.patch.object(TelemetryClient, "alloc_run", return_value={"started": True, "duration_sec": 5.0, "main_tid": 1234}) as m_run,
                mock.patch.object(TelemetryClient, "alloc_status", return_value={"running": False, "last_result": fake_result}),
                mock.patch("sys.stdout", buf),
            ):
                rc = cli_main(["alloc", "--duration", "5", "--delay", "0", "--no-beep", "--out", str(out_json)])
            self.assertEqual(rc, 0)
            m_run.assert_called_once()
            self.assertTrue(out_json.is_file())
            saved = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertAlmostEqual(saved["mb_per_s"], 4.4)
            text = buf.getvalue()
            self.assertIn("Satellite.Client", text)
            self.assertIn("System.String", text)
            self.assertIn("Satellite.Relay:Pump", text)

    def test_watch_server_health_endpoint(self) -> None:
        srv = create_watch_server(host="127.0.0.1", port=0, game_port=1)
        port = srv.server_address[1]
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/health", timeout=3) as resp:
                self.assertEqual(resp.status, 200)
                self.assertEqual(resp.headers.get("X-Content-Type-Options"), "nosniff")
                self.assertEqual(resp.headers.get("Cache-Control"), "no-store")
                body = json.loads(resp.read().decode("utf-8"))
                self.assertTrue(body["ok"])
                self.assertFalse(body["busy"])
        finally:
            srv.shutdown()
            srv.server_close()

    def test_watch_server_csrf_and_host_hardening(self) -> None:
        import http.client
        import urllib.error

        srv = create_watch_server(host="127.0.0.1", port=0, game_port=1)
        port = srv.server_address[1]
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        try:
            # 1. Cross-origin browser request (Origin header) -> 403
            req = urllib.request.Request(
                f"http://127.0.0.1:{port}/trigger",
                data=b'{"map":"bigmap"}',
                headers={"Content-Type": "application/json", "Origin": "https://evil.example"},
                method="POST",
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx:
                urllib.request.urlopen(req, timeout=3)
            self.assertEqual(ctx.exception.code, 403)
            ctx.exception.close()

            # 2. Cross-site Sec-Fetch-Site -> 403
            req = urllib.request.Request(
                f"http://127.0.0.1:{port}/health",
                headers={"Sec-Fetch-Site": "cross-site"},
                method="GET",
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx:
                urllib.request.urlopen(req, timeout=3)
            self.assertEqual(ctx.exception.code, 403)
            ctx.exception.close()

            # 3. Non-loopback Referer -> 403
            req = urllib.request.Request(
                f"http://127.0.0.1:{port}/health",
                headers={"Referer": "https://evil.example/page"},
                method="GET",
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx:
                urllib.request.urlopen(req, timeout=3)
            self.assertEqual(ctx.exception.code, 403)
            ctx.exception.close()

            # 4. Non-loopback Host header (DNS rebinding) -> 403
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
            try:
                conn.putrequest("GET", "/health", skip_host=True)
                conn.putheader("Host", f"evil.example:{port}")
                conn.endheaders()
                resp = conn.getresponse()
                resp.read()
                self.assertEqual(resp.status, 403)
            finally:
                conn.close()

            # 5. OPTIONS CORS preflight -> 403
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
            try:
                conn.request("OPTIONS", "/trigger")
                resp = conn.getresponse()
                resp.read()
                self.assertEqual(resp.status, 403)
            finally:
                conn.close()

            # 6. Browser simple POST Content-Type: text/plain -> 415
            req = urllib.request.Request(
                f"http://127.0.0.1:{port}/trigger",
                data=b'{"map":"bigmap"}',
                headers={"Content-Type": "text/plain"},
                method="POST",
            )
            with self.assertRaises(urllib.error.HTTPError) as ctx:
                urllib.request.urlopen(req, timeout=3)
            self.assertEqual(ctx.exception.code, 415)
            ctx.exception.close()

            # 7. Non-empty POST without Content-Type -> 415
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
            try:
                conn.request("POST", "/trigger", body=b'{"map":"bigmap"}')
                resp = conn.getresponse()
                resp.read()
                self.assertEqual(resp.status, 415)
            finally:
                conn.close()

            # 8. Valid loopback GET with direct browser Sec-Fetch-Site: none -> 200
            req = urllib.request.Request(
                f"http://127.0.0.1:{port}/health",
                headers={"Sec-Fetch-Site": "none"},
                method="GET",
            )
            with urllib.request.urlopen(req, timeout=3) as resp:
                self.assertEqual(resp.status, 200)
        finally:
            srv.shutdown()
            srv.server_close()

    def test_doctor_reports_remote_control_flag_and_get_status_timeout(self) -> None:
        fake_status = {
            "pid": 4321,
            "version": "0.1.0-alpha.3",
            "screen": "MainMenu",
            "in_raid": False,
            "etw_registered": True,
            "control_plane": {
                "http_enabled": True,
                "port": 7777,
                "remote_control_enabled": False,
            },
        }
        buf = io.StringIO()
        with (
            mock.patch.object(
                TelemetryClient,
                "_request_data",
                return_value=fake_status,
            ) as m_req,
            mock.patch("sys.stdout", buf),
        ):
            cli_main(["doctor", "--json"])
        m_req.assert_called_once_with("GET", "/status", timeout=1.5)
        parsed = json.loads(buf.getvalue())
        self.assertTrue(parsed["control_plane"]["reachable"])
        self.assertIs(parsed["control_plane"]["remote_control_enabled"], False)

    def test_remote_control_disabled_fails_fast_before_delay_or_wpr(self) -> None:
        status_disabled = {
            "pid": 1234,
            "captures_dir": "C:/Games/SPT/BepInEx/plugins/ODT-Telemetry/captures",
            "control_plane": {
                "http_enabled": True,
                "port": 7777,
                "remote_control_enabled": False,
            },
        }
        env_disabled = {"ok": True, "qpc_freq": 10_000_000, "data": status_disabled}

        # 1. bench fails fast before wait_pre_start_delay / start_wpr / bench_run
        err_buf = io.StringIO()
        with (
            mock.patch.object(TelemetryClient, "get_status_envelope", return_value=env_disabled),
            mock.patch("telem.cli.wait_pre_start_delay") as m_wait,
            mock.patch("telem.cli.start_wpr") as m_wpr,
            mock.patch.object(TelemetryClient, "bench_run") as m_bench,
            mock.patch("sys.stderr", err_buf),
        ):
            rc = cli_main(["bench", "sun_shadows.json", "--etw", "--delay", "3", "--no-beep"])
        self.assertEqual(rc, 2)
        m_wait.assert_not_called()
        m_wpr.assert_not_called()
        m_bench.assert_not_called()
        self.assertIn("Enable Remote Control", err_buf.getvalue())

        # 2. probe fails fast before wait_pre_start_delay / probe_run
        err_buf = io.StringIO()
        with (
            mock.patch.object(TelemetryClient, "get_status", return_value=status_disabled),
            mock.patch("telem.cli.wait_pre_start_delay") as m_wait,
            mock.patch.object(TelemetryClient, "probe_run") as m_probe,
            mock.patch("sys.stderr", err_buf),
        ):
            rc = cli_main(["probe", "bot_update", "--delay", "3", "--no-beep"])
        self.assertEqual(rc, 2)
        m_wait.assert_not_called()
        m_probe.assert_not_called()
        self.assertIn("Enable Remote Control", err_buf.getvalue())

        # 3. alloc fails fast before wait_pre_start_delay / alloc_run
        err_buf = io.StringIO()
        with (
            mock.patch.object(TelemetryClient, "get_status", return_value=status_disabled),
            mock.patch("telem.cli.wait_pre_start_delay") as m_wait,
            mock.patch.object(TelemetryClient, "alloc_run") as m_alloc,
            mock.patch("sys.stderr", err_buf),
        ):
            rc = cli_main(["alloc", "--delay", "3", "--no-beep"])
        self.assertEqual(rc, 2)
        m_wait.assert_not_called()
        m_alloc.assert_not_called()
        self.assertIn("Enable Remote Control", err_buf.getvalue())

        # 4. smoke fails fast before creating directories or waiting
        with tempfile.TemporaryDirectory() as td:
            fake_client = mock.MagicMock()
            fake_client.get_status_envelope.return_value = {
                "ok": True,
                "qpc_freq": 10_000_000,
                "data": {**status_disabled, "captures_dir": td},
            }
            with self.assertRaises(TelemetryClientError) as ctx:
                run_smoke_suite(fake_client, captures_dir=Path(td), pre_start_delay=3.0)
            self.assertEqual(ctx.exception.status_code, 403)
            self.assertEqual(list(Path(td).iterdir()), [])

    def test_replay_zip_flush_extract_report_and_zipslip_protection(self) -> None:
        import zipfile

        # 1. client.capture_flush forwards archive_zip and normalizes ArchivePath/ArchiveBytes/ArchiveIncluded
        c = TelemetryClient(port=7777)
        with mock.patch.object(
            c,
            "_request_data",
            return_value={
                "Id": "20261205-120000_bigmap_replay",
                "Directory": "C:/caps/20261205-120000_bigmap_replay",
                "FrameCount": 120,
                "ArchivePath": "C:/caps/20261205-120000_bigmap_replay.zip",
                "ArchiveBytes": 4096,
                "ArchiveIncluded": True,
            },
        ) as m_req:
            res = c.capture_flush(seconds=30.0, tag="replay", archive_zip=False)
        m_req.assert_called_once()
        self.assertIs(m_req.call_args.kwargs["body"]["archive_zip"], False)
        self.assertEqual(res["archive_path"], "C:/caps/20261205-120000_bigmap_replay.zip")
        self.assertEqual(res["archive_bytes"], 4096)
        self.assertIs(res["archive_included"], True)

        # 2. CLI flush --no-zip passes archive_zip=False and prints archive path when returned
        with tempfile.TemporaryDirectory() as td:
            cap_dir = Path(td) / "20261205-120000_bigmap_replay"
            cap_dir.mkdir(parents=True, exist_ok=True)
            (cap_dir / "frames.csv").write_text(",".join(FRAMES_HEADER) + "\n", encoding="utf-8")
            zip_out = Path(td) / "20261205-120000_bigmap_replay.zip"
            out_buf = io.StringIO()
            with (
                mock.patch.object(
                    TelemetryClient,
                    "capture_flush",
                    return_value={
                        "directory": str(cap_dir),
                        "frame_count": 10,
                        "archive_path": str(zip_out),
                    },
                ) as m_flush,
                mock.patch("sys.stdout", out_buf),
            ):
                rc = cli_main(["flush", "--no-zip", "--no-bundle"])
            self.assertEqual(rc, 0)
            m_flush.assert_called_once_with(seconds=60.0, tag="replay", archive_zip=False)
            self.assertIn(str(zip_out), out_buf.getvalue())

        # 3. Shared F10 .zip archive extracts safely and feeds directly into `telem report <zip>`
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            zip_path = tmp / "20261205-120500_TarkovStreets_replay.zip"
            buf_csv = io.StringIO()
            writer = csv.writer(buf_csv, lineterminator="\n")
            writer.writerow(FRAMES_HEADER)
            base_qpc = 500_000_000_000
            for i in range(10):
                writer.writerow(
                    _make_frame_row(
                        qpc=base_qpc + i * 100_000,
                        frame=100 + i,
                        time_s=i * 0.01,
                        phase_idx=-1,
                        is_settle=0,
                        dt_ms=10.0,
                    )
                )
            with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr("frames.csv", buf_csv.getvalue())
                zf.writestr("snapshots/errors.json", json.dumps({"total_errors": 0, "buckets": []}))

            resolved1 = _resolve_capture_dir(str(zip_path), tmp)
            self.assertTrue((resolved1 / "frames.csv").is_file())
            self.assertTrue((resolved1 / "snapshots" / "errors.json").is_file())
            # Second resolution reuses the extracted folder without re-extracting.
            resolved2 = _resolve_capture_dir(str(zip_path), tmp)
            self.assertEqual(resolved1, resolved2)

            rep_buf = io.StringIO()
            with mock.patch("sys.stdout", rep_buf):
                rc = cli_main(["report", str(zip_path), "--rebuild"])
            self.assertEqual(rc, 0)
            self.assertTrue((resolved1 / "report.md").is_file())

            # 4. Zip-slip entry must be rejected cleanly
            bad_zip = tmp / "evil.zip"
            with zipfile.ZipFile(bad_zip, "w") as zf:
                zf.writestr("../escaped.txt", "nope")
            with self.assertRaises(ValueError):
                _resolve_capture_dir(str(bad_zip), tmp)
            self.assertFalse((tmp / "escaped.txt").exists())

    def test_etw_kernel_unwind_noise_filtering_and_stackwalk_count(self) -> None:
        qpc_freq = 10_000_000
        base_qpc = 800_000_000_000
        unwind_syms = (
            "RtlpUnwindPrologue",
            "RtlpLookupFunctionEntryForStackWalks",
            "RtlpxVirtualUnwind",
            "RtlpWalkFrameChain",
        )
        with tempfile.TemporaryDirectory(prefix="odt_telem_unwind_") as tmp:
            cap_dir = Path(tmp) / "20261206-120000_bigmap_unwind"
            cap_dir.mkdir(parents=True, exist_ok=True)
            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerow(_make_frame_row(qpc=base_qpc, frame=1, time_s=0.0, phase_idx=-1, is_settle=0, dt_ms=12.0))

            sym_lines = ["BeginHeader", "EndHeader"]
            for idx, sym in enumerate(unwind_syms):
                q = base_qpc + idx * 100
                sym_lines.append(f"# 1 # 0x{q:016x} # {100 + idx} # 0")
                sym_lines.append(
                    f"SampledProfile, {100 + idx}, EscapeFromTarkov.exe (4242), 1001, 0xfffff8041234{idx:04x}, 1, EscapeFromTarkov.exe!WinMain, ntoskrnl.exe!{sym}, 1, Unbatched"
                )
            # Also include EtwpTraceStackWalk + real gameplay sample
            sym_lines.append(f"# 1 # 0x{base_qpc + 500:016x} # 110 # 0")
            sym_lines.append(
                "SampledProfile, 110, EscapeFromTarkov.exe (4242), 1001, 0xfffff80412349999, 1, EscapeFromTarkov.exe!WinMain, ntoskrnl.exe!EtwpTraceStackWalk, 1, Unbatched"
            )
            sym_lines.append(f"# 1 # 0x{base_qpc + 600:016x} # 111 # 0")
            sym_lines.append(
                "SampledProfile, 111, EscapeFromTarkov.exe (4242), 1001, 0x00007ffe44201000, 1, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!Camera::Render, 1, Unbatched"
            )
            sym_path = cap_dir / "sym_prof.txt"
            sym_path.write_text("\n".join(sym_lines) + "\n", encoding="utf-8")

            etw_res = process_sym_prof(sym_path, cap_dir, pid=4242, qpc_freq=qpc_freq)
            self.assertEqual(etw_res["noise_weight"], 5)
            manifest = build_bundle(cap_dir, qpc_freq=qpc_freq)
            self.assertEqual(manifest["confounds"]["etw_noise_samples"], 5)
            self.assertEqual(manifest["confounds"]["etw_stackwalk_samples"], 5)

            hotspots = query_duckdb_json(cap_dir / "capture.duckdb", "SELECT symbol FROM v_etw_hotspots;")
            syms = {r["symbol"] for r in hotspots}
            self.assertEqual(syms, {"Camera::Render"})

    def test_presentmon_pid_flag_and_headless_auto_skip(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_pm_pid_") as tmp:
            tdir = Path(tmp)
            fake_exe = tdir / "PresentMon-2.6.0-x64.exe"
            fake_exe.write_bytes(b"MZ")
            out_csv = tdir / "pm.csv"

            seen_cmds: list[list[str]] = []

            class _AliveProc:
                def poll(self) -> None:
                    return None

                def wait(self, timeout: float | None = None) -> int:
                    return 0

                def terminate(self) -> None:
                    return None

            def _fake_popen(cmd: list[str], **_kw: object) -> _AliveProc:
                seen_cmds.append(list(cmd))
                return _AliveProc()

            with mock.patch("telem.presentmon.subprocess.Popen", side_effect=_fake_popen), mock.patch("telem.presentmon.time.sleep"):
                pm1 = PresentMonSession(exe_path=fake_exe)
                res1 = pm1.start(out_csv, pid=12345)
                self.assertTrue(res1["started"])
                pm1._close_stderr_file()

                pm2 = PresentMonSession(exe_path=fake_exe)
                res2 = pm2.start(out_csv, pid=None)
                self.assertTrue(res2["started"])
                pm2._close_stderr_file()

            self.assertIn("--process_id", seen_cmds[0])
            self.assertEqual(seen_cmds[0][seen_cmds[0].index("--process_id") + 1], "12345")
            self.assertNotIn("--process_name", seen_cmds[0])
            self.assertIn("--process_name", seen_cmds[1])
            self.assertNotIn("--process_id", seen_cmds[1])

            # Headless auto-detection skips PresentMon and foreground warnings in watch.run_coordinated_capture.
            caps_root = tdir / "caps"
            cap_dir = caps_root / "20261206_headless"
            logs: list[str] = []

            class _HeadlessClient:
                def get_status_envelope(self) -> dict[str, object]:
                    return {
                        "ok": True,
                        "qpc_freq": 10_000_000,
                        "data": {
                            "pid": 5555,
                            "is_headless": True,
                            "system": {"gpu_api": "Null"},
                            "captures_dir": str(caps_root),
                        },
                    }

                def capture_start(self, **_kw: object) -> dict[str, object]:
                    cap_dir.mkdir(parents=True, exist_ok=True)
                    return {"id": cap_dir.name, "directory": str(cap_dir)}

                def capture_stop(self) -> dict[str, object]:
                    with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerow(_make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=-1, is_settle=0, dt_ms=10.0))
                    return {"frame_count": 1}

            stop_ev = threading.Event()
            stop_ev.set()
            with (
                mock.patch("telem.watch.PresentMonSession") as m_pm_cls,
                mock.patch("telem.watch.check_target_foreground") as m_fg,
                mock.patch("telem.watch.wait_pre_start_delay", return_value=True),
            ):
                res = run_coordinated_capture(
                    _HeadlessClient(),  # type: ignore[arg-type]
                    duration=1.0,
                    pre_start_delay=1.0,
                    enable_etw=False,
                    enable_presentmon=True,
                    enable_harvest=False,
                    stop_event=stop_ev,
                    log=logs.append,
                )
            m_pm_cls.return_value.start.assert_not_called()
            m_fg.assert_not_called()
            self.assertTrue(any("Headless client detected" in ln for ln in logs))
            rep_md = Path(res["report_md"]).read_text(encoding="utf-8")
            self.assertIn("Headless Simulation (`Sim ms`)", rep_md)

    def test_phase_summary_sim_postlate_wait_and_report_new_sections(self) -> None:
        qpc_freq = 10_000_000
        base_qpc = 900_000_000_000
        with tempfile.TemporaryDirectory(prefix="odt_telem_rep_new_") as tmp:
            cap_dir = Path(tmp) / "20261206-130000_bigmap_newsections"
            cap_dir.mkdir(parents=True, exist_ok=True)
            rows = []
            for i in range(10):
                row = _make_frame_row(
                    qpc=base_qpc + i * 100_000,
                    frame=i + 1,
                    time_s=i * 0.01,
                    phase_idx=0,
                    is_settle=0,
                    dt_ms=12.0,
                )
                # stage_postlate_ms is col 24, main_total_ms is col 13, optic_total_ms is col 16, other_cams_ms is col 19.
                row[24] = "9.6000"  # PostLate=9.6, main_total=6.6, optic=0, other=0.1 -> PostLateWait = 2.9 ms!
                rows.append(row)

            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                w.writerows(rows)

            snaps = cap_dir / "snapshots"
            snaps.mkdir(parents=True, exist_ok=True)
            (snaps / "hangs.json").write_text(
                json.dumps({
                    "freeze_count": 2,
                    "hitch_count": 7,
                    "total_events": 9,
                    "max_duration_ms": 1420.5,
                    "top_stacks": [
                        {"top_frame": "RaidProfiler.CsvWriter:Flush", "count": 5, "max_ms": 1420.5},
                        {"top_frame": "UnityEngine.Resources:UnloadUnusedAssets", "count": 2, "max_ms": 480.0},
                    ],
                }),
                encoding="utf-8",
            )
            (snaps / "mipstreaming.json").write_text(
                json.dumps({
                    "anomaly_count": 2,
                    "anomalies": ["VRAM_OVERSUBSCRIBED", "LOW_STREAMING_HEADROOM"],
                    "estimated_total_gpu_mb": 8420.5,
                    "dxgi_vram": {"usage_mb": 7850.0, "budget_mb": 7200.0},
                    "unity": {"streaming_active": True, "budget_mb": 5600.0, "gpu_vram_mb": 8018},
                    "memory": {"current_texture_mb": 5590.0, "non_streaming_mb": 5210.0, "streaming_headroom_mb": 390.0},
                }),
                encoding="utf-8",
            )
            (snaps / "session_raids.json").write_text(
                json.dumps({
                    "raids": [
                        {"raid_index": 1, "map": "bigmap", "load_sec": 41.2, "mono_heap_mb": 5300.0, "process_private_mb": 31800.0, "non_streaming_vram_mb": 4680.0},
                        {"raid_index": 2, "map": "tarkovstreets", "load_sec": 68.5, "mono_heap_mb": 7200.0, "process_private_mb": 36500.0, "non_streaming_vram_mb": 5150.0},
                    ]
                }),
                encoding="utf-8",
            )

            build_bundle(cap_dir, qpc_freq=qpc_freq)
            v_ps = query_duckdb_json(cap_dir / "capture.duckdb", "SELECT mean_sim_ms, mean_postlate_wait FROM v_phase_summary;")
            self.assertEqual(len(v_ps), 1)
            self.assertAlmostEqual(v_ps[0]["mean_postlate_wait"], 2.9, delta=0.05)
            # Early(0.2) + Fixed(0.8) + Update(3.0) + PreLate(0.6) + PostLate(9.6) = 14.2
            self.assertAlmostEqual(v_ps[0]["mean_sim_ms"], 14.2, delta=0.05)

            rep = generate_report(cap_dir, rebuild_bundle=False)
            md = rep["markdown"]
            self.assertIn("PostLateWait", md)
            self.assertIn("Sim ms", md)
            self.assertIn("Freeze & Hitch Watchdog", md)
            self.assertIn("RaidProfiler.CsvWriter:Flush", md)
            self.assertIn("VRAM_OVERSUBSCRIBED", md)
            self.assertIn("LOW_STREAMING_HEADROOM", md)
            self.assertIn("8420 MB", md)
            self.assertIn("7850/7200 MB", md)
            self.assertIn("Session Raid Progression", md)
            self.assertIn("tarkovstreets", md)

    def test_smoke_summary_enrichment_truncated_names_mipstreaming_and_headless(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_smoke_rich_") as tmp:
            caps_root = Path(tmp) / "captures"
            spt_root = Path(tmp) / "SPT"
            caps_root.mkdir(parents=True, exist_ok=True)
            spt_root.mkdir(parents=True, exist_ok=True)

            class _RichSmokeClient:
                def __init__(self) -> None:
                    self.in_raid = True
                    self.cap_seq = 0

                def get_status_envelope(self) -> dict[str, object]:
                    return {
                        "ok": True,
                        "qpc_freq": 10_000_000,
                        "data": {
                            "pid": 9001,
                            "is_headless": True,
                            "in_raid": True,
                            "screen": "BattleUI",
                            "captures_dir": str(caps_root),
                        },
                    }

                def get_status(self) -> dict[str, object]:
                    return {
                        "pid": 9001,
                        "is_headless": True,
                        "in_raid": self.in_raid,
                        "screen": "BattleUI",
                        "map": "bigmap",
                        "frame": 500,
                        "perf": {"fps": 80.0, "p50_ms": 12.5, "p95_ms": 15.0},
                        "gc": {"mode": "Disabled", "gen0_count": 10, "mono_heap_mb": 4200.0},
                        "bots": {"alive": 6, "active": 5, "combat": 1, "visible": 0, "loading": 0, "ragdolls": 0, "animators": 6},
                        "environment": {"clouds": 0.1, "sun_shadows_mode": 2},
                    }

                def post_action(self, domain: str, verb: str, body: dict[str, object] | None = None) -> dict[str, object]:
                    return {"ok": True}

                def get_snapshot(self, domain: str, params: dict[str, str] | None = None) -> dict[str, object]:
                    if domain == "mipstreaming":
                        return {
                            "anomaly_count": 1,
                            "anomalies": ["HIGH_UPLOAD_CHURN"],
                            "estimated_total_gpu_mb": 6400.0,
                            "dxgi_vram": {"usage_mb": 6100.0, "budget_mb": 7200.0},
                            "unity": {"streaming_active": True, "budget_mb": 5500.0, "gpu_vram_mb": 8018},
                            "memory": {"current_texture_mb": 4800.0, "non_streaming_mb": 3200.0, "streaming_headroom_mb": 2300.0},
                        }
                    if domain == "leaks":
                        return {
                            "in_raid": False,
                            "tracked_count": 0,
                            "pending_post_raid_scan": False,
                            "last_scan": {
                                "reason": "post_raid_auto",
                                "tracked_total": 30,
                                "surviving_total": 2,
                                "plugins_scanned": 95,
                                "total_assemblies": 97,
                                "assemblies_truncated": 2,
                                "truncated_assemblies": ["HugeCacheMod", "OtherBigMod"],
                                "truncated_fields": [
                                    {"plugin_assembly": "HugeCacheMod", "type": "HugeCacheMod.Store", "field": "_items"},
                                    "OtherBigMod:OtherBigMod.Pool._entries",
                                ],
                                "leaks": [],
                            },
                        }
                    if domain == "errors":
                        return {"distinct_error_keys": 0, "total_errors": 0, "gc_mode_flip_count": 1}
                    if domain == "harmony":
                        return {"collisions": [], "gshared_hazards": []}
                    return {}

                def bench_run(self, preset: str) -> dict[str, object]:
                    self.cap_seq += 1
                    d = caps_root / f"20261206-12000{self.cap_seq}_bench_{preset}"
                    d.mkdir(parents=True, exist_ok=True)
                    r1 = _make_frame_row(qpc=10_000_000_000, frame=1, time_s=0.0, phase_idx=0, is_settle=0, dt_ms=11.0, gc_gen0_delta=1)
                    r1[26] = "4350.50"  # mono_heap_mb
                    r1[27] = 1  # Enabled
                    r2 = _make_frame_row(qpc=10_000_110_000, frame=2, time_s=0.011, phase_idx=0, is_settle=0, dt_ms=13.0)
                    r2[26] = "4512.75"
                    r2[27] = 0  # Disabled
                    with (d / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                        w = csv.writer(fh, lineterminator="\n")
                        w.writerow(FRAMES_HEADER)
                        w.writerows([r1, r2])
                    (d / "etw_samples.csv").write_text(
                        "qpc_ticks,tid,thread_role,phase_idx,module,symbol,raw_addr,is_jit,is_noise,weight\n"
                        "10000000010,1001,Main,0,MonoJIT,SAIN.BotComponent:Update,0x100,1,0,60\n"
                        "10000000020,1001,Main,0,UnityPlayer.dll,Camera::Render,0x200,0,0,40\n",
                        encoding="utf-8",
                    )
                    return {"capture_dir": str(d), "total_phases": 1, "estimated_sec": 1.0}

                def bench_status(self) -> dict[str, object]:
                    return {"running": False}

                def probe_run(self, preset: str, **_kw: object) -> dict[str, object]:
                    return {"name": preset}

                def probe_status(self) -> dict[str, object]:
                    return {"running": False, "last_result": {"frames": 10, "methods": []}}

            fake_clock = [0.0]
            logs: list[str] = []
            with (
                mock.patch("telem.smoke.time.sleep", side_effect=lambda s: fake_clock.__setitem__(0, fake_clock[0] + max(1.0, float(s)))),
                mock.patch("telem.smoke.time.monotonic", side_effect=lambda: (fake_clock.__setitem__(0, fake_clock[0] + 1.0), fake_clock[0])[1]),
                mock.patch("telem.smoke.harvest_all", return_value={"ok": True}),
                mock.patch("telem.smoke.PresentMonSession") as m_pm,
                mock.patch("telem.smoke.check_target_foreground") as m_fg,
                mock.patch("telem.smoke.wait_pre_start_delay", return_value=True),
            ):
                res = run_smoke_suite(
                    _RichSmokeClient(),  # type: ignore[arg-type]
                    location="bigmap",
                    duration_sec=5.0,
                    pre_start_delay=1.0,
                    enable_etw=False,
                    enable_presentmon=True,
                    skip_menu_ui=True,
                    skip_leave=True,
                    captures_dir=caps_root,
                    spt_root=spt_root,
                    log=logs.append,
                )

            m_pm.return_value.start.assert_not_called()
            m_fg.assert_not_called()
            self.assertTrue(any("Headless client detected" in ln for ln in logs))
            md = (Path(res["smoke_dir"]) / "smoke_summary.md").read_text(encoding="utf-8")
            self.assertIn("Peak Mono Heap", md)
            self.assertIn("4512.8 MB", md)
            self.assertIn("Enabled -> Disabled", md)
            self.assertIn("HugeCacheMod", md)
            self.assertIn("OtherBigMod", md)
            self.assertIn("HugeCacheMod:HugeCacheMod.Store._items", md)
            self.assertIn("OtherBigMod:OtherBigMod.Pool._entries", md)
            self.assertIn("HIGH_UPLOAD_CHURN", md)
            self.assertIn("6400 MB", md)
            self.assertIn("PostLateWait", md)
            self.assertIn("SAIN.BotComponent:Update", md)
            self.assertIn("gc(1f)", md)

    def test_harvester_splits_session_vs_historical_crashes_and_event_1000(self) -> None:
        from datetime import datetime, timezone
        import os

        with tempfile.TemporaryDirectory(prefix="odt_telem_harv_split_") as tmp:
            tdir = Path(tmp)
            dumps_dir = tdir / "CrashDumps"
            logs_dir = tdir / "logs_slice"
            dumps_dir.mkdir(parents=True, exist_ok=True)
            logs_dir.mkdir(parents=True, exist_ok=True)

            cutoff = datetime(2026, 12, 6, 12, 0, 0, tzinfo=timezone.utc)
            old_dmp = dumps_dir / "EscapeFromTarkov.exe.1001.dmp"
            new_dmp = dumps_dir / "EscapeFromTarkov.exe.2002.dmp"
            old_dmp.write_bytes(b"old" * 100)
            new_dmp.write_bytes(b"new" * 100)
            old_ts = datetime(2026, 12, 5, 10, 0, 0, tzinfo=timezone.utc).timestamp()
            new_ts = datetime(2026, 12, 6, 12, 30, 0, tzinfo=timezone.utc).timestamp()
            os.utime(old_dmp, (old_ts, old_ts))
            os.utime(new_dmp, (new_ts, new_ts))

            fake_ev_json = json.dumps([
                {"time": "2026-12-06T12:15:00.1234567Z", "message": "EscapeFromTarkov.exe session crash"},
                {"time": "2026-12-04T09:00:00.0000000Z", "message": "EscapeFromTarkov.exe old crash"},
            ])
            fake_proc = subprocess.CompletedProcess(args=["pwsh"], returncode=0, stdout=fake_ev_json, stderr="")
            with mock.patch("telem.harvester.subprocess.run", return_value=fake_proc):
                res = _harvest_crashes(
                    logs_dir,
                    include_event_log=True,
                    session_start_utc=cutoff,
                    dumps_dir=dumps_dir,
                )

            self.assertEqual(res["dump_count"], 2)
            self.assertEqual(len(res["dumps"]), 2)
            self.assertEqual(len(res["session_dumps"]), 1)
            self.assertEqual(res["session_dumps"][0]["name"], "EscapeFromTarkov.exe.2002.dmp")
            self.assertEqual(len(res["historical_dumps"]), 1)
            self.assertEqual(res["historical_dumps"][0]["name"], "EscapeFromTarkov.exe.1001.dmp")

            self.assertEqual(res["event_1000_count"], 2)
            self.assertEqual(len(res["event_1000"]), 2)
            self.assertEqual(len(res["session_event_1000"]), 1)
            self.assertIn("session crash", res["session_event_1000"][0]["message"])
            self.assertEqual(len(res["historical_event_1000"]), 1)
            self.assertIn("old crash", res["historical_event_1000"][0]["message"])

            saved = json.loads((logs_dir / "crashes.json").read_text(encoding="utf-8"))
            self.assertEqual(len(saved["session_dumps"]), 1)
            self.assertEqual(len(saved["historical_dumps"]), 1)
            self.assertEqual(len(saved["session_event_1000"]), 1)
            self.assertEqual(len(saved["historical_event_1000"]), 1)

    def test_cli_new_options_action_shorthand_bench_tag_probe_alloc_and_triage(self) -> None:
        parser = build_parser()

        # 1. action shorthand & 2-arg form
        a1 = parser.parse_args(["action", "leaks/scan"])
        self.assertEqual(a1.domain, "leaks/scan")
        self.assertIsNone(a1.verb)
        a2 = parser.parse_args(["action", "leaks", "scan"])
        self.assertEqual(a2.domain, "leaks")
        self.assertEqual(a2.verb, "scan")

        posted: list[tuple[str, str, dict[str, object]]] = []

        class _ActionStub:
            def post_action(self, domain: str, verb: str, body: dict[str, object] | None = None) -> dict[str, object]:
                posted.append((domain, verb, body or {}))
                return {"ok": True}

        with mock.patch("telem.cli.TelemetryClient", return_value=_ActionStub()):
            self.assertEqual(cli_main(["action", "leaks/scan", "--json", '{"now":true}']), 0)
            self.assertEqual(cli_main(["action", "leaks", "scan"]), 0)
        self.assertEqual(posted, [("leaks", "scan", {"now": True}), ("leaks", "scan", {})])

        # 2. bench --tag injects tag into /bench/run body
        a_bench = parser.parse_args(["bench", "sun_shadows", "--tag", "foo"])
        self.assertEqual(a_bench.tag, "foo")
        c = TelemetryClient(port=7777)
        with mock.patch.object(c, "_request_data", return_value={"capture_dir": "C:/caps/x"}) as m_req:
            c.bench_run("sun_shadows", tag="foo")
        self.assertEqual(m_req.call_args.kwargs["body"], {"preset": "sun_shadows.json", "tag": "foo"})

        # 3. probe --alloc synchronized execution
        a_pr = parser.parse_args(["probe", "bot_update", "--alloc", "--alloc-stride", "2048", "--alloc-large", "512", "--no-alloc-stacks"])
        self.assertTrue(a_pr.alloc)
        self.assertEqual(a_pr.alloc_stride, 2048)
        self.assertEqual(a_pr.alloc_large, 512)
        self.assertTrue(a_pr.no_alloc_stacks)

        alloc_calls: list[dict[str, object]] = []

        class _ProbeAllocClient:
            def probe_run(self, *_a: object, **_kw: object) -> dict[str, object]:
                return {"name": "bot_update", "patched": 3, "duration_sec": 4.0, "warnings": []}

            def probe_status(self) -> dict[str, object]:
                return {"running": False, "last_result": {"name": "bot_update", "frames": 40, "elapsed_sec": 4.0, "methods": []}}

            def alloc_run(self, **kw: object) -> dict[str, object]:
                alloc_calls.append(dict(kw))
                return {"started": True, "duration_sec": kw.get("duration_sec")}

            def alloc_status(self) -> dict[str, object]:
                return {
                    "running": False,
                    "last_result": {
                        "elapsed_sec": 4.0,
                        "frames": 40,
                        "fps": 100.0,
                        "map": "bigmap",
                        "bots_alive": 4,
                        "mb_per_s": 3.2,
                        "total_mb": 12.8,
                        "total_count": 10000,
                        "count_per_s": 2500.0,
                        "main_mb_per_s": 2.0,
                        "main_count": 6000,
                        "bg_mb_per_s": 1.2,
                        "bg_count": 4000,
                        "mono_used_start_mb": 2000.0,
                        "mono_used_end_mb": 2012.8,
                        "mono_used_delta_mb": 12.8,
                        "mono_used_delta_mb_per_s": 3.2,
                        "gc_gen0_delta": 0,
                        "gc_mode_start": "Disabled",
                    },
                }

        buf = io.StringIO()
        with (
            mock.patch("telem.cli.TelemetryClient", return_value=_ProbeAllocClient()),
            mock.patch("sys.stdout", buf),
        ):
            rc = cli_main([
                "probe", "bot_update", "--delay", "0", "--no-beep",
                "--save-dir", "C:/caps/p1",
                "--alloc", "--alloc-stride", "2048", "--alloc-large", "512", "--no-alloc-stacks",
            ])
        self.assertEqual(rc, 0)
        self.assertEqual(len(alloc_calls), 1)
        self.assertEqual(alloc_calls[0]["duration_sec"], 4.0)
        self.assertEqual(alloc_calls[0]["save_dir"], "C:/caps/p1")
        self.assertEqual(alloc_calls[0]["sample_stride_bytes"], 2048)
        self.assertEqual(alloc_calls[0]["large_alloc_bytes"], 512)
        self.assertIs(alloc_calls[0]["capture_stacks"], False)
        self.assertIn("Mono Allocation Profile", buf.getvalue())

        # 4. triage CLI arg parsing
        a_tri = parser.parse_args(["triage", "a.zip", "dir_b", "--out", "out.md", "--json"])
        self.assertEqual(a_tri.paths, ["a.zip", "dir_b"])
        self.assertEqual(a_tri.out, "out.md")
        self.assertTrue(a_tri.json)

    def test_c1_duckdb_sqli_frames_header_and_malformed_phases_manifest(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_c1_") as tmp:
            cap_dir = Path(tmp) / "20261206_sqli"
            cap_dir.mkdir(parents=True, exist_ok=True)
            sentinel = Path(tmp) / "pwned_marker.csv"

            # Malicious CSV header attempting to break out of DuckDB `columns={...}` dict and COPY to disk.
            sqli_col = f"evil': 'VARCHAR'}}); COPY (SELECT 1) TO '{sentinel.as_posix()}'; --"
            header = list(FRAMES_HEADER) + [sqli_col, "dt_ms"]  # also duplicate canonical col
            row = _make_frame_row(qpc=500_000_000_000, frame=1, time_s=0.0, phase_idx=0, is_settle=0, dt_ms=11.5)
            with (cap_dir / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(header)
                w.writerow(row + ["payload", "99.9"])

            # Non-dict manifest.json + malformed phases.json entries (NaN / bad index / bad qpc) must not crash.
            (cap_dir / "manifest.json").write_text("[]", encoding="utf-8")
            (cap_dir / "phases.json").write_text(
                json.dumps({
                    "phases": [
                        {"Index": "not_an_int", "Name": "BadIdx"},
                        {"Index": 0, "Name": "GoodPhase", "IsBaseline": True, "SettleSec": float("nan"), "MeasureSec": float("inf"), "SettleStartQpc": 1, "MeasureStartQpc": 2, "MeasureEndQpc": 3},
                        {"Index": 1, "Name": "BadQpc", "MeasureStartQpc": "bad_qpc"},
                    ]
                }),
                encoding="utf-8",
            )

            manifest = build_bundle(cap_dir, qpc_freq=10_000_000)
            self.assertFalse(sentinel.exists(), "Injected SQL must never execute!")
            self.assertEqual(manifest["measured_frames"], 1)
            rows = query_duckdb_json(cap_dir / "capture.duckdb", "SELECT frame, dt_ms FROM frames;")
            self.assertEqual(len(rows), 1)
            self.assertAlmostEqual(rows[0]["dt_ms"], 11.5, delta=1e-3)
            phases = query_duckdb_json(cap_dir / "capture.duckdb", "SELECT phase_idx, phase_name, settle_sec, measure_sec FROM phases;")
            self.assertEqual(len(phases), 1)
            self.assertEqual(phases[0]["phase_name"], "GoodPhase")
            self.assertIsNone(phases[0]["settle_sec"])
            self.assertIsNone(phases[0]["measure_sec"])

    def test_c2_watch_hardening_validation_listener_and_path_confinement(self) -> None:
        import http.client
        import os
        import time
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        from telem.watch import validate_snapshot_domain, verify_game_port_listener

        # 1. Snapshot domain validator blocks traversal, ADS, slashes, spaces.
        for bad in ("../evil", "..\\evil", "a/b", "a:b", "", "bad name"):
            with self.assertRaises(ValueError):
                validate_snapshot_domain(bad)
        self.assertEqual(validate_snapshot_domain("session_raids"), "session_raids")

        # 2. Live Windows TCP listener verification against a real local ThreadingHTTPServer.
        class _DummyHandler(BaseHTTPRequestHandler):
            def log_message(self, *_a: object) -> None:
                return

        dummy_srv = ThreadingHTTPServer(("127.0.0.1", 0), _DummyHandler)
        dummy_port = dummy_srv.server_address[1]
        dummy_th = threading.Thread(target=dummy_srv.serve_forever, daemon=True)
        dummy_th.start()
        try:
            # Must reject because python.exe owns dummy_port, NOT EscapeFromTarkov.exe!
            with self.assertRaises(RuntimeError) as ctx:
                verify_game_port_listener(dummy_port, expected_exe="EscapeFromTarkov.exe")
            self.assertIn("Refused trigger", str(ctx.exception))
            # Must succeed when matching our own interpreter basename!
            pid = verify_game_port_listener(dummy_port, expected_exe=Path(sys.executable).name)
            self.assertEqual(pid, os.getpid())
        finally:
            dummy_srv.shutdown()
            dummy_srv.server_close()

        # 3. Watch HTTP POST validation: invalid JSON -> 400, oversized Content-Length -> 413,
        #    negative/bad Content-Length -> 400, non-finite/out-of-range duration -> 400,
        #    snapshot path traversal -> 400, and verify_game_port_listener rejection in worker.
        with tempfile.TemporaryDirectory(prefix="odt_telem_watch_sec_") as tmp:
            srv = create_watch_server(
                host="127.0.0.1",
                port=0,
                game_port=dummy_port,
                captures_dir=Path(tmp),
                verify_game_listener=True,
            )
            wport = srv.server_address[1]
            wth = threading.Thread(target=srv.serve_forever, daemon=True)
            wth.start()

            def _post_raw(body: bytes, *, headers: dict[str, str] | None = None) -> tuple[int, dict[str, object]]:
                conn = http.client.HTTPConnection("127.0.0.1", wport, timeout=3)
                try:
                    hdrs = {"Content-Type": "application/json"}
                    if headers:
                        hdrs.update(headers)
                    conn.request("POST", "/trigger", body=body, headers=hdrs)
                    resp = conn.getresponse()
                    raw = resp.read().decode("utf-8", errors="replace")
                    return (resp.status, json.loads(raw) if raw else {})
                finally:
                    conn.close()

            try:
                # Invalid JSON -> 400
                st, _ = _post_raw(b"{not-valid-json")
                self.assertEqual(st, 400)

                # Non-object JSON -> 400
                st, _ = _post_raw(b"[1, 2, 3]")
                self.assertEqual(st, 400)

                # Oversized Content-Length -> 413
                conn = http.client.HTTPConnection("127.0.0.1", wport, timeout=3)
                try:
                    conn.putrequest("POST", "/trigger")
                    conn.putheader("Host", f"127.0.0.1:{wport}")
                    conn.putheader("Content-Type", "application/json")
                    conn.putheader("Content-Length", "70000")
                    conn.endheaders()
                    resp = conn.getresponse()
                    resp.read()
                    self.assertEqual(resp.status, 413)
                finally:
                    conn.close()

                # Negative / non-integer Content-Length -> 400
                for bad_cl in ("-5", "abc"):
                    conn = http.client.HTTPConnection("127.0.0.1", wport, timeout=3)
                    try:
                        conn.putrequest("POST", "/trigger")
                        conn.putheader("Host", f"127.0.0.1:{wport}")
                        conn.putheader("Content-Type", "application/json")
                        conn.putheader("Content-Length", bad_cl)
                        conn.endheaders()
                        resp = conn.getresponse()
                        resp.read()
                        self.assertEqual(resp.status, 400)
                    finally:
                        conn.close()

                # Non-finite / negative / out-of-range duration -> 400
                for bad_dur in (b'{"duration": NaN}', b'{"duration": Infinity}', b'{"duration": -5}', b'{"duration": 9999}', b'{"duration": true}'):
                    st, _ = _post_raw(bad_dur)
                    self.assertEqual(st, 400, f"Expected 400 for {bad_dur!r}")

                # Snapshot path traversal -> 400
                for bad_snaps in (b'{"snapshots": ["../evil"]}', b'{"snapshots": "shadows"}', b'{"snapshots": [123]}'):
                    st, _ = _post_raw(bad_snaps)
                    self.assertEqual(st, 400, f"Expected 400 for {bad_snaps!r}")

                # Valid POST accepted (202), but worker fails fast on verify_game_port_listener without running capture!
                with mock.patch("telem.watch.run_coordinated_capture") as m_coord:
                    st, _ = _post_raw(b'{"tag": "hotkey", "duration": 2.0, "snapshots": ["shadows"]}')
                    self.assertEqual(st, 202)
                    worker = getattr(srv, "get_active_worker")()
                    if worker is not None:
                        worker.join(timeout=5.0)
                    # Wait briefly if worker hadn't updated state yet
                    deadline = time.monotonic() + 2.0
                    last_err = None
                    while time.monotonic() < deadline:
                        with urllib.request.urlopen(f"http://127.0.0.1:{wport}/status", timeout=3) as resp:
                            body = json.loads(resp.read().decode("utf-8"))
                            if not body["busy"]:
                                last_err = body["last_error"]
                                break
                        time.sleep(0.05)
                    m_coord.assert_not_called()
                    self.assertIsNotNone(last_err)
                    self.assertIn("No TCP listener", str(last_err))
            finally:
                srv.shutdown()
                srv.server_close()

            # 4. Path confinement in run_coordinated_capture(confine_captures_dir=True)
            allowed = Path(tmp) / "allowed_caps"
            escaped = Path(tmp) / "outside_caps"
            allowed.mkdir(parents=True, exist_ok=True)
            escaped.mkdir(parents=True, exist_ok=True)

            class _RoguePathClient:
                def get_status_envelope(self) -> dict[str, object]:
                    return {"ok": True, "qpc_freq": 10_000_000, "data": {"pid": 1234, "captures_dir": str(escaped)}}

            with self.assertRaises(RuntimeError) as ctx:
                run_coordinated_capture(
                    _RoguePathClient(),  # type: ignore[arg-type]
                    captures_dir=allowed,
                    confine_captures_dir=True,
                    enable_etw=False,
                    enable_presentmon=False,
                    enable_harvest=False,
                    log=lambda _m: None,
                )
            self.assertIn("outside allowed captures root", str(ctx.exception))

    def test_h17_cli_zip_ads_reserved_names_bomb_and_source_marker(self) -> None:
        import zipfile
        from telem.cli import _extract_capture_zip, _extract_local_symbol_cache_dir

        with tempfile.TemporaryDirectory(prefix="odt_telem_zip_sec_") as tmp:
            root = Path(tmp)

            # 1. NTFS ADS ':' in any path segment rejected
            z_ads = root / "ads.zip"
            with zipfile.ZipFile(z_ads, "w") as zf:
                zf.writestr("sub/frames.csv:evil", "nope")
            with self.assertRaises(ValueError):
                _extract_capture_zip(z_ads)

            # 2. Windows reserved basenames (CON, NUL.txt, com1.json) rejected
            for bad_name in ("CON", "sub/NUL.txt", "snapshots/com1.json", "LPT9."):
                z_res = root / "res.zip"
                with zipfile.ZipFile(z_res, "w") as zf:
                    zf.writestr(bad_name, "nope")
                with self.assertRaises(ValueError, msg=f"Should reject {bad_name}"):
                    _extract_capture_zip(z_res)

            # 3. Entry count limit (>500) rejected and staging cleaned up
            z_many = root / "many.zip"
            with zipfile.ZipFile(z_many, "w") as zf:
                for i in range(505):
                    zf.writestr(f"f_{i}.txt", "x")
            with self.assertRaises(ValueError):
                _extract_capture_zip(z_many)
            self.assertEqual(list(root.glob(".many_extract_*")), [])

            # 4. Existing sibling dir WITHOUT .zip_source.json is NOT reused (extracts to _extracted_<hash8>)
            live_dir = root / "shared_cap"
            live_dir.mkdir(parents=True, exist_ok=True)
            (live_dir / "frames.csv").write_text("UNSCRUBBED_LIVE\n", encoding="utf-8")
            z_clean = root / "shared_cap.zip"
            with zipfile.ZipFile(z_clean, "w") as zf:
                zf.writestr("frames.csv", ",".join(FRAMES_HEADER) + "\n")
            extracted = _extract_capture_zip(z_clean)
            self.assertNotEqual(extracted.resolve(), live_dir.resolve())
            self.assertIn("shared_cap_extracted_", extracted.name)
            self.assertTrue((extracted / ".zip_source.json").is_file())
            # Calling again reuses the matching hashed extraction folder!
            self.assertEqual(_extract_capture_zip(z_clean), extracted)

            # 5. _NT_SYMBOL_PATH parser handles srv*local*upstream and cache*dir
            self.assertEqual(
                _extract_local_symbol_cache_dir(r"srv*C:\symbols*https://msdl.microsoft.com/download/symbols"),
                Path(r"C:\symbols"),
            )
            cache_dir = root / "symcache"
            cache_dir.mkdir()
            self.assertEqual(
                _extract_local_symbol_cache_dir(f"cache*{cache_dir};srv*C:\\symbols*https://msdl.microsoft.com/download/symbols"),
                cache_dir,
            )

    def test_h19_missing_xperf_short_circuit_and_h20_butterfly_refined_main_tid(self) -> None:
        with tempfile.TemporaryDirectory(prefix="odt_telem_etw_h19_") as tmp:
            out_dir = Path(tmp)
            etl_path = out_dir / "trace.etl"
            etl_path.write_bytes(b"fake-etl")

            # 1. H19: Missing xperf.exe -> _run_xperf returns rc=127, process_etl short-circuits cleanly after 1 call!
            call_count = 0

            def _missing_popen(*_a: object, **_kw: object) -> object:
                nonlocal call_count
                call_count += 1
                raise FileNotFoundError("xperf.exe not found")

            with mock.patch("telem.etw.subprocess.run", side_effect=_missing_popen):
                res_miss = process_etl(etl_path, out_dir, pid=4242, qpc_freq=10_000_000)
            self.assertFalse(res_miss["ok"])
            self.assertEqual(res_miss["sample_rows"], 0)
            self.assertEqual(call_count, 1, "Must short-circuit immediately on rc=127 instead of calling missing xperf repeatedly")
            self.assertTrue(any("xperf.exe not found" in w for w in res_miss["warnings"]))

            # 2. H20/H8: Butterfly MUST run AFTER process_sym_prof/classify_thread_roles using the REFINED Main TID!
            #    Here cswitch ranks worker TID 2002 above WinMain TID 1001, so naive cswitch picks 2002;
            #    dumper reveals TID 1001 has EscapeFromTarkov.exe!WinMain -> butterfly must target -tid 1001!
            seen_calls: list[list[str]] = []

            def _fake_xperf(args: list[str], **_kw: object) -> subprocess.CompletedProcess[str]:
                seen_calls.append(list(args))
                out_file = Path(args[args.index("-o") + 1])
                if "cswitch" in args:
                    out_file.write_text(
                        "250000, EscapeFromTarkov.exe (4242), 2002\n"
                        "120000, EscapeFromTarkov.exe (4242), 1001\n",
                        encoding="utf-8",
                    )
                elif "dumper" in args:
                    out_file.write_text(
                        "# 1 # 0x000000746a528800 # 1000 # 0\n"
                        "SampledProfile, 1000, EscapeFromTarkov.exe (4242), 2002, 0x00007ffe44209000, 1, UnityPlayer.dll!JobWorker, UnityPlayer.dll!LzmaDec_DecodeReal, 1, Unbatched\n"
                        "# 2 # 0x000000746a528900 # 1010 # 0\n"
                        "SampledProfile, 1010, EscapeFromTarkov.exe (4242), 1001, 0x00007ffe44201000, 2, EscapeFromTarkov.exe!WinMain, UnityPlayer.dll!Camera::Render, 1, Unbatched\n",
                        encoding="utf-8",
                    )
                elif "stack" in args:
                    out_file.write_text(
                        "<html><body><a id='TblME'></a><table><tr><td>UnityPlayer.dll</td><td>10</td><td>100%</td></tr></table></body></html>",
                        encoding="utf-8",
                    )
                return subprocess.CompletedProcess(args=["xperf.exe", "-quiet", *args], returncode=0, stdout="", stderr="")

            with mock.patch("telem.etw._run_xperf", side_effect=_fake_xperf):
                res_bf = process_etl(etl_path, out_dir, pid=4242, qpc_freq=10_000_000)

            self.assertEqual(res_bf["main_tid"], 1001)
            bf_call = next(c for c in seen_calls if "stack" in c)
            self.assertEqual(bf_call[bf_call.index("-tid") + 1], "1001")
            self.assertGreater(seen_calls.index(bf_call), seen_calls.index(next(c for c in seen_calls if "dumper" in c)))
            self.assertTrue((out_dir / "etw_butterfly.json").is_file())
            self.assertEqual(res_bf["butterfly"]["total_hits"], 10)

    def test_m2_telemetry_client_live_loopback_http_and_error_close(self) -> None:
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

        received: list[tuple[str, str, dict[str, object] | None]] = []

        class _MockTelemHandler(BaseHTTPRequestHandler):
            def log_message(self, *_a: object) -> None:
                return

            def _reply(self, code: int, obj: dict[str, object]) -> None:
                raw = json.dumps(obj).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def do_GET(self) -> None:
                received.append(("GET", self.path, None))
                if self.path == "/status":
                    self._reply(200, {"ok": True, "qpc_ticks": 123456, "qpc_freq": 10_000_000, "data": {"pid": 9999, "screen": "MainMenu"}})
                elif self.path.startswith("/snapshot/shadows"):
                    self._reply(200, {"ok": True, "data": {"sun": {"shadows": "Soft"}}})
                else:
                    self._reply(403, {"ok": False, "error": {"message": "Remote control disabled"}})

            def do_POST(self) -> None:
                length = int(self.headers.get("Content-Length") or 0)
                body = json.loads(self.rfile.read(length).decode("utf-8")) if length else {}
                received.append(("POST", self.path, body))
                if self.path == "/jit/resolve":
                    self._reply(200, {"ok": True, "data": {"Requested": len(body["addresses"]), "Found": 1, "Resolved": {body["addresses"][0]: "Mod:Func"}}})
                else:
                    self._reply(400, {"ok": False, "error": "Bad action"})

        srv = ThreadingHTTPServer(("127.0.0.1", 0), _MockTelemHandler)
        port = srv.server_address[1]
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        try:
            # Even with bogus HTTP_PROXY set in env, TelemetryClient's ProxyHandler({}) bypasses proxies!
            with mock.patch.dict("os.environ", {"HTTP_PROXY": "http://127.0.0.1:1", "http_proxy": "http://127.0.0.1:1"}):
                client = TelemetryClient(host="127.0.0.1", port=port, timeout=5.0)
                st = client.get_status()
                self.assertEqual(st["pid"], 9999)
                self.assertEqual(client.last_qpc_ticks, 123456)
                self.assertEqual(client.last_qpc_freq, 10_000_000)

                snap = client.get_snapshot("shadows", params={"detail": "1"})
                self.assertEqual(snap["sun"]["shadows"], "Soft")

                jit = client.jit_resolve(["0x1a000100", "0x1A000100"])
                self.assertEqual(jit["requested"], 1)
                self.assertEqual(jit["found"], 1)
                self.assertEqual(jit["resolved"]["0x1a000100"], "Mod:Func")

                with self.assertRaises(TelemetryClientError) as ctx:
                    client.get_snapshot("forbidden")
                self.assertEqual(ctx.exception.status_code, 403)
                self.assertIn("Remote control disabled", str(ctx.exception))
        finally:
            srv.shutdown()
            srv.server_close()

    def test_m4_m6_presentmon_nonfinite_harvester_fallback_and_report_hang_main_thread(self) -> None:
        from telem.harvester import harvest_all
        from telem.presentmon import _parse_float, _parse_qpc
        from telem.report import _extract_hang_event_top_symbol, _summarize_hangs

        # 1. PresentMon _parse_float / _parse_qpc reject NaN and Infinity
        self.assertIsNone(_parse_float("nan"))
        self.assertIsNone(_parse_float("inf"))
        self.assertIsNone(_parse_float("-inf"))
        self.assertIsNone(_parse_qpc("inf", 10_000_000))
        self.assertIsNone(_parse_qpc("nan", 10_000_000))

        # 2. Harvester searches SPT/user/mods/RaidReview/data fallback & survives broken sections
        with tempfile.TemporaryDirectory(prefix="odt_telem_harv_m4_") as tmp:
            spt_root = Path(tmp) / "SPT_Inst"
            rr_dir = spt_root / "SPT" / "user" / "mods" / "RaidReview" / "data"
            rr_dir.mkdir(parents=True, exist_ok=True)
            db_path = rr_dir / "raid_review_mod.db"
            conn = sqlite3.connect(str(db_path))
            conn.execute("CREATE TABLE raid (id INTEGER PRIMARY KEY, raidId TEXT, location TEXT);")
            conn.execute("INSERT INTO raid VALUES (1, 'r_spt', 'woods');")
            conn.commit()
            conn.close()

            out_dir = Path(tmp) / "cap_out"
            with mock.patch("telem.harvester._harvest_bepinex_log", side_effect=PermissionError("locked")):
                summary = harvest_all(out_dir, spt_root=spt_root, include_event_log=False)
            self.assertIn("error", summary["bepinex_log"])
            self.assertTrue(summary["raid_review"]["found"])
            self.assertTrue(summary["raid_review"]["has_latest_raid"])

        # 3. report.py selects role == "main" (even when threads[0] is worker) and credits each unique_stack count!
        hang_data = {
            "total_freezes": 1,
            "total_hitches": 0,
            "events": [
                {
                    "kind": "freeze",
                    "duration_ms": 1800.0,
                    "sample_count": 30,
                    "threads": [
                        {
                            "role": "render",
                            "unique_stacks": [
                                {"count": 30, "frames": [{"module": "", "symbol": "RenderThread:Wait"}]},
                            ],
                        },
                        {
                            "role": "main",
                            "unique_stacks": [
                                {"count": 20, "frames": [{"module": "", "symbol": "MainMod:HotLoopA"}]},
                                {"count": 10, "frames": [{"module": "", "symbol": "MainMod:HotLoopB"}]},
                            ],
                        },
                    ],
                }
            ],
        }
        self.assertEqual(_extract_hang_event_top_symbol(hang_data["events"][0]), "MainMod:HotLoopA")
        hg_sum = _summarize_hangs(hang_data)
        by_frame = {h["frame"]: h["count"] for h in hg_sum["hotspots"]}
        self.assertEqual(by_frame.get("MainMod:HotLoopA"), 20)
        self.assertEqual(by_frame.get("MainMod:HotLoopB"), 10)
        self.assertNotIn("RenderThread:Wait", by_frame)

    def test_66col_ubigint_throttle_legacy_duckdb_rebuild_and_burst_stall_separation(self) -> None:
        from telem.bundle import FRAMES_SCHEMA_COLS, run_duckdb_sql
        from telem.report import _summarize_hangs

        header_66 = FRAMES_HEADER + [
            "render_thread_ms",
            "stage_present_wait_ms",
            "vram_local_mb",
            "vram_nonlocal_mb",
            "vram_budget_mb",
            "gpu_util_pct",
            "gpu_clock_mhz",
            "gpu_temp_c",
            "gpu_throttle_mask",
        ]
        self.assertEqual(len(header_66), FRAMES_SCHEMA_COLS)

        with tempfile.TemporaryDirectory(prefix="odt_telem_66col_") as tmp:
            cap = Path(tmp) / "cap_66"
            cap.mkdir(parents=True, exist_ok=True)
            high_mask = (1 << 63) | 0x204  # > INT64_MAX -> requires UBIGINT!
            qpc_freq = 10_000_000
            rows_66 = []
            for i in range(10):
                base = _make_frame_row(
                    qpc=1_000_000 + i * 100_000,
                    frame=i + 1,
                    time_s=i * 0.01,
                    phase_idx=0,
                    is_settle=0,
                    dt_ms=12.5,
                )
                rows_66.append(base + [4.2, 1.3, 9800.0, 250.0, 14500.0, 96, 2610, 68, high_mask if i == 5 else 0])
            with (cap / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(header_66)
                w.writerows(rows_66)
            snaps = cap / "snapshots"
            snaps.mkdir(exist_ok=True)
            (snaps / "culling.json").write_text(
                json.dumps({"anomaly_count": 1, "anomalies": ["PERFECT_CULLING_LOD_BIAS_DESYNC"], "perfect_culling": {"exists": True}, "lod_groups": {"total_count": 42}}),
                encoding="utf-8",
            )
            (snaps / "memory.json").write_text(
                json.dumps({"anomaly_count": 1, "anomalies": ["VRAM_SPILLOVER_HIGH"], "gc": {"current_mode": "Disabled"}, "asset_bundles": {"loaded_count": 1200}, "managed_and_native": {"dxgi_nonlocal_usage_mb": 2048.0}}),
                encoding="utf-8",
            )
            (snaps / "ui.json").write_text(
                json.dumps({"root_canvas_count": 8, "mod_ui_canvases": [{"mod_guid": "com.example.hud", "canvas_name": "ModHud", "nested_canvases": 2}]}),
                encoding="utf-8",
            )

            rep = generate_report(cap, rebuild_bundle=True)
            ov = rep["data"]["overall"]
            self.assertAlmostEqual(ov["mean_render_thread_ms"], 4.2, places=2)
            self.assertAlmostEqual(ov["mean_present_wait_ms"], 1.3, places=2)
            self.assertEqual(ov["gpu_throttled_frames"], 1)
            self.assertEqual(int(ov["gpu_throttle_mask_or"]), high_mask)
            self.assertIn("sw_power_cap", rep["markdown"])
            self.assertIn("board_limit", rep["markdown"])
            self.assertIn("PERFECT_CULLING_LOD_BIAS_DESYNC", rep["markdown"])
            self.assertIn("VRAM_SPILLOVER_HIGH", rep["markdown"])
            self.assertIn("mod_canvases=`1`", rep["markdown"])
            # Verify v_phase_summary includes the new 66-col aggregates.
            ps = rep["data"]["phases_summary"][0]
            self.assertAlmostEqual(ps["mean_render_thread_ms"], 4.2, places=2)
            self.assertEqual(ps["gpu_throttled_frames"], 1)

            # Simulate a legacy 57-col pre-existing capture.duckdb WITHOUT rebuild_bundle=True -> must auto-rebuild!
            legacy_cap = Path(tmp) / "cap_legacy_db"
            legacy_cap.mkdir(parents=True, exist_ok=True)
            with (legacy_cap / "frames.csv").open("w", encoding="utf-8", newline="") as fh:
                w = csv.writer(fh, lineterminator="\n")
                w.writerow(FRAMES_HEADER)
                for i in range(6):
                    w.writerow(_make_frame_row(qpc=2_000_000 + i * 100_000, frame=i + 1, time_s=i * 0.01, phase_idx=-1, is_settle=0, dt_ms=10.0))
            build_bundle(legacy_cap)
            # Strip the 9 new columns from frames & v_frames_gpu and remove frames_schema_cols from manifest.json.
            legacy_db = legacy_cap / "capture.duckdb"
            keep_cols = ", ".join(FRAMES_HEADER)
            run_duckdb_sql(
                legacy_db,
                f"CREATE OR REPLACE TABLE frames_old AS SELECT {keep_cols} FROM frames;"
                "DROP VIEW IF EXISTS v_phase_summary; DROP VIEW IF EXISTS v_frames_gpu; DROP TABLE frames;"
                "ALTER TABLE frames_old RENAME TO frames;"
                "CREATE VIEW v_frames_gpu AS SELECT *, NULL::DOUBLE AS cpu_busy_ms, NULL::DOUBLE AS cpu_wait_ms, "
                "NULL::DOUBLE AS gpu_busy_ms, NULL::DOUBLE AS gpu_wait_ms, NULL::DOUBLE AS gpu_time_ms, "
                "NULL::DOUBLE AS display_latency_ms, 0::INTEGER AS dropped FROM frames;"
                "CREATE VIEW v_phase_summary AS SELECT -1::INTEGER AS phase_idx, 'All' AS phase_name, 0::INTEGER AS is_baseline, COUNT(*)::BIGINT AS n FROM frames;",
            )
            mf_path = legacy_cap / "manifest.json"
            mf = json.loads(mf_path.read_text(encoding="utf-8"))
            mf.pop("frames_schema_cols", None)
            mf_path.write_text(json.dumps(mf), encoding="utf-8")

            # Case A: frames.csv present -> auto-rebuilds cleanly without Binder Error!
            rep_legacy_auto = generate_report(legacy_cap, rebuild_bundle=False)
            self.assertEqual(rep_legacy_auto["data"]["overall"]["n"], 6)
            self.assertEqual(json.loads(mf_path.read_text(encoding="utf-8")).get("frames_schema_cols"), FRAMES_SCHEMA_COLS)

            # Case B: frames.csv absent on a stripped legacy DB -> PRAGMA table_info fallback succeeds cleanly!
            run_duckdb_sql(
                legacy_db,
                f"CREATE OR REPLACE TABLE frames_old AS SELECT {keep_cols} FROM frames;"
                "DROP VIEW IF EXISTS v_phase_summary; DROP VIEW IF EXISTS v_frames_gpu; DROP TABLE frames;"
                "ALTER TABLE frames_old RENAME TO frames;"
                "CREATE VIEW v_frames_gpu AS SELECT *, NULL::DOUBLE AS cpu_busy_ms, NULL::DOUBLE AS cpu_wait_ms, "
                "NULL::DOUBLE AS gpu_busy_ms, NULL::DOUBLE AS gpu_wait_ms, NULL::DOUBLE AS gpu_time_ms, "
                "NULL::DOUBLE AS display_latency_ms, 0::INTEGER AS dropped FROM frames;"
                "CREATE VIEW v_phase_summary AS SELECT -1::INTEGER AS phase_idx, 'All' AS phase_name, 0::INTEGER AS is_baseline, COUNT(*)::BIGINT AS n FROM frames;",
            )
            (legacy_cap / "frames.csv").unlink()
            rep_legacy_nocsv = generate_report(legacy_cap, rebuild_bundle=False)
            self.assertEqual(rep_legacy_nocsv["data"]["overall"]["n"], 6)
            self.assertIsNone(rep_legacy_nocsv["data"]["overall"]["mean_render_thread_ms"])

        # Verify low_fps_burst window duration does NOT contaminate max_duration_ms and standalone hang.json preserves mod_cpu_attribution!
        burst_and_hitch = {
            "events": [
                {"kind": "low_fps_burst", "duration_ms": 9600.0, "threads": [{"role": "main", "unique_stacks": [{"count": 16, "frames": [{"symbol": "Mod:SlowLoop"}]}]}]},
                {"kind": "hitch", "duration_ms": 310.0, "threads": [{"role": "main", "unique_stacks": [{"count": 2, "frames": [{"symbol": "Mod:HitchSpot"}]}]}]},
            ]
        }
        hg_b = _summarize_hangs(burst_and_hitch)
        self.assertEqual(hg_b["max_duration_ms"], 310.0)
        hs_map = {h["frame"]: h for h in hg_b["hotspots"]}
        self.assertIsNone(hs_map["Mod:SlowLoop"]["max_ms"])
        self.assertEqual(hs_map["Mod:HitchSpot"]["max_ms"], 310.0)

        standalone_single = {
            "kind": "freeze",
            "duration_ms": 2400.0,
            "threads": [{"role": "main", "unique_stacks": [{"count": 8, "frames": [{"symbol": "FreezeMod:Lock"}]}]}],
            "mod_cpu_attribution": {"by_plugin": [{"guid": "com.example.freezemod", "name": "FreezeMod", "main_inclusive_pct": 80.0, "main_self_pct": 60.0, "worker_inclusive_pct": 0.0}]},
        }
        hg_s = _summarize_hangs(standalone_single)
        self.assertTrue(hg_s["is_standalone_single"])
        self.assertEqual(hg_s["mod_cpu_plugins"][0]["guid"], "com.example.freezemod")


if __name__ == "__main__":
    unittest.main()
