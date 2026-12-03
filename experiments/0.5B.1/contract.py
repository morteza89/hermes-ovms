"""Synthetic wire contract, not Hermes, an OVMS implementation, or a plugin."""

import io
import json
import socket
import threading
import unittest
import wave
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import httpx


def silence():
    output = io.BytesIO()
    with wave.open(output, 'wb') as audio:
        audio.setparams((1, 2, 16000, 0, 'NONE', 'not compressed'))
        audio.writeframes(bytes(320))
    return output.getvalue()


class Contract(unittest.TestCase):
    def setUp(self):
        self.requests = []
        self.mode = 'normal'
        self.release = threading.Event()
        fixture = self

        class Capture(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def do_POST(self):
                body = self.rfile.read(int(self.headers['Content-Length']))
                mime = BytesParser(policy=policy.default).parsebytes(
                    b'Content-Type: ' + self.headers['Content-Type'].encode() + b'\r\n\r\n' + body)
                parts = {part.get_param('name', header='content-disposition'): part for part in mime.iter_parts()}
                fields = {key: part.get_payload(decode=True) for key, part in parts.items()}
                fixture.requests.append((self.path, mime.get_content_type(), parts['file'].get_filename(), fields))
                code, payload = 200, b'{"text":" fixture transcript"}'
                if fields.get('model') != b'fixture-whisper':
                    code = 404
                elif fixture.mode == 'strict' and set(fields) - {'model', 'file', 'language'}:
                    code = 400
                elif not fields['file'].startswith(b'RIFF'):
                    code = 415
                elif fixture.mode == 'invalid':
                    payload = b'{"error":"missing text"}'
                elif fixture.mode == 'timeout':
                    fixture.release.wait(3)
                    return
                self.send_response(code)
                self.send_header('Content-Type', 'application/json')
                self.end_headers()
                self.wfile.write(payload)

        self.server = ThreadingHTTPServer(('127.0.0.1', 0), Capture)
        self.base = f'http://127.0.0.1:{self.server.server_port}/v1'
        self.worker = threading.Thread(target=self.server.serve_forever, kwargs={'poll_interval': 0.01})
        self.worker.start()

    def tearDown(self):
        self.release.set()
        self.server.shutdown()
        self.worker.join()
        self.server.server_close()

    def post(self, base, *, model='fixture-whisper', data=None, filename='silence.wav', audio=None):
        if base != self.base:
            raise ValueError('only the fixture listener is allowed')
        with httpx.Client(trust_env=False, follow_redirects=False, timeout=0.25) as client:
            reply = client.post(base + '/audio/transcriptions', data={'model': model, **(data or {})},
                                files={'file': (filename, silence() if audio is None else audio, 'application/octet-stream')})
        reply.raise_for_status()
        result = json.loads(reply.content)
        if not isinstance(result.get('text'), str):
            raise ValueError('missing transcript')
        return result['text'].strip()

    def test_success_and_wire_capture(self):
        self.assertEqual(self.post(self.base, data={'response_format': 'json', 'language': 'en', 'prompt': 'fixture'}), 'fixture transcript')
        path, encoding, name, fields = self.requests[0]
        self.assertEqual((path, encoding, name), ('/v1/audio/transcriptions', 'multipart/form-data', 'silence.wav'))
        self.assertEqual(fields, {'model': b'fixture-whisper', 'file': silence(), 'response_format': b'json', 'language': b'en', 'prompt': b'fixture'})

    def test_wrong_model(self):
        with self.assertRaises(httpx.HTTPStatusError) as failure:
            self.post(self.base, model='wrong')
        self.assertEqual(failure.exception.response.status_code, 404)

    def test_endpoint_unavailable(self):
        with socket.socket() as reserved:
            reserved.bind(('127.0.0.1', 0))
            self.base = f'http://127.0.0.1:{reserved.getsockname()[1]}/v1'
            with self.assertRaises((httpx.ConnectError, httpx.ConnectTimeout)):
                self.post(self.base)

    def test_invalid_response(self):
        self.mode = 'invalid'
        with self.assertRaisesRegex(ValueError, 'missing transcript'):
            self.post(self.base)

    def test_timeout(self):
        self.mode = 'timeout'
        with self.assertRaises(httpx.ReadTimeout):
            self.post(self.base)
        self.assertEqual(len(self.requests), 1)

    def test_strict_server_field(self):
        self.mode = 'strict'
        with self.assertRaises(httpx.HTTPStatusError) as failure:
            self.post(self.base, data={'response_format': 'json'})
        self.assertEqual(failure.exception.response.status_code, 400)
        self.assertEqual(self.post(self.base), 'fixture transcript')

    def test_unsupported_format(self):
        with self.assertRaises(httpx.HTTPStatusError) as failure:
            self.post(self.base, audio=b'fixture-not-a-wave', filename='fixture.m4a')
        self.assertEqual(failure.exception.response.status_code, 415)

    def test_missing_local_configuration(self):
        with self.assertRaises(ValueError):
            self.post(None)
        self.assertFalse(self.requests)

    def test_cloud_candidate_blocked_before_transport(self):
        with self.assertRaises(ValueError):
            self.post('https://api.openai.com/v1')
        self.assertFalse(self.requests)


if __name__ == '__main__':
    unittest.main(verbosity=2)