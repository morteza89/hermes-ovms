# 3A: local LLM qualification, 2026-12-03

**Latest result:** [Bounded Qwen3-8B experiment](bounded-results.md): direct OVMS GPU inference passed; stock Hermes chat failed its 64,000-token context floor before generation. The pre-download assessment below is historical.

**BLOCKED before weight download: insufficient demonstrated memory headroom for the example under the current workload.** This is a conservative development admission decision, not a measured OOM or a finding that Lunar Lake cannot run Qwen3-8B. Do not select another model or call a readiness response an inference result.

## Pre-download evidence

The [pinned OpenVINO model card](https://huggingface.co/OpenVINO/Qwen3-8B-int4-ov/blob/5c47abf4b8e12ebe8e99745bb0c1ec17e0c0abcc/README.md) identifies Qwen/Qwen3-8B, INT4 asymmetric weights, OpenVINO >=2026.0 and Apache-2.0. Local use does not require model credentials. Redistribution is not part of this test; preserve license and applicable notices, attribution and notices of modifications before shipping. The pinned chat template includes the tool-call format. The Windows example specifies `--task text_generation --target_device GPU --cache_size 2 --tool_parser hermes3 --reasoning_parser qwen3`. These are **development example parameters**, not hardware policy or a tested launch. The verified 2026.5.0 executable's help confirms these options and separate REST/gRPC bind addresses. The [release API example](https://github.com/openvinotoolkit/model_server/blob/v2026.5.0/demos/continuous_batching/README.md) uses `/v1`; do not copy the model card's `/v3` client typo or its mutable `--source_model` download into a qualification launch.

[Publisher inventory](publisher-inventory.json): the complete conservative snapshot is 18 files, including documentation and repository metadata, not a claim that every file is needed for inference. Four LFS objects have raw SHA-256 digests; the remaining entries are Git SHA-1 over `blob <length>\0<content>`, **not** raw file hashes. Source: revision-specific publisher API over HTTPS, not a signed release manifest. No local model files were staged or authenticated. At admission use a dedicated temporary directory, reject extra/missing files and mismatches, verify every object and retain local SHA-256 values before publishing a snapshot. Do not execute repository code. Recheck that immutable metadata matches the saved inventory with `./experiments/3A/model_inventory.ps1`.

| Resource | Observation before download |
|---|---|
| C: disk free | 997,984,911,360 bytes; not the constraint |
| Physical memory | 33,013,324 KiB visible; 11,637,172 KiB available at second sample |
| Windows commit limit | 35,953,127,424 bytes; 28,866,277,376 then 28,665,470,976 committed; 6.60 to 6.79 GiB remaining |
| Arc 140V shared memory | 19,269,216,952 bytes reported shared capacity, 1,642,147,840 bytes in use on adapter LUID 0x181e0; shared capacity is not additional physical RAM or guaranteed allocation budget |
| Model + example KV cache | 4,855,348,053 bytes of weights alone, plus a nominal 2 GB cache, before compilation, scratch, model metadata, the server and Hermes |

The nominal working allocations are close to the remaining system commit even before transient allocations. File-backed weights and GPU driver allocations need not translate one-for-one into commit. The comparison is a risk screen, not an exact peak forecast. Do not terminate user applications, increase the pagefile or change the driver to force the test. Prefer retrying the same model with competing workloads closed by the user. Re-sample available physical RAM, committed bytes, commit limit and GPU shared usage; leave room for compilation and establish a monitored abort margin before load. A smaller same-family proposal, **not approved, downloaded or runtime-tested**: [OpenVINO/Qwen3-4B-int4-ov](https://huggingface.co/OpenVINO/Qwen3-4B-int4-ov/tree/b467368d16b75df14055562fe927ae8e1f15f7ef), publisher metadata Apache-2.0, weight 2,263,625,445 bytes. Its own complete snapshot, parser and inference checks are prerequisites to qualification.

## Installed Hermes findings

Official CLI in the guarded isolated 2C.1 home: Hermes Agent v0.22.0 stable, Python 3.14.7, OpenAI SDK 2.24.0. No upstream-main assumptions. The bundled `hermes_cli.runtime_provider_custom` matches named `providers` entries by name, accepts `base_url` and `default_model`, and understands the durable `custom:<name>` selector. Legacy `custom_providers` is a **list** of entries with name and base_url. Named key configuration can reference an environment variable or an inline value; the keyless custom path supplies `no-key-required` for the SDK. Neither placeholder nor loopback proves server identity. Do not import credentials, pools, extra headers, proxy variables or existing provider definitions into a test route.

Proposed isolated configuration **not applied or resolved at runtime**, pending direct inference. Provider and served model alias are separate identifiers:

```yaml
providers:
  ovms-dev:
    base_url: http://127.0.0.1:18081/v1
    default_model: qwen3-8b-int4-ov
    api_mode: chat_completions
model:
  provider: custom:ovms-dev
  default: qwen3-8b-int4-ov
fallback_model: []
```

The installed `agent.chat_completion_helpers` builds OpenAI Chat Completions requests from model, messages, conditional temperature, output limits, reasoning config and request overrides. Token-limit naming depends on the model/transport (`max_tokens` or `max_completion_tokens`); per-model reasoning can override global `reasoning_effort`. The publisher demonstrates `extra_body.chat_template_kwargs.enable_thinking`; do not assume Hermes emits it or OVMS accepts every Hermes field without capturing a synthetic request. The streaming path consumes SDK chunks and can retry a rejection of `stream_options.include_usage` without that field. No SSE, final content or `[DONE]` was observed for this model in this run.

Main `fallback_model` accepts a provider/model pair or chain. The installed auxiliary client has separate task routes, fallback chains and auto/provider lookup, including OpenRouter. Delegation inherits the parent's model unless `delegation.provider`/`delegation.model` override it. Clearing main fallback alone is **not proof** of local-only operation. No test prompt was sent anywhere. On resumption verify local-only auxiliary settings, deny non-loopback connections for the test worker, and observe attempted destinations during success and outage; do not just unset API keys. Stock OpenAI HTTP has no connection to the Whisper worker's same-socket authorization. Local endpoint substitution remains a **release security gap**; do not send private content to this development route. No new transport or proxy authorized.

## Acceptance and resumption

| Gate | Result |
|---|---|
| 2C.2 checkpoint and reproducibility | PASS: clean local `ed73260`; changed paths reviewed, no large binary/private logs or common credential/key signatures found. No new baseline commit necessary. All 15 IPC integration cases reproduced; 15 synthetic transcripts, manager-exit denial, zero bytes to foreign listener. |
| Regressions executed | PASS: 73 Foundation, 9 runtime groups, 18 Python STT tests; no STT modifications. |
| Model identity/license/metadata/CLI options | PASS preflight only. No weights or parser execution verified locally. |
| LNL LLM admission and direct OVMS | BLOCKED: no load, `/v1/models`, valid/invalid alias, unary, SSE termination, stopped-server response, GPU log or recovery measurement. |
| Effective Hermes configuration, chat, restart, multi-turn, stopped-server failure | BLOCKED on independent inference. No provider definitions changed. |
| Cloud fallback and listener identity | Source review only; no live egress or substituted-listener test for LLM. HTTP loopback is not validated production identity. |
| Performance and coexistence | BLOCKED: no load time, TTFT, token/s, inter-token latency, peak model footprint or concurrent load measured. Whisper GPU counters are not evidence of LLM execution. |
| Compatibility | LNL: preflight measured, LLM unqualified. PTL and NVL: not tested. No production policy or code changed. |

After resource admission, use the verified 2026.5.0 runtime with a locally generated text-generation graph referencing the verified snapshot. Use a distinct `ServiceKind` for LLM via C# supervision, explicit alias above, bind REST `127.0.0.1:18081` and gRPC `127.0.0.1:19001`, bounded startup and owned-child shutdown. Capture sanitized device lines or PID/adapter-attributed activity during generation. Run direct positive, negative and stream tests first; only then verify the isolated config path, add the named provider, restart Hermes and run synthetic multi-turn and outage tests. Measure direct client timings separately from OVMS metrics and Hermes display timings. Consider Whisper coexistence only after measuring standalone peak and remaining headroom.

Cleanup this run: the temporary Whisper diagnostic was disabled and removed; enrollment absent; no listeners on 18080/19000/18081/19001. No LLM model, service, provider or persistent state to remove. No default profile changes or push. Next milestone **after 3A passes and separate review**: qualify Qwen tool-call serialization/parsing against inert synthetic schemas first, then design explicit tool permissions and failure handling. No tool execution in 3A.