"""Windows process and connected-socket ownership for the native provider."""

import ctypes
import hashlib
import os
import socket
import struct
import httpcore
import httpx
from contextlib import contextmanager
from types import SimpleNamespace

from .manager import _Kernel


def fingerprint(executable, config):
    def digest(path):
        with path.open("rb") as stream:
            return hashlib.file_digest(stream, "sha256").hexdigest()
    return (str(executable.resolve()), digest(executable), str(config.resolve()), digest(config))


@contextmanager
def launch_lock(root, timeout):
    if os.name != "nt":
        raise OSError("Native OVMS ownership requires Windows.")
    from ctypes import wintypes
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.CreateMutexW.argtypes = (ctypes.c_void_p, wintypes.BOOL, wintypes.LPCWSTR)
    api.CreateMutexW.restype = wintypes.HANDLE
    api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    api.WaitForSingleObject.restype = wintypes.DWORD
    api.ReleaseMutex.argtypes = (wintypes.HANDLE,)
    api.CloseHandle.argtypes = (wintypes.HANDLE,)
    key = hashlib.sha256(os.path.normcase(str(root.resolve())).encode()).hexdigest()
    handle = api.CreateMutexW(None, False, "Local\\HermesOvmsNative-" + key)
    acquired = False
    try:
        if not handle or api.WaitForSingleObject(handle, max(0, int(timeout * 1000))) not in (0, 128):
            raise OSError("Another native OVMS launch is busy.")
        acquired = True
        yield
    finally:
        if acquired:
            api.ReleaseMutex(handle)
        if handle:
            api.CloseHandle(handle)


def connection_pid(peer):
    """Resolve the server half of this exact established IPv4 connection."""
    from ctypes import wintypes
    api = ctypes.WinDLL("iphlpapi", use_last_error=True).GetExtendedTcpTable
    api.argtypes = (ctypes.c_void_p, ctypes.POINTER(wintypes.ULONG),
                    wintypes.BOOL, wintypes.ULONG, ctypes.c_int, wintypes.ULONG)
    api.restype = wintypes.ULONG
    size = wintypes.ULONG()
    if api(None, ctypes.byref(size), False, socket.AF_INET, 5, 0) != 122:
        raise OSError("TCP ownership unavailable.")
    for _ in range(3):
        if size.value > 16 * 1024 * 1024:
            raise OSError("TCP ownership table too large.")
        data = ctypes.create_string_buffer(size.value)
        result = api(data, ctypes.byref(size), False, socket.AF_INET, 5, 0)
        if result == 122:
            continue
        if result:
            raise OSError("TCP ownership unavailable.")
        local, remote = peer.getsockname(), peer.getpeername()
        count = struct.unpack_from("=I", data)[0]
        owners = set()
        for index in range(count):
            state, address, port, other, other_port, pid = struct.unpack_from("=6I", data, 4 + index * 24)
            endpoint = (socket.inet_ntoa(struct.pack("=I", address)), socket.ntohs(port & 0xffff))
            client = (socket.inet_ntoa(struct.pack("=I", other)), socket.ntohs(other_port & 0xffff))
            if state == 5 and endpoint == remote and client == local:
                owners.add(pid)
        return owners.pop() if len(owners) == 1 else None
    raise OSError("TCP ownership changed during inspection.")


class OwnedProcess:
    def __init__(self, process, executable, config, generation):
        self.process, self.executable, self.config, self.generation = process, executable, config, generation
        self.api = _Kernel()
        self.handle = self.api.OpenProcess(0x101000, False, process.pid)
        self.created = None
        if not self.handle:
            raise OSError("Cannot hold native OVMS process.")
        try:
            self.created = self._identity()
            if not self.valid():
                raise OSError("Native OVMS generation changed.")
        except BaseException:
            self.close()
            raise

    def _identity(self):
        if not self.handle or self.api.WaitForSingleObject(self.handle, 0) != 258:
            raise OSError("Native OVMS exited.")
        times = [ctypes.c_ulonglong() for _ in range(4)]
        size = ctypes.c_ulong(32768)
        image = ctypes.create_unicode_buffer(size.value)
        if not self.api.GetProcessTimes(self.handle, *(ctypes.byref(value) for value in times)):
            raise OSError("Native process creation time unavailable.")
        if not self.api.QueryFullProcessImageNameW(self.handle, 0, image, ctypes.byref(size)):
            raise OSError("Native process image unavailable.")
        if os.path.normcase(image.value) != os.path.normcase(self.generation[0]):
            raise OSError("Unexpected native process image.")
        return times[0].value

    def valid(self):
        try:
            return (self.process.poll() is None and self._identity() == self.created
                    and fingerprint(self.executable, self.config) == self.generation)
        except (OSError, ValueError):
            return False

    def approve(self, peer, expected):
        return self.valid() and connection_pid(peer) == self.process.pid and self.valid()

    def close(self):
        if self.handle:
            self.api.CloseHandle(self.handle)
            self.handle = None


class NativeTransport(httpx.BaseTransport):
    def __init__(self, owner, port):
        self.owner, self.port = owner, port
        self._dependents = []
        self._http = None
        if owner is None:
            return
        from .transport import OneShotBackend

        class Backend(httpcore.NetworkBackend):
            def connect_tcp(self, host, port, timeout=None, local_address=None, socket_options=None):
                return OneShotBackend(owner, SimpleNamespace(port=expected_port)).connect_tcp(
                    host, port, timeout, local_address, socket_options)

            def connect_unix_socket(self, *args, **kwargs):
                raise httpcore.ConnectError("Unix sockets are not supported.")

        expected_port = port
        self._http = httpx.HTTPTransport(retries=0, trust_env=False)
        self._http._pool.close()
        self._http._pool = httpcore.ConnectionPool(network_backend=Backend(), max_keepalive_connections=0, retries=0)

    def handle_request(self, request):
        if self._http is None or not self.owner.valid():
            raise httpx.ConnectError("OVMS LLM runtime ownership is unavailable.", request=request)
        return self._http.handle_request(request)

    def close(self):
        dependents, self._dependents = self._dependents, []
        for client in dependents:
            client.close()
        if self._http is not None:
            self._http.close()


def http_client(owner, port, timeout):
    return httpx.Client(transport=NativeTransport(owner, port), timeout=timeout, trust_env=False, follow_redirects=False)
