"""WPR/xperf ETW capture, offline symbolization, live Mono JIT resolution, and butterfly parsing."""

from __future__ import annotations

import csv
import html
import json
import os
import re
import subprocess
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any

from . import (
    DEFAULT_SYMBOLS_PATH,
    EFT_PROCESS_NAME,
    WPR_PROFILE_NAME,
    WPRP_PATH,
    find_wpr_exe,
    find_xperf_exe,
    get_qpc_frequency,
    resolve_symbols_path,
)

NOISE_SYMBOLS = (
    "EtwpTraceStackWalk",
    "RtlpUnwindPrologue",
    "RtlpLookupFunctionEntryForStackWalks",
    "RtlpxVirtualUnwind",
    "RtlpWalkFrameChain",
    "PlayerWindowActivated",
    "SendMessageToEveryone",
)

ETW_SAMPLES_COLUMNS = [
    "qpc_ticks",
    "tid",
    "thread_role",
    "phase_idx",
    "module",
    "symbol",
    "raw_addr",
    "is_jit",
    "is_noise",
    "weight",
]

_CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
_KERNEL_PERF_PROVIDER = "{ce1dbfb4-137e-4da6-87b0-3f59aa102cbc}"
_ODT_ETW_PROVIDER = "{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}"
_RAWDATA_QPC_RE = re.compile(r"^#\s*\d+\s*#\s*(0[xX][0-9a-fA-F]+|\d+)\s*#")
_GFX_MODULE_TOKENS = ("d3d11", "dxgi", "d3d12", "nvwgf2umx", "amdxc", "atidxx", "nvlddmkm", "nvd3dumx")
_PROC_PID_RE = re.compile(r"^(.*?)\s*\(\s*(\d+)\s*\)$")
_HEX_ADDR_RE = re.compile(r"^0x[0-9a-fA-F]+$")
_ODT_ETW_RE = re.compile(
    r"ODT_ETW\|kind=(?P<kind>[^|]*)\|qpc=(?P<qpc>-?\d+)\|frame=(?P<frame>-?\d+)"
    r"\|phase=(?P<phase>-?\d+)\|settle=(?P<settle>\d+)\|detail=(?P<detail>.*)"
)
_UNKNOWN_TOKENS = {"", "unknown", '"unknown"', "***unknown***", "?", "jit"}


def is_noise_symbol(symbol: str, module: str = "") -> bool:
    """Return True if a sample belongs to WPR stack-walk overhead or Alt-Tab focus bursts."""
    combined = f"{module}!{symbol}" if module else symbol
    for tok in NOISE_SYMBOLS:
        if tok in combined:
            return True
    return False


def start_wpr(
    wprp_path: Path = WPRP_PATH,
    profile: str = WPR_PROFILE_NAME,
) -> dict[str, Any]:
    """Start WPR tracing with the lean EFT CPU profile; degrade cleanly if not elevated."""
    wprp = Path(wprp_path)
    if not wprp.is_file():
        return {"ok": False, "started": False, "warning": f"WPR profile not found: {wprp}"}

    cmd = [find_wpr_exe(), "-start", f"{wprp}!{profile}", "-filemode"]
    try:
        res = subprocess.run(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=30,
            creationflags=_CREATE_NO_WINDOW,
            check=False,
        )
    except FileNotFoundError:
        return {"ok": False, "started": False, "warning": "wpr.exe not found on PATH; skipping ETW capture."}
    except Exception as exc:
        return {"ok": False, "started": False, "warning": f"Failed to start WPR: {exc}"}

    if res.returncode == 0:
        return {"ok": True, "started": True, "warning": None}

    combined = f"{res.stdout}\n{res.stderr}".strip()
    low = combined.lower()
    if any(k in low for k in ("0xc5583001", "0x80070005", "administrator", "elevated", "access is denied")):
        warn = (
            "WPR requires Administrator privileges (continuing without ETW trace). "
            "Run terminal elevated for full native + JIT CPU stacks."
        )
    elif "already running" in low or "0xc5583000" in low:
        warn = (
            "A WPR recording session is already running (run `wpr -cancel` to clear it); "
            "continuing without ETW trace."
        )
    else:
        first_line = next((ln.strip() for ln in combined.splitlines() if ln.strip()), f"exit {res.returncode}")
        warn = f"WPR start failed ({first_line}); continuing without ETW trace."
    return {"ok": False, "started": False, "warning": warn, "returncode": res.returncode}


def stop_wpr(etl_path: Path, timeout: int = 120) -> dict[str, Any]:
    """Stop active WPR session and merge trace to etl_path."""
    etl = Path(etl_path)
    etl.parent.mkdir(parents=True, exist_ok=True)
    try:
        res = subprocess.run(
            [find_wpr_exe(), "-stop", str(etl)],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
            creationflags=_CREATE_NO_WINDOW,
            check=False,
        )
    except Exception as exc:
        return {"ok": False, "etl_path": str(etl), "warning": f"WPR stop failed: {exc}"}

    if res.returncode == 0 and etl.is_file():
        return {"ok": True, "etl_path": str(etl), "warning": None}

    combined = f"{res.stdout}\n{res.stderr}".strip()
    first_line = next((ln.strip() for ln in combined.splitlines() if ln.strip()), f"exit {res.returncode}")
    return {"ok": False, "etl_path": str(etl), "warning": f"WPR stop failed ({first_line})."}


