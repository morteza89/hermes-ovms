# intel-ovms-stt: recorded-file prototype

**Update:** [2C.2](../../experiments/2C.2/process-enrollment.md) qualified the registered provider with the Windows process-enrollment resolver in one isolated development configuration. Without independent enrollment it remains unavailable. The prototype results below describe the earlier baseline.

**0.5B.2: offline prototype passed; deployment blocked.** This is a Hermes provider for recorded files, not a server, microphone session, installer or Desktop interceptor. Its normal entry point registers an **unavailable** provider until a trusted manager adapter exists. A URL in a profile or environment variable cannot enable uploads.

## Hermes contract

Verified against Hermes development commit `b86ea30c0655e49d7a3af76de7fe5f216420fccf`: [provider ABC](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/agent/transcription_provider.py), [inherited catalog interface](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/agent/provider_base.py), [registry](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/agent/transcription_registry.py), [plugin manager](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/hermes_cli/plugins.py), [registrar](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/hermes_cli/plugins_registrars.py#L82), [upstream registration tests](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/tests/hermes_cli/test_plugins_transcription_registration.py) and [bundled plugin example](https://github.com/NousResearch/hermes-agent/tree/b86ea30c0655e49d7a3af76de7fe5f216420fccf/plugins/disk-cleanup). The old `tools/transcription_tools.py` path is absent at this pin: [the dispatcher is here](https://github.com/NousResearch/hermes-agent/blob/b86ea30c0655e49d7a3af76de7fe5f216420fccf/speech/transcription/transcriber.py). Shipped Desktop ABI is not established by this source.

[plugin.yaml](plugin.yaml) identifies the package. [The entry point](__init__.py) exposes `register(ctx)` and calls `ctx.register_transcription_provider` with the same provider instance on repeat registration. [OvmsProvider](provider.py) subclasses the real `TranscriptionProvider`; `name`, `display_name`, `is_available()` and `transcribe(file_path, *, model=None, language=None, **extra)` serve the recorded-file API. Live streaming remains disabled by the inherited default. There is no fake Hermes API in plugin code.

Illustrative profile selection only (nothing in the prototype writes this):

```yaml
plugins:
  enabled: [intel-ovms-stt]
stt:
  provider: intel-ovms-stt
  streaming: false
```

Preserve other enabled plugins. Built-ins and command providers precede registry dispatch: do not configure a command provider with this name. A future manager must verify selection, enablement and the absence of a command collision in the correct profile, including after restart. Selection is not endpoint authorization.

## Manager boundary

`OvmsProvider(resolve=..., converter=..., timeout=..., cancelled=...)` is the injection point. A trusted resolver returns `Endpoint(base_url, model, approves_peer)` or `None`. It runs for each call. `is_available()` only checks for syntactically valid manager configuration, not readiness or identity. The only accepted base is exactly `http://127.0.0.1:<explicit-port>/v1`. No hostname resolution, other loopback spellings, private LAN hosts, userinfo, query strings, proxy environment, redirect following, credential lookup, retries or alternate providers.

The provider opens one numeric IPv4 socket and calls `approves_peer(connected_socket)` **before writing any HTTP bytes**. It uses that same socket for the upload, with reconnect disabled. Refusal, exception, stale/missing configuration, or connect failure returns a sanitized failure. It does not scan for a replacement. A subsequent user request must resolve and approve its own connection.

**BLOCKED: real identity.** Only tests implement approval. The test callback recognizes its own loopback fixture; this is not Windows process authentication. A future manager must supply trustworthy current alias, process/generation and connected-peer ownership evidence and reject port reuse or unverifiable handoff. A port, PID or `/v1/models` result alone is insufficient. Resolver, approval callback and any converter are trusted local code and must themselves be bounded and non-networking. Cancellation cannot recall bytes already delivered.

## Wire and media

One `POST /v1/audio/transcriptions`, multipart fields `model`, `file`, and optionally `language` (lowercase two-letter syntax; use a model-supported ISO-639-1 code). Other hints including `prompt` and `response_format` are ignored. Conflicting model overrides or invalid language syntax fail before connect. The multipart filename is generic; no original path or authorization header is sent.

HTTP 200 plus a JSON object with string `text` returns `{"success":true,"transcript":"...","provider":"intel-ovms-stt"}`. Whitespace is stripped; silence may be empty. Failure returns `{"success":false,"transcript":"","provider":"intel-ovms-stt","error":"..."}`. Errors contain fixed messages or numeric HTTP status, not response bodies, filenames, keys or transcript contents. The success transcript is intentionally delivered to Hermes. The plugin does not log or persist the recording or transcript; this is not a storage/logging guarantee about Hermes, OVMS or the OS.

[Audio preparation](audio.py) reads at most 8 MiB plus one overflow byte from an opened regular file. It checks WAV PCM structure/frame data or MP3 Layer III headers and frame boundaries before sending `audio/wav` or `audio/mpeg`. This is not exhaustive codec validation or decoder isolation; free-format MP3 and some tagged/padded files may be rejected. The test MP3 is generated silence; an independent local ffmpeg check decoded it to 18,432 zero PCM bytes. The plugin does not invoke ffmpeg. Hermes must supply a trusted local recording path; Windows UNC/device/alternate streams are rejected, but mapped drives, links and arbitrary filesystem races are not comprehensively policed.

Other suffixes require an injected `Converter.to_pcm_wav(data, suffix) -> bytes`. Its output must pass the same size and WAV checks. No converter is included: M4A, AAC, WebM and other unsupported formats return `Audio conversion unavailable.` The synthetic converter test proves contract handling, **not real conversion**. There are no conversion subprocesses or temporary files. A qualified converter would also need CPU, duration, output and cancellation limits of its own.

Response data is capped at 64 KiB. Socket connect is time-limited; HTTP send/read checks an absolute deadline and optional injected cancellation event (10 s default, at most 30 s). The synchronous Hermes ABC has no cancellation token. The event is a prototype host hook, not a claim that interrupting a real Hermes session cancels the call. Connect may take its timeout; callbacks and local file preparation are not forcibly interrupted.

## Voice paths

At the pinned revision, CLI/TUI recorded voice, Desktop **host relay** and gateway voice attachments can reach the file dispatcher. Desktop client-direct and realtime/live sessions bypass it. Plugin providers select relay in the inspected source; this must be verified on the shipped Desktop package. Gateway failure can invoke a separate local transcriber even if this provider fails closed. Never attribute that transcript to OVMS. See the [0.5B.1 routing evidence](../../experiments/0.5B.1/README.md). Local-only applies to this provider's outbound HTTP, not every route in a Hermes installation.

## Acceptance evidence

From repository root: `python -B -m unittest discover -s plugins/intel-ovms-stt/tests -v`. Standard library only, terminal Python 3.12.7 on Windows. [Tests](tests/test_plugin.py) load the actual plugin with a minimal Hermes ABC/context fixture and run its actual HTTP code against a local capture server. No Hermes, OVMS, model or external transcription call. DNS and unexpected connect destinations are guarded during provider calls.

| Requested tests | Status | Evidence |
|---|---|---|
| 1, 2, 18: register, select, repeat | PASS (compatibility fixture) | Same named instance, one registry slot, selected provider serves the recording; default registration unavailable. |
| 3-7: WAV, MP3, alias, language, fields | PASS | Parsed multipart path, filename, MIME, bytes and exact field set; optional language omitted or forwarded, extra hints absent. |
| 8-11, 19, 20: destination and transport | PASS | Default-deny resolver, rejected external URLs, no DNS, ignored proxy, no redirect, stopped listener, negative connected-peer approval with zero POSTs. |
| 12, 13: erroneous model/status/response | PASS | Alias mismatch before connect; HTTP 404, non-JSON, missing/non-string text, oversized response and silence. |
| 14: cancellation/timeout | PASS | Stall after POST; cancel or expire, bounded return, observed closed peer socket, input file removable. Pre-cancel sends nothing. |
| 15, 16: media and conversion | PASS | Missing, empty, oversized, malformed and Windows network/device paths; absent, raising and invalid-output converters; validated synthetic output only. |
| 17: diagnostics | PASS | Exact failure envelopes; secret-bearing resolver exception and HTTP error body excluded, no stdout/stderr leakage. |
| Regression | PASS | Plugin: **18 tests in 2.835 s, OK**. Foundation: **73 passed, 0 failed** after offline rebuild (0 warnings/errors). Manifest parsed successfully. |
| Windows manager and real codecs | BLOCKED | No production identity authority or approved M4A converter. |
| Shipped Hermes/OVMS and hardware | BLOCKED | No real registration, profile reload, listener substitution qualification, Desktop route, real ASR result or Intel GPU execution. |

No outstanding FAIL in the offline gates. **Recommended next milestone (approval required):** qualify the provider registration and recorded-file routing on the pinned shipped Hermes package in a disposable Windows VM, using a local fixture listener and synthetic media. Check restart, command collisions, inactive selection, client-direct and gateway fallback before any real inference or production configuration. Keep production endpoint ownership and GPU qualification as separate gates.