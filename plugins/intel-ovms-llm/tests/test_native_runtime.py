import json
import os
import tempfile
import unittest
from pathlib import Path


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

    def test_aliases_read_from_llm_config(self):
        Path(self.temp.name).joinpath("llm.json").write_text(
            json.dumps({"mediapipe_config_list": [{"name": "model-a"}, {"name": "model-b"}]}),
            encoding="utf-8",
        )
        self.assertEqual(runtime.current_aliases_from_config(), ("model-a", "model-b"))

    def test_aliases_ignore_missing_config(self):
        self.assertEqual(runtime.current_aliases_from_config(), ())


if __name__ == "__main__":
    unittest.main()
