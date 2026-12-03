import ctypes
from ctypes import wintypes
import re


def setup(parser):
    parser.add_argument('--probe-id', required=True)
    parser.add_argument('--event-handle', type=int, required=True)


def run(args):
    if not re.fullmatch('[a-f0-9]{32}', args.probe_id):
        raise ValueError('Invalid probe id')
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenEventW.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR]
    kernel.OpenEventW.restype = wintypes.HANDLE
    compare = ctypes.WinDLL('kernelbase', use_last_error=True).CompareObjectHandles
    compare.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    compare.restype = wintypes.BOOL
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    expected = kernel.OpenEventW(0x100000, False, 'Local\\hermes-ovms-probe-' + args.probe_id)
    if not expected:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        same = compare(args.event_handle, expected)
    finally:
        kernel.CloseHandle(expected)
    with open(r'\\.\pipe\hermes-ovms-probe-' + args.probe_id, 'wb', buffering=0) as peer:
        peer.write(bytes((1, bool(same))))
        import sys
        sys.stdin.readline(4)


def register(ctx):
    ctx.register_cli_command('ovms-peer-probe', 'Measure the local CLI process boundary', setup, run)