import json
import os
import tempfile
import unittest
import contextlib
import asyncio
import importlib
import importlib.util
import socket
import subprocess
import sys
import threading
import time
import types
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]

package = types.ModuleType("native_fixture")
package.__path__ = [str(ROOT)]
sys.modules[package.__name__] = package
runtime = importlib.import_module("native_fixture.runtime")
native = importlib.import_module("native_fixture.native")


class NativeRuntimeCases(unittest.TestCase):
    def setUp(self):
        self.old_root = os.environ.get("HERMES_OVMS_ROOT")
        self.temp = tempfile.TemporaryDirectory()
        os.environ["HERMES_OVMS_ROOT"] = self.temp.name
        for name in ("REST_PORT", "GRPC_PORT"):
            with socket.socket() as reservation:
                reservation.bind(("127.0.0.1", 0))
                patched = patch.object(runtime, name, reservation.getsockname()[1])
                patched.start()
                self.addCleanup(patched.stop)

    def tearDown(self):
        runtime.stop_owned()
        if self.old_root is None:
            os.environ.pop("HERMES_OVMS_ROOT", None)
        else:
            os.environ["HERMES_OVMS_ROOT"] = self.old_root
        self.temp.cleanup()

    def test_ovms_root_uses_environment(self):
        self.assertEqual(runtime.ovms_root(), Path(self.temp.name))

    def test_external_config_is_used_when_present(self):
        with tempfile.TemporaryDirectory() as parent:
            os.environ["HERMES_OVMS_ROOT"] = str(Path(parent) / "deployment")
            external = Path(parent) / "ovms-models" / "llm.json"
            self.assertEqual(runtime.ovms_llm_config(), Path(parent) / "deployment" / "llm.json")
            external.parent.mkdir()
            external.write_text('{"mediapipe_config_list": [{"name": "extra-model"}]}', encoding="utf-8")
            self.assertEqual(runtime.ovms_llm_config(), external)
            self.assertEqual(runtime.current_aliases_from_config(), ("extra-model",))

    def test_aliases_read_from_llm_config(self):
        Path(self.temp.name).joinpath("llm.json").write_text(
            json.dumps({"mediapipe_config_list": [{"name": "model-a"}, {"name": "model-b"}]}),
            encoding="utf-8",
        )
        self.assertEqual(runtime.current_aliases_from_config(), ("model-a", "model-b"))

    def test_aliases_ignore_missing_config(self):
        self.assertEqual(runtime.current_aliases_from_config(), ())

    def test_aliases_read_from_model_group_config(self):
        Path(self.temp.name).joinpath("llm.json").write_text(
            json.dumps({"model_config_list": [{"config": {"name": "model-a"}}, {"config": {"name": "model-b"}}]}),
            encoding="utf-8",
        )
        self.assertEqual(runtime.current_aliases_from_config(), ("model-a", "model-b"))

    def test_launch_disables_bytecode_writes(self):
        executable = runtime.ovms_executable()
        executable.parent.mkdir(parents=True)
        executable.touch()
        runtime.ovms_llm_config().write_text('{"mediapipe_config_list":[{"name":"model-a"}]}')
        with patch.object(native, "OwnedProcess") as owned, patch.object(runtime, "ovms_is_ready", return_value=True), patch.object(runtime.subprocess, "Popen") as launch:
            launch.return_value.poll.return_value = None
            self.assertTrue(runtime.ensure_llm_started())
            owned.return_value.process = launch.return_value
        self.assertEqual(launch.call_args.kwargs["env"]["PYTHONDONTWRITEBYTECODE"], "1")

    def test_external_config_launch_enables_idle_management(self):
        with tempfile.TemporaryDirectory() as parent:
            os.environ["HERMES_OVMS_ROOT"] = str(Path(parent) / "deployment")
            executable = runtime.ovms_executable()
            executable.parent.mkdir(parents=True)
            executable.touch()
            external = Path(parent) / "ovms-models" / "llm.json"
            external.parent.mkdir()
            external.write_text('{"mediapipe_config_list":[{"name":"model-a"}]}')
            with patch.object(native, "OwnedProcess") as owned, patch.object(runtime, "ovms_is_ready", return_value=True), patch.object(runtime.subprocess, "Popen") as launch:
                launch.return_value.poll.return_value = None
                self.assertTrue(runtime.ensure_llm_started())
                owned.return_value.process = launch.return_value
            arguments = launch.call_args.args[0]
            self.assertIn("--idle_unload_timeout_seconds", arguments)
            self.assertEqual(arguments[arguments.index("--idle_unload_timeout_seconds") + 1], "60")

    @contextlib.contextmanager
    def listener(self, aliases):
        received = []

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                received.append(self.path)
                payload = json.dumps({"data": [{"id": name} for name in aliases]}).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, *args):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        port = server.server_address[1]
        try:
            with patch.object(runtime, "REST_PORT", port), patch.object(runtime, "BASE_URL", f"http://127.0.0.1:{port}/v1"):
                yield received
        finally:
            server.shutdown()
            server.server_close()
            thread.join()

    def fixture_config(self):
        runtime.ovms_llm_config().write_text('{"mediapipe_config_list":[{"name":"model-a"},{"name":"model-b"}]}')
        return runtime.ovms_llm_config()

    def test_foreign_http200_and_alias_impostor_never_receive_request_or_launch(self):
        executable = runtime.ovms_executable()
        executable.parent.mkdir(parents=True)
        executable.touch()
        self.fixture_config()
        for aliases in ([], ["model-a", "model-b"]):
            with self.subTest(aliases=aliases), self.listener(aliases) as received, patch.object(runtime.subprocess, "Popen") as launch:
                self.assertFalse(runtime.ovms_is_ready())
                self.assertFalse(runtime.ensure_llm_started())
                self.assertEqual(received, [])
                launch.assert_not_called()

    @unittest.skipUnless(os.name == "nt", "Windows process ownership")
    def test_connected_socket_rejects_alias_impostor_before_get_or_prompt(self):
        executable = Path(sys._base_executable)
        config = self.fixture_config()
        process = subprocess.Popen([str(executable), "-c", "import time;time.sleep(60)"])
        runtime._owned = native.OwnedProcess(process, executable, config, native.fingerprint(executable, config))
        with self.listener(["model-a", "model-b"]) as received:
            self.assertFalse(runtime.ovms_is_ready())
            with runtime.owned_http_client(2) as client:
                with self.assertRaises(Exception):
                    client.post(runtime.BASE_URL + "/chat/completions", json={"messages":[{"content":"fixture prompt"}]})
            self.assertEqual(received, [])
        runtime.stop_owned()
        self.assertIsNotNone(process.poll())

    @unittest.skipUnless(os.name == "nt", "Windows process ownership")
    def test_owned_readiness_aliases_generation_and_cleanup(self):
        executable = Path(sys._base_executable)
        config = self.fixture_config()
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            port = reservation.getsockname()[1]
        script = """import sys,json
from http.server import BaseHTTPRequestHandler,HTTPServer
class Handler(BaseHTTPRequestHandler):
 def do_GET(self):
  data=json.dumps({'data':[{'id':x} for x in json.load(open(sys.argv[2]))]}).encode()
  self.send_response(200);self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data)
 def do_POST(self):
  request=json.loads(self.rfile.read(int(self.headers['Content-Length'])))
  if request.get('stream'):
   chunk={'id':'fixture','object':'chat.completion.chunk','created':0,'model':request['model'],'choices':[{'index':0,'finish_reason':None,'delta':{'content':'fixture reply'}}]}
   data=('data: '+json.dumps(chunk)+'\\n\\ndata: [DONE]\\n\\n').encode()
   self.send_response(200);self.send_header('Content-Type','text/event-stream');self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data);return
  data=json.dumps({'id':'fixture','object':'chat.completion','created':0,'model':request['model'],'choices':[{'index':0,'finish_reason':'stop','message':{'role':'assistant','content':'fixture reply'}}]}).encode()
  self.send_response(200);self.send_header('Content-Length',str(len(data)));self.end_headers();self.wfile.write(data)
 def log_message(self,*args): pass
HTTPServer(('127.0.0.1',int(sys.argv[1])),Handler).serve_forever()
"""
        aliases = Path(self.temp.name) / "aliases.json"
        aliases.write_text("[]")
        process = subprocess.Popen([str(executable), "-c", script, str(port), str(aliases)])
        runtime._owned = native.OwnedProcess(process, executable, config, native.fingerprint(executable, config))
        with patch.object(runtime, "REST_PORT", port), patch.object(runtime, "BASE_URL", f"http://127.0.0.1:{port}/v1"):
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                with socket.socket() as probe:
                    if probe.connect_ex(("127.0.0.1", port)) == 0:
                        break
                time.sleep(.02)
            self.assertFalse(runtime.ovms_is_ready())
            aliases.write_text('["model-a"]')
            self.assertFalse(runtime.ovms_is_ready())
            aliases.write_text('["model-a","model-b"]')
            self.assertTrue(runtime.ovms_is_ready())
            self.assertTrue(runtime.ensure_llm_started())
            self.assertEqual(runtime.model_aliases(), ("model-a", "model-b"))
            factory = importlib.import_module("native_fixture.factory")
            with patch.object(factory, "BASE_URL", runtime.BASE_URL), factory.create_client(timeout=2) as client:
                for model in ("model-a", "model-b"):
                    response = client.chat.completions.create(model=model, messages=[{"role":"user","content":"fixture prompt"}])
                    self.assertEqual(response.choices[0].message.content, "fixture reply")
                async def mixed_calls():
                    for model in ("model-a", "model-b"):
                        result = await client.chat.completions.create(model=model, messages=[{"role":"user","content":"async fixture"}])
                        self.assertEqual(result.choices[0].message.content, "fixture reply")
                        sync = client.chat.completions.create(model=model, messages=[{"role":"user","content":"sync in loop"}])
                        self.assertEqual(sync.choices[0].message.content, "fixture reply")
                        self.assertIs(await sync, sync._result)
                    stream = await client.chat.completions.create(model="model-a",messages=[],stream=True)
                    self.assertEqual("".join([chunk.choices[0].delta.content async for chunk in stream]), "fixture reply")
                    with client.chat.completions.create(model="model-b",messages=[],stream=True) as sync_stream:
                        self.assertEqual("".join(chunk.choices[0].delta.content for chunk in sync_stream), "fixture reply")
                    copy = client.with_options(timeout=3)
                    self.assertIsInstance(copy, factory.NativeOpenAI)
                    self.assertEqual((await copy.chat.completions.create(model="model-b", messages=[])).choices[0].message.content, "fixture reply")
                    await copy.close()
                    with self.assertRaises(Exception):
                        await client.chat.completions.create(model="model-a", messages=[])
                asyncio.run(mixed_calls())
            config.write_text('{"mediapipe_config_list":[{"name":"changed"}]}')
            self.assertFalse(runtime.ovms_is_ready())
            runtime.stop_owned()
            self.assertIsNotNone(process.poll())

    def test_timeout_only_stops_spawned_child_and_concurrent_calls_launch_once(self):
        executable = runtime.ovms_executable()
        executable.parent.mkdir(parents=True)
        executable.touch()
        self.fixture_config()
        with patch.object(native, "OwnedProcess") as owned, patch.object(runtime, "ovms_is_ready", return_value=False), patch.object(runtime.subprocess, "Popen") as launch:
            process = launch.return_value
            process.poll.return_value = None
            owned.return_value.process = process
            self.assertFalse(runtime.ensure_llm_started(timeout_seconds=0))
            process.terminate.assert_called_once()
            owned.return_value.close.assert_called_once()
        with patch.object(native, "OwnedProcess") as owned, patch.object(runtime, "ovms_is_ready", return_value=True), patch.object(runtime.subprocess, "Popen") as launch:
            launch.return_value.poll.return_value = None
            owned.return_value.process = launch.return_value
            results = []
            threads = [threading.Thread(target=lambda: results.append(runtime.ensure_llm_started())) for _ in range(4)]
            for thread in threads:
                thread.start()
            for thread in threads:
                thread.join(5)
            self.assertEqual(results, [True] * 4)
            launch.assert_called_once()

    def test_native_entrypoint_uses_owned_factory_not_unchecked_openai_client(self):
        registered = []
        providers = types.ModuleType("providers")
        providers.register_provider = registered.append
        base = types.ModuleType("providers.base")
        class Profile:
            def __init__(self, **kwargs):
                pass
        base.ProviderProfile = Profile
        factory = importlib.import_module("native_fixture.factory")
        spec = importlib.util.spec_from_file_location("native_fixture.entry", ROOT / "__init__.py")
        spec.submodule_search_locations = None
        module = importlib.util.module_from_spec(spec)
        with patch.dict(sys.modules, {"providers":providers,"providers.base":base}), patch.object(factory, "create_client", return_value="owned") as create:
            spec.loader.exec_module(module)
            self.assertEqual(registered, [module.profile])
            self.assertEqual(module.profile.create_client(timeout=7), "owned")
            create.assert_called_once_with(timeout=7)

    @unittest.skipUnless(os.name == "nt", "Windows launch mutex")
    def test_launch_mutex_serializes_other_worker_processes(self):
        script = """import sys,types,importlib
from pathlib import Path
package=types.ModuleType('lock_fixture');package.__path__=[sys.argv[1]];sys.modules[package.__name__]=package
native=importlib.import_module('lock_fixture.native')
try:
 with native.launch_lock(Path(sys.argv[2]),0): sys.exit(1)
except OSError: sys.exit(0)
"""
        with native.launch_lock(runtime.ovms_root(), 1):
            child = subprocess.run([sys._base_executable, "-B", "-c", script, str(ROOT), self.temp.name],
                                   timeout=5, capture_output=True)
            self.assertEqual(child.returncode, 0, child.stderr)


if __name__ == "__main__":
    unittest.main()
