"""httpcore network backends that admit only manager-approved sockets, behind real httpx/OpenAI clients."""
import asyncio
import contextlib
import functools
import json
import logging
import socket
import sys
import threading
import types
import weakref
from collections.abc import Mapping

import httpcore
import httpx

from .manager import Description

CHAT_PATH = b'/v1/chat/completions'
PLACEHOLDER_KEY = 'ovms-local'
IDEMPOTENCY_HEADER = 'Idempotency-Key'
# Keys of requests that attempted a connect are never evicted; once this many are held every new request is refused.
MAX_REQUESTS = 16384
MAX_KEY_LENGTH = 128
# Process-wide cap on live blocking manager threads (running or abandoned); a slot is taken before a thread starts.
MAX_MANAGER_THREADS = 8
# Upper bound on how long an async caller waits for one manager call or loopback connect.
MAX_WAIT = 5.0
# Replay refusal, redaction and stream handling rely on internals of exactly these versions.
PINNED = {'openai': '2.24.0', 'httpx': '0.28.1', 'httpcore': '1.0.9'}
MIN_PYTHON = (3, 11)


class Rejected(Exception):
    pass


class ApprovedStream(httpcore.NetworkStream):
    """The exact socket the manager approved; plaintext loopback only."""

    def __init__(self, peer, owner=None):
        self.peer = peer
        self.owner = owner

    def aborted(self):
        return self.owner is not None and self.owner.closed

    def read(self, max_bytes, timeout=None):
        try:
            self.peer.settimeout(timeout)
            data = self.peer.recv(max_bytes)
        except socket.timeout as exc:
            if self.aborted():
                raise httpcore.ReadError('Transport closed.') from None
            raise httpcore.ReadTimeout(exc) from exc
        except OSError as exc:
            if self.aborted():
                raise httpcore.ReadError('Transport closed.') from None
            raise httpcore.ReadError(exc) from exc
        # A shutdown by ApprovedTransport.close() reads as EOF; it must not look like a clean end of body.
        if self.aborted():
            raise httpcore.ReadError('Transport closed.')
        return data

    def write(self, buffer, timeout=None):
        if self.aborted():
            raise httpcore.WriteError('Transport closed.')
        if not buffer:
            return
        try:
            self.peer.settimeout(timeout)
            self.peer.sendall(buffer)
        except socket.timeout as exc:
            raise httpcore.WriteTimeout(exc) from exc
        except OSError as exc:
            raise httpcore.WriteError(exc) from exc

    def close(self):
        if self.owner is not None:
            self.owner.release(self.peer)
        self.peer.close()

    def start_tls(self, ssl_context, server_hostname=None, timeout=None):
        raise httpcore.ConnectError('TLS is not used for the approved loopback endpoint.')

    def get_extra_info(self, info):
        return self.peer if info == 'socket' else None


class OneShotBackend(httpcore.NetworkBackend):
    """Serves exactly one connect per request; any reconnect attempt is refused."""

    def __init__(self, manager, expected, owner=None, attempt=None):
        self.manager = manager
        self.expected = expected
        self.owner = owner
        self.attempt = attempt
        self.used = False

    def connect_tcp(self, host, port, timeout=None, local_address=None, socket_options=None):
        if self.used:
            raise httpcore.ConnectError('Reconnect refused.')
        self.used = True
        if host != '127.0.0.1' or port != self.expected.port or local_address is not None or socket_options:
            raise httpcore.ConnectError('Destination rejected.')
        peer = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            if self.owner is not None:
                self.owner.register(peer)
            if self.attempt is not None:
                self.attempt.connected = True
            peer.settimeout(timeout)
            try:
                peer.connect(('127.0.0.1', port))
            except socket.timeout as exc:
                raise httpcore.ConnectTimeout(exc) from exc
            except OSError as exc:
                raise httpcore.ConnectError(exc) from exc
            try:
                approved = self.manager.approve(peer, self.expected)
            except Exception:
                approved = False
            if approved is not True:
                raise httpcore.ConnectError('Listener identity not approved.')
            return ApprovedStream(peer, self.owner)
        except BaseException:
            if self.owner is not None:
                self.owner.release(peer)
            peer.close()
            raise

    def connect_unix_socket(self, path, timeout=None, socket_options=None):
        raise httpcore.ConnectError('Unix sockets are not used.')


