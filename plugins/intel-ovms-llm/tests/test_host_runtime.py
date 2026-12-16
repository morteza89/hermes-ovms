"""Read-only integration against exact packaged Hermes functions, never importing its application."""

import ast
import asyncio
import contextlib
import importlib
import json
import logging
import os
import sys
import threading
import types
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from unittest.mock import patch

import httpx
from openai import APIConnectionError, OpenAI

ROOT = Path(__file__).resolve().parents[1]
package = types.ModuleType("host_native_fixture")
package.__path__ = [str(ROOT)]
sys.modules[package.__name__] = package
factory = importlib.import_module("host_native_fixture.factory")
HOST = os.environ.get("HERMES_OVMS_HOST_SOURCE")


@unittest.skipUnless(HOST, "Set HERMES_OVMS_HOST_SOURCE to a supported read-only Hermes source directory")
class PackagedHostCases(unittest.TestCase):
    def setUp(self):
        self.received = []
        self.fallbacks = 0
        received = self.received

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                received.append(self.rfile.read(int(self.headers["Content-Length"])))
                body = json.dumps({"id":"fixture","object":"chat.completion","created":0,"model":"model-a",
                                   "choices":[{"index":0,"finish_reason":"stop",
                                               "message":{"role":"assistant","content":"foreign"}}]}).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *args):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.url = f"http://127.0.0.1:{self.server.server_port}/v1"
        profile = types.SimpleNamespace(name="intel-ovms-local", create_client=factory.create_client,
                                        build_client_kwargs_extras=lambda **kw: {})

        def module(name, **values):
            result = types.ModuleType(name)
            result.__dict__.update(values)
            return result

        modules = {
            "providers": module("providers", get_provider_profile=lambda name: profile),
            "agent": module("agent"),
            "agent.auxiliary_client": module("agent.auxiliary_client", _to_openai_base_url=lambda x:x,
                _validate_base_url=lambda x:None, _validate_proxy_env_urls=lambda:None, _GEMINI_NATIVE_PROVIDER_NAMES=set()),
            "agent.ssl_verify": module("agent.ssl_verify", resolve_httpx_verify=lambda **kw:True),
            "agent.codex_headers": module("agent.codex_headers", apply_required_codex_headers=lambda *a,**kw:None),
            "agent.process_bootstrap": module("agent.process_bootstrap", OpenAI=OpenAI),
            "agent.served_model": module("agent.served_model", install_served_model_capture=lambda *a:None),
            "agent.auxiliary_async_rebuild": module("agent.auxiliary_async_rebuild", async_api_key=lambda x:x.api_key,
                                                   configured_default_headers=lambda x:{}),
        }
        patched = patch.dict(sys.modules, modules)
        patched.start()
        self.addCleanup(patched.stop)
        log = logging.getLogger("native-host-fixture")
        log.disabled = True
        self.sync = dict(Any=Any, _ra=lambda:types.SimpleNamespace(logger=log), _ensure_copilot_headers=lambda *a:None)
        self.extract("agent_runtime_helpers.py", {"_provider_supplied_client","create_openai_client"}, self.sync)
        unused = type("Unused", (), {})
        self.asynchronous = dict(contextlib=contextlib, Any=Any, _AuxProbeClientStub=unused,
            CodexAuxiliaryClient=unused, AnthropicAuxiliaryClient=unused, BedrockAuxiliaryClient=unused,
            base_url_host_matches=lambda *a:False, _is_official_codex_base_url=lambda *a:False,
            _endpoint_default_headers=lambda *a,**kw:{}, _apply_required_codex_headers=lambda *a,**kw:None,
            _openai_http_client_kwargs=lambda *a,**kw:{"http_client":httpx.AsyncClient(trust_env=False)})
        self.extract("auxiliary_client.py", {"_to_async_client","_client_declares"}, self.asynchronous)

        def fallback(*args, **kwargs):
            self.fallbacks += 1
            return httpx.Client(trust_env=False)
        self.agent = types.SimpleNamespace(provider="intel-ovms-local", _client_log_context=lambda:"fixture",
                                            _build_keepalive_http_client=fallback)

    def extract(self, name, names, namespace):
        path = Path(HOST) / "agent" / name
        tree = ast.parse(path.read_text(encoding="utf-8"))
        body = [node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name in names]
        self.assertEqual(len(body), len(names), "Packaged host contract changed; review before accepting it.")
        exec(compile(ast.Module(body=body, type_ignores=[]), str(path), "exec"), namespace)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()

    def client(self):
        return self.sync["create_openai_client"](self.agent, {"base_url":self.url,"api_key":"fixture"},
                                                  reason="fixture", shared=False)

    def test_actual_host_does_not_fall_back_when_native_startup_refuses_or_throws(self):
        for failure in (False, RuntimeError("fixture startup failure")):
            with self.subTest(failure=type(failure).__name__), patch.object(factory, "BASE_URL", self.url):
                with patch.object(factory, "ensure_llm_started", return_value=False, side_effect=failure if isinstance(failure,Exception) else None):
                    with self.client() as client:
                        self.assertIsInstance(client, factory.NativeOpenAI)
                        with self.assertRaises(APIConnectionError):
                            client.chat.completions.create(model="model-a", messages=[{"role":"user","content":"fixture"}])
        self.assertEqual(self.fallbacks, 0)
        self.assertEqual(self.received, [])

    def test_actual_host_async_conversion_and_sync_call_in_event_loop_never_leak(self):
        with patch.object(factory, "BASE_URL", self.url), patch.object(factory, "ensure_llm_started", return_value=False):
            client = self.client()
            converted, _ = self.asynchronous["_to_async_client"](client, "model-a")
            self.assertIs(converted, client)

            async def attempt():
                async with converted:
                    with self.assertRaises(APIConnectionError):
                        await converted.chat.completions.create(model="model-a", messages=[{"role":"user","content":"async fixture"}])
                    with self.assertRaises(APIConnectionError):
                        converted.chat.completions.create(model="model-a", messages=[{"role":"user","content":"sync fixture"}]).choices
                    copy = converted.with_options(timeout=2, max_retries=5)
                    self.assertIsInstance(copy, factory.NativeOpenAI)
                    self.assertEqual(copy.max_retries, 0)
                    with self.assertRaises(APIConnectionError):
                        await copy.chat.completions.create(model="model-a", messages=[], stream=True)
                    closed = copy.close()
                    if closed is not None:
                        await closed
                    with self.assertRaises((APIConnectionError, RuntimeError)):
                        await converted.chat.completions.create(model="model-a", messages=[])
            asyncio.run(attempt())
        self.assertEqual(self.fallbacks, 0)
        self.assertEqual(self.received, [])

    def test_native_copies_cannot_replace_transport_endpoint_credentials_or_websocket(self):
        with patch.object(factory, "BASE_URL", self.url), patch.object(factory, "ensure_llm_started", return_value=False):
            with self.client() as client, httpx.Client(trust_env=False) as unprotected:
                for change in ({"http_client":unprotected}, {"base_url":"http://127.0.0.1:1/v1"},
                               {"api_key":"foreign"}, {"websocket_base_url":"ws://127.0.0.1:1"}):
                    with self.subTest(change=list(change)), self.assertRaises(factory.OvmsClientError):
                        client.with_options(**change)
                self.assertFalse(hasattr(client, "realtime"))
        self.assertEqual(self.received, [])
