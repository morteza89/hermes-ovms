"""Keep Hermes construction fallback and async conversion inside the native boundary."""

import asyncio
import inspect
import math

import httpx
from openai import AsyncOpenAI, OpenAI

from .native import NativeTransport, http_client
from .runtime import BASE_URL, ensure_llm_started, owned_http_client
from .transport import _Unsupported

ENABLED = True


class OvmsClientError(RuntimeError):
    pass


class _AsyncBody(httpx.AsyncByteStream):
    def __init__(self, response):
        self.response = response

    async def __aiter__(self):
        iterator = self.response.iter_raw()
        try:
            while True:
                chunk = await asyncio.to_thread(next, iterator, None)
                if chunk is None:
                    break
                yield chunk
        finally:
            await self.aclose()

    async def aclose(self):
        self.response.close()


class NativeAsyncTransport(httpx.AsyncBaseTransport):
    """Async adapter over the same checked socket backend, never a reconstructed stock client."""

    def __init__(self, owner, port, timeout, source=None):
        self.owner, self.port = owner, port
        self._sync = http_client(owner, port, timeout)
        self._source = source
        self._source_transport = getattr(source, "_transport", None)
        if self._source_transport is not None:
            self._source_transport._dependents.append(self._sync)

    async def handle_async_request(self, request):
        if self._source is not None and (self._source.is_closed or self._source._transport is not self._source_transport or self._source._mounts):
            raise httpx.ConnectError("Native source client was closed or replaced.", request=request)
        body = await request.aread()
        outgoing = httpx.Request(request.method, request.url, headers=request.headers,
                                 content=body, extensions=request.extensions)
        pending = asyncio.create_task(asyncio.to_thread(self._sync.send, outgoing, stream=True))
        try:
            response = await asyncio.shield(pending)
        except BaseException:
            def close_late(task):
                if not task.cancelled() and task.exception() is None:
                    task.result().close()
            pending.add_done_callback(close_late)
            raise
        return httpx.Response(response.status_code, headers=response.headers,
                              stream=_AsyncBody(response), extensions=response.extensions)

    async def aclose(self):
        self._sync.close()


def _binding(client, asynchronous=False):
    http = getattr(client, "_client", None)
    expected_http = httpx.AsyncClient if asynchronous else httpx.Client
    expected_transport = NativeAsyncTransport if asynchronous else NativeTransport
    transport = getattr(http, "_transport", None)
    if type(http) is not expected_http or type(transport) is not expected_transport or http._mounts or http.is_closed:
        return None
    return transport


def _require_bound(http, transport_type, api_key, base_url, websocket_base_url):
    transport = getattr(http, "_transport", None)
    if (type(transport) is not transport_type or getattr(http, "_mounts", None)
            or api_key != "no-key-required" or websocket_base_url is not None
            or str(base_url).rstrip("/") != f"http://127.0.0.1:{transport.port}/v1"):
        raise OvmsClientError("Native endpoint and checked transport cannot be replaced.")


class _CompletionCall:
    """Choose sync consumption or await, not merely the presence of an event loop."""

    def __init__(self, sync, asynchronous):
        self._sync, self._async = sync, asynchronous
        self._started = False
        self._done = False
        self._result = None
        self._error = None

    def _completed(self):
        if self._error is not None:
            raise self._error
        if not self._done:
            raise OvmsClientError("Completion is already being consumed.")
        return self._result

    def _resolve(self):
        if self._started:
            return self._completed()
        self._started = True
        try:
            self._result = self._sync()
        except BaseException as error:
            self._error = error
            raise
        finally:
            self._done = True
        return self._result

    async def _resolve_async(self):
        if self._started:
            return self._completed()
        self._started = True
        try:
            self._result = await self._async()
        except BaseException as error:
            self._error = error
            raise
        finally:
            self._done = True
        return self._result

    def __await__(self):
        return self._resolve_async().__await__()

    def __getattr__(self, name):
        return getattr(self._resolve(), name)

    def __iter__(self):
        return iter(self._resolve())

    def __enter__(self):
        return self._resolve().__enter__()

    def __exit__(self, *args):
        return self._resolve().__exit__(*args)


