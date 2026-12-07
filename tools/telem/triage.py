"""Multi-zip and multi-directory replay triage analyzer for SPT-Telemetry."""

from __future__ import annotations

import bisect
import csv
import io
import json
import math
import re
import statistics
import zipfile
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterator, Sequence

from .report import (
    _extract_hang_event_stack_weights,
    _extract_hang_event_top_symbol,
    _format_dxgi_vram,
    _is_headless_status,
    _summarize_hangs,
    _summarize_session_raids,
)

MAX_TEXT_BYTES = 32 * 1024 * 1024
MAX_STREAM_BYTES = 64 * 1024 * 1024
MAX_FRAME_ROWS = 1_000_000

_STAMP_RE = re.compile(r"(\d{8}-\d{6})")
_EFT_VER_RE = re.compile(r"(\d+\.\d+\.\d+\.\d+\.\d+)")
_DMD_RE = re.compile(r"DMD<([^>]+)>")
_FRAC_SEC_RE = re.compile(r"(\.\d{6})\d+")
_SEVERITY_RANK = {"HIGH": 0, "MEDIUM": 1, "LOW": 2, "INFO": 3}

# Known conflict / hazard keyword matchers (checked against lowercase guid + name).
_RAM_CLEANER_TOKENS = (
    "transitramcleaner",
    "ramcleaner",
    "ram cleaner",
    "memorycleaner",
    "memory cleaner",
    "raidmenucleanupfix",
    "gc.cleaner",
)
_VRAM_CLEANER_TOKENS = (
    "sptvramcleaner",
    "vramcleaner",
    "vram cleaner",
)
_DECLUTTER_MIP_TOKENS = (
    "declutter",
    "grasscutter",
    "grass cutter",
    "mipstreaming",
    "mip streaming",
    "texturestreaming",
)
_PROFILER_MOD_TOKENS = (
    "raidprofiler",
    "raid profiler",
    "modprofiler",
    "mod profiler",
)
_F10_MOD_TOKENS = (
    "realsoundsimulation",
    "real sound simulation",
)
_SVM_TOKENS = (
    "servervaluemodifier",
    "server value modifier",
    "ghostfenixx-svm",
    "kmyuhkyuk-svm",
)


def _f(val: Any) -> float | None:
    if val is None or isinstance(val, bool):
        return None
    try:
        v = float(val)
        return None if (math.isnan(v) or math.isinf(v)) else v
    except (TypeError, ValueError):
        return None


def _i(val: Any) -> int | None:
    if val is None or isinstance(val, bool):
        return None
    try:
        return int(float(val))
    except (TypeError, ValueError):
        return None


def _fmt(val: Any, digits: int = 1) -> str:
    v = _f(val)
    if v is None:
        return "-"
    return f"{v:.{digits}f}"


def _parse_iso_utc(raw: Any) -> datetime | None:
    if isinstance(raw, datetime):
        return raw.replace(tzinfo=timezone.utc) if raw.tzinfo is None else raw.astimezone(timezone.utc)
    if not isinstance(raw, str):
        return None
    s = raw.strip()
    if not s:
        return None
    if s.endswith(("Z", "z")):
        s = s[:-1] + "+00:00"
    s = _FRAC_SEC_RE.sub(r"\1", s)
    try:
        dt = datetime.fromisoformat(s)
        return dt.replace(tzinfo=timezone.utc) if dt.tzinfo is None else dt.astimezone(timezone.utc)
    except ValueError:
        return None


def _parse_stamp_utc(name: str) -> datetime | None:
    m = _STAMP_RE.search(name or "")
    if not m:
        return None
    try:
        return datetime.strptime(m.group(1), "%Y%m%d-%H%M%S").replace(tzinfo=timezone.utc)
    except ValueError:
        return None


def _percentile(sorted_vals: list[float], q: float) -> float | None:
    if not sorted_vals:
        return None
    if len(sorted_vals) == 1:
        return sorted_vals[0]
    pos = q * (len(sorted_vals) - 1)
    lo = int(math.floor(pos))
    hi = min(len(sorted_vals) - 1, int(math.ceil(pos)))
    if lo == hi:
        return sorted_vals[lo]
    frac = pos - lo
    return sorted_vals[lo] + frac * (sorted_vals[hi] - sorted_vals[lo])


class _BoundedReader(io.BufferedIOBase):
    """Byte-limited stream wrapper for safe bounded decompression/reading."""

    def __init__(self, stream: Any, max_bytes: int, label: str) -> None:
        self._stream = stream
        self._max_bytes = max_bytes
        self._label = label
        self._total = 0

    def readable(self) -> bool:
        return True

    def writable(self) -> bool:
        return False

    def seekable(self) -> bool:
        return False

    def flush(self) -> None:
        return None

    @property
    def closed(self) -> bool:
        return bool(getattr(self._stream, "closed", False))

    def close(self) -> None:
        self._stream.close()

    def _check(self, data: bytes) -> bytes:
        self._total += len(data)
        if self._total > self._max_bytes:
            raise ValueError(
                f"Stream '{self._label}' exceeds max allowed size ({self._max_bytes} bytes)"
            )
        return data

    def read(self, size: int | None = -1) -> bytes:
        req = 65536 if (size is None or size < 0) else min(size, 65536)
        return self._check(self._stream.read(req))

    def read1(self, size: int = -1) -> bytes:
        req = 65536 if (size is None or size < 0) else min(size, 65536)
        fn = getattr(self._stream, "read1", self._stream.read)
        return self._check(fn(req))


class _ReplayReader:
    """Read replay files directly from a directory or in-memory from a .zip archive."""

    def __init__(self, path: Path, kind: str) -> None:
        self.path = Path(path).resolve()
        self.kind = kind
        self._zf: zipfile.ZipFile | None = None
        self._zip_map: dict[str, zipfile.ZipInfo] = {}

    def __enter__(self) -> "_ReplayReader":
        if self.kind == "zip":
            self._zf = zipfile.ZipFile(self.path, "r")
            entries: list[tuple[str, zipfile.ZipInfo]] = []
            for info in self._zf.infolist():
                if info.is_dir():
                    continue
                norm = info.filename.replace("\\", "/")
                if not norm or norm.endswith("/"):
                    continue
                norm_stripped = norm.lstrip("/")
                if not norm_stripped or norm_stripped.split("/", 1)[0] == "__MACOSX":
                    continue
                entries.append((norm_stripped, info))

            # Strip common single top-level directory prefix if present (ignoring __MACOSX).
            prefix = ""
            top_dirs = {m.split("/", 1)[0] for m, _ in entries if "/" in m}
            has_root_marker = any(m.lower() in ("frames.csv", "replay_manifest.json") for m, _ in entries)
            if not has_root_marker and len(top_dirs) == 1:
                cand_prefix = next(iter(top_dirs)) + "/"
                if any(
                    m.startswith(cand_prefix) and m[len(cand_prefix) :].lower() in ("frames.csv", "replay_manifest.json")
                    for m, _ in entries
                ):
                    prefix = cand_prefix

            for norm_name, info in entries:
                rel = norm_name[len(prefix) :] if prefix and norm_name.startswith(prefix) else norm_name
                rel_norm = rel.lstrip("/")
                if rel_norm:
                    self._zip_map[rel_norm.lower()] = info
        return self

    def __exit__(self, *_exc: Any) -> None:
        if self._zf is not None:
            self._zf.close()
            self._zf = None

    def exists(self, rel_path: str) -> bool:
        norm = rel_path.replace("\\", "/").lstrip("/")
        if self.kind == "zip":
            return norm.lower() in self._zip_map
        return (self.path / norm).is_file()

    def read_text(self, rel_path: str) -> str | None:
        norm = rel_path.replace("\\", "/").lstrip("/")
        if self.kind == "zip":
            if self._zf is None:
                return None
            info = self._zip_map.get(norm.lower())
            if info is None:
                return None
            try:
                with self._zf.open(info, "r") as fh:
                    raw = fh.read(MAX_TEXT_BYTES + 1)
                if len(raw) > MAX_TEXT_BYTES:
                    raise ValueError(
                        f"Zip entry '{info.filename}' exceeds max text size ({MAX_TEXT_BYTES} bytes)"
                    )
                return raw.decode("utf-8-sig", errors="replace")
            except ValueError:
                raise
            except Exception:
                return None
        target = self.path / norm
        if not target.is_file():
            return None
        try:
            if target.stat().st_size > MAX_TEXT_BYTES:
                raise ValueError(
                    f"File '{target.name}' exceeds max text size ({MAX_TEXT_BYTES} bytes)"
                )
            with target.open("rb") as fh:
                raw = fh.read(MAX_TEXT_BYTES + 1)
            if len(raw) > MAX_TEXT_BYTES:
                raise ValueError(
                    f"File '{target.name}' exceeds max text size ({MAX_TEXT_BYTES} bytes)"
                )
            return raw.decode("utf-8-sig", errors="replace")
        except ValueError:
            raise
        except OSError:
            return None

    def read_json(self, rel_path: str) -> Any | None:
        raw = self.read_text(rel_path)
        if not raw:
            return None
        try:
            return json.loads(raw)
        except Exception:
            return None

    def iter_lines(self, rel_path: str) -> Iterator[str]:
        norm = rel_path.replace("\\", "/").lstrip("/")
        if self.kind == "zip":
            if self._zf is None:
                return
            info = self._zip_map.get(norm.lower())
            if info is None:
                return
            with self._zf.open(info, "r") as raw_fh:
                bounded = _BoundedReader(raw_fh, MAX_STREAM_BYTES, info.filename)
                with io.TextIOWrapper(bounded, encoding="utf-8-sig", errors="replace", newline="") as txt_fh:
                    for line in txt_fh:
                        yield line
            return
        target = self.path / norm
        if not target.is_file():
            return
        with target.open("rb") as raw_fh:
            bounded = _BoundedReader(raw_fh, MAX_STREAM_BYTES, target.name)
            with io.TextIOWrapper(bounded, encoding="utf-8-sig", errors="replace", newline="") as fh:
                for line in fh:
                    yield line


def _is_replay_zip(zip_path: Path) -> bool:
    if not zip_path.is_file() or zip_path.suffix.lower() != ".zip":
        return False
    if not zipfile.is_zipfile(zip_path):
        return False
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            for info in zf.infolist():
                if info.is_dir():
                    continue
                norm = info.filename.replace("\\", "/").strip("/")
                if not norm or norm.split("/", 1)[0] == "__MACOSX":
                    continue
                parts = norm.split("/")
                if len(parts) <= 2 and parts[-1].lower() in ("replay_manifest.json", "frames.csv"):
                    return True
    except Exception:
        return False
    return False


def _is_replay_dir(dir_path: Path) -> bool:
    return dir_path.is_dir() and (
        (dir_path / "replay_manifest.json").is_file() or (dir_path / "frames.csv").is_file()
    )


def discover_replays(paths: Sequence[str | Path]) -> list[tuple[str, Path]]:
    """Recursively discover replay .zip archives and unpacked replay directories."""
    found_dirs: list[Path] = []
    found_zips: list[Path] = []
    seen_dirs: set[Path] = set()
    seen_zips: set[Path] = set()

    def _walk_dir(cur: Path) -> None:
        resolved = cur.resolve()
        if _is_replay_dir(resolved):
            if resolved not in seen_dirs:
                seen_dirs.add(resolved)
                found_dirs.append(resolved)
            return
        try:
            children = sorted(resolved.iterdir(), key=lambda p: p.name.lower())
        except OSError:
            return
        for child in children:
            if child.is_dir():
                if child.name.lower() in ("snapshots", "logs", "logs_slice", "probes", "__pycache__", ".git"):
                    continue
                _walk_dir(child)
            elif child.is_file() and child.suffix.lower() == ".zip":
                rc = child.resolve()
                if rc not in seen_zips and _is_replay_zip(rc):
                    seen_zips.add(rc)
                    found_zips.append(rc)

    for raw in paths:
        p = Path(raw).resolve()
        if not p.exists():
            raise FileNotFoundError(f"Triage input path not found: {raw}")
        if p.is_file():
            if _is_replay_zip(p):
                if p not in seen_zips:
                    seen_zips.add(p)
                    found_zips.append(p)
            else:
                raise ValueError(f"File is not a valid replay .zip archive: {p}")
        elif p.is_dir():
            _walk_dir(p)

    # Avoid double-counting when <stem>.zip sits alongside its already-extracted sibling <stem>/ directory.
    dir_keys = {(d.parent, d.name.lower()) for d in found_dirs}
    items: list[tuple[str, Path]] = [("dir", d) for d in found_dirs]
    for z in found_zips:
        if (z.parent, z.stem.lower()) in dir_keys:
            continue
        items.append(("zip", z))
    return items


