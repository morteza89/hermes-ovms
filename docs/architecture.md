# Hermes-OVMS Integration Kit: architecture

Proposed product, not an implemented installer. The package and inference layers must remain independently testable.

**Build baseline.** Foundation and its executable unit tests target Windows on .NET 10 LTS (`net10.0-windows`). For 1C.1, the installed `Microsoft.WindowsDesktop.App.Ref` targeting pack provides `System.Security.Cryptography.Pkcs`; the matching Windows Desktop shared runtime is required to run it. No UI, external package reference or new NuGet feed is involved. See the [fixture trust policy](artifact-trust-policy.md) and [verified-reader boundary](verified-consumption.md).

**Artifact staging (1B.1).** `ArtifactDownloader` streams HTTPS into a caller-provided stream. The default transport uses platform TLS validation, no redirects, proxy or cookies. The injected message handler is a trusted test boundary: tests supply synthetic responses, not a redirect-following HTTP client. A configurable deadline includes headers, body and retry delays. At most five attempts are permitted (default three); selected connection/read failures and HTTP 408, 429, 500, 502, 503 and 504 can retry. A retry rewinds append-only seekable output; staging always supplies an empty private file. The declared size must fit the configured cap; the transfer counts actual bytes regardless of Content-Length.

`ArtifactStager` takes an existing, dedicated installer-owned directory, not a manifest-supplied path. It checks for a local fixed NTFS volume, holds non-delete-sharing handles on the directory chain, rejects reparse points, and checks the root owner and DACL for untrusted writers. Artifact IDs allow only ASCII letters, digits, hyphens and underscores (1-80 characters). The final name uses a fixed prefix, ID, digest and `.blob` suffix; versions, URLs and HTTP headers never supply paths. `ArtifactVerifier` rereads the exclusively opened temporary file and compares both byte count and SHA-256 before a flush and same-directory no-replace rename. Competing callers may download twice; the losing caller can reuse the winner only after re-verification. Existing mismatches are preserved, not repaired or deleted. Reuse confers no uninstall ownership.

**Trust and recovery limits.** The caller must provision a dedicated root under trusted ancestors. ACL inspection is not evidence that the installer created the directory. These checks do not isolate a malicious process running as the same user, an administrator or SYSTEM, or defend against privileged namespace changes. The temporary handle closes before rename; the returned path does not pin the file for a future consumer. Ordinary failures clean up the operation's own partial; abrupt termination or cleanup failure can leave an inert `.part` file. Later attempts ignore it and never sweep unknown files. Atomic publication is not a power-loss durability guarantee. No installer host, extraction, execution, signed manifest validation, quota across downloads, or release/publisher qualification is implemented here.

### Persistent artifact transactions (1B.2)

`InstallationTransaction.ReconcileAsync` is the state-aware entry point for one expected artifact. The caller supplies the same public release identity and expected metadata on restart, and a dedicated, already provisioned kit-owned local NTFS directory. There is one versioned snapshot per artifact ID, not a database or install history. The old 1B.1 stager is a verified cache, not a source of ownership receipts. Neither its output nor a matching foreign file is adopted. The old component/version state interface cannot certify usable artifacts.

| From | Permitted next state | Required evidence |
|---|---|---|
| No record | Planned | Valid expected metadata; new operation GUID and derived destination. |
| Planned | Downloading | Exclusive new partial and its NTFS ownership receipt; persist physical identity before transferring. |
| Downloading | Verified | Complete bytes, size and digest verified on the opened partial; file flushed. |
| Downloading | Failed or Cancelled | Transfer or verification failed, or transfer was cancelled; no success or promotion. |
| Downloading, Failed, Cancelled | Planned | Restart the same operation after checking for conflicts and cleaning up only its proven partial, if present. |
| Verified | Staged | Exactly one of the recorded temp/final locations initially exists; verify the owned temp before no-replace rename if needed, then verify the final file. |
| Staged | Committed | Final identity, receipt, size and SHA-256 pass on an open file handle held through journal publication. |
| Any nonterminal phase or Committed | RecoveryRequired | Ownership, layout or integrity conflict. Terminal for automatic reconciliation. |

A committed retry reopens and revalidates the file without changing the snapshot. Cancellation outside the transfer leaves the last completed checkpoint for retry. A missing, corrupt, incompatible or unsafe record is never rewritten merely to label it failed. If the first write is torn and there is no trustworthy prior snapshot, preserve it and stop. A missing journal alongside a pre-existing final cannot establish ownership.

**Journal protocol.** A fail-fast global Windows named mutex keyed by the physical root identity serializes cooperating managers across processes. The owning thread holds it through reconciliation; an abandoned mutex permits inspection, not presumed success. Under the lock, validate the prior snapshot, create a sibling pending file exclusively, mark it, write and flush a bounded checksummed JSON record, then publish by same-directory rename. A complete initial pending plan may be published. With a valid prior snapshot, discard only a pending file bearing that operation's receipt; ignore its potentially incomplete bytes. No directory sweep. Unknown or invalid state requires intervention. Journal data contains only schema, operation ID, constrained public artifact ID/version, size, digest, derived basename, phase, physical identity and checksum; no URL, full path or user configuration.