class NativeOpenAI(OpenAI):
    HERMES_SKIP_ASYNC_WRAP = True
    HERMES_SKIP_TRANSPORT_WRAP = True
    HERMES_ASYNC_CLIENT = staticmethod(lambda client: _async_client(client))
    realtime, beta = _Unsupported(), _Unsupported()

    def __init__(self, *, http_client=None, api_key=None, base_url=None, websocket_base_url=None, **kwargs):
        _require_bound(http_client, NativeTransport, api_key, base_url, websocket_base_url)
        kwargs["max_retries"] = 0
        super().__init__(http_client=http_client, api_key=api_key, base_url=base_url, **kwargs)
        self._native_async = None
        self._sync_create = self.chat.completions.create
        self.chat.completions.create = self._create_completion

    def _create_completion(self, *args, **kwargs):
        try:
            asyncio.get_running_loop()
        except RuntimeError:
            return self._sync_create(*args, **kwargs)
        async def create():
            if self._native_async is None or self._native_async.is_closed():
                self._native_async = _async_client(self)
            return await self._native_async.chat.completions.create(*args, **kwargs)
        return _CompletionCall(lambda: self._sync_create(*args, **kwargs), create)

    def close(self):
        super().close()
        twin = getattr(self, "_native_async", None)
        if twin is None:
            return None
        binding = _binding(twin, asynchronous=True)
        if binding is not None:
            binding._sync.close()
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            return asyncio.run(twin.close())
        return loop.create_task(twin.close())

    async def __aenter__(self):
        return self

    async def __aexit__(self, *args):
        closed = self.close()
        if inspect.isawaitable(closed):
            await closed


class NativeAsyncOpenAI(AsyncOpenAI):
    HERMES_SKIP_ASYNC_WRAP = True
    HERMES_SKIP_TRANSPORT_WRAP = True
    realtime, beta = _Unsupported(), _Unsupported()

    def __init__(self, *, http_client=None, api_key=None, base_url=None, websocket_base_url=None, **kwargs):
        _require_bound(http_client, NativeAsyncTransport, api_key, base_url, websocket_base_url)
        kwargs["max_retries"] = 0
        super().__init__(http_client=http_client, api_key=api_key, base_url=base_url, **kwargs)


def _timeout(value):
    if isinstance(value, httpx.Timeout):
        return value
    return value if type(value) in (float, int) and math.isfinite(value) and value > 0 else 120


def _async_client(client):
    binding = _binding(client) if isinstance(client, NativeOpenAI) else None
    owner, port = (binding.owner, binding.port) if binding is not None else (None, httpx.URL(BASE_URL).port)
    timeout = _timeout(getattr(client, "timeout", 120))
    http = httpx.AsyncClient(transport=NativeAsyncTransport(owner, port, timeout, client._client if binding is not None else None),
                            timeout=timeout, trust_env=False, follow_redirects=False)
    return NativeAsyncOpenAI(api_key="no-key-required", base_url=f"http://127.0.0.1:{port}/v1",
                             timeout=timeout, http_client=http)


def create_client(**client_kwargs):
    timeout = _timeout(client_kwargs.get("timeout", 120))
    try:
        http = owned_http_client(timeout) if ensure_llm_started() else http_client(None, httpx.URL(BASE_URL).port, timeout)
    except Exception:
        http = http_client(None, httpx.URL(BASE_URL).port, timeout)
    # Hermes catches provider construction failures and builds an unchecked stock client.
    # Return a deny-only SDK client instead; report ownership failure at request time.
    return NativeOpenAI(
        api_key="no-key-required",
        base_url=BASE_URL,
        timeout=timeout,
        http_client=http,
    )
