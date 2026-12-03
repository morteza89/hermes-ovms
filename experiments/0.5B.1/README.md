# 0.5B.1: Can Hermes send recorded speech to OVMS Whisper?

**Decision: propose a dedicated recorded-file provider for the managed kit.** The built-in OpenAI provider is a plausible manual client for a stable, known loopback URL, a matching alias and an unmodified WAV. The basic protocol does not require a plugin. What configuration alone cannot guarantee is that the recipient still belongs to the kit, that missing configuration fails closed, or that audio arriving from different Hermes surfaces is decodable. This decision supersedes the earlier built-in-first hypothesis for managed STT; it does not qualify either solution for release.

## Evidence boundary

Hermes source below is development HEAD `b86ea30c0655e49d7a3af76de7fe5f216420fccf`, **not** the previously inspected Desktop package `NousResearch.HermesBundled` `2026.6864.2132.0` (`rc.3-v0.22.0`). The requested `tools/transcription_tools.py` is not a source file at this revision; the owning modules are under `speech/transcription/`. No legacy import or shipped plugin ABI was tested. OVMS source below is release `v2026.5.0`, `f04c90ec9560980d287c9323e8d4b11141fbbe14`.

## Compatibility matrix

| Recorded-file contract | Hermes development source | Official OVMS Whisper | Assessment |
|---|---|---|---|
| URL and body | OpenAI SDK `audio.transcriptions.create`, opened binary file; configure `stt.provider: openai` and `stt.openai.base_url: http://127.0.0.1:<port>/v1` | `POST /v1/audio/transcriptions`, multipart/form-data | Same API shape. Base is not the full POST URL. |
| Model | Caller override, then `stt.openai.model`, then import-time `STT_OPENAI_MODEL` or `whisper-1`. Pre-transcription hooks can change the override. Known Groq-only names get rewritten. | Route by **served alias**, e.g. `whisper-large-v3-turbo-fp16-ov`, not necessarily the source repository ID | Example alias avoids the Groq remap. A default or stale alias is not discovery. |
| Language | Optional hint from hook/provider config, common STT config or environment; normal alias sends `language` (`gpt-transcribe` special-cases `languages`). | Optional ISO-639-1; Whisper checks code length | Omit for auto or use supported short code, e.g. `en`; do not assume locale tags pass. |
| Extra fields | `response_format=json` for demo alias (`text` for `whisper-1`); `prompt` only if configured or supplied by hook | Both unsupported in API table. Neither is used in the inspected Whisper config/calculator; official timestamp example even includes `verbose_json`. | Unsupported semantics, **not a demonstrated request rejection**. No evidence that Whisper honors vocabulary hints. |
| File | Accepts WAV, MP3, MP4, MPEG/MPGA, M4A, WebM, Ogg/OGA, Opus, AAC, FLAC, CAF; validates/preprocesses before dispatch. CAF can become WAV. Built-in cloud trimming, oversized-file processing or error retry can introduce AAC/M4A. | Calculator tests WAV contents, otherwise attempts MP3 decode; reports invalid input if neither decodes | Real format mismatch in source. Even an initially compatible file need not remain so. Renaming is not conversion. |
| Success | Normalizes SDK object/dict `text` or plain string, strips whitespace; structured missing/non-string text is not a transcript. Unrecognized scalars have legacy handling. | Unary JSON object with string `text` | Compatible shape; silence/empty text still subject to caller filtering. |
| Errors and retries | Configurable SDK timeout/retries (defaults 60 s / 1 retry). On API status >=500 or matching unsupported/corrupted/invalid-file error text, can transcode then submit once more to same client. SDK connection/API errors become failure results. | Multipart, stream flag, language, timestamp options and decode failures can fail independently of model routing | Not one guaranteed POST or a whole-operation deadline. A retry as M4A does not repair the Whisper format mismatch. No observed real server error/status. |

