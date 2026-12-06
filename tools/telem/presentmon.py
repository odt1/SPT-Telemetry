"""PresentMon 2.6.0 capture lifecycle and CSV schema normalizer."""

from __future__ import annotations

import csv
import math
import subprocess
import time
from pathlib import Path
from typing import Any

from . import EFT_PROCESS_NAME, find_presentmon_exe, get_qpc_frequency

NORMALIZED_COLUMNS = [
    "cpu_start_qpc",
    "frame_time_ms",
    "cpu_busy_ms",
    "cpu_wait_ms",
    "gpu_latency_ms",
    "gpu_time_ms",
    "gpu_busy_ms",
    "gpu_wait_ms",
    "display_latency_ms",
    "present_mode",
    "dropped",
]

# Lowercased header aliases covering PresentMon 2.6.0 (--v2_metrics --qpc_time) and 1.x fallback.
# Note: CPUStartQPCTime / CPUStartQPCTimeInMs are in milliseconds and handled separately below.
_COLUMN_ALIASES: dict[str, tuple[str, ...]] = {
    "cpu_start_qpc": ("cpustartqpc", "timeinqpc", "qpctime", "cpu_start_qpc"),
    "frame_time_ms": ("frametime", "msbetweenpresents", "msbetweenappstart", "frame_time_ms"),
    "cpu_busy_ms": ("cpubusy", "mscpubusy", "cpu_busy_ms"),
    "cpu_wait_ms": ("cpuwait", "mscpuwait", "cpu_wait_ms"),
    "gpu_latency_ms": ("gpulatency", "msgpulatency", "gpu_latency_ms"),
    "gpu_time_ms": ("gputime", "msgputime", "msuntilrendercomplete", "gpu_time_ms"),
    "gpu_busy_ms": ("gpubusy", "msgpubusy", "msgpuactive", "gpu_busy_ms"),
    "gpu_wait_ms": ("gpuwait", "msgpuwait", "gpu_wait_ms"),
    "display_latency_ms": ("displaylatency", "msuntildisplayed", "display_latency_ms"),
    "present_mode": ("presentmode", "present_mode"),
    "dropped": ("dropped", "wasdropped"),
}

_FLOAT_FIELDS = {
    "frame_time_ms",
    "cpu_busy_ms",
    "cpu_wait_ms",
    "gpu_latency_ms",
    "gpu_time_ms",
    "gpu_busy_ms",
    "gpu_wait_ms",
    "display_latency_ms",
}

_CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


