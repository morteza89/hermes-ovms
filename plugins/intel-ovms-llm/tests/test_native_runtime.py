import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]

import importlib.util
spec = importlib.util.spec_from_file_location("intel_ovms_runtime", ROOT / "runtime.py")
runtime = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runtime)


class NativeRuntimeCases(unittest.TestCase):
    def setUp(self):
        self.old_root = os.environ.get("HERMES_OVMS_ROOT")
        self.temp = tempfile.TemporaryDirectory()
        os.environ["HERMES_OVMS_ROOT"] = self.temp.name

    def tearDown(self):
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
        runtime.ovms_llm_config().touch()
        with patch.object(runtime, "ovms_is_ready", side_effect=[False, True]), patch.object(runtime.subprocess, "Popen") as launch:
            self.assertTrue(runtime.ensure_llm_started())
        self.assertEqual(launch.call_args.kwargs["env"]["PYTHONDONTWRITEBYTECODE"], "1")

    def test_external_config_launch_enables_idle_management(self):
        with tempfile.TemporaryDirectory() as parent:
            os.environ["HERMES_OVMS_ROOT"] = str(Path(parent) / "deployment")
            executable = runtime.ovms_executable()
            executable.parent.mkdir(parents=True)
            executable.touch()
            external = Path(parent) / "ovms-models" / "llm.json"
            external.parent.mkdir()
            external.touch()
            with patch.object(runtime, "ovms_is_ready", side_effect=[False, True]), patch.object(runtime.subprocess, "Popen") as launch:
                self.assertTrue(runtime.ensure_llm_started())
            arguments = launch.call_args.args[0]
            self.assertIn("--idle_unload_timeout_seconds", arguments)
            self.assertEqual(arguments[arguments.index("--idle_unload_timeout_seconds") + 1], "60")


if __name__ == "__main__":
    unittest.main()
