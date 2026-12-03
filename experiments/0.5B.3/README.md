# 0.5B.3: Real OVMS Whisper on Intel GPU

**2026-12-03: preparation complete; real integration BLOCKED, not failed.** No authorized lab was identified. No endpoint was contacted, audio transmitted, weights or binaries downloaded, service started, host settings changed, or Hermes profile opened. The commands below are for a later explicitly authorized lab run only. No synthetic results count toward this milestone.

## Readiness and acceptance

| Item | Status | Evidence / missing prerequisite |
|---|---|---|
| Physical host inventory | PASS (inventory only) | Windows 11 Home x64, `10.0.26300`, build 26300. WMI: `Intel(R) Arc(TM) 140V GPU (16GB)`, driver `32.0.101.9028`. This is the personal laptop, **not the test target**. `AdapterRAM=4293918720` is neither reliable capacity for this integrated GPU nor process usage. |
| Authorized environment | BLOCKED | No named, accessible, explicitly approved Intel GPU lab with isolation and permission to start/stop OVMS. No LAN or listener scan. A guest would need verified exposure of the actual Intel GPU, not just a virtual display adapter. |
| Provisioned OVMS / model | BLOCKED | `Get-Command ovms.exe` and `Get-Process ovms` found no match; `C:\models\whisper-large-v3-turbo-fp16-ov`, default user HF cache entry for this model, and `C:\OVMS-Lab` absent. Limited local inventory, not proof of absence everywhere. Lab OS, driver, runtime, graph and installed model revision unknown. |
| Release and model candidate | PASS (metadata only) | Target OVMS `v2026.5.0`, source `f04c90ec9560980d287c9323e8d4b11141fbbe14`; official example requires 2026.3 or later. Candidate `OpenVINO/whisper-large-v3-turbo-fp16-ov` at `0250c28d68c7c10d6b5cb39707e876c0c66ab6f8`; alias `whisper-large-v3-turbo-fp16-ov`. No binary/revision installed or verified. |
| Resource budget | BLOCKED for qualification | Upstream metadata: encoder BIN 1,273,938,026 bytes; decoder BIN 343,818,396 bytes (about 1.51 GiB combined on disk). Also budget for runtime, tokenizer, compilation, cache, intermediate tensors and decoded audio. **Not a VRAM minimum.** No validated working-set/driver floor for this exact configuration. |
| Real standalone and plugin WAV/MP3, language, transcript correctness | BLOCKED | Zero inference requests. No known-transcript fixture, hash or result measured in a lab. |
| GPU execution, timing, memory, negative tests, ownership, egress | BLOCKED | No device trace, process counters, manager identity adapter or network observation. Neither a GPU nor a CPU inference result exists. |
| Existing tests | Preserved | Prior accepted 18 plugin and 73 Foundation passes. No implementation or tests changed; not rerun or relabeled as integration evidence. |

