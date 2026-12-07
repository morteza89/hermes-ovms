"""Manager approval for the experimental OVMS LLM worker enrollment. Every failure is fail-closed."""
import ctypes
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import socket
import struct
import time
import uuid

RECORD = 'ovms-llm-worker-enrollment.json'
TAG = b'\x4c'
MAX_REPLY = 149
_FIELDS = frozenset({'version', 'service', 'worker', 'pid', 'created', 'image', 'sha256', 'instance'})
_SHA256 = re.compile(r'[0-9a-f]{64}')
_ALIAS = re.compile(r'[A-Za-z0-9][A-Za-z0-9._/-]{0,127}')


class Unapproved(Exception):
    def __init__(self):
        super().__init__('Unapproved manager exchange')


def require(condition):
    if not condition:
        raise Unapproved


@dataclass(frozen=True)
class ManagerPin:
    """Independently provisioned manager identity; never read from the enrollment record."""
    sha256: str
    image: str | None = None

    def __post_init__(self):
        if not isinstance(self.sha256, str) or not _SHA256.fullmatch(self.sha256):
            raise ValueError('Invalid manager pin.')
        if self.image is not None and (not isinstance(self.image, str) or not os.path.isabs(self.image)):
            raise ValueError('Invalid manager pin.')


@dataclass(frozen=True)
class Policy:
    worker: int
    pid: int
    created: int
    image: str
    sha256: str
    instance: uuid.UUID


@dataclass(frozen=True)
class Description:
    generation: bytes
    port: int
    model: str


def read_policy(home, pin, worker):
    try:
        with (Path(home) / RECORD).open('rb') as stream:
            raw = stream.read(4097)
    except FileNotFoundError:
        return None
    require(len(raw) <= 4096)
    try:
        data = json.loads(raw)
    except (ValueError, RecursionError):
        raise Unapproved from None
    require(isinstance(data, dict) and set(data) == _FIELDS)
    require(type(data['version']) is int and data['version'] == 1 and data['service'] == 'llm')
    require(all(type(data[key]) is int and data[key] > 0 for key in ('worker', 'pid', 'created')))
    require(data['worker'] == worker)
    require(isinstance(data['image'], str) and os.path.isabs(data['image']))
    require(isinstance(data['sha256'], str) and data['sha256'] == pin.sha256)
    if pin.image is not None:
        require(os.path.normcase(data['image']) == os.path.normcase(pin.image))
    require(isinstance(data['instance'], str))
    try:
        instance = uuid.UUID(hex=data['instance'])
    except ValueError:
        raise Unapproved from None
    require(instance.hex == data['instance'])
    return Policy(data['worker'], data['pid'], data['created'], data['image'], data['sha256'], instance)


def hello(instance):
    return b'\x01\x01' + instance.bytes_le + TAG


def connection(generation, source, step):
    return bytes((1, step)) + generation + struct.pack('<H', source) + TAG


def describe_reply(payload):
    require(isinstance(payload, bytes) and 21 < len(payload) <= MAX_REPLY)
    require(payload[:2] == b'\x01\x01' and payload[20] == len(payload) - 21)
    port = struct.unpack_from('<H', payload, 18)[0]
    require(port != 0)
    try:
        model = payload[21:].decode('ascii')
    except UnicodeDecodeError:
        raise Unapproved from None
    require(_ALIAS.fullmatch(model))
    return Description(payload[2:18], port, model)


class Manager:
    """Resolves and approves connections only for the enrollment of this exact Hermes worker process."""

    def __init__(self, pin, home, *, channel=None, worker=None):
        if not isinstance(pin, ManagerPin):
            raise TypeError('Independently provisioned ManagerPin required.')
        self.pin = pin
        self.home = Path(home)
        self.channel = channel if channel is not None else PipeChannel()
        self.worker = os.getpid() if worker is None else worker

    def policy(self):
        policy = read_policy(self.home, self.pin, self.worker)
        require(policy is not None)
        return policy

    def describe(self):
        policy = self.policy()
        with self.channel.open(policy) as request:
            return describe_reply(request(hello(policy.instance)))

    def approve(self, peer, expected):
        """True only when the manager approves this connected socket for the expected generation."""
        try:
            require(isinstance(expected, Description))
            require(peer.family == socket.AF_INET and peer.type == socket.SOCK_STREAM)
            require(peer.getpeername() == ('127.0.0.1', expected.port))
            local, source = peer.getsockname()
            require(local == '127.0.0.1' and source)
            policy = self.policy()
            with self.channel.open(policy) as request:
                require(describe_reply(request(hello(policy.instance))) == expected)
                return request(connection(expected.generation, source, 2)) == connection(expected.generation, source, 3)
        except Exception:
            return False