**Ownership and limits.** NTFS receipts are alternate data streams bound to the operation, role, volume serial, file index and creation time. Reject reparse points and multiply linked files. Remove an owned temp or pending snapshot by handle after validating its identity and receipt; never delete a final blob during reconciliation. Receipts and checksums are not signatures. A trusted private directory and ancestors, cooperating managers, and preservation of NTFS streams/identities are prerequisites. A malicious same-user or privileged writer can forge state, race path-based rename/replacement, or tamper after return. A returned path is not a lease; a future consumer should validate and use the same open handle. Copy, backup, restore, or loss of receipt streams may require intervention. There is no automatic upgrade, uninstall, multi-artifact atomicity or garbage collection. Flush and same-volume rename address tested process exits, not rollback resistance or power-loss durability. `IAuthenticatedReleaseMetadata` is a future input contract only; no signing/trust implementation is included.

```mermaid
flowchart LR
    S[Windows Setup EXE] --> M[Per-user C# manager]
    M --> P[Windows package deployment: Hermes]
    M --> C[Selected Hermes profile integration]
    M --> R[Runtime manager: owned processes and ports]
    C --> H[Hermes Agent: chat, tools, voice]
    H <-->|Chat Completions: prompts and tool results| L[Loopback OVMS LLM]
    H <-->|Selected STT provider: audio and transcript| W[Loopback OVMS Whisper]
    R --> L
    R --> W
    L --> G[OpenVINO GenAI on Intel GPU]
    W --> G
```

**Ownership.** Windows/Nous own the Hermes package and update registration. Hermes owns its profiles and tool execution. The kit owns its signed dependency lock, staged OVMS/model files, process handles, assigned ports and a journal of consented configuration changes. OVMS owns inference. Neither installer nor plugin implements a second inference engine.

**Setup.** Package the eventual per-user C#/.NET manager with signed Inno Setup; keep provisioning logic outside the packager. Inventory current-user packages and qualify identity, publisher, version, architecture, provenance and launcher. Distinguish Store, stable App Installer, source installs and ambiguous aliases. Do not repair Hermes by removing its data. Prefer the official App Installer descriptor over sideloading a bare MSIX; compare native deployment and App Installer UI in an isolated standard-user account. No script fallback on denial. Check the x64 VC++ runtime independently for OVMS; never install a driver silently.

**Deployment decision pending VM qualification.** Prefer handing the downloaded official `.appinstaller` file to Windows App Installer for visible consent; do not require the `ms-appinstaller:` protocol. Keep existing qualified Store installs Store-owned. The inspected signed bundle contains Windows Desktop x64 and ARM64 payloads, minimum build 22621; only x64 is in scope. Signature trust does not establish that the RC-tagged target of the stable feed is the intended release, that deployment succeeds, or that first launch avoids PowerShell.

**Runtime.** Stage locked binaries, graphs, model revisions and parser configurations; verify size and SHA-256 against a trusted lock before starting. Start two user-owned OVMS processes on explicit loopback ports for independent readiness and recovery. Reject unknown listeners. Use real inference, not an open port, as health evidence. Pin the device and test memory pressure with both models resident. Keep the prior verified kit generation for rollback.

**Chat.** Add a named Hermes `providers` entry with `api`, `transport: chat_completions`, and `default_model`; select the matching route only with consent. OVMS `POST /v1/chat/completions` needs a compatible graph, template and tool parser. Verify the complete tool result round trip, including streaming if used. Do not set global OpenAI environment variables.

**Voice.** First test explicit `stt.provider: openai` with `stt.openai.base_url` ending in `/v1` and `stt.openai.model` matching the served alias. OVMS accepts multipart `model` and `file` at `/v1/audio/transcriptions`, returning JSON `text`. If built-in routing cannot safely resolve the live endpoint, recover, or produce compatible audio/fields, use a small uniquely named Python provider via `ctx.register_transcription_provider()`. Resolve only manager-owned endpoints, normalize supported inputs to WAV and fail closed. No LAN scanning, cloud fallback or Hermes fork. A stale PID or plausible `/v1/models` response alone does not authenticate a listener.

**State.** Respect the selected profile and effective `HERMES_HOME`, not a guessed source-install path. Prefer a separate profile where supported. Preview minimal changes, back up in user-protected storage and compare current values to kit-written values before restoring. Never log private payloads. Validate redirects, proxies, file ownership and archive paths; perform bounded retries and cancellation.

**Product scope:** A native Windows installation package that automatically provisions Hermes and OVMS, configures Hermes to use locally served OpenVINO models, and provides a mechanism for Hermes's Whisper speech-to-text functionality to discover and use the local OVMS endpoint, initially targeting Intel GPUs.