def _scan_frames_csv(reader: _ReplayReader, *, skip_settle: bool) -> tuple[dict[str, Any], int]:
    dts: list[float] = []
    time_dt_rows: list[tuple[float, float, int, int]] = []
    sim_vals: list[float] = []
    plw_vals: list[float] = []
    bots_vals: list[int] = []
    mono_vals: list[float] = []
    gc_frames = 0
    hitch_50 = 0
    hitch_100 = 0
    first_t: float | None = None
    last_t: float | None = None
    skipped_settle = 0

    csv_reader = csv.DictReader(reader.iter_lines("frames.csv"))
    for row_idx, row in enumerate(csv_reader):
        if row_idx >= MAX_FRAME_ROWS:
            break
        if skip_settle and (row.get("is_settle") or "").strip() == "1":
            skipped_settle += 1
            continue
        dt = _f(row.get("dt_ms"))
        t = _f(row.get("time_s"))
        if dt is None:
            continue
        dts.append(dt)
        if t is not None:
            if first_t is None:
                first_t = t
            last_t = t
        if dt >= 50.0:
            hitch_50 += 1
        if dt >= 100.0:
            hitch_100 += 1

        gc_d = _i(row.get("gc_gen0_delta")) or 0
        if gc_d > 0:
            gc_frames += 1

        if t is not None and dt >= 40.0:
            fno = _i(row.get("frame")) or 0
            time_dt_rows.append((t, dt, fno, gc_d))

        mh = _f(row.get("mono_heap_mb"))
        if mh is not None and mh > 0:
            mono_vals.append(mh)

        ba = _i(row.get("bots_alive"))
        if ba is not None and ba >= 0:
            bots_vals.append(ba)

        s_early = _f(row.get("stage_early_ms"))
        s_fixed = _f(row.get("stage_fixed_ms"))
        s_upd = _f(row.get("stage_update_ms"))
        s_prel = _f(row.get("stage_prelate_ms"))
        s_postl = _f(row.get("stage_postlate_ms"))
        if (
            s_early is not None and s_early >= 0
            and s_fixed is not None and s_fixed >= 0
            and s_upd is not None and s_upd >= 0
            and s_prel is not None and s_prel >= 0
            and s_postl is not None and s_postl >= 0
        ):
            sim_vals.append(s_early + s_fixed + s_upd + s_prel + s_postl)
        if s_postl is not None and s_postl >= 0:
            main_t = _f(row.get("main_total_ms")) or 0.0
            optic_t = _f(row.get("optic_total_ms")) or 0.0
            other_t = _f(row.get("other_cams_ms")) or 0.0
            plw_vals.append(max(0.0, s_postl - main_t - optic_t - other_t))

    if not dts:
        return ({}, skipped_settle)

    sorted_dts = sorted(dts)
    mean_dt = sum(dts) / len(dts)
    med_dt = _percentile(sorted_dts, 0.50) or mean_dt
    p95_dt = _percentile(sorted_dts, 0.95) or mean_dt
    p99_dt = _percentile(sorted_dts, 0.99) or mean_dt
    max_dt = sorted_dts[-1]
    spike_thresh = max(50.0, 2.5 * med_dt)
    spikes = [
        {"time_s": round(t, 4), "dt_ms": round(dt, 2), "frame": fno, "gc_gen0_delta": gc_d}
        for (t, dt, fno, gc_d) in time_dt_rows
        if dt >= spike_thresh
    ]
    duration_sec = max(0.0, (last_t - first_t)) if (first_t is not None and last_t is not None) else 0.0

    return (
        {
            "frame_count": len(dts),
            "duration_sec": round(duration_sec, 2),
            "mean_dt_ms": round(mean_dt, 3),
            "median_dt_ms": round(med_dt, 3),
            "p95_dt_ms": round(p95_dt, 3),
            "p99_dt_ms": round(p99_dt, 3),
            "max_dt_ms": round(max_dt, 2),
            "fps_mean": round(1000.0 / mean_dt, 1) if mean_dt > 0.01 else 0.0,
            "fps_p50": round(1000.0 / med_dt, 1) if med_dt > 0.01 else 0.0,
            "hitch_50_count": hitch_50,
            "hitch_100_count": hitch_100,
            "gc_gen0_frames": gc_frames,
            "mono_heap_min_mb": round(min(mono_vals), 1) if mono_vals else None,
            "mono_heap_max_mb": round(max(mono_vals), 1) if mono_vals else None,
            "mono_heap_end_mb": round(mono_vals[-1], 1) if mono_vals else None,
            "bots_alive_mean": round(sum(bots_vals) / len(bots_vals), 1) if bots_vals else None,
            "bots_alive_max": max(bots_vals) if bots_vals else None,
            "mean_sim_ms": round(sum(sim_vals) / len(sim_vals), 2) if sim_vals else None,
            "mean_postlate_wait": round(sum(plw_vals) / len(plw_vals), 2) if plw_vals else None,
            "spike_threshold_ms": round(spike_thresh, 2),
            "spikes": spikes,
        },
        skipped_settle,
    )


def _analyze_frames_csv(reader: _ReplayReader) -> dict[str, Any]:
    """Stream frames.csv to compute frametime percentiles, hitch counts, memory/bot stats, and spike list."""
    if not reader.exists("frames.csv"):
        return {}
    stats, skipped_settle = _scan_frames_csv(reader, skip_settle=True)
    if not stats and skipped_settle > 0:
        stats, _ = _scan_frames_csv(reader, skip_settle=False)
    return stats


def _load_events(reader: _ReplayReader) -> list[dict[str, Any]]:
    if not reader.exists("events.jsonl"):
        return []
    out: list[dict[str, Any]] = []
    for raw_line in reader.iter_lines("events.jsonl"):
        s = raw_line.strip()
        if not s:
            continue
        try:
            obj = json.loads(s)
        except Exception:
            continue
        if not isinstance(obj, dict):
            continue
        out.append(
            {
                "time_s": _f(obj.get("TimeSec", obj.get("time_s", obj.get("time_sec")))),
                "frame": _i(obj.get("Frame", obj.get("frame"))),
                "kind": str(obj.get("Kind") or obj.get("kind") or "event"),
                "domain": str(obj.get("Domain") or obj.get("domain") or ""),
                "data": obj.get("Data") if isinstance(obj.get("Data"), dict) else (obj.get("data") if isinstance(obj.get("data"), dict) else {}),
            }
        )
    return out


def _cluster_spikes(spikes: list[dict[str, Any]], cluster_gap_sec: float = 0.75) -> list[dict[str, Any]]:
    """Collapse multi-frame hitch bursts within cluster_gap_sec into single peak events."""
    if not spikes:
        return []
    ordered = sorted(spikes, key=lambda s: float(s["time_s"]))
    clusters: list[dict[str, Any]] = []
    cur_peak = dict(ordered[0])
    cur_end_t = float(ordered[0]["time_s"])
    cur_gc = int(ordered[0].get("gc_gen0_delta") or 0)
    cur_frames = {int(ordered[0].get("frame") or 0)}

    for sp in ordered[1:]:
        t = float(sp["time_s"])
        if (t - cur_end_t) <= cluster_gap_sec:
            cur_end_t = t
            cur_gc += int(sp.get("gc_gen0_delta") or 0)
            cur_frames.add(int(sp.get("frame") or 0))
            if float(sp["dt_ms"]) > float(cur_peak["dt_ms"]):
                cur_peak = dict(sp)
        else:
            cur_peak["gc_gen0_delta"] = cur_gc
            cur_peak["frames"] = cur_frames
            clusters.append(cur_peak)
            cur_peak = dict(sp)
            cur_end_t = t
            cur_gc = int(sp.get("gc_gen0_delta") or 0)
            cur_frames = {int(sp.get("frame") or 0)}

    cur_peak["gc_gen0_delta"] = cur_gc
    cur_peak["frames"] = cur_frames
    clusters.append(cur_peak)
    return clusters


