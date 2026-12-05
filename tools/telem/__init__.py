"""SPT-Telemetry host orchestration, ETW/PresentMon capture, DuckDB bundler, and analyzer."""

from __future__ import annotations

import ctypes
import os
import re
import shutil
from pathlib import Path

__version__ = "0.1.0-alpha.4"

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 7777
DEFAULT_WATCH_PORT = 7778
ETW_PROVIDER_GUID = "6B7E4F12-9C3A-4D88-B21E-0D77E1E00001"
WPR_PROFILE_NAME = "ODT_EFT_CPU"
EFT_PROCESS_NAME = "EscapeFromTarkov.exe"

_WPT_DEFAULT_DIR = Path(r"C:\Program Files (x86)\Windows Kits\10\Windows Performance Toolkit")
_PRESENTMON_DEFAULT_DIR = Path(r"C:\Program Files\Intel\PresentMon\PresentMonConsoleApplication")
_PRESENTMON_VER_RE = re.compile(r"PresentMon-(\d+(?:\.\d+)*)-x64\.exe$", re.IGNORECASE)


def _find_wprp_path() -> Path:
    here = Path(__file__).resolve().parent
    for cand in (here.parent / "eft_cpu.wprp", here / "eft_cpu.wprp"):
        if cand.is_file():
            return cand
    return here.parent / "eft_cpu.wprp"


WPRP_PATH = _find_wprp_path()


def resolve_default_spt_root() -> Path:
    """Resolve the SPT install directory via env vars, sibling auto-detect, or default C:\\Games\\SPT."""
    for env_key in ("TELEM_SPT_PATH", "SPT_PATH"):
        raw = os.environ.get(env_key, "").strip()
        if raw:
            return Path(raw)

    # Auto-detect when SPT-Telemetry-Host/ was extracted directly inside an SPT folder.
    here = Path(__file__).resolve()
    for parent in here.parents:
        if (parent / EFT_PROCESS_NAME).is_file():
            return parent

    return Path(r"C:\Games\SPT")


def resolve_default_captures_dir(spt_root: Path | None = None) -> Path:
    """Resolve default captures directory via TELEM_CAPTURES_DIR or <spt_root>/BepInEx/plugins/ODT-Telemetry/captures."""
    raw = os.environ.get("TELEM_CAPTURES_DIR", "").strip()
    if raw:
        return Path(raw)
    root = Path(spt_root) if spt_root is not None else resolve_default_spt_root()
    return root / "BepInEx" / "plugins" / "ODT-Telemetry" / "captures"


def resolve_symbols_path() -> str:
    """Resolve offline symbol cache path for xperf (honors TELEM_SYMBOLS_PATH; defaults to srv*C:\\symbols)."""
    raw = os.environ.get("TELEM_SYMBOLS_PATH", "").strip()
    if raw:
        return raw
    return r"srv*C:\symbols"


def find_duckdb_exe() -> str:
    """Locate duckdb CLI binary via TELEM_DUCKDB_EXE or PATH."""
    raw = os.environ.get("TELEM_DUCKDB_EXE", "").strip()
    if raw:
        return raw
    for name in ("duckdb.exe", "duckdb"):
        found = shutil.which(name)
        if found:
            return found
    return "duckdb.exe"


def _find_wpt_tool(tool_name: str, env_key: str) -> str:
    raw = os.environ.get(env_key, "").strip()
    if raw:
        return raw
    found = shutil.which(tool_name)
    if found:
        return found
    wpt_cand = _WPT_DEFAULT_DIR / tool_name
    if wpt_cand.is_file():
        return str(wpt_cand)
    return tool_name


def find_wpr_exe() -> str:
    """Locate wpr.exe via TELEM_WPR_EXE, PATH, or default Windows Performance Toolkit folder."""
    return _find_wpt_tool("wpr.exe", "TELEM_WPR_EXE")


def find_xperf_exe() -> str:
    """Locate xperf.exe via TELEM_XPERF_EXE, PATH, or default Windows Performance Toolkit folder."""
    return _find_wpt_tool("xperf.exe", "TELEM_XPERF_EXE")


def _version_tuple(path: Path) -> tuple[int, ...]:
    m = _PRESENTMON_VER_RE.search(path.name)
    if not m:
        return (0,)
    return tuple(int(p) for p in m.group(1).split("."))


def find_presentmon_exe() -> Path:
    """Locate Intel PresentMon 2.x CLI executable via TELEM_PRESENTMON_EXE, PATH, or default install dir."""
    raw = os.environ.get("TELEM_PRESENTMON_EXE", "").strip()
    if raw:
        return Path(raw)

    for name in ("PresentMon-2.6.0-x64.exe", "PresentMon.exe", "PresentMonConsoleApplication.exe"):
        found = shutil.which(name)
        if found:
            return Path(found)

    if _PRESENTMON_DEFAULT_DIR.is_dir():
        cands = sorted(
            (p for p in _PRESENTMON_DEFAULT_DIR.glob("PresentMon*-x64.exe") if p.is_file()),
            key=_version_tuple,
            reverse=True,
        )
        if cands:
            return cands[0]
        fallback = sorted(
            (p for p in _PRESENTMON_DEFAULT_DIR.glob("PresentMon*.exe") if p.is_file()),
            reverse=True,
        )
        if fallback:
            return fallback[0]

    return _PRESENTMON_DEFAULT_DIR / "PresentMon-2.6.0-x64.exe"


def is_admin() -> bool:
    """Return True if the current Windows process has Administrator privileges."""
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


DEFAULT_SPT_ROOT = resolve_default_spt_root()
DEFAULT_CAPTURES_DIR = resolve_default_captures_dir(DEFAULT_SPT_ROOT)
DEFAULT_SYMBOLS_PATH = resolve_symbols_path()
DEFAULT_PRESENTMON_EXE = find_presentmon_exe()


def get_qpc_frequency() -> int:
    """Return Windows QueryPerformanceFrequency (ticks/sec), falling back to 10 MHz."""
    try:
        freq = ctypes.c_int64()
        if ctypes.windll.kernel32.QueryPerformanceFrequency(ctypes.byref(freq)) and freq.value > 0:
            return int(freq.value)
    except Exception:
        pass
    return 10_000_000


def get_qpc_now() -> int:
    """Return current Windows QueryPerformanceCounter timestamp."""
    try:
        val = ctypes.c_int64()
        if ctypes.windll.kernel32.QueryPerformanceCounter(ctypes.byref(val)):
            return int(val.value)
    except Exception:
        pass
    return 0
