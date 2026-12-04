# 3A bounded experiment: direct GPU pass; stock Hermes chat blocked

All LLM results below apply to **OpenVINO/Qwen3-8B-int4-ov at `5c47abf4b8e12ebe8e99745bb0c1ec17e0c0abcc`**, OVMS `2026.5.0.c60cac3f5`, the [8B development profile](8b.json), and the GPU graph described below. No production changes. No CPU fallback. No 4B weights downloaded.

## Resource admission

Windows reported 33,805,643,776 physical bytes and 33,013,324 KiB visible. Compared with 6.60-6.79 GiB of unused commit at the [original preflight](README.md), the following snapshots supported a bounded attempt. No applications were terminated or OS settings changed.

| Sample | Available RAM | Committed / limit (bytes) | Remaining commit | Arc shared usage |
|---|---:|---|---:|---:|
| Before staging | 14,545,256 KiB | 23,461,756,928 / 35,953,127,424 | 11.63 GiB | 1,385,512,960 bytes |
| After staging and graph preparation | 13,561,180 KiB | 24,101,171,200 / 35,953,127,424 | 11.04 GiB | 1,227,321,344 bytes |
| Direct trial minima | 7.60 GiB | sampled at 250 ms, not an allocation trace | 5.29 GiB | peak OVMS shared use 6,248,013,824 bytes |

System-managed pagefile: 2,048 MiB allocated, 83 MiB used, 118 MiB peak. Dedicated GPU usage counter was zero at preflight. Shared usage is not an independent RAM pool; no GPU paging/eviction rate was measured. Largest aggregate private allocations: Code 3.82 GiB, Chrome 3.15 GiB, WorkloadsSessionHost 1.00 GiB, Edge 0.84 GiB. Optional manual action: close unused browser tabs. No Whisper/OVMS process or qualification-port listener before launch. The experiment requires 10 GiB available RAM and commit to start and aborts its own child at 2.5 GiB remaining in either metric. These are development guardrails, not model requirements for any platform.

## Direct results

[Stager](stage.py) verified all **18 files** at pinned revision URLs against the [publisher inventory](publisher-inventory.json), including size, 4 raw LFS SHA-256 digests and 14 Git blob IDs, before publishing from a partial directory. Weights: 4,855,348,053 bytes. OVMS generated a separate pinned graph from the verified files. Weight size was not used as a runtime measurement. The actual launch used a directly supervised `subprocess.Popen` argument vector (no shell); a separate experiment harness allows private child logs and memory-triggered shutdown without modifying the STT manager, which discards child output.

| Check | Direct client result, OVMS PID 14620 |
|---|---|
| Readiness and alias | 13.418 s process start to owned loopback listeners and catalog; exactly `qwen3-8b-int4-ov`, `max_model_len: 40960`. Not a disk-cold guarantee. |
| GPU execution | OVMS log `EXECUTION_DEVICES: GPU.0`; GPU plugin `FULL_DEVICE_NAME: Intel(R) Arc(TM) 140V GPU (16GB) (iGPU)`; 16 positive PID-attributed GPU samples, LUID `0x181e0`, up to 100%. Core plugin enumeration alone is not proof of generation. |
| First unary | HTTP 200, 1.829 s, 23 prompt / 28 completion tokens, correct answer `1, 2, 3, 4, 5`. |
| Streaming | HTTP 200, same correct answer, 26 nonempty content events, finish `stop`, `[DONE]`, 29 generated tokens in 1.472 s (19.7 output tokens/s including prefill). First visible content at 0.208 s; last at 1.471 s. Average content-event gap about 50.5 ms, not per-token timing. |
| Warm unary | HTTP 200, 1.440 s, 29 output tokens (20.1/s end to end), 16 cached prompt tokens. No concurrent requests. |
| Error and cleanup | Unknown alias returned HTTP 404. After reaping the owned OVMS process the endpoint refused a new connection. |
| Footprint | Peak sampled child working set 6,649,249,792 bytes, private bytes 6,649,663,488. Do not sum those with GPU shared bytes. |

## Hermes and privacy

Official installed Hermes v0.22.0, OpenAI SDK 2.24.0, existing isolated home. Original config had no LLM provider definitions. Temporarily added `providers.ovms-dev` with `base_url: http://127.0.0.1:18081/v1`, `api_mode: chat_completions`, `default_model: qwen3-8b-int4-ov`, nonsecret SDK placeholder `no-key-required`; selected `model.provider: custom:ovms-dev` and the same alias, with an empty primary fallback chain. A temporary diagnostic **command**, not an LLM provider, invoked the packaged `hermes chat --oneshot --format stream-json` under a Python audit guard. Stock provider, model resolver and HTTP client were unmodified. Hermes logged a stock OpenAI client with provider `custom`, this exact base URL and model. Only synthetic prompts; unrelated user context excluded via `--ignore-rules` and an empty workspace. The CLI warned that `--toolsets none` was unknown; it is **not** a tool security control. No tool ran.

