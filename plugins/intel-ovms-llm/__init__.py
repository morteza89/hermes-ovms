from providers import register_provider
from providers.base import ProviderProfile

from .runtime import BASE_URL, current_aliases_from_config, ensure_llm_started, model_aliases


class OvmsProviderProfile(ProviderProfile):
    def fetch_models(self, *, api_key=None, base_url=None, timeout=8.0):
        aliases = model_aliases(timeout=timeout)
        if aliases:
            return list(aliases)
        configured = current_aliases_from_config()
        return list(configured) if configured else None

    def create_client(self, **client_kwargs):
        if not ensure_llm_started():
            raise RuntimeError("OVMS LLM runtime is unavailable.")

        from openai import OpenAI

        return OpenAI(
            api_key="no-key-required",
            base_url=BASE_URL,
            timeout=client_kwargs.get("timeout", 120),
        )


profile = OvmsProviderProfile(
    name="intel-ovms-local",
    aliases=("ovms", "intel-ovms"),
    display_name="Intel OVMS local",
    description="Local LLM inference through Intel OpenVINO Model Server",
    env_vars=("HERMES_OVMS_API_KEY", "HERMES_OVMS_BASE_URL"),
    base_url=BASE_URL,
    auth_type="api_key",
    fallback_models=tuple(current_aliases_from_config()),
    model_aliases={alias: alias for alias in current_aliases_from_config()},
)

register_provider(profile)
