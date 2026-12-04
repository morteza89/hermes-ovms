# 3B.1: tool-call parsing without dispatch

**PASS on LNL for the installed Hermes v0.22.0 Chat Completions parser. No generated tools executed.** The [3A.1 baseline](../3A.1/README.md) was preserved at `beac875`. Same [profile](../3A.1/qwen35.json), 27 verified cached files, model revision `f2377291372c62c0114ee20a094261fa3b193b0b`, and verified OVMS 2026.5.0. No other model or external endpoint was used.

## Wire contract and results

The installed `ChatCompletionsTransport.convert_tools` passes OpenAI function definitions through. Tested one `type: function` with `function.name`, `description` and `parameters`: an object with required string `key`, required integer `index`, and `additionalProperties: false`. This is the tested schema subset, not a claim that the model enforces JSON Schema. The pinned template requests `<tool_call><function=...><parameter=...>` blocks and handles `<think>` separately. The actual release log names `servable_initializer.cpp` selecting `qwen3coder` / `qwen3` and `output_parser.cpp` initializing the tool parser with start tags `<tool_call>` and `<function=`. The binary's observed conversion, not the name of a related model, qualifies the pairing. No claim about unexercised C++ parser branches. Thinking was off for live requests.

| Tool choice | Transport | HTTP | Wire tool-call ID, unchanged in Hermes | Finish |
|---|---|---:|---|---|
| auto | unary | 200 | `VBtDVkxa4` | `tool_calls` |
| auto | SSE | 200 | `EGhbjiUqw` | `tool_calls`, `[DONE]` |
| required | unary | 200 | `1JEV1byd5` | `tool_calls` |
| required | SSE | 200 | `2xnWbrt2t` | `tool_calls`, `[DONE]` |

Actual unary `auto` message field (same function/arguments in all four):

```json
{"tool_calls":[{"id":"VBtDVkxa4","type":"function","function":{"name":"get_fixture_value","arguments":"{\"key\":\"amber\",\"index\":7}"}}]}
```

Both streams had four JSON frames: assistant role; slot 0 ID/type/name; slot 0 arguments without ID/name; empty delta with finish reason. The actual server emitted the complete JSON argument string in **one** delta; multi-fragment arguments and multiple calls were tested separately with synthetic frames. A successful `required` request proves acceptance on this prompt, not guaranteed enforcement on all prompts. The outer completion `id` was missing in the first unary capture: explicit SDK `ChatCompletion.model_validate` **FAIL**, but the packaged SDK 2.24.0 normal decode and Hermes both **PASS** without inserting that field. Do not confuse it with the per-call ID required for correlation.

## Offline Hermes evidence

[Replay](replay.py) uses the package's own interpreter, SDK and agent modules. An in-memory HTTP transport delivers JSON/SSE; the harness feeds deltas to the installed `_ToolCallAccumulator`, then calls `_StreamingCall._finish_chat_stream` and `ChatCompletionsTransport.normalize_response`. No full `AIAgent`, registry, dispatcher, chat loop, shell tool or model-facing result submission. Reconstructed SSE framing, not a live Hermes-to-OVMS socket test. Synthetic data, real parser code; no substitute parser. `acceptable` is a separate **test policy**, not a stock Hermes security feature.

| Acceptance gate | Observation |
|---|---|
| Single call; string and integer | PASS: ID, name and argument string retained; decoded values have intended types. |
| Fragmented arguments; two independent calls | PASS: fragments rejoined by index; ordered IDs `call-A` / `call-B` preserved. Hermes's error-result builder produced two in-memory `role:tool` messages with matching `tool_call_id`. Neither was sent. |
| Malformed JSON; unexpected name | PASS negative fixtures: transport retains them; test policy refuses both. Source: `turn_tool_validation.validate_tool_calls` subsequently checks valid names, can repair names, validates JSON and handles retry/error results. Not run as a live tool turn. |
| Missing / duplicate IDs | PASS negative fixtures: missing streamed ID materializes as empty; duplicate unary IDs survive normalization. Test policy refuses both. Stock turn validation later uniquifies IDs before correlating results; transport alone is not validation. |
| Mixed reasoning / call | PASS fixture: `reasoning_content` retained separately in provider data and absent from the exact argument string. Live reasoning-enabled generation not tested. |
| Interrupted stream | PASS: EOF in a partial argument without finish reason produced Hermes's partial-stream response with **no calls**. Harness also requires a terminator. Stock finalization may try repairing malformed arguments on provider-confirmed completion; do not treat repair as authorization. |
| Ordinary response | PASS: `stop`, exact assistant text, no calls. |
| Real model responses | PASS: four of four captures normalized to the exact intended call; ID equality checked against original frame. |
| Strict envelope validation | FAIL for missing outer completion ID; not a blocker for installed stock transport. |
| Production execution / other hardware | BLOCKED pending separate approval for execution; PTL and NVL untested. No product device rules added. |

## Reproduction and regression output

From the repository root, `python -B experiments/3B.1/capture.py` uses the existing complete local snapshot only. [Capture](capture.py) uses the pinned supervised numeric loopback service; no implementations accompany the schema. `obj/captures.json` preserves per-request frames locally, separate from 3A.1 evidence. For offline replay run the packaged base Python with `-I -B <absolute replay.py> --captures` inside the `NousResearch.HermesBundled` MSIX application context (`Invoke-CommandInDesktopPackage`, app ID `HermesBundled`). The venv redirector points at an absent build-machine path; replay loads that installation's site-packages explicitly instead. The synthetic-only suite needs no captures. Replay sets only the isolated home and denies Python socket-connect, DNS resolution and subprocess launch audit events. This is a parse-only construction, not a system-wide sandbox or proof of production endpoint identity.

Measured OVMS PID 1920: ready in 7.549 s; Arc GPU engine peaked at 100%, minimum available commit/RAM 5.40/8.06 GiB; no guard or monitor errors. No changes to Whisper, production, drivers, installer, desktop, or default home.

| Command or suite | Observed output |
|---|---|
| `dotnet build HermesOvms.slnx --no-restore` | `Build succeeded in 3.9s` |
| Foundation / runtime executables | `73 passed, 0 failed` / `9 passed, 0 failed` |
| STT unittest discovery | `Ran 18 tests in 2.881s`, `OK` |
| Authenticated IPC regression | PASS all 15 existing cases, 15 correct transcripts; foreign listener zero bytes; manager exit fails closed. |

The first IPC invocation stopped at its original manager hash gate. Building the solution after the baseline commit changed embedded revision and Source Link metadata. Rebuilt the unchanged manager with the original build revision `cb0e731c5868a3920fe05b2e1b920201eea893c9` and corresponding Source Link source map. Output: `0 Warning(s)`, `0 Error(s)`; **all six existing file pins matched exactly** before running the unchanged IPC suite. No re-pinning. Temporary IPC diagnostic removed and isolated config restored.

**Proposed 3B.2, not started:** after explicit review, allow exactly one deterministic in-memory lookup in an isolated trial, only after authenticating the intended endpoint and strictly checking completion, a single unique ID, exact allowlisted name, typed argument object, and size bounds. No repaired or ambiguous calls, path, shell, network or registry access. Return one bounded `role:tool` result with that ID; assert the model uses it, and reject replay, malformed calls and extra calls. Keep all other handlers unavailable.