"""Process-enrolled Windows Whisper endpoint. A profile alone cannot approve a socket."""
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import struct
import time
import uuid
from contextlib import contextmanager

from .provider import Endpoint


def require(condition):
    if not condition:
        raise ValueError('Unapproved manager exchange')


def resolve():
    from hermes_constants import get_hermes_home
    path = get_hermes_home() / 'ovms-worker-enrollment.json'
    if not path.is_file():
        return None
    with path.open('rb') as stream:
        raw = stream.read(4097)
    require(len(raw) <= 4096)
    policy = json.loads(raw)
    require(policy['version'] == 1 and policy['worker'] == os.getpid())
    instance = uuid.UUID(hex=policy['instance'])
    with exchange(policy, instance) as (_, description):
        generation, port, model = description

    def approve(peer):
        require(peer.getpeername() == ('127.0.0.1', port))
        local, source = peer.getsockname()
        require(local == '127.0.0.1')
        with exchange(policy, instance) as (request, current):
            require(current == (generation, port, model))
            identity = generation + struct.pack('<H', source)
            return request(b'\x01\x02' + identity) == b'\x01\x03' + identity

    return Endpoint(f'http://127.0.0.1:{port}/v1', model, approve)


@contextmanager
def exchange(policy, instance):
    import pywintypes
    import win32file
    import win32pipe

    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    def api(name, result, *args):
        fn = getattr(kernel, name)
        fn.restype = result
        fn.argtypes = args
        return fn
    pointer = ctypes.POINTER
    handle, word = wintypes.HANDLE, wintypes.DWORD
    pid = word()
    pipe_name = r'\\.\pipe\HermesOvms-' + instance.hex
    deadline = time.monotonic() + 2
    while True:
        try:
            pipe = win32file.CreateFile(pipe_name, 0xc0000000, 0, None, 3, 0x00110000, None)
            break
        except pywintypes.error as exc:
            if exc.winerror not in (2, 231) or time.monotonic() >= deadline: raise
            time.sleep(.01)
    process = None
    try:
        require(api('GetNamedPipeServerProcessId', wintypes.BOOL, handle, pointer(word))(int(pipe), ctypes.byref(pid)) and pid.value == policy['pid'])
        process = api('OpenProcess', handle, word, wintypes.BOOL, word)(0x101000, False, pid.value)
        require(process)
        wait = api('WaitForSingleObject', word, handle, word)
        require(wait(process, 0) == 258)
        stamp = [ctypes.c_ulonglong() for _ in range(4)]
        require(api('GetProcessTimes', wintypes.BOOL, handle, *([pointer(ctypes.c_ulonglong)]*4))(process, *(ctypes.byref(value) for value in stamp)) and stamp[0].value == policy['created'])
        size = word(32768); image = ctypes.create_unicode_buffer(size.value)
        require(api('QueryFullProcessImageNameW', wintypes.BOOL, handle, word, wintypes.LPWSTR, pointer(word))(process, 0, image, ctypes.byref(size)))
        require(Path(image.value) == Path(policy['image']))
        with open(image.value, 'rb') as stream:
            require(hashlib.file_digest(stream, 'sha256').hexdigest() == policy['sha256'])
        win32pipe.SetNamedPipeHandleState(pipe, 3, None, None)

        def request(frame):
            require(time.monotonic() < deadline and wait(process, 0) == 258)
            status, count = win32file.WriteFile(pipe, frame)
            require(status == 0 and count == len(frame))
            while time.monotonic() < deadline and wait(process, 0) == 258:
                available = win32pipe.PeekNamedPipe(pipe, 0)[1]
                if available:
                    require(available <= 149)
                    status, payload = win32file.ReadFile(pipe, 149)
                    require(status == 0 and wait(process, 0) == 258)
                    return payload
                time.sleep(.005)
            raise TimeoutError

        payload = request(b'\x01\x01' + instance.bytes_le)
        require(21 < len(payload) <= 149 and payload[:2] == b'\x01\x01' and payload[20] == len(payload)-21)
        yield request, (payload[2:18], struct.unpack_from('<H', payload, 18)[0], payload[21:].decode('ascii'))
    finally:
        if process: api('CloseHandle', wintypes.BOOL, handle)(process)
        pipe.Close()