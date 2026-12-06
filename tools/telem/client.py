"""Stdlib HTTP/JSON client for ODT-Telemetry's loopback control plane (127.0.0.1:7777)."""

from __future__ import annotations

import json
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, Iterable

from . import DEFAULT_HOST, DEFAULT_PORT


class TelemetryClientError(RuntimeError):
    """Raised when the in-game control plane is unreachable or returns an error envelope."""

    def __init__(
        self,
        message: str,
        *,
        status_code: int | None = None,
        payload: Any = None,
        unreachable: bool = False,
    ) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.payload = payload
        self.unreachable = unreachable


class TelemetryClient:
    """Thin stdlib client matching LoopbackServer.cs routes and JSON envelope."""

    def __init__(
        self,
        host: str = DEFAULT_HOST,
        port: int = DEFAULT_PORT,
        timeout: float = 30.0,
    ) -> None:
        self.host = host
        self.port = int(port)
        self.timeout = float(timeout)
        self.base_url = f"http://{self.host}:{self.port}"
        self.last_qpc_ticks: int | None = None
        self.last_qpc_freq: int | None = None
        # Bypass system/environment HTTP proxies for local loopback requests.
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def _request_envelope(
        self,
        method: str,
        path: str,
        *,
        params: dict[str, Any] | None = None,
        body: Any = None,
        timeout: float | None = None,
    ) -> dict[str, Any]:
        url = f"{self.base_url}{path}"
        if params:
            clean = {str(k): "" if v is None else str(v) for k, v in params.items()}
            url = f"{url}?{urllib.parse.urlencode(clean)}"

        data_bytes: bytes | None = None
        headers = {"Accept": "application/json"}
        if method.upper() == "POST":
            payload_obj = {} if body is None else body
            data_bytes = json.dumps(payload_obj).encode("utf-8")
            headers["Content-Type"] = "application/json; charset=utf-8"

        req = urllib.request.Request(url, data=data_bytes, headers=headers, method=method.upper())
        eff_timeout = self.timeout if timeout is None else float(timeout)

        try:
            with self._opener.open(req, timeout=eff_timeout) as resp:
                raw = resp.read().decode("utf-8", errors="replace")
                status_code = getattr(resp, "status", 200)
        except urllib.error.HTTPError as exc:
            try:
                raw = exc.read().decode("utf-8", errors="replace") if exc.fp else ""
            finally:
                try:
                    exc.close()
                except Exception:
                    pass
            parsed = _try_json(raw)
            err_msg = _extract_error(parsed) or f"HTTP {exc.code} on {method} {path}"
            raise TelemetryClientError(
                err_msg,
                status_code=exc.code,
                payload=parsed,
                unreachable=False,
            ) from exc
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            raise TelemetryClientError(
                f"Cannot reach ODT-Telemetry at {self.base_url}{path} "
                f"(ensure the game is running and 'Control Plane -> Enable HTTP Control Plane' is enabled in BepInEx F12): {exc}",
                unreachable=True,
            ) from exc

        parsed = _try_json(raw)
        if not isinstance(parsed, dict):
            raise TelemetryClientError(
                f"Invalid JSON response from {method} {path}: {raw[:200]}",
                status_code=status_code,
                payload=raw,
            )

        if isinstance(parsed.get("qpc_ticks"), int):
            self.last_qpc_ticks = parsed["qpc_ticks"]
        if isinstance(parsed.get("qpc_freq"), int) and parsed["qpc_freq"] > 0:
            self.last_qpc_freq = parsed["qpc_freq"]

        if parsed.get("ok") is False:
            err_msg = _extract_error(parsed) or f"Request failed on {method} {path}"
            raise TelemetryClientError(err_msg, status_code=status_code, payload=parsed)

        return parsed

    def _request_data(
        self,
        method: str,
        path: str,
        *,
        params: dict[str, Any] | None = None,
        body: Any = None,
        timeout: float | None = None,
    ) -> Any:
        env = self._request_envelope(method, path, params=params, body=body, timeout=timeout)
        return env.get("data")

    def is_reachable(self, timeout: float = 1.5) -> bool:
        try:
            self._request_envelope("GET", "/status", timeout=timeout)
            return True
        except TelemetryClientError:
            return False

    def get_status(self, *, timeout: float | None = None) -> dict[str, Any]:
        data = self._request_data("GET", "/status", timeout=timeout)
        return data if isinstance(data, dict) else {"value": data}

    def get_status_envelope(self) -> dict[str, Any]:
        return self._request_envelope("GET", "/status")

    def get_capabilities(self) -> dict[str, Any]:
        data = self._request_data("GET", "/capabilities")
        return data if isinstance(data, dict) else {"value": data}

    def get_snapshot(self, domain: str, params: dict[str, Any] | None = None) -> Any:
        dom = urllib.parse.quote(domain.strip("/"), safe="")
        return self._request_data("GET", f"/snapshot/{dom}", params=params, timeout=max(self.timeout, 35.0))

    def post_action(self, domain: str, verb: str, body: dict[str, Any] | None = None) -> Any:
        dom = urllib.parse.quote(domain.strip("/"), safe="")
        vrb = urllib.parse.quote(verb.strip("/"), safe="")
        return self._request_data("POST", f"/action/{dom}/{vrb}", body=body or {}, timeout=max(self.timeout, 35.0))

    def capture_start(self, tag: str = "capture", enable_player_loop: bool = True) -> dict[str, Any]:
        data = self._request_data(
            "POST",
            "/capture/start",
            body={"tag": tag, "enable_player_loop": bool(enable_player_loop)},
        )
        return _normalize_capture_handle(data)

    def capture_stop(self) -> dict[str, Any]:
        data = self._request_data("POST", "/capture/stop", body={})
        return _normalize_capture_handle(data)

    def capture_flush(
        self,
        seconds: float = 60.0,
        tag: str = "replay",
        *,
        include_diagnostics: bool | None = None,
        include_logs: bool | None = None,
        archive_zip: bool | None = None,
    ) -> dict[str, Any]:
        body: dict[str, Any] = {"seconds": float(seconds), "tag": tag}
        if include_diagnostics is not None:
            body["include_diagnostics"] = bool(include_diagnostics)
        if include_logs is not None:
            body["include_logs"] = bool(include_logs)
        if archive_zip is not None:
            body["archive_zip"] = bool(archive_zip)
        data = self._request_data(
            "POST",
            "/capture/flush",
            body=body,
            timeout=max(self.timeout, 35.0),
        )
        return _normalize_capture_handle(data)

    def bench_run(
        self,
        spec_or_preset: str | Path | dict[str, Any],
        *,
        tag: str | None = None,
    ) -> dict[str, Any]:
        body = _resolve_spec_body(spec_or_preset, kind="benchmark", append_json_ext=True)
        if tag is not None and str(tag).strip():
            body["tag"] = str(tag).strip()
        data = self._request_data("POST", "/bench/run", body=body)
        return data if isinstance(data, dict) else {"value": data}

    def bench_status(self) -> dict[str, Any]:
        data = self._request_data("GET", "/bench/status")
        return data if isinstance(data, dict) else {"running": False}

    def bench_abort(self, reason: str = "cli_abort") -> dict[str, Any]:
        data = self._request_data("POST", "/bench/abort", body={"reason": reason})
        return data if isinstance(data, dict) else {"value": data}

    def probe_run(
        self,
        preset_or_spec: str | Path | dict[str, Any],
        *,
        duration_sec: float | None = None,
        capture_callers: bool | None = None,
        save_dir: str | Path | None = None,
    ) -> dict[str, Any]:
        body = dict(_resolve_spec_body(preset_or_spec, kind="probe", append_json_ext=False))

        if duration_sec is not None:
            body["duration_sec"] = float(duration_sec)
        if capture_callers is not None:
            body["capture_callers"] = bool(capture_callers)
        if save_dir is not None:
            body["save_dir"] = str(save_dir)

        data = self._request_data("POST", "/probe/run", body=body)
        return data if isinstance(data, dict) else {"value": data}

    def probe_status(self) -> dict[str, Any]:
        data = self._request_data("GET", "/probe/status")
        return data if isinstance(data, dict) else {"running": False}

    def jit_resolve(
        self,
        addresses: Iterable[str],
        *,
        signature: bool = False,
        chunk_size: int = 2000,
    ) -> dict[str, Any]:
        """Resolve raw Mono JIT hex addresses via live /jit/resolve in safe batches."""
        seen: set[str] = set()
        unique: list[str] = []
        for raw in addresses:
            if not raw:
                continue
            key = str(raw).strip()
            if not key:
                continue
            low = key.lower()
            if low in seen:
                continue
            seen.add(low)
            unique.append(key)

        merged: dict[str, str] = {}
        total_requested = 0
        total_found = 0
        step = max(1, int(chunk_size))

        for i in range(0, len(unique), step):
            chunk = unique[i : i + step]
            data = self._request_data(
                "POST",
                "/jit/resolve",
                body={"addresses": chunk, "signature": bool(signature)},
                timeout=max(self.timeout, 35.0),
            )
            if not isinstance(data, dict):
                continue
            total_requested += int(data.get("Requested", data.get("requested", len(chunk))))
            total_found += int(data.get("Found", data.get("found", 0)))
            resolved_map = data.get("Resolved", data.get("resolved")) or {}
            if isinstance(resolved_map, dict):
                for k, v in resolved_map.items():
                    if isinstance(v, str):
                        merged[str(k)] = v

        return {
            "requested": total_requested,
            "found": total_found,
            "resolved": merged,
        }

    def etw_marker(
        self,
        kind: str,
        detail: str = "",
        phase_idx: int | None = None,
        is_settle: bool | None = None,
    ) -> dict[str, Any]:
        body: dict[str, Any] = {"kind": kind, "detail": detail}
        if phase_idx is not None:
            body["phase_idx"] = int(phase_idx)
        if is_settle is not None:
            body["is_settle"] = bool(is_settle)
        data = self._request_data("POST", "/etw/marker", body=body)
        return data if isinstance(data, dict) else {"emitted": True}

    def alloc_run(
        self,
        *,
        duration_sec: float = 5.0,
        sample_stride_bytes: int = 4096,
        large_alloc_bytes: int = 1024,
        capture_stacks: bool = True,
        top_types: int = 40,
        top_stacks: int = 50,
        gc_after: bool = False,
        save_dir: str | None = None,
    ) -> dict[str, Any]:
        body: dict[str, Any] = {
            "duration_sec": float(duration_sec),
            "sample_stride_bytes": int(sample_stride_bytes),
            "large_alloc_bytes": int(large_alloc_bytes),
            "capture_stacks": bool(capture_stacks),
            "top_types": int(top_types),
            "top_stacks": int(top_stacks),
            "gc_after": bool(gc_after),
        }
        if save_dir:
            body["save_dir"] = str(save_dir)
        data = self._request_data("POST", "/alloc/run", body=body, timeout=max(self.timeout, 30.0))
        return data if isinstance(data, dict) else {"started": True}

    def alloc_status(self) -> dict[str, Any]:
        data = self._request_data("GET", "/alloc/status", timeout=max(self.timeout, 30.0))
        return data if isinstance(data, dict) else {"running": False}

    def alloc_stop(self) -> dict[str, Any]:
        data = self._request_data("POST", "/alloc/stop", body={}, timeout=max(self.timeout, 30.0))
        return data if isinstance(data, dict) else {"stopped": True}


