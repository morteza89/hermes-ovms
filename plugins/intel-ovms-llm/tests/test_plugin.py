"""Offline tests: fake manager/worker pipe, local fixture listeners, real openai/httpx/httpcore. No Hermes, OVMS or model."""

import asyncio
import contextlib
import ctypes
import gc
import hashlib
import importlib
import importlib.util
import json
import os
import socket
import sys
import tempfile
import threading
import time
import types
import unittest
import uuid
import warnings
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch

import httpx
import openai

ROOT = Path(__file__).resolve().parents[1]


def load_plugin():
    spec = importlib.util.spec_from_file_location('ovms_llm_fixture', ROOT / 'enrolled.py',
                                                  submodule_search_locations=[str(ROOT)])
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


PLUGIN = load_plugin()
MANAGER = importlib.import_module('ovms_llm_fixture.manager')
TRANSPORT = importlib.import_module('ovms_llm_fixture.transport')
PIN = 'ab' * 32
ALIAS = 'qwen-fixture'
INSTANCE = uuid.UUID('0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0')


def write_record(home, **changes):
    data = dict(version=1, service='llm', worker=os.getpid(), pid=4242, created=133700000000000000,
                image=r'C:\fixture\HermesOvms.Runtime.exe', sha256=PIN, instance=INSTANCE.hex)
    data.update(changes)
    for key in [key for key, value in data.items() if value is ...]:
        del data[key]
    (Path(home) / MANAGER.RECORD).write_text(json.dumps(data), encoding='utf-8')


class WorkerPipe:
    """Frame-level model of src/Runtime/WorkerPipe.cs for ServiceKind.Llm."""

    def __init__(self, instance, port, approve, alias=ALIAS):
        self.instance = instance
        self.generation = uuid.uuid4().bytes_le
        self.port = port
        self.alias = alias
        self.approve = approve
        self.frames = []
        self.on_hello = None

    def session(self):
        state = {'current': None}

        def respond(frame):
            self.frames.append(bytes(frame))
            if state['current'] is None:
                if len(frame) != 19 or frame[:2] != b'\x01\x01' or frame[2:18] != self.instance.bytes_le or frame[18:] != b'L':
                    return None
                if self.on_hello:
                    self.on_hello()
                alias = self.alias.encode('ascii')
                state['current'] = self.generation
                return b'\x01\x01' + self.generation + self.port.to_bytes(2, 'little') + bytes([len(alias)]) + alias
            generation, state['current'] = state['current'], b''
            if len(frame) != 21 or frame[:2] != b'\x01\x02' or frame[2:18] != generation or frame[20:] != b'L':
                return None
            source = int.from_bytes(frame[18:20], 'little')
            if not source or not self.approve(source):
                return None
            return b'\x01\x03' + frame[2:]

        return respond


class FakeChannel:
    def __init__(self, pipe):
        self.pipe = pipe
        self.opened = 0
        self.absent = False

    @contextlib.contextmanager
    def open(self, policy):
        self.opened += 1
        MANAGER.require(not self.absent and policy.instance == self.pipe.instance)
        respond = self.pipe.session()

        def request(frame):
            reply = respond(frame)
            MANAGER.require(reply is not None)
            return reply

        yield request


class Listener:
    """Raw loopback listener recording accepted source ports and every byte received."""

    def __init__(self):
        self.sock = socket.socket()
        self.sock.bind(('127.0.0.1', 0))
        self.sock.listen(8)
        self.port = self.sock.getsockname()[1]
        self.accepted = []
        self.received = {}
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        while True:
            try:
                peer, address = self.sock.accept()
            except OSError:
                return
            self.accepted.append(address[1])
            threading.Thread(target=self.drain, args=(peer, address[1]), daemon=True).start()

    def drain(self, peer, source):
        data = b''
        with peer:
            peer.settimeout(2)
            with contextlib.suppress(OSError):
                while chunk := peer.recv(4096):
                    data += chunk
        self.received[source] = data

    def close(self):
        self.sock.close()


def wait_for(predicate, seconds=2.0):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(.005)
    return predicate()


COMPLETION = {
    'id': 'c1', 'object': 'chat.completion', 'created': 1, 'model': ALIAS,
    'choices': [{'index': 0, 'finish_reason': 'tool_calls', 'message': {
        'role': 'assistant', 'content': None,
        'tool_calls': [{'id': 'call_1', 'type': 'function', 'function': {'name': 'get_weather', 'arguments': '{"city":"Paris"}'}}]}}],
    'usage': {'prompt_tokens': 3, 'completion_tokens': 4, 'total_tokens': 7},
}


def chunk(delta, finish=None):
    return {'id': 'c2', 'object': 'chat.completion.chunk', 'created': 1, 'model': ALIAS,
            'choices': [{'index': 0, 'delta': delta, 'finish_reason': finish}]}


CHUNKS = [
    chunk({'role': 'assistant', 'content': 'Checking '}),
    chunk({'content': 'weather.'}),
    chunk({'tool_calls': [{'index': 0, 'id': 'call_9', 'type': 'function', 'function': {'name': 'get_weather', 'arguments': '{"city":'}}]}),
    chunk({'tool_calls': [{'index': 0, 'function': {'arguments': '"Paris"}'}}]}),
    chunk({}, 'tool_calls'),
]
TOOLS = [{'type': 'function', 'function': {'name': 'get_weather', 'parameters': {'type': 'object', 'properties': {'city': {'type': 'string'}}}}}]