_ERRORS = (
    (httpcore.ConnectTimeout, httpx.ConnectTimeout), (httpcore.ReadTimeout, httpx.ReadTimeout),
    (httpcore.WriteTimeout, httpx.WriteTimeout), (httpcore.PoolTimeout, httpx.PoolTimeout),
    (httpcore.ConnectError, httpx.ConnectError), (httpcore.ReadError, httpx.ReadError),
    (httpcore.WriteError, httpx.WriteError), (httpcore.RemoteProtocolError, httpx.RemoteProtocolError),
    (httpcore.LocalProtocolError, httpx.LocalProtocolError), (httpcore.ProtocolError, httpx.ProtocolError),
    (httpcore.UnsupportedProtocol, httpx.UnsupportedProtocol),
)


@contextlib.contextmanager
def _mapped():
    try:
        yield
    except tuple(source for source, _ in _ERRORS) as exc:
        target = next(target for source, target in _ERRORS if isinstance(exc, source))
        raise target(str(exc)) from exc


class EventStreamEnd:
    """Bounded incremental SSE line scanner; `done` once an event whose data starts with [DONE] is dispatched.

    Mirrors openai._streaming.SSEDecoder + Stream (CR, LF and CRLF terminators, even split across reads; ':'
    comments; one optional space after 'data:'; dispatch only on a blank line; data lines joined by LF).
    Keeps only the first 12 bytes of the current line and 6 bytes of the event's first data value.
    """

    _KEEP = len(b'data: [DONE]')

    def __init__(self):
        self.done = False
        self._line = b''
        self._after_cr = False
        self._first = None

    def feed(self, data):
        if self.done or not data:
            return
        start = 1 if self._after_cr and data[:1] == b'\n' else 0
        self._after_cr = False
        size = len(data)
        while start < size:
            ends = [index for index in (data.find(b'\r', start), data.find(b'\n', start)) if index >= 0]
            end = min(ends) if ends else size
            if len(self._line) < self._KEEP:
                self._line += data[start:min(end, start + self._KEEP - len(self._line))]
            if not ends:
                return
            self._end_line()
            if self.done:
                return
            if data[end:end + 1] == b'\r':
                if end + 1 == size:
                    self._after_cr = True
                elif data[end + 1:end + 2] == b'\n':
                    end += 1
            start = end + 1

    def _end_line(self):
        line, self._line = self._line, b''
        if not line:
            if self._first is not None and self._first.startswith(b'[DONE]'):
                self.done = True
            self._first = None
            return
        if line.startswith(b':'):
            return
        field, _, value = line.partition(b':')
        if field != b'data' or self._first is not None:
            return
        self._first = (value[1:] if value.startswith(b' ') else value)[:6]


class _Ledger:
    """Replay history and request capacity, shared by a sync client and its async twins.

    A key is reserved on admission (so a concurrent duplicate is refused) and released only if its request
    failed before any connect to the OVMS port was attempted; once a connect was attempted it is kept forever.
    """

    def __init__(self, max_requests):
        if type(max_requests) is not int or max_requests <= 0:
            raise ValueError('max_requests must be a positive int.')
        self.max_requests = max_requests
        self.seen = set()
        self.revoked = False
        self._lock = threading.Lock()

    @property
    def exhausted(self):
        return len(self.seen) >= self.max_requests

    def admit(self, key):
        with self._lock:
            if self.revoked:
                raise Rejected('Transport closed.')
            if key in self.seen:
                raise Rejected('Replay refused.')
            if len(self.seen) >= self.max_requests:
                raise Rejected('Request capacity exhausted; build a new client.')
            self.seen.add(key)

    def release(self, key):
        with self._lock:
            self.seen.discard(key)

    def revoke(self):
        with self._lock:
            self.revoked = True


