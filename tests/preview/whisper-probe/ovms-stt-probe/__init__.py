import ctypes
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import threading
import time


PROVIDER = 'intel-ovms-stt'
MAX_TRANSCRIPT = 2048


def local_path(value):
    path = Path(value)
    if os.name != 'nt' or not re.match(r'^[A-Za-z]:\\', str(path)) or ':' in str(path)[2:]:
        raise ValueError('Absolute local path required.')
    resolved = path.resolve()
    if (not re.match(r'^[A-Za-z]:\\', str(resolved))
            or ctypes.windll.kernel32.GetDriveTypeW(str(resolved.anchor)) not in (2, 3, 6)):
        raise ValueError('Resolved path must be local.')
    return resolved


def checked_path(value, roots):
    path = local_path(value)
    if not any(path != root and path.is_relative_to(root) for root in roots):
        raise ValueError('Path is outside the isolated home and local temp.')
    return path


def run(args):
    from agent.transcription_registry import get_provider
    from hermes_cli.config import load_config_readonly
    from hermes_constants import get_hermes_home
    try:
        from speech.transcription.transcriber import transcribe_audio
    except ModuleNotFoundError as error:
        if error.name not in {'speech', 'speech.transcription', 'speech.transcription.transcriber'}:
            raise
        from tools.transcription_tools import transcribe_audio

    home = local_path(os.environ.get('HERMES_HOME', ''))
    if home != get_hermes_home().resolve() or not home.is_dir():
        raise ValueError('Isolated Hermes home required.')
    roots = [home, local_path(tempfile.gettempdir())]
    wav = checked_path(args.wav, roots)
    result_path = checked_path(args.result, roots)
    if wav == result_path or wav.suffix.lower() != '.wav' or not wav.is_file():
        raise ValueError('A distinct existing WAV file is required.')
    if not result_path.parent.is_dir() or result_path.exists():
        raise ValueError('Result must be a new file in an existing directory.')

    result = {'success': False, 'transcript': '', 'provider': PROVIDER, 'worker_pid': os.getpid()}
    try:
        if load_config_readonly().get('stt', {}).get('provider') != PROVIDER:
            raise RuntimeError('Unexpected provider configuration.')
        provider = get_provider(PROVIDER)
        module = sys.modules.get(type(provider).__module__) if provider is not None else None
        if module is None or Path(module.__file__).resolve() != home / 'plugins' / PROVIDER / 'provider.py':
            raise RuntimeError('Isolated provider not registered.')
        record = home / 'ovms-worker-enrollment.json'
        ready = threading.Event()
        deadline = time.monotonic() + 60

        def wait_for_provider():
            while time.monotonic() < deadline:
                try:
                    with record.open('rb') as stream:
                        raw = stream.read(4097)
                    enrollment = json.loads(raw) if len(raw) <= 4096 else {}
                    if (enrollment.get('version') == 1 and enrollment.get('worker') == os.getpid()
                            and provider.is_available() and time.monotonic() < deadline):
                        ready.set()
                        return
                except Exception:
                    pass
                time.sleep(min(0.1, max(0, deadline - time.monotonic())))

        threading.Thread(target=wait_for_provider, daemon=True).start()
        if not ready.wait(max(0, deadline - time.monotonic())):
            raise TimeoutError('Enrolled provider unavailable.')
        response = transcribe_audio(str(wav))
        transcript = response.get('transcript')
        if (response.get('success') is not True or response.get('provider') != PROVIDER
                or not isinstance(transcript, str) or not transcript.strip()
                or len(transcript) > MAX_TRANSCRIPT):
            raise RuntimeError('Transcription failed or returned an invalid result.')
        result.update(success=True, transcript=transcript)
    except Exception:
        result['error'] = 'Whisper probe failed.'

    with result_path.open('x', encoding='utf-8') as stream:
        json.dump(result, stream, ensure_ascii=True, separators=(',', ':'))
    if not result['success']:
        raise SystemExit(1)


def setup(parser):
    parser.add_argument('--wav', required=True)
    parser.add_argument('--result', required=True)


def audio_devices(args):
    import sounddevice as sd
    from hermes_constants import get_hermes_home

    home = local_path(os.environ.get('HERMES_HOME', ''))
    if home != get_hermes_home().resolve():
        raise ValueError('Isolated Hermes home required.')
    result_path = checked_path(args.result, [home])
    if args.require_enrollment:
        record = home / 'ovms-worker-enrollment.json'
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            try:
                if json.loads(record.read_text(encoding='utf-8')).get('worker') == os.getpid():
                    break
            except (OSError, ValueError):
                pass
            threading.Event().wait(0.05)
        else:
            raise TimeoutError('Worker enrollment unavailable.')
    devices = [
        {'index': index, 'name': device['name'], 'channels': device['max_input_channels'],
         'host_api': sd.query_hostapis(device['hostapi'])['name']}
        for index, device in enumerate(sd.query_devices()) if device['max_input_channels'] > 0
    ]
    with result_path.open('x', encoding='utf-8') as stream:
        json.dump({'default_input': sd.default.device[0], 'input_devices': devices}, stream)


def setup_audio_devices(parser):
    parser.add_argument('--result', required=True)
    parser.add_argument('--require-enrollment', action='store_true')


def register(ctx):
    ctx.register_cli_command('ovms-stt-probe', 'Run isolated Whisper integration diagnostic', setup, run)
    ctx.register_cli_command('ovms-audio-devices-probe', 'List input devices without recording', setup_audio_devices, audio_devices)