def cancel_wpr() -> None:
    """Best-effort cancel of an active WPR session on abort."""
    try:
        subprocess.run(
            [find_wpr_exe(), "-cancel"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=15,
            creationflags=_CREATE_NO_WINDOW,
            check=False,
        )
    except Exception:
        pass


def _run_xperf(
    args: list[str],
    *,
    symbols: bool = False,
    symbols_path: str | None = None,
    timeout: int = 360,
) -> subprocess.CompletedProcess[str]:
    """Run xperf.exe with mandatory -quiet flag and strictly offline _NT_SYMBOL_PATH."""
    env = os.environ.copy()
    if symbols:
        env["_NT_SYMBOL_PATH"] = symbols_path or resolve_symbols_path()
    cmd = [find_xperf_exe(), "-quiet", *args]
    try:
        return subprocess.run(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            env=env,
            timeout=timeout,
            creationflags=_CREATE_NO_WINDOW,
            check=False,
        )
    except FileNotFoundError as exc:
        return subprocess.CompletedProcess(
            cmd, returncode=127, stdout="", stderr=f"xperf executable not found: {exc}"
        )
    except subprocess.TimeoutExpired as exc:
        return subprocess.CompletedProcess(
            cmd, returncode=124, stdout="", stderr=f"xperf timed out after {timeout}s: {exc}"
        )
    except OSError as exc:
        return subprocess.CompletedProcess(
            cmd, returncode=126, stdout="", stderr=f"Failed to execute xperf: {exc}"
        )


def parse_cswitch_threads(
    csw_path: Path,
    *,
    process_name: str = EFT_PROCESS_NAME,
    pid: int | None = None,
) -> dict[str, Any]:
    """Parse `xperf -quiet -i trace.etl -o csw_t.txt -a cswitch -thread` output."""
    csw_path = Path(csw_path)
    by_pid: dict[int, list[tuple[int, int]]] = defaultdict(list)
    pid_totals: Counter[int] = Counter()
    target_lower = process_name.lower()

    if not csw_path.is_file():
        return {"pid": pid, "main_tid": None, "threads": [], "tid_to_role": {}}

    with csw_path.open("r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            parts = [p.strip() for p in line.split(",")]
            if len(parts) < 3:
                continue
            if not parts[0].isdigit() or not parts[2].isdigit():
                continue
            m = _PROC_PID_RE.match(parts[1])
            if not m:
                continue
            pname = m.group(1).strip().lower()
            row_pid = int(m.group(2))
            if pid is not None:
                if row_pid != pid:
                    continue
            elif target_lower not in pname:
                continue
            cpu_us = int(parts[0])
            tid = int(parts[2])
            by_pid[row_pid].append((tid, cpu_us))
            pid_totals[row_pid] += cpu_us

    chosen_pid = pid
    if chosen_pid is None and pid_totals:
        chosen_pid = pid_totals.most_common(1)[0][0]

    raw_threads = by_pid.get(chosen_pid, []) if chosen_pid is not None else []
    tid_totals: Counter[int] = Counter()
    for tid, us in raw_threads:
        tid_totals[tid] += us

    sorted_threads = sorted(tid_totals.items(), key=lambda kv: kv[1], reverse=True)
    main_tid = sorted_threads[0][0] if sorted_threads else None

    threads: list[dict[str, Any]] = []
    tid_to_role: dict[int, str] = {}
    for rank, (tid, cpu_us) in enumerate(sorted_threads):
        if rank == 0:
            role = "Main"
        elif rank == 1 and cpu_us > 0:
            role = "Render"
        elif cpu_us >= max(10_000, int((sorted_threads[0][1] if sorted_threads else 0) * 0.05)):
            role = "JobWorker"
        else:
            role = "Other"
        tid_to_role[tid] = role
        threads.append({"tid": tid, "cpu_us": cpu_us, "role": role})

    return {
        "pid": chosen_pid,
        "main_tid": main_tid,
        "threads": threads,
        "tid_to_role": tid_to_role,
    }


def classify_thread_roles(
    tid_to_role: dict[int, str],
    thread_starts: dict[int, str],
    tid_modules: dict[int, Counter[str]],
    tid_weights: Counter[int],
) -> dict[int, str]:
    """Refine Main / Render / JobWorker / Other classification using thread start & sampled modules."""
    refined = dict(tid_to_role)
    all_tids = set(refined) | set(thread_starts) | set(tid_weights)
    if not all_tids:
        return refined

    main_tid: int | None = None
    # Prefer the thread whose entry image is EscapeFromTarkov.exe!
    eft_start_tids = [t for t, st in thread_starts.items() if "escapefromtarkov.exe" in st.lower()]
    if eft_start_tids:
        main_tid = max(eft_start_tids, key=lambda t: tid_weights.get(t, 0))
    else:
        existing_main = [t for t, r in refined.items() if r == "Main"]
        if existing_main:
            main_tid = existing_main[0]
        elif tid_weights:
            main_tid = tid_weights.most_common(1)[0][0]

    cswitch_render_tids = [t for t, r in tid_to_role.items() if r == "Render" and t != main_tid]
    render_candidates: list[tuple[int, int]] = []
    explicit_render_tids: set[int] = set()
    for tid in all_tids:
        if tid == main_tid:
            refined[tid] = "Main"
            continue
        start_low = thread_starts.get(tid, "").lower()
        mods = tid_modules.get(tid, Counter())
        total_w = max(1, sum(mods.values()))
        gfx_hits = sum(
            w
            for m, w in mods.items()
            if any(k in m.lower() for k in _GFX_MODULE_TOKENS)
        )
        is_driver_start = any(k in start_low for k in ("nvwgf2umx", "nvgpucomp", "amdxc", "atidxx", "igd"))
        if "gfxdeviceworker" in start_low or "renderthread" in start_low:
            refined[tid] = "Render"
            explicit_render_tids.add(tid)
            render_candidates.append((tid, tid_weights.get(tid, 0) + 10**9))
        elif is_driver_start:
            refined[tid] = "Other"
        elif "unityplayer.dll" in start_low and gfx_hits / total_w >= 0.08:
            refined[tid] = "JobWorker"
            render_candidates.append((tid, tid_weights.get(tid, 0) + 10**6))
        elif (not start_low or "ntdll.dll" in start_low or "kernel32.dll" in start_low) and gfx_hits / total_w >= 0.08:
            if tid not in refined:
                refined[tid] = "Other"
            render_candidates.append((tid, tid_weights.get(tid, 0)))
        elif any(k in start_low for k in ("jobqueue", "jobworker", "workerthread")) and "ntdll.dll" not in start_low:
            refined[tid] = "JobWorker"
        elif "unityplayer.dll" in start_low:
            refined[tid] = "JobWorker"
        elif tid not in refined:
            refined[tid] = "Other"

    if render_candidates:
        best_render = max(render_candidates, key=lambda x: x[1])[0]
        for t in cswitch_render_tids:
            if t != best_render and t not in explicit_render_tids and refined.get(t) == "Render":
                refined[t] = "JobWorker" if tid_weights.get(t, 0) > 0 else "Other"
        refined[best_render] = "Render"
    elif cswitch_render_tids:
        best_csw_render = max(cswitch_render_tids, key=lambda t: tid_weights.get(t, 0))
        refined[best_csw_render] = "Render"

    return refined


def _is_unresolved_jit_candidate(module: str, symbol: str, raw_addr: str) -> bool:
    """Return True if a sample represents an unresolved user-mode JIT IP."""
    addr = (raw_addr or "").strip()
    if not _HEX_ADDR_RE.match(addr):
        return False
    try:
        val = int(addr, 16)
    except ValueError:
        return False
    # Exclude null and canonical kernel-mode addresses (high bit set).
    if val == 0 or val >= 0x0000800000000000:
        return False

    mod_low = (module or "").strip().lower()
    sym_low = (symbol or "").strip().lower()

    # Named PE module with an unresolved symbol (e.g. nvlddmkm.sys!"Unknown") is native, NOT Mono JIT.
    if mod_low and mod_low not in _UNKNOWN_TOKENS and not _HEX_ADDR_RE.match(mod_low):
        return False

    return sym_low in _UNKNOWN_TOKENS or _HEX_ADDR_RE.match(sym_low) is not None


def _split_depth0_comma(text: str) -> tuple[str, str]:
    """Split `t_start, img_fn` on the comma at `<>/()/[]` nesting depth 0."""
    angle = 0
    paren = 0
    bracket = 0
    in_quote = False
    prev = ""
    for idx, ch in enumerate(text):
        if ch == '"':
            in_quote = not in_quote
        elif not in_quote:
            if ch == "<":
                angle += 1
            elif ch == ">":
                if prev != "-" and angle > 0:
                    angle -= 1
            elif ch == "(":
                paren += 1
            elif ch == ")":
                if paren > 0:
                    paren -= 1
            elif ch == "[":
                bracket += 1
            elif ch == "]":
                if bracket > 0:
                    bracket -= 1
            elif ch == "," and angle == 0 and paren == 0 and bracket == 0:
                return (text[:idx].strip(), text[idx + 1 :].strip())
        prev = ch
    return ("", text.strip())


def _split_mod_sym(token: str) -> tuple[str, str, str, int]:
    """Split xperf `Module!Symbol` (or Mono rundown `!sym 0x0`, `!0xaddr`, or raw `0xaddr`).

    Returns (module, symbol, raw_addr, is_jit).
    """
    s = token.strip()
    if not s:
        return ("Unknown", "Unknown", "", 0)

    raw_addr = ""
    if "!" in s:
        mod, sym = s.split("!", 1)
        mod = mod.strip().strip('"')
        sym = sym.strip().strip('"')
        is_jit = 0
        if _HEX_ADDR_RE.match(sym):
            raw_addr = sym
        if not mod:
            if sym and sym.lower() not in _UNKNOWN_TOKENS and not _HEX_ADDR_RE.match(sym):
                mod = "MonoJIT"
                is_jit = 1
                sym = re.sub(r"\s+0x0+$", "", sym).strip() or sym
            else:
                mod = "Unknown"
        if not sym:
            sym = "Unknown"
        return (mod, sym, raw_addr, is_jit)

    clean = s.strip('"')
    if _HEX_ADDR_RE.match(clean):
        return ("Unknown", clean, clean, 0)
    return ("Unknown", clean, "", 0)


def parse_etw_samples(
    path: Path,
    *,
    target_pid: int | None = None,
    process_name: str = EFT_PROCESS_NAME,
    tid_to_role: dict[int, str] | None = None,
    qpc_origin: int | None = None,
    qpc_freq: int | None = None,
) -> tuple[list[dict[str, Any]], dict[int, str], list[dict[str, Any]]]:
    """
    Parse xperf profile/dumper text output into normalized sample rows.

    Supports all three formats transparently:
      1. xperf `-a dumper` lines:
         `SampledProfile, TimeStamp, Process (PID), ThreadID, PrgrmCtr, CPU, ThreadStart!Fn, Image!Fn, Count, Type`
      2. xperf `-a profile -detail` lines:
         `Process Name ( PID), Weight, Usage %, Module Name!Function Name`
      3. Compact per-sample `sym_prof.txt` lines:
         `qpc_ticks, tid, module!symbol[, raw_addr]` (with optional header)
    """
    path = Path(path)
    if not path.is_file():
        return ([], {}, [])

    freq = qpc_freq or get_qpc_frequency()
    role_map = dict(tid_to_role or {})
    proc_lower = process_name.lower()

    samples: list[dict[str, Any]] = []
    thread_starts: dict[int, str] = {}
    markers: list[dict[str, Any]] = []
    pending_raw_qpc: int | None = None

    with path.open("r", encoding="utf-8", errors="replace") as fh:
        for raw_line in fh:
            line = raw_line.strip()
            if not line:
                continue

            # Capture hardware 64-bit QPC prefix emitted by `xperf -a dumper -add_rawdata`:
            # `# <cpu> # 0x<64bit_qpc> # <rel_ns> # ...`
            if line.startswith("#"):
                m_raw = _RAWDATA_QPC_RE.match(line)
                if m_raw:
                    try:
                        pending_raw_qpc = int(m_raw.group(1), 0)
                    except ValueError:
                        pending_raw_qpc = None
                continue

            raw_qpc = pending_raw_qpc
            pending_raw_qpc = None

            # Capture embedded ODT_ETW calibration markers anywhere in dumper output.
            m_etw = _ODT_ETW_RE.search(line)
            if m_etw:
                parts = [p.strip() for p in line.split(",")]
                trace_us = int(parts[1]) if len(parts) > 1 and parts[1].lstrip("-").isdigit() else None
                markers.append(
                    {
                        "trace_us": trace_us,
                        "kind": m_etw.group("kind"),
                        "qpc_ticks": int(m_etw.group("qpc")),
                        "frame": int(m_etw.group("frame")),
                        "phase_idx": int(m_etw.group("phase")),
                        "is_settle": int(m_etw.group("settle")),
                        "detail": m_etw.group("detail").strip().strip('"'),
                    }
                )
                continue

            # Format 1: xperf `-a dumper` SampledProfile lines.
            # Fixed leading 6 fields + 2 trailing fields (Count, Type); mid holds `ThreadStart!Fn, Image!Fn`
            # where C++ template symbols may contain commas inside `<...>` or `(...)`.
            if line.startswith("SampledProfile,"):
                lead = line.split(",", 6)
                if len(lead) < 7:
                    continue
                ts_str = lead[1].strip()
                proc_str = lead[2].strip()
                tid_str = lead[3].strip()
                prgrm_ctr = lead[4].strip()
                rest = lead[6]
                if not ts_str.lstrip("-").isdigit():
                    continue
                m_proc = _PROC_PID_RE.match(proc_str)
                if not m_proc:
                    continue
                pname = m_proc.group(1).strip().lower()
                row_pid = int(m_proc.group(2))
                if target_pid is not None:
                    if row_pid != target_pid:
                        continue
                elif proc_lower not in pname:
                    continue

                ts_raw = int(ts_str)
                tid = int(tid_str) if tid_str.isdigit() else 0

                tail = rest.rsplit(",", 2)
                if len(tail) == 3:
                    mid, count_str, _sample_type = tail[0], tail[1].strip(), tail[2].strip()
                else:
                    mid, count_str = rest, "1"

                t_start, img_fn = _split_depth0_comma(mid)
                weight = max(1, int(count_str)) if count_str.isdigit() else 1

                if tid and t_start and tid not in thread_starts:
                    thread_starts[tid] = t_start

                mod, sym, parsed_addr, is_jit = _split_mod_sym(img_fn)
                raw_addr = prgrm_ctr if _HEX_ADDR_RE.match(prgrm_ctr) else parsed_addr
                noise = 1 if is_noise_symbol(sym, mod) else 0
                qpc_val = raw_qpc if (raw_qpc is not None and raw_qpc > 0) else (ts_raw if ts_raw >= 10**11 else 0)

                samples.append(
                    {
                        "ts_raw": ts_raw,
                        "qpc_ticks": qpc_val,
                        "tid": tid,
                        "thread_role": role_map.get(tid, "Other"),
                        "phase_idx": -1,
                        "module": mod,
                        "symbol": sym,
                        "raw_addr": raw_addr,
                        "is_jit": is_jit,
                        "is_noise": noise,
                        "weight": weight,
                    }
                )
                continue

            # Format 2: xperf `-a profile -detail` aggregated lines.
            parts = [p.strip() for p in line.split(",")]
            if len(parts) >= 4:
                m_proc = _PROC_PID_RE.match(parts[0])
                if m_proc and parts[1].isdigit():
                    pname = m_proc.group(1).strip().lower()
                    row_pid = int(m_proc.group(2))
                    if target_pid is not None:
                        if row_pid != target_pid:
                            continue
                    elif proc_lower not in pname:
                        continue
                    weight = max(1, int(parts[1]))
                    img_fn = ",".join(parts[3:]).strip()
                    mod, sym, raw_addr, is_jit = _split_mod_sym(img_fn)
                    noise = 1 if is_noise_symbol(sym, mod) else 0
                    samples.append(
                        {
                            "ts_raw": None,
                            "qpc_ticks": 0,
                            "tid": 0,
                            "thread_role": "Main",
                            "phase_idx": -1,
                            "module": mod,
                            "symbol": sym,
                            "raw_addr": raw_addr,
                            "is_jit": is_jit,
                            "is_noise": noise,
                            "weight": weight,
                        }
                    )
                    continue

            # Format 3: Compact per-sample lines `qpc_ticks, tid, module!symbol[, raw_addr]`
            if len(parts) >= 3 and parts[0].isdigit() and parts[1].isdigit():
                qpc_val = int(parts[0])
                tid = int(parts[1])
                mod, sym, parsed_addr, is_jit = _split_mod_sym(parts[2])
                raw_addr = parts[3].strip() if len(parts) > 3 and _HEX_ADDR_RE.match(parts[3].strip()) else parsed_addr
                noise = 1 if is_noise_symbol(sym, mod) else 0
                samples.append(
                    {
                        "ts_raw": qpc_val,
                        "qpc_ticks": qpc_val,
                        "tid": tid,
                        "thread_role": role_map.get(tid, "Other"),
                        "phase_idx": -1,
                        "module": mod,
                        "symbol": sym,
                        "raw_addr": raw_addr,
                        "is_jit": is_jit,
                        "is_noise": noise,
                        "weight": 1,
                    }
                )

    # Calibrate trace_us -> exact QPC ticks using ODT_ETW markers (or supplied qpc_origin).
    eff_origin = qpc_origin
    if eff_origin is None and markers:
        offsets = [
            mk["qpc_ticks"] - int(round(mk["trace_us"] * freq / 1_000_000.0))
            for mk in markers
            if mk.get("trace_us") is not None and mk.get("qpc_ticks", 0) > 0
        ]
        if offsets:
            offsets.sort()
            eff_origin = offsets[len(offsets) // 2]

    if eff_origin is not None:
        for s in samples:
            ts = s.get("ts_raw")
            if s["qpc_ticks"] == 0 and isinstance(ts, int):
                s["qpc_ticks"] = eff_origin + int(round(ts * freq / 1_000_000.0))

    # Refine thread roles when per-thread samples exist.
    tid_modules: dict[int, Counter[str]] = defaultdict(Counter)
    tid_weights: Counter[int] = Counter()
    for s in samples:
        if s["tid"] > 0:
            tid_modules[s["tid"]][s["module"]] += s["weight"]
            tid_weights[s["tid"]] += s["weight"]

    if tid_weights:
        refined_roles = classify_thread_roles(role_map, thread_starts, tid_modules, tid_weights)
        for s in samples:
            if s["tid"] > 0:
                s["thread_role"] = refined_roles.get(s["tid"], "Other")

    return (samples, thread_starts, markers)


def resolve_jit_samples(
    samples: list[dict[str, Any]],
    out_dir: Path,
    client: Any | None = None,
    *,
    chunk_size: int = 2000,
) -> dict[str, Any]:
    """Identify unresolved user-mode JIT hex IPs, query /jit/resolve live, and patch samples in-place."""
    out_dir = Path(out_dir)
    unique_addrs: list[str] = []
    seen: set[str] = set()

    for s in samples:
        if not s.get("is_jit") and _is_unresolved_jit_candidate(s["module"], s["symbol"], s["raw_addr"]):
            key = s["raw_addr"].lower()
            if key not in seen:
                seen.add(key)
                unique_addrs.append(s["raw_addr"])

    jit_info: dict[str, Any] = {
        "candidate_addresses": len(unique_addrs),
        "requested": 0,
        "found": 0,
        "resolved": {},
        "patched_samples": 0,
        "warning": None,
    }

    if not unique_addrs or client is None:
        if unique_addrs and client is None:
            jit_info["warning"] = "Live TelemetryClient unavailable; skipped /jit/resolve."
        return jit_info

    try:
        res = client.jit_resolve(unique_addrs, signature=False, chunk_size=chunk_size)
    except Exception as exc:
        jit_info["warning"] = f"Live /jit/resolve failed: {exc}"
        return jit_info

    resolved_raw = res.get("resolved", res.get("Resolved")) or {}
    resolved_lower = {
        str(k).strip().lower(): str(v).strip()
        for k, v in resolved_raw.items()
        if isinstance(v, str) and v.strip() and v.strip() != "?"
    }

    patched = 0
    for s in samples:
        if not s.get("is_jit") and _is_unresolved_jit_candidate(s["module"], s["symbol"], s["raw_addr"]):
            name = resolved_lower.get(s["raw_addr"].strip().lower())
            if name and name.startswith("NativeCave!"):
                cave_sym = name.split("!", 1)[1].strip() or s["raw_addr"]
                s["module"] = "NativeCave"
                s["symbol"] = cave_sym
                s["is_jit"] = 0
                s["is_noise"] = 1 if is_noise_symbol(cave_sym, "NativeCave") else 0
                patched += 1
            elif name and name.startswith("DynamicCode!"):
                dyn_sym = name.split("!", 1)[1].strip() or s["raw_addr"]
                s["module"] = "DynamicCode"
                s["symbol"] = dyn_sym
                s["is_jit"] = 0
            elif name:
                s["module"] = "MonoJIT"
                s["symbol"] = name
                s["is_jit"] = 1
                s["is_noise"] = 1 if is_noise_symbol(name, "MonoJIT") else 0
                patched += 1
            else:
                # Unresolved user-mode IP outside any PE module (VirtualAlloc code cave / trampoline):
                # tag as DynamicCode (is_jit=0) rather than falsely attributing it to MonoJIT.
                s["module"] = "DynamicCode"
                s["is_jit"] = 0

    jit_info["requested"] = int(res.get("requested", res.get("Requested", len(unique_addrs))))
    jit_info["found"] = int(res.get("found", res.get("Found", len(resolved_lower))))
    jit_info["resolved"] = resolved_raw
    jit_info["patched_samples"] = patched

    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "jit_symbols.json").write_text(
        json.dumps(
            {
                "requested": jit_info["requested"],
                "found": jit_info["found"],
                "patched_samples": patched,
                "resolved": resolved_raw,
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    return jit_info


def assign_phases(samples: list[dict[str, Any]], phases: list[dict[str, Any]] | dict[str, Any] | None) -> int:
    """Assign phase_idx to each sample using phases.json MeasureStartQpc..MeasureEndQpc windows."""
    if not phases:
        return 0
    phase_list = phases.get("phases", []) if isinstance(phases, dict) else phases
    windows: list[tuple[int, int, int]] = []
    for p in phase_list:
        if not isinstance(p, dict):
            continue
        idx = p.get("Index", p.get("index"))
        start = p.get("MeasureStartQpc", p.get("measure_start_qpc", 0))
        end = p.get("MeasureEndQpc", p.get("measure_end_qpc", 0))
        if idx is not None and start and end and end >= start:
            windows.append((int(start), int(end), int(idx)))

    if not windows:
        return 0

    windows.sort()
    mapped = 0
    for s in samples:
        q = int(s.get("qpc_ticks") or 0)
        if q <= 0:
            continue
        for start, end, idx in windows:
            if start <= q <= end:
                s["phase_idx"] = idx
                mapped += 1
                break
    return mapped


def write_etw_samples_csv(samples: list[dict[str, Any]], out_csv: Path) -> int:
    """Write normalized etw_samples.csv."""
    out_csv = Path(out_csv)
    out_csv.parent.mkdir(parents=True, exist_ok=True)
    with out_csv.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.writer(fh, lineterminator="\n")
        writer.writerow(ETW_SAMPLES_COLUMNS)
        for s in samples:
            writer.writerow(
                [
                    int(s.get("qpc_ticks") or 0),
                    int(s.get("tid") or 0),
                    str(s.get("thread_role") or "Other"),
                    int(s.get("phase_idx") if s.get("phase_idx") is not None else -1),
                    str(s.get("module") or "Unknown"),
                    str(s.get("symbol") or "Unknown"),
                    str(s.get("raw_addr") or ""),
                    int(s.get("is_jit") or 0),
                    int(s.get("is_noise") or 0),
                    int(s.get("weight") or 1),
                ]
            )
    return len(samples)


def _strip_tags(fragment: str) -> str:
    return html.unescape(re.sub(r"<[^>]+>", "", fragment)).strip()


def parse_butterfly_html(html_path: Path) -> dict[str, Any]:
    """
    Parse xperf `-a stack -butterfly` HTML (TblME, TblSI, TblSN, TblSE).

    Explicitly handles xperf's unclosed `<tr><tr class='fi|fu|fd'>` inside TblSN
    and subtracts WPR stack-walk and Alt-Tab focus noise from steady totals.
    """
    html_path = Path(html_path)
    if not html_path.is_file():
        return {}

    txt = html_path.read_text(encoding="utf-8", errors="replace")
    total_hits = 0
    modules_excl: list[dict[str, Any]] = []
    funcs: dict[tuple[str, str], dict[str, Any]] = {}
    by_name: dict[str, list[tuple[str, str]]] = defaultdict(list)

    m_me = re.search(r"<a id=['\"]TblME['\"]>.*?<table[^>]*>(.*?)</table>", txt, re.S)
    if m_me:
        for tr in re.findall(r"<tr[^>]*>(.*?)</tr>", m_me.group(1), re.S):
            tds = [_strip_tags(x) for x in re.findall(r"<td[^>]*>(.*?)</td>", tr, re.S)]
            if len(tds) >= 3 and tds[1].isdigit():
                hits = int(tds[1])
                total_hits += hits
                modules_excl.append(
                    {
                        "module": tds[0],
                        "excl_hits": hits,
                        "pct": _parse_pct(tds[2]),
                    }
                )

    m_si = re.search(r"<a id=['\"]TblSI['\"]>.*?<table[^>]*>(.*?)</table>", txt, re.S)
    if m_si:
        for tr in re.findall(r"<tr[^>]*>(.*?)</tr>", m_si.group(1), re.S):
            tds = [_strip_tags(x) for x in re.findall(r"<td[^>]*>(.*?)</td>", tr, re.S)]
            if len(tds) >= 3 and tds[1].isdigit():
                name = tds[0]
                uni_h = int(tds[1])
                rva_idx = next((i for i, t in enumerate(tds) if t.startswith("0x")), -1)
                rva = tds[rva_idx] if rva_idx >= 0 else ""
                key = (name, rva)
                entry = funcs.setdefault(
                    key,
                    {
                        "name": name,
                        "rva": rva,
                        "uni_hits": 0,
                        "multi_hits": 0,
                        "excl_hits": 0,
                        "callers": [],
                        "callees": [],
                    },
                )
                entry["uni_hits"] = uni_h
                if key not in by_name[name]:
                    by_name[name].append(key)

    # TblSN: handle unclosed `<tr><tr class='fi|fu|fd'>` inside tbody blocks.
    m_sn = re.search(r"<a id=['\"]TblSN['\"]>.*?<table[^>]*>(.*?)</table>", txt, re.S)
    if m_sn:
        cur_key: tuple[str, str] | None = None
        for m in re.finditer(r"<tr([^>]*)>(.*?)</tr>", m_sn.group(1), re.S):
            attrs = m.group(1)
            inner = m.group(2)
            if "<tr " in inner or "<tr>" in inner:
                sub = re.search(r"<tr([^>]*)>(.*)", inner, re.S)
                if sub:
                    attrs = sub.group(1)
                    inner = sub.group(2)
            tds = [_strip_tags(x) for x in re.findall(r"<td[^>]*>(.*?)</td>", inner, re.S)]
            if not tds:
                continue
            cls_m = re.search(r"class=['\"]([^'\"]+)['\"]", attrs)
            cls = cls_m.group(1) if cls_m else ""
            if not cls:
                if len(tds) >= 5 and tds[1].isdigit():
                    name = tds[0]
                    multi_h = int(tds[1])
                    excl_h = int(tds[4]) if tds[4].isdigit() else 0
                    rva = tds[5] if len(tds) > 5 and tds[5].startswith("0x") else ""
                    key = (name, rva)
                    entry = funcs.setdefault(
                        key,
                        {
                            "name": name,
                            "rva": rva,
                            "uni_hits": multi_h,
                            "multi_hits": multi_h,
                            "excl_hits": excl_h,
                            "callers": [],
                            "callees": [],
                        },
                    )
                    entry["multi_hits"] = multi_h
                    entry["excl_hits"] = excl_h
                    if key not in by_name[name]:
                        by_name[name].append(key)
                    cur_key = key
            elif cur_key and len(tds) >= 4 and tds[1].isdigit():
                row_name = tds[0].replace("\xa0", " ").strip()
                row_name = re.sub(r"^(-->|<--)\s*", "", row_name).strip()
                hits = int(tds[1])
                pct_tot = _parse_pct(tds[2])
                pct_fn = _parse_pct(tds[3])
                if cls == "fu":
                    funcs[cur_key]["callers"].append(
                        {"name": row_name, "hits": hits, "pct_total": pct_tot, "pct_func": pct_fn}
                    )
                elif cls == "fd":
                    funcs[cur_key]["callees"].append(
                        {"name": row_name, "hits": hits, "pct_total": pct_tot, "pct_func": pct_fn}
                    )
                elif cls == "fi":
                    funcs[cur_key]["excl_hits"] = hits

    m_se = re.search(r"<a id=['\"]TblSE['\"]>.*?<table[^>]*>(.*?)</table>", txt, re.S)
    if m_se:
        for tr in re.findall(r"<tr[^>]*>(.*?)</tr>", m_se.group(1), re.S):
            tds = [_strip_tags(x) for x in re.findall(r"<td[^>]*>(.*?)</td>", tr, re.S)]
            if len(tds) >= 3 and tds[1].isdigit():
                name = tds[0]
                excl_h = int(tds[1])
                incl_h = int(tds[3]) if len(tds) > 3 and tds[3].isdigit() else excl_h
                rva_idx = next((i for i, t in enumerate(tds) if t.startswith("0x")), -1)
                rva = tds[rva_idx] if rva_idx >= 0 else ""
                key = (name, rva)
                entry = funcs.setdefault(
                    key,
                    {
                        "name": name,
                        "rva": rva,
                        "uni_hits": incl_h,
                        "multi_hits": incl_h,
                        "excl_hits": excl_h,
                        "callers": [],
                        "callees": [],
                    },
                )
                entry["excl_hits"] = excl_h
                if entry["uni_hits"] == 0:
                    entry["uni_hits"] = incl_h
                if key not in by_name[name]:
                    by_name[name].append(key)

    def _sum_symbol(substr: str) -> tuple[int, list[dict[str, Any]]]:
        hits = 0
        callers: list[dict[str, Any]] = []
        for entry in funcs.values():
            if substr in entry["name"]:
                hits += int(entry.get("uni_hits") or entry.get("excl_hits") or 0)
                callers.extend(entry.get("callers") or [])
        return hits, callers

    etw_noise, _ = _sum_symbol("EtwpTraceStackWalk")
    act_noise, _ = _sum_symbol("PlayerWindowActivated")
    sme_hits, sme_callers = _sum_symbol("SendMessageToEveryone")
    # Avoid double-counting SendMessageToEveryone when called under PlayerWindowActivated.
    sme_under_focus = any("PlayerWindowActivated" in c.get("name", "") for c in sme_callers)
    focus_noise = max(act_noise, sme_hits) if (sme_under_focus or act_noise == 0) else act_noise
    noise_total = min(total_hits, etw_noise + focus_noise) if total_hits else (etw_noise + focus_noise)
    steady_hits = max(0, total_hits - noise_total)

    all_funcs = list(funcs.values())
    non_noise_funcs = [f for f in all_funcs if not is_noise_symbol(f["name"])]
    top_incl = sorted(non_noise_funcs, key=lambda f: (-f["uni_hits"], -f["excl_hits"]))[:40]
    top_excl = sorted(non_noise_funcs, key=lambda f: (-f["excl_hits"], -f["uni_hits"]))[:40]

    for lst in (top_incl, top_excl):
        for f in lst:
            f["callers"] = sorted(f["callers"], key=lambda c: -c["hits"])[:6]
            f["callees"] = sorted(f["callees"], key=lambda c: -c["hits"])[:6]

    return {
        "source_html": html_path.name,
        "total_hits": total_hits,
        "noise_hits": noise_total,
        "steady_hits": steady_hits,
        "noise_breakdown": {
            "EtwpTraceStackWalk": etw_noise,
            "PlayerWindowActivated": act_noise,
            "SendMessageToEveryone": sme_hits,
        },
        "modules_excl": sorted(modules_excl, key=lambda m: -m["excl_hits"])[:25],
        "top_inclusive": top_incl,
        "top_exclusive": top_excl,
    }


def _parse_pct(raw: str) -> float:
    try:
        return float(raw.strip().rstrip("%"))
    except ValueError:
        return 0.0


def process_sym_prof(
    sym_prof_path: Path,
    out_dir: Path,
    *,
    client: Any | None = None,
    pid: int | None = None,
    phases: list[dict[str, Any]] | dict[str, Any] | None = None,
    tid_to_role: dict[int, str] | None = None,
    qpc_freq: int | None = None,
    qpc_origin: int | None = None,
    butterfly_html_path: Path | None = None,
) -> dict[str, Any]:
    """Process an existing sym_prof / dumper text file into etw_samples.csv + jit_symbols.json + butterfly."""
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    samples, thread_starts, markers = parse_etw_samples(
        Path(sym_prof_path),
        target_pid=pid,
        tid_to_role=tid_to_role,
        qpc_origin=qpc_origin,
        qpc_freq=qpc_freq,
    )

    jit_info = resolve_jit_samples(samples, out_dir, client=client)
    mapped_phases = assign_phases(samples, phases)
    out_csv = out_dir / "etw_samples.csv"
    write_etw_samples_csv(samples, out_csv)

    butterfly_data: dict[str, Any] = {}
    if butterfly_html_path and Path(butterfly_html_path).is_file():
        butterfly_data = parse_butterfly_html(Path(butterfly_html_path))
        if butterfly_data:
            (out_dir / "etw_butterfly.json").write_text(
                json.dumps(butterfly_data, indent=2),
                encoding="utf-8",
            )

    noise_count = sum(s["weight"] for s in samples if s["is_noise"])
    total_weight = sum(s["weight"] for s in samples)
    main_tid_weights: Counter[int] = Counter()
    for s in samples:
        if int(s.get("tid") or 0) > 0 and s.get("thread_role") == "Main":
            main_tid_weights[int(s["tid"])] += int(s.get("weight") or 1)
    refined_main_tid = main_tid_weights.most_common(1)[0][0] if main_tid_weights else None

    return {
        "ok": True,
        "samples_csv": str(out_csv),
        "sample_rows": len(samples),
        "total_weight": total_weight,
        "noise_weight": noise_count,
        "mapped_phases": mapped_phases,
        "markers_found": len(markers),
        "threads_seen": len(thread_starts),
        "main_tid": refined_main_tid,
        "jit": jit_info,
        "butterfly_json": str(out_dir / "etw_butterfly.json") if butterfly_data else None,
    }


def _extract_first_odt_etw_qpc(etl: Path) -> int | None:
    """Return the raw 64-bit hardware QPC of the first ODT-SPT-Telemetry marker in etl, or None."""
    r = _run_xperf(
        [
            "-i",
            str(etl),
            "-a",
            "dumper",
            "-add_rawdata",
            "-provider",
            _ODT_ETW_PROVIDER,
        ],
        symbols=False,
        timeout=60,
    )
    if r.returncode != 0:
        return None
    last_rawdata_qpc: int | None = None
    for line in (r.stdout or "").splitlines():
        s = line.strip()
        if not s:
            continue
        m = _RAWDATA_QPC_RE.match(s)
        if m:
            try:
                last_rawdata_qpc = int(m.group(1), 0)
            except ValueError:
                last_rawdata_qpc = None
            continue
        low = s.lower()
        if "6b7e4f12-9c3a-4d88-b21e-0d77e1e00001" in low and "unknownevent/crimson" in low:
            if last_rawdata_qpc is not None:
                return last_rawdata_qpc
    return None


def align_mono_qpc_if_needed(
    cap_dir: Path,
    etl_path: Path,
    *,
    phases: list[dict[str, Any]] | dict[str, Any] | None = None,
    qpc_freq: int | None = None,
) -> int:
    """
    If a capture was recorded by an older plugin build using Mono's process-relative
    Stopwatch.GetTimestamp() instead of raw hardware QPC, detect the exact offset via the
    first ODT-SPT-Telemetry ETW marker and shift frames.csv / phases.json / events.jsonl.
    Returns the applied QPC offset (0 when already hardware-aligned).
    """
    freq = qpc_freq or get_qpc_frequency()
    events_path = cap_dir / "events.jsonl"
    if not events_path.is_file():
        return 0

    ev_start_qpc: int | None = None
    try:
        for line in events_path.read_text(encoding="utf-8-sig").splitlines():
            if not line.strip():
                continue
            obj = json.loads(line)
            if obj.get("Kind") in ("capture_start", "bench_phase_start"):
                q = obj.get("QpcTicks")
                if isinstance(q, int) and q > 0:
                    ev_start_qpc = q
                    break
    except Exception:
        return 0

    if ev_start_qpc is None:
        return 0

    etl_qpc = _extract_first_odt_etw_qpc(etl_path)
    if etl_qpc is None:
        return 0

    offset = etl_qpc - ev_start_qpc
    # Hardware QPC and QpcClock.Now() agree within < 1 ms; only shift when clocks differ by > 60 s.
    if abs(offset) <= 60 * freq:
        return 0

    threshold = etl_qpc - 30 * freq

    # Shift frames.csv
    frames_path = cap_dir / "frames.csv"
    if frames_path.is_file() and frames_path.stat().st_size > 0:
        tmp = cap_dir / "frames.csv.qpc_tmp"
        with frames_path.open("r", encoding="utf-8-sig", newline="") as fin, tmp.open(
            "w", encoding="utf-8", newline=""
        ) as fout:
            reader = csv.reader(fin)
            writer = csv.writer(fout, lineterminator="\n")
            hdr = next(reader, None)
            if hdr:
                writer.writerow(hdr)
                for row in reader:
                    if row:
                        try:
                            v = int(row[0])
                            if v < threshold:
                                row[0] = str(v + offset)
                        except ValueError:
                            pass
                        writer.writerow(row)
        tmp.replace(frames_path)

    # Shift phases.json and in-memory phases object
    def _shift_phase_list(obj: Any) -> None:
        plist = obj.get("phases") if isinstance(obj, dict) else obj
        if not isinstance(plist, list):
            return
        for p in plist:
            if not isinstance(p, dict):
                continue
            for k in list(p.keys()):
                if "qpc" in k.lower() and isinstance(p[k], int) and 0 < p[k] < threshold:
                    p[k] += offset

    phases_path = cap_dir / "phases.json"
    if phases_path.is_file():
        try:
            raw_p = json.loads(phases_path.read_text(encoding="utf-8-sig"))
            _shift_phase_list(raw_p)
            phases_path.write_text(json.dumps(raw_p, indent=2), encoding="utf-8")
        except Exception:
            pass
    if phases is not None:
        _shift_phase_list(phases)

    # Shift events.jsonl
    try:
        out_lines = []
        for line in events_path.read_text(encoding="utf-8-sig").splitlines():
            if not line.strip():
                continue
            obj = json.loads(line)
            if isinstance(obj.get("QpcTicks"), int) and 0 < obj["QpcTicks"] < threshold:
                obj["QpcTicks"] += offset
            out_lines.append(json.dumps(obj, separators=(",", ":")))
        events_path.write_text("\n".join(out_lines) + ("\n" if out_lines else ""), encoding="utf-8")
    except Exception:
        pass

    return offset


def process_etl(
    etl_path: Path,
    out_dir: Path,
    *,
    client: Any | None = None,
    pid: int | None = None,
    phases: list[dict[str, Any]] | dict[str, Any] | None = None,
    qpc_freq: int | None = None,
    qpc_origin: int | None = None,
    symbols_path: str | None = None,
) -> dict[str, Any]:
    """
    Post-process a WPR .etl trace using xperf -quiet (strictly offline symbols),
    resolve live Mono JIT symbols via TelemetryClient, map phases, strip noise,
    and emit etw_samples.csv + etw_butterfly.json.
    """
    symbols_path = symbols_path or resolve_symbols_path()
    etl = Path(etl_path)
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    if not etl.is_file():
        return {"ok": False, "warning": f"ETL trace not found: {etl}"}

    warnings: list[str] = []

    # 0. Auto-align legacy Mono process-relative Stopwatch ticks to hardware QPC if needed.
    aligned_offset = align_mono_qpc_if_needed(out_dir, etl, phases=phases, qpc_freq=qpc_freq)
    if aligned_offset:
        warnings.append(f"Auto-aligned Mono Stopwatch ticks to hardware QPC (offset={aligned_offset:+d} ticks).")

    # 1. Per-thread context-switch CPU totals -> locate EFT PID and initial main thread candidate.
    csw_path = out_dir / "csw_t.txt"
    r_csw = _run_xperf(["-i", str(etl), "-o", str(csw_path), "-a", "cswitch", "-thread"], symbols=False)
    if r_csw.returncode == 127:
        warnings.append(
            f"xperf.exe not found ({r_csw.stderr.strip()[:200]}); skipping ETW symbolization. "
            "Install Windows Performance Toolkit (Windows ADK) or set TELEM_XPERF_EXE."
        )
        return {
            "ok": False,
            "samples_csv": None,
            "sample_rows": 0,
            "total_weight": 0,
            "noise_weight": 0,
            "mapped_phases": 0,
            "markers_found": 0,
            "threads_seen": 0,
            "jit": {
                "candidate_addresses": 0,
                "requested": 0,
                "found": 0,
                "resolved": {},
                "patched_samples": 0,
                "warning": None,
            },
            "butterfly_json": None,
            "pid": pid,
            "main_tid": None,
            "threads": [],
            "warnings": warnings,
        }
    if r_csw.returncode != 0:
        warnings.append(f"xperf cswitch failed (rc={r_csw.returncode}): {r_csw.stderr.strip()[:200]}")

    csw_info = parse_cswitch_threads(csw_path, pid=pid)
    target_pid = pid if pid is not None else csw_info.get("pid")
    csw_main_tid = csw_info.get("main_tid")
    tid_to_role = csw_info.get("tid_to_role") or {}

    # 2. Per-sample timestamped dumper filtered to SampledProfile provider with hardware 64-bit QPC rawdata.
    dump_path = out_dir / "etw_dump.txt"
    r_dump = _run_xperf(
        [
            "-i",
            str(etl),
            "-symbols",
            "-o",
            str(dump_path),
            "-a",
            "dumper",
            "-add_rawdata",
            "-provider",
            _KERNEL_PERF_PROVIDER,
        ],
        symbols=True,
        symbols_path=symbols_path,
        timeout=300,
    )
    if r_dump.returncode != 0:
        warnings.append(f"xperf dumper failed (rc={r_dump.returncode}): {r_dump.stderr.strip()[:200]}")

    # 3. Parse per-sample dump (which runs classify_thread_roles()) and delete temporary etw_dump.txt immediately.
    result: dict[str, Any] | None = None
    try:
        if r_dump.returncode == 0 and dump_path.is_file() and dump_path.stat().st_size > 0:
            result = process_sym_prof(
                dump_path,
                out_dir,
                client=client,
                pid=target_pid,
                phases=phases,
                tid_to_role=tid_to_role,
                qpc_freq=qpc_freq,
                qpc_origin=qpc_origin,
                butterfly_html_path=None,
            )
    finally:
        if dump_path.is_file():
            try:
                dump_path.unlink()
            except OSError:
                pass

    # 4. Run `profile -detail` ONLY as a fallback when dumper fails or produces 0 EFT rows.
    if result is None or result["sample_rows"] == 0:
        sym_prof_path = out_dir / "sym_prof.txt"
        r_prof = _run_xperf(
            ["-i", str(etl), "-symbols", "-o", str(sym_prof_path), "-a", "profile", "-detail"],
            symbols=True,
            symbols_path=symbols_path,
        )
        if r_prof.returncode != 0:
            warnings.append(f"xperf profile -detail failed (rc={r_prof.returncode}): {r_prof.stderr.strip()[:200]}")
        result = process_sym_prof(
            sym_prof_path,
            out_dir,
            client=client,
            pid=target_pid,
            phases=phases,
            tid_to_role=tid_to_role,
            qpc_freq=qpc_freq,
            qpc_origin=qpc_origin,
            butterfly_html_path=None,
        )

    # 5. Main-thread butterfly HTML report using refined Main TID (falling back to cswitch main_tid).
    main_tid = (result.get("main_tid") if isinstance(result, dict) else None) or csw_main_tid
    butterfly_html = out_dir / "butterfly_main.html"
    if target_pid is not None and main_tid is not None:
        r_bf = _run_xperf(
            [
                "-i",
                str(etl),
                "-symbols",
                "-o",
                str(butterfly_html),
                "-a",
                "stack",
                "-butterfly",
                "5",
                "-pid",
                str(target_pid),
                "-tid",
                str(main_tid),
                "-event",
                "Profile",
            ],
            symbols=True,
            symbols_path=symbols_path,
        )
        if r_bf.returncode != 0:
            warnings.append(f"xperf butterfly failed (rc={r_bf.returncode}): {r_bf.stderr.strip()[:200]}")
        elif butterfly_html.is_file():
            bf_data = parse_butterfly_html(butterfly_html)
            if bf_data:
                bf_json_path = out_dir / "etw_butterfly.json"
                bf_json_path.write_text(json.dumps(bf_data, indent=2), encoding="utf-8")
                result["butterfly_json"] = str(bf_json_path)
                result["butterfly"] = bf_data

    result["pid"] = target_pid
    result["main_tid"] = main_tid
    result["threads"] = csw_info.get("threads", [])[:20]
    result["warnings"] = warnings
    return result
