"""Coordinated capture runner and lightweight 127.0.0.1:7778 watch daemon for Shift+F10 triggers."""

from __future__ import annotations

import ctypes
import json
import math
import re
import shutil
import socket
import struct
import sys
import threading
import time
from ctypes import wintypes
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any, Sequence
from urllib.parse import urlparse

from . import (
    DEFAULT_CAPTURES_DIR,
    DEFAULT_HOST,
    DEFAULT_PORT,
    DEFAULT_SPT_ROOT,
    DEFAULT_WATCH_PORT,
    EFT_PROCESS_NAME,
    WPRP_PATH,
    get_qpc_frequency,
)
from .bundle import build_bundle
from .client import TelemetryClient, TelemetryClientError
from .etw import cancel_wpr, process_etl, start_wpr, stop_wpr
from .harvester import harvest_all
from .presentmon import PresentMonSession, normalize_presentmon_csv
from .report import generate_report


_SNAPSHOT_DOMAIN_RE = re.compile(r"^[A-Za-z0-9_-]+$")
_WATCH_MAX_BODY_BYTES = 65536
_AF_INET = 2
_TCP_TABLE_OWNER_PID_LISTENER = 3
_ERROR_INSUFFICIENT_BUFFER = 122
_PROCESS_QUERY_LIMITED_INFORMATION = 0x1000


class _MIB_TCPROW_OWNER_PID(ctypes.Structure):
    _fields_ = [
        ("dwState", wintypes.DWORD),
        ("dwLocalAddr", wintypes.DWORD),
        ("dwLocalPort", wintypes.DWORD),
        ("dwRemoteAddr", wintypes.DWORD),
        ("dwRemotePort", wintypes.DWORD),
        ("dwOwningPid", wintypes.DWORD),
    ]


def validate_snapshot_domain(domain: str) -> str:
    """Validate a snapshot domain token so it can never traverse directories."""
    dom = str(domain or "").strip()
    if not _SNAPSHOT_DOMAIN_RE.match(dom):
        raise ValueError(f"Invalid snapshot domain {domain!r}; expected [A-Za-z0-9_-]+.")
    return dom


def safe_snapshot_path(snaps_dir: Path, domain: str) -> Path:
    """Build and verify a confined snapshot output path under snaps_dir."""
    dom = validate_snapshot_domain(domain)
    root = Path(snaps_dir).resolve()
    target = (root / f"{dom}.json").resolve()
    if not target.is_relative_to(root):
        raise ValueError(f"Snapshot path escapes snapshots directory: {domain!r}")
    return target


