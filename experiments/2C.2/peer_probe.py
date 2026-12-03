"""Development measurement only. Does not resolve endpoints or authorize requests."""
import argparse
import ctypes
from contextlib import contextmanager
from ctypes import wintypes
import os
from pathlib import Path
import subprocess
import time
import uuid

import psutil
import pywintypes
import win32api
import win32event
import win32file
import win32pipe
import win32security


@contextmanager
def owned(handle):
    try: yield handle
    finally: handle.Close()


def measure(cli):
    home = Path(__file__).resolve().parents[1] / '2C.1/obj/home-01'
    if not (home / 'plugins/ovms-peer-probe/plugin.yaml').is_file():
        raise ValueError('Missing isolated diagnostic')
    tag = uuid.uuid4().hex
    with owned(win32security.OpenProcessToken(win32api.GetCurrentProcess(), 8)) as token:
        sid = win32security.ConvertSidToStringSid(win32security.GetTokenInformation(token, win32security.TokenUser)[0])
    access = pywintypes.SECURITY_ATTRIBUTES()
    access.SECURITY_DESCRIPTOR = win32security.ConvertStringSecurityDescriptorToSecurityDescriptor('D:P(A;;GA;;;'+sid+')', 1)
    access.bInheritHandle = False
    with owned(win32pipe.CreateNamedPipe(r'\\.\pipe\hermes-ovms-probe-'+tag, 1 | 0x80000,
                                   1 | 8, 1, 64, 64, 1000, access)) as pipe:
        with owned(win32event.CreateEvent(access, True, False, 'Local\\hermes-ovms-probe-'+tag)) as event:
            os.set_handle_inheritable(int(event), True)
            startup = subprocess.STARTUPINFO(lpAttributeList={'handle_list': [int(event)]})
            child = subprocess.Popen([cli, 'ovms-peer-probe', '--probe-id', tag, '--event-handle', str(int(event))],
                                     env={**os.environ, 'HERMES_HOME': str(home)}, startupinfo=startup,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            try:
                deadline = time.monotonic() + 30
                while time.monotonic() < deadline:
                    if child.poll() is not None:
                        raise RuntimeError('CLI exited before connecting: '+str(child.returncode))
                    try:
                        win32pipe.ConnectNamedPipe(pipe, None)
                    except pywintypes.error as exc:
                        if exc.winerror not in (535, 536): raise
                    try:
                        if win32pipe.PeekNamedPipe(pipe, 0)[1] >= 2: break
                    except pywintypes.error as exc:
                        if exc.winerror not in (230, 233, 536): raise
                    time.sleep(.025)
                else: raise TimeoutError('No probe frame')
                payload = win32file.ReadFile(pipe, 2)[1]
                if payload not in (b'\1\0', b'\1\1'): raise ValueError('Unexpected probe frame')
                kernel = ctypes.WinDLL('kernel32', use_last_error=True)
                kernel.GetNamedPipeClientProcessId.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.ULONG)]
                pid = wintypes.ULONG()
                if not kernel.GetNamedPipeClientProcessId(int(pipe), ctypes.byref(pid)): raise ctypes.WinError(ctypes.get_last_error())
                caller = psutil.Process(pid.value)
                print(f'launcher={child.pid} peer={pid.value} image={caller.name()} same_process={child.pid == pid.value} inherited_event={bool(payload[1])}')
            finally:
                try: child.communicate(b'\n', timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill(); child.communicate(timeout=5)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(); parser.add_argument('cli'); measure(parser.parse_args().cli)