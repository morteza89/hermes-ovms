from .provider import OvmsProvider
from .manager import resolve


_provider = OvmsProvider(resolve)


def register(ctx):
    ctx.register_transcription_provider(_provider)