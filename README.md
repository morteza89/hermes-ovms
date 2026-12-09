# Hermes CLI with Intel OVMS for Windows

This unofficial build installs Hermes CLI with local Intel chat and speech providers. No separate OVMS installer, Git, Python, or administrator access is required on the test PC.

## Try it on a clean PC

1. Use Windows x64 with a compatible Intel GPU, Windows PowerShell 5.1, `tar.exe`, and internet access. The installer downloads about 21.3 GB of native assets plus Hermes dependencies; allow extra disk space for extraction.
2. [Download the installer ZIP](https://github.com/morteza89/hermes-ovms/raw/refs/heads/hermes-integration/dist/Hermes-Intel-Unofficial-e06df9c.zip), extract it completely, and double-click `Install Hermes.cmd`.
3. Open `%LOCALAPPDATA%\Hermes-Intel-Unofficial\Launch Hermes.cmd` and send a short prompt. A fresh profile defaults to local Qwen 3.5 4B. Use `/model` to switch models or `/voice on` for Whisper Turbo.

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

For source builds and installer tests, see [packaging instructions](native-hermes/packaging/README.md).