def _looks_like_local_path(value: str) -> bool:
    s = value.strip()
    if not s:
        return False
    if "/" in s or "\\" in s or s.startswith(".") or s.startswith("~"):
        return True
    if len(s) >= 2 and s[1] == ":" and s[0].isalpha():
        return True
    return False


def _resolve_spec_body(
    spec_or_preset: str | Path | dict[str, Any],
    *,
    kind: str,
    append_json_ext: bool,
) -> dict[str, Any]:
    """Resolve dict, inline JSON, local file path, or preset name cleanly without swallowing missing paths."""
    if isinstance(spec_or_preset, dict):
        return dict(spec_or_preset)
    if isinstance(spec_or_preset, Path):
        if not spec_or_preset.is_file():
            raise FileNotFoundError(f"Local {kind} spec file not found: {spec_or_preset}")
        parsed = json.loads(spec_or_preset.read_text(encoding="utf-8-sig"))
        if not isinstance(parsed, dict):
            raise ValueError(f"{kind} spec file must contain a JSON object: {spec_or_preset}")
        return parsed

    raw = str(spec_or_preset).strip()
    if not raw:
        raise ValueError(f"{kind} preset or spec path cannot be empty.")
    if raw.startswith("{"):
        parsed = json.loads(raw)
        if not isinstance(parsed, dict):
            raise ValueError(f"Inline {kind} JSON must be an object.")
        return parsed

    p = Path(raw)
    if p.is_file():
        parsed = json.loads(p.read_text(encoding="utf-8-sig"))
        if not isinstance(parsed, dict):
            raise ValueError(f"{kind} spec file must contain a JSON object: {raw}")
        return parsed
    if _looks_like_local_path(raw):
        raise FileNotFoundError(f"Local {kind} spec file not found: {raw}")

    preset_name = raw
    if append_json_ext and not preset_name.lower().endswith(".json"):
        preset_name = f"{preset_name}.json"
    return {"preset": preset_name}