def _find_periodic_chains(
    events: list[dict[str, Any]],
    *,
    duration_sec: float,
    min_period_sec: float = 2.0,
    max_period_sec: float = 120.0,
    max_cv: float = 0.10,
    min_intervals: int = 3,
    include_burst_frames: bool = False,
) -> list[dict[str, Any]]:
    """Detect statistically significant repeating periodic chains among spike timestamps."""
    if len(events) > 150:
        top_events = sorted(events, key=lambda e: (-float(e.get("dt_ms") or 0.0), float(e["time_s"])))[:150]
        events = sorted(top_events, key=lambda e: float(e["time_s"]))
    else:
        events = sorted(events, key=lambda e: float(e["time_s"]))

    m = len(events)
    if m < min_intervals + 1:
        return []

    times = [float(e["time_s"]) for e in events]
    span = max(float(duration_sec or 0.0), times[-1] - times[0], 1.0)
    lam = m / span
    n_pairs = max(1, m * (m - 1) // 2)

    candidates: list[dict[str, Any]] = []
    seen_chains: set[tuple[int, ...]] = set()

    for i in range(m):
        for j in range(i + 1, m):
            p0 = times[j] - times[i]
            if p0 < min_period_sec or p0 > max_period_sec:
                continue
            search_tol = min(1.5, max(0.35, 0.08 * p0))
            chain = [i, j]
            running_p = p0
            cursor = j
            while True:
                target_t = times[chain[-1]] + running_p
                best_k: int | None = None
                best_err = search_tol + 1.0
                k = bisect.bisect_left(times, target_t - search_tol, cursor + 1)
                while k < m:
                    diff = times[k] - target_t
                    if diff > search_tol:
                        break
                    err = abs(diff)
                    if err <= search_tol and err < best_err:
                        best_err = err
                        best_k = k
                    k += 1
                if best_k is None:
                    break
                chain.append(best_k)
                cursor = best_k
                running_p = (times[chain[-1]] - times[chain[0]]) / (len(chain) - 1)

            n_intervals = len(chain) - 1
            if n_intervals < min_intervals:
                continue

            key = tuple(chain)
            if key in seen_chains:
                continue
            seen_chains.add(key)

            deltas = [times[chain[x + 1]] - times[chain[x]] for x in range(n_intervals)]
            mean_p = statistics.mean(deltas)
            std_p = statistics.stdev(deltas) if len(deltas) >= 2 else 0.0
            cv = (std_p / mean_p) if mean_p > 1e-6 else 1.0
            if cv >= max_cv:
                continue

            # Reject false chains arising from dense random spikes using a Poisson arrival bound.
            max_dev = max(abs(d - mean_p) for d in deltas)
            obs_half_win = max(0.10, max_dev)
            p_hit = 1.0 - math.exp(-lam * 2.0 * obs_half_win)
            expected_false = n_pairs * (p_hit ** max(1, n_intervals - 1))
            full_coverage = len(chain) == m
            if not full_coverage and expected_false > 0.12:
                continue

            chain_events = [events[idx] for idx in chain]
            burst_frames = [
                set(e["frames"]) if isinstance(e.get("frames"), set) else {int(e.get("frame") or 0)}
                for e in chain_events
            ]
            cand_entry: dict[str, Any] = {
                "period_sec": round(mean_p, 3),
                "jitter_std_sec": round(std_p, 3),
                "cv_pct": round(cv * 100.0, 2),
                "intervals_count": n_intervals,
                "spike_count": len(chain),
                "mean_dt_ms": round(sum(float(e["dt_ms"]) for e in chain_events) / len(chain_events), 1),
                "max_dt_ms": round(max(float(e["dt_ms"]) for e in chain_events), 1),
                "gc_spike_count": sum(1 for e in chain_events if int(e.get("gc_gen0_delta") or 0) > 0),
                "timestamps_s": [round(float(e["time_s"]), 2) for e in chain_events],
                "frames": [int(e.get("frame") or 0) for e in chain_events],
                "expected_false": round(expected_false, 4),
                "_indices": set(chain),
            }
            if include_burst_frames:
                cand_entry["_burst_frames"] = burst_frames
            candidates.append(cand_entry)

    # Prefer longer chains, tighter CV, and fundamental periods over 2x/3x harmonics.
    candidates.sort(key=lambda c: (-c["spike_count"], c["cv_pct"], c["period_sec"]))
    kept: list[dict[str, Any]] = []
    for cand in candidates:
        dup = False
        for existing in kept:
            overlap = len(cand["_indices"] & existing["_indices"])
            if overlap >= max(2, len(cand["_indices"]) // 2):
                dup = True
                break
            if overlap > 0:
                ratio = cand["period_sec"] / max(existing["period_sec"], 0.001)
                if abs(ratio - round(ratio)) < 0.08 and round(ratio) >= 1:
                    dup = True
                    break
        if not dup:
            kept.append(cand)
    for k in kept:
        k.pop("_indices", None)
    return kept


def detect_periodic_hitches(
    spikes: list[dict[str, Any]],
    *,
    median_dt_ms: float = 16.0,
    duration_sec: float = 60.0,
    events: list[dict[str, Any]] | None = None,
    hangs_raw: Any = None,
    errors_raw: dict[str, Any] | None = None,
) -> list[dict[str, Any]]:
    """Detect repeating periodic hitch patterns and correlate them with events, hangs, and errors."""
    if not spikes:
        return []

    clustered = _cluster_spikes(spikes, cluster_gap_sec=0.75)
    patterns = _find_periodic_chains(clustered, duration_sec=duration_sec, include_burst_frames=True)

    # Second pass on major spikes (>= max(100 ms, 4 * median)) to reveal periodic flushes buried in micro-hitches.
    major_thresh = max(100.0, 4.0 * max(1.0, float(median_dt_ms or 16.0)))
    major_clustered = [e for e in clustered if float(e["dt_ms"]) >= major_thresh]
    if len(major_clustered) >= 4 and len(major_clustered) < len(clustered):
        major_patterns = _find_periodic_chains(major_clustered, duration_sec=duration_sec, include_burst_frames=True)
        for mp in major_patterns:
            if not any(abs(mp["period_sec"] - p["period_sec"]) <= max(0.5, 0.08 * p["period_sec"]) for p in patterns):
                mp["subset"] = f"major_spikes(>={major_thresh:.0f}ms)"
                patterns.append(mp)

    # Correlate each detected pattern with events.jsonl, hangs.json, and errors.json.
    ev_list = events or []
    hang_events: list[dict[str, Any]] = []
    if isinstance(hangs_raw, dict):
        for k in ("events", "recent_events", "freezes", "hitches", "samples"):
            if isinstance(hangs_raw.get(k), list):
                hang_events.extend(e for e in hangs_raw[k] if isinstance(e, dict))
    elif isinstance(hangs_raw, list):
        hang_events.extend(e for e in hangs_raw if isinstance(e, dict))

    err_list = (errors_raw.get("errors") or []) if isinstance(errors_raw, dict) else []

    for pat in patterns:
        corr_events: Counter[str] = Counter()
        corr_hangs: Counter[str] = Counter()
        corr_errors: Counter[str] = Counter()
        ts_list = pat["timestamps_s"]
        frame_list = pat["frames"]
        burst_frame_sets = pat.pop("_burst_frames", None) or [{f} for f in frame_list]

        for t_s, f_set in zip(ts_list, burst_frame_sets):
            pos_frames = [f for f in f_set if f > 0]
            for ev in ev_list:
                et = ev.get("time_s")
                ef = ev.get("frame")
                if (et is not None and abs(et - t_s) <= 0.6) or (
                    ef is not None and any(abs(ef - fno) <= 2 for fno in pos_frames)
                ):
                    corr_events[ev["kind"]] += 1
            for he in hang_events:
                ht = _f(he.get("time_s", he.get("time_sec", he.get("TimeSec"))))
                hf = _i(he.get("frame", he.get("Frame")))
                if (ht is not None and abs(ht - t_s) <= 0.6) or (
                    hf is not None and any(abs(hf - fno) <= 2 for fno in pos_frames)
                ):
                    fr = _extract_hang_event_top_symbol(he)
                    corr_hangs[str(fr or "hang_event")] += 1
            if pos_frames:
                for er in err_list:
                    if not isinstance(er, dict):
                        continue
                    ff = _i(er.get("first_frame"))
                    lf = _i(er.get("last_frame"))
                    if ff is not None and lf is not None:
                        matched = False
                        for fno in pos_frames:
                            near_endpoint = abs(fno - ff) <= 2 or abs(fno - lf) <= 2
                            short_burst = (lf - ff) <= 10 and (ff - 2) <= fno <= (lf + 2)
                            if near_endpoint or short_burst:
                                matched = True
                                break
                        if matched:
                            lbl = str(er.get("attributed_assembly") or er.get("source") or "error")
                            corr_errors[lbl] += 1

        pat["correlations"] = {
            "events": dict(corr_events.most_common(5)),
            "hangs": dict(corr_hangs.most_common(3)),
            "errors": dict(corr_errors.most_common(3)),
            "gc_gen0_matches": pat["gc_spike_count"],
        }

    patterns.sort(key=lambda p: (-p["spike_count"], p["cv_pct"], p["period_sec"]))
    return patterns


def _extract_server_mods(mods_raw: Any, server_mods_raw: Any, manifest_raw: Any, status_raw: Any = None) -> list[dict[str, str]]:
    """Collect server mod descriptors from status.json, mods.json, server_mods.json, or replay_manifest.json."""
    raw_items: list[Any] = []
    status_sm = status_raw.get("server_mods") if isinstance(status_raw, dict) else None
    for src in (
        (status_sm.get("mods") if isinstance(status_sm, dict) else status_sm),
        (mods_raw.get("server_mods") if isinstance(mods_raw, dict) else None),
        (server_mods_raw.get("mods") if isinstance(server_mods_raw, dict) else server_mods_raw),
        (manifest_raw.get("server_mods") if isinstance(manifest_raw, dict) else None),
    ):
        if isinstance(src, list):
            raw_items.extend(src)
        elif isinstance(src, dict):
            for k, v in src.items():
                if isinstance(v, dict):
                    item = dict(v)
                    item.setdefault("name", str(k))
                    raw_items.append(item)
                else:
                    raw_items.append({"name": str(k), "version": str(v)})

    out: list[dict[str, str]] = []
    seen: set[str] = set()
    for it in raw_items:
        if isinstance(it, str):
            name = it.strip()
            guid = name
            ver = ""
        elif isinstance(it, dict):
            name = str(it.get("name") or it.get("mod_name") or it.get("guid") or it.get("id") or "").strip()
            guid = str(it.get("guid") or it.get("id") or name).strip()
            ver = str(it.get("version") or "").strip()
        else:
            continue
        if not name:
            continue
        key = (guid or name).lower()
        if key in seen:
            continue
        seen.add(key)
        out.append({"guid": guid, "name": name, "version": ver})
    return out


def _extract_harmony_summary(harmony_raw: Any) -> dict[str, Any]:
    if not isinstance(harmony_raw, dict):
        return {}
    per_owner = harmony_raw.get("per_owner_counts") if isinstance(harmony_raw.get("per_owner_counts"), dict) else {}
    colls = harmony_raw.get("collisions") if isinstance(harmony_raw.get("collisions"), list) else []

    explicit_async = harmony_raw.get("async_transpiler_hazards")
    async_hazards: list[dict[str, Any]] = []
    seen_targets: set[str] = set()
    if isinstance(explicit_async, list):
        for h in explicit_async:
            if isinstance(h, dict):
                tgt = str(h.get("target") or h.get("method") or "?")
                seen_targets.add(tgt)
                async_hazards.append(
                    {
                        "target": tgt,
                        "owners": list(h.get("owners") or h.get("transpiler_owners") or []),
                    }
                )
            elif isinstance(h, str):
                seen_targets.add(h)
                async_hazards.append({"target": h, "owners": []})

    high_risk_collisions: list[dict[str, Any]] = []
    for c in colls:
        if not isinstance(c, dict):
            continue
        tgt = str(c.get("target") or c.get("method") or "")
        owners = list(c.get("owners") or [])
        risk_flags = list(c.get("risk_flags") or [])
        transpilers = c.get("transpilers") or []
        il_manips = c.get("il_manipulators") or []
        if "movenext" in tgt.lower() and (transpilers or il_manips) and tgt not in seen_targets:
            seen_targets.add(tgt)
            tr_owners = sorted(
                {
                    str(p.get("owner") or "")
                    for p in (list(transpilers) + list(il_manips))
                    if isinstance(p, dict) and p.get("owner")
                }
            )
            async_hazards.append({"target": tgt, "owners": tr_owners or owners})
        if risk_flags:
            high_risk_collisions.append(
                {
                    "target": tgt,
                    "owners": owners,
                    "risk_flags": risk_flags,
                }
            )

    top_owners = sorted(
        ((str(k), int(v or 0)) for k, v in per_owner.items()),
        key=lambda kv: (-kv[1], kv[0]),
    )[:10]

    return {
        "total_patched_methods": _i(harmony_raw.get("total_patched_methods", harmony_raw.get("patched_methods_count"))),
        "total_collisions": _i(harmony_raw.get("total_collisions")) if harmony_raw.get("total_collisions") is not None else len(colls),
        "gshared_hazards_count": _i(harmony_raw.get("gshared_hazards_count")) or len(harmony_raw.get("gshared_hazards") or []),
        "inline_suspects_count": _i(harmony_raw.get("inline_suspects_count")) or len(harmony_raw.get("inline_suspects") or []),
        "per_owner_counts": per_owner,
        "top_owners": top_owners,
        "async_transpiler_hazards": async_hazards,
        "high_risk_collisions": high_risk_collisions,
    }


def _load_replay(kind: str, path: Path) -> dict[str, Any]:
    with _ReplayReader(path, kind) as r:
        manifest = r.read_json("replay_manifest.json") or {}
        if not isinstance(manifest, dict):
            manifest = {}
        status_doc = r.read_json("status.json") or {}
        if not isinstance(status_doc, dict):
            status_doc = {}
        st_inner = status_doc.get("status") if isinstance(status_doc.get("status"), dict) else status_doc
        sys_info = status_doc.get("system") if isinstance(status_doc.get("system"), dict) else {}
        mem_info = sys_info.get("memory") if isinstance(sys_info.get("memory"), dict) else {}
        gfx_info = sys_info.get("eft_graphics") if isinstance(sys_info.get("eft_graphics"), dict) else {}
        disp_info = sys_info.get("display") if isinstance(sys_info.get("display"), dict) else {}

        frames_stats = _analyze_frames_csv(r)
        events = _load_events(r)

        mods_raw = r.read_json("snapshots/mods.json") or r.read_json("mods.json")
        has_mods_snap = isinstance(mods_raw, dict)
        if not has_mods_snap:
            mods_raw = {}
        server_mods_raw = r.read_json("snapshots/server_mods.json") or r.read_json("server_mods.json")
        configs_raw = r.read_json("snapshots/configs_changed.json") or r.read_json("snapshots/configs.json") or {}
        harmony_raw = r.read_json("snapshots/harmony.json") or r.read_json("harmony.json") or {}
        errors_raw = r.read_json("snapshots/errors.json") or r.read_json("errors.json") or {}
        mip_raw = r.read_json("snapshots/mipstreaming.json") or r.read_json("mipstreaming.json") or {}
        culling_raw = r.read_json("snapshots/culling.json") or r.read_json("culling.json") or {}
        memory_raw = r.read_json("snapshots/memory.json") or r.read_json("memory.json") or {}
        ui_raw = r.read_json("snapshots/ui.json") or r.read_json("ui.json")
        has_ui_snap = isinstance(ui_raw, dict)
        if not has_ui_snap:
            ui_raw = {}
        scene_raw = r.read_json("snapshots/scene.json") or r.read_json("scene.json")
        has_scene_snap = isinstance(scene_raw, dict)
        if not has_scene_snap:
            scene_raw = {}
        bots_raw = r.read_json("snapshots/bots.json") or r.read_json("bots.json") or {}
        leaks_raw = r.read_json("snapshots/leaks.json") or r.read_json("leaks.json") or {}
        hangs_raw = (
            r.read_json("snapshots/hangs.json")
            or r.read_json("snapshots/hang.json")
            or r.read_json("hangs.json")
            or r.read_json("hang.json")
        )
        session_raids_raw = r.read_json("snapshots/session_raids.json") or r.read_json("session_raids.json")

        capture_id = str(manifest.get("capture_id") or (path.stem if kind == "zip" else path.name))
        cap_at_raw = manifest.get("captured_at_utc") or status_doc.get("captured_at_utc") or ""
        cap_dt = _parse_iso_utc(cap_at_raw) or _parse_stamp_utc(capture_id) or _parse_stamp_utc(path.name)

        # Extract SPT & EFT version strings cleanly.
        client_mods = mods_raw.get("mods") if isinstance(mods_raw, dict) and isinstance(mods_raw.get("mods"), list) else []
        server_mods = _extract_server_mods(mods_raw, server_mods_raw, manifest, status_doc)
        spt_version = None
        for m in client_mods:
            if isinstance(m, dict) and str(m.get("guid") or "").lower() == "com.spt.core":
                spt_version = str(m.get("version") or "")
                break
        eft_version = None
        eft_log_dir = (manifest.get("logs") or {}).get("eft_log_dir") if isinstance(manifest.get("logs"), dict) else None
        if isinstance(eft_log_dir, str):
            m_ver = _EFT_VER_RE.search(eft_log_dir)
            if m_ver:
                eft_version = m_ver.group(1)
        if not eft_version:
            app_ver = sys_info.get("app_version")
            if isinstance(app_ver, str) and app_ver.strip():
                eft_version = app_ver.strip()

        # Frametime metrics (prefer frames.csv analysis; fall back to manifest.frame_stats).
        m_fs = manifest.get("frame_stats") if isinstance(manifest.get("frame_stats"), dict) else {}
        fps_mean = frames_stats.get("fps_mean")
        if fps_mean is None and _f(m_fs.get("mean_dt_ms")):
            fps_mean = round(1000.0 / float(m_fs["mean_dt_ms"]), 1)
        fps_p50 = frames_stats.get("fps_p50") if frames_stats.get("fps_p50") is not None else _f(m_fs.get("fps_p50"))
        p95_dt = frames_stats.get("p95_dt_ms") if frames_stats.get("p95_dt_ms") is not None else _f(m_fs.get("p95_dt_ms"))
        max_dt = frames_stats.get("max_dt_ms") if frames_stats.get("max_dt_ms") is not None else _f(m_fs.get("max_dt_ms"))
        duration_sec = frames_stats.get("duration_sec") if frames_stats.get("duration_sec") is not None else (_f(m_fs.get("duration_sec")) or 0.0)

        # Memory & VRAM metrics (prefer Mono Used over Reserved so cross-source deltas stay apples-to-apples).
        gc_status = st_inner.get("gc") if isinstance(st_inner.get("gc"), dict) else {}
        mono_heap_mb = next(
            (
                v
                for v in (
                    _f(mem_info.get("mono_used_mb")),
                    _f(gc_status.get("mono_heap_mb")),
                    _f(frames_stats.get("mono_heap_end_mb")),
                    _f(mem_info.get("mono_heap_mb")),
                )
                if v is not None and v > 0
            ),
            None,
        )
        private_ram_mb = _f(mem_info.get("process_private_mb"))
        working_set_mb = _f(mem_info.get("process_working_set_mb"))
        sys_ram_avail_mb = _f(mem_info.get("system_ram_avail_mb"))
        sys_mem_load_pct = _f(mem_info.get("system_memory_load_pct"))
        commit_charge_mb = _f(mem_info.get("commit_charge_mb"))
        proc_pid = _i(sys_info.get("pid")) or _i(st_inner.get("pid"))

        mip_mem = mip_raw.get("memory") if isinstance(mip_raw, dict) and isinstance(mip_raw.get("memory"), dict) else {}
        mip_unity = mip_raw.get("unity") if isinstance(mip_raw, dict) and isinstance(mip_raw.get("unity"), dict) else {}
        non_stream_mb = _f(mip_mem.get("non_streaming_mb"))
        cur_tex_mb = _f(mip_mem.get("current_texture_mb"))
        budget_mb = _f(mip_unity.get("budget_mb"))
        headroom_mb = _f(mip_mem.get("streaming_headroom_mb"))
        streaming_active = mip_unity.get("streaming_active")
        mip_anomalies = [str(a) for a in (mip_raw.get("anomalies") or [])] if isinstance(mip_raw, dict) and isinstance(mip_raw.get("anomalies"), list) else []
        culling_anomalies = [str(a) for a in (culling_raw.get("anomalies") or [])] if isinstance(culling_raw, dict) and isinstance(culling_raw.get("anomalies"), list) else []
        memory_anomalies = [str(a) for a in (memory_raw.get("anomalies") or [])] if isinstance(memory_raw, dict) and isinstance(memory_raw.get("anomalies"), list) else []
        dxgi_vram = (
            mip_raw.get("dxgi_vram")
            or mip_mem.get("dxgi_vram")
            or mip_unity.get("dxgi_vram")
            if isinstance(mip_raw, dict)
            else None
        )
        if not isinstance(dxgi_vram, dict) and (
            mem_info.get("dxgi_vram_usage_mb") is not None
            or mem_info.get("dxgi_vram_budget_mb") is not None
            or mem_info.get("dxgi_vram_nonlocal_usage_mb") is not None
        ):
            dxgi_vram = {
                "local_usage_mb": _f(mem_info.get("dxgi_vram_usage_mb")),
                "local_budget_mb": _f(mem_info.get("dxgi_vram_budget_mb")),
                "nonlocal_usage_mb": _f(mem_info.get("dxgi_vram_nonlocal_usage_mb")),
                "nonlocal_budget_mb": _f(mem_info.get("dxgi_vram_nonlocal_budget_mb")),
            }
        elif isinstance(dxgi_vram, dict) and dxgi_vram.get("nonlocal_usage_mb") is None and mem_info.get("dxgi_vram_nonlocal_usage_mb") is not None:
            dxgi_vram = dict(dxgi_vram)
            dxgi_vram["nonlocal_usage_mb"] = _f(mem_info.get("dxgi_vram_nonlocal_usage_mb"))
            dxgi_vram["nonlocal_budget_mb"] = _f(mem_info.get("dxgi_vram_nonlocal_budget_mb"))

        rt_info = scene_raw.get("render_textures") if isinstance(scene_raw, dict) and isinstance(scene_raw.get("render_textures"), dict) else {}
        rt_mb = _f(rt_info.get("total_mb", rt_info.get("total_memory_mb")))

        est_gpu_mb = None
        if isinstance(mip_raw, dict):
            est_gpu_mb = _f(mip_raw.get("estimated_total_gpu_mb", mip_mem.get("estimated_total_gpu_mb")))
        if est_gpu_mb is None and cur_tex_mb is not None:
            est_gpu_mb = round(cur_tex_mb + (rt_mb or 0.0), 1)

        tex2d_count: int | None = None
        st_cnt = _i(mip_mem.get("streaming_texture_count"))
        ns_cnt = _i(mip_mem.get("non_streaming_texture_count"))
        if st_cnt is not None or ns_cnt is not None:
            tex2d_count = int(st_cnt or 0) + int(ns_cnt or 0)
        elif isinstance(leaks_raw, dict):
            last_scan = leaks_raw.get("last_scan") if isinstance(leaks_raw.get("last_scan"), dict) else {}
            for res_obj in (
                leaks_raw.get("current_resources"),
                last_scan.get("resource_counts"),
                leaks_raw.get("resources"),
            ):
                if isinstance(res_obj, dict):
                    val = _i(res_obj.get("textures_2d"))
                    if val is not None:
                        tex2d_count = val
                        break

        # Bots alive.
        bots_alive: int | None = None
        if isinstance(bots_raw, dict) and isinstance(bots_raw.get("counts"), dict) and bots_raw["counts"].get("alive") is not None:
            bots_alive = _i(bots_raw["counts"].get("alive"))
        elif isinstance(st_inner.get("bots"), dict) and st_inner["bots"].get("alive") is not None:
            bots_alive = _i(st_inner["bots"].get("alive"))
        elif frames_stats.get("bots_alive_max") is not None:
            bots_alive = _i(frames_stats.get("bots_alive_max"))

        # Errors, Hangs, Harmony, Session Raids.
        m_tri = manifest.get("triage") if isinstance(manifest.get("triage"), dict) else {}
        total_errors = _i(errors_raw.get("total_errors")) if isinstance(errors_raw, dict) and errors_raw.get("total_errors") is not None else _i(m_tri.get("total_errors"))
        distinct_errors = _i(errors_raw.get("distinct_error_keys")) if isinstance(errors_raw, dict) and errors_raw.get("distinct_error_keys") is not None else _i(m_tri.get("distinct_error_keys"))
        hangs_summary = _summarize_hangs(hangs_raw) if hangs_raw is not None else None
        harmony_summary = _extract_harmony_summary(harmony_raw)
        session_raids = _summarize_session_raids(session_raids_raw) if session_raids_raw is not None else []

        periodic_hitches = detect_periodic_hitches(
            frames_stats.get("spikes") or [],
            median_dt_ms=float(frames_stats.get("median_dt_ms") or 16.0),
            duration_sec=float(duration_sec or 60.0),
            events=events,
            hangs_raw=hangs_raw,
            errors_raw=errors_raw if isinstance(errors_raw, dict) else None,
        )

        is_headless = _is_headless_status(status_doc)
        map_name = str(st_inner.get("map") or st_inner.get("screen") or "unknown")
        in_raid = bool(st_inner.get("in_raid")) if "in_raid" in st_inner else None

        return {
            "capture_id": capture_id,
            "source_path": str(path),
            "source_kind": kind,
            "captured_at_utc": cap_dt.isoformat() if cap_dt is not None else (str(cap_at_raw) or None),
            "_sort_ts": cap_dt.timestamp() if cap_dt is not None else 0.0,
            "map": map_name,
            "in_raid": in_raid,
            "is_headless": is_headless,
            "uptime_sec": _f(sys_info.get("uptime_sec")),
            "fps_mean": fps_mean,
            "fps_p50": fps_p50,
            "p95_dt_ms": p95_dt,
            "max_dt_ms": max_dt,
            "duration_sec": duration_sec,
            "frame_count": frames_stats.get("frame_count") or _i(manifest.get("frame_count")) or 0,
            "hitch_50_count": frames_stats.get("hitch_50_count", 0),
            "hitch_100_count": frames_stats.get("hitch_100_count", 0),
            "gc_gen0_frames": frames_stats.get("gc_gen0_frames", _i(m_fs.get("gc_gen0_frames")) or 0),
            "mono_heap_mb": round(mono_heap_mb, 1) if mono_heap_mb is not None else None,
            "private_ram_mb": round(private_ram_mb, 1) if private_ram_mb is not None else None,
            "working_set_mb": round(working_set_mb, 1) if working_set_mb is not None else None,
            "system_ram_avail_mb": round(sys_ram_avail_mb, 1) if sys_ram_avail_mb is not None else None,
            "system_memory_load_pct": round(sys_mem_load_pct, 1) if sys_mem_load_pct is not None else None,
            "commit_charge_mb": round(commit_charge_mb, 1) if commit_charge_mb is not None else None,
            "non_streaming_vram_mb": round(non_stream_mb, 1) if non_stream_mb is not None else None,
            "current_texture_mb": round(cur_tex_mb, 1) if cur_tex_mb is not None else None,
            "estimated_total_gpu_mb": round(est_gpu_mb, 1) if est_gpu_mb is not None else None,
            "budget_mb": round(budget_mb, 1) if budget_mb is not None else None,
            "streaming_headroom_mb": round(headroom_mb, 1) if headroom_mb is not None else None,
            "streaming_active": streaming_active,
            "dxgi_vram": dxgi_vram if isinstance(dxgi_vram, dict) else None,
            "mip_anomalies": mip_anomalies,
            "culling_anomalies": culling_anomalies,
            "memory_anomalies": memory_anomalies,
            "rt_mb": round(rt_mb, 1) if rt_mb is not None else None,
            "tex2d_count": tex2d_count,
            "bots_alive": bots_alive,
            "errors_total": total_errors if total_errors is not None else 0,
            "errors_unique": distinct_errors if distinct_errors is not None else 0,
            "hangs": hangs_summary,
            "harmony_patched_count": harmony_summary.get("total_patched_methods"),
            "harmony_collisions_count": harmony_summary.get("total_collisions"),
            "periodic_hitches": periodic_hitches,
            "session_raids": session_raids,
            "hardware": {
                "cpu": sys_info.get("cpu"),
                "cpu_cores": sys_info.get("cpu_cores"),
                "gpu": sys_info.get("gpu"),
                "gpu_vram_mb": _f(sys_info.get("gpu_vram_mb") or mip_unity.get("gpu_vram_mb")),
                "gpu_api": sys_info.get("gpu_api"),
                "system_ram_mb": _f(sys_info.get("system_ram_mb")),
                "pagefile_mb": _f(
                    mem_info.get(
                        "pagefile_total_mb",
                        mem_info.get("pagefile_mb", mem_info.get("commit_limit_mb", sys_info.get("pagefile_mb"))),
                    )
                ),
                "os": sys_info.get("os"),
                "unity_version": sys_info.get("unity_version"),
                "spt_version": spt_version,
                "eft_version": eft_version,
                "display": disp_info,
                "eft_graphics": gfx_info,
                "cpu_affinity": sys_info.get("cpu_affinity") if isinstance(sys_info.get("cpu_affinity"), dict) else None,
                "boot_config": sys_info.get("boot_config") if isinstance(sys_info.get("boot_config"), dict) else None,
                "gpu_live": sys_info.get("gpu_live") if isinstance(sys_info.get("gpu_live"), dict) else None,
                "client_mod_count": len(client_mods) if client_mods else _i(m_tri.get("loaded_mods")),
                "server_mod_count": len(server_mods) if server_mods else None,
                "is_headless": is_headless,
            },
            "_has_mods_snap": has_mods_snap,
            "_has_scene_snap": has_scene_snap,
            "_has_ui_snap": has_ui_snap,
            "_mods": client_mods,
            "_mods_patchers": mods_raw.get("patchers") if isinstance(mods_raw, dict) and isinstance(mods_raw.get("patchers"), list) else [],
            "_root_graphics_dlls": mods_raw.get("root_graphics_dlls") if isinstance(mods_raw, dict) and isinstance(mods_raw.get("root_graphics_dlls"), list) else [],
            "_mod_gpu_footprint": scene_raw.get("mod_gpu_footprint") if isinstance(scene_raw, dict) and isinstance(scene_raw.get("mod_gpu_footprint"), list) else [],
            "_mod_ui_canvases": ui_raw.get("mod_ui_canvases") if isinstance(ui_raw, dict) and isinstance(ui_raw.get("mod_ui_canvases"), list) else [],
            "_server_mods": server_mods,
            "_configs": configs_raw.get("entries") if isinstance(configs_raw, dict) and isinstance(configs_raw.get("entries"), list) else [],
            "_harmony": harmony_summary,
            "_errors": errors_raw.get("errors") if isinstance(errors_raw, dict) and isinstance(errors_raw.get("errors"), list) else [],
            "_hangs_raw": hangs_raw,
            "_pid": proc_pid,
            "_eft_log_dir": eft_log_dir.strip() if isinstance(eft_log_dir, str) and eft_log_dir.strip() else None,
        }


def _assign_session_keys(replays: list[dict[str, Any]]) -> list[str]:
    """Assign each chronologically-ordered replay a stable game-launch session key.

    Groups replays sharing pid whose estimated boot_ts (_sort_ts - uptime_sec) agrees within
    +/-15.0 s, and bridges log_dir-bearing and logless replays from the same game launch while
    keeping PID-reused launches with different boot_ts separate.
    """
    n = len(replays)
    if n == 0:
        return []

    parent = list(range(n))

    def _find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    def _union(a: int, b: int) -> None:
        ra, rb = _find(a), _find(b)
        if ra != rb:
            if ra < rb:
                parent[rb] = ra
            else:
                parent[ra] = rb

    log_dirs: list[str | None] = []
    pids: list[int | None] = []
    uptimes: list[float | None] = []
    boot_ts_list: list[float | None] = []
    for r in replays:
        ld = r.get("_eft_log_dir")
        log_dirs.append(ld if isinstance(ld, str) and ld else None)
        p = r.get("_pid")
        pids.append(p if isinstance(p, int) and p > 0 else None)
        up = _f(r.get("uptime_sec"))
        up_valid = up if (up is not None and up >= 0.0) else None
        uptimes.append(up_valid)
        ts = _f(r.get("_sort_ts"))
        if ts is not None and ts > 0.0 and up_valid is not None:
            boot_ts_list.append(ts - up_valid)
        else:
            boot_ts_list.append(None)

    def _comp_logdirs(x: int) -> set[str]:
        rx = _find(x)
        return {log_dirs[k] for k in range(n) if _find(k) == rx and log_dirs[k] is not None}

    def _has_logdir_conflict(a: int, b: int) -> bool:
        la = _comp_logdirs(a)
        lb = _comp_logdirs(b)
        return bool(la and lb and la.isdisjoint(lb))

    # 1. Exact eft_log_dir matches belong to the same launch.
    first_by_logdir: dict[str, int] = {}
    for i, ld in enumerate(log_dirs):
        if ld is not None:
            if ld in first_by_logdir:
                _union(first_by_logdir[ld], i)
            else:
                first_by_logdir[ld] = i

    # 2. Group same-PID replays by boot_ts (+/-15.0s) and bridge mixed log/logless launches.
    indices_by_pid: dict[int, list[int]] = {}
    for i, p in enumerate(pids):
        if p is not None:
            indices_by_pid.setdefault(p, []).append(i)

    for _pid, idxs in indices_by_pid.items():
        boot_idxs = [i for i in idxs if boot_ts_list[i] is not None]
        for pos_a in range(len(boot_idxs)):
            ia = boot_idxs[pos_a]
            ba = boot_ts_list[ia]
            assert ba is not None
            for pos_b in range(pos_a + 1, len(boot_idxs)):
                ib = boot_idxs[pos_b]
                bb = boot_ts_list[ib]
                assert bb is not None
                if _has_logdir_conflict(ia, ib):
                    continue
                if abs(ba - bb) <= 15.0:
                    _union(ia, ib)

        # Fallback for same-PID replays missing boot_ts (no uptime_sec or no timestamp).
        last_seen: int | None = None
        for i in idxs:
            if boot_ts_list[i] is not None:
                last_seen = i
                continue
            if last_seen is not None:
                prev_up = uptimes[last_seen]
                cur_up = uptimes[i]
                up_reset = bool(prev_up is not None and cur_up is not None and cur_up < prev_up - 1.0)
                if not up_reset and not _has_logdir_conflict(last_seen, i):
                    _union(last_seen, i)
            last_seen = i

    comp_key: dict[int, str] = {}
    keys: list[str] = []
    for i in range(n):
        root = _find(i)
        if root not in comp_key:
            members = [j for j in range(n) if _find(j) == root]
            ld = next((log_dirs[j] for j in members if log_dirs[j] is not None), None)
            p = next((pids[j] for j in members if pids[j] is not None), None)
            bt = next((boot_ts_list[j] for j in members if boot_ts_list[j] is not None), None)
            if p is not None and bt is not None:
                comp_key[root] = f"pid:{p}:boot:{int(round(bt))}"
            elif ld is not None:
                comp_key[root] = f"logdir:{ld}"
            elif p is not None:
                comp_key[root] = f"pid:{p}:grp:{root}"
            else:
                comp_key[root] = f"cap:{replays[root]['capture_id']}"
        keys.append(comp_key[root])
    return keys


def _compute_growth_deltas(
    replays: list[dict[str, Any]],
    session_keys: list[str] | None = None,
) -> dict[str, Any]:
    """Compute first-to-last deltas for key RAM, VRAM, resource, and Harmony metrics."""
    metrics = (
        ("private_ram_mb", "Private RAM (MB)"),
        ("mono_heap_mb", "Mono Heap (MB)"),
        ("non_streaming_vram_mb", "Non-Streaming VRAM (MB)"),
        ("estimated_total_gpu_mb", "Total GPU Est (MB)"),
        ("rt_mb", "RenderTextures (MB)"),
        ("tex2d_count", "Texture2D Count"),
        ("harmony_patched_count", "Harmony Patched Methods"),
    )
    out: dict[str, Any] = {}
    for key, label in metrics:
        vals = [
            (idx, r["capture_id"], _f(r.get(key)))
            for idx, r in enumerate(replays)
            if _f(r.get(key)) is not None
        ]
        if not vals:
            continue
        first_idx, first_id, first_v = vals[0]
        last_idx, last_id, last_v = vals[-1]
        assert first_v is not None and last_v is not None
        _peak_idx, peak_id, peak_v = max(vals, key=lambda x: x[2] if x[2] is not None else -1e9)
        assert peak_v is not None
        same_session = bool(
            session_keys is not None
            and first_idx != last_idx
            and session_keys[first_idx] == session_keys[last_idx]
        )
        same_raid_state = bool(
            replays[first_idx].get("in_raid") is not None
            and replays[first_idx].get("in_raid") == replays[last_idx].get("in_raid")
        )
        out[key] = {
            "label": label,
            "first": round(first_v, 1),
            "last": round(last_v, 1),
            "peak": round(peak_v, 1),
            "delta": round(last_v - first_v, 1),
            "first_capture": first_id,
            "last_capture": last_id,
            "peak_capture": peak_id,
            "samples": len(vals),
            "comparable_same_session": same_session and same_raid_state,
        }
    return out


def _evaluate_conflict_and_hazard_rules(
    replays: list[dict[str, Any]],
    session_keys: list[str] | None = None,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], dict[str, Any] | None]:
    """Run automated conflict/hazard rules and aggregate top errors + hang watchdogs across replays."""
    findings: list[dict[str, Any]] = []
    seen_rules: set[str] = set()

    def _add(rule_id: str, severity: str, title: str, detail: str, recommendation: str) -> None:
        if rule_id in seen_rules:
            return
        seen_rules.add(rule_id)
        findings.append(
            {
                "id": rule_id,
                "severity": severity,
                "title": title,
                "detail": detail,
                "recommendation": recommendation,
            }
        )

    # Merge mod inventories, server mods, changed configs, harmony summaries across replays.
    mods_by_key: dict[str, dict[str, str]] = {}
    server_mods_by_key: dict[str, dict[str, str]] = {}
    configs_f10: list[str] = []
    seen_cfg_f10: set[str] = set()
    profiler_patch_counts: dict[str, int] = {}
    async_hazards: dict[str, list[str]] = {}
    high_risk_colls: dict[str, tuple[list[str], list[str]]] = {}
    max_gshared = 0

    for r in replays:
        for m in r.get("_mods") or []:
            if not isinstance(m, dict):
                continue
            guid = str(m.get("guid") or "").strip()
            name = str(m.get("name") or guid).strip()
            ver = str(m.get("version") or "").strip()
            k = (guid or name).lower()
            if k:
                mods_by_key[k] = {"guid": guid, "name": name, "version": ver}
        for sm in r.get("_server_mods") or []:
            if isinstance(sm, dict):
                k = str(sm.get("guid") or sm.get("name") or "").lower()
                if k:
                    server_mods_by_key[k] = sm
        for cfg in r.get("_configs") or []:
            if not isinstance(cfg, dict):
                continue
            guid = str(cfg.get("guid") or "")
            if "odt.telemetry" in guid.lower():
                continue
            val_s = str(cfg.get("value") or "")
            key_s = str(cfg.get("key") or "")
            if re.search(r"\bF10\b", val_s, re.IGNORECASE) and (
                "key" in key_s.lower() or "hotkey" in key_s.lower() or "bind" in key_s.lower() or "shortcut" in key_s.lower() or val_s.strip().upper() == "F10"
            ):
                lbl = f"{cfg.get('plugin_name') or guid} ({cfg.get('section')}:{key_s}={val_s})"
                if lbl not in seen_cfg_f10:
                    seen_cfg_f10.add(lbl)
                    configs_f10.append(lbl)

        h = r.get("_harmony") or {}
        if isinstance(h, dict):
            max_gshared = max(max_gshared, int(h.get("gshared_hazards_count") or 0))
            for owner, cnt in (h.get("per_owner_counts") or {}).items():
                ol = str(owner).lower()
                if any(tok in ol for tok in ("raidprofiler", "modprofiler")):
                    profiler_patch_counts[str(owner)] = max(profiler_patch_counts.get(str(owner), 0), int(cnt or 0))
            for ah in h.get("async_transpiler_hazards") or []:
                if isinstance(ah, dict):
                    tgt = str(ah.get("target") or "")
                    if tgt:
                        prev = set(async_hazards.get(tgt, []))
                        prev.update(str(o) for o in (ah.get("owners") or []))
                        async_hazards[tgt] = sorted(prev)
            for hr in h.get("high_risk_collisions") or []:
                if isinstance(hr, dict):
                    tgt = str(hr.get("target") or "")
                    if tgt:
                        high_risk_colls[tgt] = (list(hr.get("risk_flags") or []), list(hr.get("owners") or []))

    def _find_mods(tokens: tuple[str, ...], *, exclude: tuple[str, ...] = ()) -> list[str]:
        hits: list[str] = []
        for m in mods_by_key.values():
            hay = f"{m['guid']} {m['name']}".lower()
            if any(ex in hay for ex in exclude):
                continue
            if any(tok in hay for tok in tokens):
                ver = f" {m['version']}" if m["version"] else ""
                hits.append(f"{m['name']}{ver} ({m['guid']})")
        return sorted(set(hits))

    has_enginefixes = bool(_find_mods(("com.odt.enginefixes", "enginefixes")))
    has_smoothie = bool(_find_mods(("smoothie",), exclude=("enginefixes",)))

    # 1. Smoothie + EngineFixes conflict
    if has_enginefixes and has_smoothie:
        _add(
            "CONFLICT_SMOOTHIE_ENGINEFIXES",
            "HIGH",
            "Smoothie + EngineFixes both installed",
            "Both EngineFixes and Smoothie are loaded in the same client; EngineFixes supersedes Smoothie and running both causes duplicate native/Harmony patches.",
            "Remove Smoothie (`BepInEx/plugins/Smoothie`) and keep EngineFixes.",
        )

    # 2. Overlapping GC / RAM / VRAM / Declutter / MipStreaming mods alongside EngineFixes
    if has_enginefixes:
        overlap_ram = _find_mods(_RAM_CLEANER_TOKENS, exclude=("enginefixes", "vram"))
        overlap_vram = _find_mods(_VRAM_CLEANER_TOKENS, exclude=("enginefixes",))
        overlap_declutter = _find_mods(_DECLUTTER_MIP_TOKENS, exclude=("enginefixes",))
        overlaps = sorted(set(overlap_ram + overlap_vram + overlap_declutter))
        if overlaps:
            _add(
                "CONFLICT_ENGINEFIXES_MEMORY_OVERLAP",
                "MEDIUM",
                "Overlapping GC / RAM / VRAM / MipStreaming optimizer mods alongside EngineFixes",
                f"EngineFixes is loaded together with: {', '.join(overlaps)}. Multiple memory/VRAM cleaners or mip optimizers fight over Unity budgets and trigger redundant GC/unload stalls.",
                f"Disable or remove overlapping memory/VRAM optimizers ({', '.join(x.split(' (')[0] for x in overlaps[:4])}) when using EngineFixes.",
            )

    # 3. Raid Profiler / ModProfiler left active during normal play
    prof_mods = _find_mods(_PROFILER_MOD_TOKENS)
    if prof_mods or profiler_patch_counts:
        patch_note = ""
        if profiler_patch_counts:
            patch_note = " Harmony patches: " + ", ".join(f"{k}={v}" for k, v in sorted(profiler_patch_counts.items())) + "."
        periodic_30 = any(
            28.0 <= float(ph.get("period_sec") or 0) <= 32.0
            for r in replays
            for ph in (r.get("periodic_hitches") or [])
        )
        p30_note = " Correlated with ~30s periodic hitches detected in frames.csv!" if periodic_30 else ""
        _add(
            "HAZARD_PROFILER_ACTIVE",
            "HIGH",
            "Profiler mod left active during play",
            f"Loaded profiler mod(s): {', '.join(prof_mods) if prof_mods else 'detected via Harmony owners'}.{patch_note}{p30_note}",
            "Disable Raid Profiler / ModProfiler during normal play (known 30s CSV flush hitches and heavy Harmony wrapper overhead).",
        )

    # 4. RealSoundSimulation or other mods colliding on F10 hotkey
    f10_mods = _find_mods(_F10_MOD_TOKENS)
    if f10_mods or configs_f10:
        parts: list[str] = []
        if f10_mods:
            parts.append(f"mods: {', '.join(f10_mods)}")
        if configs_f10:
            parts.append(f"configs bound to F10: {', '.join(configs_f10[:5])}")
        _add(
            "CONFLICT_F10_HOTKEY",
            "MEDIUM",
            "F10 hotkey collision risk with ODT-Telemetry replay flush",
            f"Detected {'; '.join(parts)}. Pressing F10 to flush telemetry replays may simultaneously trigger that mod's F10 action.",
            "Rebind either ODT-Telemetry's Replay Flush hotkey or the colliding mod's F10 keybind in BepInEx F12 config.",
        )

    # 5. SVM (Server Value Modifier) in server_mods
    svm_hits: list[str] = []
    for sm in server_mods_by_key.values():
        hay = f"{sm['guid']} {sm['name']}".lower()
        if any(tok in hay for tok in _SVM_TOKENS) or re.search(r"\bsvm\b", hay):
            svm_hits.append(sm["name"])
    if svm_hits:
        _add(
            "HAZARD_SVM_SERVER_MOD",
            "MEDIUM",
            "Server Value Modifier (SVM) detected in server mods",
            f"Detected SVM ({', '.join(sorted(set(svm_hits)))}). SVM presets can overwrite unrelated gameplay/bot/loot/economy settings globally.",
            "Audit active SVM preset toggles if reproducing bot, loot, or economy anomalies.",
        )

    # 6. Memory & VRAM pressure hazards across replays
    ram_exceed_caps: list[str] = []
    ws_trim_caps: list[str] = []
    vram_over_caps: list[str] = []
    low_headroom_caps: list[str] = []
    upload_churn_caps: list[str] = []

    for r in replays:
        cid = r["capture_id"]
        hw = r.get("hardware") or {}
        sys_ram = _f(hw.get("system_ram_mb"))
        gpu_vram = _f(hw.get("gpu_vram_mb"))
        priv = _f(r.get("private_ram_mb"))
        ws = _f(r.get("working_set_mb"))
        sys_avail = _f(r.get("system_ram_avail_mb"))
        mem_load = _f(r.get("system_memory_load_pct"))
        commit_charge = _f(r.get("commit_charge_mb"))
        est_gpu = _f(r.get("estimated_total_gpu_mb"))
        headroom = _f(r.get("streaming_headroom_mb"))
        anoms_upper = [a.upper() for a in (r.get("mip_anomalies") or [])]

        has_phys_telemetry = (sys_avail is not None) or (mem_load is not None)
        has_phys_pressure = bool(
            (sys_avail is not None and sys_avail < 6144.0)
            or (mem_load is not None and mem_load >= 88.0)
        )
        if sys_ram and (
            (priv and priv >= sys_ram * 0.85)
            or (commit_charge and commit_charge >= sys_ram * 0.95 and (not has_phys_telemetry or has_phys_pressure))
        ):
            shown_mb = priv if (priv and priv >= sys_ram * 0.85) else (commit_charge or priv or 0.0)
            ram_exceed_caps.append(f"{cid} ({shown_mb:.0f}/{sys_ram:.0f} MB)")

        trim_pressure = (
            bool(
                (sys_avail is not None and sys_avail < 6144.0)
                or (mem_load is not None and mem_load >= 80.0)
                or (sys_ram and priv and priv > sys_ram * 0.70)
            )
            if has_phys_telemetry
            else (not sys_ram or (priv is not None and priv > sys_ram * 0.70))
        )
        if priv and ws and priv >= 4096.0 and ws < priv * 0.65 and trim_pressure:
            ws_trim_caps.append(f"{cid} (WS {ws:.0f} vs Private {priv:.0f} MB)")

        dxgi = r.get("dxgi_vram") if isinstance(r.get("dxgi_vram"), dict) else {}
        dxgi_usage = _f(dxgi.get("usage_mb", dxgi.get("current_usage_mb", dxgi.get("local_usage_mb"))))
        dxgi_budget = _f(dxgi.get("budget_mb", dxgi.get("local_budget_mb")))
        dxgi_over = bool(dxgi_usage is not None and dxgi_budget is not None and dxgi_budget > 0 and dxgi_usage > dxgi_budget)
        est_over = bool(gpu_vram and est_gpu and est_gpu > gpu_vram * 0.95)
        anom_vram_over = any("VRAM_OVERSUBSCRIBED" in a for a in anoms_upper)

        if anom_vram_over or est_over or dxgi_over:
            if dxgi_over and dxgi_usage is not None and dxgi_budget is not None:
                vram_over_caps.append(f"{cid} (dxgi {dxgi_usage:.0f}/{dxgi_budget:.0f} MB)")
            elif est_gpu and gpu_vram:
                vram_over_caps.append(f"{cid} (est {est_gpu:.0f}/{gpu_vram:.0f} MB)")
            else:
                vram_over_caps.append(cid)
        if any("LOW_STREAMING_HEADROOM" in a or "BUDGET_STARVED" in a for a in anoms_upper) or (
            r.get("streaming_active") is True and headroom is not None and headroom < 512.0
        ):
            low_headroom_caps.append(f"{cid} (headroom {headroom:.0f} MB)" if headroom is not None else cid)
        if any("HIGH_UPLOAD_CHURN" in a for a in anoms_upper):
            upload_churn_caps.append(cid)

    if ram_exceed_caps:
        _add(
            "RAM_COMMIT_EXCEEDS_PHYSICAL",
            "HIGH",
            "RAM_COMMIT_EXCEEDS_PHYSICAL: Process private commit nears or exceeds physical RAM",
            f"Affected replay(s) ({len(ram_exceed_caps)}/{len(replays)}): {', '.join(ram_exceed_caps[:4])}.",
            "Eliminate cross-raid memory leaks, lower texture quality / enable Mip Streaming, and ensure adequate pagefile headroom.",
        )
    if ws_trim_caps:
        _add(
            "WORKING_SET_TRIMMED",
            "HIGH",
            "WORKING_SET_TRIMMED: Heavy OS working-set paging detected",
            f"Process working set was trimmed far below private commit in {len(ws_trim_caps)}/{len(replays)} replay(s): {', '.join(ws_trim_caps[:4])}.",
            "Hard page faults from trimmed private bytes cause multi-second freezes; reduce RAM footprint or close background apps.",
        )
    if vram_over_caps:
        _add(
            "VRAM_OVERSUBSCRIBED",
            "HIGH",
            "VRAM_OVERSUBSCRIBED: Estimated GPU usage exceeds or saturates VRAM",
            f"Detected in {len(vram_over_caps)}/{len(replays)} replay(s): {', '.join(vram_over_caps[:4])}.",
            "Lower Texture Quality (e.g., Medium/Low), enable Mip Streaming, or lower SSR/DLSS render resolution to stay within GPU VRAM.",
        )
    if low_headroom_caps:
        _add(
            "LOW_STREAMING_HEADROOM",
            "MEDIUM",
            "LOW_STREAMING_HEADROOM: Mip streaming budget headroom is critically low",
            f"Detected in {len(low_headroom_caps)}/{len(replays)} replay(s): {', '.join(low_headroom_caps[:4])}.",
            "Non-streaming textures are consuming most of the mip streaming budget; verify Mip Streaming fixes and texture quality settings.",
        )
    if upload_churn_caps:
        _add(
            "HIGH_UPLOAD_CHURN",
            "MEDIUM",
            "HIGH_UPLOAD_CHURN: Excessive texture mip upload churn detected",
            f"Flagged in {len(upload_churn_caps)}/{len(replays)} replay(s): {', '.join(upload_churn_caps[:4])}.",
            "Increase async upload buffer size or raise mip streaming budget to stop repeated texture eviction/re-upload cycles.",
        )

    # 7. Harmony hazards (async transpilers, gshared, high-risk collisions)
    if async_hazards:
        sample = "; ".join(f"`{tgt}` ({', '.join(owners[:3])})" for tgt, owners in list(async_hazards.items())[:4])
        _add(
            "HARMONY_ASYNC_TRANSPILER_HAZARD",
            "HIGH",
            f"Harmony async state-machine transpiler hazard ({len(async_hazards)} target(s))",
            f"Transpiler/ILManipulator patching `IAsyncStateMachine.MoveNext`: {sample}. Async MoveNext transpilers are brittle across EFT/mod updates and can corrupt task continuations.",
            "Inspect the listed transpiler owners if freezes, stuck tasks, or InvalidOperationException errors occur.",
        )
    if max_gshared > 0:
        _add(
            "HARMONY_GSHARED_HAZARD",
            "HIGH",
            f"Harmony Mono gshared trampoline hazard ({max_gshared})",
            "Multiple closed reference-type generic instantiations share a single Mono gshared trampoline.",
            "Inspect `snapshots/harmony.json` (`gshared_hazards`) to verify patched generic methods.",
        )
    multi_tr = [(tgt, owners) for tgt, (flags, owners) in high_risk_colls.items() if "multi_transpiler" in flags]
    multi_bp = [(tgt, owners) for tgt, (flags, owners) in high_risk_colls.items() if "multi_bool_prefix" in flags]
    if multi_tr or len(multi_bp) >= 5:
        detail_parts: list[str] = []
        if multi_tr:
            ex = ", ".join(f"`{t}` ({len(o)} owners)" for t, o in multi_tr[:3])
            detail_parts.append(f"{len(multi_tr)} `multi_transpiler` collision(s): {ex}")
        if multi_bp:
            ex_bp = ", ".join(f"`{t}` ({len(o)} owners)" for t, o in sorted(multi_bp, key=lambda x: -len(x[1]))[:3])
            detail_parts.append(f"{len(multi_bp)} `multi_bool_prefix` collision(s) (top: {ex_bp})")
        _add(
            "HARMONY_HIGH_RISK_COLLISIONS",
            "MEDIUM",
            "High-risk multi-mod Harmony patch collisions",
            "; ".join(detail_parts) + ".",
            "Review `multi_transpiler` and `multi_bool_prefix` targets in `snapshots/harmony.json` when diagnosing mod incompatibilities.",
        )

    if session_keys is None:
        session_keys = _assign_session_keys(replays)

    # 8. Aggregate top recurring errors (sum sibling buckets within each replay, dedup per game session, sum across sessions).
    err_agg: dict[tuple[str, str, str], dict[str, Any]] = {}
    for r_idx, (r, skey) in enumerate(zip(replays, session_keys)):
        replay_buckets: dict[tuple[str, str, str], dict[str, Any]] = {}
        for e in r.get("_errors") or []:
            if not isinstance(e, dict):
                continue
            src = str(e.get("source") or "unknown")
            prefix = str(e.get("type_or_prefix") or e.get("sample_message") or "").strip()
            asm = str(e.get("attributed_assembly") or "(unknown)")
            key = (src, prefix[:140], asm)
            raw_cnt = _i(e.get("count"))
            cnt = max(0, raw_cnt) if raw_cnt is not None else 1
            b = replay_buckets.get(key)
            if b is None:
                b = {
                    "source": src,
                    "type_or_prefix": prefix[:140],
                    "attributed_assembly": asm,
                    "top_mod_frame": str(e.get("top_mod_frame") or ""),
                    "count": 0,
                    "dmd_targets": set(),
                    "harmony_patchers": set(),
                }
                replay_buckets[key] = b
            b["count"] += cnt
            if not b["top_mod_frame"] and e.get("top_mod_frame"):
                b["top_mod_frame"] = str(e.get("top_mod_frame") or "")
            for fld in (prefix, str(e.get("top_mod_frame") or ""), str(e.get("sample_stack") or ""), asm):
                for m_dmd in _DMD_RE.finditer(fld):
                    b["dmd_targets"].add(m_dmd.group(1))
            hp = e.get("harmony_patchers")
            if isinstance(hp, list):
                b["harmony_patchers"].update(str(x) for x in hp if x)
            elif isinstance(hp, dict):
                for vals in hp.values():
                    if isinstance(vals, list):
                        b["harmony_patchers"].update(str(x) for x in vals if x)
                    elif vals:
                        b["harmony_patchers"].add(str(vals))

        for key, b in replay_buckets.items():
            rec = err_agg.setdefault(
                key,
                {
                    "source": b["source"],
                    "type_or_prefix": b["type_or_prefix"],
                    "attributed_assembly": b["attributed_assembly"],
                    "top_mod_frame": b["top_mod_frame"],
                    "per_session_max": {},
                    "replays_seen_ids": set(),
                    "dmd_targets": set(),
                    "harmony_patchers": set(),
                },
            )
            if not rec["top_mod_frame"] and b["top_mod_frame"]:
                rec["top_mod_frame"] = b["top_mod_frame"]
            prev_sess_cnt = rec["per_session_max"].get(skey, 0)
            if b["count"] > prev_sess_cnt:
                rec["per_session_max"][skey] = b["count"]
            rec["replays_seen_ids"].add(r_idx)
            rec["dmd_targets"].update(b["dmd_targets"])
            rec["harmony_patchers"].update(b["harmony_patchers"])

    for rec in err_agg.values():
        rec["count"] = sum(rec["per_session_max"].values())
        rec["replays_seen"] = len(rec["replays_seen_ids"])
        rec["sessions_seen"] = len(rec["per_session_max"])

    top_errors: list[dict[str, Any]] = []
    for rec in sorted(err_agg.values(), key=lambda x: (-x["count"], -x["replays_seen"], x["type_or_prefix"]))[:10]:
        top_errors.append(
            {
                "source": rec["source"],
                "type_or_prefix": rec["type_or_prefix"],
                "attributed_assembly": rec["attributed_assembly"],
                "top_mod_frame": rec["top_mod_frame"],
                "count": rec["count"],
                "replays_seen": rec["replays_seen"],
                "sessions_seen": rec["sessions_seen"],
                "dmd_targets": sorted(rec["dmd_targets"]),
                "harmony_patchers": sorted(rec["harmony_patchers"]),
            }
        )

    # 9. Culling & Memory snapshot anomalies across replays
    cull_anom_hits: dict[str, list[str]] = {}
    mem_anom_hits: dict[str, list[str]] = {}
    for r in replays:
        cid = r["capture_id"]
        for ca in r.get("culling_anomalies") or []:
            cull_anom_hits.setdefault(str(ca), []).append(cid)
        for ma in r.get("memory_anomalies") or []:
            mem_anom_hits.setdefault(str(ma), []).append(cid)
    if cull_anom_hits:
        parts = [f"`{k}` ({len(v)}x)" for k, v in list(cull_anom_hits.items())[:5]]
        _add(
            "CULLING_DIAG_ANOMALIES",
            "MEDIUM",
            f"Culling/LOD diagnostic anomalies detected ({len(cull_anom_hits)} type(s))",
            "Flagged in `snapshots/culling.json`: " + ", ".join(parts) + ".",
            "Inspect `snapshots/culling.json` for PerfectCulling cell/LOD-bias desync or missing ScreenDistanceSwitcher proxies.",
        )
    if mem_anom_hits:
        parts = [f"`{k}` ({len(v)}x)" for k, v in list(mem_anom_hits.items())[:5]]
        sev = "HIGH" if any(k.startswith(("VRAM_SPILLOVER_HIGH", "ENGINEFIXES_FAILED_TOGGLES")) for k in mem_anom_hits) else "MEDIUM"
        _add(
            "MEMORY_DIAG_ANOMALIES",
            sev,
            f"Memory/GC diagnostic anomalies detected ({len(mem_anom_hits)} type(s))",
            "Flagged in `snapshots/memory.json`: " + ", ".join(parts) + ".",
            "Inspect `snapshots/memory.json` for VRAM spillover into system RAM, stuck raid GC mode, high AssetBundle count, or failed EngineFixes toggles.",
        )

    # 10. Aggregate Freeze & Hitch Watchdog across replays (deduplicating cumulative counters & events per session).
    hangs_agg: dict[str, Any] | None = None
    sess_freeze_max: dict[str, int] = {}
    sess_hitch_max: dict[str, int] = {}
    sess_burst_max: dict[str, int] = {}
    sess_total_max: dict[str, int] = {}
    sess_standalone_freezes: dict[str, int] = {}
    sess_standalone_hitches: dict[str, int] = {}
    sess_standalone_bursts: dict[str, int] = {}
    sess_standalone_seen: dict[str, set[tuple[Any, ...]]] = {}
    sess_raw_events: dict[str, dict[tuple[Any, ...], dict[str, Any]]] = {}
    sess_preagg_hotspots: dict[str, dict[str, tuple[int, float | None]]] = {}
    sess_preagg_mod_cpu: dict[str, list[dict[str, Any]]] = {}
    worst_hang_ms: float | None = None
    hang_replays = 0

    for r, skey in zip(replays, session_keys):
        hg = r.get("hangs")
        if not isinstance(hg, dict):
            continue
        hang_replays += 1
        fc = int(hg.get("freeze_count") or 0)
        hc = int(hg.get("hitch_count") or 0)
        bc = int(hg.get("burst_count") or 0)
        te = int(hg.get("total_events") or 0)
        is_single = bool(hg.get("is_standalone_single"))
        if not is_single:
            sess_freeze_max[skey] = max(sess_freeze_max.get(skey, 0), fc)
            sess_hitch_max[skey] = max(sess_hitch_max.get(skey, 0), hc)
            sess_burst_max[skey] = max(sess_burst_max.get(skey, 0), bc)
            sess_total_max[skey] = max(sess_total_max.get(skey, 0), te)
        else:
            sess_freeze_max.setdefault(skey, 0)
            sess_hitch_max.setdefault(skey, 0)
            sess_burst_max.setdefault(skey, 0)
            sess_total_max.setdefault(skey, 0)
        if hg.get("mod_cpu_plugins"):
            sess_preagg_mod_cpu[skey] = list(hg["mod_cpu_plugins"])
        mx = _f(hg.get("max_duration_ms"))
        if mx is not None and (worst_hang_ms is None or mx > worst_hang_ms):
            worst_hang_ms = mx

        raw_hg = r.get("_hangs_raw")
        raw_evs: list[dict[str, Any]] = []
        if isinstance(raw_hg, list):
            raw_evs = [e for e in raw_hg if isinstance(e, dict)]
        elif isinstance(raw_hg, dict):
            if "events" not in raw_hg and "threads" in raw_hg and ("kind" in raw_hg or "duration_ms" in raw_hg):
                raw_evs = [raw_hg]
            else:
                for k in ("events", "recent_events", "freezes", "hitches", "samples"):
                    if isinstance(raw_hg.get(k), list):
                        raw_evs.extend(e for e in raw_hg[k] if isinstance(e, dict))

        if raw_evs:
            ev_map = sess_raw_events.setdefault(skey, {})
            seen_standalone = sess_standalone_seen.setdefault(skey, set())
            for ev in raw_evs:
                ev_kind = str(ev.get("kind") or ev.get("severity") or "hitch").lower()
                sqpc = _i(ev.get("start_qpc"))
                if sqpc is not None:
                    ekey: tuple[Any, ...] = (ev_kind, sqpc)
                else:
                    efr = _i(ev.get("frame", ev.get("Frame"))) or 0
                    edur = round(float(_f(ev.get("duration_ms", ev.get("stall_ms", ev.get("dt_ms")))) or 0.0), 1)
                    etop = _extract_hang_event_top_symbol(ev) or ""
                    ekey = (ev_kind, efr, edur, etop)
                ev_map[ekey] = ev
                if is_single and ekey not in seen_standalone:
                    seen_standalone.add(ekey)
                    if ev_kind == "freeze":
                        sess_standalone_freezes[skey] = sess_standalone_freezes.get(skey, 0) + 1
                    elif ev_kind == "low_fps_burst":
                        sess_standalone_bursts[skey] = sess_standalone_bursts.get(skey, 0) + 1
                    else:
                        sess_standalone_hitches[skey] = sess_standalone_hitches.get(skey, 0) + 1
        else:
            hs_map = sess_preagg_hotspots.setdefault(skey, {})
            for hs in hg.get("hotspots") or []:
                if not isinstance(hs, dict):
                    continue
                fr = str(hs.get("frame") or "(unknown)")
                cnt = int(hs.get("count") or 0)
                hmx = _f(hs.get("max_ms"))
                prev_cnt, prev_mx = hs_map.get(fr, (0, None))
                best_mx = prev_mx
                if hmx is not None and (best_mx is None or hmx > best_mx):
                    best_mx = hmx
                hs_map[fr] = (max(prev_cnt, cnt), best_mx)

    if hang_replays > 0:
        hotspot_counts: Counter[str] = Counter()
        hotspot_max: dict[str, float] = {}
        # Aggregate per-mod CPU attribution across all deduplicated events across all sessions.
        raw_main_total = 0
        raw_worker_total = 0
        raw_plugin_stats: dict[str, dict[str, Any]] = {}

        for skey in set(sess_freeze_max.keys()):
            if skey in sess_raw_events:
                for ev in sess_raw_events[skey].values():
                    ev_kind = str(ev.get("kind") or ev.get("severity") or "").lower()
                    d = None if ev_kind == "low_fps_burst" else _f(ev.get("duration_ms", ev.get("stall_ms", ev.get("dt_ms"))))
                    for fr, weight in _extract_hang_event_stack_weights(ev):
                        hotspot_counts[fr] += max(1, weight)
                        if d is not None and d > hotspot_max.get(fr, -1.0):
                            hotspot_max[fr] = d

                    for thr in ev.get("threads") or []:
                        if not isinstance(thr, dict):
                            continue
                        is_main = str(thr.get("role") or "").lower() == "main"
                        for st in (thr.get("unique_stacks") or thr.get("stacks") or []):
                            if not isinstance(st, dict):
                                continue
                            cnt = max(1, _i(st.get("count")) or 1)
                            frames = st.get("frames")
                            if not isinstance(frames, list) or not frames:
                                continue
                            if is_main:
                                raw_main_total += cnt
                            else:
                                raw_worker_total += cnt
                            seen_guids: set[str] = set()
                            saw_non_noise = False
                            self_guid: str | None = None
                            for fr_obj in frames:
                                if not isinstance(fr_obj, dict):
                                    continue
                                sym = str(fr_obj.get("symbol") or "?")
                                mod_s = str(fr_obj.get("module") or "").strip()
                                cat = str(fr_obj.get("category") or "other").lower()
                                guid = str(fr_obj.get("mod_guid") or "").strip()
                                is_noise = (
                                    cat in ("os", "runtime")
                                    or sym.startswith("(wrapper ")
                                    or mod_s.lower() == "mono-2.0-bdwgc.dll"
                                )
                                if guid and not is_noise:
                                    if guid not in seen_guids:
                                        seen_guids.add(guid)
                                        rec = raw_plugin_stats.setdefault(
                                            guid,
                                            {
                                                "guid": guid,
                                                "name": str(fr_obj.get("mod_name") or guid),
                                                "assembly": str(fr_obj.get("assembly") or mod_s or ""),
                                                "main_incl": 0,
                                                "main_self": 0,
                                                "worker_incl": 0,
                                            },
                                        )
                                        if is_main:
                                            rec["main_incl"] += cnt
                                        else:
                                            rec["worker_incl"] += cnt
                                    if not saw_non_noise:
                                        self_guid = guid
                                if not is_noise:
                                    saw_non_noise = True
                            if is_main and self_guid and self_guid in raw_plugin_stats:
                                raw_plugin_stats[self_guid]["main_self"] += cnt
            elif skey in sess_preagg_hotspots:
                for fr, (cnt, hmx) in sess_preagg_hotspots[skey].items():
                    hotspot_counts[fr] += cnt
                    if hmx is not None and hmx > hotspot_max.get(fr, -1.0):
                        hotspot_max[fr] = hmx

        merged_mod_cpu: list[dict[str, Any]] = []
        if raw_plugin_stats and (raw_main_total > 0 or raw_worker_total > 0):
            for rec in raw_plugin_stats.values():
                merged_mod_cpu.append(
                    {
                        "guid": rec["guid"],
                        "name": rec["name"],
                        "assembly": rec["assembly"],
                        "main_inclusive_pct": round(100.0 * rec["main_incl"] / raw_main_total, 2) if raw_main_total > 0 else 0.0,
                        "main_self_pct": round(100.0 * rec["main_self"] / raw_main_total, 2) if raw_main_total > 0 else 0.0,
                        "worker_inclusive_pct": round(100.0 * rec["worker_incl"] / raw_worker_total, 2) if raw_worker_total > 0 else 0.0,
                        "main_hits": rec["main_incl"],
                        "worker_hits": rec["worker_incl"],
                    }
                )
            merged_mod_cpu.sort(key=lambda x: (-x["main_inclusive_pct"], -x["worker_inclusive_pct"], x["guid"]))
        elif sess_preagg_mod_cpu:
            # Merge pre-aggregated per-session mod_cpu_plugins across sessions (sample-weighted when hits exist).
            agg_pre: dict[str, dict[str, Any]] = {}
            sess_count = max(1, len(sess_preagg_mod_cpu))
            for plist in sess_preagg_mod_cpu.values():
                for mp in plist:
                    if not isinstance(mp, dict):
                        continue
                    g = str(mp.get("guid") or mp.get("name") or "").strip()
                    if not g:
                        continue
                    rec = agg_pre.setdefault(
                        g,
                        {
                            "guid": g,
                            "name": str(mp.get("name") or g),
                            "assembly": str(mp.get("assembly") or ""),
                            "main_incl_sum": 0.0,
                            "main_self_sum": 0.0,
                            "worker_incl_sum": 0.0,
                            "main_hits": 0,
                            "worker_hits": 0,
                            "sessions": 0,
                        },
                    )
                    rec["main_incl_sum"] += float(_f(mp.get("main_inclusive_pct")) or 0.0)
                    rec["main_self_sum"] += float(_f(mp.get("main_self_pct")) or 0.0)
                    rec["worker_incl_sum"] += float(_f(mp.get("worker_inclusive_pct")) or 0.0)
                    rec["main_hits"] += int(_i(mp.get("main_hits")) or 0)
                    rec["worker_hits"] += int(_i(mp.get("worker_hits")) or 0)
                    rec["sessions"] += 1
            for rec in agg_pre.values():
                merged_mod_cpu.append(
                    {
                        "guid": rec["guid"],
                        "name": rec["name"],
                        "assembly": rec["assembly"],
                        "main_inclusive_pct": round(rec["main_incl_sum"] / sess_count, 2),
                        "main_self_pct": round(rec["main_self_sum"] / sess_count, 2),
                        "worker_inclusive_pct": round(rec["worker_incl_sum"] / sess_count, 2),
                        "main_hits": rec["main_hits"],
                        "worker_hits": rec["worker_hits"],
                    }
                )
            merged_mod_cpu.sort(key=lambda x: (-x["main_inclusive_pct"], -x["worker_inclusive_pct"], x["guid"]))

        total_freezes = sum(max(sess_freeze_max.get(s, 0), sess_standalone_freezes.get(s, 0)) for s in sess_freeze_max)
        total_hitches = sum(max(sess_hitch_max.get(s, 0), sess_standalone_hitches.get(s, 0)) for s in sess_freeze_max)
        total_bursts = sum(max(sess_burst_max.get(s, 0), sess_standalone_bursts.get(s, 0)) for s in sess_freeze_max)
        total_hang_events = sum(
            max(
                sess_total_max.get(s, 0),
                sess_standalone_freezes.get(s, 0) + sess_standalone_hitches.get(s, 0) + sess_standalone_bursts.get(s, 0),
            )
            for s in sess_freeze_max
        )
        hang_sessions = len(sess_freeze_max)

        hangs_agg = {
            "replays_with_hangs": hang_replays,
            "sessions_with_hangs": hang_sessions,
            "freeze_count": total_freezes,
            "hitch_count": total_hitches,
            "burst_count": total_bursts,
            "total_events": total_hang_events,
            "max_duration_ms": round(worst_hang_ms, 1) if worst_hang_ms is not None else None,
            "top_hotspots": [
                {"frame": fr, "count": cnt, "max_ms": hotspot_max.get(fr)}
                for fr, cnt in hotspot_counts.most_common(8)
            ],
            "mod_cpu_plugins": merged_mod_cpu[:8],
        }
        if total_freezes > 0:
            top_fr = hangs_agg["top_hotspots"][0]["frame"] if hangs_agg["top_hotspots"] else "unknown"
            _add(
                "WATCHDOG_FREEZES_DETECTED",
                "HIGH",
                f"Freeze & Hitch Watchdog recorded {total_freezes} freeze(s) and {total_hitches} hitch(es)",
                f"Worst stall: {_fmt(worst_hang_ms, 1)} ms. Top stack hotspot: `{top_fr}`.",
                f"Investigate the top watchdog stack (`{top_fr}`) for main-thread blocking I/O, locks, or heavy mod loops.",
            )
        if total_bursts > 0:
            top_mod = merged_mod_cpu[0] if merged_mod_cpu else None
            mod_hint = (
                f" Top sampled plugin: `{top_mod['guid']}` ({top_mod['main_inclusive_pct']:.1f}% main incl)."
                if top_mod
                else ""
            )
            _add(
                "WATCHDOG_LOW_FPS_BURSTS_DETECTED",
                "MEDIUM",
                f"Sustained Low-FPS Stack Burst triggered {total_bursts} time(s)",
                f"Detected sustained low-FPS episodes across {hang_sessions} session(s).{mod_hint}",
                "Inspect `snapshots/hangs.json` (`low_fps_burst` events and `mod_cpu_summary`) or run `telem probe --preset mods` during the slowdown.",
            )

    findings.sort(key=lambda f: (_SEVERITY_RANK.get(f["severity"], 9), f["id"]))
    return (findings, top_errors, hangs_agg)


def _render_triage_markdown(data: dict[str, Any]) -> str:
    lines: list[str] = []
    replays = data["replays"]
    hw = data["hardware"]
    growth = data["growth_deltas"]
    periodic_all = data["periodic_hitches"]
    findings = data["findings"]
    top_errors = data["top_errors"]
    hangs_agg = data["hangs_summary"]
    session_raids = data["session_raids"]

    lines.append(f"# ODT-Telemetry Multi-Replay Triage ({len(replays)} replay(s))")
    lines.append("")

    # 1. Overview & Hardware/Config Summary
    lines.append("## 1. Overview & Hardware / Config Summary")
    cpu_s = str(hw.get("cpu") or "unknown").strip()
    cores_s = f" ({hw['cpu_cores']} threads)" if hw.get("cpu_cores") else ""
    gpu_s = str(hw.get("gpu") or "unknown").strip()
    vram_s = f" ({float(hw['gpu_vram_mb']):.0f} MB VRAM)" if hw.get("gpu_vram_mb") else ""
    ram_s = f"{float(hw['system_ram_mb']):.0f} MB" if hw.get("system_ram_mb") else "unknown"
    pf_part = f", Pagefile/Commit Limit: `{float(hw['pagefile_mb']):.0f} MB`" if hw.get("pagefile_mb") else ""
    lines.append(f"- **CPU / GPU**: `{cpu_s}`{cores_s} | `{gpu_s}`{vram_s} (`{hw.get('gpu_api') or 'unknown'}`)")
    lines.append(f"- **Memory / OS**: Physical RAM `{ram_s}`{pf_part} | OS `{hw.get('os') or 'unknown'}`")

    ver_parts = [
        f"SPT `{hw.get('spt_version') or 'unknown'}`",
        f"EFT `{hw.get('eft_version') or 'unknown'}`",
        f"Unity `{hw.get('unity_version') or 'unknown'}`",
        f"Client Mods `{hw.get('client_mod_count') if hw.get('client_mod_count') is not None else 'n/a'}`",
    ]
    if hw.get("server_mod_count") is not None:
        ver_parts.append(f"Server Mods `{hw['server_mod_count']}`")
    ver_parts.append(f"Headless `{bool(hw.get('is_headless'))}`")
    lines.append(f"- **Runtime & Mods**: {' | '.join(ver_parts)}")

    disp = hw.get("display") if isinstance(hw.get("display"), dict) else {}
    gfx = hw.get("eft_graphics") if isinstance(hw.get("eft_graphics"), dict) else {}
    gfx_parts: list[str] = []
    if disp.get("width") and disp.get("height"):
        hz = f"@{float(disp['refresh_hz']):.0f}Hz" if disp.get("refresh_hz") else ""
        gfx_parts.append(f"Res `{disp['width']}x{disp['height']}{hz}`")
    if gfx.get("texture_quality") is not None:
        gfx_parts.append(f"TexQual `{gfx['texture_quality']}`")
    if gfx.get("shadows_quality") is not None:
        gfx_parts.append(f"Shadows `{gfx['shadows_quality']}`")
    if gfx.get("mip_streaming") is not None:
        gfx_parts.append(f"MipStream `{gfx['mip_streaming']}`")
    if gfx.get("dlss_mode") and str(gfx["dlss_mode"]).lower() != "off":
        gfx_parts.append(f"DLSS `{gfx['dlss_mode']}`")
    elif gfx.get("fsr3_mode") and str(gfx["fsr3_mode"]).lower() != "off":
        gfx_parts.append(f"FSR3 `{gfx['fsr3_mode']}`")
    elif gfx.get("fsr2_mode") and str(gfx["fsr2_mode"]).lower() != "off":
        gfx_parts.append(f"FSR2 `{gfx['fsr2_mode']}`")
    if gfx.get("ssr"):
        gfx_parts.append(f"SSR `{gfx['ssr']}`")
    if gfx.get("ssao"):
        gfx_parts.append(f"SSAO `{gfx['ssao']}`")
    if gfx.get("nvidia_reflex"):
        gfx_parts.append(f"Reflex `{gfx['nvidia_reflex']}`")
    if gfx.get("sd_tarkov_streets") is not None:
        gfx_parts.append(f"LowTexStreets `{gfx['sd_tarkov_streets']}`")
    if gfx_parts:
        lines.append(f"- **Graphics Settings**: {' | '.join(gfx_parts)}")

    env_parts: list[str] = []
    aff = hw.get("cpu_affinity") if isinstance(hw.get("cpu_affinity"), dict) else None
    if aff and aff.get("process_affinity_hex"):
        env_parts.append(
            f"Affinity `{aff['process_affinity_hex']}` ({aff.get('allowed_logical_cores', '?')}/{aff.get('system_logical_cores', '?')} cores, "
            f"onlyPhysical={aff.get('only_physical_cores_setting')})"
        )
    bc = hw.get("boot_config") if isinstance(hw.get("boot_config"), dict) else None
    if bc:
        jt = bc.get("job-worker-count") or bc.get("job_worker_count")
        gfx_jobs = bc.get("gfx-enable-gfx-jobs") or bc.get("gfx_enable_gfx_jobs")
        if jt is not None or gfx_jobs is not None:
            env_parts.append(f"boot.config jobs=`{jt}`, gfx-jobs=`{gfx_jobs}`")
    gl = hw.get("gpu_live") if isinstance(hw.get("gpu_live"), dict) else None
    if gl and gl.get("available"):
        throt = gl.get("throttle_reasons_text") or "none"
        env_parts.append(
            f"GPU live `{gl.get('gpu_util_pct', '?')}%` @ `{gl.get('gpu_clock_mhz', '?')} MHz`, "
            f"`{gl.get('temp_c', '?')} C`, throttle=`{throt}`"
        )
    if env_parts:
        lines.append(f"- **CPU/GPU Telemetry Snapshot**: {' | '.join(env_parts)}")

    # 2. Chronological Trend Table
    lines.append("")
    lines.append("## 2. Chronological Trend Table")
    any_bursts = any(isinstance(r.get("hangs"), dict) and int(r["hangs"].get("burst_count") or 0) > 0 for r in replays)
    hang_col_hdr = "Hangs (F/H/B)" if any_bursts else "Hangs (F/H)"
    lines.append(
        f"| # | Timestamp (UTC) | Map | Raid | FPS (mean/p50) | p95 ms | Hitches (>=50/>=100) | Mono MB | Private MB | WS MB | NonStream / GPU Est MB | RT MB | Tex2D | Bots | Errs | {hang_col_hdr} |"
    )
    lines.append("|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for idx, r in enumerate(replays, start=1):
        ts = str(r.get("captured_at_utc") or r["capture_id"])
        if "T" in ts:
            ts = ts.split(".")[0].replace("T", " ").rstrip("Z")
        raid_s = "Yes" if r.get("in_raid") is True else ("No" if r.get("in_raid") is False else "?")
        fps_s = f"{_fmt(r.get('fps_mean'), 1)}/{_fmt(r.get('fps_p50'), 1)}"
        hitch_s = f"{int(r.get('hitch_50_count') or 0)}/{int(r.get('hitch_100_count') or 0)}"
        vram_s_cell = f"{_fmt(r.get('non_streaming_vram_mb'), 0)}/{_fmt(r.get('estimated_total_gpu_mb'), 0)}"
        tex_s = str(r["tex2d_count"]) if r.get("tex2d_count") is not None else "-"
        bots_s = str(r["bots_alive"]) if r.get("bots_alive") is not None else "-"
        hg = r.get("hangs")
        if isinstance(hg, dict):
            hang_s = (
                f"{int(hg.get('freeze_count') or 0)}/{int(hg.get('hitch_count') or 0)}/{int(hg.get('burst_count') or 0)}"
                if any_bursts
                else f"{int(hg.get('freeze_count') or 0)}/{int(hg.get('hitch_count') or 0)}"
            )
        else:
            hang_s = "-"
        lines.append(
            f"| {idx} | `{ts}` | `{r['map']}` | {raid_s} | {fps_s} | {_fmt(r.get('p95_dt_ms'), 1)} | "
            f"{hitch_s} | {_fmt(r.get('mono_heap_mb'), 0)} | {_fmt(r.get('private_ram_mb'), 0)} | "
            f"{_fmt(r.get('working_set_mb'), 0)} | {vram_s_cell} | {_fmt(r.get('rt_mb'), 0)} | "
            f"{tex_s} | {bots_s} | {int(r.get('errors_total') or 0)} | {hang_s} |"
        )

    # 3. Cross-Raid Growth & Leak Analysis
    lines.append("")
    lines.append("## 3. Cross-Raid Growth & Leak Analysis")
    if growth:
        lines.append("| Metric | First | Last | Peak | Delta (Last - First) |")
        lines.append("|---|---:|---:|---:|---:|")
        for g in growth.values():
            digits = 0 if g["label"] in ("Texture2D Count", "Harmony Patched Methods") else 1
            delta_s = f"{g['delta']:+.{digits}f}"
            lines.append(
                f"| {g['label']} | {g['first']:.{digits}f} | {g['last']:.{digits}f} | {g['peak']:.{digits}f} | **{delta_s}** |"
            )
    else:
        lines.append("- Insufficient memory/resource snapshots for cross-replay delta analysis.")

    if session_raids:
        lines.append("")
        lines.append("### Session Raid Progression (`session_raids.json`)")
        lines.append("| Raid # | Map | Load (s) | Mono Heap (MB) | Private RAM (MB) | Non-Streaming VRAM (MB) |")
        lines.append("|---:|---|---:|---:|---:|---:|")
        for sr in session_raids:
            lines.append(
                f"| {sr.get('raid_num')} | `{sr.get('map')}` | {_fmt(sr.get('load_sec'), 1)} | "
                f"{_fmt(sr.get('mono_heap_mb'), 1)} | {_fmt(sr.get('private_ram_mb'), 1)} | "
                f"{_fmt(sr.get('non_streaming_vram_mb'), 1)} |"
            )

    # 4. Periodic Hitch Interval Detector
    lines.append("")
    lines.append("## 4. Periodic Hitch Interval Detector")
    if periodic_all:
        for item in periodic_all:
            pat = item["pattern"]
            corr = pat.get("correlations") or {}
            corr_parts: list[str] = []
            if corr.get("events"):
                corr_parts.append("events=" + ", ".join(f"{k}:{v}" for k, v in corr["events"].items()))
            if corr.get("hangs"):
                corr_parts.append("hangs=" + ", ".join(f"{k}:{v}" for k, v in corr["hangs"].items()))
            if corr.get("errors"):
                corr_parts.append("errors=" + ", ".join(f"{k}:{v}" for k, v in corr["errors"].items()))
            if corr.get("gc_gen0_matches"):
                corr_parts.append(f"gc_gen0={corr['gc_gen0_matches']}/{pat['spike_count']}")
            corr_s = f" | Correlation: {'; '.join(corr_parts)}" if corr_parts else ""
            sub_s = f" [{pat['subset']}]" if pat.get("subset") else ""
            lines.append(
                f"- **`{item['capture_id']}`**: Period **`~{pat['period_sec']:.2f} s`** "
                f"(jitter +/-`{pat['jitter_std_sec']:.3f} s`, CV `{pat['cv_pct']:.2f}%`, "
                f"`{pat['intervals_count']}` intervals / `{pat['spike_count']}` spikes, "
                f"mean `{pat['mean_dt_ms']:.1f} ms`, max `{pat['max_dt_ms']:.1f} ms`){sub_s}{corr_s}"
            )
    else:
        lines.append(f"- No repeating periodic hitch intervals detected across {len(replays)} replay(s).")

    # 5. Known Conflict & Hazard Rules, Recurring Errors, Watchdog Hotspots
    lines.append("")
    lines.append("## 5. Conflicts, Hazards, Errors & Watchdogs")
    if findings:
        for f in findings:
            lines.append(f"- **[{f['severity']}] {f['title']}** (`{f['id']}`): {f['detail']}")
    else:
        lines.append("- No known mod conflicts or memory/VRAM/Harmony hazard rules triggered.")

    if top_errors:
        lines.append("")
        lines.append("### Top Recurring Error Signatures")
        for er in top_errors[:8]:
            extra: list[str] = []
            if er.get("dmd_targets"):
                extra.append("DMD=`" + ", ".join(er["dmd_targets"][:3]) + "`")
            if er.get("harmony_patchers"):
                extra.append("patchers=`" + ", ".join(er["harmony_patchers"][:4]) + "`")
            extra_s = f" ({'; '.join(extra)})" if extra else ""
            lines.append(
                f"- `{er['count']}x` across `{er['replays_seen']}` replay(s) | `{er['attributed_assembly']}` "
                f"(`{er['source']}`): `{er['type_or_prefix']}`{extra_s}"
            )

    if hangs_agg:
        lines.append("")
        lines.append("### Freeze & Hitch Watchdog Summary")
        sess_note = f", {hangs_agg['sessions_with_hangs']} session(s)" if hangs_agg.get("sessions_with_hangs") else ""
        burst_note = f", low_fps_bursts=`{hangs_agg.get('burst_count', 0)}`" if hangs_agg.get("burst_count") else ""
        lines.append(
            f"- **Totals** ({hangs_agg['replays_with_hangs']} replay(s){sess_note}): freezes=`{hangs_agg['freeze_count']}`, "
            f"hitches=`{hangs_agg['hitch_count']}`{burst_note}, max_stall=`{_fmt(hangs_agg.get('max_duration_ms'), 1)} ms`"
        )
        for hs in hangs_agg.get("top_hotspots") or []:
            lines.append(
                f"- `{hs['frame']}`: `{hs['count']}` hit(s), max `{_fmt(hs.get('max_ms'), 1)} ms`"
            )
        for mp in hangs_agg.get("mod_cpu_plugins") or []:
            lines.append(
                f"- **Per-Mod CPU**: `{mp.get('guid')}` ({mp.get('name')}) - "
                f"Main incl `{_fmt(mp.get('main_inclusive_pct'), 1)}%` (self `{_fmt(mp.get('main_self_pct'), 1)}%`), "
                f"Worker incl `{_fmt(mp.get('worker_inclusive_pct'), 1)}%`"
            )

    # Compact active client plugins, patchers, root graphics hooks, and mod GPU/UI footprints from latest replay
    cms = data.get("client_mods_summary") if isinstance(data.get("client_mods_summary"), dict) else {}
    latest_mods = cms.get("client_mods") or []
    latest_patchers = cms.get("patchers") or []
    latest_gfx_dlls = cms.get("root_graphics_dlls") or []
    latest_gpu_fp = cms.get("mod_gpu_footprint") or []
    latest_ui_canvases = cms.get("mod_ui_canvases") or []
    if latest_mods or latest_patchers or latest_gfx_dlls or latest_gpu_fp or latest_ui_canvases:
        lines.append("")
        lines.append(f"### Active Client Plugins ({len(latest_mods)})")
        if latest_mods:
            mod_tags: list[str] = []
            for m in latest_mods:
                if not isinstance(m, dict):
                    continue
                ver = m.get("product_version") or m.get("version") or "?"
                dis = " [disabled]" if m.get("enabled") is False else ""
                mod_tags.append(f"`{m.get('guid') or m.get('name')}` ({ver}){dis}")
            lines.append("- " + ", ".join(mod_tags))
        if latest_patchers:
            ptags = [f"`{p.get('name')}`" for p in latest_patchers if isinstance(p, dict) and p.get("name")]
            if ptags:
                lines.append("- **BepInEx Patchers**: " + ", ".join(ptags))
        if latest_gfx_dlls:
            dll_tags = [f"`{d.get('name')}`" for d in latest_gfx_dlls if isinstance(d, dict) and d.get("name")]
            if dll_tags:
                lines.append("- **Root Graphics / Hook DLLs**: " + ", ".join(dll_tags))
        if latest_gpu_fp:
            for gfp in latest_gpu_fp[:8]:
                if not isinstance(gfp, dict):
                    continue
                hooks = ", ".join(gfp.get("render_hooks") or []) or "none"
                effects = ", ".join(gfp.get("post_process_effects") or [])
                fx_s = f", post_process=`{effects}`" if effects else ""
                lines.append(
                    f"- **Mod GPU Footprint**: `{gfp.get('mod_guid')}` "
                    f"(cameras=`{gfp.get('active_cameras', 0)}`, target_rt=`{_fmt(gfp.get('target_rt_mb'), 1)} MB`, hooks=`{hooks}`{fx_s})"
                )
        if latest_ui_canvases:
            uc_tags = [
                f"`{u.get('mod_guid')}`:{u.get('canvas_name')} (nested={u.get('nested_canvases', 0)})"
                for u in latest_ui_canvases[:8]
                if isinstance(u, dict)
            ]
            if uc_tags:
                lines.append("- **Mod UI Root Canvases**: " + ", ".join(uc_tags))

    # 6. Actionable Findings / Next Steps
    lines.append("")
    lines.append("## 6. Actionable Findings / Next Steps")
    actions: list[str] = []
    seen_recs: set[str] = set()
    for f in findings:
        rec = f.get("recommendation")
        if rec and rec not in seen_recs:
            seen_recs.add(rec)
            actions.append(f"[{f['severity']}] {rec}")
    if periodic_all and not any("HAZARD_PROFILER_ACTIVE" == f["id"] for f in findings):
        p0 = periodic_all[0]["pattern"]
        actions.append(
            f"[HIGH] Investigate repeating ~{p0['period_sec']:.2f}s periodic hitch ({p0['max_dt_ms']:.0f} ms max) with `telem capture --duration 40` or `telem probe` to isolate the timer/flush."
        )
    priv_g = growth.get("private_ram_mb")
    if priv_g and priv_g.get("comparable_same_session") and float(priv_g["delta"]) >= 2048.0:
        actions.append(
            f"[HIGH] Private RAM grew by +{priv_g['delta']:.0f} MB across replays; run post-raid `leaks` snapshot to pinpoint static object retainers."
        )
    mono_g = growth.get("mono_heap_mb")
    if mono_g and mono_g.get("comparable_same_session") and float(mono_g["delta"]) >= 1024.0:
        actions.append(
            f"[MEDIUM] Mono heap grew by +{mono_g['delta']:.0f} MB across replays; capture `telem alloc` and post-raid `leaks` to identify retained managed allocations."
        )
    if top_errors and not actions:
        actions.append(
            f"[MEDIUM] Triage top error signature in `{top_errors[0]['attributed_assembly']}` ({top_errors[0]['count']}x)."
        )
    if not actions:
        actions.append("[INFO] No critical hazards detected; proceed with targeted A/B benchmarks (`telem bench`) or ETW capture (`telem capture`) if investigating baseline FPS.")
    for act in actions:
        lines.append(f"- {act}")

    lines.append("")
    return "\n".join(lines)


def run_triage(paths: Sequence[str | Path]) -> dict[str, Any]:
    """Discover, analyze, and summarize one or more replay .zip archives or directories."""
    discovered = discover_replays(paths)
    if not discovered:
        raise FileNotFoundError(f"No replay .zip archives or capture directories found under: {[str(p) for p in paths]}")

    loaded = [_load_replay(kind, path) for kind, path in discovered]
    loaded.sort(key=lambda r: (r["_sort_ts"], r["capture_id"], r["source_path"]))

    session_keys = _assign_session_keys(loaded)
    growth = _compute_growth_deltas(loaded, session_keys=session_keys)
    findings, top_errors, hangs_agg = _evaluate_conflict_and_hazard_rules(loaded, session_keys=session_keys)

    # Pick the richest hardware summary (prefer first replay with non-empty CPU/GPU info).
    hardware = next((r["hardware"] for r in loaded if r["hardware"].get("cpu") or r["hardware"].get("gpu")), loaded[0]["hardware"])
    # Pick the most complete session_raids ledger (prefer latest replay with entries).
    session_raids: list[dict[str, Any]] = []
    for r in reversed(loaded):
        if r.get("session_raids"):
            session_raids = r["session_raids"]
            break

    periodic_all: list[dict[str, Any]] = []
    for r in loaded:
        for pat in r.get("periodic_hitches") or []:
            periodic_all.append({"capture_id": r["capture_id"], "pattern": pat})

    # Collect active client mods, patchers, root graphics hook DLLs, and mod GPU/UI footprints from the latest
    # replay that actually contains each snapshot (so an explicit empty list [] in the latest replay is respected).
    latest_mods: list[dict[str, Any]] = []
    latest_patchers: list[dict[str, Any]] = []
    latest_gfx_dlls: list[dict[str, Any]] = []
    latest_gpu_fp: list[dict[str, Any]] = []
    latest_ui_canvases: list[dict[str, Any]] = []
    seen_mods_snap = False
    seen_scene_snap = False
    seen_ui_snap = False
    for r in reversed(loaded):
        if not seen_mods_snap and r.get("_has_mods_snap"):
            seen_mods_snap = True
            latest_mods = list(r.get("_mods") or [])
            latest_patchers = list(r.get("_mods_patchers") or [])
            latest_gfx_dlls = list(r.get("_root_graphics_dlls") or [])
        if not seen_scene_snap and r.get("_has_scene_snap"):
            seen_scene_snap = True
            latest_gpu_fp = list(r.get("_mod_gpu_footprint") or [])
        if not seen_ui_snap and r.get("_has_ui_snap"):
            seen_ui_snap = True
            latest_ui_canvases = list(r.get("_mod_ui_canvases") or [])

    # Strip private raw fields before returning JSON-serializable dict.
    public_replays = [
        {k: v for k, v in r.items() if not k.startswith("_")}
        for r in loaded
    ]

    result: dict[str, Any] = {
        "replay_count": len(public_replays),
        "hardware": hardware,
        "replays": public_replays,
        "growth_deltas": growth,
        "session_raids": session_raids,
        "client_mods_summary": {
            "client_mods": latest_mods,
            "patchers": latest_patchers,
            "root_graphics_dlls": latest_gfx_dlls,
            "mod_gpu_footprint": latest_gpu_fp,
            "mod_ui_canvases": latest_ui_canvases,
        },
        "periodic_hitches": periodic_all,
        "findings": findings,
        "top_errors": top_errors,
        "hangs_summary": hangs_agg,
    }
    result["markdown"] = _render_triage_markdown(result)
    return result
