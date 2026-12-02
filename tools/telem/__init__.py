"""ODT-Telemetry host orchestration, ETW/PresentMon capture, DuckDB bundler, and AI-first analyzer."""

from __future__ import annotations

import ctypes
from pathlib import Path

__version__ = "1.0.0"

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 7777
DEFAULT_WATCH_PORT = 7778
DEFAULT_SPT_ROOT = Path(r"C:\Games\SPT")
DEFAULT_CAPTURES_DIR = DEFAULT_SPT_ROOT / "BepInEx" / "plugins" / "ODT-Telemetry" / "captures"
DEFAULT_SYMBOLS_PATH = r"srv*C:\symbols"
DEFAULT_PRESENTMON_EXE = Path(
    r"C:\Program Files\Intel\PresentMon\PresentMonConsoleApplication\PresentMon-2.6.0-x64.exe"
)
WPRP_PATH = Path(__file__).resolve().parent.parent / "eft_cpu.wprp"
WPR_PROFILE_NAME = "ODT_EFT_CPU"
ETW_PROVIDER_GUID = "6B7E4F12-9C3A-4D88-B21E-0D77E1E00001"
EFT_PROCESS_NAME = "EscapeFromTarkov.exe"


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
