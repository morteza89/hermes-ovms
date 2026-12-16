"""Inert experimental entry point, independent of the optional Hermes provider host."""

from .manager import Description, Manager, ManagerPin

ENABLED = False


class FactoryDisabled(RuntimeError):
    pass


def create_client(**kwargs):
    raise FactoryDisabled("The experimental enrolled factory is not enabled.")


def register(context):
    return None
