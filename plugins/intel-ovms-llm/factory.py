"""Provider-owned client factory for the seamless OVMS integration."""

from openai import OpenAI

from .runtime import BASE_URL, ensure_llm_started

ENABLED = True


class OvmsClientError(RuntimeError):
    pass


def create_client(**client_kwargs):
    if not ensure_llm_started():
        raise OvmsClientError("OVMS LLM runtime is unavailable.")
    return OpenAI(
        api_key="no-key-required",
        base_url=BASE_URL,
        timeout=client_kwargs.get("timeout", 120),
    )