class _Attempt:
    """One request's reserved key and whether a connect to the OVMS port was attempted."""

    def __init__(self):
        self.key = None
        self.connected = False

    def settle(self, ledger):
        # Nothing reached the OVMS port, so a later request with this key cannot duplicate a delivered one.
        if self.key is not None and not self.connected:
            ledger.release(self.key)


class _Slots:
    """Process-wide count of live manager threads; a slot is taken before start and freed when the call returns."""

    def __init__(self, limit):
        self.limit = limit
        self.active = 0
        self._lock = threading.Lock()

    def acquire(self):
        with self._lock:
            if self.active >= self.limit:
                raise Rejected('Manager calls saturated; refused.')
            self.active += 1
            return types.SimpleNamespace(state='pending')

    def enter(self, token):
        with self._lock:
            if token.state != 'pending':
                return False
            token.state = 'running'
            return True

    def cancel(self, token):
        """Frees a slot whose thread never entered; that thread, if it still runs later, skips the call."""
        with self._lock:
            if token.state == 'pending':
                token.state = 'cancelled'
                self.active -= 1

    def finish(self, token):
        with self._lock:
            if token.state == 'running':
                token.state = 'done'
                self.active -= 1


_SLOTS = _Slots(MAX_MANAGER_THREADS)


def _admit(transport, request, attempt):
    """Destination, header, credential and replay checks; raises Rejected before any manager call or connect."""
    url = request.url
    port = transport.expected.port
    if (url.scheme != 'http' or url.raw_host != b'127.0.0.1' or url.port != port
            or url.userinfo or url.raw_path != CHAT_PATH or request.method != 'POST'):
        raise Rejected('Request destination rejected.')
    headers = request.headers
    if headers.get_list('host') != [f'127.0.0.1:{port}']:
        raise Rejected('Request destination rejected.')
    content_types = headers.get_list('content-type')
    if len(content_types) != 1 or content_types[0].split(';')[0].strip().lower() != 'application/json':
        raise Rejected('Request body rejected.')
    if headers.get_list('authorization') != ['Bearer ' + PLACEHOLDER_KEY]:
        raise Rejected('Authorization rejected.')
    if headers.get_list('x-stainless-retry-count') != ['0']:
        raise Rejected('Retry refused.')
    keys = headers.get_list(IDEMPOTENCY_HEADER)
    if len(keys) != 1 or not keys[0]:
        raise Rejected('Request identity required.')
    if len(keys[0]) > MAX_KEY_LENGTH:
        raise Rejected('Request identity rejected.')
    if transport.closed:
        raise Rejected('Transport closed.')
    # The SDK reuses one key for every retry of a call, so any second attempt is refused here.
    transport.ledger.admit(keys[0])
    attempt.key = keys[0]


def _requested_stream(raw, expected):
    try:
        body = json.loads(raw)
    except (ValueError, RecursionError):
        raise Rejected('Request body rejected.') from None
    if not isinstance(body, dict) or body.get('model') != expected.model:
        raise Rejected('Model does not match approved alias.')
    stream = body.get('stream', False)
    if not isinstance(stream, bool):
        raise Rejected('Request body rejected.')
    return stream


def _core_request(request, raw, expected):
    # Only these fixed headers reach OVMS; caller-supplied values (and Authorization, cookies etc.) never do.
    headers = [(b'Host', f'127.0.0.1:{expected.port}'.encode('ascii')), (b'Accept', b'application/json'),
               (b'Content-Type', b'application/json'), (b'Content-Length', str(len(raw)).encode('ascii')),
               (b'Accept-Encoding', b'identity')]
    return httpcore.Request(method=b'POST', url=httpcore.URL(scheme=b'http', host=b'127.0.0.1', port=expected.port, target=CHAT_PATH),
                            headers=headers, content=raw, extensions=request.extensions)


def _status_response(status):
    # The upstream error body may echo the prompt; the SDK would put it in the exception text.
    body = json.dumps({'error': {'message': f'OVMS returned HTTP {status}.', 'type': 'ovms_error'}}).encode()
    return httpx.Response(status_code=status, content=body,
                          headers=[('Content-Type', 'application/json'), ('x-should-retry', 'false')])


