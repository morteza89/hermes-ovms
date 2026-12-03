import http.client
import io
import json
import re
import secrets
import select
import socket
import threading
import time
from dataclasses import dataclass
from typing import Callable

from agent.transcription_provider import TranscriptionProvider

from .audio import Converter, Rejected, prepare


@dataclass(frozen=True)
class Endpoint:
    base_url: str
    model: str
    approves_peer: Callable[[socket.socket], bool]


def destination(endpoint):
    if not isinstance(endpoint, Endpoint):
        raise Rejected('Manager-approved endpoint unavailable.')
    match = re.fullmatch(r'http://127\.0\.0\.1:([1-9][0-9]{0,4})/v1', endpoint.base_url)
    if not match or int(match[1]) > 65535:
        raise Rejected('Endpoint rejected.')
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._/-]{0,127}', endpoint.model):
        raise Rejected('Invalid model alias.')
    return int(match[1])


def multipart(audio, model, language):
    filename, mime, data = audio
    boundary = secrets.token_hex(24)
    fields = {'model': model}
    if language:
        fields['language'] = language
    parts = [f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode('ascii')
             for key, value in fields.items()]
    parts.extend([f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{filename}"\r\nContent-Type: {mime}\r\n\r\n'.encode('ascii'),
                  data, f'\r\n--{boundary}--\r\n'.encode('ascii')])
    return b''.join(parts), 'multipart/form-data; boundary=' + boundary


class RequestSocket(io.RawIOBase):
    """Let stdlib HTTP framing use one approved socket with cancellable, deadline-bound I/O."""

    def __init__(self, peer, deadline, cancelled):
        super().__init__()
        self.peer = peer
        self.deadline = deadline
        self.cancelled = cancelled

    def wait(self, reading):
        while True:
            if self.cancelled.is_set():
                raise Rejected('Transcription cancelled.')
            remaining = self.deadline - time.monotonic()
            if remaining <= 0:
                raise Rejected('Transcription timed out.')
            readers, writers, _ = select.select([self.peer] if reading else [],
                                                [] if reading else [self.peer], [], min(.05, remaining))
            if readers or writers:
                return

    def readable(self):
        return True

    def readinto(self, buffer):
        self.wait(True)
        return self.peer.recv_into(buffer)

    def makefile(self, mode):
        return io.BufferedReader(self)

    def sendall(self, data):
        pending = memoryview(data)
        while pending:
            self.wait(False)
            sent = self.peer.send(pending[:65536])
            if not sent:
                raise ConnectionError
            pending = pending[sent:]


def upload(endpoint, port, audio, language, timeout, cancelled):
    body, mime = multipart(audio, endpoint.model, language)
    deadline = time.monotonic() + timeout
    connection = http.client.HTTPConnection('127.0.0.1', port, timeout=timeout)
    connection.auto_open = False
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as peer:
        peer.settimeout(timeout)
        peer.connect(('127.0.0.1', port))
        try:
            approved = endpoint.approves_peer(peer)
        except Exception:
            approved = False
        if approved is not True:
            raise Rejected('Listener identity not approved.')
        if cancelled.is_set():
            raise Rejected('Transcription cancelled.')
        if time.monotonic() >= deadline:
            raise Rejected('Transcription timed out.')
        peer.setblocking(False)
        connection.sock = RequestSocket(peer, deadline, cancelled)
        try:
            connection.request('POST', '/v1/audio/transcriptions', body, {'Content-Type': mime})
            with http.client.HTTPResponse(connection.sock, method='POST') as response:
                response.begin()
                if response.status != 200:
                    raise Rejected(f'OVMS HTTP error {response.status:d}.')
                limit = 64 * 1024
                raw = response.read(limit + 1)
                if len(raw) > limit or response.length not in (0, None):
                    raise Rejected('Invalid OVMS response.')
                try:
                    text = json.loads(raw)['text']
                    if not isinstance(text, str):
                        raise ValueError
                except (ValueError, KeyError, TypeError, RecursionError):
                    raise Rejected('Invalid OVMS response.') from None
                return text.strip()
        finally:
            connection.close()
            if cancelled.is_set():
                raise Rejected('Transcription cancelled.')
            if time.monotonic() >= deadline:
                raise Rejected('Transcription timed out.')


class OvmsProvider(TranscriptionProvider):
    name = 'intel-ovms-stt'
    display_name = 'Intel OVMS Whisper (recorded files)'

    def __init__(self, resolve: Callable[[], Endpoint | None] = lambda: None,
                 converter: Converter | None = None, *, timeout=10.0, cancelled=None):
        if not 0 < timeout <= 30:
            raise ValueError('Invalid request timeout.')
        self.resolve = resolve
        self.converter = converter
        self.timeout = timeout
        self.cancelled = cancelled if cancelled is not None else threading.Event()

    def is_available(self):
        try:
            destination(self.resolve())
            return True
        except Exception:
            return False

    def transcribe(self, file_path: str, *, model=None, language=None, **extra):
        try:
            try:
                endpoint = self.resolve()
            except Exception:
                raise Rejected('Manager-approved endpoint unavailable.') from None
            port = destination(endpoint)
            if model is not None and model != endpoint.model:
                raise Rejected('Model does not match approved alias.')
            if language is not None and not re.fullmatch('[a-z]{2}', language):
                raise Rejected('Unsupported language hint.')
            if self.cancelled.is_set():
                raise Rejected('Transcription cancelled.')
            audio = prepare(file_path, self.converter)
            transcript = upload(endpoint, port, audio, language, self.timeout, self.cancelled)
            return {'success': True, 'transcript': transcript, 'provider': self.name}
        except Rejected as exc:
            error = str(exc)
        except TimeoutError:
            error = 'Transcription timed out.'
        except (OSError, http.client.HTTPException):
            error = 'Local OVMS connection failed.'
        except Exception:
            error = 'Transcription unavailable.'
        return {'success': False, 'transcript': '', 'provider': self.name, 'error': error}