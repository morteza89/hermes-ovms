from __future__ import annotations

import json
import atexit
import os
import socket
import subprocess
import threading
import time
from pathlib import Path


HOST = "127.0.0.1"
REST_PORT = 18082
GRPC_PORT = 18083
BASE_URL = f"http://{HOST}:{REST_PORT}/v1"
_gate = threading.RLock()
_owned = None


def ovms_root() -> Path:
    configured = os.environ.get("HERMES_OVMS_ROOT")
    if configured:
        return Path(configured).expanduser()
    home = os.environ.get("HERMES_HOME")
    if home:
        root = Path(home).resolve().parent
        return root / "ovms-deployment-v1"
    return Path.home() / "AppData" / "Local" / "HermesOvms-DeveloperPreview-2026.5.0-v1" / "ovms-deployment-v1"


def ovms_executable() -> Path:
    return ovms_root() / "ovms" / "ovms.exe"


def ovms_llm_config() -> Path:
    additional_config = ovms_root().parent / "ovms-models" / "llm.json"
    if additional_config.is_file():
        return additional_config
    return ovms_root() / "llm.json"


def ovms_is_ready(timeout=1.0) -> bool:
    return bool(_ready_aliases(timeout))


def _ready_aliases(timeout):
    try:
        expected = current_aliases_from_config()
        if not expected or _owned is None or not _owned.valid():
            return ()
        with owned_http_client(timeout) as client:
            response = client.get(BASE_URL + "/models")
            if response.status_code != 200 or len(response.content) > 1024 * 1024:
                return ()
            payload = response.json()
        items = payload.get("data", []) if isinstance(payload, dict) else []
        aliases = tuple(dict.fromkeys(item["id"] for item in items
                                     if isinstance(item, dict) and isinstance(item.get("id"), str) and item["id"]))
        return aliases if set(expected).issubset(aliases) and _owned.valid() else ()
    except Exception:
        return ()


def ensure_llm_started(timeout_seconds=120) -> bool:
    global _owned
    from .native import OwnedProcess, fingerprint, launch_lock

    with _gate:
        try:
            with launch_lock(ovms_root(), timeout_seconds):
                if _owned is not None:
                    if ovms_is_ready():
                        return True
                    if not _owned.valid():
                        stop_owned()
                    return False
                executable = ovms_executable()
                config = ovms_llm_config()
                if not executable.is_file() or not config.is_file() or not current_aliases_from_config():
                    return False
                # Never adopt or stop an existing listener, even if its aliases look correct.
                for port in (REST_PORT, GRPC_PORT):
                    with socket.socket() as probe:
                        probe.settimeout(0.25)
                        if probe.connect_ex((HOST, port)) == 0:
                            return False
                generation = fingerprint(executable, config)
                creation_flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
                process = subprocess.Popen(
                    [
                        str(executable),
                        "--config_path", str(config),
                        "--rest_bind_address", HOST,
                        "--rest_port", str(REST_PORT),
                        "--grpc_bind_address", HOST,
                        "--port", str(GRPC_PORT),
                        *(["--idle_unload_timeout_seconds", "60"] if config != ovms_root() / "llm.json" else []),
                    ],
                    cwd=str(executable.parent),
                    creationflags=creation_flags,
                    env={**os.environ, "PYTHONDONTWRITEBYTECODE": "1"},
                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                )
                try:
                    _owned = OwnedProcess(process, executable, config, generation)
                    deadline = time.monotonic() + timeout_seconds
                    while time.monotonic() < deadline and process.poll() is None:
                        if ovms_is_ready():
                            return True
                        time.sleep(0.25)
                finally:
                    if _owned is None:
                        _stop_process(process)
                stop_owned()
        except (OSError, ValueError):
            stop_owned()
        return False


def _stop_process(process):
    if process.poll() is None:
        process.terminate()  # Popen retains this child's Windows process handle, not a rediscovered PID.
        process.wait(timeout=5)


def stop_owned():
    global _owned
    with _gate:
        owner, _owned = _owned, None
        if owner is not None:
            try:
                _stop_process(owner.process)
            finally:
                owner.close()


def owned_http_client(timeout=120):
    from .native import http_client
    with _gate:
        if _owned is None or not _owned.valid():
            raise RuntimeError("Native OVMS process is not owned by this worker.")
        return http_client(_owned, REST_PORT, timeout)


def model_aliases(timeout=3.0) -> tuple[str, ...]:
    with _gate:
        return _ready_aliases(timeout) if ensure_llm_started(timeout_seconds=timeout) else ()


atexit.register(stop_owned)


def current_aliases_from_config() -> tuple[str, ...]:
    config = ovms_llm_config()
    try:
        payload = json.loads(config.read_text(encoding="utf-8"))
    except Exception:
        return ()

    aliases = []
    for item in payload.get("mediapipe_config_list", []):
        name = item.get("name") if isinstance(item, dict) else None
        if isinstance(name, str) and name and name not in aliases:
            aliases.append(name)
    for item in payload.get("model_config_list", []):
        config = item.get("config") if isinstance(item, dict) else None
        name = config.get("name") if isinstance(config, dict) else None
        if isinstance(name, str) and name and name not in aliases:
            aliases.append(name)
    return tuple(aliases)
