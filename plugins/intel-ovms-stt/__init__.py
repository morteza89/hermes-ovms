from .provider import OvmsProvider


_provider = OvmsProvider()


def register(ctx):
    ctx.register_transcription_provider(_provider)