def _event_stream(stream, response):
    """Whether the body must end with [DONE]; raises for an encoded event stream."""
    received = httpx.Headers(response.headers)
    events = stream or received.get('content-type', '').split(';')[0].strip().lower() == 'text/event-stream'
    if events and received.get('content-encoding', 'identity').lower() != 'identity':
        raise httpx.RemoteProtocolError('Encoded event stream refused.')
    return events


class _Body(httpx.SyncByteStream):
    def __init__(self, response, pool, events=None):
        self.response = response
        self.pool = pool
        self.events = events
        self._closed = False

    def __iter__(self):
        # Callers iterating without a context manager never call close(); release on every exit path.
        try:
            with _mapped():
                for part in self.response.stream:
                    if self.events is not None:
                        self.events.feed(part)
                    yield part
            if self.events is not None and not self.events.done:
                raise httpx.RemoteProtocolError('Event stream ended without [DONE].')
        finally:
            self.close()

    def close(self):
        if self._closed:
            return
        self._closed = True
        try:
            self.response.close()
        finally:
            self.pool.close()


class ApprovedTransport(httpx.BaseTransport):
    """Chat Completions to one manager-described generation; a fresh one-connection pool per request."""

    def __init__(self, manager, expected, *, max_requests=MAX_REQUESTS):
        if not isinstance(expected, Description):
            raise TypeError('Manager description required.')
        self.ledger = _Ledger(max_requests)
        self.manager = manager
        self.expected = expected
        self.max_requests = max_requests
        self._lock = threading.Lock()
        self._closed = False
        self._live = set()
        self._twins = weakref.WeakSet()
        self._seen = self.ledger.seen

    @property
    def closed(self):
        return self._closed

    @property
    def exhausted(self):
        """Permanent: a full history is never trimmed, so a new client must be built explicitly."""
        return self.ledger.exhausted

    def register(self, peer):
        with self._lock:
            if self._closed:
                raise httpcore.ConnectError('Transport closed.')
            self._live.add(peer)

    def release(self, peer):
        with self._lock:
            self._live.discard(peer)

    def attach(self, twin):
        """Registers an async twin so close() revokes it; refused once closed."""
        with self._lock:
            if self._closed:
                raise RuntimeError('Approved transport required.')
            self._twins.add(twin)

    def close(self):
        """Refuses new requests here and on every async twin, and aborts all their in-flight work."""
        self.ledger.revoke()
        with self._lock:
            self._closed = True
            live, self._live = list(self._live), set()
            twins, self._twins = list(self._twins), weakref.WeakSet()
        for peer in live:
            with contextlib.suppress(OSError):
                peer.shutdown(socket.SHUT_RDWR)
            peer.close()
        for twin in twins:
            twin.revoke()

    def check(self, request, attempt):
        """Returns (stream requested, body); raises Rejected before any connect otherwise."""
        _admit(self, request, attempt)
        raw = request.read()
        stream = _requested_stream(raw, self.expected)
        # A changed or absent generation is refused before connecting; approval re-checks it per socket.
        if self.manager.describe() != self.expected:
            raise Rejected('Approved generation changed.')
        return stream, raw

    def handle_request(self, request):
        attempt = _Attempt()
        try:
            return self._send(request, attempt)
        except BaseException:
            attempt.settle(self.ledger)
            raise

    def _send(self, request, attempt):
        try:
            stream, raw = self.check(request, attempt)
        except Rejected:
            raise
        except Exception:
            raise Rejected('Manager-approved endpoint unavailable.') from None
        pool = httpcore.ConnectionPool(max_connections=1, max_keepalive_connections=0, retries=0,
                                       http1=True, http2=False,
                                       network_backend=OneShotBackend(self.manager, self.expected, self, attempt))
        try:
            with _mapped():
                response = pool.handle_request(_core_request(request, raw, self.expected))
        except BaseException:
            pool.close()
            raise
        try:
            events = 200 <= response.status < 300 and _event_stream(stream, response)
        except BaseException:
            try:
                response.close()
            finally:
                pool.close()
            raise
        if not 200 <= response.status < 300:
            try:
                response.close()
            finally:
                pool.close()
            return _status_response(response.status)
        return httpx.Response(status_code=response.status, headers=response.headers,
                              stream=_Body(response, pool, EventStreamEnd() if events else None),
                              extensions=response.extensions)


