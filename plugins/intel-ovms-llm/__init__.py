"""Experimental, disabled by default. Registers nothing with Hermes."""
from .factory import ENABLED, FactoryDisabled, create_client
from .manager import Description, Manager, ManagerPin


def register(ctx):
    # The client factory is disabled; a profile name or URL alone must never route LLM traffic.
    return None