Sources: [release serving example](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/demos/audio/README.md#transcription), [Whisper graph options](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/docs/speech_recognition/reference.md), [REST contract](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/docs/model_server_rest_api_speech_to_text.md), [CLI parameters](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/docs/parameters.md), [immutable model tree](https://huggingface.co/OpenVINO/whisper-large-v3-turbo-fp16-ov/tree/0250c28d68c7c10d6b5cb39707e876c0c66ab6f8), [plugin implementation](../../plugins/intel-ovms-stt/provider.py), [prior routing evidence](../0.5B.1/README.md). The plugin imports the Hermes ABC, takes an injected resolver, and otherwise denies every call. Do not edit that default.

## Lab handoff: do not run on the laptop

1. Obtain written authorization naming the lab, GPU, permitted start/stop window, isolation/egress policy, identity authority and evidence collection. Require an already isolated local-only network environment, no personal data/keys, and an approved means of observing connections from **both** processes. Do not change host firewall, virtualization, drivers or services to satisfy a prerequisite. Stop and request provisioning if something is missing.
2. Pre-stage and verify the approved Windows x64 OVMS release **and its runtime dependencies**, compatible Intel GPU driver, complete immutable model snapshot including tokenizers/config, reviewed model license and file hashes, a pre-generated local OVMS graph repository, approved curl and Python with the pinned Hermes provider API importable. No Hermes launch necessary. Use the actual plugin from this workspace. Stage a trusted lab adapter implementing the resolver contract below, or mark the plugin arm blocked. None of these are authorized downloads or installation commands. An existing qualified server may be reused without restarting it; do not perform stop/fault tests on shared services.
3. Use a licensed/consented, nonprivate English recording of **The quick brown fox jumped over the lazy dog.** Pre-stage `known.wav` (mono PCM, 16 kHz) and a validated Layer III `known.mp3` of the same take, each below 8 MiB. Listen and freeze expected words, fixture provenance, duration, encoder settings and SHA-256 *before* running. Do not use silence, production messages or upstream example results as ground truth.
4. Example lab layout: `C:\OVMS-Lab\runtime\ovms.exe`, `C:\OVMS-Lab\repo\config.json`, `C:\OVMS-Lab\repo\whisper-large-v3-turbo-fp16-ov\graph.pbtxt` alongside the complete local model, fixtures in `C:\OVMS-Lab\media`, evidence directory `C:\OVMS-Lab\evidence` already prepared. The config must contain `model_config_list: []` and `mediapipe_config_list: [{"name":"whisper-large-v3-turbo-fp16-ov","base_path":"whisper-large-v3-turbo-fp16-ov"}]`. Use the release **S2tCalculator** graph from the reference, `models_path: "./"`, `target_device: "GPU"`, `enable_word_timestamps: false`. Require exactly one mapped Intel GPU for this generic device selector or qualify an explicit device ID first. No `AUTO`, CPU fallback, remote paths or `--source_model` (which can pull from the hub). Record config/graph, model hashes and binary digest against the reviewed lab manifest; do not infer revision from a folder name.

### Start and observe (lab PowerShell, terminal A)

```powershell
$lab = 'C:\OVMS-Lab'
$exe = "$lab\runtime\ovms.exe"
Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,OSArchitecture
Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,PNPDeviceID
Get-FileHash $exe,"$lab\repo\config.json","$lab\repo\whisper-large-v3-turbo-fp16-ov\graph.pbtxt","$lab\media\known.wav","$lab\media\known.mp3" -Algorithm SHA256
& $exe --version
if ($LASTEXITCODE -ne 0) { throw 'Verify OVMS version and runtime before continuing' }
[DateTimeOffset]::UtcNow.ToString('o')
& $exe --config_path "$lab\repo\config.json" --rest_bind_address 127.0.0.1 --rest_port 18080 --grpc_bind_address 127.0.0.1 --port 19000 --log_level DEBUG 2>&1 | Tee-Object "$lab\evidence\ovms.log"
```

Run in foreground with approved package DLL environment established. Stop on port conflict, unexpected bind, failed graph load or device ambiguity. Record PID **and creation time** and binary provenance for correlation. Correlate OVMS/GenAI compile diagnostics naming the physical Intel device with process-specific activity on that adapter's GPU engine during repeated requests, using existing approved tracing. GPU configuration, a successful `/v1/models`, aggregate system GPU activity or a plausible transcript alone do not prove GPU execution. CPU-only = CPU evidence; inconclusive device attribution = BLOCKED.

### Standalone (lab PowerShell, terminal B)

Use only after an operator has qualified the isolated server and approved this public fixture upload. Curl does not implement the manager's same-socket peer approval; this arm is a protocol baseline, **not identity evidence**. `--disable` first ignores curl config; no proxy, redirect following or retries. Use approved curl supporting `--fail-with-body`. Keep returned bodies and status separately, not private recordings or raw multipart dumps.

```powershell
$lab = 'C:\OVMS-Lab'
$base = 'http://127.0.0.1:18080/v1'
$alias = 'whisper-large-v3-turbo-fp16-ov'
curl.exe --disable --noproxy '*' --proto '=http' --max-time 5 --fail "$base/models"
function Test-Whisper($file, $mime, $model, $language, $label) {
    $argsList = @('--disable','--noproxy','*','--proto','=http','--max-time','30','--fail-with-body','--silent','--show-error','--output',"$lab\evidence\$label.json",'--write-out','http=%{http_code} total_s=%{time_total}\n','-F',"model=$model",'-F',"file=@$file;type=$mime")
    if ($language) { $argsList += @('-F',"language=$language") }
    & curl.exe @argsList "$base/audio/transcriptions"
    "curl_exit=$LASTEXITCODE"
}
Test-Whisper "$lab\media\known.wav" 'audio/wav' $alias 'en' 'wav-en'
Test-Whisper "$lab\media\known.wav" 'audio/wav' $alias '' 'wav-auto'
Test-Whisper "$lab\media\known.mp3" 'audio/mpeg' $alias 'en' 'mp3-en'
Test-Whisper "$lab\media\known.wav" 'audio/wav' 'not-the-served-alias' 'en' 'bad-alias'
```

Confirm the readiness JSON lists the exact served alias. For successes require HTTP 200 and JSON string `text`; compare each output to the predeclared words (case-fold, ignore punctuation, collapse whitespace; **no** word substitutions). Record actual errors/status for the incorrect alias; do not assume 404. Capture first-call and warmed timings separately.

### Actual provider (terminal B, repository root)

Lab prerequisite: the approved interpreter can import `agent.transcription_provider` and `lab_identity.resolve`. The latter is a **lab-supplied dependency, not an existing project module**: `resolve()` returns `None` or an object issued by the lab with `base_url`, `model`, and `approves_peer(connected_socket)` based on current manager identity evidence. Do not supply an always-true callback or a port/PID-only check to make this run. No adapter available = no plugin upload. No mock HTTP server, SDK substitution or live profile is needed.

```powershell
$trial = @'
import importlib, json, pathlib, re, sys, time
from lab_identity import resolve
sys.path.insert(0, str(pathlib.Path('plugins').resolve()))
mod = importlib.import_module('intel-ovms-stt.provider')
def endpoint():
    entry = resolve()
    if entry is None or (entry.base_url, entry.model) != ('http://127.0.0.1:18080/v1', 'whisper-large-v3-turbo-fp16-ov'):
        return None
    return mod.Endpoint(entry.base_url, entry.model, entry.approves_peer)
name, language, model, timeout, expectation = sys.argv[1:]
provider = mod.OvmsProvider(endpoint, timeout=float(timeout))
start = time.perf_counter()
result = provider.transcribe(str(pathlib.Path(r'C:\OVMS-Lab\media') / name), language=language or None, model=model or None)
print(json.dumps({'seconds':time.perf_counter()-start,'result':result}))
assert result['provider'] == 'intel-ovms-stt'
if expectation == 'ok':
    assert result['success'] is True and re.findall(r"[a-z]+", result['transcript'].lower()) == 'the quick brown fox jumped over the lazy dog'.split()
else:
    assert result['success'] is False and result['transcript'] == '' and result['error'] in expectation.split('|')
'@
function Test-Provider($name,$lang,$model,$seconds,$expect) {
    # Use '-' for absent hints to avoid Windows PowerShell dropping empty native arguments.
    $code = $trial.Replace('language=language or None, model=model or None', "language=None if language=='-' else language, model=None if model=='-' else model")
    $code | python -B - $name $lang $model $seconds $expect
    if ($LASTEXITCODE -ne 0) { throw 'Provider trial did not meet its expected outcome' }
}
Test-Provider known.wav en - 30 ok
Test-Provider known.wav - - 30 ok
Test-Provider known.mp3 en - 30 ok
Test-Provider known.wav en wrong 30 'Model does not match approved alias.'
```

After the positive cases, in the **lab only**, use the following negative controls. Check the server-side request count and network capture, not just the client error. Nonzero timeout is bounded by the plugin to at most 30 s. If injection cannot produce the intended condition (e.g. connection failed instead of timing out), mark that case unexercised, not passed.

```powershell
[IO.File]::WriteAllBytes('C:\OVMS-Lab\media\malformed.wav',[byte[]](0,1,2,3))
Test-Provider malformed.wav en - 30 'Invalid WAV audio.'
Test-Whisper "$lab\media\malformed.wav" 'audio/wav' $alias 'en' 'bad-media'
Test-Provider known.wav en - 0.001 'Transcription timed out.'
```

Only with approval for a **dedicated** trial, stop the foreground OVMS using Ctrl+C in A. Confirm that specific process exited, then `Test-Provider known.wav en - 3 'Manager-approved endpoint unavailable.|Local OVMS connection failed.|Transcription timed out.'`. Record the actual failure, not all alternatives. Restart using the same launch command; obtain a new manager generation. With stale or denied approval, require `Listener identity not approved.` or `Manager-approved endpoint unavailable.` and **zero HTTP bytes to the unapproved peer**; with genuine reapproval repeat the WAV case. If the manager cannot establish connected-peer ownership/continuity, mark identity BLOCKED. Do not run a substitute listener or claim loopback reachability proved ownership. Review the already enabled lab egress controls and traces covering client, OVMS and time interval; require only the expected loopback transmission and no external destinations. Without observation/containment evidence do not certify egress.

## Measurement record (all runtime fields currently unmeasured)

Record one row per run: lab/build; GPU adapter ID and driver; OVMS version/hash/PID/start; graph/config digests; model snapshot revision/file lock; fixture hash/codec/duration; surface (curl/provider); language; cold/warm; start UTC; elapsed seconds; status; normalized actual vs expected words; error and recovery. Derive WAV seconds from frames/sample rate and MP3 seconds from an approved local decoder/probe, accounting for codec padding. Note cache state. Record initialization time from pipeline load start/end logs, **separately** from process-launch-to-ready and first inference. Run at least three warm repetitions per format and report raw values and median. GPU memory: sample baseline/load/active peak and collection interval; separate dedicated/shared bytes per PID and adapter if counters support it. If only adapter-wide/shared usage is available, label it system-wide; otherwise report N/A. No benchmark or hardware requirement is inferred from upstream examples.

## Remaining boundaries

- No real-server evidence requires a plugin change yet; WAV/MP3 equivalence and deadline adequacy remain unknown. Do not adjust code based on an unexecuted trial.
- First proposed Hermes surface: CLI recorded WAV. It needs no converter **if the actual dispatched bytes remain valid PCM WAV**. Inspect the shipped route before committing to that surface. Desktop relay blobs, gateway voice attachments, oversized/re-encoded audio, and cloud-oriented trim/retry paths can involve WebM/Opus or AAC/M4A; confirm which preparation actually runs for this plugin. Client-direct/live can bypass it entirely. Conversion remains deferred, not implemented or assumed.
- Windows manager owns approved artifacts, executable/driver/device qualification, graph/alias selection, process lifecycle, readiness, identity/port-generation binding and recovery. The plugin checks its connected socket through that authority, validates audio, sends once and reports an error. It does not start, find or replace servers.
- Shipped Hermes registration is a separate gate: approved disposable environment and package identity/version, actual `TranscriptionProvider` and registrar, isolated test profile, unique selection/no command collision, restart, observed dispatch and no caller-side fallback. Standalone provider success would not prove these. No Desktop deployment, interception or installer packaging is part of this procedure.