**Selection and privacy.** Disabled STT selects none. Explicit selection is resolved before automatic discovery; without a stored selection, local, Groq, OpenAI, Mistral, xAI, ElevenLabs and DeepInfra are candidates in that order. Explicit `nous` selects managed audio only. For direct OpenAI, a config key takes priority and uses the configured base or default; a configured local/private base without a key gets `not-needed` before environment keys. Otherwise direct audio credentials (`VOICE_TOOLS_OPENAI_KEY` / `OPENAI_API_KEY`) can select `STT_OPENAI_BASE_URL` or its public default. Never-configured selection can also try the managed gateway. A valid explicit local URL going offline is **not** a retry against OpenAI. Losing the URL, changing profile, or failing to load configuration is a different failure: the next selection can legitimately resolve to a public service. A private IP or reusable loopback port is not proof of process ownership. The SDK construction shown does not enforce a kit-owned transport policy.

**Reload.** File dispatch calls `load_config()` for STT and resolves client settings on use; its config wrapper returns `{}` on load error. No universal restart is apparent for ordinary file requests. Import-time environment defaults, already open sessions, profile selection, Desktop client config and process-scoped plugin registration are separate. Require restart/reconnect and revalidation on the actual package before promising hot reload.

| Surface | Route and consequence |
|---|---|
| CLI/TUI recorded voice | Shared voice-mode `transcribe_recording` sends WAV through `transcribe_audio`; configured live transcription is separate. |
| Gateway voice messages | `transcribe_one_clip` calls the dispatcher, then tries `transcribe_audio_local_fallback` on failure. This is local STT, not cloud, but success there cannot qualify OVMS or Intel GPU. A provider alone does not control this caller. |
| Desktop dictation / ordinary voice | Relay `/api/audio/transcribe` calls profile-scoped `transcribe_recording`. Desktop can instead upload its recorded blob directly: its OpenAI multipart wire sends `response_format=text`, optional model/language, parses the response body and bypasses Python hooks/conversion. `voice.client_direct` defaults true; plugins resolve to relay in this source. Webapp relays. A remote host and Desktop do not share a loopback address. |
| Streaming / live conversation | `/api/audio/transcribe-stream` uses a separate session/WebSocket; dictation can fall back to the recorded blob if live fails. OVMS SSE streams **output after file upload**, not live microphone input. Do not select realtime or claim live conversation coverage for a file provider. |

## Source references

