"""One lazy OVMS child per Hermes process. No discovery of existing listeners."""

import atexit
from collections import deque
import logging
import os
from pathlib import Path
import socket
import subprocess
import threading
import time

import httpcore
import httpx
import psutil
from concurrent_log_handler import ConcurrentRotatingFileHandler
from openai import APIConnectionError, OpenAI


HOST = "127.0.0.1"


class Diagnostics:
    """Record only fixed diagnostic categories, never native output or request bodies."""

    def __init__(self, config):
        home = Path(os.environ.get("HERMES_HOME") or
                    Path(os.environ["LOCALAPPDATA"]) / "Hermes-Intel-Unofficial" / "home")
        kind = "whisper" if config.name == "whisper.json" else "llm"
        self.path = home / "logs" / f"intel-ovms-{kind}.log"
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.logger = logging.Logger(f"intel-ovms-{kind}")
        self.handler = ConcurrentRotatingFileHandler(self.path, maxBytes=16000, backupCount=1, encoding="utf-8")
        self.logger.addHandler(self.handler)
        self.lock = threading.Lock()
        self.tail = deque(maxlen=8)
        self.thread = None

    def record(self, message):
        with self.lock:
            self.tail.append(message)
            self.logger.warning(message)

    def drain(self, pipe):
        pending = b""
        try:
            while chunk := pipe.read1(4096):
                pending += chunk
                while b"\n" in pending or len(pending) >= 4096:
                    line, sep, rest = pending.partition(b"\n")
                    if not sep:
                        line, rest = pending[:4096], pending[4096:]
                    self.classify(line)
                    pending = rest
            self.classify(pending)
        finally:
            pipe.close()

    def classify(self, raw):
        text = raw.decode("utf-8", errors="replace").lower()
        for needles, message in (
            (("out of memory", "bad_alloc", "ze_result_error_out_of_device_memory"), "Native device/host memory exhausted; close GPU workloads or select Qwen 4B."),
            (("no supported devices", "failed to create gpu", "device not found", "ze_result_error"), "Native GPU initialization failed; check Intel GPU availability and driver."),
            (("failed to open", "no such file", "cannot open", "file not found"), "Native model/runtime file could not be opened; rerun the installer to verify assets."),
            (("error", "exception", "failed"), "Native runtime reported an error; verify assets and the Intel GPU driver."),
        ):
            if any(needle in text for needle in needles):
                if not self.tail or self.tail[-1] != message:
                    self.record(message)
                break

    def attach(self, child):
        self.record("Starting owned native OVMS child.")
        self.thread = threading.Thread(target=self.drain, args=(child.stdout,), daemon=True)
        self.thread.start()

    def close(self):
        if self.thread:
            self.thread.join(timeout=2)
        self.handler.close()

    def hint(self):
        with self.lock:
            return f"{' '.join(self.tail)} Sanitized native diagnostics: {self.path}"


def transcription_error(exc, worker):
    if worker.last_error:
        return f"Local OVMS Whisper failed: {worker.last_error}"
    status = getattr(exc, "status_code", None)
    if isinstance(status, int):
        detail = f"HTTP {status}; check audio format, model assets and Intel GPU memory."
    elif isinstance(exc, OSError):
        detail = "Could not read the recording or start OVMS; check file access and installed assets."
    else:
        detail = "Transcription request failed; check installed assets, Intel GPU driver and retry."
    logs = worker.diagnostics.hint() if worker.diagnostics else "Native log is created when OVMS starts."
    return f"Local OVMS Whisper failed: {detail} {logs}"


def _reserve_port():
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        listener.bind((HOST, 0))
        return listener
    except BaseException:
        listener.close()
        raise


