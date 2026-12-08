"""Offline provider tests. Only the Hermes host API and manager approval are fixtures."""

import abc
import contextlib
import importlib.util
import io
import os
import socket
import sys
import tempfile
import threading
import types
import unittest
import wave
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]
NAME = 'intel-ovms-stt'
MP3 = (bytes.fromhex('fffb9000') + bytes(413)) * 4


class CompatibleProvider(abc.ABC):
    @property
    @abc.abstractmethod
    def name(self): ...

    @abc.abstractmethod
    def transcribe(self, file_path, *, model=None, language=None, **extra): ...


def load_plugin():
    api = types.ModuleType('agent.transcription_provider')
    api.TranscriptionProvider = CompatibleProvider
    spec = importlib.util.spec_from_file_location('fixture_ovms_stt', ROOT / '__init__.py')
    package = importlib.util.module_from_spec(spec)
    def fixture_module(name):
        return name == api.__name__ or name == spec.name or name.startswith(spec.name + '.')
    previous = {name: module for name, module in sys.modules.items() if fixture_module(name)}
    sys.modules.update({api.__name__: api, spec.name: package})
    try:
        spec.loader.exec_module(package)
    finally:
        for name in list(sys.modules):
            if fixture_module(name):
                del sys.modules[name]
        sys.modules.update(previous)
    return package


PLUGIN = load_plugin()


class HermesContextFixture:
    def __init__(self):
        self.providers = {}

    def register_transcription_provider(self, provider):
        assert isinstance(provider, CompatibleProvider)
        self.providers[provider.name] = provider

    def select(self, config):
        return self.providers[config['stt']['provider']]


