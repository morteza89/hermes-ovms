# 4A.2: Qwen3.5 turn termination, 2026-12-03

**Do not close 4A.** The active OVMS engine has a supported file-based route for specifying multiple stop token IDs. The publisher configuration omits the chat terminator. This is a credible mechanism for the observed extra dialogue, not proof that the historical failed generation emitted that ID. A/B inference was not admitted. No serving profile was changed.

## Artifact evidence

`OpenVINO/Qwen3.5-4B-int4-ov` at `f2377291372c62c0114ee20a094261fa3b193b0b`: checked the complete directory inventory, all 27 publisher file sizes and digests (SHA-256 or publisher Git blob identity), and the separately pinned graph SHA-256 `fefefcffdfb0e0815bd92c5f6b4d224967888f24f01b7fd85481b46310ea0e2d`. No write, link, deployment or download into the original model directory. Neither weights nor template nor vocabulary changed.

| Source in the pinned snapshot | Meaning |
|---|---|
| `config.json` | No root EOS; `text_config.eos_token_id` is `248044`. |
| `generation_config.json` | Scalar `eos_token_id: 248044`; no additional stop IDs. |
| `tokenizer.json` | Special tokens `248044=<\u007cendoftext\u007c>`, `248045=<\u007cim_start\u007c>`, `248046=<\u007cim_end\u007c>` (here `\u007c` denotes a vertical bar). |
| `tokenizer_config.json` | Tokenizer EOS is `<\u007cim_end\u007c>`; padding is `<\u007cendoftext\u007c>`. |
| Exported tokenizer and detokenizer XML | Both contain `eos_token_id value="248046"`. |
| `chat_template.jinja` | Delimits formatted roles with `im_start` and terminates assistant turns with `im_end` followed by LF. |

The upstream Qwen `generation_config.json` URL returned 404 on `main` and at inspected revisions `1eef1f4`, `f80f99c`, `851bf6e`. The two-token upstream claim and the reported Intel workaround for another model are **not used as evidence** for this specific binary/model combination.

## Release-specific execution path