def _bounded(timeout):
    return MAX_WAIT if timeout is None else min(timeout, MAX_WAIT)


class _Pending:
    """One in-flight async manager call or approved socket; abort() runs on the owning loop."""

    def __init__(self, peer=None):
        self.peer = peer
        self.future = None
        self.streaming = False

    def abort(self):
        if self.future is not None and not self.future.done():
            self.future.set_exception(httpcore.ConnectError('Transport closed.'))
        if self.streaming:
            # On the owning loop: fails a pending sock_recv/sock_sendall instead of waiting on the peer.
            self.peer.close()

    def shutdown(self):
        # Safe from any thread: ends the TCP stream without freeing the handle the owning loop may still use.
        if self.peer is not None:
            with contextlib.suppress(OSError):
                self.peer.shutdown(socket.SHUT_RDWR)

    def discard(self):
        if self.peer is not None:
            self.peer.close()


class AsyncApprovedStream(httpcore.AsyncNetworkStream):
    """Loop socket I/O on the exact socket the manager approved; no asyncio transport outlives a closed loop."""

    def __init__(self, pending, owner):
        self.pending = pending
        self.peer = pending.peer
        self.owner = owner

    async def read(self, max_bytes, timeout=None):
        if self.owner.closed:
            raise httpcore.ReadError('Transport closed.')
        try:
            async with asyncio.timeout(timeout):
                data = await asyncio.get_running_loop().sock_recv(self.peer, max_bytes)
        except TimeoutError as exc:
            raise httpcore.ReadTimeout(exc) from exc
        except OSError as exc:
            if self.owner.closed:
                raise httpcore.ReadError('Transport closed.') from None
            raise httpcore.ReadError(exc) from exc
        # An abort by AsyncApprovedTransport.aclose() reads as EOF; it must not look like a clean end of body.
        if self.owner.closed:
            raise httpcore.ReadError('Transport closed.')
        return data

    async def write(self, buffer, timeout=None):
        if self.owner.closed:
            raise httpcore.WriteError('Transport closed.')
        if not buffer:
            return
        try:
            async with asyncio.timeout(timeout):
                await asyncio.get_running_loop().sock_sendall(self.peer, buffer)
        except TimeoutError as exc:
            raise httpcore.WriteTimeout(exc) from exc
        except OSError as exc:
            raise httpcore.WriteError(exc) from exc

    async def aclose(self):
        self.owner.release(self.pending)
        self.peer.close()

    async def start_tls(self, ssl_context, server_hostname=None, timeout=None):
        raise httpcore.ConnectError('TLS is not used for the approved loopback endpoint.')

    def get_extra_info(self, info):
        return self.pending.peer if info == 'socket' else None


class AsyncOneShotBackend(httpcore.AsyncNetworkBackend):
    """Async twin of OneShotBackend: one connect per request, approved by the manager before any byte."""

    def __init__(self, owner, attempt=None):
        self.owner = owner
        self.attempt = attempt
        self.used = False

    async def connect_tcp(self, host, port, timeout=None, local_address=None, socket_options=None):
        owner = self.owner
        if self.used:
            raise httpcore.ConnectError('Reconnect refused.')
        self.used = True
        if host != '127.0.0.1' or port != owner.expected.port or local_address is not None or socket_options:
            raise httpcore.ConnectError('Destination rejected.')
        loop = asyncio.get_running_loop()
        peer = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        pending = _Pending(peer)
        try:
            peer.setblocking(False)
            # The proactor loop binds an unbound socket to the wildcard address before ConnectEx.
            peer.bind(('127.0.0.1', 0))
            owner.register(pending)
            if self.attempt is not None:
                self.attempt.connected = True
            try:
                async with asyncio.timeout(_bounded(timeout)):
                    await loop.sock_connect(peer, ('127.0.0.1', port))
            except TimeoutError as exc:
                raise httpcore.ConnectTimeout(exc) from exc
            except OSError as exc:
                raise httpcore.ConnectError(exc) from exc
            if owner.closed:
                raise httpcore.ConnectError('Transport closed.')
            try:
                approved = await owner.manager_call(pending, functools.partial(owner.manager.approve, peer, owner.expected),
                                                    timeout)
            except TimeoutError as exc:
                raise httpcore.ConnectTimeout('Manager approval timed out.') from exc
            except httpcore.ConnectError:
                raise
            except Rejected as exc:
                raise httpcore.ConnectError(str(exc)) from None
            except Exception:
                approved = False
            if approved is not True:
                raise httpcore.ConnectError('Listener identity not approved.')
            if owner.closed:
                raise httpcore.ConnectError('Transport closed.')
            pending.streaming = True
            return AsyncApprovedStream(pending, owner)
        except BaseException:
            owner.release(pending)
            peer.close()
            raise

    async def connect_unix_socket(self, path, timeout=None, socket_options=None):
        raise httpcore.ConnectError('Unix sockets are not used.')


