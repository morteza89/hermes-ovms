"""Run as a standalone script with the Hermes Windows interpreter (-IB)."""

import importlib
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch


def serve(port):
    from http.server import BaseHTTPRequestHandler, HTTPServer

    class Chat(BaseHTTPRequestHandler):
        def do_POST(self):
            assert self.path == "/v1/chat/completions"
            assert not ({key.lower() for key in self.headers} & {"authorization", "openai-organization", "openai-project"})
            assert "TEST_HOSTED_SECRET" not in os.environ
            data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if data.get("stream"):
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.end_headers()
                for delta, finish in (
                    ({"role": "assistant", "content": "fixture "}, None),
                    ({"content": "stream"}, None),
                    ({"tool_calls": [{"index": 0, "id": "call_fixture", "type": "function",
                                     "function": {"name": "fixture_tool", "arguments": '{"ok":'}}]}, None),
                    ({"tool_calls": [{"index": 0, "function": {"arguments": "true}"}}]}, None),
                    ({}, "tool_calls"),
                ):
                    payload = {"id": str(os.getpid()), "object": "chat.completion.chunk", "created": 0,
                               "model": data["model"], "choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
                    self.wfile.write(("data: " + json.dumps(payload) + "\n\n").encode())
                    self.wfile.flush()
                    time.sleep(0.05)
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
                return
            payload = json.dumps({"id": str(os.getpid()), "model": data["model"], "choices": [
                {"index": 0, "message": {"role": "assistant", "content": "fixture reply"}, "finish_reason": "stop"}
            ]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    HTTPServer(("127.0.0.1", port), Chat).serve_forever()


class BundledProvider(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        native = Path(__file__).resolve().parents[1]
        cls.temp = tempfile.TemporaryDirectory(dir=native.parent / "dist")
        cls.addClassCleanup(cls.temp.cleanup)
        root = Path(cls.temp.name)
        source = Path(os.environ.get("HERMES_TEST_SOURCE", native.parent / "dist/hermes-candidate-src"))
        sys.path.insert(0, str(source))
        os.environ.update(HERMES_HOME=str(root / "home"), LOCALAPPDATA=str(root), TEST_HOSTED_SECRET="test-only",
                  OPENAI_ORG_ID="fixture-org", OPENAI_PROJECT_ID="fixture-project")
        import providers

        merged = root / "plugins/model-providers"
        shutil.copytree(source / "plugins/model-providers", merged)
        providers._BUNDLED_PLUGINS_DIR = merged
        cls.profile = providers.get_provider_profile("ovms")
        cls.runtime = importlib.import_module(cls.profile.__class__.__module__ + ".runtime")
        cls.exe = root / "HermesIntelOvms/runtime/ovms.exe"
        cls.exe.parent.mkdir(parents=True)
        cls.exe.touch()
        config = root / "HermesIntelOvms/models/llm.json"
        config.parent.mkdir(parents=True)
        config.write_text("{}")

    def tearDown(self):
        self.runtime._worker.close()

    def test_native_picker_and_switch(self):
        from providers import get_provider_profile, provider_source
        from hermes_cli import models
        from hermes_cli import model_setup_flows as wizard
        from hermes_cli.model_switch import switch_model
        from hermes_cli.runtime_provider import resolve_runtime_provider

        name = self.profile.name
        self.assertEqual(provider_source(name), "bundled")
        self.assertEqual(get_provider_profile("openrouter").name, "openrouter")
        self.assertNotEqual(get_provider_profile("anthropic"), self.profile)
        with patch.object(self.runtime, "_launch", side_effect=AssertionError("picker spawned OVMS")):
            self.assertTrue(models._provider_has_credentials(name))
            self.assertEqual(models.provider_model_ids(name), list(self.profile.fallback_models))
            with patch.object(wizard, "_pick_model_or_prompt", return_value=self.profile.fallback_models[1]) as pick, \
                    patch.object(wizard, "_finish_model") as finish:
                wizard._model_flow_plugin_provider({}, name)
                self.assertEqual(set(pick.call_args.args[0]), set(self.profile.fallback_models))
                self.assertEqual(finish.call_args.args[:2], (self.profile.fallback_models[1], name))
            for model in self.profile.fallback_models:
                chosen = switch_model(model, "openrouter", "stock-model", explicit_provider=name)
                self.assertTrue(chosen.success, chosen)
                self.assertEqual(chosen.new_model, model)
            route = resolve_runtime_provider(requested=name)
            self.assertEqual(route["command"], str(self.exe))
            self.assertEqual(route["api_mode"], "chat_completions")

    def test_chat_launch_reuse_and_shutdown(self):
        from types import SimpleNamespace
        from unittest.mock import Mock
        from agent.agent_runtime_helpers import _provider_supplied_client

        actual_popen = subprocess.Popen

        def fixture(args, **kwargs):
            self.assertEqual(args[0], str(self.exe))
            self.assertEqual(Path(args[2]), self.exe.parents[1] / "models/llm.json")
            self.assertEqual(args[4], "127.0.0.1")
            self.assertEqual(args[8], "127.0.0.1")
            self.assertNotEqual(args[6], args[10])
            self.assertEqual(kwargs["env"]["PYTHONDONTWRITEBYTECODE"], "1")
            return actual_popen([sys._base_executable, "-IB", __file__, "--serve", args[6]], **kwargs)

        launch = Mock(side_effect=fixture)
        with patch.object(self.runtime.subprocess, "Popen", launch):
            agent = SimpleNamespace(provider=self.profile.name)
            for model in self.profile.fallback_models:
                with _provider_supplied_client(agent, {"api_key": "never-forward"}) as client:
                    result = client.with_options(timeout=5).chat.completions.create(
                        model=model, messages=[{"role": "user", "content": "hi"}])
                    self.assertEqual(result.choices[0].message.content, "fixture reply")
                    self.assertEqual(result.id, str(self.runtime._worker.child.pid))
            launch.assert_called_once()
            child = self.runtime._worker.child
            self.runtime._worker.close()
            self.assertIsNotNone(child.poll())

    def test_reject_foreign_socket_before_sending(self):
        import httpcore

        with socket.socket() as foreign:
            foreign.bind(("127.0.0.1", 0))
            foreign.listen()
            worker = self.runtime._worker
            worker.child = subprocess.Popen([sys._base_executable, "-IS", "-c", "import time; time.sleep(20)"])
            worker.port = foreign.getsockname()[1]
            with self.assertRaisesRegex(httpcore.ConnectError, "ownership"):
                worker.connect(self.exe, None, 1)
            foreign.settimeout(1)
            with foreign.accept()[0] as peer:
                peer.settimeout(1)
                self.assertEqual(peer.recv(1), b"")

    def test_native_child_does_not_rewrite_python_caches(self):
        actual_popen = subprocess.Popen
        source = Path(self.temp.name) / "python-import-fixture"
        source.mkdir()
        (source / "bytecode_fixture.py").write_text("value = 42\n")

        def fixture(args, **kwargs):
            return actual_popen(
                [sys._base_executable, "-S", "-c",
                 f"import sys; sys.path.insert(0, {str(source)!r}); "
                 "import bytecode_fixture; print(bytecode_fixture.value)"], **kwargs)

        with patch.dict(os.environ, {"PYTHONDONTWRITEBYTECODE": "0"}), \
                patch.object(self.runtime.subprocess, "Popen", side_effect=fixture):
            child = self.runtime._launch(self.exe, self.exe.parents[1] / "models/llm.json", 1, 2)
            try:
                output, _ = child.communicate(timeout=10)
                self.assertEqual(child.returncode, 0, output)
                self.assertEqual(output.strip(), b"42")
                self.assertFalse((source / "__pycache__").exists())
            finally:
                if child.poll() is None:
                    child.terminate()
                    child.wait(timeout=10)

    def test_native_exit_diagnostics_are_bounded_and_redacted(self):
        from openai import APIConnectionError

        actual_popen = subprocess.Popen
        secret = "never-log-this-prompt-audio-or-credential"

        def fixture(args, **kwargs):
            return actual_popen([sys._base_executable, "-IB", "-c",
                                f"import sys; print('out of memory {secret}'); "
                                "print('x' * 100000); sys.exit(23)"], **kwargs)

        with patch.object(self.runtime.subprocess, "Popen", side_effect=fixture):
            with self.profile.create_client() as client:
                with self.assertRaisesRegex(APIConnectionError, "exit 23") as caught:
                    client.chat.completions.create(
                        model=self.profile.fallback_models[0], messages=[{"role": "user", "content": secret}])
        error = str(caught.exception)
        self.assertIn("memory exhausted", error)
        self.assertIn("intel-ovms-llm.log", error)
        log = Path(os.environ["HERMES_HOME"]) / "logs/intel-ovms-llm.log"
        self.assertIn("memory exhausted", log.read_text())
        self.assertNotIn(secret, error + log.read_text())
        self.assertLess(log.stat().st_size, 16384)
        self.assertIsNone(self.runtime._worker.child)
        diagnostics = self.runtime.Diagnostics(Path("llm.json"))
        try:
            for i in range(1000):
                diagnostics.classify(b"out of memory" if i % 2 else b"device not found")
            self.assertLessEqual(len(diagnostics.tail), 8)
            self.assertLessEqual(log.stat().st_size, 16384)
            self.assertLessEqual(log.with_suffix(".log.1").stat().st_size, 16384)
        finally:
            diagnostics.close()

    def test_pinned_turn_streams_http_chunks_and_tools(self):
        from types import SimpleNamespace
        from agent.agent_runtime_helpers import _provider_supplied_client
        from agent.turn_api_call import perform_api_call, _should_stream

        actual_popen = subprocess.Popen

        def fixture(args, **kwargs):
            return actual_popen([sys._base_executable, "-IB", __file__, "--serve", args[6]], **kwargs)

        agent = SimpleNamespace(
            provider=self.profile.name, base_url=self.profile.base_url, api_mode="chat_completions",
            _has_stream_consumers=lambda: True, _has_pending_redirect=lambda: False,
            session_id="fixture", platform="cli", model=self.profile.fallback_models[0],
            thinking_callback=None,
        )
        chunks = []

        def streaming(kwargs, on_first_delta):
            with agent.client.chat.completions.create(**kwargs, stream=True) as stream:
                for chunk in stream:
                    chunks.append(chunk)
                    if len(chunks) == 1:
                        on_first_delta()
            return chunks

        agent._interruptible_streaming_api_call = streaming
        agent._interruptible_api_call = lambda *a, **kw: self.fail("Hermes chose non-streaming dispatch")
        with patch.object(self.runtime.subprocess, "Popen", side_effect=fixture):
            with _provider_supplied_client(agent, {"api_key": "never-forward"}) as client:
                agent.client = client
                kwargs = {"model": agent.model, "messages": [{"role": "user", "content": "fixture"}]}
                verdict = perform_api_call(
                    agent, api_kwargs=kwargs, _original_api_kwargs=kwargs, _llm_middleware_trace=[],
                    _moa_prepared_request=None, _retry=None, thinking_spinner=None, retry_count=0,
                    api_call_count=1, api_request_id="fixture", effective_task_id="fixture",
                    turn_id="fixture", interrupted=False,
                )
        self.assertEqual(verdict.action, "fallthrough")
        self.assertEqual("".join(c.choices[0].delta.content or "" for c in chunks), "fixture stream")
        calls = [call for c in chunks for call in c.choices[0].delta.tool_calls or []]
        self.assertEqual(calls[0].function.name, "fixture_tool")
        self.assertEqual("".join(call.function.arguments or "" for call in calls), '{"ok":true}')
        self.assertEqual(chunks[-1].choices[0].finish_reason, "tool_calls")
        agent.base_url = "acp://fixture"
        self.assertFalse(_should_stream(agent))
        agent.base_url = self.profile.base_url
        agent._disable_streaming = True
        self.assertFalse(_should_stream(agent))
        agent._disable_streaming = False
        agent.provider = "copilot-acp"
        self.assertFalse(_should_stream(agent))


if __name__ == "__main__":
    if sys.argv[1:2] == ["--serve"]:
        serve(int(sys.argv[2]))
    else:
        unittest.main()