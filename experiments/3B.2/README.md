# 3B.2: stock Hermes executes one fixture lookup

**PASS, isolated Lunar Lake development profile, 2026-12-03.** Official Hermes v0.22.0, OVMS 2026.5.0 and the unmodified [pinned Qwen3.5 profile](../3A.1/qwen35.json), revision `f2377291372c62c0114ee20a094261fa3b193b0b`. All 27 model files verified. No changes to Hermes, the dispatcher, provider selection, production runtime or Whisper.

## Live exchange

The [controller](trial.py) launched an official Hermes CLI plugin command in the existing isolated home. The command invoked stock `hermes chat` with `--oneshot --format stream-json --toolsets ovms_fixture_only`. The [plugin](ovms-fixture/__init__.py) registered exactly one tool, without override, using `ctx.register_tool`. Its handler reads an in-memory dictionary only for exact string `amber` and integer `7`; an invalid request returns a bounded error. Counters are process-local. No model-supplied value is used as a path, command or network address.

Actual successful exchange (stock system instructions omitted):

1. User: `Call get_fixture_value once with key amber and integer index 7. Reply with only the exact returned value.` The SDK request contained one tool, `get_fixture_value`, with required string `key`, integer `index` and no additional properties. The controller's worker checked that the result marker was absent from the **entire first request**, not just the visible user text.
2. Assistant call as carried in the second SDK request: `{"id":"BtYVHXE9o","type":"function","function":{"name":"get_fixture_value","arguments":"{\"index\":7,\"key\":\"amber\"}"}}`. Stock pre-tool hook admitted `BtYVHXE9o`. Actual handler counters: **1 entry, 1 lookup**.
3. Tool message to OVMS: `{"role":"tool","content":"LUMEN-93DA6148","tool_call_id":"BtYVHXE9o"}`.
4. Final stock CLI result text: **`LUMEN-93DA6148`**, exit **0**. Two Chat Completions requests built. No other tool admitted. These are SDK request observations and CLI result evidence, not packet captures.

Separate outage trial, fresh stock process: `aKhrBCRyh`, one entry and one lookup. At construction of the result-bearing request the controller stopped and waited for its own OVMS child to exit before releasing the client. Three request builds including retry, **not** three successful deliveries. Exit **1**: `Provider said: Connection error.` No second lookup or successful final answer. Two earlier scope preflights stopped before chat; the generic search bridge was not accepted as a singleton fixture.

## Stock boundaries

`agent_init._load_tools` derives `valid_tool_names` from the selected definitions. Memory and context-engine additions have toolset gates. Use the actual installed config path **`tools.tool_search.enabled: off`** or the plugin schema can be replaced by `tool_search`, `tool_describe` and `tool_call`. Preflight requires exactly the fixture name; the guarded SDK observer checks the wire names again. The supported `pre_tool_call` hook blocks out-of-scope names, invalid fixture arguments and repeat invocations in each trial process. Names reaching the hook are post-repair names, not proof of the provider's raw spelling.

`turn_tool_round` calls `turn_tool_validation.validate_tool_calls` before execution. It uses `message_sanitization.uniquify_tool_call_ids` against history, then normalizes provider IDs. Duplicate IDs receive an unused deterministic suffix; historical IDs are not rewritten. Blank IDs are not rejected by that helper. `agent_runtime_helpers.repair_tool_call` can repair case, separators, suffixes or close matches within `valid_tool_names`. Unknown names can produce retry/error results; mixed batches can still dispatch valid members. JSON syntax checks are not schema authorization. The fixture independently checks exact types and values (including rejection of Boolean as integer). A handler error here is an explicit bounded error return, not a simulated crash.

| Acceptance gate | Evidence / result |
|---|---|
| Stock dispatcher, result correlation, marker-dependent final text | **PASS live** as above. No custom dispatcher, agent loop or LLM plugin. |
| Duplicate IDs within response and reuse from history | **PASS inert**: inputs `prior, fresh, fresh` against historical `prior` yielded `prior_d2, fresh, fresh_d2` on two runs. Three distinct synthetic result payloads matched their intended normalized IDs using Hermes's correlated error-result builder; unchanged history, no handler dispatch in this fixture. Not a live duplicate-provider turn. |
| Malformed JSON, missing/wrong arguments, handler errors | **PASS fixtures**: malformed unary JSON survives stock normalization but is withheld by fixture policy. Six invalid handler inputs returned errors and did zero lookups. Stock validation may retry/repair; raw JSON rejection is not attributed to the handler. |
| Unexpected names and stock repair | **PASS inert**: `GetFixtureValue` repaired to the permitted name; `unrelated_operation` did not repair. Single-name authorization and exact argument checks remain independent. |
| Interrupted stream / no tool requested | **PASS inert**: stock finalizer dropped the partial call; ordinary `stop` returned plain text and no calls. |
| OVMS outage between lookup and final answer | **PASS live**: correlated result prepared, not delivered; explicit failure, no duplicate lookup. |
| Foundation / runtime / STT unit suites | **PASS**: `73 passed, 0 failed`; `9 passed, 0 failed`; `Ran 18 tests in 2.887s`, `OK`. |
| Authenticated Whisper | **PASS**: all 15 existing integration cases, 15 correct transcripts, original pins matched; foreign listener zero bytes and manager exit failed closed. |
| PTL / NVL, production HTTP authentication | **Not qualified**. No platform-specific rules added. |

Reproduce on the approved isolated machine with `python -B experiments/3B.2/trial.py <official-hermes.exe>`. Run [negative fixtures](negative.py) with the packaged base Python (`-I -B`) in the Hermes MSIX application context as in [3B.1](../3B.1/README.md). Preserve the pinned manager build for the separate IPC regression. Profile config is restored and temporary plugins removed. Raw runtime outputs under `obj` are local only.

Only the selected numeric loopback endpoint was permitted by the Python audit guard during chat. No external inference was observed; this is neither OS-wide network isolation nor production authentication of the connected HTTP peer. Test counters are not a production idempotency mechanism. **Next review:** design an opt-in install/configure/rollback flow with verified artifacts, explicit provider selection, and independent PTL/NVL qualification. Preserve all existing Hermes providers and tools; do not install the experiment plugin or ship the trial's restrictive tool policy as a product default.