class _AsyncBody(httpx.AsyncByteStream):
    def __init__(self, response, pool, events=None):
        self.response = response
        self.pool = pool
        self.events = events
        self._closed = False

    async def __aiter__(self):
        try:
            with _mapped():
                async for part in self.response.stream:
                    if self.events is not None:
                        self.events.feed(part)
                    yield part
            if self.events is not None and not self.events.done:
                raise httpx.RemoteProtocolError('Event stream ended without [DONE].')
        finally:
            await self.aclose()

    async def aclose(self):
        if self._closed:
            return
        self._closed = True
        try:
            await self.response.aclose()
        finally:
            await self.pool.aclose()


class AsyncApprovedTransport(httpx.AsyncBaseTransport):
    """Async Chat Completions to the same approved generation and ledger as a sync ApprovedTransport.

    Bound to the first event loop that uses it. Blocking manager calls run on daemon threads (at most
    MAX_MANAGER_THREADS process-wide); a caller that times out or is cancelled is released, but the thread
    itself runs until the manager call returns. Closing the sync transport revokes it (see revoke()).
    """

    def __init__(self, manager, expected, ledger):
        if not isinstance(expected, Description):
            raise TypeError('Manager description required.')
        if not isinstance(ledger, _Ledger):
            raise TypeError('Shared ledger required.')
        self.manager = manager
        self.expected = expected
        self.ledger = ledger
        self._lock = threading.Lock()
        self._closed = False
        self._live = set()
        self._loop = None

    @property
    def closed(self):
        return self._closed

    def register(self, pending):
        with self._lock:
            if self._closed:
                raise httpcore.ConnectError('Transport closed.')
            self._live.add(pending)

    def release(self, pending):
        with self._lock:
            self._live.discard(pending)

    def _bind(self):
        loop = asyncio.get_running_loop()
        with self._lock:
            if self._loop is None:
                self._loop = loop
        if self._loop is not loop:
            raise Rejected('Async client is bound to another event loop.')

    async def manager_call(self, pending, call, timeout):
        """Runs a blocking manager call off-loop; abandoning it (timeout, cancel, close) never waits for the thread."""
        loop = asyncio.get_running_loop()
        token = _SLOTS.acquire()
        future = pending.future = loop.create_future()

        def deliver(outcome):
            if not future.done():
                future.set_result(outcome)

        def run():
            if not _SLOTS.enter(token):
                return
            result = error = None
            try:
                result = call()
            except Exception as exc:
                error = exc
            finally:
                _SLOTS.finish(token)
            with contextlib.suppress(RuntimeError):
                loop.call_soon_threadsafe(deliver, (result, error))

        try:
            try:
                threading.Thread(target=run, name='intel-ovms-llm-manager', daemon=True).start()
            except BaseException:
                _SLOTS.cancel(token)
                raise
            async with asyncio.timeout(_bounded(timeout)):
                result, error = await future
        finally:
            pending.future = None
        if error is not None:
            raise error
        return result

    async def check(self, request, attempt):
        _admit(self, request, attempt)
        raw = await request.aread()
        stream = _requested_stream(raw, self.expected)
        pending = _Pending()
        self.register(pending)
        try:
            timeout = (request.extensions.get('timeout') or {}).get('connect')
            described = await self.manager_call(pending, self.manager.describe, timeout)
        finally:
            self.release(pending)
        if described != self.expected:
            raise Rejected('Approved generation changed.')
        return stream, raw

    async def handle_async_request(self, request):
        attempt = _Attempt()
        try:
            return await self._send(request, attempt)
        except BaseException:
            attempt.settle(self.ledger)
            raise

    async def _send(self, request, attempt):
        try:
            self._bind()
            stream, raw = await self.check(request, attempt)
        except Rejected:
            raise
        except Exception:
            raise Rejected('Manager-approved endpoint unavailable.') from None
        pool = httpcore.AsyncConnectionPool(max_connections=1, max_keepalive_connections=0, retries=0, http1=True,
                                            http2=False, network_backend=AsyncOneShotBackend(self, attempt))
        try:
            with _mapped():
                response = await pool.handle_async_request(_core_request(request, raw, self.expected))
        except BaseException:
            await pool.aclose()
            raise
        try:
            events = 200 <= response.status < 300 and _event_stream(stream, response)
        except BaseException:
            try:
                await response.aclose()
            finally:
                await pool.aclose()
            raise
        if not 200 <= response.status < 300:
            try:
                await response.aclose()
            finally:
                await pool.aclose()
            return _status_response(response.status)
        return httpx.Response(status_code=response.status, headers=response.headers,
                              stream=_AsyncBody(response, pool, EventStreamEnd() if events else None),
                              extensions=response.extensions)

    def _abort(self, live):
        for pending in live:
            pending.abort()

    def revoke(self):
        """Thread-safe close: refuses new requests and aborts in-flight manager waits, connects and bodies.

        Sockets are shut down immediately from the calling thread; asyncio objects are only touched on the
        owning loop (directly if it is the caller's, else via call_soon_threadsafe). A stopped loop runs the
        abort when resumed (reads already fail as closed); a closed loop's sockets are closed directly.
        """
        with self._lock:
            self._closed = True
            live, self._live = list(self._live), set()
            loop = self._loop
        for pending in live:
            pending.shutdown()
        if loop is None:
            for pending in live:
                pending.discard()
            return
        try:
            running = asyncio.get_running_loop()
        except RuntimeError:
            running = None
        if running is loop:
            self._abort(live)
            return
        try:
            loop.call_soon_threadsafe(self._abort, live)
        except RuntimeError:
            for pending in live:
                pending.discard()

    async def aclose(self):
        """Refuses new requests on this twin only; the sync client and other twins stay usable."""
        self.revoke()


