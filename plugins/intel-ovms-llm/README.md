# Intel OVMS local model provider

This is the **native developer-demo path**, not a production-qualified integration. It registers `intel-ovms-local` with Hermes and supplies a stock OpenAI client over a process-checked HTTP transport.

For chat **and voice**, use Setup's **Launch Hermes** button or the root README's [supervised launch command](../../README.md#start-whisper-after-installation). In Hermes, `/model` selects a provider and model. `/voice on` and Ctrl+B require the separately enrolled Whisper service; starting an ordinary `hermes chat` does not provide that enrollment.

## What actually runs

| Component | Current role |
| --- | --- |
| `__init__.py`, `factory.py` | Enabled native provider; creates a stock `openai.OpenAI` client. |
| `runtime.py`, `native.py` | Starts OVMS on loopback REST 18082 and gRPC 18083, retaining its child handle. Reads `ovms-models\llm.json` when present, otherwise the deployment's `llm.json`. |
| `manager.py`, `transport.py` | Experimental enrolled transport. Native code reuses the typed Win32 and connected-socket primitives, **not** manager enrollment, replay filtering or its async adapter. |
| `enrolled.py` | Inert experimental entry point for standalone tests; no Hermes `providers` dependency or native registration. |

Native readiness requires every configured alias, a live held child with matching creation time and image, unchanged executable/config digests, and the server half of the exact connected socket owned by that child in Windows' TCP table. Every new HTTP request uses a newly approved connection; proxies, redirects and automatic retries are disabled. An HTTP 200 or a matching alias alone cannot authorize reuse. Configuration changes invalidate the current generation.

Hermes catches provider-construction exceptions and can otherwise fall back to an unchecked stock client. Startup refusal therefore returns a deny-only SDK client and fails at request time, never by requesting host fallback. `HERMES_SKIP_ASYNC_WRAP` preserves this client through the packaged 0.22 async converter; an adapter retains the same process-checked transport for async chat. Within an event loop, completion calls defer execution until awaited or consumed through synchronous attributes/iteration, so a synchronous call inside an async function is not silently turned into a coroutine. Async streaming, copies and close retain the ownership boundary. Websocket APIs and replacement endpoints/credentials/transports are refused. This is chat-completions support, not a guarantee for arbitrary SDK type-identity introspection or every newer Hermes wrapper.

Launches are serialized within the worker and across cooperating processes for the same root. Existing listeners are never adopted or stopped; a collision refuses startup without sending HTTP or prompts. Only a child launched by this worker can be reused. Timeout and normal worker exit stop that child using its retained process handle. An enrolled worker's descendants also remain contained by its supervisor job. An abrupt unenrolled worker exit can leave an orphan listener; another worker refuses it rather than guessing ownership. Use one supervised chat session at a time. Switching the installed 4B/27B aliases within that session reuses the same owned runtime.

The package manifest requires `openai>=2.24.0,<3.0.0`. It does not pin the experimental transport's complete dependency set. Runtime compatibility with the packaged Hermes, simultaneous Whisper/Qwen memory use and 27B performance need separate acceptance on the target machine. Local HTTP endpoints are unauthenticated; hosted-provider authentication and routing are outside this plugin.

## Experimental enrolled transport

The unused experimental implementation provides:

- An independently provisioned manager pin, LLM-specific worker record and tagged named-pipe exchange. It checks manager PID, creation time, image and digest before sending protocol bytes.
- A new approved loopback socket per Chat Completions request, with no redirects or connection reuse. It rejects changed generations, destinations, aliases and credentials.
- Stock OpenAI parsing for JSON, SSE and tool-call deltas; truncated streams without `[DONE]` are rejected. Request headers are restricted, non-success HTTP bodies are replaced, and one SDK debug-log record is filtered.
- Shared, bounded replay history across copies and async twins. Delivered keys are not silently forgotten: capacity exhaustion requires an explicitly created replacement client.
- Close/cancellation handling and an asyncio adapter with a process-wide cap of eight blocking manager calls. Saturation fails immediately rather than queuing.

It requires Python 3.11+ and exactly OpenAI 2.24.0, httpx 0.28.1 and httpcore 1.0.9. These are checks in the experimental code, **not** the current manifest's guarantees.

Important unresolved limits:

- Synchronous Win32 pipe calls can exceed the nominal two-second deadline. Async callers can time out, but blocked threads and pipe handles remain until the calls return.
- Only asyncio was exercised, with the Windows proactor loop. Cross-loop shutdown, Hermes cache eviction and interrupt handling are not verified end to end; a stopped loop must resume to finish its cleanup. Manager threads may complete a late approval after their socket is closed.
- A separately rebuilt stock client bypasses the experimental transport. Hermes fallback chains, arbitrary private-client mutation and provider loading are outside its guarantees.
- SDK mid-stream SSE errors and some protocol exception causes can retain server text. Conflicting SDK/body streaming flags are not resolved. Logging protection covers only one SDK record, not all Hermes logs.
- Replay handling depends on pinned SDK internals. Manager image hashing observes the on-disk file, not immutable loaded code. Same-user processes remain in the trust boundary.

These are research components, not evidence that native chat is protected by the enrolled transport.

## Tests

The native and experimental suites need no Hermes, model download or GPU. Install their documented dependencies into a disposable virtual environment:

```powershell
python -m pip install -r .\plugins\intel-ovms-llm\tests\requirements.txt
python -B -m unittest discover -s .\plugins\intel-ovms-llm\tests -v
```

`test_native_runtime.py` covers foreign HTTP-200/alias impostors, connected-socket refusal before HTTP/prompt bytes, real Windows child identity, required aliases, generation changes, cleanup and competing calls. `test_plugin.py` separately loads the inert `enrolled.py` entry point and exercises the experimental transport with its exact test dependencies; those results are not evidence of active native replay or async protection. Same-user mutation of the Python client, runtime files or receipt remains outside this preview's trust boundary.

`test_host_runtime.py` additionally extracts the exact factory and async-conversion functions from a supplied supported Hermes source directory, without importing the application or changing its profile. Set `HERMES_OVMS_HOST_SOURCE` to that directory (containing `agent\agent_runtime_helpers.py`) before the test command; otherwise these explicit host-contract tests are skipped. They check that construction refusal, async conversion, streaming and copies deliver zero POSTs to a foreign fixture listener. Packaged 0.22 was exercised; physical 1.0/laptop acceptance remains separate.