class PresentMonSession:
    """Manages a PresentMon-2.6.0-x64.exe capture subprocess."""

    def __init__(
        self,
        *,
        exe_path: Path | None = None,
        process_name: str = EFT_PROCESS_NAME,
        session_name: str = "ODT_Telem",
    ) -> None:
        self.exe_path = Path(exe_path) if exe_path is not None else find_presentmon_exe()
        self.process_name = process_name
        self.session_name = session_name
        self.proc: subprocess.Popen[str] | None = None
        self.output_csv: Path | None = None
        self.stderr_log_path: Path | None = None
        self._stderr_file: Any = None
        self.started: bool = False
        self.warning: str | None = None

    def _close_stderr_file(self) -> None:
        if self._stderr_file is not None:
            try:
                self._stderr_file.close()
            except Exception:
                pass
            self._stderr_file = None

    def start(self, output_csv: Path, pid: int | None = None) -> dict[str, Any]:
        self._close_stderr_file()
        self.output_csv = Path(output_csv)
        self.output_csv.parent.mkdir(parents=True, exist_ok=True)
        self.stderr_log_path = self.output_csv.parent / "presentmon_stderr.log"
        self.started = False
        self.warning = None

        if not self.exe_path.is_file():
            self.warning = f"PresentMon executable not found at {self.exe_path}; skipping GPU/Present metrics."
            return {"ok": False, "started": False, "warning": self.warning}

        use_pid = pid is not None and not isinstance(pid, bool) and int(pid) > 0
        target_args = ["--process_id", str(int(pid))] if use_pid else ["--process_name", self.process_name]
        cmd = [
            str(self.exe_path),
            *target_args,
            "--session_name",
            self.session_name,
            "--stop_existing_session",
            "--qpc_time",
            "--v2_metrics",
            "--no_console_stats",
            "--output_file",
            str(self.output_csv),
        ]

        try:
            self._stderr_file = self.stderr_log_path.open("w", encoding="utf-8", errors="replace")
            self.proc = subprocess.Popen(
                cmd,
                stdout=subprocess.DEVNULL,
                stderr=self._stderr_file,
                creationflags=_CREATE_NO_WINDOW,
            )
        except OSError as exc:
            self._close_stderr_file()
            self.warning = f"Failed to start PresentMon: {exc}"
            return {"ok": False, "started": False, "warning": self.warning}

        # Brief check to detect immediate privilege or argument failure cleanly.
        try:
            time.sleep(0.35)
            rc = self.proc.poll()
        except BaseException:
            self.stop()
            raise
        if rc is not None:
            try:
                self.proc.wait(timeout=2)
            except Exception:
                pass
            self.proc = None
            self._close_stderr_file()
            stderr_text = ""
            try:
                if self.stderr_log_path and self.stderr_log_path.is_file():
                    stderr_text = self.stderr_log_path.read_text(encoding="utf-8", errors="replace")
            except OSError:
                pass
            detail = (stderr_text or "").strip().splitlines()
            first = detail[0] if detail else f"exit code {rc}"
            if "admin" in first.lower() or "elevat" in first.lower() or "access" in first.lower() or rc == 2:
                self.warning = (
                    f"PresentMon requires Administrator / Performance Log Users permission ({first}); "
                    "continuing without PresentMon."
                )
            else:
                self.warning = f"PresentMon exited immediately ({first}); continuing without PresentMon."
            return {"ok": False, "started": False, "warning": self.warning}

        self.started = True
        return {"ok": True, "started": True, "output_csv": str(self.output_csv), "warning": None}

    def stop(self) -> dict[str, Any]:
        if not self.started and self.proc is None:
            self._close_stderr_file()
            return {"ok": False, "stopped": False, "warning": self.warning}

        # Ask PresentMon to terminate its named ETW session cleanly so CSV buffers flush.
        if self.exe_path.is_file():
            try:
                subprocess.run(
                    [
                        str(self.exe_path),
                        "--terminate_existing_session",
                        "--session_name",
                        self.session_name,
                    ],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=10,
                    creationflags=_CREATE_NO_WINDOW,
                    check=False,
                )
            except Exception:
                pass

        if self.proc is not None:
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                try:
                    self.proc.terminate()
                    self.proc.wait(timeout=3)
                except Exception:
                    try:
                        self.proc.kill()
                        self.proc.wait(timeout=3)
                    except Exception:
                        pass
            finally:
                self.proc = None

        self._close_stderr_file()
        self.started = False
        exists = bool(self.output_csv and self.output_csv.is_file() and self.output_csv.stat().st_size > 0)
        return {
            "ok": exists,
            "stopped": True,
            "output_csv": str(self.output_csv) if self.output_csv else None,
            "stderr_log": str(self.stderr_log_path) if self.stderr_log_path else None,
            "warning": None if exists else "PresentMon stopped with empty or missing CSV output.",
        }


def process_etl_with_presentmon(
    etl_path: Path,
    output_csv: Path,
    *,
    exe_path: Path | None = None,
    process_name: str = EFT_PROCESS_NAME,
    pid: int | None = None,
    timeout: int = 120,
) -> dict[str, Any]:
    """Run PresentMon offline against an existing .etl file."""
    etl_path = Path(etl_path)
    output_csv = Path(output_csv)
    resolved_exe = Path(exe_path) if exe_path is not None else find_presentmon_exe()
    if not resolved_exe.is_file():
        return {"ok": False, "warning": f"PresentMon executable not found at {resolved_exe}"}
    if not etl_path.is_file():
        return {"ok": False, "warning": f"ETL file not found at {etl_path}"}

    output_csv.parent.mkdir(parents=True, exist_ok=True)
    use_pid = pid is not None and not isinstance(pid, bool) and int(pid) > 0
    target_args = ["--process_id", str(int(pid))] if use_pid else ["--process_name", process_name]
    cmd = [
        str(resolved_exe),
        "--etl_file",
        str(etl_path),
        *target_args,
        "--qpc_time",
        "--v2_metrics",
        "--no_console_stats",
        "--output_file",
        str(output_csv),
    ]
    res = subprocess.run(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        creationflags=_CREATE_NO_WINDOW,
        check=False,
    )
    ok = res.returncode == 0 and output_csv.is_file() and output_csv.stat().st_size > 0
    return {
        "ok": ok,
        "output_csv": str(output_csv),
        "returncode": res.returncode,
        "warning": None if ok else (res.stderr.strip() or f"PresentMon --etl_file failed (rc={res.returncode})"),
    }


