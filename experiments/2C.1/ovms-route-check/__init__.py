import hashlib
import inspect
import json
from pathlib import Path
import sys


def run(args):
    from agent.transcription_provider import TranscriptionProvider
    from agent.transcription_registry import get_provider
    from hermes_cli.config import load_config_readonly
    from hermes_constants import get_hermes_home
    from tools import transcription_tools as stt

    name = 'intel-ovms-stt'
    home = get_hermes_home().resolve()
    if home != Path(args.expected_home).resolve() or not Path(__file__).resolve().is_relative_to(home / 'plugins'):
        raise RuntimeError('Not in the expected isolated home')
    wav = Path(args.fixture)
    if hashlib.sha256(wav.read_bytes()).hexdigest() != 'c5e6b77b8e0cde7a7ca5f32cac8922e57b9be2fa167a331e9dd82badd6b18fe8':
        raise ValueError('Not the measured synthetic recording')
    config = load_config_readonly()['stt']
    provider = get_provider(name)
    if (config.get('provider') != name or name in stt.BUILTIN_STT_PROVIDERS or
            name in (config.get('providers') or {}) or not isinstance(provider, TranscriptionProvider) or
            Path(inspect.getfile(type(provider))).resolve() != home / 'plugins' / name / 'provider.py'):
        raise RuntimeError('Unexpected provider, selection or collision')

    calls = []
    attempts = []
    def observe(frame, event, arg):
        if event == 'call' and frame.f_locals.get('self') is provider and frame.f_code.co_name in ('is_available', 'transcribe'):
            calls.append(frame.f_code.co_name)

    def deny(event, args):
        if event in ('socket.connect', 'socket.sendto', 'socket.getaddrinfo', 'subprocess.Popen', 'os.system'):
            attempts.append(event)
            raise RuntimeError('External I/O refused during acceptance test')

    sys.addaudithook(deny)
    available = provider.is_available()
    previous = sys.getprofile()
    try:
        sys.setprofile(observe)
        result = stt.transcribe_audio(str(wav))
    finally:
        sys.setprofile(previous)
    print(json.dumps(dict(available=available, calls=calls, attempts=attempts, result=result), ensure_ascii=True))
    if (available or 'is_available' not in calls or 'transcribe' in calls or attempts or
            result.get('success') is not False or result.get('provider') != name or 'not available' not in result.get('error', '')):
        raise RuntimeError('Unexpected routing or failure behavior')


def setup(parser):
    parser.add_argument('--expected-home', required=True)
    parser.add_argument('--fixture', required=True)


def register(ctx):
    ctx.register_cli_command('ovms-route-check', 'Check the isolated STT route', setup, run)