class _RedactRequestOptions(logging.Filter):
    """The SDK DEBUG-logs every request's options, including the prompt; keep only method and URL."""

    def filter(self, record):
        if record.msg == 'Request options: %s':
            options = record.args if isinstance(record.args, Mapping) else {}
            record.args = ({key: options[key] for key in ('method', 'url') if key in options},)
        return True


_REDACT = _RedactRequestOptions()


def _require_approved(http_client, client_type, transport_type, api_key, base_url, websocket_base_url):
    """Every construction, including SDK copy()/with_options(), must keep the approved transport and endpoint."""
    transport = getattr(http_client, '_transport', None)
    if (type(http_client) is not client_type or type(transport) is not transport_type or http_client._mounts
            or type(api_key) is not str or api_key != PLACEHOLDER_KEY or websocket_base_url is not None
            or not isinstance(base_url, (str, httpx.URL))
            or str(base_url).rstrip('/') != f'http://127.0.0.1:{transport.expected.port}/v1'):
        raise Rejected('Approved client transport, base_url and api_key cannot be replaced.')


class _Unsupported:
    """Websocket resources connect without this transport; they look absent on approved clients."""

    def __set_name__(self, owner, name):
        self.name = name

    def __get__(self, instance, owner=None):
        raise AttributeError(f'{self.name} is not available on the approved client.')


