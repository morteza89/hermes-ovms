"""Hermes client-factory seam (ProviderProfile.create_client, strict_client=True at 28829d1). DISABLED.

Hermes 28829d1 was inspected as source only and never executed here. The approved client now supplies the
`HERMES_ASYNC_CLIENT` hook that `_to_async_client` dispatches to (tested only against an excerpt of that line).
Unverified there: Hermes's async client cache/close/eviction and fallback code around the hook, and the
interrupt force-close that walks client._client._transport._pool (absent here). The pinned Hermes v0.22.0
has no such seam. Until verified the factory refuses to build a client, so nothing can fall back or bypass.
"""

ENABLED = False


class FactoryDisabled(RuntimeError):
    pass


def create_client(**client_kwargs):
    raise FactoryDisabled('intel-ovms-llm client factory is disabled (experimental, unverified Hermes integration).')