def normalize_presentmon_csv(
    raw_csv: Path,
    norm_csv: Path,
    *,
    qpc_freq: int | None = None,
) -> dict[str, Any]:
    """Normalize PresentMon 2.x/1.x CSV headers and values into presentmon_norm.csv."""
    raw_csv = Path(raw_csv)
    norm_csv = Path(norm_csv)
    if not raw_csv.is_file() or raw_csv.stat().st_size == 0:
        return {"ok": False, "rows": 0, "norm_csv": str(norm_csv), "warning": "Raw PresentMon CSV missing or empty."}

    freq = qpc_freq or get_qpc_frequency()
    rows_written = 0

    with raw_csv.open("r", encoding="utf-8-sig", errors="replace", newline="") as fin:
        reader = csv.DictReader(fin)
        if not reader.fieldnames:
            return {"ok": False, "rows": 0, "norm_csv": str(norm_csv), "warning": "PresentMon CSV has no header."}

        lower_to_actual = {name.strip().lower(): name for name in reader.fieldnames if name}
        col_map: dict[str, str | None] = {}
        for target, aliases in _COLUMN_ALIASES.items():
            found = None
            for alias in aliases:
                if alias in lower_to_actual:
                    found = lower_to_actual[alias]
                    break
            col_map[target] = found

        displayed_time_col = lower_to_actual.get("displayedtime")
        cpu_start_ms_col = (
            lower_to_actual.get("cpustartqpctimeinms")
            or lower_to_actual.get("cpustartqpctime")
        )

        norm_csv.parent.mkdir(parents=True, exist_ok=True)
        with norm_csv.open("w", encoding="utf-8", newline="") as fout:
            writer = csv.writer(fout, lineterminator="\n")
            writer.writerow(NORMALIZED_COLUMNS)

            for row in reader:
                qpc_raw = _get_clean(row, col_map["cpu_start_qpc"])
                qpc_int = _parse_qpc(qpc_raw, freq)
                if qpc_int is None and cpu_start_ms_col:
                    ms_raw = _get_clean(row, cpu_start_ms_col)
                    ms_val = _parse_float(ms_raw)
                    if ms_val is not None:
                        qpc_int = int(round(ms_val * freq / 1000.0))
                if qpc_int is None:
                    continue

                out_row: list[Any] = [qpc_int]
                for col in NORMALIZED_COLUMNS[1:]:
                    raw_val = _get_clean(row, col_map[col])
                    if col in _FLOAT_FIELDS:
                        val = _parse_float(raw_val)
                        out_row.append("" if val is None else f"{val:.4f}")
                    elif col == "present_mode":
                        out_row.append(raw_val)
                    elif col == "dropped":
                        out_row.append(
                            _parse_dropped(
                                raw_val,
                                _get_clean(row, displayed_time_col),
                                has_displayed_col=displayed_time_col is not None,
                            )
                        )
                    else:
                        out_row.append(raw_val)

                writer.writerow(out_row)
                rows_written += 1

    return {
        "ok": rows_written > 0,
        "rows": rows_written,
        "norm_csv": str(norm_csv),
        "warning": None if rows_written > 0 else "No valid rows found in PresentMon CSV.",
    }


def _get_clean(row: dict[str, Any], col: str | None) -> str:
    if not col:
        return ""
    v = row.get(col)
    if v is None:
        return ""
    s = str(v).strip()
    if s.upper() in ("NA", "NAN", "NULL", "-"):
        return ""
    return s


def _parse_float(raw: str) -> float | None:
    if not raw:
        return None
    try:
        val = float(raw)
        if not math.isfinite(val):
            return None
        return val
    except ValueError:
        return None


def _parse_qpc(raw: str, qpc_freq: int) -> int | None:
    if not raw:
        return None
    try:
        if "." not in raw and "e" not in raw.lower():
            return int(raw)
        val = float(raw)
        if not math.isfinite(val):
            return None
        # If value looks like raw integer ticks formatted as float (large), preserve directly;
        # otherwise treat as seconds.
        if val >= 1e9:
            return int(round(val))
        return int(round(val * qpc_freq))
    except ValueError:
        return None


def _parse_dropped(raw_dropped: str, raw_displayed_time: str, *, has_displayed_col: bool = False) -> int:
    if raw_dropped:
        low = raw_dropped.lower()
        if low in ("1", "true", "yes"):
            return 1
        if low in ("0", "false", "no"):
            return 0
    # In PresentMon v2 output without a Dropped column, DisplayedTime is NA when a frame was dropped.
    if has_displayed_col and raw_displayed_time == "":
        return 1
    return 0
