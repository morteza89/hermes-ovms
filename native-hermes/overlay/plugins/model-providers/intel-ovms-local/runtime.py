"""One lazy OVMS child per Hermes process. No discovery of existing listeners."""

import atexit
import os
import socket
import subprocess
import threading
import time

import httpcore
import httpx
import psutil
from openai import OpenAI


HOST = "127.0.0.1"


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
        cwd=executable.parent, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW,
        env={key: value for key, value in os.environ.items() if key.upper() in allowed},
    )


class Worker:
    def __init__(self):
        self.lock = threading.Lock()
        self.child = None
        self.port = None

    def _stop(self):
        if self.child is not None and self.child.poll() is None:
            self.child.terminate()
            self.child.wait(timeout=10)
        self.child = self.port = None

    def close(self):
        with self.lock:
            self._stop()

    def connect(self, executable, config, timeout):
        with self.lock:
            starting = self.child is None or self.child.poll() is not None
            if starting:
                with _reserve_port() as rest, _reserve_port() as grpc:
                    self.port = rest.getsockname()[1]
                    grpc_port = grpc.getsockname()[1]
                self.child = _launch(executable, config, self.port, grpc_port)
            deadline = time.monotonic() + (120 if starting else (timeout or 5))
            try:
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


def make_client(executable, config, timeout, worker=_worker):
    transport = LocalTransport(trust_env=False)
    transport._pool._network_backend = OwnedBackend(executable, config, worker)
    return OpenAI(api_key="ovms-local", base_url=f"http://{HOST}:1/v1", timeout=timeout,
                  max_retries=0, http_client=httpx.Client(transport=transport, trust_env=False,
                                                         follow_redirects=False))