- Hermes [selection, config loading, preprocessing and dispatcher](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/transcriber.py), [SDK client, credentials, retry and extraction](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/cloud.py#L128), [extensions and defaults](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/settings.py), [encoder](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/audio.py).
- Hermes [provider interface](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/agent/transcription_provider.py), [registry](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/agent/transcription_registry.py), [context registrar](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/hermes_cli/plugins_registrars.py#L82). `ctx.register_transcription_provider` maps the typed provider by name into the registry. Dispatcher precedence is built-in, command, then registry; use a distinct name, not `openai`.
- Hermes [voice-mode guide/config](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/website/docs/user-guide/features/voice-mode.md), [recorded voice](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/voice/mode.py#L958), [gateway fallback](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/gateway/run_inbound_transcription.py#L348), [Desktop host routes](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/hermes_cli/web_routers/audio.py#L89), [direct/relay selection](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/voice/client_config.py), [Desktop upload](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/apps/desktop/src/lib/voice-client-direct.ts#L296), [streaming](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/streaming.py).
- OVMS [REST specification](https://docs.openvino.ai/2026/model-server/ovms_docs_rest_api_s2t.html), [release serving example](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/demos/audio/README.md#transcription), [Whisper multipart decode and response](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/src/audio/speech_to_text/s2t_calculator.cc#L153), [Whisper config and device pipeline](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/src/audio/speech_to_text/s2t_servable.cpp#L92). The separate `src/llm/apis/openai_transcriptions.cpp` parser is **not** evidence of Whisper prompt support.

## Offline observation

Command: `python -B experiments/0.5B.1/contract.py`. Terminal Python 3.12.7 had httpx, not Hermes or the OpenAI SDK. Nothing was installed. [Synthetic fixture](contract.py) uses a dynamic IPv4 loopback listener, generated mono PCM silence, no proxies, redirects, real keys or profiles. Parsed capture: `POST /v1/audio/transcriptions`, `multipart/form-data`, `file=silence.wav` (bytes matched), `model=fixture-whisper`, `response_format=json`, `language=en`, `prompt=fixture`. Returned `{"text":" fixture transcript"}` became `fixture transcript` in the fixture client.

```text
test_cloud_candidate_blocked_before_transport ... ok
test_endpoint_unavailable ... ok
test_invalid_response ... ok
test_missing_local_configuration ... ok
test_strict_server_field ... ok
test_success_and_wire_capture ... ok
test_timeout ... ok
test_unsupported_format ... ok
test_wrong_model ... ok
Ran 9 tests in 2.338s
OK
```

Strict fake handler rejected `response_format` but accepted the minimal form; tolerant handler accepted the extra fields. Wrong alias (404), wrong bytes (415), missing text, connection failure and read timeout were induced. Missing URL and cloud candidate were rejected **by fixture policy before transport**. These are not Hermes wire captures, actual OVMS statuses, format decoder tests, or proof of Hermes egress protection. No shipped binary, private recording, live profile, model or GPU was exercised.

## Choice and next gate

| Criterion | A: built-in | B: dedicated provider (proposed, unbuilt) |
|---|---|---|
| Compatibility / conversion | Fewest changes for clean WAV on stable URL; cloud-oriented fields and AAC retry | Send only supported fields; pass valid WAV or normalize approved inputs to bounded mono PCM WAV |
| Privacy / lifecycle | Depends on active profile, credentials and a static port; no recipient ownership check | Require manager-authorized current endpoint and alias before audio; fail closed on missing/stale identity |
| Maintenance / upstream | Hermes maintains client; least installer work, but upstream cloud defaults can change | Use public registrar and file API; kit must maintain compatibility, conversion, package consent, removal and version checks |
| Desktop / CLI | Two different multipart clients; streaming separate | Shared file dispatch on CLI/relay; gate client-direct, inactive plugins, live modes and caller-side fallback separately |

**Proposed 0.5B.2 only, subject to approval:** fixture-backed Python recorded-file provider `ovms-whisper`, implementing `transcribe(file_path, *, model=None, language=None, **extra)` and the pinned provider's result contract. No installer, server launch, global profile edits, cloud credentials, microphone streaming or model downloads. Use an injected manager endpoint/identity resolver, not port scanning or arbitrary URL input. Qualification criteria:

1. Register/select the unique name without shadowing a built-in or command. In an isolated test profile prove inactive/missing registration fails visibly; no autodetection, external calls or misleading success.
2. Reject a missing/stale receipt, wrong alias, wrong listener or changed endpoint generation **before uploading**; test port reuse, substitution and restart during handoff. A PID, loopback URL or matching `/v1/models` alone is insufficient. If recipient continuity cannot be established, block, do not claim a guarantee. Never read a cloud key, follow a redirect or use environment proxies.
3. Capture only `file`, approved `model`, optional valid `language`. Reject conflicting model overrides; do not send prompts. Pass bounded valid WAV; convert representative WebM/Opus and M4A to verified mono 16 kHz PCM WAV with an approved local decoder or report unavailable. Bound bytes, duration, time, cancellation and temporary-file lifetime, including failure paths.
4. Require JSON string `text`; handle silence, malformed JSON, wrong shape/model, unavailable listener, timeout and server errors. No automatic replay to another recipient. Diagnostics must omit audio, transcripts, prompts and credentials.
5. In a separately approved disposable environment, verify actual package ABI, plugin enablement/restart/profile switch, CLI recorded voice and Desktop relay. Exercise gateway failure with a local fallback present, client-direct and live/stream settings; block or exclude any surface where routing cannot be guaranteed. Verify zero external inference even with synthetic cloud credentials available.
6. Separately qualify real OVMS release and alias with a public/consented known utterance, actual WAV/MP3 and converted captures; record unknown-field behavior and errors. Require evidence that the identified Intel GPU compiled and executed the Whisper workload, not just model listing, device availability, automatic selection or a correct transcript. No hardware or shipped-package claim until those gates pass.