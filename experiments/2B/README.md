# 2B: Recorded-file Whisper on Intel GPU

2026-12-03, Windows 11 Home x64 build 26300, Arc 140V driver 32.0.101.9028. LNL: measured on this configuration only. PTL and NVL: not tested. No production allowlist change.

Official [OVMS Windows ZIP](https://github.com/openvinotoolkit/model_server/releases/download/v2026.5.0/ovms_windows.zip): 147065554 bytes, SHA-256 `94744157f0a6a82185b16a8682a859e0ccba0a5b424a1f39cef3ccd8d7a4b846`. Release binary `2026.5.0.c60cac3f5`, OpenVINO `2026.5.0-23836-f36b4c17f38-releases/2026/5`, GenAI `2026.5.0.0-3636-2de7224b803`. All 84 inspected EXE/DLL/PYD/CAT signatures were valid (50 Intel, 32 PSF, 2 Microsoft). No independent archive attestation obtained; not production trust approval. VC++ x64 runtime 14.50.35719.00 already installed.

Model: [OpenVINO/whisper-large-v3-turbo-fp16-ov, exact snapshot](https://huggingface.co/OpenVINO/whisper-large-v3-turbo-fp16-ov/tree/0250c28d68c7c10d6b5cb39707e876c0c66ab6f8), 18 local data files, MIT metadata. No floating revision, remote inference, or CPU fallback.

## Measured result

Expected and recognized: **The quick brown fox jumped over the lazy dog.** Generated public test sentence, Microsoft David Desktop, 3.365 s mono PCM 16 kHz/16-bit. WAV SHA-256 `c5e6b77b8e0cde7a7ca5f32cac8922e57b9be2fa167a331e9dd82badd6b18fe8`; MP3 `b9c231b29fdb45ced281e316b5065231d950031411b8a421f8bc583c65d4e34a`.

| Request | Wall seconds | RTF | Result |
|---|---:|---:|---|
| First WAV, en | .628 | .187 | 200, exact words |
| Warm WAV, en (3 requests) | .265/.249/.246 | .079/.074/.073 | All 200, exact words |
| WAV, language omitted | .283 | .084 | 200, exact words |
| MP3, en | .254 | .076 | 200, exact words |
| Actual plugin, WAV / MP3 | .254/.241 | .075/.072 | Both success, exact transcript, provider `intel-ovms-stt` |

Graph initialization at 14:06:27.218 to `AVAILABLE` at 14:06:30.992: 3.774 s. Launch to verified catalog: 4.131 s. First request is cold for the process, not necessarily for disk or driver caches. RTF is request wall time divided by the WAV duration. The raw HTTP transcript had one leading space. Negative cases: wrong alias 404; invalid bytes 400 (`Received input file is not valid wav nor mp3 audio file`); after stopping the retained child: connection refused and plugin `Manager-approved endpoint unavailable.`

Selected local diagnostics (raw debug logs are not published):

```text
target_device: "GPU"
EXECUTION_DEVICES: GPU.0
GPU.0: Intel(R) Arc(TM) 140V GPU (16GB) (iGPU)
```

PID 22264 owned exactly 127.0.0.1:18080 (REST) and :19000 (gRPC). Its Windows `eng_13_engtype_Neural` counter samples were 60.19%, 100%, 73.95% during the request sequence; shared GPU process memory 1,909,702,656 bytes. The counter name alone does not identify the device; execution-device logs do. OVMS working set ~2.15 GB. Warm WAV CPU time represented 89-107% of one core. No claim about long clips, live voice, or Desktop.

## Reproduce and roll back

From the repository root, stage only in `experiments/2B/obj/v2026.5.0`. Verify the ZIP digest and extracted publisher signatures before execution; extract into a fresh `runtime` directory with traversal, link and duplicate-name rejection. Fetch only the listed model files from the exact snapshot, check byte counts and SHA-256, and place them in `models/<revision>`. Generate `media/known.wav` with Windows System.Speech `SetOutputToWaveFile` (format above) and `Speak` using the sentence above. Encode the same take with `ffmpeg -n -i known.wav -codec:a libmp3lame -b:a 64k known.mp3` in `media`. Keep original evidence before rerunning.

```powershell
$dev = (Resolve-Path experiments/2B/obj/v2026.5.0).Path
$exe = "$dev/runtime/ovms/ovms.exe"
$rev = '0250c28d68c7c10d6b5cb39707e876c0c66ab6f8'
& $exe --configure --model_path "$dev/models/$rev" --task speech2text --target_device GPU
python -B experiments/2B/trial.py --approved-lnl
```

Run with the validated x64 Python 3.12 environment (psutil, urllib3, win32pdh). The runner owns startup and shutdown. Its invocation from `$dev` is `ovms.exe --config_path <absolute path to experiments/2B/whisper.json> --rest_bind_address 127.0.0.1 --rest_port 18080 --grpc_bind_address 127.0.0.1 --port 19000 --log_level DEBUG`. Do not launch a second copy. Use the MediaPipe config provided, not an ordinary `model_config_list` alias. The runner checks the actual connected TCP pair against its retained child before sending HTTP. Only the absent Hermes base class was substituted; this was not Hermes dispatch. Regression baseline: 73 Foundation, 9 runtime groups, 18 plugin tests passed; build 0 warnings/errors.

Cleanup: the runner terminates and waits on its own process handle. Verify the two listeners are gone; never kill by port or executable name. No package, service, driver, profile, or global environment change to undo. To discard staged artifacts after inspection, remove only the project-owned `experiments/2B/obj/v2026.5.0` tree. Do not remove shared caches or other versions.