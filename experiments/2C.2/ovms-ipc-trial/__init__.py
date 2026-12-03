import concurrent.futures
import hashlib
import json
import os
from pathlib import Path
import socket
import sys
import threading
import time


def run(args):
    from hermes_constants import get_hermes_home
    from agent.transcription_registry import get_provider
    from tools.transcription_tools import transcribe_audio
    from hermes_cli.config import load_config_readonly

    home = get_hermes_home().resolve()
    folder = Path(args.control).resolve()
    wav = Path(args.wav).resolve()
    assert folder.parent == home and folder.name.startswith('ipc-trial-')
    assert hashlib.sha256(wav.read_bytes()).hexdigest() == 'c5e6b77b8e0cde7a7ca5f32cac8922e57b9be2fa167a331e9dd82badd6b18fe8'
    assert load_config_readonly()['stt']['provider'] == 'intel-ovms-stt'
    provider = get_provider('intel-ovms-stt')
    assert Path(sys.modules[type(provider).__module__].__file__).resolve() == home / 'plugins/intel-ovms-stt/provider.py'
    attempts = []
    def audit(event, params):
        if event == 'socket.connect' and params[1] == ('127.0.0.1', 18080): return
        if event in ('socket.connect', 'socket.sendto', 'socket.getaddrinfo', 'subprocess.Popen', 'os.system'):
            attempts.append(event); raise RuntimeError('Unexpected egress')
    sys.addaudithook(audit)
    (folder/'ready').touch()
    saved = None
    deadline = time.monotonic()+180
    for index in range(32):
        request = folder / f'{index}.request'
        while not request.exists():
            if time.monotonic() > deadline: raise TimeoutError
            time.sleep(.025)
        command = request.read_text().strip()
        if command == 'exit': return
        def dispatch():
            calls = []
            def trace(frame, event, arg):
                if event == 'call' and frame.f_locals.get('self') is provider and frame.f_code.co_name in ('is_available','transcribe'):
                    calls.append(frame.f_code.co_name)
            sys.setprofile(trace)
            try: result = transcribe_audio(str(wav))
            finally: sys.setprofile(None)
            return {'result':result, 'calls':calls}
        if command == 'save':
            saved = provider.resolve(); value = bool(saved)
        elif command == 'available': value = provider.is_available()
        elif command == 'malformed':
            import win32file, pywintypes
            import win32pipe
            policy = json.loads((home/'ovms-worker-enrollment.json').read_text())
            name = r'\\.\pipe\HermesOvms-' + policy['instance']
            rejected = []
            for frame in (b'\xff', bytes(512)):
                until = time.monotonic()+2
                while True:
                    try:
                        win32pipe.WaitNamedPipe(name, 150)
                        break
                    except pywintypes.error as exc:
                        if exc.winerror not in (2,121,231) or time.monotonic() >= until: raise
                        time.sleep(.005)
                pipe = win32file.CreateFile(name, 0xc0000000, 0, None, 3, 0x00110000, None)
                try:
                    win32file.WriteFile(pipe, frame)
                    try: rejected.append(not win32file.ReadFile(pipe, 149)[1])
                    except pywintypes.error as exc: rejected.append(exc.winerror in (109,232,233))
                finally: pipe.Close()
            value = rejected
        elif command == 'foreign':
            rejected = type(provider)(lambda: saved).transcribe(str(wav))
            value = rejected.get('success') is False and rejected.get('error') == 'Listener identity not approved.'
        elif command == 'old':
            with socket.socket(socket.AF_INET,socket.SOCK_STREAM) as peer:
                peer.settimeout(2); peer.connect(('127.0.0.1',18080))
                try: value = saved.approves_peer(peer)
                except Exception: value = False
        elif command == 'dispatch': value = dispatch()
        elif command == 'pair':
            with concurrent.futures.ThreadPoolExecutor(2) as pool:
                value = list(pool.map(lambda _: dispatch(), range(2)))
        else: raise ValueError('Unknown experiment operation')
        assert not attempts
        temp = folder/'result.tmp'; temp.write_text(json.dumps(value)); temp.replace(folder/f'{index}.result')


def setup(parser):
    parser.add_argument('--control',required=True); parser.add_argument('--wav',required=True)


def register(ctx):
    ctx.register_cli_command('ovms-ipc-trial','Run isolated IPC acceptance checks',setup,run)