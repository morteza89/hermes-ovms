# Hermes CLI with Intel OVMS for Windows

This unofficial Windows CLI **testing candidate** adds local Intel chat and speech providers to Hermes. The installer downloads its own tools; no separate OVMS installer, Git, Python, or administrator access is intended. It is not the guided .NET developer preview or an official Hermes Desktop release.

## Try it on a clean PC

1. Use Windows x64 with a compatible Intel GPU and driver, Windows PowerShell 5.1, system `curl.exe`, `tar.exe`, and internet access. The installer downloads about 21.3 GB of native assets plus Hermes dependencies; allow extra disk space for extraction.
2. [Download the candidate ZIP](https://github.com/morteza89/hermes-ovms/releases/download/preview-cli-isv-fixes-20261216/Hermes-Intel-Unofficial-IsvCandidate.zip) from the testing prerelease (once published), extract it completely, and double-click `Install Hermes.cmd`. This is the `candidate/hermes-cli-isv-fixes` build, **not** the older ZIP previously emailed.
3. Open `%LOCALAPPDATA%\Hermes-Intel-Unofficial\Launch Hermes.cmd` and send a short prompt. A fresh profile defaults to local Qwen 3.5 4B. Use `/model` to switch models or `/voice on` for Whisper Turbo. Voice requires an available microphone; first use may install audio dependencies and request a restart.

```mermaid
flowchart LR
    I[Install Hermes.cmd] --> H[Hermes CLI + Intel providers]
    I --> A[Download and verify OVMS + models]
    H -->|Chat or speech| O[Local OVMS on Intel GPU]
    A --> O
    O --> Q[Qwen 4B or 27B chat]
    O --> W[Whisper Turbo transcription]
```

Qwen 4B chat and Whisper transcription have been hardware-tested. Qwen 27B needs more memory and has not been inference-tested. A first install using only internet downloads remains unverified.

Hosted models require credentials and model access in this private profile. GitHub sign-in alone does not grant access to Claude or every hosted model.

## ISV evaluation

Share this as an engineering preview, not a qualified installer. On the recipient's hardware, verify a fresh online install, a tool-using 4B conversation, model switching, and microphone transcription. Record the ZIP hash, Windows version, GPU/driver, and command output. Installation success alone does not test GPU inference.

This candidate adds restartable native provisioning, bounded sanitized native diagnostics, HTTP chat streaming, and correct forwarding-launcher exit codes. Offline fixtures exercise these changes; candidate GPU inference and a clean online installation still require laptop testing. Native diagnostic categories (not raw output, prompts, audio, or credentials) are under the private `home\logs\intel-ovms-llm.log` and `intel-ovms-whisper.log`.

The 16 December update fixes reinstall failures caused by Python regenerating archive-listed caches. Close existing Hermes/OVMS sessions before retrying; verified models are reused, not deleted or redownloaded. Unexpected source/native changes still stop installation.

Branches do **not** isolate installed data: old and candidate installers use the same two AppData stores. Close Hermes and back up the private `home` before upgrading. Reinstalling the original ZIP rolls back source, not configuration changes. Use a separate Windows test account for isolation; see the packaging instructions. The old branch and old downloadable ZIP remain unchanged.

For build instructions, test scope, and recovery guidance, see [packaging instructions](native-hermes/packaging/README.md).