"""Standalone pinned Hermes voice dispatch; optional offline GPU fixture via --deployment."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import wave


DEPLOYMENT = None


def serve(port):
    from http.server import BaseHTTPRequestHandler, HTTPServer
    from email.parser import BytesParser
    from email.policy import default

    class Whisper(BaseHTTPRequestHandler):
        def do_POST(self):
            assert self.path == "/v1/audio/transcriptions" and "authorization" not in self.headers
            data = self.rfile.read(int(self.headers["Content-Length"]))
            message = BytesParser(policy=default).parsebytes(
                f"Content-Type: {self.headers['Content-Type']}\r\n\r\n".encode() + data)
            fields = {part.get_param("name", header="Content-Disposition"): part.get_payload(decode=True)
                      for part in message.iter_parts()}
            assert fields["model"] == b"whisper-large-v3-turbo-fp16-ov" and fields["file"][:4] == b"RIFF"
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b'{"text":"The local recording was received."}')

    HTTPServer(("127.0.0.1", port), Whisper).serve_forever()


class NativeVoice(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        native = Path(__file__).resolve().parents[1]
        cls.temp = tempfile.TemporaryDirectory(dir=native.parent / "dist")
        cls.addClassCleanup(cls.temp.cleanup)
        root = Path(cls.temp.name)
        source = Path(os.environ.get("HERMES_TEST_SOURCE", native.parent / "dist/hermes-candidate-src"))
        sys.path.insert(0, str(source))
        home = root / "home"
        home.mkdir()
        os.environ.update(HERMES_HOME=str(home), LOCALAPPDATA=str(root),
                          HERMES_BUNDLED_PLUGINS=str(source / "plugins"))
        shutil.copyfile(source / "scripts/native-intel-profile.yaml", home / "config.yaml")
        from agent.transcription_registry import get_provider
        from hermes_cli.plugins import discover_plugins

        discover_plugins()
        cls.provider = get_provider("intel-ovms-stt")
        assert cls.provider is not None, "Bundled STT backend not discovered"
        cls.addClassCleanup(cls.provider.worker.close)
        cls.wav = root / "synthetic.wav"
        with wave.open(str(cls.wav), "wb") as writer:
            writer.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
            writer.writeframes(bytes(32000))

    def test_missing_assets(self):
        from tools.voice_mode import transcribe_recording

        result = transcribe_recording(str(self.wav))
        self.assertFalse(result["success"], result)
        self.assertEqual(result["provider"], "intel-ovms-stt")
        self.assertIsNone(self.provider.worker.child)

    def test_voice_upload(self):
        from tools.voice_mode import check_voice_requirements, transcribe_recording

        provider = self.provider
        provider.executable.parent.mkdir(parents=True)
        provider.config.parent.mkdir(parents=True)
        self.addCleanup(shutil.rmtree, provider.config.parents[1])
        self.addCleanup(provider.worker.close)
        provider.executable.touch()
        provider.config.write_text("{}")
        self.assertTrue(check_voice_requirements()["stt_available"])
        self.assertIsNone(provider.worker.child)

        def launch(executable, config, rest, grpc):
            self.assertEqual(config, provider.executable.parents[1] / "models/whisper.json")
            self.assertNotEqual(rest, grpc)
            return subprocess.Popen([sys._base_executable, "-IB", __file__, "--serve", str(rest)])

        with patch.dict(provider.make_client.__globals__, _launch=launch):
            result = transcribe_recording(str(self.wav))
            self.assertEqual(result.get("transcript"), "The local recording was received.", result)
            child = provider.worker.child
            self.assertEqual(transcribe_recording(str(self.wav)), result)
            self.assertIs(provider.worker.child, child)
        provider.worker.close()
        self.assertIsNotNone(child.poll())

    def test_transcription_failure_is_actionable_and_redacted(self):
        from contextlib import ExitStack
        from unittest.mock import Mock
        import httpx
        from openai import BadRequestError
        from tools.voice_mode import transcribe_recording

        secret = "private-audio-transcript-and-api-key"
        response = httpx.Response(400, request=httpx.Request("POST", "http://127.0.0.1/v1/audio/transcriptions"))
        client = Mock()
        client.audio.transcriptions.create.side_effect = BadRequestError(
            secret, response=response, body={"message": secret})
        with ExitStack() as stack:
            stack.enter_context(patch.object(self.provider, "is_available", return_value=True))
            stack.enter_context(patch.object(self.provider, "make_client",
                                            return_value=unittest.mock.MagicMock(
                                                __enter__=Mock(return_value=client))))
            result = transcribe_recording(str(self.wav))
        self.assertFalse(result["success"])
        self.assertIn("HTTP 400", result["error"])
        self.assertIn("audio format", result["error"])
        self.assertNotIn(secret, str(result))

    def test_gpu_voice(self):
        if DEPLOYMENT is None:
            self.skipTest("pass --deployment PATH for the offline hardware test")
        from tools.voice_mode import transcribe_recording

        provider = self.provider
        self.addCleanup(shutil.rmtree, provider.config.parents[1])
        self.addCleanup(provider.worker.close)
        catalog = json.loads((DEPLOYMENT / "whisper.json").read_text())
        entry, = catalog["mediapipe_config_list"]
        model = provider.config.parent / provider.default_model()
        self.assertEqual(entry["name"], model.name)
        shutil.copytree(DEPLOYMENT / "ovms", provider.executable.parent)
        shutil.copytree(DEPLOYMENT / entry["base_path"], model)
        self.assertIn('target_device: "GPU"', (model / "graph.pbtxt").read_text())
        entry["base_path"] = str(model)
        provider.config.write_text(json.dumps(catalog))
        wav = self.wav.with_name("speech.wav")
        subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                        "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Speech; "
                        "$voice=New-Object System.Speech.Synthesis.SpeechSynthesizer; "
                        "try { $voice.SetOutputToWaveFile($env:SYNTH_WAV); "
                        "$voice.Speak('The blue train leaves the station at seven.') } finally { $voice.Dispose() }"],
                       env={**os.environ, "SYNTH_WAV": str(wav)}, check=True)
        result = transcribe_recording(str(wav))
        self.assertTrue(result["success"], result)
        self.assertEqual(result.get("provider"), provider.name)
        self.assertIn("train", result["transcript"].lower(), result)
        print(f"GPU transcript: {result['transcript']} (owned REST port {provider.worker.port})")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--serve"]:
        serve(int(sys.argv[2]))
    else:
        if sys.argv[1:2] == ["--deployment"]:
            DEPLOYMENT = Path(sys.argv[2]).resolve(strict=True)
            del sys.argv[1:3]
        unittest.main()