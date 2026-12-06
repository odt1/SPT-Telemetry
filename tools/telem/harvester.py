"""Forensic log, crash dump, RaidReview WAL-safe SQLite, and ModProfiler harvester."""

from __future__ import annotations

import json
import os
import re
import shutil
import sqlite3
import subprocess
import tempfile
from collections import deque
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from . import DEFAULT_SPT_ROOT

_GC_LINE_RE = re.compile(r"GC mode switched|GC::Collect|totalMemoryBeforeCleanUp|GameStarted")
_ERR_LINE_RE = re.compile(r"Crash!!!|Exception|\[Error\s*:|\[Fatal\s*:", re.IGNORECASE)
_CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
_FRAC_SEC_RE = re.compile(r"(\.\d{6})\d+")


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


def _resolve_session_start_utc(
    out_dir: Path,
    session_start_utc: datetime | str | None,
    *,
    fallback_window_hours: float = 6.0,
) -> datetime:
    parsed = _parse_iso_utc(session_start_utc)
    if parsed is not None:
        return parsed
    status_path = out_dir / "status.json"
    if status_path.is_file():
        try:
            st = json.loads(status_path.read_text(encoding="utf-8-sig"))
            cap_dt = _parse_iso_utc(st.get("captured_at_utc"))
            uptime = (st.get("system") or {}).get("uptime_sec")
            if cap_dt is not None and isinstance(uptime, (int, float)) and uptime >= 0:
                return cap_dt - timedelta(seconds=float(uptime))
        except Exception:
            pass
    return datetime.now(timezone.utc) - timedelta(hours=float(fallback_window_hours))


def _safe_harvest_section(fn: Any, *args: Any, **kwargs: Any) -> dict[str, Any]:
    try:
        return fn(*args, **kwargs)
    except Exception as exc:
        return {"found": False, "error": str(exc)}


