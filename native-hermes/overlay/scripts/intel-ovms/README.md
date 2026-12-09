# Native Windows OVMS assets

Installer call: `& "$tree/scripts/intel-ovms/provision.ps1"`. Run as the installing user, not as administrator. Requires Windows x64, Windows PowerShell 5.1 or newer, and the Windows system curl for online installation. Throws on failure; an uncaught error under `powershell.exe -File` returns nonzero. No service is started and no profile, registry key or PATH is changed. No preview or source checkout is required.

Default destination: `%LOCALAPPDATA%\HermesIntelOvms`. Its parent must exist; first install expects the destination not to exist. The script holds an exclusive sibling lock, stages under `HermesIntelOvms.partial`, and renames into place only after verification. A retry rechecks completed members; a single interrupted large file is not range-resumed. Inspect stale `.part` files or an incomplete `runtime` directory in the partial tree before removing them and retrying. Do not share a writable staging parent with untrusted users. Existing conflicting files fail closed and are not overwritten. The published tree is managed data, not a location for user files or writable caches.

* `runtime/ovms.exe`: extracted from the size/hash-pinned 2026.5.0 Windows archive. The archive is retained for verifying extracted files on subsequent runs.
* `models/llm.json`: two `model_config_list[].config` entries with absolute native `base_path`s and on-demand `group_name`s: `qwen3.5-4b-int4-ov` / `qwen4`, `Qwen3.8-27B-int4-ov` / `qwen27`. Each base contains the complete publisher snapshot (including the original generation configuration) and its pinned GPU graph.
* `models/whisper.json`: independent `mediapipe_config_list` for `whisper-large-v3-turbo-fp16-ov`, including its complete snapshot and GPU speech-to-text graph. Starting OVMS for transcription and configuring Hermes voice routing are separate consumer responsibilities.

## Reuse and offline proof

Pass `-SourceRoot @('D:\mirror', 'D:\another-mirror')` for read-only local sources. A mirror may store each file at its first-column path in `assets.tsv`, directly under its SHA-256 name, or as `*-<SHA256>.blob`. Bytes are copied, not linked, then verified just like a download. No source directory is auto-discovered. Missing members fall back to their exact pinned HTTPS URLs unless `-Offline` is set. A completed native root re-verifies offline without any mirror. Budget at least 24 GiB free on the destination volume.

`& ./test-offline.ps1 -SourceRoot @('D:\mirror')` exercises the shipping entry point with all real assets in a fresh temporary parent, validates both catalogs and graph references, launches `ovms.exe --version`, re-runs without sources, and checks that catalog tampering is rejected. It does not start inference or test the network. The test removes its own root unless `-Keep` is supplied. For other isolated runs, pass `-Root 'D:\disposable-parent\HermesIntelOvms'`; catalog paths bind the deployment to that location.

## Reproducing the pins

The checked-in asset table records each download URL, size and digest. The provisioner pins the table and all three graph template hashes. To update a pin, review the upstream revision and file bytes, update the inventory or graph, and explicitly update the corresponding hash in the provisioner. The build does not need a separate manifest repository. No runtime or model binaries are redistributed in the source overlay.