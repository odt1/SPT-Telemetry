"""Command-line interface for SPT-Telemetry (`telem.ps1` / `python tools/telem/cli.py`)."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from datetime import datetime
from pathlib import Path
from typing import Any

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
    __package__ = "telem"

from . import (
    DEFAULT_CAPTURES_DIR,
    DEFAULT_HOST,
    DEFAULT_PORT,
    DEFAULT_SPT_ROOT,
    DEFAULT_WATCH_PORT,
    EFT_PROCESS_NAME,
    WPRP_PATH,
    __version__,
    find_duckdb_exe,
    find_presentmon_exe,
    find_wpr_exe,
    find_xperf_exe,
    get_qpc_frequency,
    is_admin,
    resolve_default_captures_dir,
    resolve_default_spt_root,
    resolve_symbols_path,
)
from .bundle import build_bundle, run_duckdb_sql
from .client import TelemetryClient, TelemetryClientError, _resolve_spec_body
from .compare import compare_captures
from .etw import cancel_wpr, process_etl, start_wpr, stop_wpr
from .harvester import harvest_all
from .presentmon import PresentMonSession, normalize_presentmon_csv
from .report import generate_report
from .smoke import run_smoke_suite
from .triage import run_triage
from .watch import (
    check_target_foreground,
    is_headless_status,
    run_coordinated_capture,
    run_watch_server,
    safe_snapshot_path,
    validate_snapshot_domain,
    wait_pre_start_delay,
)

DEFAULT_PRE_START_DELAY_SEC = 3.0
_LATEST_ALIAS_RE = re.compile(r"^latest(?:~(\d+))?$", re.IGNORECASE)
_ZIP_MAX_ENTRIES = 500
_ZIP_MAX_ENTRY_BYTES = 128 * 1024 * 1024
_ZIP_MAX_TOTAL_BYTES = 512 * 1024 * 1024
_ZIP_CHUNK_BYTES = 65536
_WINDOWS_RESERVED_NAMES = frozenset(
    {"CON", "PRN", "AUX", "NUL"}
    | {f"COM{i}" for i in range(1, 10)}
    | {f"LPT{i}" for i in range(1, 10)}
)


def _maybe_beep(enabled: bool, *, freq_hz: int = 880, duration_ms: int = 150) -> None:
    if not enabled or sys.platform != "win32":
        return
    try:
        import winsound

        winsound.Beep(int(freq_hz), int(duration_ms))
    except Exception:
        pass


def _find_extracted_capture_root(base_dir: Path) -> Path | None:
    if (base_dir / "frames.csv").is_file():
        return base_dir
    if not base_dir.is_dir():
        return None
    children = [p for p in base_dir.iterdir() if p.is_dir() and p.name != "__MACOSX"]
    if len(children) == 1 and (children[0] / "frames.csv").is_file():
        return children[0]
    return None


def _zip_source_matches(dir_path: Path, expected: dict[str, Any]) -> bool:
    marker = dir_path / ".zip_source.json"
    if not marker.is_file():
        return False
    try:
        actual = json.loads(marker.read_text(encoding="utf-8"))
    except Exception:
        return False
    return (
        isinstance(actual, dict)
        and actual.get("zip_name") == expected["zip_name"]
        and actual.get("zip_size") == expected["zip_size"]
        and actual.get("zip_mtime_ns") == expected["zip_mtime_ns"]
    )


def _validate_zip_entry_parts(parts: list[str], raw_filename: str) -> None:
    if not parts:
        raise ValueError(f"Unsafe empty zip entry path rejected: {raw_filename!r}")
    for seg in parts:
        if seg == ".." or ":" in seg or "\x00" in seg:
            raise ValueError(f"Unsafe zip entry path rejected: {raw_filename!r}")
        base = seg.rstrip(" .").split(".", 1)[0].upper()
        if base in _WINDOWS_RESERVED_NAMES:
            raise ValueError(f"Unsafe Windows reserved filename in zip rejected: {raw_filename!r}")


def _extract_capture_zip(zip_path: Path) -> Path:
    """Safely extract a shared F10 replay .zip archive into a sibling directory (zip-slip, ADS, reserved-name, and bomb protected)."""
    resolved_zip = zip_path.resolve()
    if not zipfile.is_zipfile(resolved_zip):
        raise ValueError(f"Not a valid zip archive: {resolved_zip}")

    st = resolved_zip.stat()
    source_meta = {
        "zip_name": resolved_zip.name,
        "zip_size": st.st_size,
        "zip_mtime_ns": st.st_mtime_ns,
    }
    sig_str = f"{source_meta['zip_name']}|{source_meta['zip_size']}|{source_meta['zip_mtime_ns']}"
    hash8 = hashlib.sha256(sig_str.encode("utf-8")).hexdigest()[:8]

    preferred = resolved_zip.parent / resolved_zip.stem
    if preferred.is_dir() and _zip_source_matches(preferred, source_meta):
        existing_root = _find_extracted_capture_root(preferred)
        if existing_root is not None:
            return existing_root.resolve()

    hashed_dest = resolved_zip.parent / f"{resolved_zip.stem}_extracted_{hash8}"
    if hashed_dest.is_dir() and _zip_source_matches(hashed_dest, source_meta):
        existing_ext = _find_extracted_capture_root(hashed_dest)
        if existing_ext is not None:
            return existing_ext.resolve()

    if not preferred.exists():
        dest_dir = preferred
    elif not hashed_dest.exists():
        dest_dir = hashed_dest
    else:
        suffix = 2
        dest_dir = resolved_zip.parent / f"{resolved_zip.stem}_extracted_{hash8}_{suffix}"
        while dest_dir.exists():
            suffix += 1
            dest_dir = resolved_zip.parent / f"{resolved_zip.stem}_extracted_{hash8}_{suffix}"

    staging_dir = Path(tempfile.mkdtemp(prefix=f".{resolved_zip.stem}_extract_", dir=str(resolved_zip.parent)))
    staging_resolved = staging_dir.resolve()
    try:
        entry_count = 0
        total_bytes = 0
        with zipfile.ZipFile(resolved_zip, "r") as zf:
            for info in zf.infolist():
                if info.is_dir():
                    continue
                raw_name = info.filename.replace("\\", "/")
                if not raw_name or raw_name.endswith("/"):
                    continue
                entry_count += 1
                if entry_count > _ZIP_MAX_ENTRIES:
                    raise ValueError(f"Zip archive exceeds max entry count ({_ZIP_MAX_ENTRIES}): {resolved_zip.name}")
                parts = [p for p in raw_name.split("/") if p not in ("", ".")]
                _validate_zip_entry_parts(parts, info.filename)
                target = (staging_resolved / Path(*parts)).resolve()
                if not target.is_relative_to(staging_resolved):
                    raise ValueError(f"Zip entry escapes destination directory: {info.filename!r}")
                target.parent.mkdir(parents=True, exist_ok=True)
                entry_bytes = 0
                with zf.open(info, "r") as src, target.open("wb") as dst:
                    while True:
                        chunk = src.read(_ZIP_CHUNK_BYTES)
                        if not chunk:
                            break
                        entry_bytes += len(chunk)
                        total_bytes += len(chunk)
                        if entry_bytes > _ZIP_MAX_ENTRY_BYTES:
                            raise ValueError(
                                f"Zip entry exceeds max decompressed size ({_ZIP_MAX_ENTRY_BYTES} bytes): {info.filename!r}"
                            )
                        if total_bytes > _ZIP_MAX_TOTAL_BYTES:
                            raise ValueError(
                                f"Zip archive exceeds max total decompressed size ({_ZIP_MAX_TOTAL_BYTES} bytes): {resolved_zip.name}"
                            )
                        dst.write(chunk)

        (staging_resolved / ".zip_source.json").write_text(json.dumps(source_meta, indent=2), encoding="utf-8")
        staging_resolved.rename(dest_dir)
    except BaseException:
        shutil.rmtree(staging_dir, ignore_errors=True)
        raise

    cap_root = (_find_extracted_capture_root(dest_dir.resolve()) or dest_dir.resolve()).resolve()
    print(f"[telem] Extracted zip '{resolved_zip.name}' -> {cap_root}", flush=True)
    return cap_root


def _resolve_capture_dir(arg: str, captures_dir: Path) -> Path:
    """Resolve a capture directory, shared .zip archive, or `latest` / `latest~N` alias."""
    m = _LATEST_ALIAS_RE.match((arg or "").strip())
    if not m:
        candidate = Path(arg).resolve()
        if candidate.is_file() and candidate.suffix.lower() == ".zip":
            return _extract_capture_zip(candidate)
        return candidate
    offset = int(m.group(1) or 0)
    root = Path(captures_dir)
    if not root.is_dir():
        raise FileNotFoundError(f"Captures directory not found: {root}")
    candidates = sorted(
        (d for d in root.iterdir() if d.is_dir() and (d / "frames.csv").is_file()),
        key=lambda d: d.name,
        reverse=True,
    )
    if offset >= len(candidates):
        raise FileNotFoundError(f"Capture alias '{arg}' out of range (found {len(candidates)} captures in {root}).")
    chosen = candidates[offset].resolve()
    print(f"[telem] Resolved '{arg}' -> {chosen.name}", flush=True)
    return chosen


def _parse_phase_list(raw: str | None) -> list[int] | None:
    if not raw or not raw.strip():
        return None
    out: list[int] = []
    for part in raw.split(","):
        tok = part.strip()
        if not tok:
            continue
        out.append(int(tok))
    return out or None


def _non_negative_float(raw: str) -> float:
    try:
        val = float(raw)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"invalid float value: {raw!r}") from exc
    if not math.isfinite(val) or val < 0.0:
        raise argparse.ArgumentTypeError(f"value must be a finite number >= 0, got {raw!r}")
    return val


def _print_json(obj: Any) -> None:
    print(json.dumps(obj, indent=2, ensure_ascii=False))


def _load_json_file_or_stdin(file_arg: str) -> dict[str, Any]:
    """Read a JSON object from a filesystem path or '-' (stdin, quote-safe in Windows PS 5.1)."""
    if file_arg.strip() == "-":
        raw = sys.stdin.read()
        if not raw.strip():
            raise ValueError("No JSON received on stdin for `--file -`.")
        parsed = json.loads(raw.lstrip("\ufeff"))
    else:
        path = Path(file_arg)
        if not path.is_file():
            raise FileNotFoundError(f"JSON file not found: {file_arg}")
        parsed = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(parsed, dict):
        raise ValueError("JSON payload must be a JSON object.")
    return parsed


def _resolve_cli_spec(
    positional: str | None,
    file_arg: str | None,
    *,
    kind: str,
    append_json_ext: bool,
) -> tuple[dict[str, Any], str]:
    """Resolve CLI positional preset/path/inline-JSON or `--file <path|->` into a POST body + label."""
    if file_arg:
        body = _load_json_file_or_stdin(file_arg)
        label = str(body.get("name") or ("stdin" if file_arg.strip() == "-" else Path(file_arg).name))
        return (body, label)
    if not positional:
        raise ValueError(f"Provide a {kind} preset/path/JSON or `--file <path|->`.")
    if positional.strip() == "-":
        body = _load_json_file_or_stdin("-")
        label = str(body.get("name") or "stdin")
        return (body, label)
    body = _resolve_spec_body(positional, kind=kind, append_json_ext=append_json_ext)
    label = str(body.get("preset") or body.get("name") or positional)
    return (body, label)


def _parse_kv_params(pairs: list[str] | None) -> dict[str, str]:
    params: dict[str, str] = {}
    for item in pairs or []:
        if "=" in item:
            k, v = item.split("=", 1)
            params[k.strip()] = v.strip()
        elif item.strip():
            params[item.strip()] = "true"
    return params


def _wait_for_file_ready(path: Path, timeout_sec: float = 10.0) -> bool:
    deadline = time.monotonic() + timeout_sec
    last_size = -1
    stable_ticks = 0
    while time.monotonic() < deadline:
        if path.is_file():
            sz = path.stat().st_size
            if sz > 0 and sz == last_size:
                stable_ticks += 1
                if stable_ticks >= 2:
                    return True
            else:
                last_size = sz
                stable_ticks = 0
        time.sleep(0.15)
    return path.is_file() and path.stat().st_size > 0


def _probe_binary_version(exe: str, version_args: list[str]) -> tuple[bool, str | None, str | None]:
    resolved = shutil.which(exe) if not Path(exe).is_file() else str(Path(exe).resolve())
    if not resolved:
        return (False, None, None)
    try:
        res = subprocess.run(
            [resolved, *version_args],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=8,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            check=False,
        )
        text = (res.stdout or res.stderr or "").strip().splitlines()
        ver = text[0].strip() if text else None
        return (True, resolved, ver)
    except Exception:
        return (True, resolved, None)


def _require_remote_control(status_data: dict[str, Any] | None, command: str) -> None:
    """Fail fast before pre-start delays or WPR/PresentMon when remote control is disabled on the client."""
    if not isinstance(status_data, dict):
        return
    cp = status_data.get("control_plane")
    if isinstance(cp, dict) and cp.get("remote_control_enabled") is False:
        raise TelemetryClientError(
            f"Remote control is disabled on the game client. Enable 'Control Plane -> Enable Remote Control' "
            f"in BepInEx F12 config (or com.odt.telemetry.cfg) before running `telem {command}`.",
            status_code=403,
        )


def _extract_local_symbol_cache_dir(sym_path_spec: str) -> Path:
    """Parse semicolon-separated _NT_SYMBOL_PATH entries (srv*, cache*, or plain dir) for the local cache dir."""
    candidates: list[Path] = []
    for raw_entry in (sym_path_spec or "").split(";"):
        entry = raw_entry.strip()
        if not entry:
            continue
        low = entry.lower()
        if low.startswith(("srv*", "symsrv*")):
            parts = entry.split("*")
            start_idx = 2 if low.startswith("symsrv*") else 1
            for seg in parts[start_idx:]:
                s = seg.strip()
                if not s or s.lower().startswith(("http://", "https://")):
                    continue
                candidates.append(Path(s))
                break
        elif low.startswith("cache*"):
            parts = entry.split("*")
            if len(parts) >= 2 and parts[1].strip():
                candidates.append(Path(parts[1].strip()))
        elif not low.startswith(("http://", "https://")):
            candidates.append(Path(entry))

    for cand in candidates:
        if cand.is_dir():
            return cand
    return candidates[0] if candidates else Path(sym_path_spec)


def _cmd_doctor(args: argparse.Namespace, client: TelemetryClient) -> int:
    spt_root = Path(args.spt_root)
    captures_dir = Path(args.captures_dir)
    plugin_dir = spt_root / "BepInEx" / "plugins" / "ODT-Telemetry"
    plugin_dll = plugin_dir / "ODT-Telemetry.dll"
    alloc_prof_dll = plugin_dir / "OdtAllocProf.dll"
    hang_watch_dll = plugin_dir / "OdtHangWatch.dll"
    eft_exe = spt_root / EFT_PROCESS_NAME

    duck_found, duck_path, duck_ver = _probe_binary_version(find_duckdb_exe(), ["--version"])
    wpr_found, wpr_path, _ = _probe_binary_version(find_wpr_exe(), ["-help"])
    xperf_found, xperf_path, _ = _probe_binary_version(find_xperf_exe(), ["-quiet", "-help"])
    pm_exe = find_presentmon_exe()
    pm_found = pm_exe.is_file()

    sym_path_str = resolve_symbols_path()
    sym_dir = _extract_local_symbol_cache_dir(sym_path_str)
    pdb_count = 0
    if sym_dir.is_dir():
        try:
            for _ in sym_dir.rglob("*.pdb"):
                pdb_count += 1
                if pdb_count >= 50:
                    break
        except OSError:
            pass

    live_status: dict[str, Any] | None = None
    live_err: str | None = None
    try:
        live_status = client.get_status(timeout=1.5)
    except Exception as exc:
        live_err = str(exc)

    cap_count = 0
    if captures_dir.is_dir():
        try:
            cap_count = sum(1 for d in captures_dir.iterdir() if d.is_dir() and (d / "frames.csv").is_file())
        except OSError:
            pass

    cp_status = live_status.get("control_plane") if isinstance(live_status, dict) else None
    remote_control_enabled = (
        cp_status.get("remote_control_enabled")
        if isinstance(cp_status, dict) and isinstance(cp_status.get("remote_control_enabled"), bool)
        else None
    )

    admin = is_admin()
    report: dict[str, Any] = {
        "version": __version__,
        "python": f"{sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}",
        "is_admin": admin,
        "spt_root": {
            "path": str(spt_root),
            "eft_exe_found": eft_exe.is_file(),
            "plugin_dll_found": plugin_dll.is_file(),
            "alloc_prof_dll_found": alloc_prof_dll.is_file(),
            "hang_watch_dll_found": hang_watch_dll.is_file(),
        },
        "captures_dir": {
            "path": str(captures_dir),
            "exists": captures_dir.is_dir(),
            "capture_count": cap_count,
        },
        "wprp": {
            "path": str(WPRP_PATH),
            "exists": WPRP_PATH.is_file(),
        },
        "tools": {
            "duckdb": {"required": True, "found": duck_found, "path": duck_path, "version": duck_ver},
            "wpr": {"required": False, "found": wpr_found, "path": wpr_path},
            "xperf": {"required": False, "found": xperf_found, "path": xperf_path},
            "presentmon": {"required": False, "found": pm_found, "path": str(pm_exe) if pm_found else None},
        },
        "symbols": {
            "spec": sym_path_str,
            "cache_dir": str(sym_dir),
            "exists": sym_dir.is_dir(),
            "pdb_sample_count": pdb_count,
        },
        "control_plane": {
            "url": f"http://{DEFAULT_HOST}:{args.port}/status",
            "reachable": live_status is not None,
            "remote_control_enabled": remote_control_enabled,
            "pid": live_status.get("pid") if isinstance(live_status, dict) else None,
            "plugin_version": live_status.get("version") if isinstance(live_status, dict) else None,
            "screen": live_status.get("screen") if isinstance(live_status, dict) else None,
            "in_raid": live_status.get("in_raid") if isinstance(live_status, dict) else None,
            "etw_registered": live_status.get("etw_registered") if isinstance(live_status, dict) else None,
            "error": live_err,
        },
    }

    if args.json:
        _print_json(report)
        return 0 if duck_found else 1

    print(f"SPT-Telemetry Doctor (host CLI {__version__}, Python {report['python']})")
    print(f"  Elevated (Admin)  : {'YES (ETW + PresentMon enabled)' if admin else 'NO (snapshots/bench/probes work; run elevated for WPR ETW + PresentMon)'}")
    print(
        f"  SPT Install       : {spt_root} "
        f"[game={'OK' if eft_exe.is_file() else 'MISSING'}, plugin={'OK' if plugin_dll.is_file() else 'MISSING'}, "
        f"alloc_prof={'OK' if alloc_prof_dll.is_file() else 'MISSING'}, "
        f"hang_watch={'OK' if hang_watch_dll.is_file() else 'MISSING'}]"
    )
    print(f"  Captures Dir      : {captures_dir} ({cap_count} capture(s))")
    print(f"  WPR Profile       : {WPRP_PATH} [{'OK' if WPRP_PATH.is_file() else 'MISSING'}]")
    print(f"  DuckDB (required) : {'OK (' + (duck_ver or duck_path or '') + ')' if duck_found else 'MISSING -> winget install DuckDB.cli'}")
    print(f"  WPR (optional)    : {'OK (' + str(wpr_path) + ')' if wpr_found else 'MISSING -> install Windows Performance Toolkit (Windows ADK)'}")
    print(f"  xperf (optional)  : {'OK (' + str(xperf_path) + ')' if xperf_found else 'MISSING -> install Windows Performance Toolkit (Windows ADK)'}")
    print(f"  PresentMon (opt.) : {'OK (' + str(pm_exe) + ')' if pm_found else 'MISSING -> https://github.com/GameTechDev/PresentMon/releases (or set TELEM_PRESENTMON_EXE)'}")
    sym_note = f"{pdb_count}{'+' if pdb_count >= 50 else ''} cached PDB(s)" if sym_dir.is_dir() else "directory not found"
    print(f"  Offline Symbols   : {sym_path_str} ({sym_note})")
    if live_status is not None:
        rc_label = (
            "remote_control=ON"
            if remote_control_enabled is True
            else ("remote_control=OFF" if remote_control_enabled is False else "remote_control=unknown")
        )
        print(
            f"  Live Control Plane: ONLINE http://{DEFAULT_HOST}:{args.port} "
            f"(PID={live_status.get('pid')}, plugin={live_status.get('version')}, "
            f"screen={live_status.get('screen')}, in_raid={live_status.get('in_raid')}, "
            f"etw={live_status.get('etw_registered')}, {rc_label})"
        )
        if remote_control_enabled is False:
            print("                      Note: Enable 'Control Plane -> Enable Remote Control' in F12 to use action/bench/probe/alloc/smoke.")
    else:
        print(
            f"  Live Control Plane: OFFLINE at http://{DEFAULT_HOST}:{args.port} "
            f"(start the game and enable 'Control Plane -> Enable HTTP Control Plane' in BepInEx F12)"
        )
    return 0 if duck_found else 1


def _cmd_status(args: argparse.Namespace, client: TelemetryClient) -> int:
    _print_json(client.get_status())
    return 0


def _cmd_caps(args: argparse.Namespace, client: TelemetryClient) -> int:
    _print_json(client.get_capabilities())
    return 0


def _cmd_snap(args: argparse.Namespace, client: TelemetryClient) -> int:
    dom = validate_snapshot_domain(args.domain)
    params = _parse_kv_params(args.param)
    data = client.get_snapshot(dom, params=params or None)
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"Saved snapshot '{dom}' -> {out_path}")
    else:
        _print_json(data)
    return 0


def _cmd_action(args: argparse.Namespace, client: TelemetryClient) -> int:
    raw_domain = (args.domain or "").strip().strip("/")
    raw_verb = (args.verb or "").strip() if args.verb is not None else ""
    inline_json_arg = args.json

    if "/" in raw_domain and (not raw_verb or raw_verb.startswith("{")):
        parts = [p.strip() for p in raw_domain.split("/", 1)]
        if not parts[0] or not parts[1]:
            raise ValueError(f"Invalid action target {args.domain!r}; expected '<domain>/<verb>' or '<domain> <verb>'.")
        domain, verb = parts[0], parts[1]
        if raw_verb.startswith("{") and not inline_json_arg and not args.file:
            inline_json_arg = raw_verb
    elif raw_domain and raw_verb:
        domain, verb = raw_domain, raw_verb.strip("/")
    else:
        raise ValueError("Missing action verb. Usage: `telem action <domain> <verb>` or `telem action <domain>/<verb>`.")

    body: dict[str, Any] = {}
    if args.file:
        body = _load_json_file_or_stdin(args.file)
    elif inline_json_arg:
        parsed = json.loads(inline_json_arg)
        if not isinstance(parsed, dict):
            raise ValueError("--json body must be a JSON object.")
        body = parsed
    data = client.post_action(domain, verb, body=body)
    _print_json(data)
    return 0


def _cmd_capture(args: argparse.Namespace, client: TelemetryClient) -> int:
    snaps = [validate_snapshot_domain(s) for s in (args.snapshots or "").split(",") if s.strip()]
    res = run_coordinated_capture(
        client,
        duration=args.duration,
        tag=args.tag,
        pre_start_delay=args.delay,
        enable_player_loop=not args.no_player_loop,
        enable_etw=not args.no_etw,
        enable_presentmon=not args.no_presentmon,
        enable_harvest=not args.no_harvest,
        snapshots=snaps,
        captures_dir=Path(args.captures_dir),
        spt_root=Path(args.spt_root),
    )
    if args.print_report:
        print("\n" + Path(res["report_md"]).read_text(encoding="utf-8"))
    _maybe_beep(args.beep)
    return 0


def _cmd_bench(args: argparse.Namespace, client: TelemetryClient) -> int:
    # Validate and load spec + snapshot names BEFORE starting WPR/PresentMon so bad inputs fail immediately.
    bench_body, bench_label = _resolve_cli_spec(
        args.preset,
        args.file,
        kind="benchmark",
        append_json_ext=True,
    )
    snaps = [validate_snapshot_domain(s) for s in (args.snapshots or "").split(",") if s.strip()]

    qpc_freq = get_qpc_frequency()
    env = client.get_status_envelope()
    status_data = env.get("data") or {}
    _require_remote_control(status_data, "bench")
    if isinstance(env.get("qpc_freq"), int) and env["qpc_freq"] > 0:
        qpc_freq = env["qpc_freq"]

    status_pid = status_data.get("pid") if isinstance(status_data.get("pid"), int) else None
    headless = is_headless_status(status_data)
    raw_caps = str(status_data.get("captures_dir") or "").strip()
    captures_root = Path(raw_caps) if raw_caps else Path(args.captures_dir)

    use_presentmon = bool(args.presentmon)
    if headless:
        print("[bench] Headless client detected: skipping PresentMon and foreground-window check", flush=True)
        use_presentmon = False

    # Wait BEFORE starting WPR/PresentMon/bench_run so Alt-Tab focus bursts stay outside the trace.
    wait_pre_start_delay(args.delay, label="bench")

    warnings: list[str] = []
    if args.delay > 0 and not headless:
        fg_warn = check_target_foreground(status_pid, label="bench")
        if fg_warn:
            warnings.append(fg_warn)
    pm_session = PresentMonSession()
    pm_active = False
    wpr_active = False
    bench_active = False
    staging_dir: Path | None = None
    staged_pm_csv: Path | None = None

    try:
        # Start PresentMon and WPR BEFORE bench_run() so Phase 0 is captured from frame 0.
        if use_presentmon or args.etw:
            stamp = datetime.now().strftime("%Y%m%d-%H%M%S_%f")
            staging_dir = captures_root / f"_staging_{stamp}"
            staging_dir.mkdir(parents=True, exist_ok=True)

        if use_presentmon and staging_dir is not None:
            staged_pm_csv = staging_dir / "presentmon.csv"
            pm_res = pm_session.start(staged_pm_csv, pid=status_pid)
            pm_active = bool(pm_res.get("started"))
            if pm_res.get("warning"):
                warnings.append(pm_res["warning"])
                print(f"[bench] WARN: {pm_res['warning']}", flush=True)

        if args.etw:
            wpr_res = start_wpr()
            wpr_active = bool(wpr_res.get("started"))
            if wpr_res.get("warning"):
                warnings.append(wpr_res["warning"])
                print(f"[bench] WARN: {wpr_res['warning']}", flush=True)

        if args.tag:
            start_res = client.bench_run(bench_body, tag=args.tag)
        else:
            start_res = client.bench_run(bench_body)
        bench_active = True
        raw_dir = str(start_res.get("capture_dir") or "").strip()
        if not raw_dir:
            raise RuntimeError(f"bench/run did not return capture_dir: {start_res}")
        cap_dir = Path(raw_dir)
        cap_dir.mkdir(parents=True, exist_ok=True)
        print(
            f"[bench] Started '{bench_label}' ({start_res.get('total_phases', '?')} phases, "
            f"~{start_res.get('estimated_sec', '?')}s) -> {cap_dir}",
            flush=True,
        )

        last_phase_msg = ""
        try:
            while True:
                st = client.bench_status()
                if not st.get("running"):
                    bench_active = False
                    last_res = st.get("last_result") or {}
                    print(
                        f"[bench] Completed ({last_res.get('status', 'done')}, "
                        f"{last_res.get('frames', '?')} frames, "
                        f"{last_res.get('phases_completed', '?')} phases).",
                        flush=True,
                    )
                    break
                msg = (
                    f"[bench] Phase {int(st.get('phase_index', 0)) + 1}/{st.get('total_phases', '?')}: "
                    f"{st.get('phase_name', '?')} ({'SETTLE' if st.get('in_settle') else 'MEAS'})"
                )
                if msg != last_phase_msg:
                    print(msg, flush=True)
                    last_phase_msg = msg
                time.sleep(max(0.15, float(args.poll)))
        except KeyboardInterrupt:
            print("\n[bench] Interrupted; aborting benchmark cleanly...", flush=True)
            try:
                client.bench_abort("cli_interrupt")
                bench_active = False
            except Exception:
                pass
            return 130

        if pm_active:
            pm_stop = pm_session.stop()
            pm_active = False
            if pm_stop.get("warning"):
                warnings.append(pm_stop["warning"])
            if staged_pm_csv and staged_pm_csv.is_file():
                dest_pm_csv = cap_dir / "presentmon.csv"
                shutil.move(str(staged_pm_csv), str(dest_pm_csv))
                if dest_pm_csv.stat().st_size > 0:
                    norm = normalize_presentmon_csv(dest_pm_csv, cap_dir / "presentmon_norm.csv", qpc_freq=qpc_freq)
                    print(f"[bench] PresentMon normalized: {norm.get('rows', 0)} presents", flush=True)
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
                print(f"[bench] WARN: {wpr_stop['warning']}", flush=True)

        # Optional post-bench snapshots (collected after bench + PresentMon + WPR have stopped).
        if snaps:
            snaps_dir = cap_dir / "snapshots"
            snaps_dir.mkdir(parents=True, exist_ok=True)
            for dom in snaps:
                try:
                    snap_path = safe_snapshot_path(snaps_dir, dom)
                    snap_data = client.get_snapshot(dom)
                    snap_path.write_text(json.dumps(snap_data, indent=2), encoding="utf-8")
                except (TelemetryClientError, ValueError) as exc:
                    warnings.append(f"Snapshot '{dom}' failed: {exc}")

        _wait_for_file_ready(cap_dir / "frames.csv", timeout_sec=10.0)
        phases_path = cap_dir / "phases.json"
        phases_meta = json.loads(phases_path.read_text(encoding="utf-8-sig")) if phases_path.is_file() else None

        if etl_ready_path is not None:
            print("[bench] Processing WPR trace + live JIT resolve...", flush=True)
            etw_res = process_etl(
                etl_ready_path,
                cap_dir,
                client=client,
                pid=status_pid,
                phases=phases_meta,
                qpc_freq=qpc_freq,
            )
            jit = etw_res.get("jit") or {}
            print(
                f"[bench] ETW processed: {etw_res.get('sample_rows', 0)} samples, "
                f"JIT resolved {jit.get('found', 0)}/{jit.get('requested', 0)}",
                flush=True,
            )
            for w in etw_res.get("warnings") or []:
                warnings.append(w)
            if jit.get("warning"):
                warnings.append(str(jit["warning"]))

        if not args.no_harvest:
            try:
                harvest_all(cap_dir, spt_root=Path(args.spt_root))
            except Exception as exc:
                warnings.append(f"Harvester warning: {exc}")

        build_bundle(
            cap_dir,
            qpc_freq=qpc_freq,
            metadata={
                "is_headless": headless,
                "status_at_start": status_data,
                "warnings": warnings,
            },
        )
        rep = generate_report(cap_dir, rebuild_bundle=False)
        print(f"[bench] Report written: {rep['report_md']}\n", flush=True)
        print(rep["markdown"])
        _maybe_beep(args.beep)
        return 0
    finally:
        if bench_active:
            try:
                client.bench_abort("cli_cleanup")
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


def _print_alloc_summary(result: dict[str, Any], *, top_n: int = 20) -> None:
    elapsed = float(result.get("elapsed_sec") or 0.0)
    print(
        f"\nMono Allocation Profile ({elapsed:.2f}s, {result.get('frames', 0)} frames @ {result.get('fps', 0)} FPS, "
        f"map={result.get('map', '?')}, bots={result.get('bots_alive', 0)})"
    )
    print(
        f"  Exact Total : {float(result.get('mb_per_s', 0)):.3f} MB/s "
        f"({float(result.get('total_mb', 0)):.2f} MB, {int(result.get('total_count', 0)):,} allocs, "
        f"{float(result.get('count_per_s', 0)):,.0f}/s)"
    )
    print(
        f"  Main vs BG  : Main {float(result.get('main_mb_per_s', 0)):.3f} MB/s ({int(result.get('main_count', 0)):,}) | "
        f"BG {float(result.get('bg_mb_per_s', 0)):.3f} MB/s ({int(result.get('bg_count', 0)):,})"
    )
    print(
        f"  Mono Heap   : {float(result.get('mono_used_start_mb', 0)):.1f} -> {float(result.get('mono_used_end_mb', 0)):.1f} MB "
        f"(delta {float(result.get('mono_used_delta_mb', 0)):+.2f} MB, {float(result.get('mono_used_delta_mb_per_s', 0)):+.3f} MB/s, "
        f"gc_gen0={result.get('gc_gen0_delta', 0)}, mode={result.get('gc_mode_start', '?')})"
    )
    if "post_gc_mono_used_mb" in result:
        print(
            f"  Post-GC     : {float(result.get('post_gc_mono_used_mb', 0)):.1f} MB "
            f"(retained delta {float(result.get('retained_mono_delta_mb', 0)):+.2f} MB)"
        )

    owners = result.get("by_owner_assembly") or []
    if owners:
        print("\nBy Owner Assembly (byte-weighted stacks):")
        print(f"  {'Assembly':<38} {'Est MB/s':>9} {'Main':>8} {'BG':>8} {'Share':>7} {'Walks':>8}")
        print("  " + "-" * 84)
        for row in owners[:top_n]:
            asm = str(row.get("assembly") or "?")
            if len(asm) > 38:
                asm = asm[:35] + "..."
            print(
                f"  {asm:<38} {float(row.get('est_mb_per_s', 0)):>9.3f} "
                f"{float(row.get('main_mb_per_s', 0)):>8.3f} {float(row.get('bg_mb_per_s', 0)):>8.3f} "
                f"{float(row.get('pct', 0)):>6.1f}% {int(row.get('samples', 0)):>8,}"
            )

    types = result.get("top_types") or []
    if types:
        print("\nTop Allocated Types (100% exact):")
        print(f"  {'Type':<44} {'MB/s':>8} {'Share':>6} {'Allocs/s':>10} {'Avg B':>7} {'Max B':>9} {'Main/BG MB/s':>15}")
        print("  " + "-" * 105)
        for row in types[:top_n]:
            tp = str(row.get("type") or "?")
            if len(tp) > 44:
                tp = tp[:41] + "..."
            print(
                f"  {tp:<44} {float(row.get('mb_per_s', 0)):>8.3f} {float(row.get('pct', 0)):>5.1f}% "
                f"{float(row.get('count_per_s', 0)):>10,.0f} {float(row.get('avg_bytes', 0)):>7.0f} "
                f"{int(row.get('max_bytes', 0)):>9,} "
                f"{float(row.get('main_mb_per_s', 0)):>6.2f} / {float(row.get('bg_mb_per_s', 0)):<6.2f}"
            )

    stacks = result.get("top_stacks") or []
    if stacks:
        print("\nTop Call Sites (byte-weighted, managed frames):")
        print(f"  {'Est MB/s':>8} {'Share':>6} {'Thr':<4} {'Owner Assembly':<24} {'Type':<24} Owner Method")
        print("  " + "-" * 116)
        for row in stacks[:top_n]:
            thr = "Main" if row.get("is_main") else "BG"
            oasm = str(row.get("owner_assembly") or "?")
            if len(oasm) > 24:
                oasm = oasm[:21] + "..."
            tp = str(row.get("type") or "?")
            if len(tp) > 24:
                tp = tp[:21] + "..."
            om = str(row.get("owner_method") or "<native>")
            if len(om) > 54:
                om = om[:51] + "..."
            print(
                f"  {float(row.get('est_mb_per_s', 0)):>8.3f} {float(row.get('pct', 0)):>5.1f}% "
                f"{thr:<4} {oasm:<24} {tp:<24} {om}"
            )


def _cmd_probe(args: argparse.Namespace, client: TelemetryClient) -> int:
    probe_body, probe_label = _resolve_cli_spec(
        args.preset,
        args.file,
        kind="probe",
        append_json_ext=False,
    )
    if args.delay > 0:
        st_probe = client.get_status()
        _require_remote_control(st_probe, "probe")
        probe_pid = st_probe.get("pid") if isinstance(st_probe, dict) and isinstance(st_probe.get("pid"), int) else None
        headless = is_headless_status(st_probe)
        wait_pre_start_delay(args.delay, label="probe")
        if headless:
            print("[probe] Headless client detected: skipping foreground-window check", flush=True)
        else:
            check_target_foreground(probe_pid, label="probe")
    start_res = client.probe_run(
        probe_body,
        duration_sec=args.duration,
        capture_callers=args.callers,
        save_dir=args.save_dir,
    )
    eff_duration = float(start_res.get("duration_sec") or args.duration or probe_body.get("duration_sec") or 5.0)
    print(
        f"[probe] Started '{start_res.get('name', probe_label)}' "
        f"({start_res.get('patched', '?')} patched targets, {eff_duration}s)...",
        flush=True,
    )
    for w in start_res.get("warnings") or []:
        print(f"[probe] WARN: {w}", flush=True)

    alloc_started = False
    if args.alloc:
        stride_bytes = max(0, int(args.alloc_stride))
        large_bytes = max(64, int(args.alloc_large))
        alloc_start = client.alloc_run(
            duration_sec=eff_duration,
            sample_stride_bytes=stride_bytes,
            large_alloc_bytes=large_bytes,
            capture_stacks=not bool(args.no_alloc_stacks),
            save_dir=args.save_dir,
        )
        alloc_started = True
        print(
            f"[alloc] Started synchronized Mono allocation profiler ({alloc_start.get('duration_sec', eff_duration)}s, "
            f"stride={stride_bytes}B, large={large_bytes}B, stacks={'off' if args.no_alloc_stacks else 'on'})...",
            flush=True,
        )

    probe_done = False
    alloc_done = not alloc_started
    result: dict[str, Any] = {}
    alloc_result: dict[str, Any] = {}
    try:
        while not (probe_done and alloc_done):
            if not probe_done:
                st = client.probe_status()
                if not st.get("running"):
                    result = st.get("last_result") or {}
                    probe_done = True
            if not alloc_done:
                ast = client.alloc_status()
                if not ast.get("running"):
                    alloc_result = ast.get("last_result") or {}
                    alloc_done = True
            if not (probe_done and alloc_done):
                time.sleep(0.25)
    except KeyboardInterrupt:
        if alloc_started and not alloc_done:
            try:
                client.alloc_stop()
            except Exception:
                pass
        raise

    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"[probe] Saved JSON -> {out_path}")
        if alloc_started and alloc_result:
            alloc_out = out_path.with_name(f"{out_path.stem}_alloc.json")
            alloc_out.write_text(json.dumps(alloc_result, indent=2, ensure_ascii=False), encoding="utf-8")
            print(f"[alloc] Saved JSON -> {alloc_out}")

    methods = result.get("methods") or []
    by_mod = result.get("by_mod") or []
    print(
        f"\nProbe `{result.get('name', '?')}` - {result.get('frames', 0)} frames "
        f"({result.get('elapsed_sec', 0)}s, stack_walks={result.get('stack_walks', 0)})"
    )
    if by_mod:
        print(f"\n{'Mod / Assembly':<38} {'Hit/Tot':>8} {'Calls/f':>8} {'Self ms/f':>10} {'Incl ms/f':>10} {'MaxF ms':>8}")
        print("-" * 88)
        for bm in by_mod[:20]:
            mkey = str(bm.get("mod_guid") or bm.get("assembly") or bm.get("key") or "?")
            if len(mkey) > 38:
                mkey = mkey[:35] + "..."
            hit_tot = f"{bm.get('methods_hit', 0)}/{bm.get('methods_instrumented', 0)}"
            print(
                f"{mkey:<38} {hit_tot:>8} {float(bm.get('calls_per_frame', 0)):>8.2f} "
                f"{float(bm.get('self_ms_per_frame', 0)):>10.4f} "
                f"{float(bm.get('inclusive_ms_per_frame', 0)):>10.4f} "
                f"{float(bm.get('max_frame_ms', 0)):>8.2f}"
            )
        print("")
    active_methods = [m for m in methods if int(m.get("calls") or 0) > 0] if by_mod else methods
    hidden_zero = len(methods) - len(active_methods)
    shown_methods = active_methods[:30] if by_mod else active_methods
    print(f"{'Label':<48} {'Calls/f':>8} {'Self ms/f':>10} {'Incl ms/f':>10} {'Avg us':>9} {'MaxF ms':>8}  Top Caller")
    print("-" * 124)
    for m in shown_methods:
        callers = m.get("top_callers") or []
        top_c = f"{callers[0]['caller']} ({callers[0]['calls']})" if callers else "-"
        label = str(m.get("label") or m.get("method") or "")
        if len(label) > 48:
            label = label[:45] + "..."
        print(
            f"{label:<48} {float(m.get('calls_per_frame', 0)):>8.2f} "
            f"{float(m.get('self_ms_per_frame', 0)):>10.4f} "
            f"{float(m.get('inclusive_ms_per_frame', 0)):>10.4f} "
            f"{float(m.get('avg_us_per_call', 0)):>9.2f} "
            f"{float(m.get('max_frame_ms', 0)):>8.2f}  {top_c}"
        )
    if by_mod and (len(active_methods) > len(shown_methods) or hidden_zero > 0):
        print(
            f"... showing top {len(shown_methods)} of {len(active_methods)} active method(s) "
            f"({hidden_zero} with 0 calls hidden; use --out JSON for full list)"
        )

    if alloc_started and alloc_result:
        if alloc_result.get("error"):
            print(f"\n[alloc] WARN: {alloc_result['error']}", file=sys.stderr)
        else:
            _print_alloc_summary(alloc_result, top_n=15)

    _maybe_beep(args.beep)
    return 0


def _cmd_alloc(args: argparse.Namespace, client: TelemetryClient) -> int:
    stride_bytes = max(0, int(round(float(args.sample_kb) * 1024)))
    large_bytes = max(64, int(round(float(args.large_kb) * 1024)))
    top_n = max(5, int(args.top))
    if args.delay > 0:
        st_pre = client.get_status()
        _require_remote_control(st_pre, "alloc")
        pre_pid = st_pre.get("pid") if isinstance(st_pre, dict) and isinstance(st_pre.get("pid"), int) else None
        headless = is_headless_status(st_pre)
        wait_pre_start_delay(args.delay, label="alloc")
        if headless:
            print("[alloc] Headless client detected: skipping foreground-window check", flush=True)
        else:
            check_target_foreground(pre_pid, label="alloc")

    start_res = client.alloc_run(
        duration_sec=float(args.duration),
        sample_stride_bytes=stride_bytes,
        large_alloc_bytes=large_bytes,
        capture_stacks=not bool(args.no_stacks),
        top_types=max(40, top_n),
        top_stacks=max(50, top_n),
        gc_after=bool(args.gc_after),
        save_dir=args.save_dir,
    )
    print(
        f"[alloc] Started native Mono allocation profiler "
        f"({start_res.get('duration_sec', args.duration)}s, stride={stride_bytes}B, large={large_bytes}B, "
        f"stacks={'off' if args.no_stacks else 'on'}, main_tid={start_res.get('main_tid', '?')})...",
        flush=True,
    )

    try:
        while True:
            st = client.alloc_status()
            if not st.get("running"):
                result = st.get("last_result") or {}
                break
            time.sleep(0.25)
    except KeyboardInterrupt:
        try:
            client.alloc_stop()
        except Exception:
            pass
        raise

    if args.out:
        out_path = Path(args.out)
    else:
        ts = datetime.now().strftime("%Y%m%d-%H%M%S")
        map_tag = re.sub(r"[^A-Za-z0-9_-]+", "_", str(result.get("map") or "unknown")).strip("_") or "unknown"
        out_path = Path(args.captures_dir) / f"{ts}_{map_tag}_alloc_profile.json"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"[alloc] Saved JSON -> {out_path}", flush=True)

    if result.get("error"):
        print(f"ERROR: {result['error']}", file=sys.stderr)
        return 1

    _print_alloc_summary(result, top_n=top_n)
    _maybe_beep(args.beep)
    return 0


def _cmd_flush(args: argparse.Namespace, client: TelemetryClient) -> int:
    archive_zip = False if args.no_zip else None
    cap = client.capture_flush(seconds=args.seconds, tag=args.tag, archive_zip=archive_zip)
    raw_dir = str(cap.get("directory") or "").strip()
    if not raw_dir:
        raise RuntimeError(f"capture_flush did not return a capture directory: {cap}")
    cap_dir = Path(raw_dir)
    print(f"[flush] Flushed {cap.get('frame_count', '?')} frames -> {cap_dir}", flush=True)
    archive_path = str(cap.get("archive_path") or "").strip()
    if archive_path:
        print(f"[flush] Archive written: {archive_path}", flush=True)

    if _wait_for_file_ready(cap_dir / "frames.csv", timeout_sec=10.0):
        if args.harvest:
            harvest_all(cap_dir, spt_root=Path(args.spt_root))
        if not args.no_bundle:
            build_bundle(cap_dir)
            rep = generate_report(cap_dir, rebuild_bundle=False)
            print(f"[flush] Report written: {rep['report_md']}", flush=True)
    return 0


def _cmd_harvest(args: argparse.Namespace, _client: TelemetryClient) -> int:
    if args.out:
        out_dir = Path(args.out)
    else:
        stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        out_dir = Path(args.captures_dir) / f"{stamp}_harvest"
    summary = harvest_all(out_dir, spt_root=Path(args.spt_root))
    print(f"[harvest] Saved to {out_dir / 'logs_slice'}")
    _print_json(summary)
    return 0


def _cmd_bundle(args: argparse.Namespace, client: TelemetryClient) -> int:
    cap_dir = _resolve_capture_dir(args.capture_dir, Path(args.captures_dir))
    etl_path = cap_dir / "trace.etl"
    if etl_path.is_file() and not (cap_dir / "etw_samples.csv").is_file():
        live_client = client if client.is_reachable(timeout=1.0) else None
        phases_path = cap_dir / "phases.json"
        phases = json.loads(phases_path.read_text(encoding="utf-8-sig")) if phases_path.is_file() else None
        process_etl(etl_path, cap_dir, client=live_client, phases=phases)
    manifest = build_bundle(cap_dir)
    _print_json(manifest)
    return 0


def _cmd_report(args: argparse.Namespace, _client: TelemetryClient) -> int:
    cap_dir = _resolve_capture_dir(args.capture_dir, Path(args.captures_dir))
    rep = generate_report(cap_dir, rebuild_bundle=args.rebuild)
    print(f"Report written: {rep['report_md']}")
    if args.print_report:
        print("\n" + rep["markdown"])
    return 0


def _cmd_sql(args: argparse.Namespace, _client: TelemetryClient) -> int:
    raw_arg = (args.capture_dir or "").strip()
    if _LATEST_ALIAS_RE.match(raw_arg) or raw_arg.lower().endswith(".zip"):
        cap_dir = _resolve_capture_dir(raw_arg, Path(args.captures_dir))
    else:
        cap_dir = Path(raw_arg).resolve()
    db_path = cap_dir if cap_dir.suffix.lower() == ".duckdb" else (cap_dir / "capture.duckdb")
    if not db_path.is_file():
        raise FileNotFoundError(f"capture.duckdb not found at {db_path}")
    res = run_duckdb_sql(db_path, args.query, readonly=True, json_output=args.json)
    if res.stdout:
        print(res.stdout, end="")
    if res.stderr:
        print(res.stderr, file=sys.stderr, end="")
    return res.returncode


def _cmd_compare(args: argparse.Namespace, _client: TelemetryClient) -> int:
    caps_root = Path(args.captures_dir)
    dir_a = _resolve_capture_dir(args.capture_a, caps_root)
    dir_b = _resolve_capture_dir(args.capture_b, caps_root)
    res = compare_captures(
        dir_a,
        dir_b,
        phases_a=_parse_phase_list(args.phases_a),
        phases_b=_parse_phase_list(args.phases_b),
        top_n=args.top,
    )
    if args.json:
        out = {k: v for k, v in res.items() if k != "markdown"}
        _print_json(out)
    else:
        print(res["markdown"])
    return 0


def _cmd_smoke(args: argparse.Namespace, client: TelemetryClient) -> int:
    res = run_smoke_suite(
        client,
        location=args.location,
        duration_sec=args.duration,
        bot_amount=args.bot_amount,
        difficulty=args.difficulty,
        menu_ui_sec=args.menu_ui_sec,
        etw_window_sec=args.etw_window_sec,
        raid_load_max_sec=args.raid_load_max_sec,
        pre_start_delay=args.delay,
        enable_etw=not args.no_etw,
        enable_presentmon=not args.no_presentmon,
        skip_menu_ui=args.skip_menu_ui,
        skip_leave=args.skip_leave,
        tag=args.tag,
        captures_dir=Path(args.captures_dir),
        spt_root=Path(args.spt_root),
    )
    summary_md = Path(res["smoke_dir"]) / "smoke_summary.md"
    if summary_md.is_file():
        print("\n" + summary_md.read_text(encoding="utf-8"))
    if args.beep:
        _maybe_beep(True, freq_hz=880, duration_ms=150)
        time.sleep(0.1)
        _maybe_beep(True, freq_hz=1100, duration_ms=200)
    return 0


def _cmd_triage(args: argparse.Namespace, _client: TelemetryClient) -> int:
    res = run_triage(args.paths)
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(res["markdown"], encoding="utf-8")
        out_stream = sys.stderr if args.json else sys.stdout
        print(f"[triage] Report written -> {out_path}", file=out_stream, flush=True)
    if args.json:
        _print_json({k: v for k, v in res.items() if k != "markdown"})
    else:
        print(res["markdown"])
    return 0


def _cmd_watch(args: argparse.Namespace, _client: TelemetryClient) -> int:
    snaps = tuple(validate_snapshot_domain(s) for s in (args.snapshots or "").split(",") if s.strip())
    return run_watch_server(
        host=DEFAULT_HOST,
        port=args.watch_port,
        game_port=args.port,
        duration=args.duration,
        snapshots=snaps,
        enable_etw=not args.no_etw,
        enable_presentmon=not args.no_presentmon,
        enable_harvest=not args.no_harvest,
        captures_dir=Path(args.captures_dir),
        spt_root=Path(args.spt_root),
    )


def build_parser() -> argparse.ArgumentParser:
    default_spt = resolve_default_spt_root()
    default_caps = resolve_default_captures_dir(default_spt)
    parser = argparse.ArgumentParser(
        prog="telem",
        description="SPT-Telemetry host orchestrator, ETW/PresentMon capture, DuckDB bundler, and analyzer.",
    )
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="In-game control plane port (default: 7777)")
    parser.add_argument(
        "--captures-dir",
        default=None,
        help=f"Captures directory (default: TELEM_CAPTURES_DIR or <spt-root>/BepInEx/plugins/ODT-Telemetry/captures; resolved: {default_caps})",
    )
    parser.add_argument(
        "--spt-root",
        default=str(default_spt),
        help=f"SPT install root for log harvesting (default: TELEM_SPT_PATH / SPT_PATH / auto-detect; resolved: {default_spt})",
    )

    sub = parser.add_subparsers(dest="command", required=True)

    p_doc = sub.add_parser("doctor", help="Check prerequisites, tool paths, elevation, SPT install, and live control plane")
    p_doc.add_argument("--json", action="store_true", help="Emit machine-readable JSON diagnostics")
    p_doc.set_defaults(func=_cmd_doctor)

    p_status = sub.add_parser("status", help="Fetch live /status from the running game")
    p_status.set_defaults(func=_cmd_status)

    p_caps = sub.add_parser("caps", help="Fetch /capabilities catalog from EFT")
    p_caps.set_defaults(func=_cmd_caps)

    p_snap = sub.add_parser("snap", help="Fetch /snapshot/<domain>")
    p_snap.add_argument("domain", help="Snapshot domain (mods, configs, shadows, scene, culling, memory, bots, harmony, leaks, errors, ui, mipstreaming, hangs, session_raids)")
    p_snap.add_argument("--out", help="Write snapshot JSON to file")
    p_snap.add_argument("--param", action="append", help="Query parameter k=v (repeatable)")
    p_snap.set_defaults(func=_cmd_snap)

    p_act = sub.add_parser("action", help="Invoke POST /action/<domain>/<verb> (supports '<domain> <verb>' or '<domain>/<verb>')")
    p_act.add_argument("domain", help="Target domain (e.g. raid, weather, bots, core, menu, ui, watchdogs, debug) or 'domain/verb' shorthand")
    p_act.add_argument("verb", nargs="?", default=None, help="Action verb (omit when using 'domain/verb' shorthand)")
    p_act.add_argument("--json", help="Inline JSON request body")
    p_act.add_argument("--file", help="Path to JSON file for request body, or '-' to read JSON from stdin")
    p_act.set_defaults(func=_cmd_action)

    p_cap = sub.add_parser("capture", help="Run a coordinated live capture (frames + WPR + PresentMon + JIT + DuckDB + report)")
    p_cap.add_argument("--duration", type=float, default=15.0, help="Capture duration in seconds (default: 15)")
    p_cap.add_argument("--tag", default="capture", help="Capture tag (default: capture)")
    p_cap.add_argument(
        "--delay",
        type=_non_negative_float,
        default=DEFAULT_PRE_START_DELAY_SEC,
        help="Pre-start Alt-Tab delay in seconds before starting WPR/PresentMon/capture (default: 3; pass 0 to skip)",
    )
    p_cap.add_argument(
        "--beep",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="Play a short completion beep on Windows when done (default: on; pass --no-beep to mute)",
    )
    p_cap.add_argument("--no-etw", action="store_true", help="Skip WPR/xperf ETW capture")
    p_cap.add_argument("--no-presentmon", action="store_true", help="Skip PresentMon GPU/Present capture")
    p_cap.add_argument("--no-harvest", action="store_true", help="Skip forensic log/RaidReview harvesting")
    p_cap.add_argument("--no-player-loop", action="store_true", help="Do not attach PlayerLoop stage markers")
    p_cap.add_argument("--snapshots", default="", help="Comma-separated snapshot domains to collect (e.g. shadows,bots)")
    p_cap.add_argument("--print", dest="print_report", action="store_true", help="Print report.md to stdout when done")
    p_cap.set_defaults(func=_cmd_capture)

    p_bench = sub.add_parser("bench", help="Run a bracketed interleaved A/B benchmark preset or JSON spec")
    p_bench.add_argument("preset", nargs="?", default=None, help="Preset name (e.g. sun_shadows or sun_shadows.json), local JSON path, inline JSON, or '-' for stdin")
    p_bench.add_argument("--file", default=None, help="Path to ExperimentSpec JSON file, or '-' to read JSON from stdin")
    p_bench.add_argument("--tag", default=None, help="Optional tag appended to the benchmark capture directory name")
    p_bench.add_argument(
        "--delay",
        type=_non_negative_float,
        default=DEFAULT_PRE_START_DELAY_SEC,
        help="Pre-start Alt-Tab delay in seconds before starting WPR/PresentMon/bench (default: 3; pass 0 to skip)",
    )
    p_bench.add_argument(
        "--beep",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="Play a short completion beep on Windows when done (default: on; pass --no-beep to mute)",
    )
    p_bench.add_argument("--etw", action="store_true", help="Also record WPR ETW trace + live JIT resolve")
    p_bench.add_argument("--presentmon", action="store_true", help="Also record PresentMon GPU/Present metrics")
    p_bench.add_argument("--no-harvest", action="store_true", help="Skip forensic log/RaidReview harvesting")
    p_bench.add_argument("--snapshots", default="", help="Comma-separated post-bench snapshot domains")
    p_bench.add_argument("--poll", type=float, default=0.5, help="Status poll interval in seconds (default: 0.5)")
    p_bench.set_defaults(func=_cmd_bench)

    p_probe = sub.add_parser("probe", help="Run a time-boxed surgical Harmony probe preset or JSON spec")
    p_probe.add_argument("preset", nargs="?", default=None, help="Probe preset name (bot_update, physics_casts, shadow_hooks, mods), local JSON path, inline JSON, or '-' for stdin")
    p_probe.add_argument("--file", default=None, help="Path to ProbeSpec JSON file, or '-' to read JSON from stdin")
    p_probe.add_argument(
        "--delay",
        type=_non_negative_float,
        default=DEFAULT_PRE_START_DELAY_SEC,
        help="Pre-start Alt-Tab delay in seconds before attaching the Harmony probe (default: 3; pass 0 to skip)",
    )
    p_probe.add_argument(
        "--beep",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="Play a short completion beep on Windows when done (default: on; pass --no-beep to mute)",
    )
    p_probe.add_argument("--duration", type=float, default=None, help="Probe duration override in seconds")
    p_probe.add_argument("--callers", dest="callers", action="store_true", default=None, help="Force-enable sampled caller stacks")
    p_probe.add_argument("--no-callers", dest="callers", action="store_false", help="Force-disable sampled caller stacks")
    p_probe.add_argument("--save-dir", default=None, help="Optional capture directory to save probe JSON")
    p_probe.add_argument("--out", default=None, help="Optional output file path for probe JSON")
    p_probe.add_argument("--alloc", action="store_true", help="Also run the native Mono allocation profiler synchronized with the probe window")
    p_probe.add_argument("--alloc-stride", type=int, default=4096, help="Allocation stack sampling stride in bytes when --alloc is set (default: 4096)")
    p_probe.add_argument("--alloc-large", type=int, default=1024, help="Always capture stack for allocations >= this size in bytes when --alloc is set (default: 1024)")
    p_probe.add_argument("--no-alloc-stacks", action="store_true", help="Disable managed stack walks when --alloc is set")
    p_probe.set_defaults(func=_cmd_probe)

    p_alloc = sub.add_parser("alloc", help="Run a time-boxed native Mono allocation profiler (exact types/threads + byte-weighted call stacks)")
    p_alloc.add_argument("--duration", type=float, default=5.0, help="Profiling window duration in seconds (default: 5)")
    p_alloc.add_argument("--sample-kb", type=_non_negative_float, default=4.0, help="Byte-weighted stack sampling stride in KB (default: 4; pass 0 for every allocation)")
    p_alloc.add_argument("--large-kb", type=_non_negative_float, default=1.0, help="Always capture stack for single allocations >= this size in KB (default: 1)")
    p_alloc.add_argument("--no-stacks", action="store_true", help="Disable managed stack walks (exact per-type and per-thread counts only)")
    p_alloc.add_argument("--top", type=int, default=20, help="Top rows to print per table (default: 20)")
    p_alloc.add_argument("--gc-after", action="store_true", help="Run GC.Collect after profiling to separate transient churn from retained delta")
    p_alloc.add_argument(
        "--delay",
        type=_non_negative_float,
        default=DEFAULT_PRE_START_DELAY_SEC,
        help="Pre-start Alt-Tab delay in seconds before starting the allocation hook (default: 3; pass 0 to skip)",
    )
    p_alloc.add_argument(
        "--beep",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="Play a short completion beep on Windows when done (default: on; pass --no-beep to mute)",
    )
    p_alloc.add_argument("--save-dir", default=None, help="Optional capture directory to also save alloc_profile.json")
    p_alloc.add_argument("--out", default=None, help="Optional JSON output path (defaults to captures/<ts>_<map>_alloc_profile.json)")
    p_alloc.set_defaults(func=_cmd_alloc)

    p_flush = sub.add_parser("flush", help="Flush trailing ring buffer to disk and bundle")
    p_flush.add_argument("--seconds", type=float, default=60.0, help="Trailing seconds to flush (default: 60)")
    p_flush.add_argument("--tag", default="replay", help="Capture tag (default: replay)")
    p_flush.add_argument("--harvest", action="store_true", help="Also harvest logs, crashes, and RaidReview")
    p_flush.add_argument("--no-zip", action="store_true", help="Skip creating a shareable <capture_id>.zip archive")
    p_flush.add_argument("--no-bundle", action="store_true", help="Skip DuckDB bundle and report generation")
    p_flush.set_defaults(func=_cmd_flush)

    p_harv = sub.add_parser("harvest", help="Harvest logs, WER dumps, RaidReview DB, and ModProfiler summary")
    p_harv.add_argument("--out", default=None, help="Target output directory")
    p_harv.set_defaults(func=_cmd_harvest)

    p_bun = sub.add_parser("bundle", help="Build Parquet files + capture.duckdb + manifest.json for a capture dir or .zip")
    p_bun.add_argument("capture_dir", help="Path to capture directory, replay .zip archive, or 'latest' / 'latest~N'")
    p_bun.set_defaults(func=_cmd_bundle)

    p_rep = sub.add_parser("report", help="Generate report.md and report.json for a capture dir or .zip")
    p_rep.add_argument("capture_dir", help="Path to capture directory, replay .zip archive, or 'latest' / 'latest~N'")
    p_rep.add_argument("--rebuild", action="store_true", help="Rebuild capture.duckdb before generating report")
    p_rep.add_argument("--print", dest="print_report", action="store_true", help="Print report.md to stdout")
    p_rep.set_defaults(func=_cmd_report)

    p_sql = sub.add_parser("sql", help="Run a read-only SQL query against capture.duckdb via duckdb.exe")
    p_sql.add_argument("capture_dir", help="Path to capture directory, capture.duckdb file, or 'latest' / 'latest~N'")
    p_sql.add_argument("query", help="SQL query string")
    p_sql.add_argument("--json", action="store_true", help="Emit JSON output")
    p_sql.set_defaults(func=_cmd_sql)

    p_cmp = sub.add_parser("compare", help="Compare frametimes, PlayerLoop stages, cameras, and ETW movers across two captures")
    p_cmp.add_argument("capture_a", help="Baseline capture directory (or 'latest' / 'latest~N')")
    p_cmp.add_argument("capture_b", help="Comparison capture directory (or 'latest' / 'latest~N')")
    p_cmp.add_argument("--phases-a", default=None, help="Optional comma-separated phase_idx filter for capture A (e.g. 0,2,4)")
    p_cmp.add_argument("--phases-b", default=None, help="Optional comma-separated phase_idx filter for capture B (e.g. 0,2,4)")
    p_cmp.add_argument("--top", type=int, default=12, help="Top ETW movers per thread role (default: 12)")
    p_cmp.add_argument("--json", action="store_true", help="Emit JSON output")
    p_cmp.set_defaults(func=_cmd_compare)

    p_smk = sub.add_parser("smoke", help="Run staged 10-minute systems smoke test (Menu UI + Raid Load + Bots + Endurance + Post-Raid Leaks)")
    p_smk.add_argument("--location", default="tarkovstreets", help="Raid location (default: tarkovstreets)")
    p_smk.add_argument("--duration", type=float, default=600.0, help="In-raid endurance budget in seconds (default: 600)")
    p_smk.add_argument("--bot-amount", default="AsOnline", help="Bot amount (default: AsOnline)")
    p_smk.add_argument("--difficulty", default="AsOnline", help="Bot difficulty (default: AsOnline)")
    p_smk.add_argument("--menu-ui-sec", type=float, default=12.0, help="Stage 1 menu UI capture duration in seconds (default: 12)")
    p_smk.add_argument("--etw-window-sec", type=float, default=30.0, help="Mid/late-raid ETW+PresentMon window duration in seconds (default: 30)")
    p_smk.add_argument("--raid-load-max-sec", type=float, default=210.0, help="Safety cap on raid-loading ETW capture in seconds (default: 210)")
    p_smk.add_argument("--delay", type=_non_negative_float, default=DEFAULT_PRE_START_DELAY_SEC, help="Pre-start Alt-Tab delay in seconds (default: 3)")
    p_smk.add_argument("--beep", action=argparse.BooleanOptionalAction, default=True, help="Play completion chime when done (default: on)")
    p_smk.add_argument("--no-etw", action="store_true", help="Skip WPR/xperf ETW captures")
    p_smk.add_argument("--no-presentmon", action="store_true", help="Skip PresentMon GPU/Present captures")
    p_smk.add_argument("--skip-menu-ui", action="store_true", help="Skip Stage 1 Main Menu UI capture")
    p_smk.add_argument("--skip-leave", action="store_true", help="Do not call menu/leave_raid at end of smoke test")
    p_smk.add_argument("--tag", default="smoke10m", help="Master run tag (default: smoke10m)")
    p_smk.set_defaults(func=_cmd_smoke)

    p_tri = sub.add_parser("triage", help="Analyze and compare one or more replay .zip archives or capture directories")
    p_tri.add_argument("paths", nargs="+", help="One or more replay .zip files or directories to scan recursively")
    p_tri.add_argument("--out", default=None, help="Write Markdown triage report to file")
    p_tri.add_argument("--json", action="store_true", help="Emit machine-readable JSON output")
    p_tri.set_defaults(func=_cmd_triage)

    p_watch = sub.add_parser("watch", help="Run host watch daemon (127.0.0.1:7778) for Shift+F10 zero-Alt-Tab captures")
    p_watch.add_argument("--port", dest="watch_port", type=int, default=DEFAULT_WATCH_PORT, help="Watch listener port (default: 7778)")
    p_watch.add_argument("--duration", type=float, default=15.0, help="Capture duration in seconds (default: 15)")
    p_watch.add_argument("--snapshots", default="shadows,bots", help="Comma-separated snapshot domains (default: shadows,bots)")
    p_watch.add_argument("--no-etw", action="store_true", help="Skip WPR/xperf ETW capture")
    p_watch.add_argument("--no-presentmon", action="store_true", help="Skip PresentMon GPU/Present capture")
    p_watch.add_argument("--no-harvest", action="store_true", help="Skip forensic log harvesting")
    p_watch.set_defaults(func=_cmd_watch)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    if not args.captures_dir:
        args.captures_dir = str(resolve_default_captures_dir(Path(args.spt_root)))
    client = TelemetryClient(host=DEFAULT_HOST, port=args.port)
    try:
        return int(args.func(args, client))
    except KeyboardInterrupt:
        print("\nInterrupted.", file=sys.stderr)
        return 130
    except TelemetryClientError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
