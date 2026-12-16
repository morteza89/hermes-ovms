import atexit
from importlib.util import module_from_spec, spec_from_file_location
import os
from pathlib import Path

from agent.transcription_provider import TranscriptionProvider


MODEL = "whisper-large-v3-turbo-fp16-ov"
ROOT = Path(os.environ.get("LOCALAPPDATA") or Path.home() / "AppData/Local") / "HermesIntelOvms"
RUNTIME_PATH = Path(__file__).resolve().parents[2] / "model-providers/intel-ovms-local/runtime.py"


class IntelWhisper(TranscriptionProvider):
    name = "intel-ovms-stt"
    display_name = "Intel OVMS Whisper"

    def __init__(self):
        spec = spec_from_file_location(__name__ + ".runtime", RUNTIME_PATH)
        runtime = module_from_spec(spec)
        spec.loader.exec_module(runtime)
        self.executable = ROOT / "runtime/ovms.exe"
        self.config = ROOT / "models/whisper.json"
        self.worker = runtime.Worker()
        self.make_client = runtime.make_client
        self.describe_error = runtime.transcription_error
        atexit.register(self.worker.close)

    def list_models(self):
        return [{"id": MODEL, "display": "Whisper large v3 turbo"}]

    def is_available(self):
        return self.executable.is_file() and self.config.is_file()

    def transcribe(self, file_path, *, model=None, language=None, **extra):
        failure = {"success": False, "transcript": "", "provider": self.name}
        if model not in (None, MODEL):
            return {**failure, "error": "Unknown bundled Whisper model."}
        options = {"language": language} if language else {}
        self.worker.last_error = None
        try:
            with Path(file_path).open("rb") as audio, self.make_client(
                self.executable, self.config, 120, worker=self.worker
            ) as client:
                result = client.audio.transcriptions.create(
                    model=MODEL, file=("recording" + Path(file_path).suffix, audio), **options
                )
            return {"success": True, "transcript": result.text.strip(), "provider": self.name}
        except Exception as exc:
            return {**failure, "error": self.describe_error(exc, self.worker)}


def register(ctx):
    ctx.register_transcription_provider(IntelWhisper())