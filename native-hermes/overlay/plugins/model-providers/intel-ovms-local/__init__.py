import os
from pathlib import Path

from providers import register_provider
from providers.base import ProviderProfile


MODELS = ("qwen3.5-4b-int4-ov", "Qwen3.8-27B-int4-ov")
ROOT = Path(os.environ.get("LOCALAPPDATA") or Path.home() / "AppData/Local") / "HermesIntelOvms"
EXECUTABLE = ROOT / "runtime/ovms.exe"
CONFIG = ROOT / "models/llm.json"


class IntelOvmsProfile(ProviderProfile):
    def fetch_models(self, **kwargs):
        return list(MODELS)

    def create_client(self, **kwargs):
        from .runtime import make_client

        return make_client(EXECUTABLE, CONFIG, kwargs.get("timeout", 120))


register_provider(IntelOvmsProfile(
    name="intel-ovms-local", aliases=("intel-ovms", "ovms"),
    display_name="Intel OVMS local", description="Local inference with OpenVINO Model Server",
    auth_type="external_process", process_command=str(EXECUTABLE),
    base_url="acp://intel-ovms-local", supports_health_check=False,
    fallback_models=MODELS, model_aliases={model: model for model in MODELS},
))