def _get_process_image_basename(pid: int) -> str | None:
    if sys.platform != "win32" or pid <= 0:
        return None
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    open_process = kernel32.OpenProcess
    open_process.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    open_process.restype = wintypes.HANDLE

    query_name = kernel32.QueryFullProcessImageNameW
    query_name.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    query_name.restype = wintypes.BOOL

    close_handle = kernel32.CloseHandle
    close_handle.argtypes = [wintypes.HANDLE]
    close_handle.restype = wintypes.BOOL

    handle = open_process(_PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not handle:
        return None
    try:
        buf_len = wintypes.DWORD(1024)
        buf = ctypes.create_unicode_buffer(buf_len.value)
        if not query_name(handle, 0, buf, ctypes.byref(buf_len)):
            return None
        full_path = buf.value
        return Path(full_path).name if full_path else None
    finally:
        close_handle(handle)


def verify_game_port_listener(port: int, expected_exe: str = EFT_PROCESS_NAME) -> int:
    """Verify that 127.0.0.1:<port> (or 0.0.0.0:<port>) is owned by expected_exe; return its PID."""
    if sys.platform != "win32":
        raise RuntimeError("Game port listener verification is only supported on Windows.")
    target_port = int(port)
    if target_port <= 0 or target_port > 65535:
        raise RuntimeError(f"Invalid game port: {port}")

    iphlpapi = ctypes.WinDLL("iphlpapi", use_last_error=True)
    get_tcp_table = iphlpapi.GetExtendedTcpTable
    get_tcp_table.argtypes = [
        ctypes.c_void_p,
        ctypes.POINTER(wintypes.DWORD),
        wintypes.BOOL,
        wintypes.ULONG,
        wintypes.DWORD,
        wintypes.ULONG,
    ]
    get_tcp_table.restype = wintypes.DWORD

    size = wintypes.DWORD(0)
    rc = get_tcp_table(None, ctypes.byref(size), False, _AF_INET, _TCP_TABLE_OWNER_PID_LISTENER, 0)
    if rc not in (0, _ERROR_INSUFFICIENT_BUFFER) or size.value < ctypes.sizeof(wintypes.DWORD):
        raise RuntimeError(f"GetExtendedTcpTable sizing failed (error={rc}).")

    buf: Any = None
    for _ in range(4):
        buf = (ctypes.c_ubyte * size.value)()
        rc = get_tcp_table(buf, ctypes.byref(size), False, _AF_INET, _TCP_TABLE_OWNER_PID_LISTENER, 0)
        if rc == 0:
            break
        if rc != _ERROR_INSUFFICIENT_BUFFER:
            raise RuntimeError(f"GetExtendedTcpTable failed (error={rc}).")
    else:
        raise RuntimeError("GetExtendedTcpTable failed after retries (table kept growing).")

    num_entries = ctypes.c_uint32.from_buffer(buf, 0).value
    row_size = ctypes.sizeof(_MIB_TCPROW_OWNER_PID)
    header_size = ctypes.sizeof(wintypes.DWORD)
    max_rows = max(0, (len(buf) - header_size) // row_size)
    count = min(int(num_entries), max_rows)

    loopback_pids: list[int] = []
    wildcard_pids: list[int] = []
    for idx in range(count):
        row = _MIB_TCPROW_OWNER_PID.from_buffer(buf, header_size + idx * row_size)
        local_port = socket.ntohs(row.dwLocalPort & 0xFFFF)
        if local_port != target_port:
            continue
        local_ip = socket.inet_ntoa(struct.pack("<I", row.dwLocalAddr))
        pid = int(row.dwOwningPid)
        if local_ip == "127.0.0.1":
            loopback_pids.append(pid)
        elif local_ip == "0.0.0.0":
            wildcard_pids.append(pid)

    candidate_pids = loopback_pids if loopback_pids else wildcard_pids
    if not candidate_pids:
        raise RuntimeError(f"No TCP listener found on 127.0.0.1:{target_port} or 0.0.0.0:{target_port}.")

    expected_low = expected_exe.strip().lower()
    matched_pid: int | None = None
    for pid in dict.fromkeys(candidate_pids):
        exe_name = _get_process_image_basename(pid)
        if exe_name is None or exe_name.lower() != expected_low:
            raise RuntimeError(
                f"Refused trigger: port {target_port} is owned by {exe_name or 'unknown process'} "
                f"(pid={pid}), expected {expected_exe}."
            )
        matched_pid = pid

    if matched_pid is None:
        raise RuntimeError(f"Unable to verify listener on port {target_port}.")
    return matched_pid


def is_headless_status(status_data: dict[str, Any] | None) -> bool:
    """Return True if /status (or status.json) indicates a FIKA / Unity headless client."""
    if not isinstance(status_data, dict):
        return False
    if status_data.get("is_headless"):
        return True
    inner = status_data.get("status")
    if isinstance(inner, dict) and inner.get("is_headless"):
        return True
    sys_info = status_data.get("system")
    if isinstance(sys_info, dict):
        if sys_info.get("is_headless"):
            return True
        if str(sys_info.get("gpu_api") or "").strip().lower() == "null":
            return True
    return False


def get_foreground_pid() -> int | None:
    """Return the PID owning the current Windows foreground window, or None if unavailable."""
    if sys.platform != "win32":
        return None
    try:
        user32 = ctypes.windll.user32
        hwnd = user32.GetForegroundWindow()
        if not hwnd:
            return None
        pid = ctypes.c_ulong(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        return int(pid.value) if pid.value else None
    except Exception:
        return None


def check_target_foreground(target_pid: int | None, *, label: str = "telem", log: Any = None) -> str | None:
    """Warn if EscapeFromTarkov.exe (target_pid) is not the foreground window when recording starts."""
    if not target_pid:
        return None
    fg_pid = get_foreground_pid()
    if fg_pid is None or fg_pid == int(target_pid):
        return None
    msg = (
        f"EscapeFromTarkov.exe (pid={target_pid}) is NOT the foreground window (foreground pid={fg_pid}) "
        "- unfocused runs can skew frametimes."
    )
    emit = log or (lambda text: print(text, flush=True))
    emit(f"[{label}] WARN: {msg}")
    return msg


def wait_pre_start_delay(
    delay_sec: float,
    *,
    label: str = "telem",
    stop_event: threading.Event | None = None,
    log: Any = None,
) -> bool:
    """Sleep before starting WPR/PresentMon/in-game capture so the user can Alt-Tab into EFT.

    Returns True if the full delay elapsed, or False if cancelled early via stop_event.
    """
    delay = float(delay_sec)
    if delay < 0:
        raise ValueError("delay must be >= 0")
    if delay <= 0:
        return True

    emit = log or (lambda msg: print(msg, flush=True))
    emit(f"[{label}] Starting in {delay:g}s - Alt-Tab into EscapeFromTarkov.exe (pass --delay 0 to skip)...")
    deadline = time.monotonic() + delay
    while True:
        rem = deadline - time.monotonic()
        if rem <= 0:
            return True
        step = min(0.5, rem)
        if stop_event is not None:
            if stop_event.wait(timeout=step):
                return False
        else:
            time.sleep(step)


def run_coordinated_capture(
    client: TelemetryClient,
    *,
    duration: float = 15.0,
    tag: str = "capture",
    pre_start_delay: float = 0.0,
    enable_player_loop: bool = True,
    enable_etw: bool = True,
    enable_presentmon: bool = True,
    enable_harvest: bool = True,
    snapshots: Sequence[str] = (),
    captures_dir: Path = DEFAULT_CAPTURES_DIR,
    spt_root: Path = DEFAULT_SPT_ROOT,
    wprp_path: Path = WPRP_PATH,
    confine_captures_dir: bool = False,
    stop_event: threading.Event | None = None,
    log: Any = None,
) -> dict[str, Any]:
    """Run a full synchronized capture: WPR + PresentMon -> in-game ring -> stop -> snapshots -> JIT + DuckDB + report."""
    emit = log or (lambda msg: print(msg, flush=True))
    warnings: list[str] = []
    snap_list = [validate_snapshot_domain(s) for s in snapshots if s and str(s).strip()]

    qpc_freq = get_qpc_frequency()
    status_data: dict[str, Any] = {}
    try:
        env = client.get_status_envelope()
        status_data = env.get("data") or {}
        if isinstance(env.get("qpc_freq"), int) and env["qpc_freq"] > 0:
            qpc_freq = env["qpc_freq"]
    except TelemetryClientError as exc:
        raise RuntimeError(f"ODT-Telemetry control plane unreachable: {exc}") from exc

    status_pid = status_data.get("pid") if isinstance(status_data.get("pid"), int) else None
    headless = is_headless_status(status_data)
    allowed_root = Path(captures_dir).resolve()
    raw_caps = str(status_data.get("captures_dir") or "").strip()
    if raw_caps:
        cand_root = Path(raw_caps).resolve()
        if confine_captures_dir and not cand_root.is_relative_to(allowed_root):
            raise RuntimeError(
                f"Refused captures_dir outside allowed captures root: {cand_root} (allowed: {allowed_root})"
            )
        captures_root = cand_root
    else:
        captures_root = allowed_root

    if headless:
        emit("[telem] Headless client detected: skipping PresentMon and foreground-window check")
        enable_presentmon = False

    if pre_start_delay and float(pre_start_delay) > 0:
        if not wait_pre_start_delay(float(pre_start_delay), label="telem", stop_event=stop_event, log=emit):
            raise RuntimeError("Capture cancelled during pre-start delay.")
        if not headless:
            fg_warn = check_target_foreground(status_pid, label="telem", log=emit)
            if fg_warn:
                warnings.append(fg_warn)

    pm_session = PresentMonSession()
    pm_active = False
    wpr_active = False
    cap_active = False
    staging_dir: Path | None = None
    staged_pm_csv: Path | None = None
    cap_dir: Path | None = None

    try:
        # Start PresentMon and WPR BEFORE capture_start() into a staging dir so the first frames are never missed.
        if enable_presentmon or enable_etw:
            stamp = datetime.now().strftime("%Y%m%d-%H%M%S_%f")
            staging_dir = captures_root / f"_staging_{stamp}"
            staging_dir.mkdir(parents=True, exist_ok=True)

        if enable_presentmon and staging_dir is not None:
            staged_pm_csv = staging_dir / "presentmon.csv"
            pm_res = pm_session.start(staged_pm_csv, pid=status_pid)
            pm_active = bool(pm_res.get("started"))
            if pm_res.get("warning"):
                warnings.append(pm_res["warning"])
                emit(f"[telem] WARN: {pm_res['warning']}")

        if enable_etw:
            wpr_res = start_wpr(wprp_path=wprp_path)
            wpr_active = bool(wpr_res.get("started"))
            if wpr_res.get("warning"):
                warnings.append(wpr_res["warning"])
                emit(f"[telem] WARN: {wpr_res['warning']}")

        cap = client.capture_start(tag=tag, enable_player_loop=enable_player_loop)
        cap_active = True
        raw_dir = str(cap.get("directory") or cap.get("Directory") or "").strip()
        if not raw_dir:
            raise RuntimeError(f"capture_start did not return a capture directory: {cap}")
        cap_dir = Path(raw_dir).resolve()
        if confine_captures_dir and not cap_dir.is_relative_to(allowed_root):
            raise RuntimeError(
                f"Refused capture directory outside allowed captures root: {cap_dir} (allowed: {allowed_root})"
            )
        cap_dir.mkdir(parents=True, exist_ok=True)
        emit(f"[telem] Capture started: {cap.get('id', cap_dir.name)} ({cap_dir})")

        # Wait for requested capture duration cleanly (Ctrl+C or stop_event stops early without losing data).
        wait_sec = max(0.5, float(duration))
        emit(f"[telem] Recording for {wait_sec:.1f}s...")
        deadline = time.monotonic() + wait_sec
        try:
            while True:
                if stop_event is not None and stop_event.is_set():
                    emit("[telem] Stop requested; stopping capture cleanly...")
                    break
                rem = deadline - time.monotonic()
                if rem <= 0:
                    break
                if stop_event is not None:
                    if stop_event.wait(timeout=min(0.25, rem)):
                        emit("[telem] Stop requested; stopping capture cleanly...")
                        break
                else:
                    time.sleep(min(0.25, rem))
        except KeyboardInterrupt:
            emit("[telem] Interrupted early; stopping capture cleanly...")

        stop_info = client.capture_stop()
        cap_active = False
        emit(f"[telem] Capture stopped ({stop_info.get('frame_count', '?')} frames).")

        if pm_active:
            pm_stop = pm_session.stop()
            pm_active = False
            if pm_stop.get("warning"):
                warnings.append(pm_stop["warning"])
                emit(f"[telem] WARN: {pm_stop['warning']}")
            if staged_pm_csv and staged_pm_csv.is_file():
                dest_pm_csv = cap_dir / "presentmon.csv"
                shutil.move(str(staged_pm_csv), str(dest_pm_csv))
                if dest_pm_csv.stat().st_size > 0:
                    norm = normalize_presentmon_csv(dest_pm_csv, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
                    emit(f"[telem] PresentMon normalized: {norm.get('rows', 0)} presents")
        if isinstance(pm_session.stderr_log_path, Path) and pm_session.stderr_log_path.is_file():
            try:
                shutil.move(str(pm_session.stderr_log_path), str(cap_dir / "presentmon_stderr.log"))
            except OSError as exc:
                warnings.append(f"Could not move presentmon_stderr.log: {exc}")

        etl_ready_path: Path | None = None
        if wpr_active:
            staged_etl = (staging_dir / "trace.etl") if staging_dir is not None else (cap_dir / "trace.etl")
            wpr_stop = stop_wpr(staged_etl)
            wpr_active = False
            if wpr_stop.get("ok") and staged_etl.is_file():
                dest_etl = cap_dir / "trace.etl"
                if staged_etl != dest_etl:
                    shutil.move(str(staged_etl), str(dest_etl))
                etl_ready_path = dest_etl
            elif wpr_stop.get("warning"):
                warnings.append(wpr_stop["warning"])
                emit(f"[telem] WARN: {wpr_stop['warning']}")

        # Collect domain snapshots AFTER capture_stop + PresentMon/WPR stop to avoid mid-capture hitches.
        if snap_list:
            snaps_dir = cap_dir / "snapshots"
            snaps_dir.mkdir(parents=True, exist_ok=True)
            for dom in snap_list:
                try:
                    snap_path = safe_snapshot_path(snaps_dir, dom)
                    snap_data = client.get_snapshot(dom)
                    snap_path.write_text(json.dumps(snap_data, indent=2), encoding="utf-8")
                    emit(f"[telem] Snapshot saved: snapshots/{dom}.json")
                except (TelemetryClientError, ValueError) as exc:
                    msg = f"Snapshot '{dom}' failed: {exc}"
                    warnings.append(msg)
                    emit(f"[telem] WARN: {msg}")

        stopped_early = bool(stop_event is not None and stop_event.is_set())

        if etl_ready_path is not None:
            if stopped_early:
                msg = "Stop requested; skipped xperf ETW post-processing (run `telem bundle` later to process trace.etl)."
                warnings.append(msg)
                emit(f"[telem] {msg}")
            else:
                # Wait briefly for async frames.csv write so QPC auto-alignment never races the plugin.
                deadline = time.monotonic() + 5.0
                frames_csv = cap_dir / "frames.csv"
                while time.monotonic() < deadline and (not frames_csv.is_file() or frames_csv.stat().st_size == 0):
                    time.sleep(0.05)
                emit(f"[telem] WPR trace saved ({etl_ready_path.name}); running xperf -quiet + live JIT resolve...")
                etw_info = process_etl(
                    etl_ready_path,
                    cap_dir,
                    client=client,
                    pid=status_pid,
                    qpc_freq=qpc_freq,
                )
                jit = etw_info.get("jit") or {}
                emit(
                    f"[telem] ETW processed: {etw_info.get('sample_rows', 0)} samples, "
                    f"JIT resolved {jit.get('found', 0)}/{jit.get('requested', 0)}"
                )
                for w in etw_info.get("warnings") or []:
                    warnings.append(w)
                if jit.get("warning"):
                    warnings.append(str(jit["warning"]))

        if enable_harvest:
            if stopped_early:
                msg = "Stop requested; skipped forensic log harvesting."
                warnings.append(msg)
                emit(f"[telem] {msg}")
            else:
                try:
                    harvest_all(cap_dir, spt_root=spt_root)
                    emit("[telem] Forensic logs/crashes/RaidReview harvested.")
                except Exception as exc:
                    msg = f"Harvester warning: {exc}"
                    warnings.append(msg)
                    emit(f"[telem] WARN: {msg}")

        manifest = build_bundle(
            cap_dir,
            qpc_freq=qpc_freq,
            metadata={
                "tag": tag,
                "is_headless": headless,
                "status_at_start": status_data,
                "warnings": warnings,
            },
        )
        rep = generate_report(cap_dir, rebuild_bundle=False)
        emit(f"[telem] Report ready: {rep['report_md']}")

        return {
            "capture_dir": str(cap_dir),
            "capture_id": manifest.get("capture_id"),
            "report_md": rep["report_md"],
            "report_json": rep["report_json"],
            "warnings": warnings,
            "manifest": manifest,
        }
    finally:
        if cap_active:
            try:
                client.capture_stop()
            except Exception:
                pass
        if wpr_active:
            cancel_wpr()
        if pm_active or getattr(pm_session, "proc", None) is not None:
            try:
                pm_session.stop()
            except Exception:
                pass
        if staging_dir is not None and staging_dir.exists():
            shutil.rmtree(staging_dir, ignore_errors=True)


def _is_allowed_loopback_host(host_header: str | None, expected_port: int) -> bool:
    raw = (host_header or "").strip()
    if not raw:
        return False
    port_part: str | None = None
    if raw.startswith("["):
        close = raw.find("]")
        if close <= 1:
            return False
        host_part = raw[1:close]
        if close < len(raw) - 1:
            if raw[close + 1] != ":":
                return False
            port_part = raw[close + 2 :]
    else:
        if raw.count(":") > 1:
            return False
        if ":" in raw:
            host_part, port_part = raw.split(":", 1)
        else:
            host_part = raw

    if host_part.lower() not in ("127.0.0.1", "localhost", "::1"):
        return False
    if port_part is not None:
        if not port_part.isdigit() or int(port_part) != int(expected_port):
            return False
    return True


def _is_allowed_loopback_referer(referer: str | None, expected_port: int) -> bool:
    raw = (referer or "").strip()
    if not raw:
        return True
    try:
        parsed = urlparse(raw)
    except Exception:
        return False
    if (parsed.scheme or "").lower() != "http":
        return False
    if (parsed.hostname or "").lower() not in ("127.0.0.1", "localhost", "::1"):
        return False
    return parsed.port == int(expected_port)


def _extract_media_type(content_type: str | None) -> str:
    raw = (content_type or "").strip()
    if not raw:
        return ""
    return raw.split(";", 1)[0].strip().lower()


def _validate_watch_request(handler: BaseHTTPRequestHandler, method: str, expected_port: int) -> tuple[int, str] | None:
    client_ip = (handler.client_address[0] if handler.client_address else "").strip()
    if client_ip and client_ip not in ("127.0.0.1", "::1", "::ffff:127.0.0.1"):
        return (403, "Only loopback requests (127.0.0.1 / ::1) are allowed.")

    if not _is_allowed_loopback_host(handler.headers.get("Host"), expected_port):
        return (403, "Rejected non-loopback Host header (DNS rebinding protection).")

    if (handler.headers.get("Origin") or "").strip():
        return (403, "Cross-origin browser requests (Origin header) are blocked.")

    sec_fetch_site = (handler.headers.get("Sec-Fetch-Site") or "").strip()
    if sec_fetch_site and sec_fetch_site.lower() != "none":
        return (403, f"Browser fetch requests with Sec-Fetch-Site '{sec_fetch_site}' are blocked.")

    referer = (handler.headers.get("Referer") or "").strip()
    if referer and not _is_allowed_loopback_referer(referer, expected_port):
        return (403, "Requests with a non-loopback Referer header are blocked.")

    if method == "OPTIONS":
        return (403, "CORS preflight requests are not allowed.")

    if method == "POST":
        media_type = _extract_media_type(handler.headers.get("Content-Type"))
        if media_type and media_type != "application/json":
            return (415, f"POST requests must use Content-Type: application/json (got '{media_type}').")

    return None


def create_watch_server(
    *,
    host: str = DEFAULT_HOST,
    port: int = DEFAULT_WATCH_PORT,
    game_port: int = DEFAULT_PORT,
    duration: float = 15.0,
    snapshots: Sequence[str] = ("shadows", "bots"),
    enable_etw: bool = True,
    enable_presentmon: bool = True,
    enable_harvest: bool = True,
    captures_dir: Path = DEFAULT_CAPTURES_DIR,
    spt_root: Path = DEFAULT_SPT_ROOT,
    verify_game_listener: bool = True,
) -> ThreadingHTTPServer:
    """Create a ThreadingHTTPServer listening on 127.0.0.1:<port> for Shift+F10 POST /trigger."""
    busy_lock = threading.Lock()
    stop_event = threading.Event()
    state: dict[str, Any] = {
        "busy": False,
        "last_report": None,
        "last_error": None,
        "active_worker": None,
    }
    default_snaps = tuple(validate_snapshot_domain(s) for s in snapshots if s and str(s).strip())

    def _run_job(req_payload: dict[str, Any]) -> None:
        try:
            if verify_game_listener:
                verify_game_port_listener(game_port)
            tag = str(req_payload.get("tag") or "hotkey")
            dur = float(req_payload.get("duration") if req_payload.get("duration") is not None else duration)
            snaps_raw = req_payload.get("snapshots")
            snaps = tuple(snaps_raw) if isinstance(snaps_raw, list) else default_snaps
            client = TelemetryClient(host=DEFAULT_HOST, port=game_port)
            res = run_coordinated_capture(
                client,
                duration=dur,
                tag=tag,
                enable_etw=enable_etw,
                enable_presentmon=enable_presentmon,
                enable_harvest=enable_harvest,
                snapshots=snaps,
                captures_dir=captures_dir,
                spt_root=spt_root,
                confine_captures_dir=True,
                stop_event=stop_event,
            )
            state["last_report"] = res["report_md"]
            state["last_error"] = None
            print(f"[watch] DONE -> {res['report_md']}", flush=True)
        except Exception as exc:
            state["last_error"] = str(exc)
            print(f"[watch] ERROR: {exc}", file=sys.stderr, flush=True)
        finally:
            state["active_worker"] = None
            state["busy"] = False
            busy_lock.release()

    class _WatchHandler(BaseHTTPRequestHandler):
        def setup(self) -> None:
            super().setup()
            self.request.settimeout(5.0)

        def log_message(self, fmt: str, *args: Any) -> None:
            return

        def _send_json(self, code: int, obj: dict[str, Any]) -> None:
            raw = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def _check_security(self, method: str) -> bool:
            bound_port = int(self.server.server_address[1])
            err = _validate_watch_request(self, method, bound_port)
            if err is not None:
                code, msg = err
                self._send_json(code, {"ok": False, "error": msg})
                return False
            return True

        def do_OPTIONS(self) -> None:
            self._check_security("OPTIONS")

        def do_GET(self) -> None:
            if not self._check_security("GET"):
                return
            if self.path.rstrip("/") in ("", "/health", "/status"):
                self._send_json(
                    200,
                    {
                        "ok": True,
                        "busy": state["busy"],
                        "captures_dir": str(captures_dir),
                        "last_report": state["last_report"],
                        "last_error": state["last_error"],
                    },
                )
            else:
                self._send_json(404, {"ok": False, "error": f"Not found: {self.path}"})

        def do_POST(self) -> None:
            if not self._check_security("POST"):
                return
            if self.path.rstrip("/") != "/trigger":
                self._send_json(404, {"ok": False, "error": f"Not found: {self.path}"})
                return

            raw_cl = self.headers.get("Content-Length")
            if raw_cl is None or not raw_cl.strip():
                length = 0
            else:
                try:
                    length = int(raw_cl.strip())
                except ValueError:
                    self._send_json(400, {"ok": False, "error": "Invalid Content-Length header."})
                    return
                if length < 0:
                    self._send_json(400, {"ok": False, "error": "Negative Content-Length header."})
                    return
            if length > _WATCH_MAX_BODY_BYTES:
                self._send_json(413, {"ok": False, "error": f"Request body too large (max {_WATCH_MAX_BODY_BYTES} bytes)."})
                return

            if length > 0 and _extract_media_type(self.headers.get("Content-Type")) != "application/json":
                self._send_json(415, {"ok": False, "error": "POST requests with a body must specify Content-Type: application/json."})
                return
            try:
                body_raw = self.rfile.read(length).decode("utf-8", errors="replace") if length > 0 else ""
            except OSError:
                self._send_json(400, {"ok": False, "error": "Failed reading request body."})
                return

            if body_raw.strip():
                try:
                    payload = json.loads(body_raw)
                except ValueError:
                    self._send_json(400, {"ok": False, "error": "Invalid JSON request body."})
                    return
                if not isinstance(payload, dict):
                    self._send_json(400, {"ok": False, "error": "Request body must be a JSON object."})
                    return
            else:
                payload = {}

            if "duration" in payload and payload["duration"] is not None:
                raw_dur = payload["duration"]
                if isinstance(raw_dur, bool):
                    self._send_json(400, {"ok": False, "error": "Invalid 'duration': must be a finite number in [0.5, 600.0]."})
                    return
                try:
                    dur_val = float(raw_dur)
                except (TypeError, ValueError):
                    self._send_json(400, {"ok": False, "error": "Invalid 'duration': must be a finite number in [0.5, 600.0]."})
                    return
                if not math.isfinite(dur_val) or dur_val < 0.5 or dur_val > 600.0:
                    self._send_json(400, {"ok": False, "error": "Invalid 'duration': must be finite and in [0.5, 600.0]."})
                    return
                payload["duration"] = dur_val

            if "snapshots" in payload and payload["snapshots"] is not None:
                snaps_raw = payload["snapshots"]
                if not isinstance(snaps_raw, list):
                    self._send_json(400, {"ok": False, "error": "Invalid 'snapshots': must be a list of domain strings."})
                    return
                validated_snaps: list[str] = []
                for item in snaps_raw:
                    if not isinstance(item, str):
                        self._send_json(400, {"ok": False, "error": "Invalid 'snapshots' entry: must be a string."})
                        return
                    try:
                        validated_snaps.append(validate_snapshot_domain(item))
                    except ValueError as exc:
                        self._send_json(400, {"ok": False, "error": str(exc)})
                        return
                payload["snapshots"] = validated_snaps

            if "tag" in payload and payload["tag"] is not None and not isinstance(payload["tag"], str):
                self._send_json(400, {"ok": False, "error": "Invalid 'tag': must be a string."})
                return

            if not busy_lock.acquire(blocking=False):
                self._send_json(409, {"ok": False, "error": "Capture already in progress"})
                return

            started_worker = False
            try:
                state["busy"] = True
                print(
                    f"[watch] Trigger received (map={payload.get('map', '?')}, tag={payload.get('tag', 'hotkey')})",
                    flush=True,
                )
                t = threading.Thread(target=_run_job, args=(payload,), daemon=False)
                state["active_worker"] = t
                t.start()
                started_worker = True
            finally:
                if not started_worker:
                    state["active_worker"] = None
                    state["busy"] = False
                    busy_lock.release()
            self._send_json(202, {"ok": True, "status": "accepted"})

    srv = ThreadingHTTPServer((host, int(port)), _WatchHandler)
    srv.daemon_threads = True
    srv.stop_event = stop_event  # type: ignore[attr-defined]
    srv.get_active_worker = lambda: state["active_worker"]  # type: ignore[attr-defined]
    return srv


def run_watch_server(**kwargs: Any) -> int:
    """Start watch daemon and block until Ctrl+C (gracefully stopping any active capture on exit)."""
    srv = create_watch_server(**kwargs)
    stop_event: threading.Event = getattr(srv, "stop_event")
    get_active_worker = getattr(srv, "get_active_worker")
    host, port = srv.server_address
    print(
        f"[watch] Listening on http://{host}:{port}/trigger "
        f"(duration={kwargs.get('duration', 15.0)}s, snapshots={kwargs.get('snapshots', ('shadows', 'bots'))})",
        flush=True,
    )
    print("[watch] Press Shift+F10 in EFT to trigger a zero-Alt-Tab deep capture. Ctrl+C to stop.", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n[watch] Shutting down...", flush=True)
        stop_event.set()
    finally:
        stop_event.set()
        srv.server_close()
        worker = get_active_worker()
        if worker is not None and worker.is_alive():
            print("[watch] Waiting for active capture to stop EFT/WPR/PresentMon cleanly...", flush=True)
            worker.join(timeout=30.0)
    return 0
