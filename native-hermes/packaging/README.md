# Unofficial Hermes CLI: Windows testing candidate

Extract the ZIP completely and run `Install Hermes.cmd`. Start Hermes with `%LOCALAPPDATA%\Hermes-Intel-Unofficial\Launch Hermes.cmd`; it accepts normal CLI arguments. This unsigned source distribution is separate from Nous Desktop and the guided .NET developer preview.

Candidate branch: `candidate/hermes-cli-isv-fixes`. Use the prerelease asset [Hermes-Intel-Unofficial-IsvCandidate.zip](https://github.com/morteza89/hermes-ovms/releases/download/preview-cli-isv-fixes-20261215/Hermes-Intel-Unofficial-IsvCandidate.zip) once published, not the older emailed `Hermes-Intel-Unofficial-e06df9c.zip`. The original branch and archive remain unchanged.

## Requirements and installation

Use Windows x64, Windows PowerShell 5.1, system `curl.exe`, `tar.exe`, internet access, and a compatible Intel GPU/driver. The installer bootstraps pinned uv, Python, and Hermes tools; no preinstalled Git or Python is required. No administrator access or persistent PATH change is intended. Browser and computer-use tools are skipped.

Native OVMS and model downloads total about 21.3 GB. Budget at least 24 GiB for native assets, **plus** space for Hermes source, dependencies, and temporary downloads. Neither runtime nor models are bundled.

A fresh private profile selects `intel-ovms-local` / `qwen3.5-4b-int4-ov`. Use `/model` to switch; an existing profile must select **Intel OVMS local** explicitly. Hosted providers need their own credentials and model access—GitHub sign-in is not universal authorization. `/voice on` selects Whisper Turbo; microphone access and audio dependencies are also needed. First use may download those dependencies and require a restart.

Two stores are separate:

| Location under `%LOCALAPPDATA%` | Contents |
|---|---|
| `Hermes-Intel-Unofficial` | Versioned Hermes source, launchers, private `home`, tools and credentials |
| `HermesIntelOvms` | Verified OVMS runtime, both Qwen models, Whisper Turbo |

Close Hermes before upgrading, then run the new ZIP's installer. It activates the new source tree only after CLI startup and native provisioning succeed; this does **not** prove inference works. Existing home/configuration is preserved, not reseeded. Do not use `hermes update` for this fork. To uninstall, back up `home` before removing the installation directory; native assets remain in the separate store.

**Not side-by-side isolation:** switching branches or ZIPs still uses both stores above. Back up `home` and record `current.txt` before testing. Reinstalling the original ZIP restores its source/launcher but does not roll back shared configuration; restore your backup with Hermes closed if needed. `-Destination` changes only the Hermes store, not native assets. Prefer a separate Windows test account for isolated laptop qualification.

## Known limits and recovery

- Qwen 4B and Whisper have prior hardware-test evidence; 27B inference and a fresh internet-only install remain unverified. Installing 27B does not prove sufficient GPU memory. The optional Whisper INT4 variant is not included.
- Chat now uses the provider-owned HTTP streaming client while preserving executable-based admission and child/socket ownership checks. The pinned Hermes streaming guard has a narrow HTTP-capability opt-in; ACP providers keep their existing behavior.
- Native stdout/stderr are drained but never saved verbatim. Only fixed diagnostic categories and exit status are retained in private `home\logs\intel-ovms-{llm,whisper}.log`, approximately 16 KiB each plus one backup. Unknown native messages are intentionally omitted. Errors include recovery guidance and the log location; no request/audio/credential content is logged by this diagnostic facility.
- Retry interrupted native provisioning by rerunning the installer. Under its lock, it reclaims downloads only with a valid allocation record matching the file's Windows identity. A GUID filename alone never authorizes deletion. Runtime recovery validates existing bytes and rejects hardlinks before writing. Unrecorded legacy parts, malformed/stale records and other foreign/conflicting files fail closed and remain untouched; inspect the reported file rather than deleting your profile or published store. See [recovery details](../overlay/scripts/intel-ovms/README.md).
- Direct and ZIP-forwarding launchers preserve tested success and nonzero exit codes.

Before ISV qualification, test a clean online install, interrupted-install recovery, tool-using chat, switching both models, and microphone transcription on the target GPU/driver. Capture the ZIP hash and machine details. Official Desktop integration and signing are separate release decisions.

## Build and tests

From the integration repository in Windows PowerShell:

```powershell
git clone --depth 1 --branch rc.3-v0.22.0 https://github.com/NousResearch/hermes-agent.git dist\hermes-native-src
git -C dist\hermes-native-src rev-parse HEAD
powershell.exe -NoProfile -ExecutionPolicy Bypass -File native-hermes\packaging\build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File native-hermes\packaging\test.ps1
```

The checkout must be `e06df9c2eae6901f4c88f464e0ae6e753c0428b8`. Build archives that commit, including LICENSE, applies `native-hermes\overlay` and the exact guarded streaming hunk in `build.ps1`, and writes **`dist\Hermes-Intel-Unofficial-IsvCandidate.zip`**. The build refuses the original archive name. `-OutputDirectory` and `-Name` permit other distinct candidate outputs. `-AllowIncomplete` is for staging only; never distribute its output. Documentation or overlay edits do not update an existing ZIP—rebuild and recheck it before sharing. Candidate ZIPs are prerelease assets, not new committed binaries.

The overlay mirrors upstream source paths: chat under `plugins\model-providers`, transcription under `plugins\voice`, and asset provisioning under `scripts\intel-ovms`. Provider discovery needs no API key or fixed port.

`test.ps1` compares the packaged overlay and checks installer ownership, profile creation, reinstall, failed-upgrade activation, and launch dispatch using fixtures. It does not install real dependencies or test inference.

Additional GPU-free regressions (fixture directories stay under this checkout and are removed):

```powershell
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File native-hermes\tests\provision_recovery.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File native-hermes\tests\run-python.ps1 -Python <isolated-Hermes-Python.exe>
Get-FileHash dist\Hermes-Intel-Unofficial-IsvCandidate.zip -Algorithm SHA256
```

Use a private Python 3.14 environment with the pinned Hermes test dependencies, never the live installed profile. The Python runner extracts this candidate package and tests its actual provider/turn dispatch, streamed text/tool chunks, child-exit diagnostics/redaction, socket ownership, model selection, and voice success/failure. The optional GPU voice test is skipped. These are regression fixtures, not clean-install or hardware qualification.

For a full dependency-install trial, run `native-hermes\packaging\test-live.ps1 -Package <distribution.zip>`. It isolates profile/AppData/PATH and checks `--version` and `config path`, not inference. `-SourceRoot @('D:\mirror', 'D:\model-parent')` prepopulates verified native assets offline; Python/tool dependencies still need their downloads. Without mirrors, native assets are downloaded too. `-Keep` retains the trial and stage logs. For manual prepopulation, the bundled provisioner also accepts `-SourceRoot` and `-Offline`.