class PluginCases(unittest.TestCase):
    def setUp(self):
        self.files = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.audio = self.files / 'private-original.wav'
        with wave.open(str(self.audio), 'wb') as recording:
            recording.setparams((1, 2, 16000, 0, 'NONE', 'not compressed'))
            recording.writeframes(bytes(320))
        self.wav = self.audio.read_bytes()
        self.requests = []
        self.arrived = threading.Event()
        self.release = threading.Event()
        self.cancel = threading.Event()
        self.status = 200
        self.reply = b'{"text":" private transcript "}'
        self.stall = False
        case = self

        class Capture(BaseHTTPRequestHandler):
            def log_message(self, *_): pass

            def do_POST(self):
                raw = self.rfile.read(int(self.headers['Content-Length']))
                message = BytesParser(policy=policy.default).parsebytes(
                    b'Content-Type: ' + self.headers['Content-Type'].encode() + b'\r\n\r\n' + raw)
                parts = {part.get_param('name', header='content-disposition'): part for part in message.iter_parts()}
                case.requests.append((self.path, self.headers, parts))
                case.arrived.set()
                if case.stall:
                    case.release.wait(3)
                    return
                self.send_response(case.status)
                self.send_header('Location', 'http://external.invalid/')
                self.send_header('Content-Type', 'application/json')
                self.end_headers()
                self.wfile.write(case.reply)

        self.server = ThreadingHTTPServer(('127.0.0.1', 0), Capture)
        self.addCleanup(self.server.server_close)
        self.worker = threading.Thread(target=self.server.serve_forever, kwargs={'poll_interval': .01})
        self.worker.start()
        self.addCleanup(self.worker.join)
        self.addCleanup(self.server.shutdown)
        self.addCleanup(self.release.set)
        self.base = f'http://127.0.0.1:{self.server.server_port}/v1'
        self.approve = True
        self.peers = []

        def approve_peer(peer):
            self.peers.append(peer)
            return self.approve and peer.getpeername() == self.server.server_address

        self.endpoint = PLUGIN.provider.Endpoint(self.base, 'whisper-fixture', approve_peer)
        self.provider = PLUGIN.OvmsProvider(lambda: self.endpoint, cancelled=self.cancel)

        connect = socket.socket.connect
        self.allowed = {self.server.server_address}
        self.attempts = []

        def guarded(peer, address):
            self.attempts.append(address)
            if address not in self.allowed:
                raise AssertionError('unexpected network destination')
            return connect(peer, address)

        self.enterContext(patch.object(socket.socket, 'connect', guarded))
        self.dns = self.enterContext(patch('socket.getaddrinfo', side_effect=AssertionError('unexpected DNS')))
        self.addCleanup(lambda: self.assertTrue(set(self.attempts) <= self.allowed))
        self.addCleanup(self.dns.assert_not_called)

    def call(self, **kwargs):
        return self.provider.transcribe(str(self.audio), **kwargs)

    def failure(self, result, error):
        self.assertEqual(result, {'provider': NAME, 'transcript': '', 'success': False, 'error': error})

    def test_registration_selection_and_repeat(self):
        ctx = HermesContextFixture()
        PLUGIN.register(ctx)
        selected = ctx.select({'stt': {'provider': NAME}})
        PLUGIN.register(ctx)
        self.assertEqual(list(ctx.providers), [NAME])
        self.assertIs(ctx.providers[NAME], selected)
        self.assertFalse(selected.is_available())
        self.assertTrue(selected.display_name)
        self.failure(selected.transcribe(self.audio), 'Manager-approved endpoint unavailable.')
        self.assertFalse(self.attempts)

    def test_wav_selection_and_multipart(self):
        ctx = HermesContextFixture()
        ctx.register_transcription_provider(self.provider)
        selected = ctx.select({'stt': {'provider': NAME}})
        self.assertTrue(selected.is_available())
        result = selected.transcribe(self.audio, model='whisper-fixture', language='en', prompt='private', response_format='text')
        self.assertEqual(result, {'provider': NAME, 'success': True, 'transcript': 'private transcript'})
        (path, headers, parts), = self.requests
        self.assertEqual(path, '/v1/audio/transcriptions')
        self.assertNotIn('Authorization', headers)
        self.assertEqual(set(parts), {'file', 'model', 'language'})
        self.assertEqual(parts['model'].get_payload(), 'whisper-fixture')
        self.assertEqual(parts['language'].get_payload(), 'en')
        self.assertEqual(parts['file'].get_filename(), 'audio.wav')
        self.assertEqual(parts['file'].get_content_type(), 'audio/wav')
        self.assertEqual(parts['file'].get_payload(decode=True), self.wav)

    def test_mp3_without_language(self):
        self.audio = self.files / 'silence.mp3'
        self.audio.write_bytes(MP3)
        self.assertTrue(self.call()['success'])
        parts = self.requests[0][2]
        self.assertEqual(set(parts), {'model', 'file'})
        self.assertEqual(parts['file'].get_content_type(), 'audio/mpeg')
        self.assertEqual(parts['file'].get_payload(decode=True), MP3)

    def test_rejected_urls(self):
        for url in ('https://api.openai.com/v1', 'http://10.0.0.1:8000/v1', 'http://localhost:8000/v1',
                    'http://127.0.0.1:8000/v1?key=private', 'http://private@127.0.0.1:8000/v1',
                    'http://127.0.0.1:99999/v1', ''):
            with self.subTest(url=url):
                self.endpoint = PLUGIN.provider.Endpoint(url, 'alias', lambda peer: True)
                self.failure(self.call(), 'Endpoint rejected.')
                self.assertFalse(self.provider.is_available())
        self.assertFalse(self.attempts)

    def test_identity_rejected_before_post(self):
        self.approve = False
        self.failure(self.call(), 'Listener identity not approved.')
        self.assertEqual(len(self.attempts), 1)
        self.assertFalse(self.requests)

    def test_stopped_endpoint(self):
        with socket.socket() as reserved:
            reserved.bind(('127.0.0.1', 0))
            self.allowed.add(reserved.getsockname())
            self.endpoint = PLUGIN.provider.Endpoint(f'http://127.0.0.1:{reserved.getsockname()[1]}/v1', 'alias', lambda peer: False)
            self.assertIn(self.call()['error'], ('Local OVMS connection failed.', 'Transcription timed out.'))
        self.assertFalse(self.requests)

    def test_proxy_and_redirect(self):
        self.status = 307
        with patch.dict(os.environ, {'HTTP_PROXY': 'http://external.invalid:9000', 'ALL_PROXY': 'http://external.invalid:9001', 'NO_PROXY': ''}):
            self.failure(self.call(), 'OVMS HTTP error 307.')
        self.assertEqual(len(self.attempts), 1)
        self.assertEqual(len(self.requests), 1)

    def test_conflicting_model_and_language(self):
        self.failure(self.call(model='wrong'), 'Model does not match approved alias.')
        self.failure(self.call(language='en-US'), 'Unsupported language hint.')
        self.assertFalse(self.attempts)

    def test_http_failure_does_not_disclose_response(self):
        self.status = 404
        self.reply = b'private-original.wav; private transcript; secret key; private audio bytes'
        with contextlib.redirect_stderr(io.StringIO()) as stderr, contextlib.redirect_stdout(io.StringIO()) as stdout:
            self.failure(self.call(), 'OVMS HTTP error 404.')
        self.assertEqual(stderr.getvalue() + stdout.getvalue(), '')

    def test_invalid_or_oversized_response(self):
        for self.reply in (b'{', b'{}', b'[]', b'{"text":null}', b'{"text":22}', b' ' * 65537):
            with self.subTest(reply=self.reply[:32], size=len(self.reply)):
                self.failure(self.call(), 'Invalid OVMS response.')

    def test_silence_result(self):
        self.reply = b'{"text":" "}'
        self.assertEqual(self.call(), {'success': True, 'transcript': '', 'provider': NAME})

    def test_timeout_and_cleanup(self):
        self.provider = PLUGIN.OvmsProvider(lambda: self.endpoint, timeout=.2)
        self.stall = True
        self.failure(self.call(), 'Transcription timed out.')
        self.assertTrue(self.arrived.is_set())
        self.assertEqual(self.peers[0].fileno(), -1)
        self.audio.unlink()

    def test_cancel_during_read_and_before_request(self):
        self.stall = True
        results = []
        caller = threading.Thread(target=lambda: results.append(self.call()))
        caller.start()
        try:
            self.assertTrue(self.arrived.wait(2))
        finally:
            self.cancel.set()
            caller.join(2)
        self.assertFalse(caller.is_alive())
        self.failure(results[0], 'Transcription cancelled.')
        self.failure(self.call(), 'Transcription cancelled.')
        self.assertEqual(len(self.attempts), 1)
        self.assertEqual(self.peers[0].fileno(), -1)
        self.audio.unlink()

    def test_missing_empty_oversized(self):
        self.audio.unlink()
        self.failure(self.call(), 'Cannot read audio file.')
        self.audio.touch()
        self.failure(self.call(), 'Empty or oversized audio.')
        with self.audio.open('wb') as source:
            source.truncate(PLUGIN.audio.MAX_AUDIO + 1)
        self.failure(self.call(), 'Empty or oversized audio.')
        self.assertFalse(self.attempts)

    def test_malformed_audio(self):
        for name, content in [('bad.wav', self.wav[:-1]), ('fake.wav', MP3), ('bad.mp3', MP3[:-1]), ('fake.mp3', self.wav)]:
            self.audio = self.files / name
            self.audio.write_bytes(content)
            self.assertFalse(self.call()['success'])
        self.assertFalse(self.attempts)

    def test_conversion_boundary(self):
        self.audio = self.files / 'voice.m4a'
        self.audio.write_bytes(b'synthetic converter input')
        self.failure(self.call(), 'Audio conversion unavailable.')

        class Failed:
            def to_pcm_wav(self, data, suffix):
                raise ValueError('private converter detail')

        self.provider.converter = Failed()
        self.failure(self.call(), 'Audio conversion failed.')
        self.provider.converter = types.SimpleNamespace(to_pcm_wav=lambda data, suffix: MP3)
        self.failure(self.call(), 'Audio conversion failed.')
        self.assertFalse(self.attempts)

        def synthetic(data, suffix):
            self.assertEqual((data, suffix), (b'synthetic converter input', '.m4a'))
            return self.wav

        self.provider.converter = types.SimpleNamespace(to_pcm_wav=synthetic)
        self.assertTrue(self.call()['success'])
        self.assertEqual(self.requests[0][2]['file'].get_payload(decode=True), self.wav)

    def test_manager_exception_is_sanitized(self):
        def unavailable(*_):
            raise PLUGIN.audio.Rejected('fixture secret')

        self.provider.resolve = unavailable
        self.failure(self.call(), 'Manager-approved endpoint unavailable.')
        self.assertFalse(self.attempts)
        self.provider.resolve = lambda: PLUGIN.provider.Endpoint(self.base, 'alias', unavailable)
        self.failure(self.call(), 'Listener identity not approved.')
        self.assertFalse(self.requests)

    @unittest.skipUnless(os.name == 'nt', 'Windows path syntax')
    def test_reject_network_and_device_paths_before_io(self):
        for path in (r'\\external.invalid\share\input.wav', r'\\.\pipe\input', 'NUL', 'private.wav:stream'):
            self.failure(self.provider.transcribe(path), 'Local recording file required.')
        self.assertFalse(self.attempts)


if __name__ == '__main__':
    unittest.main(verbosity=2)