def _try_json(raw: str) -> Any:
    try:
        return json.loads(raw)
    except Exception:
        return None


def _extract_error(parsed: Any) -> str | None:
    if not isinstance(parsed, dict):
        return None
    err = parsed.get("error")
    if isinstance(err, dict):
        msg = err.get("error") or err.get("message")
        exc = err.get("exception")
        if msg and exc:
            return f"{exc}: {msg}"
        if msg:
            return str(msg)
    elif isinstance(err, str) and err:
        return err
    return None


def _normalize_capture_handle(data: Any) -> dict[str, Any]:
    """Expose both original PascalCase CaptureHandle keys and snake_case aliases."""
    if not isinstance(data, dict):
        return {}
    out = dict(data)
    aliases = {
        "id": ("Id", "id"),
        "directory": ("Directory", "directory", "capture_dir"),
        "tag": ("Tag", "tag"),
        "start_qpc": ("StartQpc", "start_qpc"),
        "stop_qpc": ("StopQpc", "stop_qpc"),
        "frame_count": ("FrameCount", "frame_count", "frames"),
        "frames_csv_path": ("FramesCsvPath", "frames_csv_path"),
        "events_jsonl_path": ("EventsJsonlPath", "events_jsonl_path"),
        "manifest_path": ("ManifestPath", "manifest_path"),
        "snapshots_dir": ("SnapshotsDir", "snapshots_dir"),
        "logs_dir": ("LogsDir", "logs_dir"),
        "archive_path": ("ArchivePath", "archive_path"),
        "archive_bytes": ("ArchiveBytes", "archive_bytes"),
        "diagnostics_included": ("DiagnosticsIncluded", "diagnostics_included"),
        "logs_included": ("LogsIncluded", "logs_included"),
        "archive_included": ("ArchiveIncluded", "archive_included"),
    }
    for snake, candidates in aliases.items():
        if snake not in out:
            for c in candidates:
                if c in out:
                    out[snake] = out[c]
                    break
    return out