def harvest_all(
    out_dir: Path,
    *,
    spt_root: Path = DEFAULT_SPT_ROOT,
    tail_lines: int = 400,
    include_event_log: bool = True,
    session_start_utc: datetime | None = None,
) -> dict[str, Any]:
    """Collect time-aligned log slices, crash metadata, RaidReview timeline, and ModProfiler summary."""
    out_dir = Path(out_dir)
    spt_root = Path(spt_root)
    logs_dir = out_dir / "logs_slice"
    logs_dir.mkdir(parents=True, exist_ok=True)
    cutoff_utc = _resolve_session_start_utc(out_dir, session_start_utc)

    summary: dict[str, Any] = {
        "harvested_at": datetime.now(timezone.utc).isoformat(),
        "spt_root": str(spt_root),
        "bepinex_log": _safe_harvest_section(_harvest_bepinex_log, spt_root, logs_dir, tail_lines=tail_lines),
        "eft_application_log": _safe_harvest_section(_harvest_eft_application_log, spt_root, logs_dir, tail_lines=250),
        "unity_player_log": _safe_harvest_section(_harvest_unity_player_log, logs_dir, tail_lines=300),
        "crashes": _safe_harvest_section(
            _harvest_crashes, logs_dir, include_event_log=include_event_log, session_start_utc=cutoff_utc
        ),
        "raid_review": _safe_harvest_section(harvest_raid_review, spt_root, logs_dir),
        "modprofiler": _safe_harvest_section(_harvest_modprofiler, spt_root, logs_dir),
    }

    (logs_dir / "harvest_index.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    return summary


def _read_tail_and_matches(
    src: Path,
    *,
    tail_lines: int,
    pattern: re.Pattern[str] | None = None,
    max_matches: int = 200,
) -> tuple[list[str], list[str]]:
    tail: deque[str] = deque(maxlen=max(1, tail_lines))
    matches: deque[str] = deque(maxlen=max(1, max_matches))
    with src.open("r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            tail.append(line)
            if pattern and pattern.search(line):
                matches.append(line)
    return (list(tail), list(matches))


def _harvest_bepinex_log(spt_root: Path, logs_dir: Path, *, tail_lines: int) -> dict[str, Any]:
    src = spt_root / "BepInEx" / "LogOutput.log"
    if not src.is_file():
        return {"found": False, "source": str(src)}

    tail, errs = _read_tail_and_matches(src, tail_lines=tail_lines, pattern=_ERR_LINE_RE, max_matches=150)
    dst = logs_dir / "LogOutput_slice.log"
    dst.write_text("".join(tail), encoding="utf-8")
    if errs:
        (logs_dir / "LogOutput_errors.log").write_text("".join(errs), encoding="utf-8")

    return {
        "found": True,
        "source": str(src),
        "slice": dst.name,
        "tail_lines": len(tail),
        "error_lines": len(errs),
        "mtime": datetime.fromtimestamp(src.stat().st_mtime, timezone.utc).isoformat(),
    }


def _harvest_eft_application_log(spt_root: Path, logs_dir: Path, *, tail_lines: int) -> dict[str, Any]:
    logs_root = spt_root / "Logs"
    if not logs_root.is_dir():
        return {"found": False, "source": str(logs_root)}

    log_dirs = sorted(
        (d for d in logs_root.iterdir() if d.is_dir() and d.name.startswith("log_")),
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )
    if not log_dirs:
        return {"found": False, "source": str(logs_root)}

    latest_dir = log_dirs[0]
    app_logs = sorted(latest_dir.glob("*application.log"), key=lambda p: p.stat().st_mtime, reverse=True)
    if not app_logs:
        return {"found": False, "source": str(latest_dir)}

    src = app_logs[0]
    tail, gc_lines = _read_tail_and_matches(src, tail_lines=tail_lines, pattern=_GC_LINE_RE, max_matches=300)
    (logs_dir / "application_tail.log").write_text("".join(tail), encoding="utf-8")
    (logs_dir / "application_gc_events.log").write_text("".join(gc_lines), encoding="utf-8")

    return {
        "found": True,
        "source": str(src),
        "gc_event_lines": len(gc_lines),
        "gc_events_sample": [ln.strip() for ln in gc_lines[-10:]],
        "tail_lines": len(tail),
        "mtime": datetime.fromtimestamp(src.stat().st_mtime, timezone.utc).isoformat(),
    }


def _harvest_unity_player_log(logs_dir: Path, *, tail_lines: int) -> dict[str, Any]:
    userprofile = Path(os.environ.get("USERPROFILE", Path.home()))
    unity_dir = userprofile / "AppData" / "LocalLow" / "Battlestate Games" / "EscapeFromTarkov"
    player_log = unity_dir / "Player.log"
    prev_log = unity_dir / "Player-prev.log"

    info: dict[str, Any] = {
        "found": player_log.is_file(),
        "source": str(player_log),
        "prev_crash_detected": False,
    }

    if player_log.is_file():
        tail, errs = _read_tail_and_matches(player_log, tail_lines=tail_lines, pattern=_ERR_LINE_RE, max_matches=120)
        (logs_dir / "Player_slice.log").write_text("".join(tail), encoding="utf-8")
        info["tail_lines"] = len(tail)
        info["error_lines"] = len(errs)
        info["crash_in_current"] = any("Crash!!!" in ln for ln in errs)

    if prev_log.is_file():
        tail_prev, errs_prev = _read_tail_and_matches(
            prev_log, tail_lines=200, pattern=re.compile(r"Crash!!!"), max_matches=10
        )
        if errs_prev:
            info["prev_crash_detected"] = True
            (logs_dir / "Player-prev_crash.log").write_text("".join(tail_prev), encoding="utf-8")

    return info


def _harvest_crashes(
    logs_dir: Path,
    *,
    include_event_log: bool,
    session_start_utc: datetime | None = None,
    dumps_dir: Path | None = None,
) -> dict[str, Any]:
    cutoff_utc = _resolve_session_start_utc(logs_dir.parent, session_start_utc)
    if dumps_dir is None:
        local_app = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData" / "Local"))
        dumps_dir = local_app / "CrashDumps"
    else:
        dumps_dir = Path(dumps_dir)

    dumps: list[dict[str, Any]] = []
    session_dumps: list[dict[str, Any]] = []
    historical_dumps: list[dict[str, Any]] = []
    if dumps_dir.is_dir():
        for dmp in sorted(
            dumps_dir.glob("EscapeFromTarkov.exe.*.dmp"),
            key=lambda p: p.stat().st_mtime,
            reverse=True,
        )[:10]:
            st = dmp.stat()
            mtime_dt = datetime.fromtimestamp(st.st_mtime, timezone.utc)
            entry = {
                "name": dmp.name,
                "path": str(dmp),
                "size_mb": round(st.st_size / (1024 * 1024), 2),
                "mtime": mtime_dt.isoformat(),
            }
            dumps.append(entry)
            if mtime_dt >= cutoff_utc:
                session_dumps.append(entry)
            else:
                historical_dumps.append(entry)

    events: list[dict[str, Any]] = []
    event_log_note: str | None = None
    if include_event_log:
        ps_script = (
            "$ev = Get-WinEvent -FilterHashtable @{ LogName='Application'; Id=1000 } "
            "-MaxEvents 15 -ErrorAction SilentlyContinue | "
            "Where-Object { $_.Message -like '*EscapeFromTarkov*' } | "
            "Select-Object -First 5 @{n='time';e={$_.TimeCreated.ToString('o')}}, "
            "@{n='message';e={$_.Message}}; "
            "if ($ev) { $ev | ConvertTo-Json -Compress } else { '[]' }"
        )
        ps_exe = shutil.which("pwsh") or shutil.which("powershell.exe")
        if ps_exe:
            try:
                res = subprocess.run(
                    [ps_exe, "-NoProfile", "-Command", ps_script],
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    timeout=12,
                    creationflags=_CREATE_NO_WINDOW,
                    check=False,
                )
                if res.returncode == 0 and res.stdout.strip():
                    parsed = json.loads(res.stdout.strip())
                    if isinstance(parsed, dict):
                        events = [parsed]
                    elif isinstance(parsed, list):
                        events = parsed
            except Exception as exc:
                event_log_note = f"Skipped Windows Event Log query: {exc}"
        else:
            event_log_note = "Skipped Windows Event Log query: neither pwsh nor powershell.exe found on PATH."

    session_events: list[dict[str, Any]] = []
    historical_events: list[dict[str, Any]] = []
    for ev in events:
        if not isinstance(ev, dict):
            continue
        ev_dt = _parse_iso_utc(ev.get("time"))
        if ev_dt is not None and ev_dt >= cutoff_utc:
            session_events.append(ev)
        else:
            historical_events.append(ev)

    payload = {
        "session_start_utc": cutoff_utc.isoformat(),
        "crash_dumps": dumps,
        "dumps": dumps,
        "session_dumps": session_dumps,
        "historical_dumps": historical_dumps,
        "event_1000": events,
        "session_event_1000": session_events,
        "historical_event_1000": historical_events,
        "note": event_log_note,
    }
    (logs_dir / "crashes.json").write_text(json.dumps(payload, indent=2), encoding="utf-8")
    return {
        "session_start_utc": cutoff_utc.isoformat(),
        "dump_count": len(dumps),
        "event_1000_count": len(events),
        "session_dump_count": len(session_dumps),
        "historical_dump_count": len(historical_dumps),
        "session_event_1000_count": len(session_events),
        "historical_event_1000_count": len(historical_events),
        "dumps": dumps,
        "session_dumps": session_dumps,
        "historical_dumps": historical_dumps,
        "event_1000": events,
        "session_event_1000": session_events,
        "historical_event_1000": historical_events,
        "latest_dump": dumps[0]["name"] if dumps else None,
        "note": event_log_note,
    }


def _snapshot_sqlite_db(db_src: Path, tmp_db: Path) -> None:
    """Create a consistent WAL-safe copy of db_src at tmp_db via SQLite online backup API."""
    src_uri = f"file:{db_src.resolve().as_posix()}?mode=ro"
    src_conn: sqlite3.Connection | None = None
    dst_conn: sqlite3.Connection | None = None
    try:
        src_conn = sqlite3.connect(src_uri, uri=True, timeout=5.0)
        dst_conn = sqlite3.connect(str(tmp_db))
        src_conn.backup(dst_conn)
        return
    except sqlite3.Error:
        pass
    finally:
        if dst_conn is not None:
            try:
                dst_conn.close()
            except Exception:
                pass
        if src_conn is not None:
            try:
                src_conn.close()
            except Exception:
                pass
    # Fallback: copy .db and -wal only (never -shm, which can corrupt when copied mid-write).
    if tmp_db.is_file():
        try:
            tmp_db.unlink()
        except OSError:
            pass
    for suffix in ("", "-wal"):
        src = db_src.parent / f"{db_src.name}{suffix}"
        if src.is_file():
            shutil.copy2(src, tmp_db.parent / src.name)


def harvest_raid_review(spt_root: Path, logs_dir: Path) -> dict[str, Any]:
    """WAL-safe snapshot of RaidReview SQLite database and export latest raid rows."""
    candidates = (
        Path(spt_root) / "SPT_Runtime" / "user" / "mods" / "RaidReview" / "data" / "raid_review_mod.db",
        Path(spt_root) / "SPT" / "user" / "mods" / "RaidReview" / "data" / "raid_review_mod.db",
    )
    db_src = next((p for p in candidates if p.is_file()), candidates[0])
    if not db_src.is_file():
        return {"found": False, "source": str(db_src)}

    exported: dict[str, Any] = {
        "source": str(db_src),
        "latest_raid": None,
        "tables": {},
    }

    with tempfile.TemporaryDirectory(prefix="odt_rr_") as tmp:
        tmp_dir = Path(tmp)
        tmp_db = tmp_dir / "raid_review_mod.db"
        _snapshot_sqlite_db(db_src, tmp_db)

        conn = sqlite3.connect(str(tmp_db))
        conn.row_factory = sqlite3.Row
        try:
            cur = conn.cursor()
            existing_tables = {
                row[0].lower(): row[0]
                for row in cur.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()
            }

            raid_table = existing_tables.get("raid") or existing_tables.get("raids")
            latest_raid_id = None
            if raid_table:
                cols = [r[1] for r in cur.execute(f'PRAGMA table_info("{raid_table}")').fetchall()]
                order_col = next(
                    (c for c in ("id", "createdAt", "created_at", "timestamp", "time") if c in cols),
                    "rowid",
                )
                row = cur.execute(f'SELECT * FROM "{raid_table}" ORDER BY "{order_col}" DESC LIMIT 1').fetchone()
                if row is not None:
                    raid_dict = dict(row)
                    exported["latest_raid"] = raid_dict
                    for id_key in ("raidId", "raid_id", "id"):
                        if id_key in raid_dict and raid_dict[id_key] is not None:
                            latest_raid_id = raid_dict[id_key]
                            break

            wanted_tables = (
                "orbit_bot_objective",
                "player_status",
                "player",
                "kills",
                "airdrop_flight",
                "airdrop_landing",
                "bot_objective",
            )
            for wanted in wanted_tables:
                actual = existing_tables.get(wanted)
                if not actual:
                    continue
                cols = [r[1] for r in cur.execute(f'PRAGMA table_info("{actual}")').fetchall()]
                fk_col = next((c for c in ("raidId", "raid_id") if c in cols), None)
                tbl_order = '"id"' if "id" in cols else "rowid"
                if fk_col and latest_raid_id is not None:
                    rows = cur.execute(
                        f'SELECT * FROM "{actual}" WHERE "{fk_col}" = ? ORDER BY {tbl_order} DESC LIMIT 500',
                        (latest_raid_id,),
                    ).fetchall()
                else:
                    rows = cur.execute(
                        f'SELECT * FROM "{actual}" ORDER BY {tbl_order} DESC LIMIT 500'
                    ).fetchall()
                exported["tables"][wanted] = [dict(r) for r in rows]
        except sqlite3.Error as exc:
            exported["error"] = str(exc)
        finally:
            conn.close()

    dst = Path(logs_dir) / "raid_review.json"
    dst.write_text(json.dumps(exported, indent=2, default=str), encoding="utf-8")
    return {
        "found": True,
        "output": dst.name,
        "has_latest_raid": exported["latest_raid"] is not None,
        "table_counts": {k: len(v) for k, v in exported["tables"].items()},
        "error": exported.get("error"),
    }


def _harvest_modprofiler(spt_root: Path, logs_dir: Path) -> dict[str, Any]:
    exports_dir = spt_root / "BepInEx" / "plugins" / "maschine-ModProfiler" / "exports"
    if not exports_dir.is_dir():
        return {"found": False, "source": str(exports_dir)}

    metas = sorted(exports_dir.rglob("*.meta.json"), key=lambda p: p.stat().st_mtime, reverse=True)
    if not metas:
        return {"found": False, "source": str(exports_dir)}

    latest_meta = metas[0]
    age_sec = max(0.0, datetime.now().timestamp() - latest_meta.stat().st_mtime)
    csv_candidate = latest_meta.with_name(latest_meta.name.replace(".meta.json", ".csv"))

    info: dict[str, Any] = {
        "found": True,
        "meta_path": str(latest_meta),
        "csv_path": str(csv_candidate) if csv_candidate.is_file() else None,
        "age_minutes": round(age_sec / 60.0, 1),
        "copied": False,
    }

    try:
        meta_obj = json.loads(latest_meta.read_text(encoding="utf-8-sig"))
        meas = meta_obj.get("measurement") if isinstance(meta_obj.get("measurement"), dict) else {}
        meta_summary: dict[str, Any] = {}
        for k in ("avg_fps", "frames", "gc_collections_since_reset", "alloc_mb_s", "overhead_floor_us_per_call"):
            if k in meas:
                meta_summary[k] = meas[k]
            elif k in meta_obj:
                meta_summary[k] = meta_obj[k]
        for k in ("fps", "total_frames", "gc_count"):
            if k in meta_obj and k not in meta_summary:
                meta_summary[k] = meta_obj[k]
        spikes = meta_obj.get("spikes")
        meta_summary["spike_count"] = len(spikes) if isinstance(spikes, list) else 0
        info["meta_summary"] = meta_summary
        # Copy metadata (and small recent CSV if modified within the last 6 hours).
        if age_sec <= 6 * 3600:
            shutil.copy2(latest_meta, logs_dir / latest_meta.name)
            info["copied"] = True
            if csv_candidate.is_file() and csv_candidate.stat().st_size <= 10 * 1024 * 1024:
                shutil.copy2(csv_candidate, logs_dir / csv_candidate.name)
    except Exception as exc:
        info["warning"] = f"Failed reading ModProfiler meta: {exc}"

    (logs_dir / "modprofiler_summary.json").write_text(json.dumps(info, indent=2), encoding="utf-8")
    return info