**Observed failure:** `agent_init._enforce_minimum_context` raised `ValueError`: the served **40,960** is below Hermes's **64,000** minimum. Hermes emitted stream-JSON `system/init` and `result` with exit 1, empty text, zero input/output tokens, `credentials or agent init failed`. This was not an authentication, GPU, OOM or model download error. The below-floor exception in this release applies only to explicitly configured LM Studio, not a named OVMS endpoint. Do not mislabel OVMS, set an Ollama override, or overstate the actual context. The 1 GB trial cache was not proven capable of 64K. Real stock Hermes chat, token streaming, successful session resume, post-restart continuation and Hermes outage handling remain unqualified. Fresh attempts repeatedly selected the intended provider, but never generated a first turn.

The final guarded attempt made two numeric loopback connects, blocked two subprocess starts, and recorded no nonlocal socket or DNS attempts. No external inference was observed in the guarded call. This is not a system-wide trace or proof about every future Hermes fallback. The harness verified the child's executable and owned listeners; a port check is point-in-time. Stock Hermes does not authenticate the process on its connected HTTP socket. No private prompts, proxy, new transport or production security claim.

## Matrix

| Acceptance | Result |
|---|---|
| LNL, pinned 8B direct GPU / unary / SSE / invalid alias / shutdown | PASS for this measured configuration |
| LNL, stock Hermes provider selection | PASS through client construction and local discovery |
| LNL, 8B Hermes agent init | FAIL: real served context below installed release floor |
| Hermes completion, streaming output, multi-turn, restart continuation and outage | BLOCKED before first model request; no Hermes TTFT or throughput |
| LNL, 4B at `b467368d16b75df14055562fe927ae8e1f15f7ef` | Metadata only: pinned model config also specifies 40,960 positions, no RoPE scaling. No 8B resource failure; a smaller weight file does not resolve this gate. Not tested. |
| PTL / NVL | Neither platform tested or qualified for either model |
| Whisper and regressions | PASS: 73 Foundation, 9 runtime groups, 18 STT plugin tests, all 15 real IPC cases including 15 correct transcripts and foreign-listener zero bytes. Sequential services only; coexistence not qualified. |

## Reproduction and cleanup

Use the qualified runtime and Python environment from 2C.2. Run the authenticated Whisper harness's `verify()` to verify the runtime extraction against the official pinned archive before using it. In repo root, `python -B experiments/3A/stage.py` stages or rechecks the snapshot. Offline configure mode (not a server launch), where `MODEL` is the absolute staged revision directory:

```text
ovms.exe --configure --model_path MODEL --task text_generation --target_device GPU --cache_size 1 --max_num_seqs 1 --max_num_batched_tokens 256 --tool_parser hermes3 --reasoning_parser qwen3
```

Run `python -B experiments/3A/direct.py`. Actual server arguments below (`CONFIG` is the absolute experiment `obj/service.json`, generated with the pinned directory and served alias). The 256 limit is a batch setting, **not** a 256-token context claim; direct requests used 23 prompt tokens and `max_tokens:48`.

```text
ovms.exe --config_path CONFIG --rest_bind_address 127.0.0.1 --rest_port 18081 --grpc_bind_address 127.0.0.1 --port 19001 --log_level DEBUG
```

To reproduce the Hermes rejection, run `python -B experiments/3A/hermes_trial.py <absolute-official-hermes.exe>`. Expect a nonzero result until the mismatch is resolved. The harness verifies the CLI version and isolated config path, removes the temporary command and restores the original profile bytes on ordinary exit. It leaves local synthetic session history in the isolated home. The verified model snapshot, private runtime log and latest telemetry remain ignored under the experiment's `obj` directory. Only remove that development directory when no trial is running and the cached model is no longer wanted. No services, drivers, memory settings, default profile or production configuration changed.

**Decision before 3B:** resolve truthful 64K context support first, either with an independently verified supported model/export and a measured cache budget, or an officially supported Hermes small-context mode for custom endpoints. Require a real stock chat, resume, streaming and local outage test before tool-call qualification. Do not begin 3B on the strength of the direct GPU result.