def _launch(executable, config, rest, grpc):
    if not executable.is_file() or not config.is_file():
        raise RuntimeError(f"Provision {executable} and {config} before starting local inference.")
    allowed = {"SYSTEMROOT", "WINDIR", "TEMP", "TMP", "LOCALAPPDATA", "APPDATA", "USERPROFILE",
               "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "SYSTEMDRIVE", "PATH"}
    return subprocess.Popen(
        [str(executable), "--config_path", str(config), "--rest_bind_address", HOST,
         "--rest_port", str(rest), "--grpc_bind_address", HOST, "--port", str(grpc),
         "--idle_unload_timeout_seconds", "60"],
        cwd=executable.parent, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW,
        env={**{key: value for key, value in os.environ.items() if key.upper() in allowed},
             "PYTHONDONTWRITEBYTECODE": "1"},
    )


class Worker:
    def __init__(self):
        self.lock = threading.Lock()
        self.child = None
        self.port = None
        self.diagnostics = None
        self.last_error = None

    def _stop(self):
        if self.child is not None and self.child.poll() is None:
            self.child.terminate()
            self.child.wait(timeout=10)
        self.child = self.port = None
        if self.diagnostics:
            self.diagnostics.close()
            self.diagnostics = None

    def close(self):
        with self.lock:
            self._stop()

    def connect(self, executable, config, timeout):
        with self.lock:
            self.last_error = None
            starting = self.child is None or self.child.poll() is not None
            try:
                if starting:
                    self._stop()
                    self.diagnostics = Diagnostics(config)
                    if not executable.is_file() or not config.is_file():
                        self.diagnostics.record("Missing native executable or model catalog; rerun Install Hermes.cmd.")
                    with _reserve_port() as rest, _reserve_port() as grpc:
                        self.port = rest.getsockname()[1]
                        grpc_port = grpc.getsockname()[1]
                    self.child = _launch(executable, config, self.port, grpc_port)
                    if self.child.stdout is not None:
                        self.diagnostics.attach(self.child)
                deadline = time.monotonic() + (120 if starting else (timeout or 5))
                owner = psutil.Process(self.child.pid)
                while self.child.poll() is None:
                    try:
                        stream = httpcore.SyncBackend().connect_tcp(HOST, self.port, timeout=1)
                    except (httpcore.ConnectError, httpcore.ConnectTimeout):
                        if time.monotonic() >= deadline:
                            raise httpcore.ConnectTimeout("OVMS did not open its REST endpoint in time.")
                        time.sleep(0.1)
                        continue
                    try:
                        peer = stream.get_extra_info("socket")
                        local, remote = peer.getsockname(), peer.getpeername()
                        admission_deadline = min(deadline, time.monotonic() + 2)
                        while time.monotonic() < admission_deadline and self.child.poll() is None:
                            rows = owner.net_connections(kind="tcp4")
                            if any(row.laddr == remote and row.raddr == local and row.status == psutil.CONN_ESTABLISHED
                                   for row in rows) and self.child.poll() is None:
                                return stream
                            if not any(row.laddr == remote and row.status == psutil.CONN_LISTEN for row in rows):
                                break
                            time.sleep(0.01)
                        raise httpcore.ConnectError("Connected socket is not owned by the launched OVMS child.")
                    except BaseException:
                        stream.close()
                        raise
                raise httpcore.ConnectError(f"OVMS exited before serving requests (exit {self.child.returncode}).")
            except Exception as exc:
                if self.diagnostics:
                    if self.child is not None and self.child.poll() is not None and self.diagnostics.thread:
                        self.diagnostics.thread.join(timeout=2)
                    code = self.child.poll() if self.child is not None else None
                    detail = f"OVMS startup/connection failed (exit {code})." if code is not None else "OVMS startup/socket ownership or readiness check failed."
                    self.diagnostics.record(detail)
                    self.last_error = f"{detail} Verify installed assets and Intel GPU driver. {self.diagnostics.hint()}"
                else:
                    self.last_error = "OVMS startup/socket ownership check failed; check installed assets and private home/logs permissions."
                if starting:
                    self._stop()
                raise httpcore.ConnectError(self.last_error) from exc
            except BaseException:
                if starting:
                    self._stop()
                raise


_worker = Worker()
atexit.register(_worker.close)


class OwnedBackend(httpcore.NetworkBackend):
    def __init__(self, executable, config, worker=_worker):
        self.executable, self.config = executable, config
        self.worker = worker

    def connect_tcp(self, host, port, timeout=None, **kwargs):
        if (host, port) != (HOST, 1):
            raise httpcore.ConnectError("Unexpected OVMS destination.")
        return self.worker.connect(self.executable, self.config, timeout)


class LocalTransport(httpx.HTTPTransport):
    def handle_request(self, request):
        for header in list(request.headers):
            if header not in {"host", "accept", "content-type", "content-length", "transfer-encoding"}:
                del request.headers[header]
        return super().handle_request(request)


class LocalOpenAI(OpenAI):
    def __init__(self, *, worker=_worker, **kwargs):
        self._worker = worker
        super().__init__(**kwargs)

    def copy(self, **kwargs):
        client = super().copy(**kwargs)
        client._worker = self._worker
        return client

    with_options = copy

    def request(self, *args, **kwargs):
        try:
            return super().request(*args, **kwargs)
        except APIConnectionError as exc:
            message = self._worker.last_error
            if not message:
                message = "Local OVMS connection failed; check Intel GPU driver and retry."
                if self._worker.diagnostics:
                    message += " " + self._worker.diagnostics.hint()
            raise APIConnectionError(message=message, request=exc.request) from None


def make_client(executable, config, timeout, worker=_worker):
    transport = LocalTransport(trust_env=False)
    transport._pool._network_backend = OwnedBackend(executable, config, worker)
    return LocalOpenAI(worker=worker, api_key="ovms-local", base_url=f"http://{HOST}:1/v1", timeout=timeout,
                  max_retries=0, http_client=httpx.Client(transport=transport, trust_env=False,
                                                         follow_redirects=False))