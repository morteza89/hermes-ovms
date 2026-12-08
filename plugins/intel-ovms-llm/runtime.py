from __future__ import annotations

import json
import os
import subprocess
import time
import urllib.request
from pathlib import Path


HOST = "127.0.0.1"
REST_PORT = 18082
GRPC_PORT = 18083
BASE_URL = f"http://{HOST}:{REST_PORT}/v1"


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
    try:
        with urllib.request.urlopen(BASE_URL + "/models", timeout=timeout) as response:
            return response.status == 200
    except Exception:
        return False


def ensure_llm_started(timeout_seconds=120) -> bool:
    if ovms_is_ready():
        return True

    executable = ovms_executable()
    config = ovms_llm_config()
    if not executable.is_file() or not config.is_file():
        return False

    creation_flags = 0
    if os.name == "nt":
        creation_flags = subprocess.CREATE_NO_WINDOW | subprocess.DETACHED_PROCESS

    try:
        subprocess.Popen(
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
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
    except Exception:
        return False

    deadline = time.monotonic() + timeout_seconds
    while time.monotonic() < deadline:
        if ovms_is_ready():
            return True
        time.sleep(0.25)
    return False


def model_aliases(timeout=3.0) -> tuple[str, ...]:
    if not ensure_llm_started(timeout_seconds=int(timeout)):
        return ()

    try:
        with urllib.request.urlopen(BASE_URL + "/models", timeout=timeout) as response:
            payload = json.loads(response.read().decode("utf-8"))
        items = payload.get("data", []) if isinstance(payload, dict) else []
        aliases = []
        for item in items:
            model_id = item.get("id") if isinstance(item, dict) else None
            if isinstance(model_id, str) and model_id and model_id not in aliases:
                aliases.append(model_id)
        return tuple(aliases)
    except Exception:
        return ()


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
