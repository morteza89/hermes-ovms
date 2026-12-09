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
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        root = Path(cls.temp.name)
        native = Path(__file__).resolve().parents[1]
        source = native.parent / "dist/hermes-native-src"
        sys.path.insert(0, str(source))
        os.environ.update(HERMES_HOME=str(root / "home"), LOCALAPPDATA=str(root), TEST_HOSTED_SECRET="test-only",
                  OPENAI_ORG_ID="fixture-org", OPENAI_PROJECT_ID="fixture-project")
        import providers

        merged = root / "plugins/model-providers"
        shutil.copytree(source / "plugins/model-providers", merged)
        shutil.copytree(native / "overlay/plugins/model-providers", merged, dirs_exist_ok=True)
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
            return actual_popen([sys._base_executable, "-IB", __file__, "--serve", args[6]], **kwargs)

        launch = Mock(side_effect=fixture)
        with patch.object(self.runtime, "subprocess", SimpleNamespace(Popen=launch, DEVNULL=subprocess.DEVNULL,
                                          CREATE_NO_WINDOW=subprocess.CREATE_NO_WINDOW)):
            agent = SimpleNamespace(provider=self.profile.name)
            for model in self.profile.fallback_models:
                with _provider_supplied_client(agent, {"api_key": "never-forward"}) as client:
                    result = client.chat.completions.create(model=model, messages=[{"role": "user", "content": "hi"}])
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
            with self.assertRaisesRegex(httpcore.ConnectError, "not owned"):
                worker.connect(self.exe, None, 1)
            foreign.settimeout(1)
            with foreign.accept()[0] as peer:
                peer.settimeout(1)
                self.assertEqual(peer.recv(1), b"")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--serve"]:
        serve(int(sys.argv[2]))
    else:
        unittest.main()