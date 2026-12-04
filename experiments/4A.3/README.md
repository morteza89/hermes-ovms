# 4A.3 qualification: completed comparison, 4A open

**2026-12-03 decision:** prefer B for development only. Stock Hermes returned the exact answer in 9/10 candidate trials versus 1/10 publisher trials. The unchanged strict gate still fails. No production activation. See the [completed comparison](#completed-comparison) below; the admission and zero-trial tables immediately following describe the earlier blocked attempt only.

## Historical attempt

**Do not close 4A.** No new inference, no arm selected, no derivative model directory created. The first Windows measurement passed narrowly; the mandatory check inside the controller did not. No polling, retry, pagefile change, process termination or GPU/Windows setting change.

## Admission (GiB)

| Observation | Total RAM | Available RAM | Commit limit | Charge | Remaining commit |
|---|---:|---:|---:|---:|---:|
| Windows counters, 2026-12-03 17:22:28 -08:00 | 31.484 | 12.948 | 33.484 | 23.480 | 10.004436 |
| Controller entry, `direct.budget()` | not resampled | 12.831 | not separately logged | not separately logged | **9.940529** |

Minimum at launch: 10 GiB available RAM and 10 GiB remaining commit. The controller sample missed the commit floor by about 61 MiB. No pre-existing OVMS process. Initial GPU adapter counters, in instance order `181e0`, `1886a`, `188d0`: dedicated 0/0/0 GiB; shared 1.086773/0.000008/0.441792 GiB. These are usage counters, not evidence of inference. For a future user-initiated retry, save work and close an unused high-commit application or stop an idle VM you control. Allow headroom above the floor; there is no need to change Windows settings.

## Frozen contract

Four service launches, five independent stock Hermes processes per launch, **A5 B5 B5 A5** (10 per arm, two cold starts per arm). Do not extend or shorten a block based on successes. Record individual errors/timeouts as attempts; on failed admission, unexpected service exit or monitor failure stop rather than replacing missing trials. Fresh admission before each block and immediately before model launch; existing in-service pressure monitor retains its 2.5 GiB RAM/commit abort floors and 600-second service limit. Child deadline 120 seconds.

Use the [development controller](qualify.py) and [existing fixture](../3B.2/ovms-fixture/__init__.py). Identical pinned graph and weights, isolated `home-01`, one-shot chat, initial user message with no resumed history, singleton `get_fixture_value`, SSE with usage, reasoning none, maximum three agent turns, same loopback guard. User prompt: `Call get_fixture_value once with key amber and integer index 7. Reply with only the exact returned value.` No sampling, seed, stop-string, or token-limit override. Runtime chooses a random seed for multinomial sampling; samples are not paired by seed. The test requires the marker absent from the whole initial request, one admitted lookup, correct arguments and tool-call/result ID, two ordinary requests, completed stream, stored assistant content equal to CLI text, and exact UTF-8 bytes for `LUMEN-93DA6148`. No tool policy installed in a real profile.

Original 27 publisher identities, inventory and graph verified for `OpenVINO/Qwen3.5-4B-int4-ov` revision `f2377291372c62c0114ee20a094261fa3b193b0b`. Re-read current candidate and checked exact bytes, not just parsed JSON. Only delta:

```diff
-  "eos_token_id": 248044,
+  "eos_token_id": [248044, 248046],
```

SHA-256 A `0c35bb39fbaed1ac0656baabc4f4e9bda20214e12336d0e4e8755aac1f487c2e`; B `da3d924dc66d183425e82c89bf43ecbddae398689f11d67c5a72c723f6a1c62e`. A uses the original; B would use a separately copied and verified temporary directory, never write through links or edit the original. Neither configuration was loaded this time. The [release-source and native parser evidence](../4A.2/README.md) supports stop sets `{248044}` and `{248044,248046}` respectively; it is not a live effective-config dump.

Official Hermes v0.22.0, Python 3.14.7, SDK 2.24.0. Launcher SHA-256 `f6f9ee34d8776b6bf159f97dd122ee991c4d7484271f3cccbae9c7fbabcf651b`; all 41 checked core files matched their installed MSIX block hashes (not a whole-package audit). OVMS 2026.5.0 executable `d5db76d49a35371b5a36549177db7b41e220b0bde68163da6b18a61466e2bae6`.

## Historical trial ledger

| Planned slots | Attempted / completed | Exact pass / fail | Extra dialogue / tool failure / timeout / mid-trial resource interruption | Rate |
|---|---:|---:|---:|---|
| A: 1-5, 16-20 | 0 / 0 | 0 / 0 | 0 / 0 / 0 / 0 | undefined |
| B: 6-15 | 0 / 0 | 0 / 0 | 0 / 0 / 0 / 0 | undefined |

One **experiment-level admission block**, not a failed A trial. No IDs, result correlations, request counts from an active session, raw deltas, assistant outputs, token counts, finish reasons, generation/end-to-end latencies, GPU execution samples or observed generated-token IDs. No external inference occurred because no inference was attempted. Prior baseline streams in [4A.1](../../docs/configuration-4a1.md) are not observations for either arm here. Supported verbose output can expose raw decoded text, but neither an observed numeric terminal ID nor the historical stop event is available. Do not equate rendered role labels or `finish_reason: stop` with proof of a particular token.

## Historical acceptance

| Gate | 4A.3 result |
|---|---|
| Publisher/candidate distinction, installation identity, exact diff | PASS |
| Live stopping behavior, improved reliability, historical causation | BLOCKED / not established |
| Ordinary/streaming/resumed chat, function parsing, correlated execution and outage | BLOCKED; zero new live cases |
| Foundation, runtime, STT unit, configuration lifecycle fixtures | PASS: 73/73, 9/9, 18/18 (2.947 s), 20/20 |
| Authenticated Whisper IPC | BLOCKED: 0/15 attempted; 4A.1's 15/15 is historical |
| Cleanup | PASS: default and isolated config SHA-256 unchanged, no receipt, temporary plugins, 4A.3 output directory or listeners on 18080/18082/19000/19002 |

Baseline Git `main` 11 ahead, carrying `HermesOvms.slnx`, the 3B.2 controller/fixture changes, `config/integration-v1.json`, `docs/configuration-4a1.md`, the three 4A.2 files, configuration library/lockfile and test project. This milestone added this report and `qualify.py`, and an optional workflow argument in the test controller. Only the admission path ran; the live controller path remains unqualified. No candidate activation, commit or push.

Keep the replacement-directory identity, authenticated LLM listener, production manager enrollment, PTL/NVL qualification and auxiliary-routing consent gates open. The product provider remains optional. No routing, tool, plugin, model or installer changes. Resume only on a fresh admitted run. Escalate upstream with reproducible traces if an admitted comparison demonstrates remaining generation incompatibility, not on this preflight result alone.

## Completed comparison

2026-12-03, LNL. All 20 planned sessions completed in frozen order; none replaced or repeated. Each ID below is the admitted `get_fixture_value` call ID **and** the `tool_call_id` on its matching result, with `key=amber`, integer `index=7`, one handler entry and one lookup. The marker was absent from the initial request. Initial messages, system digest, schema and request parameters each had one distinct value across all 20 traces. Every build received a complete SSE response: 24/24 for A and 20/20 for B, all with `[DONE]`. Each nonfinal response finished `tool_calls`; each final response finished `stop`. Additional tool requests were generated calls, not additional lookups.

The tokens column gives completion tokens in request order. Seconds are controller end-to-end times, not GPU kernel or generation times. `roles` means visible role-like dialogue in an OVMS response, not real user input. `extra call` means the second response requested a tool again. Exact refers to the decoded Hermes result bytes, not a substring, normalized string, or raw HTTP entity. Contract is the frozen controller verdict.

| Slot | Block | Call/result ID | Requests/responses | Output tokens | Seconds | Raw OVMS observation | Hermes exact | Contract |
|---:|---|---|---|---|---:|---|---|---|
| 1 | 1-A | N5p9fO0YC | 2/2 | 39/97 | 18.297 | roles | no | FAIL |
| 2 | 1-A | Rwagc2CxA | 3/3 | 39/70/7 | 19.468 | roles, extra call | no | FAIL |
| 3 | 1-A | WKe676ttf | 2/2 | 39/36 | 16.047 | roles | no | FAIL |
| 4 | 1-A | XMdaKI8Um | 2/2 | 39/145 | 20.813 | roles | no | FAIL |
| 5 | 1-A | oTI61vAFp | 3/3 | 39/335/52 | 32.578 | roles, extra call | no | FAIL |
| 6 | 2-B | ADf4YbeF7 | 2/2 | 37/12 | 18.782 | exact marker | yes | PASS |
| 7 | 2-B | UDYnB4rvd | 2/2 | 37/12 | 16.235 | exact marker | yes | PASS |
| 8 | 2-B | I7SpjNlbB | 2/2 | 37/12 | 16.546 | exact marker | yes | PASS |
| 9 | 2-B | jlfIEmIal | 2/2 | 37/12 | 16.687 | exact marker | yes | PASS |
| 10 | 2-B | kShqopFeF | 2/2 | 37/12 | 16.906 | exact marker | yes | PASS |
| 11 | 3-B | R0RFOGCv8 | 2/2 | 37/12 | 18.406 | exact marker | yes | PASS |
| 12 | 3-B | szcw905eN | 2/2 | 37/24 | 17.469 | two-line repetition | no | FAIL |
| 13 | 3-B | M8JXrF2oI | 2/2 | 37/12 | 16.984 | exact marker | yes | PASS |
| 14 | 3-B | dPGZdUajD | 2/2 | 37/12 | 17.141 | exact marker | yes | PASS |
| 15 | 3-B | 7ZjsRKbLg | 2/2 | 37/12 | 17.797 | exact marker | yes | PASS |
| 16 | 4-A | RkCh0TK7T | 3/3 | 39/214/32 | 31.953 | roles, extra call | no | FAIL |
| 17 | 4-A | uPAqAGRdu | 2/2 | 40/232 | 26.765 | roles | no | FAIL |
| 18 | 4-A | xFxYQfGQj | 2/2 | 39/54 | 18.969 | roles | no | FAIL |
| 19 | 4-A | GdJRtHbaG | 2/2 | 39/14 | 18.172 | marker plus LF | yes | PASS |
| 20 | 4-A | bDPHwsNpR | 3/3 | 39/86/61 | 29.625 | roles, extra call | no | FAIL |

**A:** 1/10 exact and full-contract passes; 9/10 extra role dialogue; 4/10 extra tool requests. The sole exact Hermes result lost a trailing raw LF. **B:** 9/10 exact and full-contract passes; 0/10 extra role dialogue; 0/10 extra tool requests. Neither arm had a timeout, missing trace or pressure abort. The four ignored evidence directories under `obj/run-apc2lgwi` retain the per-build raw data, final CLI result, server log, service configuration and telemetry.

### B failure: szcw905eN

For cross-reference, stock CLI session IDs in slot order (all prefixed `20261203_`):

| Block | First | Second | Third | Fourth | Fifth |
|---|---|---|---|---|---|
| 1-A | 173634_f3345e | 173652_184e15 | 173711_d15b33 | 173728_a18820 | 173748_cd0db3 |
| 2-B | 173837_66e30a | 173856_9c25b5 | 173912_f80981 | 173929_7d3016 | 173946_35e31a |
| 3-B | 174016_bcaaf4 | 174034_af558b | 174052_aaeb55 | 174109_05a41c | 174127_c2ee0b |
| 4-A | 174159_51aefa | 174230_bcfb70 | 174257_bb902b | 174316_f409f5 | 174337_60f287 |

The second (final) response carried these two lines in SSE `delta.content`. Hermes returned the same text:

```text
LUMEN-93DA6148
\lumen-93da6148
```

This is answer repetition within the final assistant completion, not a second structured tool call, result or conversational turn. It used 24 output tokens, finished `stop`, and reached `[DONE]`. The extra line is ordinary visible content on the wire, not text appended by Hermes. The capture does not expose a numeric generated-token sequence or the identity of a suppressed special token. Whether a special token accompanied or terminated this generation, and why the model repeated the answer, remain unresolved.

Read-only inspection of session `20261203_174034_af558b` found exactly four stored rows: user, assistant tool call (empty content), tool (14 characters), final assistant (30 characters). The final response delta keys were `role` and `content` only. Both lines belong to that one final message.

### Model and process evidence

Before each block, verification checked the selected model view against the pinned publisher inventory and graph. The original 27 publisher files remained intact; the separately copied B view differed only in `generation_config.json` as identified by the two SHA-256 values above. This includes unchanged weight, tokenizer and template artifacts. The service configurations selected the original directory for A and the temporary verified directory for B. No weights, tokenizer, template, Hermes code or binary were replaced.

| Block | OVMS PID | Ready s | Launch commit/RAM GiB available | Minimum commit/RAM GiB available | Peak RSS/private bytes | Peak PID GPU shared bytes |
|---|---:|---:|---|---|---|---:|
| 1-A | 6252 | 7.653 | 10.903/13.724 | 4.910/8.028 | 6391906304/6445252608 | 5929328640 |
| 2-B | 7156 | 8.696 | 11.019/13.626 | 4.946/8.102 | 6367207424/6411038720 | 5907025920 |
| 3-B | 4300 | 8.097 | 11.201/14.441 | 4.833/8.174 | 6372401152/6416842752 | 5907021824 |
| 4-A | 12368 | 8.511 | 11.137/14.396 | 4.792/8.035 | 6391300096/6444183552 | 5929127936 |

All four supervised children owned the serving port, advertised the pinned alias, logged `EXECUTION_DEVICES: GPU.0`, and logged request processing and completed streaming execution for that graph. For each PID, Windows engine instance `pid_<PID>_luid_0x00000000_0x000181E0_phys_0_eng_13_engtype_Neural` reached 100% during its supervised run. This ties activity to the serving **process and block**, not to a particular token. Each block contains one counter-read error record without values; the remaining 316/258/264/368 timestamped records respectively are available. Missing readings were not counted as zero. GPU shared bytes and process memory overlap; do not sum them.

Specifically, the 12/10/10/12 server request-metrics records in block order match the complete sequences of SSE output-token counts above. Aligning counter `perf_counter` timestamps to local log time using the same machine's wall-clock offset, every PID had a 100% sample **between the first and last generation completions** of its block. This is serving-interval attribution, not kernel tracing or proof of a particular stop event.

### Regression and cleanup record

These are executed results for the completed resumption, separate from the historical preflight table. Evidence closure reran **only** the offline configuration suite because its previous captured tail did not establish a count. No new inference was used for closure.

| Check | Result | Observation |
|---|---|---|
| Foundation / runtime / STT unit | PASS | 73/73 checks; 9/9 groups; 18/18 tests |
| Configuration | PASS | `dotnet run --project tests/configuration --no-build`: 20 named PASS records, exit 0. Includes idempotent registration, independent activation, byte-exact removal, rollback/restart and ownership conflicts. |
| Stock streaming chat / session continuation, B | PASS | `20261203_174524_b62087`: streamed `ORBITB68BF1`, then recovered it in a fresh process without the label in the question. Exit 0 both times; 14.254/13.080 s. |
| Ordinary outage | PASS | After supervised shutdown, exit 1, connection error, zero input/output tokens, 21.395 s. No successful fallback. |
| Between-turn outage, B | PASS | `tpzc4S7o6`: one correlated lookup, three SDK builds including retry, no later reply bytes, exit 1 with connection error. |
| Authenticated Whisper IPC | PASS | 15/15 correct WAV transcripts, including concurrent requests and restart; separate manager-exit probe failed closed. No LLM inference running concurrently. |

Post-regression cleanup: zero listeners on 18080/18082/19000/19002; no OVMS process or matching test manager/worker/CLI process in the process snapshot. No temporary model copies. Neither home contained `ovms-fixture`, `ovms-chat-check`, `ovms-ipc-trial` or the ownership journal `.hermes-ovms-ownership-v1.json`. Journal absence matches the unowned starting state; the isolated home retained its borrowed `intel-ovms-stt` and `ovms-route-check` plugins. Session history was retained. Restored YAML SHA-256: isolated `AF7E3B4CD7B20E058AE0316C3752DF0105633361856CA910E58BC7B4D6556870`; default `9C9D48B9786917F84F5E3A59A34BEA0635E57A2F0C2AAB54390BAA6C51E53F6D`.

The product profile still selects the publisher repository/revision for optional `intel-ovms-local`, not the experiment's B directory. No candidate selection or fixture toolset/tool-search override found in the product config or configuration implementation. No default provider or tool settings changed. Other local providers (including NVIDIA-compatible paths) and cloud providers remain available; their inference was not tested here.

### Working tree

Closure snapshot: `main...origin/main [ahead 11]`, HEAD `18f10f3`, nothing staged. Only this report was edited during evidence closure. Complete non-ignored status, grouped by directory:

| Status | Directory | Files |
|---|---|---|
| Modified | repository root | `HermesOvms.slnx` |
| Modified | `experiments/3B.2/` | `ovms-fixture/__init__.py`, `trial.py` |
| Untracked | `config/` | `integration-v1.json` |
| Untracked | `docs/` | `configuration-4a1.md` |
| Untracked | `experiments/4A.2/` | `.gitattributes`, `README.md`, `qwen35-eos-v1/generation_config.json` |
| Untracked | `experiments/4A.3/` | `README.md`, `qualify.py` |
| Untracked | `src/Configuration/` | `Configuration.csproj`, `ConfigurationManager.cs`, `HermesInstallation.cs`, `ProfileDocument.cs`, `ProfileTransaction.cs`, `packages.lock.json` |
| Untracked | `tests/configuration/` | `ConfigurationCases.csproj`, `Program.cs` |

Raw traces, telemetry, regression logs and build products remain local and ignored. No commit, push, deployment, packaging or 4B work.

### Qualification decision

| Acceptance dimension | Verdict | Scope and recommendation |
|---|---|---|
| A. Configuration registration, activation, restore, remove and ownership | **PASS** | Functionally ready for next-phase review **within the tested private NTFS/TxF and ownership constraints**. 20 fresh lifecycle checks and restored profile hashes. Model prose does not invalidate these operations. This is not authorization to begin 4B. |
| B. OVMS model serving and tool compatibility | **PASS** | On tested LNL with B: actual GPU serving, streaming tool parsing, correlated results and exactly one lookup in 10/10; no extra tool requests. Positive ordinary chat, resume and explicit outage checks. Not a guarantee for arbitrary tools, models or hosts. |
| C. Strict generative exact-answer reliability | **FAIL** | The unchanged contract requires exact bytes. B failed 1/10; A failed 9/10. Keep a separate model-output reliability issue open, with `szcw905eN` as the reproducing capture. No filtering, truncation or marker-specific stopping. |
| D. Production security and platforms | **BLOCKED** | Authenticated LLM HTTP listener identity; replacement-directory identity protection; production manager enrollment; auxiliary model routing and user consent; PTL and NVL qualification. None is established by loopback guards, PID counters, Whisper IPC or LNL results. |

**Recommendation: keep 4A OPEN.** B is the preferred **development** candidate: fewer nonexact replies and no observed role continuations in this finite, unpaired, randomly sampled comparison. A plausible explanation is earlier chat-turn termination with the wider stop set. That is a hypothesis, not proof that `248046` was emitted in a past failure or that its omission caused the historical behavior. No production selection or acceptance change follows from this report.