* The retained startup log says `Initializing Visual Language Model Continuous Batching servable`. The [OVMS initializer](https://github.com/openvinotoolkit/model_server/blob/c60cac3f5/src/llm/servable_initializer.cpp) selects `ContinuousBatchingServableInitializer` for that engine. Its [model loader](https://github.com/openvinotoolkit/model_server/blob/c60cac3f5/src/llm/language_model/continuous_batching/servable_initializer.cpp) resolves `models_path/generation_config.json` into `baseGenerationConfig`. This is a file in the selected model view, not a Hermes field or a general sidecar override.
* [Request construction](https://github.com/openvinotoolkit/model_server/blob/c60cac3f5/src/llm/servable.cpp) starts with the base config. The [builder](https://github.com/openvinotoolkit/model_server/blob/c60cac3f5/src/llm/io_processing/base_generation_config_builder.cpp) applies request settings; the [VLM servable](https://github.com/openvinotoolkit/model_server/blob/c60cac3f5/src/llm/visual_language_model/continuous_batching/servable.cpp) submits the resulting config to the pipeline. Historical second request: `system,user,assistant,tool`; no explicit stop, ignore-EOS, seed, temperature or max-output override. Defaults include temperature 1, one beam and `ignore_eos=false`. The actual server log records multinomial sampling, top-k 40, seeds 2635050281 (tool call) and 22501927 (continuation). The fixture guarantees a lookup result, not a deterministic model sequence.
* Bundled `openvino_genai.dll` version `2026.5.0.0-3636-2de7224b803`. Its [JSON parser](https://github.com/openvinotoolkit/openvino.genai/blob/2de7224b803/src/cpp/src/generation_config.cpp) inserts each array element into `stop_token_ids`, retains the first as EOS if no scalar was read, and inserts scalar EOS into the set. [Continuous batching](https://github.com/openvinotoolkit/openvino.genai/blob/2de7224b803/src/cpp/src/continuous_batching/pipeline_impl.cpp) uses tokenizer EOS only when unset; it inherits the default stop set only when the submitted set is empty. The [sampler](https://github.com/openvinotoolkit/openvino.genai/blob/2de7224b803/src/cpp/src/sampling/sampler.cpp) tests the generated ID against that set when EOS is not ignored, distinguishing STOP from LENGTH.
* Thus the **source-derived** effective EOS/ID set for the recorded request is `248044 / {248044}`. For the candidate it is `248044 / {248044,248046}`. Independently called `ov_genai_generation_config_create_from_json` in the shipped C DLL on both files: status 0 and valid handles for each, then freed both. The C API has no public stop-set getter. No live effective-config dump or corrected OVMS request is claimed.

## Retained termination evidence

* `ceAF1yF8C`: original tool generation used 39 output tokens; the final stream used 66 and ended `stop`, not `length`. Extra user/assistant dialogue appeared in raw content before that stop. Comparable exact sessions `Yilh4Y1hq`, `uoRwrpbXo`, `fTGOJ49pN` each ended `stop`, 14 final output tokens, one correlated lookup, exact assistant answer. The first historical failure's raw stream is unavailable.
* Prior prompt variant: `TczlUPLPY` FAIL/89, `ODe5dN8Oj` PASS/14, `dlGu3mhOd` FAIL/651 final output tokens, all `stop`. These are **not** corrected-arm trials. See [the complete original ledger](../../docs/configuration-4a1.md).
* No archived generated ID vector distinguishes a real 248046 from ordinary rendered text at the role boundary. STOP is not an ID. The observed failure was not a length finish; the stored stream rules out Hermes adding the dialogue. It does not independently rule out parser effects on visible delimiters. The release's verbose response path accumulates generated IDs internally and can expose raw decoded output. A future admitted diagnostic must document whether it exposes numeric IDs or merely special-token text. A request using `skip_special_tokens=false` with changed parser behavior is **diagnostic only**, never the Hermes compatibility run.

## Unselected candidate

[qwen35-eos-v1/generation_config.json](qwen35-eos-v1/generation_config.json) is a standalone development policy candidate, not an installed model or a qualified product profile. Exact byte delta (UTF-8, LF, final newline):

```diff
-  "eos_token_id": 248044,
+  "eos_token_id": [248044, 248046],
```

Publisher SHA-256 `0c35bb39fbaed1ac0656baabc4f4e9bda20214e12336d0e4e8755aac1f487c2e`; candidate v1 SHA-256 `da3d924dc66d183425e82c89bf43ecbddae398689f11d67c5a72c723f6a1c62e`. Replacing the list in the candidate with the scalar reproduced the original bytes exactly. Do **not** copy this file over the publisher snapshot. For a future admitted B arm, use a separately owned model directory, independently verify all unchanged members and graph, select only that directory as the graph's base, and restart the supervised service. Return to the original graph base for A/rollback. Do not write through links to publisher files.

## Gate results

| Gate | 4A.2 result |
|---|---|
| Windows admission | **BLOCKED**: 33.484 GiB limit, 23.700 GiB committed, 9.784 GiB remaining vs 10 required; RAM 12.720 GiB available. GPU adapter counters: dedicated 0, shared 1.095 / 0 / 0.442 GiB. Memory usage is not proof of GPU execution. No pagefile, process, driver or security changes. |
| Source support / native file parsing / publisher integrity | **PASS** as above. |
| A/B, raw-special-token diagnostic, corrected live consumption | **BLOCKED**, 0 new A, 0/10 attempted B; no new model requests, IDs, timings, deltas, GPU execution or external inference. No response filters or assertion changes. |
| Normal chat, streaming, resumed sessions, function/finish/result handling, exact answer, between-turn outage on B | **BLOCKED**, no new evidence; prior tests on A are not substitute passes. |
| Foundation / runtime / STT unit / configuration | **PASS**: 73/73, 9/9, 18/18, 20/20. |
| Live authenticated Whisper IPC | **BLOCKED**, 0/15 attempted under the no-inference gate; prior milestone 15/15. |
| Real stock configuration lifecycle (no inference) | **PASS**: isolated register, independent LLM/STT activation, official provider and model readback, restore/remove; isolated YAML byte-exact, no receipt, default config digest/mtime unchanged. Existing STT selection borrowed. No auxiliary or user tool settings changed. |

## Decision and ownership

When resources admit the test, keep the same stock Hermes, pinned binary, graph, prompt, tool policy, sampling and limits across arms. Record all A and at least ten consecutive B attempts if admitted, including failures and blocked attempts; correlate raw deltas, usage, call IDs, lookup counts, assistant bytes, GPU PID and guard evidence. Run ordinary/resumed chat and the gated outage, then the live IPC suite. Even ten passes cannot guarantee exact answers.

No production policy is approved. A future installer could select an opt-in versioned derivative only for an explicitly qualified model revision/backend/runtime/hash tuple, with separate integrity inventory, approval/ownership and reversible directory selection. No LNL-specific branch; PTL/NVL unqualified. Replacement-directory identity protection and authenticated LLM HTTP listener identity remain production release blockers. Main local routing is optional; no change to cloud, NVIDIA or auxiliary routing.

Git baseline: `main` at `18f10f3`, 11 ahead, carrying the [4A.1 worktree](../../docs/configuration-4a1.md). Only this report, its local `.gitattributes` and the candidate JSON were added for 4A.2. No commit, push, packaging, provisioning or 4B work.