@functools.cache
def _client_class():
    from openai import OpenAI

    class ApprovedOpenAI(OpenAI):
        """Sends the SDK's per-call idempotency key (reused across retries); copies keep this class."""

        # Hermes 28829d1 `_to_async_client` calls `type(client).HERMES_ASYNC_CLIENT(client)` (source-read only).
        HERMES_ASYNC_CLIENT = staticmethod(lambda client: build_async_client(client))
        realtime, beta, responses = _Unsupported(), _Unsupported(), _Unsupported()

        def __init__(self, *, http_client=None, api_key=None, base_url=None, websocket_base_url=None, **kwargs):
            _require_approved(http_client, httpx.Client, ApprovedTransport, api_key, base_url, websocket_base_url)
            super().__init__(http_client=http_client, api_key=api_key, base_url=base_url, **kwargs)
            self._idempotency_header = IDEMPOTENCY_HEADER

    return ApprovedOpenAI


@functools.cache
def _async_client_class():
    from openai import AsyncOpenAI

    class ApprovedAsyncOpenAI(AsyncOpenAI):
        realtime, beta, responses = _Unsupported(), _Unsupported(), _Unsupported()

        def __init__(self, *, http_client=None, api_key=None, base_url=None, websocket_base_url=None, **kwargs):
            _require_approved(http_client, httpx.AsyncClient, AsyncApprovedTransport, api_key, base_url,
                              websocket_base_url)
            super().__init__(http_client=http_client, api_key=api_key, base_url=base_url, **kwargs)
            self._idempotency_header = IDEMPOTENCY_HEADER

    return ApprovedAsyncOpenAI


def check_dependencies():
    """Fails closed unless the running Python and imported libraries are the exact verified versions."""
    import openai
    found = {'openai': openai.__version__, 'httpx': httpx.__version__, 'httpcore': httpcore.__version__}
    if sys.version_info[:2] < MIN_PYTHON or found != PINNED:
        raise RuntimeError(f'Unverified dependencies {found}; require Python >= 3.11 and {PINNED}.')


def build_client(manager, *, timeout=120.0, max_requests=MAX_REQUESTS):
    """Real openai.OpenAI bound to the current approved generation. Not reachable from Hermes (factory disabled).

    Admits at most `max_requests` requests (shared by copies); afterwards every request is refused.
    """
    check_dependencies()
    logging.getLogger('openai._base_client').addFilter(_REDACT)
    expected = manager.describe()
    http = httpx.Client(transport=ApprovedTransport(manager, expected, max_requests=max_requests), trust_env=False,
                        follow_redirects=False, timeout=timeout)
    return _client_class()(api_key=PLACEHOLDER_KEY, base_url=f'http://127.0.0.1:{expected.port}/v1', http_client=http,
                           max_retries=0, timeout=timeout), expected


def build_async_client(sync_client):
    """openai.AsyncOpenAI twin of a build_client() client: same manager, generation and replay ledger.

    Nothing is taken from the sync client's base_url, api_key or headers; anything but an unmodified approved
    sync client (own open ApprovedTransport, no mounts) is refused.
    """
    check_dependencies()
    if not isinstance(sync_client, _client_class()):
        raise TypeError('Approved sync client required.')
    http = getattr(sync_client, '_client', None)
    transport = getattr(http, '_transport', None)
    if (type(transport) is not ApprovedTransport or transport.closed or http.is_closed
            or getattr(http, '_mounts', None)):
        raise RuntimeError('Approved transport required.')
    timeout = sync_client.timeout
    if not isinstance(timeout, (int, float, httpx.Timeout)) or isinstance(timeout, bool):
        raise RuntimeError('Explicit timeout required.')
    logging.getLogger('openai._base_client').addFilter(_REDACT)
    expected = transport.expected
    twin = AsyncApprovedTransport(transport.manager, expected, transport.ledger)
    transport.attach(twin)
    client = httpx.AsyncClient(transport=twin, trust_env=False, follow_redirects=False, timeout=timeout)
    return _async_client_class()(api_key=PLACEHOLDER_KEY, base_url=f'http://127.0.0.1:{expected.port}/v1',
                                 http_client=client, max_retries=0, timeout=timeout)