class OvmsFixture(unittest.TestCase):
    def setUp(self):
        # Manager threads are capped process-wide; earlier cases' released gates must have drained.
        self.assertTrue(wait_for(lambda: TRANSPORT._SLOTS.active == 0, 5))
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        write_record(self.home)
        self.requests, self.accepted, self.approvals = [], [], []
        self.mode, self.status = 'json', 200
        case = self

        class Ovms(BaseHTTPRequestHandler):
            def log_message(self, *_): pass

            def do_POST(self):
                body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
                case.requests.append((self.path, self.headers, body, self.client_address[1]))
                if case.mode == 'json':
                    raw = json.dumps(COMPLETION).encode()
                    self.send_response(200)
                    self.send_header('Content-Type', 'application/json')
                    self.send_header('Content-Length', str(len(raw)))
                    self.end_headers()
                    self.wfile.write(raw)
                elif case.mode in ('stream', 'drop'):
                    events = b''.join(b'data: ' + json.dumps(item).encode() + b'\n\n' for item in CHUNKS)
                    self.send_response(200)
                    self.send_header('Content-Type', 'text/event-stream')
                    if case.mode == 'drop':
                        self.send_header('Content-Length', str(len(events) * 4))
                        self.end_headers()
                        self.wfile.write(events[:len(events) // 2])
                        return
                    self.end_headers()
                    for line in events.split(b'\n\n')[:-1]:
                        self.wfile.write(line + b'\n\n')
                        self.wfile.flush()
                    self.wfile.write(b'data: [DONE]\n\n')
                elif case.mode in ('truncated', 'literal', 'hold'):
                    items = CHUNKS if case.mode != 'literal' else [chunk({'content': 'data: [DONE]'}), chunk({'content': '\n\ndata: [DONE]\n\n'})]
                    self.send_response(200)
                    self.send_header('Content-Type', 'text/event-stream')
                    self.end_headers()
                    for item in items[:2] if case.mode == 'hold' else items:
                        self.wfile.write(b'data: ' + json.dumps(item).encode() + b'\n\n')
                        self.wfile.flush()
                    if case.mode == 'hold':
                        case.release.wait(5)
                elif case.mode == 'reset':
                    return
                else:
                    message = 'fixture ' + json.dumps(body) if case.mode == 'echo' else 'fixture'
                    raw = json.dumps({'error': {'message': message}}).encode()
                    self.send_response(case.status)
                    self.send_header('Location', 'http://external.invalid/v1/chat/completions')
                    self.send_header('Retry-After', '0')
                    self.send_header('Content-Type', 'application/json')
                    self.send_header('Content-Length', str(len(raw)))
                    self.end_headers()
                    self.wfile.write(raw)

        class Server(ThreadingHTTPServer):
            daemon_threads = True

            def verify_request(self, request, address):
                case.accepted.append(address[1])
                return True

            def handle_error(self, request, address):
                # Client-side aborts are expected in cleanup cases; anything else still prints.
                if not isinstance(sys.exc_info()[1], ConnectionError):
                    super().handle_error(request, address)

        self.server = Server(('127.0.0.1', 0), Ovms)
        worker = threading.Thread(target=self.server.serve_forever, kwargs={'poll_interval': .01}, daemon=True)
        worker.start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.release = threading.Event()
        self.addCleanup(self.release.set)
        self.port = self.server.server_port

        def approve(source):
            ok = wait_for(lambda: source in self.accepted)
            self.approvals.append((source, ok))
            return ok

        self.pipe = WorkerPipe(INSTANCE, self.port, approve)
        self.channel = FakeChannel(self.pipe)
        self.manager = PLUGIN.Manager(PLUGIN.ManagerPin(PIN), self.home, channel=self.channel)
        connect = self.real_connect = socket.socket.connect
        self.allowed = {('127.0.0.1', self.port)}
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

    def client(self):
        client, expected = TRANSPORT.build_client(self.manager, timeout=5)
        self.addCleanup(client.close)
        return client, expected

    def chat(self, client, **kwargs):
        return client.chat.completions.create(model=ALIAS, messages=[{'role': 'user', 'content': 'hi'}], **kwargs)


class TransportCases(OvmsFixture):
    def test_non_streaming_tool_call_on_approved_socket(self):
        client, expected = self.client()
        self.assertEqual((expected.port, expected.model), (self.port, ALIAS))
        self.assertEqual(client.max_retries, 0)
        result = self.chat(client, tools=TOOLS)
        call, = result.choices[0].message.tool_calls
        self.assertEqual((call.id, call.function.name, json.loads(call.function.arguments)), ('call_1', 'get_weather', {'city': 'Paris'}))
        (path, headers, body, source), = self.requests
        self.assertEqual(path, '/v1/chat/completions')
        self.assertEqual((body['model'], body['tools']), (ALIAS, TOOLS))
        self.assertEqual(self.approvals, [(source, True)])
        self.assertEqual(self.accepted, [source])
        hello = b'\x01\x01' + INSTANCE.bytes_le + b'L'
        request = b'\x01\x02' + self.pipe.generation + source.to_bytes(2, 'little') + b'L'
        self.assertEqual(self.pipe.frames[-2:], [hello, request])
        self.assertTrue(all(frame[:2] != b'\x01\x02' or len(frame) == 21 for frame in self.pipe.frames))

    def test_streaming_content_and_tool_call_deltas_pass_through(self):
        client, _ = self.client()
        self.mode = 'stream'
        with self.chat(client, stream=True, tools=TOOLS) as stream:
            received = list(stream)
        self.assertEqual([item.model_dump(exclude_none=True) for item in received],
                         [openai.types.chat.ChatCompletionChunk.model_validate(item).model_dump(exclude_none=True) for item in CHUNKS])
        text = ''.join(item.choices[0].delta.content or '' for item in received)
        arguments = ''.join(call.function.arguments or '' for item in received for call in item.choices[0].delta.tool_calls or [])
        self.assertEqual((text, json.loads(arguments), received[-1].choices[0].finish_reason),
                         ('Checking weather.', {'city': 'Paris'}, 'tool_calls'))
        self.assertTrue(self.requests[0][2]['stream'])
        self.assertEqual(len(self.accepted), 1)

    def test_every_request_gets_a_new_approved_socket(self):
        client, _ = self.client()
        self.chat(client)
        self.mode = 'stream'
        with self.chat(client, stream=True) as stream:
            list(stream)
        self.assertEqual(len(set(self.accepted)), 2)
        self.assertEqual([source for source, ok in self.approvals if ok], self.accepted)
        self.assertEqual([request[3] for request in self.requests], self.accepted)

    def test_foreign_listener_receives_zero_bytes(self):
        foreign = Listener()
        self.addCleanup(foreign.close)
        self.allowed.add(('127.0.0.1', foreign.port))
        self.pipe.port = foreign.port
        self.pipe.approve = lambda source: self.approvals.append(source) or False
        client, _ = self.client()
        with self.assertRaises(openai.APIConnectionError):
            self.chat(client)
        self.assertTrue(wait_for(lambda: len(foreign.received) == 1))
        self.assertEqual(list(foreign.received.values()), [b''])
        self.assertEqual(self.approvals, foreign.accepted)
        self.assertEqual(len(self.attempts), 1)

    def test_manager_exception_or_garbage_reply_fails_closed(self):
        foreign = Listener()
        self.addCleanup(foreign.close)
        self.allowed.add(('127.0.0.1', foreign.port))
        self.pipe.port = foreign.port
        client, expected = self.client()

        def raising(source):
            raise RuntimeError('fixture secret')

        self.pipe.approve = raising
        with self.assertRaises(openai.APIConnectionError) as error:
            self.chat(client)
        self.assertNotIn('fixture secret', str(error.exception))

        class Garbage(FakeChannel):
            @contextlib.contextmanager
            def open(self, policy):
                with super().open(policy) as request:
                    yield lambda frame: request(frame) if frame[1] == 1 else b'\x01\x03' + b'\x00' * 19

        self.manager.channel = Garbage(self.pipe)
        with socket.socket() as peer:
            peer.connect(('127.0.0.1', foreign.port))
            self.assertFalse(self.manager.approve(peer, expected))
        self.assertTrue(wait_for(lambda: len(foreign.received) == 2))
        self.assertEqual(set(foreign.received.values()), {b''})

    def test_stale_generation_rejected_before_connect(self):
        client, _ = self.client()
        self.pipe.generation = uuid.uuid4().bytes_le
        with self.assertRaises(openai.APIConnectionError):
            self.chat(client)
        self.assertEqual((self.attempts, self.requests), ([], []))

    def test_generation_change_between_check_and_approval(self):
        client, _ = self.client()
        hellos = []

        def flip():
            hellos.append(1)
            if len(hellos) == 2:
                self.pipe.generation = uuid.uuid4().bytes_le

        self.pipe.on_hello = flip
        with self.assertRaises(openai.APIConnectionError):
            self.chat(client)
        self.assertEqual(len(self.attempts), 1)
        self.assertEqual(self.requests, [])
        self.assertFalse(any(frame[:2] == b'\x01\x02' for frame in self.pipe.frames))

    def test_port_or_alias_change_is_stale(self):
        client, _ = self.client()
        for change in ({'port': self.port + 1}, {'alias': 'other-model'}):
            original = dict(port=self.pipe.port, alias=self.pipe.alias)
            vars(self.pipe).update(change)
            with self.assertRaises(openai.APIConnectionError):
                self.chat(client)
            vars(self.pipe).update(original)
        self.assertEqual(self.attempts, [])

    def test_absent_manager_or_record(self):
        client, _ = self.client()
        self.channel.absent = True
        with self.assertRaises(openai.APIConnectionError):
            self.chat(client)
        self.channel.absent = False
        (self.home / MANAGER.RECORD).unlink()
        with self.assertRaises(openai.APIConnectionError):
            self.chat(client)
        with self.assertRaises(MANAGER.Unapproved):
            TRANSPORT.build_client(self.manager)
        self.assertEqual(self.attempts, [])

    def test_no_retries_on_status_or_dropped_stream(self):
        client, _ = self.client()
        self.mode = 'status'
        for self.status, error in ((500, openai.InternalServerError), (429, openai.RateLimitError), (307, openai.APIStatusError)):
            with self.assertRaises(error):
                self.chat(client)
        self.mode = 'drop'
        with self.assertRaises(httpx.RemoteProtocolError):
            with self.chat(client, stream=True) as stream:
                list(stream)
        self.assertEqual(len(self.requests), 4)
        self.assertEqual(len(self.accepted), 4)
        self.assertEqual(len(self.approvals), 4)
        self.assertEqual(len(self.attempts), 4)

    def test_proxy_environment_ignored(self):
        with patch.dict(os.environ, {'HTTP_PROXY': 'http://external.invalid:9000', 'ALL_PROXY': 'http://external.invalid:9001', 'NO_PROXY': ''}):
            client, _ = self.client()
            self.chat(client)
        self.assertEqual(self.attempts, [('127.0.0.1', self.port)])

    def test_destination_model_and_path_rejected_before_connect(self):
        client, expected = self.client()
        with self.assertRaises(openai.APIConnectionError):
            client.chat.completions.create(model='other', messages=[{'role': 'user', 'content': 'hi'}])
        with self.assertRaises(openai.APIConnectionError):
            client.completions.create(model=ALIAS, prompt='hi')
        for url in (f'http://127.0.0.1:{self.port + 1}/v1', f'http://localhost:{self.port}/v1'):
            with self.assertRaises(TRANSPORT.Rejected):
                client.with_options(base_url=url)
        client.base_url = f'http://localhost:{self.port}/v1'
        with self.assertRaises(openai.APIConnectionError):
            client.chat.completions.create(model=ALIAS, messages=[])
        direct = httpx.Client(transport=TRANSPORT.ApprovedTransport(self.manager, expected))
        self.addCleanup(direct.close)
        for url in (f'http://user@127.0.0.1:{self.port}/v1/chat/completions', f'https://127.0.0.1:{self.port}/v1/chat/completions',
                    f'http://127.0.0.1:{self.port}/v1/chat/completions/../models'):
            with self.assertRaises(TRANSPORT.Rejected):
                direct.post(url, json={'model': ALIAS})
        with self.assertRaises(TRANSPORT.Rejected):
            direct.get(f'http://127.0.0.1:{self.port}/v1/chat/completions')
        self.assertEqual((self.attempts, self.requests), ([], []))

    def test_one_shot_backend_refuses_reconnect(self):
        expected = self.manager.describe()
        backend = TRANSPORT.OneShotBackend(self.manager, expected)
        stream = backend.connect_tcp('127.0.0.1', self.port, timeout=2)
        self.addCleanup(stream.close)
        self.assertEqual(stream.get_extra_info('socket').getpeername()[1], self.port)
        with self.assertRaises(TRANSPORT.httpcore.ConnectError):
            backend.connect_tcp('127.0.0.1', self.port, timeout=2)
        for host, port in (('localhost', self.port), ('127.0.0.1', self.port + 1)):
            with self.assertRaises(TRANSPORT.httpcore.ConnectError):
                TRANSPORT.OneShotBackend(self.manager, expected).connect_tcp(host, port, timeout=2)
        self.assertEqual(len(self.attempts), 1)

    def test_sdk_retries_and_client_copies_cannot_replay(self):
        client, _ = self.client()
        check = self.enterContext(patch.object(TRANSPORT.ApprovedTransport, 'check', autospec=True,
                                               side_effect=TRANSPORT.ApprovedTransport.check))
        self.mode = 'reset'
        for options, extra, reason in (({'max_retries': 1}, None, 'Retry refused.'),
                                       ({'max_retries': 1}, {'x-stainless-retry-count': '0'}, 'Replay refused.')):
            calls = check.call_count
            with self.assertRaises(openai.APIConnectionError) as error:
                self.chat(client.with_options(**options), extra_headers=extra)
            self.assertEqual(check.call_count - calls, 2)
            self.assertEqual(str(error.exception.__cause__), reason)
        self.mode, self.status = 'status', 500
        with self.assertRaises(openai.InternalServerError):
            self.chat(client.with_options(max_retries=3))
        self.mode = 'json'
        pinned = client.with_options(default_headers={'Idempotency-Key': 'fixed'})
        self.chat(pinned)
        with self.assertRaises(openai.APIConnectionError):
            self.chat(pinned)
        plain = openai.OpenAI(api_key='ovms-local', base_url=str(client.base_url), http_client=client._client, max_retries=0)
        with self.assertRaises(openai.APIConnectionError) as error:
            self.chat(plain)
        self.assertEqual(str(error.exception.__cause__), 'Request identity required.')
        self.assertEqual(len(self.requests), 4)
        self.assertEqual(len(self.accepted), 4)
        self.assertEqual(len(self.attempts), 4)

    def test_close_aborts_active_stream_and_later_requests(self):
        client, _ = self.client()
        copy = client.with_options(timeout=5)
        self.mode = 'hold'
        received, errors = [], []
        stream = self.chat(copy, stream=True)

        def consume():
            try:
                for item in stream:
                    received.append(item)
            except Exception as exc:
                errors.append(exc)

        reader = threading.Thread(target=consume, daemon=True)
        reader.start()
        self.assertTrue(wait_for(lambda: len(received) == 2))
        started = time.monotonic()
        client.close()
        reader.join(2)
        self.assertFalse(reader.is_alive())
        self.assertLess(time.monotonic() - started, 2)
        self.assertEqual(len(received), 2)
        self.assertIsInstance(errors[0], httpx.ReadError)
        with self.assertRaises(openai.APIConnectionError):
            self.chat(copy)
        transport = TRANSPORT.ApprovedTransport(self.manager, self.manager.describe())
        transport.close()
        with self.assertRaises(TRANSPORT.httpcore.ConnectError):
            TRANSPORT.OneShotBackend(self.manager, transport.expected, transport).connect_tcp('127.0.0.1', self.port, timeout=2)
        self.assertEqual(len(self.attempts), 1)

    def test_stream_without_done_fails(self):
        client, _ = self.client()
        for self.mode in ('truncated', 'literal'):
            received = []
            with self.assertRaises(httpx.RemoteProtocolError) as error:
                with self.chat(client, stream=True) as stream:
                    received.extend(stream)
            self.assertEqual(str(error.exception), 'Event stream ended without [DONE].')
            self.assertEqual(len(received), len(CHUNKS) if self.mode == 'truncated' else 2)
        self.assertEqual(received[0].choices[0].delta.content, 'data: [DONE]')

    def capture_streams(self):
        connect, streams = TRANSPORT.OneShotBackend.connect_tcp, []

        def capture(backend, *args, **kwargs):
            streams.append(connect(backend, *args, **kwargs))
            return streams[-1]

        self.enterContext(patch.object(TRANSPORT.OneShotBackend, 'connect_tcp', capture))
        pool_close = self.enterContext(patch.object(TRANSPORT.httpcore.ConnectionPool, 'close', autospec=True,
                                                    side_effect=TRANSPORT.httpcore.ConnectionPool.close))
        return streams, pool_close

    def assert_released(self, transport, streams, pool_close, closes):
        self.assertEqual(transport._live, set())
        self.assertEqual(streams[-1].peer.fileno(), -1)
        self.assertGreater(pool_close.call_count, closes)

    def test_iteration_failures_release_pool_and_socket_without_context_manager(self):
        client, _ = self.client()
        transport = client._client._transport
        streams, pool_close = self.capture_streams()
        keys = iter(range(100))

        def raw():
            # httpx (unlike the SDK Stream) does not close a response whose iteration raised.
            request = client._client.build_request(
                'POST', f'http://127.0.0.1:{self.port}/v1/chat/completions', json={'model': ALIAS, 'stream': True, 'messages': []},
                headers={'Authorization': 'Bearer ovms-local', 'x-stainless-retry-count': '0', 'Idempotency-Key': f'raw-{next(keys)}'})
            for _ in client._client.send(request, stream=True).iter_raw():
                pass

        def sdk():
            for _ in self.chat(client, stream=True):
                pass

        for consume in (raw, sdk):
            for self.mode, error in (('truncated', httpx.RemoteProtocolError), ('literal', httpx.RemoteProtocolError),
                                     ('drop', httpx.RemoteProtocolError), ('stream', RuntimeError)):
                with self.subTest(consumer=consume.__name__, mode=self.mode):
                    closes = pool_close.call_count
                    feed = patch.object(TRANSPORT.EventStreamEnd, 'feed', side_effect=RuntimeError('fixture'))
                    with feed if error is RuntimeError else contextlib.nullcontext():
                        with self.assertRaises(error):
                            consume()
                    self.assert_released(transport, streams, pool_close, closes)
        self.assertEqual(len(streams), 8)

    def test_abandoned_body_iteration_releases_pool_and_socket(self):
        client, _ = self.client()
        transport = client._client._transport
        streams, pool_close = self.capture_streams()
        self.mode = 'hold'
        request = client._client.build_request(
            'POST', f'http://127.0.0.1:{self.port}/v1/chat/completions', json={'model': ALIAS, 'stream': True, 'messages': []},
            headers={'Authorization': 'Bearer ovms-local', 'x-stainless-retry-count': '0', 'Idempotency-Key': 'abandon'})
        parts = iter(transport.handle_request(request).stream)
        self.assertTrue(next(parts).startswith(b'data: '))
        self.assertEqual(len(transport._live), 1)
        parts.close()
        self.assert_released(transport, streams, pool_close, 0)

    def test_replay_history_is_bounded_and_never_forgets(self):
        for value in (0, -1, True, 1.5):
            with self.assertRaises(ValueError):
                TRANSPORT.ApprovedTransport(self.manager, self.manager.describe(), max_requests=value)
        client, _ = TRANSPORT.build_client(self.manager, timeout=5, max_requests=2)
        self.addCleanup(client.close)
        transport = client._client._transport
        pinned = client.with_options(default_headers={'Idempotency-Key': 'fixed'})
        with self.assertRaises(openai.APIConnectionError) as error:
            self.chat(client.with_options(default_headers={'Idempotency-Key': 'k' * 129}))
        self.assertEqual(str(error.exception.__cause__), 'Request identity rejected.')
        self.chat(pinned)
        self.chat(client)
        self.assertTrue(transport.exhausted)
        for attempt, reason in ((lambda: self.chat(pinned), 'Replay refused.'),
                                (lambda: self.chat(client), 'Request capacity exhausted; build a new client.'),
                                (lambda: self.chat(client.with_options(timeout=5)), 'Request capacity exhausted; build a new client.'),
                                (lambda: self.chat(client.with_options(default_headers={'Idempotency-Key': 'other'})),
                                 'Request capacity exhausted; build a new client.')):
            with self.assertRaises(openai.APIConnectionError) as error:
                attempt()
            self.assertEqual(str(error.exception.__cause__), reason)
        self.assertEqual(len(transport._seen), 2)
        self.assertIn('fixed', transport._seen)
        self.assertEqual(len(self.attempts), 2)
        fresh, _ = self.client()
        self.chat(fresh)
        self.assertEqual(len(self.requests), 3)

    def test_unverified_dependencies_refused_before_manager_contact(self):
        for target, name, value in ((openai, '__version__', '2.25.0'), (TRANSPORT.httpcore, '__version__', '1.0.10'),
                                    (TRANSPORT, 'MIN_PYTHON', (99, 0))):
            with self.subTest(name=name, value=value), patch.object(target, name, value):
                with self.assertRaises(RuntimeError):
                    TRANSPORT.build_client(self.manager)
        self.assertEqual((self.channel.opened, self.attempts), (0, []))
        manifest = (ROOT / 'tests' / 'requirements.txt').read_text(encoding='utf-8')
        for name, version in TRANSPORT.PINNED.items():
            self.assertIn(f'{name}=={version}', manifest)

    def test_non_placeholder_authorization_refused_and_sensitive_headers_stripped(self):
        client, _ = self.client()
        with self.assertRaises(TRANSPORT.Rejected):
            client.with_options(api_key='sk-real')
        client.api_key = 'sk-real'
        for attempt in (lambda: self.chat(client), lambda: self.chat(client.with_options(api_key='ovms-local'),
                                                                     extra_headers={'Authorization': 'Bearer sk-real'})):
            with self.assertRaises(openai.APIConnectionError) as error:
                attempt()
            self.assertEqual(str(error.exception.__cause__), 'Authorization rejected.')
        client.api_key = 'ovms-local'
        self.assertEqual(self.attempts, [])
        self.chat(client.with_options(organization='org-x', project='proj-x',
                                      default_headers={'Cookie': 'session=1', 'X-Custom': 'y'}))
        (_, headers, _, _), = self.requests
        self.assertEqual(sorted(name.lower() for name in headers), ['accept', 'accept-encoding', 'content-length', 'content-type', 'host'])
        self.assertEqual(headers['Accept-Encoding'], 'identity')

    def test_prompt_absent_from_sdk_logs_and_errors(self):
        secret = 'PROMPT-SECRET-' + uuid.uuid4().hex
        client, _ = self.client()
        with self.assertLogs(level='DEBUG') as logs:
            client.chat.completions.create(model=ALIAS, messages=[{'role': 'user', 'content': secret}])
            self.mode, self.status = 'echo', 500
            with self.assertRaises(openai.InternalServerError) as error:
                client.chat.completions.create(model=ALIAS, messages=[{'role': 'user', 'content': secret}])
            with self.assertRaises(openai.APIConnectionError) as rejected:
                client.chat.completions.create(model='other', messages=[{'role': 'user', 'content': secret}])
        self.assertIn(secret, json.dumps(self.requests[-1][2]))
        self.assertTrue(any('Request options' in line for line in logs.output))
        for text in ('\n'.join(logs.output), str(error.exception), repr(error.exception.body), error.exception.response.text,
                     str(rejected.exception), repr(rejected.exception.__cause__)):
            self.assertNotIn(secret, text)
        self.assertEqual(error.exception.message, "Error code: 500 - {'error': {'message': 'OVMS returned HTTP 500.', 'type': 'ovms_error'}}")


def upstream_to_async_client(sync_client, model):
    """Hook dispatch of Hermes 28829d1 agent/auxiliary_client.py `_to_async_client` (read from source, never executed).

    The probe-stub/Codex/Anthropic/Bedrock isinstance branches before it cannot match this client. Without the hook
    Hermes rebuilds a stock AsyncOpenAI from base_url/api_key, which would bypass approval; the fixture refuses that.
    """
    async_cls = getattr(type(sync_client), "HERMES_ASYNC_CLIENT", None)
    if callable(async_cls):
        return async_cls(sync_client), model
    raise AssertionError('Hermes would rebuild an unapproved stock AsyncOpenAI')


class Gate:
    """Fake manager connection approval that blocks (like a stuck pipe call) until released."""

    def __init__(self, result=True):
        self.entered = threading.Event()
        self.release = threading.Event()
        self.result = result
        self.sources = []

    def __call__(self, source):
        self.sources.append(source)
        self.entered.set()
        self.release.wait(10)
        return self.result


async def until(predicate, seconds=2.0):
    deadline = time.monotonic() + seconds
    while not predicate():
        if time.monotonic() > deadline:
            raise AssertionError('condition not reached')
        await asyncio.sleep(.005)


class AsyncFixture(OvmsFixture):
    def convert(self, timeout=5, **kwargs):
        client, _ = TRANSPORT.build_client(self.manager, timeout=timeout, **kwargs)
        self.addCleanup(client.close)
        aclient, model = upstream_to_async_client(client, ALIAS)
        self.assertEqual(model, ALIAS)
        return client, aclient

    def arun(self, scenario):
        async def main():
            loop = asyncio.get_running_loop()
            connect = loop.sock_connect

            async def guarded(peer, address):
                self.attempts.append(address)
                if address not in self.allowed:
                    raise AssertionError('unexpected network destination')
                return await connect(peer, address)

            loop.sock_connect = guarded
            return await scenario()

        runner = asyncio.Runner()
        # The proactor loop's internal self-pipe is a loopback socketpair, made before any request.
        with patch.object(socket.socket, 'connect', self.real_connect):
            runner.get_loop()
        with runner:
            return runner.run(main())

    async def achat(self, client, **kwargs):
        return await client.chat.completions.create(model=ALIAS, messages=[{'role': 'user', 'content': 'hi'}], **kwargs)

    def raw_ovms(self):
        listener = Listener()
        self.addCleanup(listener.close)
        self.allowed.add(('127.0.0.1', listener.port))
        self.pipe.port = listener.port
        return listener

    def gate(self, result=True):
        gate = Gate(result)
        self.addCleanup(gate.release.set)
        self.pipe.approve = gate
        return gate


class AsyncTransportCases(AsyncFixture):
    def test_upstream_hook_builds_approved_async_client_sharing_the_ledger(self):
        client, aclient = self.convert()
        self.assertIsInstance(aclient, openai.AsyncOpenAI)
        self.assertEqual((aclient.max_retries, str(aclient.base_url)), (0, f'http://127.0.0.1:{self.port}/v1/'))
        ledger = client._client._transport.ledger
        self.assertIs(aclient._client._transport.ledger, ledger)

        async def scenario():
            async with aclient:
                return await self.achat(aclient, tools=TOOLS)

        result = self.arun(scenario)
        call, = result.choices[0].message.tool_calls
        self.assertEqual((call.id, call.function.name, json.loads(call.function.arguments)), ('call_1', 'get_weather', {'city': 'Paris'}))
        (path, headers, body, source), = self.requests
        self.assertEqual((path, body['model'], body['tools']), ('/v1/chat/completions', ALIAS, TOOLS))
        self.assertEqual(self.approvals, [(source, True)])
        self.assertEqual(self.accepted, [source])
        hello = b'\x01\x01' + INSTANCE.bytes_le + b'L'
        self.assertEqual(self.pipe.frames[-2:], [hello, b'\x01\x02' + self.pipe.generation + source.to_bytes(2, 'little') + b'L'])
        self.chat(client)
        self.assertEqual(len(ledger.seen), 2)
        self.assertEqual(self.attempts, [('127.0.0.1', self.port)] * 2)

    def test_async_streaming_content_and_tool_call_deltas_pass_through(self):
        _, aclient = self.convert()
        self.mode = 'stream'

        async def scenario():
            async with aclient:
                stream = await self.achat(aclient, stream=True, tools=TOOLS)
                return [item async for item in stream]

        received = self.arun(scenario)
        self.assertEqual([item.model_dump(exclude_none=True) for item in received],
                         [openai.types.chat.ChatCompletionChunk.model_validate(item).model_dump(exclude_none=True) for item in CHUNKS])
        arguments = ''.join(call.function.arguments or '' for item in received for call in item.choices[0].delta.tool_calls or [])
        self.assertEqual((json.loads(arguments), received[-1].choices[0].finish_reason), ({'city': 'Paris'}, 'tool_calls'))
        self.assertTrue(self.requests[0][2]['stream'])
        self.assertEqual(len(self.accepted), 1)

    def test_async_denied_listener_receives_zero_bytes(self):
        foreign = self.raw_ovms()

        def raising(source):
            self.approvals.append(source)
            raise RuntimeError('fixture secret')

        for approve in (lambda source: self.approvals.append(source) or False, raising):
            self.pipe.approve = approve
            _, aclient = self.convert()

            async def scenario():
                async with aclient:
                    with self.assertRaises(openai.APIConnectionError) as error:
                        await self.achat(aclient)
                    return error.exception

            self.assertNotIn('fixture secret', str(self.arun(scenario)))
        self.assertTrue(wait_for(lambda: len(foreign.received) == 2))
        self.assertEqual(list(foreign.received.values()), [b'', b''])
        self.assertEqual(self.approvals, foreign.accepted)
        self.assertEqual(len(self.attempts), 2)

    def test_async_stale_generation_before_connect_and_before_approval(self):
        _, aclient = self.convert()
        self.pipe.generation = uuid.uuid4().bytes_le

        async def stale():
            async with aclient:
                with self.assertRaises(openai.APIConnectionError) as error:
                    await self.achat(aclient)
                self.assertEqual(str(error.exception.__cause__), 'Approved generation changed.')

        self.arun(stale)
        self.assertEqual((self.attempts, self.requests), ([], []))
        _, aclient = self.convert()
        hellos = []

        def flip():
            hellos.append(1)
            if len(hellos) == 2:
                self.pipe.generation = uuid.uuid4().bytes_le

        self.pipe.on_hello = flip

        async def between():
            async with aclient:
                with self.assertRaises(openai.APIConnectionError):
                    await self.achat(aclient)

        self.arun(between)
        self.assertEqual((len(self.attempts), self.requests), (1, []))
        self.assertFalse(any(frame[:2] == b'\x01\x02' for frame in self.pipe.frames))

    def test_concurrent_async_and_sync_requests_each_get_an_approved_socket(self):
        client, aclient = self.convert()

        async def scenario():
            async with aclient:
                return await asyncio.gather(*(self.achat(aclient) for _ in range(6)),
                                            *(asyncio.to_thread(self.chat, client) for _ in range(2)))

        results = self.arun(scenario)
        self.assertEqual(len(results), 8)
        self.assertEqual(len(set(self.accepted)), 8)
        self.assertEqual(sorted(source for source, ok in self.approvals if ok), sorted(self.accepted))
        self.assertEqual(sorted(request[3] for request in self.requests), sorted(self.accepted))
        self.assertEqual(len(client._client._transport.ledger.seen), 8)

    def test_async_retries_and_replays_across_sync_and_async_refused(self):
        client, aclient = self.convert()
        original, checks = TRANSPORT.AsyncApprovedTransport.check, []

        async def counted(transport, request, *args):
            checks.append(request.headers.get('x-stainless-retry-count'))
            return await original(transport, request, *args)

        self.enterContext(patch.object(TRANSPORT.AsyncApprovedTransport, 'check', counted))
        self.chat(client.with_options(default_headers={'Idempotency-Key': 'fixed'}))

        async def scenario():
            async with aclient:
                self.mode = 'reset'
                for options, extra, reason in (({'max_retries': 1}, None, 'Retry refused.'),
                                               ({'max_retries': 1}, {'x-stainless-retry-count': '0'}, 'Replay refused.')):
                    with self.assertRaises(openai.APIConnectionError) as error:
                        await self.achat(aclient.with_options(**options), extra_headers=extra)
                    self.assertEqual(str(error.exception.__cause__), reason)
                self.mode, self.status = 'echo', 500
                with self.assertRaises(openai.InternalServerError) as error:
                    await self.achat(aclient.with_options(max_retries=3))
                self.assertNotIn('"hi"', str(error.exception))
                self.mode = 'json'
                with self.assertRaises(openai.APIConnectionError) as error:
                    await self.achat(aclient.with_options(default_headers={'Idempotency-Key': 'fixed'}))
                self.assertEqual(str(error.exception.__cause__), 'Replay refused.')

        self.arun(scenario)
        self.assertEqual(checks, ['0', '1', '0', '0', '0', '0'])
        self.assertEqual(len(self.requests), 4)
        self.assertEqual(len(self.attempts), 4)

    def test_cancelled_during_approval_late_approval_sends_zero_bytes(self):
        listener = self.raw_ovms()
        gate = self.gate(True)
        _, aclient = self.convert()
        slots = TRANSPORT._SLOTS

        async def scenario():
            task = asyncio.ensure_future(self.achat(aclient))
            await until(gate.entered.is_set)
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task
            self.assertEqual((slots.active, aclient._client._transport._live), (1, set()))
            gate.release.set()
            await until(lambda: slots.active == 0)
            await aclient.close()

        self.arun(scenario)
        self.assertTrue(wait_for(lambda: len(listener.received) == 1))
        self.assertEqual(list(listener.received.values()), [b''])
        self.assertEqual(gate.sources, listener.accepted)
        self.assertEqual(self.pipe.frames[-1][:2], b'\x01\x02')

    def test_blocked_manager_releases_caller_at_timeout_and_bounds_stalled_threads(self):
        listener = self.raw_ovms()
        gate = self.gate(True)
        _, aclient = self.convert(timeout=.3)
        slots, limit = TRANSPORT._SLOTS, TRANSPORT.MAX_MANAGER_THREADS

        async def scenario():
            for _ in range(limit):
                started = time.monotonic()
                with self.assertRaises(openai.APITimeoutError):
                    await self.achat(aclient)
                self.assertLess(time.monotonic() - started, 2)
            self.assertEqual(slots.active, limit)
            attempts = len(self.attempts)
            with self.assertRaises(openai.APIConnectionError) as error:
                await self.achat(aclient)
            self.assertEqual(str(error.exception.__cause__), 'Manager calls saturated; refused.')
            self.assertEqual(len(self.attempts), attempts)
            gate.release.set()
            await until(lambda: slots.active == 0)
            await aclient.close()

        self.arun(scenario)
        self.assertTrue(wait_for(lambda: len(listener.received) == limit))
        self.assertEqual(set(listener.received.values()), {b''})
        self.assertEqual(len(gate.sources), limit)

    def test_close_aborts_manager_wait_and_active_stream(self):
        client, aclient = self.convert()
        self.mode = 'hold'
        transport = aclient._client._transport

        async def stream_then_close():
            stream = await self.achat(aclient, stream=True)
            received = []

            async def consume():
                async for item in stream:
                    received.append(item)

            task = asyncio.ensure_future(consume())
            await until(lambda: len(received) == 2)
            started = time.monotonic()
            await aclient.close()
            with self.assertRaises(httpx.ReadError):
                await asyncio.wait_for(task, 2)
            self.assertLess(time.monotonic() - started, 2)
            self.assertEqual(transport._live, set())
            with self.assertRaises(openai.APIConnectionError):
                await self.achat(aclient)

        self.arun(stream_then_close)
        self.assertEqual(len(self.requests), 1)
        listener = self.raw_ovms()
        gate = self.gate(True)
        _, aclient = self.convert()
        slots = TRANSPORT._SLOTS

        async def close_during_approval():
            task = asyncio.ensure_future(self.achat(aclient))
            await until(gate.entered.is_set)
            started = time.monotonic()
            await aclient.close()
            with self.assertRaises(openai.APIConnectionError):
                await asyncio.wait_for(task, 2)
            self.assertLess(time.monotonic() - started, 2)
            self.assertEqual(slots.active, 1)
            gate.release.set()
            await until(lambda: slots.active == 0)

        self.arun(close_during_approval)
        self.assertTrue(wait_for(lambda: len(listener.received) == 1))
        self.assertEqual(list(listener.received.values()), [b''])

    def test_async_iteration_failures_release_pool_and_socket(self):
        _, aclient = self.convert()
        transport = aclient._client._transport
        connect, streams = TRANSPORT.AsyncOneShotBackend.connect_tcp, []

        async def capture(backend, *args, **kwargs):
            streams.append(await connect(backend, *args, **kwargs))
            return streams[-1]

        self.enterContext(patch.object(TRANSPORT.AsyncOneShotBackend, 'connect_tcp', capture))
        keys = iter(range(100))

        async def raw():
            request = aclient._client.build_request(
                'POST', f'http://127.0.0.1:{self.port}/v1/chat/completions', json={'model': ALIAS, 'stream': True, 'messages': []},
                headers={'Authorization': 'Bearer ovms-local', 'x-stainless-retry-count': '0', 'Idempotency-Key': f'raw-{next(keys)}'})
            async for _ in (await aclient._client.send(request, stream=True)).aiter_raw():
                pass

        async def sdk():
            async for _ in await self.achat(aclient, stream=True):
                pass

        async def scenario():
            for consume in (raw, sdk):
                for self.mode in ('truncated', 'literal', 'drop'):
                    with self.subTest(consumer=consume.__name__, mode=self.mode):
                        with self.assertRaises(httpx.RemoteProtocolError):
                            await consume()
                        self.assertEqual(transport._live, set())
                        self.assertEqual(streams[-1].pending.peer.fileno(), -1)
            await aclient.close()

        self.arun(scenario)
        self.assertEqual(len(streams), 6)

    def test_async_client_is_bound_to_its_first_event_loop(self):
        _, aclient = self.convert()

        async def once():
            return await self.achat(aclient)

        self.arun(once)
        with self.assertRaises(openai.APIConnectionError) as error:
            self.arun(once)
        self.assertEqual(str(error.exception.__cause__), 'Async client is bound to another event loop.')
        self.assertEqual(len(self.requests), 1)

    def test_conversion_refuses_anything_but_an_unmodified_approved_client(self):
        client, _ = self.convert()
        opened = self.channel.opened
        with self.assertRaises(TypeError):
            TRANSPORT.build_async_client(openai.OpenAI(api_key='ovms-local', base_url=str(client.base_url), http_client=client._client))
        stock = httpx.Client()
        self.addCleanup(stock.close)
        with self.assertRaises(TRANSPORT.Rejected):
            upstream_to_async_client(client.with_options(http_client=stock), ALIAS)
        with patch.object(openai, '__version__', '2.25.0'), self.assertRaises(RuntimeError):
            upstream_to_async_client(client, ALIAS)
        client.base_url, client.api_key = 'http://localhost:1/v1', 'sk-real'
        moved, _ = upstream_to_async_client(client, ALIAS)
        self.assertEqual((str(moved.base_url), moved.api_key), (f'http://127.0.0.1:{self.port}/v1/', 'ovms-local'))
        closed, _ = TRANSPORT.build_client(self.manager, timeout=5)
        closed.close()
        with self.assertRaises(RuntimeError):
            upstream_to_async_client(closed, ALIAS)
        self.assertEqual(self.channel.opened, opened + 1)
        self.assertEqual(self.attempts, [])

    def test_async_destination_model_and_credentials_refused_before_connect(self):
        _, aclient = self.convert()

        async def scenario():
            async with aclient:
                for options in ({'api_key': 'sk-real'}, {'base_url': f'http://localhost:{self.port}/v1'}):
                    with self.assertRaises(TRANSPORT.Rejected):
                        aclient.with_options(**options)
                for attempt, reason in ((lambda: self.achat(aclient, extra_headers={'Authorization': 'Bearer sk-real'}),
                                         'Authorization rejected.'),
                                        (lambda: aclient.chat.completions.create(model='other', messages=[]),
                                         'Model does not match approved alias.')):
                    with self.assertRaises(openai.APIConnectionError) as error:
                        await attempt()
                    self.assertEqual(str(error.exception.__cause__), reason)
                self.assertEqual(self.attempts, [])
                await self.achat(aclient.with_options(organization='org-x', project='proj-x',
                                                      default_headers={'Cookie': 'session=1', 'X-Custom': 'y'}))

        self.arun(scenario)
        (_, headers, _, _), = self.requests
        self.assertEqual(sorted(name.lower() for name in headers), ['accept', 'accept-encoding', 'content-length', 'content-type', 'host'])


class AdversarialCases(AsyncFixture):
    """Reproductions of the adversarial review findings; each failed (or bypassed approval) before the fix."""

    def in_thread(self, scenario):
        outcome = {}

        def target():
            try:
                outcome['result'] = self.arun(scenario)
            except BaseException as exc:
                outcome['error'] = exc

        thread = threading.Thread(target=target, daemon=True)
        thread.start()
        return thread, outcome

    def joined(self, thread, outcome, seconds=5):
        thread.join(seconds)
        self.assertFalse(thread.is_alive())
        if 'error' in outcome:
            raise outcome['error']
        return outcome.get('result')

    def new_loop(self):
        with patch.object(socket.socket, 'connect', self.real_connect):
            loop = asyncio.new_event_loop()
        self.addCleanup(loop.close)
        connect = loop.sock_connect

        async def guarded(peer, address):
            self.attempts.append(address)
            if address not in self.allowed:
                raise AssertionError('unexpected network destination')
            return await connect(peer, address)

        loop.sock_connect = guarded
        return loop

    # (1) Copies and constructions cannot swap the transport, endpoint or credentials.
    def test_copies_cannot_replace_transport_endpoint_or_credentials(self):
        stock_listener = Listener()
        self.addCleanup(stock_listener.close)
        self.allowed.add(('127.0.0.1', stock_listener.port))
        client, aclient = self.convert()
        secret = 'sk-SECRET-' + uuid.uuid4().hex
        other = f'http://127.0.0.1:{stock_listener.port}/v1'
        stock, astock = httpx.Client(), httpx.AsyncClient()
        self.addCleanup(stock.close)
        for target, http in ((client, stock), (aclient, astock)):
            for options in ({'http_client': http}, {'http_client': http, 'api_key': secret, 'base_url': other},
                            {'base_url': other}, {'api_key': secret}, {'api_key': lambda: secret},
                            {'websocket_base_url': f'ws://127.0.0.1:{stock_listener.port}/v1'}):
                for method in ('with_options', 'copy'):
                    with self.subTest(client=type(target).__name__, method=method, options=sorted(options)):
                        with self.assertRaises(TRANSPORT.Rejected):
                            getattr(target, method)(**options)

        class Subclassed(httpx.Client):
            pass

        approved = client._client._transport
        mounted = httpx.Client(transport=approved, mounts={'all://': httpx.HTTPTransport()})
        for http in (stock, Subclassed(transport=approved), mounted):
            with self.assertRaises(TRANSPORT.Rejected):
                type(client)(api_key='ovms-local', base_url=f'http://127.0.0.1:{self.port}/v1', http_client=http)
        with patch.dict(os.environ, {'OPENAI_BASE_URL': other, 'OPENAI_API_KEY': secret}), self.assertRaises(TRANSPORT.Rejected):
            type(client)(http_client=client._client)
        with self.assertRaises(TRANSPORT.Rejected):
            type(aclient)(api_key='ovms-local', base_url=f'http://127.0.0.1:{self.port}/v1', http_client=astock)
        for target in (client, aclient):
            for resource in ('realtime', 'beta', 'responses'):
                self.assertFalse(hasattr(target, resource))
        self.chat(client.with_options(http_client=client._client, timeout=5))
        self.chat(client.copy())
        self.assertEqual(len(self.requests), 2)
        time.sleep(.1)
        self.assertEqual((stock_listener.accepted, stock_listener.received), ([], {}))
        self.assertNotIn(('127.0.0.1', stock_listener.port), self.attempts)

    # (2) Closing the sync client revokes its async twins on their owning loops.
    def test_sync_close_aborts_twin_stream_on_loop_in_another_thread(self):
        client, aclient = self.convert()
        self.mode = 'hold'
        twin = aclient._client._transport
        holding = threading.Event()

        async def scenario():
            stream = await self.achat(aclient, stream=True)
            received = []

            async def consume():
                async for item in stream:
                    received.append(item)

            task = asyncio.ensure_future(consume())
            await until(lambda: len(received) == 2)
            holding.set()
            with self.assertRaises(httpx.ReadError):
                await asyncio.wait_for(task, 2)
            self.assertEqual(twin._live, set())
            attempts = len(self.attempts)
            with self.assertRaises(openai.APIConnectionError) as error:
                await self.achat(aclient)
            self.assertEqual(str(error.exception.__cause__), 'Transport closed.')
            self.assertEqual(len(self.attempts), attempts)
            return time.monotonic()

        thread, outcome = self.in_thread(scenario)
        self.assertTrue(holding.wait(5))
        started = time.monotonic()
        client.close()
        self.assertLess(self.joined(thread, outcome) - started, 2)
        self.assertTrue(twin.closed and client._client._transport.ledger.revoked)
        with self.assertRaises(RuntimeError):
            TRANSPORT.build_async_client(client)
        self.assertEqual(len(self.requests), 1)

    def test_sync_close_aborts_twin_manager_wait_and_late_approval_sends_zero_bytes(self):
        listener = self.raw_ovms()
        gate = self.gate(True)
        client, aclient = self.convert()

        async def scenario():
            with self.assertRaises(openai.APIConnectionError):
                await self.achat(aclient)
            return time.monotonic()

        thread, outcome = self.in_thread(scenario)
        self.assertTrue(gate.entered.wait(5))
        started = time.monotonic()
        client.close()
        self.assertLess(self.joined(thread, outcome) - started, 2)
        gate.release.set()
        self.assertTrue(wait_for(lambda: TRANSPORT._SLOTS.active == 0))
        self.assertTrue(wait_for(lambda: len(listener.received) == 1))
        self.assertEqual(list(listener.received.values()), [b''])

    def test_sync_close_with_twin_on_stopped_or_closed_loop(self):
        self.mode = 'hold'
        for state in ('stopped', 'closed'):
            with self.subTest(state=state):
                client, aclient = self.convert()
                twin = aclient._client._transport
                loop = self.new_loop()

                async def open_stream():
                    parts = (await self.achat(aclient, stream=True)).__aiter__()
                    await parts.__anext__()
                    await parts.__anext__()
                    return parts

                parts = loop.run_until_complete(open_stream())
                pending, = twin._live
                if state == 'closed':
                    loop.close()
                client.close()
                self.assertEqual(twin._live, set())
                if state == 'stopped':
                    # The abort is queued for the owning loop; the socket is already shut down.
                    with self.assertRaises(httpx.ReadError):
                        loop.run_until_complete(asyncio.wait_for(parts.__anext__(), 2))
                    loop.run_until_complete(parts.aclose())
                else:
                    self.assertEqual(pending.peer.fileno(), -1)
                with self.assertRaises(openai.APIConnectionError):
                    self.chat(client)

    def test_revoked_stream_on_closed_loop_leaves_no_orphaned_asyncio_objects(self):
        self.mode = 'hold'
        client, aclient = self.convert()
        twin = aclient._client._transport
        loop = self.new_loop()

        async def open_stream():
            parts = (await self.achat(aclient, stream=True)).__aiter__()
            await parts.__anext__()
            return parts

        parts = loop.run_until_complete(open_stream())
        pending, = twin._live
        peer = pending.peer
        loop.close()
        # Collect earlier tests' garbage first so only this stream's objects can warn below.
        gc.collect()
        with warnings.catch_warnings(record=True) as caught:
            warnings.simplefilter('always')
            client.close()
            self.assertEqual((twin._live, peer.fileno()), (set(), -1))
            del parts, pending
            gc.collect()
        self.assertEqual([str(w.message) for w in caught if issubclass(w.category, ResourceWarning)], [])

    # (3) Manager threads are capped before start; a failed start frees its slot.
    def test_concurrent_stalled_calls_never_exceed_thread_cap(self):
        listener = self.raw_ovms()
        gate = self.gate(False)
        _, aclient = self.convert()
        slots, limit = TRANSPORT._SLOTS, TRANSPORT.MAX_MANAGER_THREADS
        acquire, peak = slots.acquire, [0]

        def tracking():
            token = acquire()
            peak[0] = max(peak[0], slots.active)
            return token

        self.enterContext(patch.object(slots, 'acquire', tracking))
        count = limit + 4

        async def scenario():
            tasks = [asyncio.ensure_future(self.achat(aclient)) for _ in range(count)]
            await until(lambda: len(gate.sources) == limit and sum(task.done() for task in tasks) == count - limit, 3)
            self.assertEqual(slots.active, limit)
            for task in tasks:
                if task.done():
                    self.assertIsInstance(task.exception(), openai.APIConnectionError)
                    self.assertEqual(str(task.exception().__cause__), 'Manager calls saturated; refused.')
            gate.release.set()
            for task in tasks:
                with self.assertRaises(openai.APIConnectionError):
                    await task
            await until(lambda: slots.active == 0)
            await aclient.close()

        self.arun(scenario)
        self.assertLessEqual(peak[0], limit)
        self.assertEqual(len(gate.sources), limit)
        self.assertTrue(wait_for(lambda: len(listener.received) == len(listener.accepted)))
        self.assertEqual(set(listener.received.values()), {b''})

    def failing_threads(self, fail, after_start=False):
        """Patch for the transport's Thread whose numbered start() calls raise (optionally after starting)."""
        starts = []

        class Thread(threading.Thread):
            def start(self):
                starts.append(self)
                if len(starts) in fail:
                    if after_start:
                        super().start()
                    raise RuntimeError("can't start new thread")
                super().start()

        return patch.object(TRANSPORT, 'threading', types.SimpleNamespace(Thread=Thread)), starts

    def test_thread_start_failure_releases_slot_and_fails_closed(self):
        _, aclient = self.convert()
        ledger, slots, limit = aclient._client._transport.ledger, TRANSPORT._SLOTS, TRANSPORT.MAX_MANAGER_THREADS

        async def describe_fails():
            failing, _ = self.failing_threads(range(1, 100))
            with failing:
                for _ in range(limit + 2):
                    with self.assertRaises(openai.APIConnectionError) as error:
                        await self.achat(aclient)
                    self.assertEqual(str(error.exception.__cause__), 'Manager-approved endpoint unavailable.')
                    self.assertEqual(slots.active, 0)
            self.assertEqual((self.attempts, ledger.seen), ([], set()))
            await self.achat(aclient)

        self.arun(describe_fails)
        self.assertEqual(len(self.requests), 1)
        listener = self.raw_ovms()
        _, aclient = self.convert()
        ledger = aclient._client._transport.ledger

        async def approve_fails():
            failing, starts = self.failing_threads({2})
            with failing:
                with self.assertRaises(openai.APIConnectionError):
                    await self.achat(aclient)
            self.assertEqual(len(starts), 2)
            self.assertEqual((slots.active, aclient._client._transport._live, len(ledger.seen)), (0, set(), 1))
            await aclient.close()

        self.arun(approve_fails)
        self.assertTrue(wait_for(lambda: len(listener.received) == 1))
        self.assertEqual(list(listener.received.values()), [b''])

    def test_thread_start_raising_after_start_never_double_releases(self):
        listener = self.raw_ovms()
        _, aclient = self.convert()
        slots, limit = TRANSPORT._SLOTS, TRANSPORT.MAX_MANAGER_THREADS

        async def scenario():
            failing, starts = self.failing_threads(range(1, 100), after_start=True)
            with failing:
                for _ in range(limit + 2):
                    with self.assertRaises(openai.APIConnectionError):
                        await self.achat(aclient)
                    # A double release would leave the count negative and never reach 0.
                    await until(lambda: slots.active == 0)
            self.assertEqual(len(starts), limit + 2)
            await aclient.close()

        self.arun(scenario)
        self.assertEqual(slots.active, 0)
        self.assertEqual(listener.accepted, [])

    def test_late_approval_racing_cancellation_sends_zero_bytes(self):
        listener = self.raw_ovms()
        gate = self.gate(True)
        _, aclient = self.convert()

        async def scenario():
            task = asyncio.ensure_future(self.achat(aclient))
            await until(gate.entered.is_set)
            gate.release.set()
            # Block the loop until the approval returned True and its delivery is queued, then cancel.
            self.assertTrue(wait_for(lambda: TRANSPORT._SLOTS.active == 0))
            time.sleep(.05)
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task
            self.assertEqual(aclient._client._transport._live, set())
            await aclient.close()

        self.arun(scenario)
        self.assertTrue(wait_for(lambda: len(listener.received) == 1))
        self.assertEqual(list(listener.received.values()), [b''])
        self.assertEqual(self.pipe.frames[-1][:2], b'\x01\x02')

    # (4) Host, Accept, Content-Type and framing are fixed; a foreign Host or body type is refused.
    def test_request_headers_validated_and_overwritten(self):
        client, aclient = self.convert()
        for headers, reason in (({'Host': 'evil.invalid'}, 'Request destination rejected.'),
                                ({'Host': f'127.0.0.1:{self.port + 1}'}, 'Request destination rejected.'),
                                ({'Content-Type': 'text/plain'}, 'Request body rejected.')):
            with self.subTest(headers=headers), self.assertRaises(openai.APIConnectionError) as error:
                self.chat(client, extra_headers=headers)
            self.assertEqual(str(error.exception.__cause__), reason)
        self.assertEqual(self.attempts, [])
        loose = {'Accept': 'text/html', 'Accept-Encoding': 'gzip', 'Content-Type': 'application/json; charset=utf-8'}
        self.chat(client, extra_headers=loose)
        body = json.dumps({'model': ALIAS, 'messages': []}).encode()
        request = client._client.build_request(
            'POST', f'http://127.0.0.1:{self.port}/v1/chat/completions', content=iter([body[:5], body[5:]]),
            headers={'Authorization': 'Bearer ovms-local', 'x-stainless-retry-count': '0', 'Idempotency-Key': 'chunked',
                     'Content-Type': 'application/json'})
        self.assertEqual(request.headers['Transfer-Encoding'], 'chunked')
        self.assertEqual(client._client.send(request).status_code, 200)

        async def scenario():
            async with aclient:
                with self.assertRaises(openai.APIConnectionError) as error:
                    await self.achat(aclient, extra_headers={'Host': 'evil.invalid'})
                self.assertEqual(str(error.exception.__cause__), 'Request destination rejected.')
                await self.achat(aclient, extra_headers=loose)

        self.arun(scenario)
        self.assertEqual(len(self.requests), 3)
        for _, headers, _, _ in self.requests:
            self.assertEqual(sorted(name.lower() for name in headers), ['accept', 'accept-encoding', 'content-length', 'content-type', 'host'])
            self.assertEqual((headers['Host'], headers['Accept'], headers['Content-Type'], headers['Accept-Encoding']),
                             (f'127.0.0.1:{self.port}', 'application/json', 'application/json', 'identity'))
        self.assertEqual(self.requests[1][2], {'model': ALIAS, 'messages': []})

    # (5) Capacity is consumed only by requests that attempted a connect; nothing is replayed.
    def test_pre_connect_failures_do_not_consume_capacity_and_never_permit_replay(self):
        client, _ = TRANSPORT.build_client(self.manager, timeout=5, max_requests=2)
        self.addCleanup(client.close)
        ledger = client._client._transport.ledger
        pinned = client.with_options(default_headers={'Idempotency-Key': 'fixed'})
        with self.assertRaises(openai.APIConnectionError):
            pinned.chat.completions.create(model='other', messages=[])
        with self.assertRaises(openai.APIConnectionError):
            self.chat(pinned, extra_headers={'Host': 'evil.invalid'})
        self.channel.absent = True
        with self.assertRaises(openai.APIConnectionError):
            self.chat(pinned)
        self.channel.absent = False
        generation, self.pipe.generation = self.pipe.generation, uuid.uuid4().bytes_le
        with self.assertRaises(openai.APIConnectionError):
            self.chat(pinned)
        self.pipe.generation = generation
        self.assertEqual((ledger.seen, self.attempts), (set(), []))
        approve, self.pipe.approve = self.pipe.approve, lambda source: False
        denied = client.with_options(default_headers={'Idempotency-Key': 'denied'})
        with self.assertRaises(openai.APIConnectionError):
            self.chat(denied)
        self.pipe.approve = approve
        self.assertEqual(ledger.seen, {'denied'})
        with self.assertRaises(openai.APIConnectionError) as error:
            self.chat(denied)
        self.assertEqual(str(error.exception.__cause__), 'Replay refused.')
        self.chat(pinned)
        for attempt, reason in ((lambda: self.chat(pinned), 'Replay refused.'),
                                (lambda: self.chat(client), 'Request capacity exhausted; build a new client.')):
            with self.assertRaises(openai.APIConnectionError) as error:
                attempt()
            self.assertEqual(str(error.exception.__cause__), reason)
        self.assertEqual((ledger.seen, len(self.requests)), ({'denied', 'fixed'}, 1))

    def test_pending_reservation_refuses_concurrent_duplicate(self):
        _, aclient = self.convert()
        ledger = aclient._client._transport.ledger
        blocked, release = threading.Event(), threading.Event()

        def stuck():
            blocked.set()
            release.wait(5)
            raise RuntimeError('fixture')

        pinned = aclient.with_options(default_headers={'Idempotency-Key': 'dup'})

        async def scenario():
            with patch.object(self.manager, 'describe', stuck):
                task = asyncio.ensure_future(self.achat(pinned))
                await until(blocked.is_set)
                with self.assertRaises(openai.APIConnectionError) as error:
                    await self.achat(pinned)
                self.assertEqual(str(error.exception.__cause__), 'Replay refused.')
                release.set()
                with self.assertRaises(openai.APIConnectionError):
                    await task
            self.assertEqual(ledger.seen, set())
            await self.achat(pinned)
            with self.assertRaises(openai.APIConnectionError) as error:
                await self.achat(pinned)
            self.assertEqual(str(error.exception.__cause__), 'Replay refused.')
            await aclient.close()

        self.arun(scenario)
        self.assertEqual(len(self.requests), 1)


class EventStreamCases(unittest.TestCase):
    """EventStreamEnd against the SDK's own SSEDecoder over every two-way split, byte-by-byte and random splits."""

    CASES = [
        (b'data: [DONE]\n\n', True), (b'data:[DONE]\r\n\r\n', True), (b'data: [DONE]\r\r', True),
        (b'data: [DONE]\n\r\n', True), (b'data: [DONE]x\n\n', True), (b'event: e\ndata: [DONE]\n\n', True),
        (b'id: 1\n\ndata: [DONE]\n\n', True), (b'data: a\r\n\rdata: [DONE]\n\n', True),
        (b'data: ' + b'a' * 100 + b'\n\ndata: [DONE]\r\n\r\n', True),
        (b'data: [DONE]', False), (b'data: [DONE]\n', False), (b'data: [DONE]\r\n', False), (b'data: [DONE]\r', False),
        (b'data: {"content":"data: [DONE]"}\n\n', False), (b'data: {"c":"\\n\\ndata: [DONE]\\n\\n"}\n\n', False),
        (b': [DONE]\n\n', False), (b'event: [DONE]\n\n', False), (b'data:  [DONE]\n\n', False), (b'Data: [DONE]\n\n', False),
        (b'data [DONE]\n\n', False), (b'xdata: [DONE]\n\n', False), (b'data: x\ndata: [DONE]\n\n', False),
        (b'data: [DON\ndata: E]\n\n', False), (b'\xef\xbb\xbfdata: [DONE]\n\n', False), (b'data\n\n', False),
        (b'data: {}\n\ndata: [DO', False), (b'data: {}\r\ndata: [DONE]\r\n', False),
    ]

    @staticmethod
    def sdk_done(parts):
        from openai._streaming import SSEDecoder
        return any(event.data.startswith('[DONE]') for event in SSEDecoder().iter_bytes(iter(parts)))

    @staticmethod
    def scanned(parts):
        scanner = TRANSPORT.EventStreamEnd()
        for part in parts:
            scanner.feed(part)
        return scanner.done

    def test_matches_sdk_decoder_under_fragmentation(self):
        import random
        rng = random.Random(4242)
        for raw, expected in self.CASES:
            splits = [[raw[:index], raw[index:]] for index in range(len(raw) + 1)]
            splits.append([raw[index:index + 1] for index in range(len(raw))])
            for _ in range(50):
                cuts = sorted(rng.sample(range(1, len(raw)), min(len(raw) - 1, rng.randint(1, 6))))
                splits.append([raw[start:end] for start, end in zip([0] + cuts, cuts + [len(raw)])])
            for parts in splits:
                with self.subTest(raw=raw, parts=parts):
                    self.assertEqual(self.sdk_done(parts), expected)
                    self.assertEqual(self.scanned(parts), expected)

    def test_memory_is_bounded(self):
        scanner = TRANSPORT.EventStreamEnd()
        scanner.feed(b'data: ' + b'x' * 1_000_000)
        self.assertLessEqual(len(scanner._line), 12)
        scanner.feed(b'\n\ndata: [DONE]\n\n')
        self.assertTrue(scanner.done)


class ManagerCases(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.pipe = WorkerPipe(INSTANCE, 8000, lambda source: True)
        self.channel = FakeChannel(self.pipe)
        self.manager = PLUGIN.Manager(PLUGIN.ManagerPin(PIN), self.home, channel=self.channel)

    def test_pin_required_and_validated(self):
        for value in ('AB' * 32, 'ab' * 31, '', None):
            with self.assertRaises(ValueError):
                PLUGIN.ManagerPin(value)
        with self.assertRaises(ValueError):
            PLUGIN.ManagerPin(PIN, 'relative.exe')
        with self.assertRaises(TypeError):
            PLUGIN.Manager(PIN, self.home)

    def test_rejected_records_never_open_the_channel(self):
        variants = [dict(sha256='cd' * 32), dict(service='whisper'), dict(service=...), dict(worker=os.getpid() + 1),
                    dict(version=2), dict(pid=True), dict(created=0), dict(image='relative.exe'),
                    dict(instance=INSTANCE.hex.upper()), dict(instance='not-a-guid'), dict(extra=1)]
        for changes in variants:
            with self.subTest(changes=changes):
                write_record(self.home, **changes)
                with self.assertRaises(MANAGER.Unapproved):
                    self.manager.describe()
        (self.home / MANAGER.RECORD).write_bytes(b'{' + b' ' * 4096 + b'}')
        with self.assertRaises(MANAGER.Unapproved):
            self.manager.describe()
        (self.home / MANAGER.RECORD).write_bytes(b'[')
        with self.assertRaises(MANAGER.Unapproved):
            self.manager.describe()
        (self.home / MANAGER.RECORD).unlink()
        with self.assertRaises(MANAGER.Unapproved):
            self.manager.describe()
        write_record(self.home)
        (self.home / 'ovms-worker-enrollment.json').write_text('{}')
        pinned = PLUGIN.Manager(PLUGIN.ManagerPin(PIN, r'C:\other\manager.exe'), self.home, channel=self.channel)
        with self.assertRaises(MANAGER.Unapproved):
            pinned.describe()
        self.assertEqual(self.channel.opened, 0)

    def test_tagged_frames_and_description(self):
        write_record(self.home)
        description = self.manager.describe()
        self.assertEqual(description, PLUGIN.Description(self.pipe.generation, 8000, ALIAS))
        self.assertEqual(self.pipe.frames, [b'\x01\x01' + INSTANCE.bytes_le + b'L'])

    def test_malformed_descriptions(self):
        good = b'\x01\x01' + bytes(16) + (8000).to_bytes(2, 'little') + bytes([len(ALIAS)]) + ALIAS.encode()
        for payload in (good[:21], good + b'x', b'\x01\x02' + good[2:], good[:18] + b'\x00\x00' + good[20:],
                        good[:21] + b'\xff' * len(ALIAS), good[:20] + b'\x01-', good[:20] + bytes([129]) + b'a' * 129, 'text'):
            with self.assertRaises(MANAGER.Unapproved):
                MANAGER.describe_reply(payload)
        self.assertEqual(MANAGER.describe_reply(good).model, ALIAS)

    def test_approve_requires_matching_connected_loopback_socket(self):
        write_record(self.home)
        expected = self.manager.describe()
        with socket.socket() as unconnected:
            self.assertFalse(self.manager.approve(unconnected, expected))
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as datagram:
            self.assertFalse(self.manager.approve(datagram, expected))
        self.assertFalse(self.manager.approve(object(), expected))
        with socket.socket() as unconnected:
            self.assertFalse(self.manager.approve(unconnected, None))
        self.assertEqual(self.channel.opened, 1)

    def test_factory_disabled_and_register_inert(self):
        self.assertFalse(PLUGIN.ENABLED)
        with self.assertRaises(PLUGIN.FactoryDisabled):
            PLUGIN.create_client(api_key='x', base_url='http://127.0.0.1:8000/v1')

        class Context:
            def __getattr__(self, name):
                raise AssertionError(f'unexpected registration {name}')

        self.assertIsNone(PLUGIN.register(Context()))


@unittest.skipUnless(os.name == 'nt', 'Windows named pipes')
class PipeChannelCases(unittest.TestCase):
    """Real ctypes client against an in-process named-pipe server modelling WorkerPipe."""

    def setUp(self):
        from ctypes import wintypes
        self.kernel = kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.GetCurrentProcess.restype = wintypes.HANDLE
        kernel.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(ctypes.c_ulonglong)] * 4
        kernel.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(ctypes.c_ulong)]
        kernel.CreateNamedPipeW.restype = wintypes.HANDLE
        kernel.CreateNamedPipeW.argtypes = [wintypes.LPCWSTR] + [wintypes.DWORD] * 6 + [ctypes.c_void_p]
        kernel.ConnectNamedPipe.argtypes = [wintypes.HANDLE, ctypes.c_void_p]
        kernel.ReadFile.argtypes = kernel.WriteFile.argtypes = [wintypes.HANDLE, ctypes.c_char_p, wintypes.DWORD, ctypes.POINTER(ctypes.c_ulong), ctypes.c_void_p]
        kernel.DisconnectNamedPipe.argtypes = kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        times = [ctypes.c_ulonglong() for _ in range(4)]
        self.assertTrue(kernel.GetProcessTimes(kernel.GetCurrentProcess(), *(ctypes.byref(value) for value in times)))
        size = ctypes.c_ulong(32768)
        image = ctypes.create_unicode_buffer(size.value)
        self.assertTrue(kernel.QueryFullProcessImageNameW(kernel.GetCurrentProcess(), 0, image, ctypes.byref(size)))
        with open(image.value, 'rb') as stream:
            self.sha256 = hashlib.file_digest(stream, 'sha256').hexdigest()
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.instance = uuid.uuid4()
        self.record = dict(pid=os.getpid(), created=times[0].value, image=image.value, sha256=self.sha256, instance=self.instance.hex)
        self.listener = Listener()
        self.addCleanup(self.listener.close)
        self.pipe = WorkerPipe(self.instance, self.listener.port, lambda source: wait_for(lambda: source in self.listener.accepted))
        self.received = []
        self.name = r'\\.\pipe\HermesOvms-' + self.instance.hex

    def serve(self, connections):
        kernel = self.kernel
        handle = kernel.CreateNamedPipeW(self.name, 3, 6, 1, 512, 512, 0, None)
        self.assertNotIn(handle, (None, ctypes.c_void_p(-1).value))
        stopping = threading.Event()

        def run():
            try:
                for _ in range(connections):
                    if not kernel.ConnectNamedPipe(handle, None) and ctypes.get_last_error() != 535:
                        return
                    if stopping.is_set():
                        return
                    respond = self.pipe.session()
                    while True:
                        buffer, count = ctypes.create_string_buffer(64), ctypes.c_ulong()
                        if not kernel.ReadFile(handle, buffer, 64, ctypes.byref(count), None):
                            break
                        self.received.append(buffer.raw[:count.value])
                        reply = respond(buffer.raw[:count.value])
                        if reply is None:
                            break
                        kernel.WriteFile(handle, reply, len(reply), ctypes.byref(count), None)
                    kernel.DisconnectNamedPipe(handle)
            finally:
                kernel.CloseHandle(handle)

        thread = threading.Thread(target=run, daemon=True)
        thread.start()

        def stop():
            stopping.set()
            while thread.is_alive():
                client = kernel.CreateFileW(self.name, 0xC0000000, 0, None, 3, 0, None)
                if client not in (None, ctypes.c_void_p(-1).value):
                    kernel.CloseHandle(client)
                thread.join(.05)

        self.addCleanup(stop)
        return stop

    def manager(self, pin=None, **changes):
        write_record(self.home, **{**self.record, **changes})
        return PLUGIN.Manager(PLUGIN.ManagerPin(pin or self.sha256), self.home, channel=MANAGER.PipeChannel(timeout=1))

    def test_verified_manager_approves_connected_socket(self):
        self.serve(2)
        manager = self.manager()
        expected = manager.describe()
        self.assertEqual((expected.port, expected.model, expected.generation), (self.listener.port, ALIAS, self.pipe.generation))
        with socket.create_connection(('127.0.0.1', self.listener.port)) as peer:
            self.assertIs(manager.approve(peer, expected), True)
            source = peer.getsockname()[1]
        self.assertEqual(self.received[-1], b'\x01\x02' + expected.generation + source.to_bytes(2, 'little') + b'L')

    def test_untrusted_manager_gets_zero_protocol_bytes(self):
        for changes in (dict(pid=os.getppid()), dict(created=self.record['created'] + 1),
                        dict(image=str(Path(self.record['image']).with_name('other.exe')))):
            with self.subTest(changes=changes):
                stop = self.serve(1)
                with self.assertRaises(MANAGER.Unapproved):
                    self.manager(**changes).describe()
                stop()
        self.serve(1)
        with self.assertRaises(MANAGER.Unapproved):
            self.manager(pin='cd' * 32, sha256='cd' * 32).describe()
        self.assertEqual(self.received, [])

    def test_denied_and_absent_manager(self):
        self.serve(2)
        manager = self.manager()
        expected = manager.describe()
        self.pipe.approve = lambda source: False
        with socket.create_connection(('127.0.0.1', self.listener.port)) as peer:
            self.assertFalse(manager.approve(peer, expected))
        absent = self.manager(instance=uuid.uuid4().hex)
        started = time.monotonic()
        with self.assertRaises(MANAGER.Unapproved):
            absent.describe()
        self.assertLess(time.monotonic() - started, 3)


if __name__ == '__main__':
    unittest.main(verbosity=2)