class PipeChannel:
    """Windows named-pipe client; manager identity is verified before any protocol byte is written."""

    def __init__(self, timeout=2.0):
        self.timeout = timeout

    @contextmanager
    def open(self, policy):
        api = _Kernel()
        deadline = time.monotonic() + self.timeout
        name = r'\\.\pipe\HermesOvms-' + policy.instance.hex
        while True:
            # SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION: the server cannot impersonate this worker.
            pipe = api.CreateFileW(name, 0xC0000000, 0, None, 3, 0x00110000, None)
            if pipe not in (None, api.INVALID):
                break
            require(ctypes.get_last_error() in (2, 231) and time.monotonic() < deadline)
            time.sleep(.01)
        process = None
        try:
            pid = ctypes.c_ulong()
            require(api.GetNamedPipeServerProcessId(pipe, ctypes.byref(pid)) and pid.value == policy.pid)
            process = api.OpenProcess(0x101000, False, pid.value)
            require(process)
            alive = lambda: api.WaitForSingleObject(process, 0) == 258
            require(alive())
            times = [ctypes.c_ulonglong() for _ in range(4)]
            require(api.GetProcessTimes(process, *(ctypes.byref(value) for value in times)) and times[0].value == policy.created)
            size = ctypes.c_ulong(32768)
            image = ctypes.create_unicode_buffer(size.value)
            require(api.QueryFullProcessImageNameW(process, 0, image, ctypes.byref(size)))
            require(os.path.normcase(image.value) == os.path.normcase(policy.image))
            with open(image.value, 'rb') as stream:
                require(hashlib.file_digest(stream, 'sha256').hexdigest() == policy.sha256)
            mode = ctypes.c_ulong(3)
            require(api.SetNamedPipeHandleState(pipe, ctypes.byref(mode), None, None))

            def request(frame):
                require(time.monotonic() < deadline and alive())
                written = ctypes.c_ulong()
                require(api.WriteFile(pipe, frame, len(frame), ctypes.byref(written), None) and written.value == len(frame))
                while time.monotonic() < deadline and alive():
                    available = ctypes.c_ulong()
                    require(api.PeekNamedPipe(pipe, None, 0, None, ctypes.byref(available), None))
                    if available.value:
                        require(available.value <= MAX_REPLY)
                        buffer = ctypes.create_string_buffer(MAX_REPLY)
                        read = ctypes.c_ulong()
                        require(api.ReadFile(pipe, buffer, MAX_REPLY, ctypes.byref(read), None) and read.value == available.value)
                        require(alive())
                        return buffer.raw[:read.value]
                    time.sleep(.005)
                raise Unapproved

            yield request
        finally:
            if process:
                api.CloseHandle(process)
            api.CloseHandle(pipe)


class _Kernel:
    def __init__(self):
        require(os.name == 'nt')
        from ctypes import wintypes
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        handle, dword, boolean, pointer = wintypes.HANDLE, wintypes.DWORD, wintypes.BOOL, ctypes.POINTER
        self.INVALID = ctypes.c_void_p(-1).value

        def bind(name, result, *args):
            function = getattr(kernel, name)
            function.restype, function.argtypes = result, args
            setattr(self, name, function)

        bind('CreateFileW', handle, wintypes.LPCWSTR, dword, dword, ctypes.c_void_p, dword, dword, handle)
        bind('GetNamedPipeServerProcessId', boolean, handle, pointer(ctypes.c_ulong))
        bind('OpenProcess', handle, dword, boolean, dword)
        bind('WaitForSingleObject', dword, handle, dword)
        bind('GetProcessTimes', boolean, handle, *([pointer(ctypes.c_ulonglong)] * 4))
        bind('QueryFullProcessImageNameW', boolean, handle, dword, wintypes.LPWSTR, pointer(ctypes.c_ulong))
        bind('SetNamedPipeHandleState', boolean, handle, pointer(ctypes.c_ulong), ctypes.c_void_p, ctypes.c_void_p)
        bind('WriteFile', boolean, handle, ctypes.c_char_p, dword, pointer(ctypes.c_ulong), ctypes.c_void_p)
        bind('PeekNamedPipe', boolean, handle, ctypes.c_void_p, dword, ctypes.c_void_p, pointer(ctypes.c_ulong), ctypes.c_void_p)
        bind('ReadFile', boolean, handle, ctypes.c_char_p, dword, pointer(ctypes.c_ulong), ctypes.c_void_p)
        bind('CloseHandle', boolean, handle)
